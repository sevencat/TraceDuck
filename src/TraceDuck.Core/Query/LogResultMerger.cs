using System.Globalization;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Time;

namespace TraceDuck.Core.Query;

/// <summary>直方图里一个桶的计数。</summary>
/// <param name="Bucket">桶序号（<c>timestamp_us / bucket_us</c>）。</param>
/// <param name="Total">总数。</param>
/// <param name="Errors">其中 Error/Fatal 的数量。</param>
public readonly record struct HistogramCount(long Bucket, long Total, long Errors);

/// <summary>
/// 单个日文件（一天）的查询部分结果。设计文档 §8.3。
/// <para>
/// DuckDB 按 96 个分区查、SQLite 按一天一张表查，但两边最终都产出这个形状，
/// 交由 <see cref="LogResultMerger"/> 统一归并——这样分页、直方图补桶、facet 合并的
/// 语义只实现一次，不会因为后端不同而漂移。
/// </para>
/// </summary>
public sealed class LogQueryPartial
{
    /// <summary>UTC 日期。</summary>
    public required DateOnly Day { get; init; }

    /// <summary>列表项（含多取的那一条，由归并方决定是否截断）。</summary>
    public IReadOnlyList<LogListRow> Items { get; init; } = [];

    /// <summary>总数；非首页查询时为 0（不重复统计）。</summary>
    public long Total { get; init; }

    /// <summary>直方图计数。</summary>
    public IReadOnlyList<HistogramCount> Histogram { get; init; } = [];

    /// <summary>facet 计数，键为 `service` / `level`。</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<FacetValue>> Facets { get; init; } =
        new Dictionary<string, IReadOnlyList<FacetValue>>();

    /// <summary>该天查询失败的原因；成功为 <see langword="null"/>。</summary>
    public string? Error { get; init; }

    /// <summary>构造一个"该天失败"的部分结果。</summary>
    public static LogQueryPartial Failed(DateOnly day, string error) =>
        new() { Day = day, Error = error };
}

/// <summary>
/// 把各天的部分结果归并成最终响应。设计文档 §8.3.2、§8.3.5。
/// <para>
/// 与存储引擎无关：调用方（DuckDB / SQLite 后端）只负责按天取数，
/// 排序、分页、游标、直方图补空桶、facet 合并都在这里。
/// </para>
/// </summary>
public static class LogResultMerger
{
    /// <summary>
    /// 归并。
    /// </summary>
    /// <param name="partials">各天结果（顺序无关）。</param>
    /// <param name="range">查询窗口，用于确定直方图的桶范围。</param>
    /// <param name="pageSize">每页条数。</param>
    /// <param name="descending">是否按时间倒序。</param>
    /// <param name="bucketMicroseconds">直方图桶宽；0 表示本次不返回直方图。</param>
    /// <param name="facetDimensions">需要合并的维度；空表示不返回 facet。</param>
    /// <param name="scannedUnits">扫描的存储单元数（DuckDB 为分区数，SQLite 为日文件数）。</param>
    /// <param name="durationMs">耗时（毫秒）。</param>
    public static LogSearchResult Merge(
        IReadOnlyList<LogQueryPartial> partials,
        TimeRange range,
        int pageSize,
        bool descending,
        long bucketMicroseconds,
        IReadOnlyList<string> facetDimensions,
        int scannedUnits,
        long durationMs)
    {
        ArgumentNullException.ThrowIfNull(partials);
        ArgumentNullException.ThrowIfNull(facetDimensions);

        var warnings = new List<string>();

        foreach (var partial in partials)
        {
            if (partial.Error is not null)
            {
                warnings.Add($"{partial.Day:yyyyMMdd}：{partial.Error}");
            }
        }

        var merged = partials
            .Where(static p => p.Error is null)
            .SelectMany(static p => p.Items)
            .ToList();

        merged.Sort(descending
            ? static (left, right) => CompareRows(left, right)
            : static (left, right) => CompareRows(right, left));

        var hasMore = merged.Count > pageSize;
        var page = hasMore ? merged.Take(pageSize).ToList() : merged;

        string? nextCursor = null;

        if (hasMore && page.Count > 0)
        {
            var last = page[^1];
            nextCursor = Cursor.Encode(last.Timestamp, last.LogId.ToString("D"));
        }

        var total = partials.Where(static p => p.Error is null).Sum(static p => p.Total);

        return new LogSearchResult
        {
            Items = page,
            Total = total,
            TotalIsExact = true,
            HasMore = hasMore,
            NextCursor = nextCursor,
            Histogram = bucketMicroseconds > 0
                ? MergeHistogram(partials, range, bucketMicroseconds)
                : [],
            Facets = facetDimensions.Count > 0
                ? MergeFacets(partials, facetDimensions)
                : new Dictionary<string, IReadOnlyList<FacetValue>>(),
            ScannedDays = partials
                .Select(static p => p.Day.ToString("yyyyMMdd", CultureInfo.InvariantCulture))
                .ToArray(),
            ScannedPartitions = scannedUnits,
            DurationMs = durationMs,
            Warnings = warnings,
        };
    }

