namespace TraceDuck.Core.Telemetry;

/// <summary>
/// 纳秒时间戳换算。设计文档 §4.1。
/// <para>
/// 存储为 UTC 微秒，因此入口统一除以 1000；超出 <see cref="DateTime"/> 范围的返回 <see langword="null"/>。
/// </para>
/// </summary>
public static class UnixNanos
{
    private const long TicksPerMicrosecond = 10;

    /// <summary>微秒（Unix）转 UTC 时间。</summary>
    public static DateTime FromMicroseconds(long microseconds) =>
        DateTime.UnixEpoch.AddTicks(microseconds * TicksPerMicrosecond);

    /// <summary>
    /// 纳秒（Unix）转 UTC 时间（截断到微秒）。
    /// </summary>
    /// <returns>0 或越界返回 <see langword="null"/>。</returns>
    public static DateTime? FromNanoseconds(long nanoseconds)
    {
        if (nanoseconds <= 0)
        {
            return null;
        }

        var microseconds = nanoseconds / 1000;
        var ticks = microseconds * TicksPerMicrosecond;

        // DateTime 上限约为 3.155e18 ticks（year 9999）
        if (ticks > DateTime.MaxValue.Ticks - DateTime.UnixEpoch.Ticks)
        {
            return null;
        }

        return DateTime.UnixEpoch.AddTicks(ticks);
    }

    /// <summary>UTC 时间转 Unix 微秒。</summary>
    public static long ToMicroseconds(DateTime value) =>
        (value.ToUniversalTime().Ticks - DateTime.UnixEpoch.Ticks) / TicksPerMicrosecond;
}
