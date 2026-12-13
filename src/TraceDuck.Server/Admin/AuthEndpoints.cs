using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TraceDuck.Server.Auth;

namespace TraceDuck.Server.Admin;

/// <summary>
/// 认证端点。设计文档 §9.10。
/// <para>
/// 服务端不建会话、不发 Cookie：这里只做"校验令牌是否有效"，
/// 令牌由前端存进 sessionStorage，之后每个请求带 <c>Authorization: Bearer</c>。
/// </para>
/// <para>
/// <c>/api/auth/verify</c> 是唯一的"提交令牌"入口，因此它是暴力枚举的主要目标：
/// 失败按客户端 IP 累计，达到上限后返回 <c>429</c> 并带 <c>Retry-After</c>。
/// </para>
/// </summary>
public static class AuthEndpoints
{
    /// <summary>注册认证路由。</summary>
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        // 登录页用它校验用户输入的令牌；成功后前端自己保存
        endpoints.MapPost("/api/auth/verify", (HttpContext context, VerifyTokenRequest request, AdminDependencies deps) =>
        {
            if (deps.Limiter.IsBlocked(context, out var retryAfterSeconds))
            {
                context.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);

                return Results.Json(
                    new { error = "too-many-attempts", detail = $"鉴权失败次数过多，请 {retryAfterSeconds} 秒后重试。" },
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            if (string.IsNullOrWhiteSpace(request.Token))
            {
                return Results.Json(
                    new { error = "invalid-request", detail = "token 不能为空。" },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (deps.Authorizer.VerifyCredential(request.Token))
            {
                deps.Limiter.Reset(context);
                return Results.Ok(new { ok = true });
            }

            // 未配置令牌且来自 loopback：与 Authorize 的口径一致，允许免令牌进入
            if (!deps.Authorizer.HasAdminToken && AdminAuthorizer.IsLoopback(context))
            {
                deps.Limiter.Reset(context);
                return Results.Ok(new { ok = true });
            }

            deps.Limiter.RecordFailure(context);

            return Results.Json(
                new { error = "unauthorized", detail = "令牌无效。" },
                statusCode: StatusCodes.Status401Unauthorized);
        });

        // 前端启动时用它判断是否需要跳登录页
        endpoints.MapGet("/api/auth/me", (HttpContext context, AdminDependencies deps) =>
        {
            if (deps.Limiter.IsBlocked(context, out var retryAfterSeconds))
            {
                context.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);

                return Results.Json(
                    new { error = "too-many-attempts", detail = $"鉴权失败次数过多，请 {retryAfterSeconds} 秒后重试。" },
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            var presented = ApiKeyAuthenticator.ExtractKey(context.Request);

            if (!string.IsNullOrWhiteSpace(presented) && deps.Authorizer.VerifyCredential(presented))
            {
                deps.Limiter.Reset(context);
                return Results.Ok(new { authenticated = true, mode = "token" });
            }

            // 未配置 AdminToken 且来自 loopback：后端本身允许匿名管理，界面上也放行
            if (!deps.Authorizer.HasAdminToken && AdminAuthorizer.IsLoopback(context))
            {
                deps.Limiter.Reset(context);
                return Results.Ok(new { authenticated = true, mode = "loopback" });
            }

            // 没带令牌只是"还没登录"，不该计入失败次数；带了但错才算一次失败
            if (!string.IsNullOrWhiteSpace(presented))
            {
                deps.Limiter.RecordFailure(context);
            }

            return Results.Json(
                new { authenticated = false },
                statusCode: StatusCodes.Status401Unauthorized);
        });
    }
}

/// <summary>校验令牌的请求体。</summary>
/// <param name="Token">候选令牌。</param>
public sealed record VerifyTokenRequest(string? Token);
