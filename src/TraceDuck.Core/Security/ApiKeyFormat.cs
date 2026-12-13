using System.Security.Cryptography;
using System.Text;

namespace TraceDuck.Core.Security;

/// <summary>
/// API Key 的格式、生成与校验。设计文档 §11.1。
/// <para>
/// 格式：<c>td_&lt;8 位前缀&gt;_&lt;48 位随机&gt;</c>。数据库只保存前缀与 <c>SHA-256(secret)</c>，
/// 明文只在创建时返回一次。比较使用固定时间算法，避免按字节泄露时序信息。
/// </para>
/// </summary>
public static class ApiKeyFormat
{
    /// <summary>密钥前缀（所有 Key 共同）。</summary>
    public const string Scheme = "td";

    /// <summary>展示前缀长度（`td_` 之后、第二个下划线之前）。</summary>
    public const int PrefixLength = 8;

    /// <summary>随机部分长度。</summary>
    public const int SecretLength = 48;

    private const string Base62 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    /// <summary>
    /// 生成一个新 Key。
    /// </summary>
    /// <returns>完整明文、前缀（含 `td_`）、哈希。明文只应返回给调用方一次。</returns>
    public static GeneratedApiKey Generate()
    {
        var prefix = RandomPrefix();
        var secret = RandomBase62(SecretLength);
        var plaintext = Compose(prefix, secret);

        return new GeneratedApiKey(plaintext, prefix, Hash(plaintext));
    }

    /// <summary>
    /// 由已知前缀与 secret 组合出明文（仅用于测试与测试夹具）。
    /// </summary>
    public static string Compose(string prefix, string secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        // prefix 已含 "td_xxxx"，第二个下划线与 secret 拼接
        return prefix.EndsWith('_') ? prefix + secret : prefix + "_" + secret;
    }

    /// <summary>
    /// 判断是否形如 API Key（`td_` 开头、至少两段）。
    /// </summary>
    public static bool LooksLikeApiKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.StartsWith(Scheme + "_", StringComparison.Ordinal)
            && value.IndexOf('_', Scheme.Length + 1) > 0;
    }

    /// <summary>
    /// 解析出用于索引的前缀，如 `td_ab12cd34`。
    /// </summary>
    /// <returns>格式非法或 secret 为空时返回 <see langword="null"/>。</returns>
    public static string? TryGetPrefix(string? value)
    {
        if (!LooksLikeApiKey(value))
        {
            return null;
        }

        var secondUnderscore = value!.IndexOf('_', Scheme.Length + 1);

        // secret 不能为空：`td_abcdefgh_` 视为非法
        if (secondUnderscore == value.Length - 1)
        {
            return null;
        }

        return value[..secondUnderscore];
    }

    /// <summary>取 secret 部分（第二个下划线之后）。</summary>
    public static string? TryGetSecret(string? value)
    {
        if (!LooksLikeApiKey(value))
        {
            return null;
        }

        var secondUnderscore = value!.IndexOf('_', Scheme.Length + 1);
        var secret = value[(secondUnderscore + 1)..];

        return secret.Length == 0 ? null : secret;
    }

    /// <summary>计算 SHA-256 十六进制（小写）。</summary>
    public static string Hash(string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(plaintext));
        return Convert.ToHexStringLower(bytes);
    }

    /// <summary>固定时间比较两个哈希（都应为小写十六进制）。</summary>
    public static bool HashEquals(string? left, string? right)
    {
        if (left is null || right is null)
        {
            return false;
        }

        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);

        return leftBytes.Length == rightBytes.Length
            && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static string RandomPrefix()
    {
        // 8 位小写 base36，便于口头/日志中辨识，不承担安全性
        var buffer = new char[PrefixLength];

        for (var i = 0; i < PrefixLength; i++)
        {
            buffer[i] = Base62[RandomNumberGenerator.GetInt32(0, 36)];
        }

        return Scheme + "_" + new string(buffer);
    }

    private static string RandomBase62(int length)
    {
        var buffer = new char[length];

        for (var i = 0; i < length; i++)
        {
            buffer[i] = Base62[RandomNumberGenerator.GetInt32(0, Base62.Length)];
        }

        return new string(buffer);
    }
}

/// <summary>
/// 新生成的 API Key。
/// </summary>
/// <param name="Plaintext">完整明文，只在创建时展示一次。</param>
/// <param name="Prefix">展示用前缀（含 `td_`）。</param>
/// <param name="Hash">明文的 SHA-256。</param>
public sealed record GeneratedApiKey(string Plaintext, string Prefix, string Hash);
