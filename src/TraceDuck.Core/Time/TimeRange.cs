namespace TraceDuck.Core.Time;

/// <summary>
/// 请求的时间范围，左闭右开 <c>[From, To)</c>。设计文档 §4.1、§8.2、§8.8。
/// </summary>
public readonly record struct TimeRange
{
    private TimeRange(DateTime from, DateTime to)
    {
        From = from;
        To = to;
    }

    public DateTime From { get; }

    public DateTime To { get; }

    public TimeSpan Duration => To - From;

    /// <summary>
    /// 创建并校验范围。要求 <c>from &lt; to</c>，且跨度不超过 <paramref name="maxDays"/> 天。
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">范围非法或超出上限。</exception>
    public static TimeRange Create(DateTime from, DateTime to, int maxDays)
    {
        var f = Partitions.TruncateToMicroseconds(from);
        var t = Partitions.TruncateToMicroseconds(to);

        if (f >= t)
        {
            throw new ArgumentOutOfRangeException(nameof(to), "时间范围的结束时间必须晚于开始时间。");
        }

        if (t - f > TimeSpan.FromDays(maxDays))
        {
            throw new ArgumentOutOfRangeException(
                nameof(to),
                $"时间跨度超过上限 {maxDays} 天，请缩小范围。");
        }

        return new TimeRange(f, t);
    }

    /// <summary>覆盖到的 UTC 日期，按升序。</summary>
    public IEnumerable<DateOnly> Days()
    {
        var day = DateOnly.FromDateTime(From);
        var last = DateOnly.FromDateTime(To.AddTicks(-1));

        for (var current = day; current <= last; current = current.AddDays(1))
        {
            yield return current;
        }
    }

    /// <summary>
    /// 某一天内命中的分区索引，按升序。左闭右开；右端用 <c>To - 1 tick</c> 计算，避免把下一分区算进来。
    /// </summary>
    public IEnumerable<int> PartitionIndexesOf(DateOnly day)
    {
        var dayStart = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var dayEnd = dayStart.AddDays(1);

        var from = From > dayStart ? From : dayStart;
        var to = To < dayEnd ? To : dayEnd;

        if (from >= to)
        {
            yield break;
        }

        var first = Partitions.IndexOf(from);
        var last = Partitions.IndexOf(to.AddTicks(-1));

        for (var index = first; index <= last; index++)
        {
            yield return index;
        }
    }
}
