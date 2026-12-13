using System.Net;
using System.Security.Cryptography;
using System.Text;
using TraceDuck.Core.Security;

namespace TraceDuck.Server.Auth;

/// <summary>
/// 管理接口的鉴权。设计文档 §11.1。
/// <para>
/// 三种凭据之一即可：<c>Auth:AdminToken</c>、具备 <c>admin</c> 作用域的 API Key、
/// 未配置 AdminToken 时来自 loopback 的请求。
/// </para>
/// <para>
/// 失败会被按 IP 累计，达到上限后短时封禁（默认 5 次/分钟 → 封 60 秒），期间返回 <c>429</c>。
/// 这比单纯提高令牌强度更直接：暴力枚举在这里被时间成本挡住。
/// </para>
/// </summary>
public sealed class AdminAuthorizer
{
    private readonly ApiKeyAuthenticator _apiKeys;
    private readonly AuthAttemptLimiter _limiter;
    private readonly string? _adminToken;

    public AdminAuthorizer(
        ApiKeyAuthenticator apiKeys,
        AuthOptions options,
        AuthAttemptLimiter limiter)
    {
        ArgumentNullException.ThrowIfNull(apiKeys);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(limiter);

        _apiKeys = apiKeys;
        _limiter = limiter;
        _adminToken = string.IsNullOrWhiteSpace(options.AdminToken) ? null : options.AdminToken;
    }

    /// <summary>是否配置了管理员令牌。</summary>
    public bool HasAdminToken => _adminToken is not null;

    /// <summary>
    /// 校验管理请求（含按 IP 的失败限流）。
    /// </summary>
    /// <returns>通过返回 <see langword="null"/>；否则返回应直接返回的 <see cref="IResult"/>。</returns>
    public IResult? Authorize(HttpContext context, out string principal)
    {
        ArgumentNullException.ThrowIfNull(context);

        // 0) 先看是否处于封禁期：被封后不再做任何凭据比较，连"对不对"都不告诉对方
        if (_limiter.IsBlocked(context, out var retryAfterSeconds))
        {
            principal = string.Empty;
            context.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

            return Results.Json(
                new { error = "too-many-attempts", detail = $"鉴权失败次数过多，请 {retryAfterSeconds} 秒后重试。" },
                statusCode: StatusCodes.Status429TooManyRequests);
        }

        // 1) 显式管理员令牌
        if (_adminToken is not null)
        {
            var presented = ApiKeyAuthenticator.ExtractKey(context.Request);

            if (presented is not null && FixedTimeEquals(presented.Trim(), _adminToken))
            {
                _limiter.Reset(context);
                principal = "admin-token";
                return null;
            }
        }

        // 2) 具备 admin 作用域的 API Key
        var auth = _apiKeys.Authenticate(context.Request);

        if (auth.IsAuthenticated && auth.HasScope(ApiKeyScope.Admin))
        {
            _limiter.Reset(context);
            principal = auth.KeyId ?? "api-key";
            return null;
        }

        // 3) 未配置令牌时仅允许 loopback
        if (_adminToken is null && IsLoopback(context))
        {
            _limiter.Reset(context);
            principal = "loopback";
            return null;
        }

        _limiter.RecordFailure(context);
        principal = string.Empty;

        var detail = _adminToken is null
            ? "未配置 Auth:AdminToken，管理接口仅允许本机访问；远程访问请在 appsettings.json 中配置令牌。"
            : "管理员令牌或 admin 作用域的 API Key 无效。";

        return Results.Json(
            new { error = "unauthorized", detail },
            statusCode: StatusCodes.Status401Unauthorized);
    }

    /// <summary>
    /// 只校验凭据本身，不涉及 loopback 兜底与限流。
    /// <para>
    /// 用于 <c>/api/auth/verify</c>（令牌在请求体里）与 <c>/api/auth/me</c>：
    /// 这两个端点由调用方自己按真实 IP 计限流。
    /// </para>
    /// </summary>
    /// <param name="token">候选令牌（管理员令牌或 admin 作用域的 API Key）。</param>
    public bool VerifyCredential(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var trimmed = token.Trim();

        if (_adminToken is not null && FixedTimeEquals(trimmed, _adminToken))
        {
            return true;
        }

        // API Key 走统一的校验实现（含前缀缓存与固定时间比较）
        var auth = _apiKeys.Authenticate(trimmed);

        return auth.IsAuthenticated && auth.HasScope(ApiKeyScope.Admin);
    }

    /// <summary>是否来自本机。</summary>
    public static bool IsLoopback(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var remote = context.Connection.RemoteIpAddress;

        // 没有远端地址说明不是经真实网络连接进来的（进程内测试宿主、Unix socket 等），按本机处理。
        // 真实 Kestrel 连接一定有 RemoteIpAddress，因此不会因此放松远程访问的限制。
        if (remote is null)
        {
            return true;
        }

        if (remote.IsIPv4MappedToIPv6)
        {
            remote = remote.MapToIPv4();
        }

        return IPAddress.IsLoopback(remote);
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        // 先哈希成定长摘要，再固定时间比较：既避免长度不同时提前返回泄露长度，也不需要填充
        Span<byte> leftHash = stackalloc byte[32];
        Span<byte> rightHash = stackalloc byte[32];

        SHA256.HashData(Encoding.UTF8.GetBytes(left), leftHash);
        SHA256.HashData(Encoding.UTF8.GetBytes(right), rightHash);

        return CryptographicOperations.FixedTimeEquals(leftHash, rightHash);
    }
}
