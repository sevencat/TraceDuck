namespace TraceDuck.Core.Telemetry;

/// <summary>
/// trace_id / span_id 的规范化与校验。设计文档 §4.2、§4.6。
/// <para>
/// 统一小写十六进制：<c>trace_id</c> 32 位、<c>span_id</c> 16 位。全零视为“无值”。
/// </para>
/// </summary>
public static class TelemetryIds
{
    /// <summary>trace_id 的十六进制长度。</summary>
    public const int TraceIdLength = 32;

    /// <summary>span_id 的十六进制长度。</summary>
    public const int SpanIdLength = 16;

    /// <summary>
    /// 规范化十六进制 ID。
    /// </summary>
    /// <returns>合法且不全零时返回小写十六进制；否则返回 <see langword="null"/>。</returns>
    public static string? Normalize(string? value, int expectedLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        if (text.Length != expectedLength)
        {
            return null;
        }

        Span<char> buffer = expectedLength <= 64 ? stackalloc char[expectedLength] : new char[expectedLength];
        var allZero = true;

        for (var i = 0; i < expectedLength; i++)
        {
            var c = text[i];

            if (c is >= '0' and <= '9')
            {
                buffer[i] = c;
                if (c != '0')
                {
                    allZero = false;
                }
            }
            else if (c is >= 'a' and <= 'f')
            {
                buffer[i] = c;
                allZero = false;
            }
            else if (c is >= 'A' and <= 'F')
            {
                buffer[i] = (char)(c + 32);
                allZero = false;
            }
            else
            {
                return null;
            }
        }

        return allZero ? null : new string(buffer);
    }

    /// <summary>规范化 trace_id。</summary>
    public static string? NormalizeTraceId(string? value) => Normalize(value, TraceIdLength);

    /// <summary>规范化 span_id。</summary>
    public static string? NormalizeSpanId(string? value) => Normalize(value, SpanIdLength);

    /// <summary>
    /// 从 OTLP 的原始字节转十六进制（小写）。全零或长度不符返回 <see langword="null"/>。
    /// </summary>
    public static string? FromBytes(ReadOnlySpan<byte> bytes, int expectedLength)
    {
        if (bytes.Length == 0 || bytes.Length * 2 != expectedLength)
        {
            return null;
        }

        var allZero = true;
        var chars = new char[expectedLength];

        for (var i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            if (b != 0)
            {
                allZero = false;
            }

            chars[i * 2] = ToHex(b >> 4);
            chars[i * 2 + 1] = ToHex(b & 0xF);
        }

        return allZero ? null : new string(chars);
    }

    /// <summary>trace_id 原始字节 → 十六进制。</summary>
    public static string? TraceIdFromBytes(ReadOnlySpan<byte> bytes) => FromBytes(bytes, TraceIdLength);

    /// <summary>span_id 原始字节 → 十六进制。</summary>
    public static string? SpanIdFromBytes(ReadOnlySpan<byte> bytes) => FromBytes(bytes, SpanIdLength);

    private static char ToHex(int value) => (char)(value < 10 ? '0' + value : 'a' + (value - 10));
}
