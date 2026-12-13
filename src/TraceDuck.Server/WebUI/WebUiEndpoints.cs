using System.IO.Compression;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace TraceDuck.Server.WebUi;

/// <summary>
/// 内嵌 Web UI 托管。设计文档 §13.2。
/// <para>
/// 前端由 <c>web/</c> 构建成单体 <c>index.html</c>，再 gzip 成 <c>index.html.gz</c> 嵌入程序集，
/// 因此发布产物只有 exe + 配置，不需要随附静态目录。
/// </para>
/// <para>
/// 行为：
/// <list type="bullet">
/// <item><c>GET /</c> 与所有非 API 路径（SPA 路由）返回同一个页面；</item>
/// <item>客户端支持 gzip 时直接回压缩体，否则解压后回明文（curl / 旧客户端也能打开）；</item>
/// <item><c>ETag</c> + <c>If-None-Match</c> → 304，重复打开不重复传输；</item>
/// <item><c>/api/*</c>、<c>/v1/*</c> 等未匹配路径仍返回 JSON 404，不会被 SPA 吞掉。</item>
/// </list>
/// </para>
/// </summary>
public static class WebUiEndpoints
{
    /// <summary>内嵌资源名（与 csproj 的 LogicalName 一致）。</summary>
    private const string GzipResourceName = "TraceDuck.Server.WebUI.index.html.gz";

    private const string ContentType = "text/html; charset=utf-8";

    /// <summary>不属于 SPA 的路径前缀：这些路径交给各自的端点或返回 404。</summary>
    private static readonly string[] NonSpaPrefixes = ["/api", "/v1", "/healthz", "/readyz"];

    /// <summary>解压后的明文缓存（首次请求时算一次）。</summary>
    private static readonly Lazy<byte[]?> PlainHtml = new(LoadPlain, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>注册 SPA 回退路由。</summary>
    /// <param name="endpoints">路由构建器。</param>
    /// <param name="requireBuild">资源缺失时是否视为启动错误。</param>
    public static void Map(IEndpointRouteBuilder endpoints, bool requireBuild = true)
    {
        var assembly = typeof(WebUiEndpoints).Assembly;
        var hasResource = assembly.GetManifestResourceInfo(GzipResourceName) is not null;

        if (!hasResource)
        {
            var message =
                $"未找到内嵌前端资源 {GzipResourceName}。"
                + "请在 web/ 目录执行 npm run build（会生成 index.html.gz 并写入 src/TraceDuck.Server/WebUI/）。";

            if (requireBuild)
            {
                // 不能让"服务起来了但打不开界面"这种状态悄悄上线
                throw new InvalidOperationException(message);
            }

            endpoints.MapGet("/", () => Results.Text(message, "text/plain; charset=utf-8"));
            return;
        }

        endpoints.MapFallback((HttpContext context) => ServeAsync(context, assembly));
    }

    /// <summary>
    /// 把请求交给内嵌页面处理。直接写响应（不返回 <see cref="IResult"/>），
    /// 因为 <c>MapFallback</c> 走的是 <see cref="RequestDelegate"/> 语义。
    /// </summary>
    private static async Task ServeAsync(HttpContext context, Assembly assembly)
    {
        var path = context.Request.Path.Value ?? "/";

        foreach (var prefix in NonSpaPrefixes)
        {
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // API 路径未命中端点：保持 JSON 语义，不要回 HTML
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response
                .WriteAsJsonAsync(new { error = "not-found", detail = $"路径 {path} 不存在。" }, context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            // 非 GET 落到这里说明路径写错了，回 405 更贴近事实
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        var encoding = context.Request.Headers.AcceptEncoding.ToString();
        var acceptsGzip = encoding.Contains("gzip", StringComparison.OrdinalIgnoreCase);

        var etag = BuildETag(assembly, acceptsGzip);

        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers.ETag = etag;
        context.Response.Headers.Vary = "Accept-Encoding";

        if (IsNotModified(context, etag))
        {
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        context.Response.ContentType = ContentType;

        if (acceptsGzip)
        {
            context.Response.Headers.ContentEncoding = "gzip";

            using var resource = assembly.GetManifestResourceStream(GzipResourceName);

            if (resource is null)
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return;
            }

            await resource.CopyToAsync(context.Response.Body, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var plain = PlainHtml.Value;

        if (plain is null)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;

            await context.Response
                .WriteAsync("前端资源缺失或损坏，请在 web/ 目录重新执行 npm run build。", context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        await context.Response.Body.WriteAsync(plain, context.RequestAborted).ConfigureAwait(false);
    }

    private static string BuildETag(Assembly assembly, bool gzip)
    {
        using var stream = assembly.GetManifestResourceStream(GzipResourceName);
        var length = stream?.Length ?? 0;

        // 长度 + 模块版本足够区分构建：内容一改版本就变
        return $"\"{assembly.ManifestModule.ModuleVersionId:N}-{length:x}-{(gzip ? "gz" : "plain")}\"";
    }

    private static bool IsNotModified(HttpContext context, string etag)
    {
        var incoming = context.Request.Headers.IfNoneMatch.ToString();

        return !string.IsNullOrEmpty(incoming)
            && (incoming == etag || incoming == "*" || incoming.Contains(etag, StringComparison.Ordinal));
    }

    private static byte[]? LoadPlain()
    {
        try
        {
            var assembly = typeof(WebUiEndpoints).Assembly;

            using var resource = assembly.GetManifestResourceStream(GzipResourceName);
            if (resource is null)
            {
                return null;
            }

            using var gzip = new GZipStream(resource, CompressionMode.Decompress);
            using var output = new MemoryStream(784 * 1024);

            gzip.CopyTo(output);
            return output.ToArray();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return null;
        }
    }
}
