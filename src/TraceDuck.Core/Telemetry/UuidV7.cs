namespace TraceDuck.Core.Telemetry;

/// <summary>
/// 生成 UUIDv7（时间有序），用于 <c>log_id</c>。设计文档 §4.2、§4.4。
/// <para>
/// 布局：48 位毫秒时间戳 + 4 位版本(=7) + 12 位随机 + 2 位变体 + 62 位随机。
/// 同一毫秒内生成多个时，用末尾 12 位自增避免重复。
/// </para>
/// </summary>
public static class UuidV7
{
    private static readonly object Gate = new();
    private static long _lastMilliseconds;
    private static int _sequence;

    /// <summary>按当前 UTC 时间生成一个 UUIDv7。</summary>
    public static Guid NewGuid() => NewGuid(DateTimeOffset.UtcNow);

    /// <summary>按指定时间生成一个 UUIDv7（便于测试）。</summary>
    public static Guid NewGuid(DateTimeOffset timestamp)
    {
        var milliseconds = timestamp.ToUnixTimeMilliseconds();

        int sequence;
        lock (Gate)
        {
            if (milliseconds == _lastMilliseconds)
            {
                _sequence = (_sequence + 1) & 0xFFF;
            }
            else
            {
                _sequence = Random.Shared.Next(0, 0x1000);
                _lastMilliseconds = milliseconds;
            }

            sequence = _sequence;
        }

        Span<byte> bytes = stackalloc byte[16];

        // 按 RFC 9562 的字符串顺序（第 1/2/3 组为大端）填充，最后用 (int, short, short, byte...) 构造
        bytes[0] = (byte)(milliseconds >> 40);
        bytes[1] = (byte)(milliseconds >> 32);
        bytes[2] = (byte)(milliseconds >> 24);
        bytes[3] = (byte)(milliseconds >> 16);
        bytes[4] = (byte)(milliseconds >> 8);
        bytes[5] = (byte)milliseconds;

        // 版本 7 在高 4 位，低 4 位承接序号的最高 4 位；序号共 12 位，保证同毫秒内递增且不重复
        bytes[6] = (byte)(0x70 | ((sequence >> 8) & 0x0F));
        bytes[7] = (byte)(sequence & 0xFF);

        // 变体 10xx + 62 位随机
        Random.Shared.NextBytes(bytes[9..]);
        bytes[8] = (byte)(0x80 | (Random.Shared.Next(0, 0x40) & 0x3F));

        // Guid 的 (int, short, short) 构造参数就是字符串里的三组，前三个参数按大端还原
        return new Guid(
            (bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3],
            (short)((bytes[4] << 8) | bytes[5]),
            (short)((bytes[6] << 8) | bytes[7]),
            bytes[8], bytes[9], bytes[10], bytes[11], bytes[12], bytes[13], bytes[14], bytes[15]);
    }
}
