using System.Net;
using System.Security.Cryptography;
using System.Text;
using TraceDuck.Core.Security;

namespace TraceDuck.Server.Auth;

/// <summary>
/// 管理接口的鉴权。设计文档 §11.1。
/// <para>
/// 两种凭据都接受：<c>Auth:AdminToken</c>（配置的固定令牌）与具备 <c>admin</c> 作用域的 API Key。
/// 未配置 AdminToken 时，只允许 loopback 访问——单机默认部署下"本机即可管理"，但远程访问必须显式配置。
/// </para>
/// </summary>
public sealed class AdminAuthorizer
{
    private readonly ApiKeyAuthenticator _apiKeys;
    private readonly string? _adminToken;

    public AdminAuthorizer(ApiKeyAuthenticator apiKeys, string? adminToken)
    {
        ArgumentNullException.ThrowIfNull(apiKeys);

        _apiKeys = apiKeys;
        _adminToken = string.IsNullOrWhiteSpace(adminToken) ? null : adminToken;
    }

    /// <summary>是否配置了管理员令牌。</summary>
    public bool HasAdminToken => _adminToken is not null;

    /// <summary>
    /// 校验管理请求。
    /// </summary>
    /// <returns>通过返回 <see langword="null"/>；否则返回应直接返回的 <see cref="IResult"/>。</returns>
    public IResult? Authorize(HttpContext context, out string principal)
    {
        ArgumentNullException.ThrowIfNull(context);

        // 1) 显式管理员令牌
        if (_adminToken is not null)
        {
            var presented = ApiKeyAuthenticator.ExtractKey(context.Request);

            if (presented is not null && FixedTimeEquals(presented, _adminToken))
            {
                principal = "admin-token";
                return null;
            }
        }

        // 2) 具备 admin 作用域的 API Key
        var auth = _apiKeys.Authenticate(context.Request);

        if (auth.IsAuthenticated && auth.HasScope(ApiKeyScope.Admin))
        {
            principal = auth.KeyId ?? "api-key";
            return null;
        }

        // 3) 未配置令牌时仅允许 loopback
        if (_adminToken is null && IsLoopback(context))
        {
            principal = "loopback";
            return null;
        }

        principal = string.Empty;

        var detail = _adminToken is null
            ? "未配置 Auth:AdminToken，管理接口仅允许本机访问；远程访问请在 appsettings.json 中配置令牌。"
            : "管理员令牌或 admin 作用域的 API Key 无效。";

        return Results.Json(
            new { error = "unauthorized", detail },
            statusCode: StatusCodes.Status401Unauthorized);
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