    /// <summary>
    /// 选一个"整齐"的桶宽：1s / 5s / 10s / 30s / 1m / 5m / 10m / 30m / 1h …
    /// </summary>
    public static long ChooseBucketMicroseconds(TimeRange range, int bucketCount)
    {
        var target = range.Duration.TotalMicroseconds / Math.Max(1, bucketCount);
        long[] candidates =
        [
            1_000_000, 5_000_000, 10_000_000, 30_000_000,
            60_000_000, 300_000_000, 600_000_000, 1_800_000_000,
            3_600_000_000, 10_800_000_000, 21_600_000_000, 43_200_000_000,
        ];

        foreach (var candidate in candidates)
        {
            if (candidate >= target)
            {
                return candidate;
            }
        }

        return candidates[^1];
    }

    private static int CompareRows(LogListRow left, LogListRow right)
    {
        var byTime = right.Timestamp.CompareTo(left.Timestamp);

        if (byTime != 0)
        {
            return byTime;
        }

        return string.CompareOrdinal(right.LogId.ToString("D"), left.LogId.ToString("D"));
    }

    private static IReadOnlyList<HistogramBucket> MergeHistogram(
        IReadOnlyList<LogQueryPartial> partials,
        TimeRange range,
        long bucketMicroseconds)
    {
        var merged = new SortedDictionary<long, (long Total, long Errors)>();

        foreach (var partial in partials)
        {
            if (partial.Error is not null)
            {
                continue;
            }

            foreach (var entry in partial.Histogram)
            {
                var current = merged.TryGetValue(entry.Bucket, out var existing) ? existing : (0L, 0L);
                merged[entry.Bucket] = (current.Item1 + entry.Total, current.Item2 + entry.Errors);
            }
        }

        if (merged.Count == 0)
        {
            return [];
        }

        // 桶范围由查询窗口决定，而不是由"有数据的桶"决定：
        // 否则稀疏数据会被压缩成一根宽柱，看不出时间分布（设计文档 §8.3.2 要求补齐空桶）。
        var first = UnixNanos.ToMicroseconds(range.From) / bucketMicroseconds;
        var last = UnixNanos.ToMicroseconds(range.To.AddTicks(-1)) / bucketMicroseconds;
        var result = new List<HistogramBucket>((int)Math.Min(int.MaxValue, last - first + 1));

        for (var bucket = first; bucket <= last; bucket++)
        {
            var value = merged.TryGetValue(bucket, out var entry) ? entry : (0L, 0L);

            var from = DateTime.UnixEpoch.AddTicks(bucket * bucketMicroseconds * 10);
            var to = from.AddTicks(bucketMicroseconds * 10);

            // 桶边界夹到查询窗口内，避免前端画出越界的柱子
            if (from < range.From)
            {
                from = range.From;
            }

            if (to > range.To)
            {
                to = range.To;
            }

            result.Add(new HistogramBucket(from, to, value.Item1, value.Item2));
        }

        return result;
    }

    private static Dictionary<string, IReadOnlyList<FacetValue>> MergeFacets(
        IReadOnlyList<LogQueryPartial> partials,
        IReadOnlyList<string> dimensions)
    {
        var result = new Dictionary<string, IReadOnlyList<FacetValue>>(StringComparer.Ordinal);

        foreach (var dimension in dimensions)
        {
            var counts = new Dictionary<string, long>(StringComparer.Ordinal);

            foreach (var partial in partials)
            {
                if (partial.Error is not null)
                {
                    continue;
                }

                if (!partial.Facets.TryGetValue(dimension, out var values))
                {
                    continue;
                }

                foreach (var value in values)
                {
                    counts[value.Value] = counts.TryGetValue(value.Value, out var current)
                        ? current + value.Count
                        : value.Count;
                }
            }

            result[dimension] = counts
                .OrderByDescending(static pair => pair.Value)
                .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => new FacetValue(pair.Key, pair.Value))
                .ToArray();
        }

        return result;
    }
}
