using System.Text;

namespace TraceDuck.Core.Query;

/// <summary>
/// 日志 / Trace 列表的游标编解码。设计文档 §4.4。
/// <para>
/// 格式：<c>base64url(timestamp_us|id)</c>，其中 <c>timestamp_us</c> 为 UTC Unix 微秒。
/// </para>
/// </summary>
public static class Cursor
{
    /// <summary>把“时间 + ID”编码成不透明字符串。</summary>
    public static string Encode(DateTime timestampUtc, string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);

        var microseconds = (timestampUtc.ToUniversalTime().Ticks - DateTime.UnixEpoch.Ticks) / 10;
        var raw = $"{microseconds}|{id}";
        return Base64UrlEncode(Encoding.UTF8.GetBytes(raw));
    }

    /// <summary>尝试解析游标；格式非法返回 <c>false</c>。</summary>
    public static bool TryDecode(string? cursor, out DateTime timestampUtc, out string id)
    {
        timestampUtc = default;
        id = string.Empty;

        if (string.IsNullOrWhiteSpace(cursor))
        {
            return false;
        }

        string raw;
        try
        {
            raw = Encoding.UTF8.GetString(Base64UrlDecode(cursor));
        }
        catch (FormatException)
        {
            return false;
        }

        var separator = raw.IndexOf('|');
        if (separator <= 0 || separator == raw.Length - 1)
        {
            return false;
        }

        if (!long.TryParse(raw.AsSpan(0, separator), out var microseconds))
        {
            return false;
        }

        timestampUtc = DateTime.UnixEpoch.AddTicks(microseconds * 10);
        id = raw[(separator + 1)..];
        return true;
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string value)
    {
        var text = value.Replace('-', '+').Replace('_', '/');
        var padding = text.Length % 4;
        if (padding == 2)
        {
            text += "==";
        }
        else if (padding == 3)
        {
            text += "=";
        }
        else if (padding == 1)
        {
            throw new FormatException("非法的 base64url 长度。");
        }

        return Convert.FromBase64String(text);
    }
}
