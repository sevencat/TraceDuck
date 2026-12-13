namespace TraceDuck.Server.Auth;

/// <summary>
/// 鉴权相关配置。设计文档 §11.1、§14。
/// </summary>
public sealed class AuthOptions
{
    /// <summary>管理员令牌；为空时只允许 loopback 访问管理接口。</summary>
    public string? AdminToken { get; set; }

    /// <summary>同一 IP 在窗口内允许的失败次数，默认 5。</summary>
    public int MaxFailedAttemptsPerMinute { get; set; } = 5;

    /// <summary>失败计数的滑动窗口（秒），默认 60。</summary>
    public int FailureWindowSeconds { get; set; } = 60;

    /// <summary>达到上限后的封禁时长（秒），默认 60。</summary>
    public int LockoutSeconds { get; set; } = 60;

    /// <summary>
    /// 是否信任 <c>X-Forwarded-For</c> 作为客户端地址。
    /// <para>
    /// 默认 <see langword="false" />：该头可被客户端伪造，开启后攻击者能换假 IP 绕过限流。
    /// 只有在**所有**入口都经过可信反向代理（由代理覆盖该头）时才应开启。
    /// </para>
    /// </summary>
    public bool TrustForwardedFor { get; set; }

    /// <summary>校验配置；非法时返回错误说明。</summary>
    public string? Validate()
    {
        if (MaxFailedAttemptsPerMinute < 1 || MaxFailedAttemptsPerMinute > 1000)
        {
            return "Auth:MaxFailedAttemptsPerMinute 必须在 1~1000 之间。";
        }

        if (FailureWindowSeconds < 1 || FailureWindowSeconds > 86_400)
        {
            return "Auth:FailureWindowSeconds 必须在 1~86400 之间。";
        }

        if (LockoutSeconds < 1 || LockoutSeconds > 86_400)
        {
            return "Auth:LockoutSeconds 必须在 1~86400 之间。";
        }

        return null;
    }
}
