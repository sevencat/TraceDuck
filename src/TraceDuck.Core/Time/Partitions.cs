namespace TraceDuck.Core.Time;

/// <summary>
/// UTC 日与分区计算。设计文档 §4.1、§5.3、§7.3。
/// <para>
/// 时间一律为 UTC、微秒精度；分区固定 15 分钟，表名形如 <c>logs_1030</c> / <c>spans_1030</c>。
/// </para>
/// </summary>
public static class Partitions
{
    /// <summary>分区跨度（分钟）。v1 固定 15，写入配置后不可变。</summary>
    public const int Minutes = 15;

    /// <summary>每天的分区数量（24 × 60 / 15 = 96）。</summary>
    public const int PerDay = 24 * 60 / Minutes;

    /// <summary>把时间截断到微秒，避免 DuckDB TIMESTAMP 精度带来的相等比较误差。</summary>
    public static DateTime TruncateToMicroseconds(DateTime value)
    {
        var utc = ToUtc(value);
        return new DateTime(utc.Ticks - (utc.Ticks % 10), DateTimeKind.Utc);
    }

    /// <summary>取 UTC 日期部分。</summary>
    public static DateOnly DayOf(DateTime value) => DateOnly.FromDateTime(ToUtc(value));

    /// <summary>当天第几个分区，范围 0 ~ 95。</summary>
    public static int IndexOf(DateTime value)
    {
        var utc = ToUtc(value);
        return (utc.Hour * 60 + utc.Minute) / Minutes;
    }

    /// <summary>分区起始时间（UTC）。</summary>
    public static DateTime StartOfPartition(DateTime value)
    {
        var utc = ToUtc(value);
        return utc.Date.AddMinutes(IndexOf(utc) * Minutes);
    }

    /// <summary>日志分区表名，如 <c>logs_1030</c>。</summary>
    public static string LogTable(DateTime value) => $"logs_{Suffix(value)}";

    /// <summary>Span 分区表名，如 <c>spans_1030</c>。</summary>
    public static string SpanTable(DateTime value) => $"spans_{Suffix(value)}";

    /// <summary>分区后缀 <c>HHmm</c>，为分区起点。</summary>
    public static string Suffix(DateTime value)
    {
        var utc = ToUtc(value);
        var start = utc.Date.AddMinutes(IndexOf(utc) * Minutes);
        return $"{start.Hour:D2}{start.Minute:D2}";
    }

    /// <summary>日文件名，如 <c>data_20261213.duckdb</c>。</summary>
    public static string DayFileName(DateOnly day) => $"data_{day:yyyyMMdd}.duckdb";

    /// <summary>把 <paramref name="value"/> 转成 UTC；<see cref="DateTimeKind.Unspecified"/> 视为 UTC。</summary>
    public static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
