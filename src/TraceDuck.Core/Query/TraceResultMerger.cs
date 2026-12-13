using System.Globalization;
using TraceDuck.Core.Time;

namespace TraceDuck.Core.Query;

/// <summary>单个日文件的链路列表部分结果。</summary>
public sealed class TraceQueryPartial
{
    /// <summary>UTC 日期。</summary>
    public required DateOnly Day { get; init; }

    /// <summary>列表项（含多取的那一条，由归并方截断）。</summary>
    public IReadOnlyList<TraceSummaryRow> Items { get; init; } = [];

    /// <summary>该天失败的原因；成功为 <see langword="null"/>。</summary>
    public string? Error { get; init; }

    /// <summary>构造"该天失败"的部分结果。</summary>
    public static TraceQueryPartial Failed(DateOnly day, string error) => new() { Day = day, Error = error };
}

/// <summary>
/// 把各天的链路列表归并成最终响应。设计文档 §8.4。
/// <para>
/// 与存储引擎无关：跨天合并同一 trace、排序、分页、游标都在这里，
/// 因此 DuckDB 与 SQLite 两个后端的链路列表语义一致。
/// </para>
/// </summary>
public static class TraceResultMerger
{
    /// <summary>
    /// 归并。
    /// </summary>
    /// <param name="partials">各天结果（顺序无关）。</param>
    /// <param name="pageSize">每页条数。</param>
    /// <param name="descending">是否按开始时间倒序。</param>
    /// <param name="totalIsExact">总数是否精确（跨天或有 Tag 过滤时为 false）。</param>
    /// <param name="warnings">已有的警告（会追加失败天的原因）。</param>
    public static TraceSearchResult Merge(
        IReadOnlyList<TraceQueryPartial> partials,
        int pageSize,
        bool descending,
        bool totalIsExact,
        IEnumerable<string>? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(partials);

        var allWarnings = warnings?.ToList() ?? [];

        foreach (var partial in partials)
        {
            if (partial.Error is not null)
            {
                allWarnings.Add($"{partial.Day:yyyyMMdd}：{partial.Error}");
            }
        }

        // 跨天合并：同一 trace 可能在两个日文件各有一行
        var merged = new Dictionary<string, TraceSummaryRow>(StringComparer.Ordinal);

        foreach (var partial in partials)
        {
            if (partial.Error is not null)
            {
                continue;
            }

            foreach (var row in partial.Items)
            {
                merged[row.TraceId] = merged.TryGetValue(row.TraceId, out var existing)
                    ? MergeSummary(existing, row)
                    : row;
            }
        }

        var ordered = merged.Values.ToList();

        ordered.Sort(descending
            ? static (left, right) => CompareRows(right, left)
            : static (left, right) => CompareRows(left, right));

        var hasMore = ordered.Count > pageSize;
        var page = hasMore ? ordered.Take(pageSize).ToList() : ordered;

        string? nextCursor = null;

        if (hasMore && page.Count > 0)
        {
            var last = page[^1];
            nextCursor = Cursor.Encode(last.StartTime, last.TraceId);
        }

        return new TraceSearchResult
        {
            Items = page,
            // 跨天时同一 trace 被合并，总数按合并后去重计数
            Total = merged.Count,
            TotalIsExact = totalIsExact,
            HasMore = hasMore,
            NextCursor = nextCursor,
            ScannedDays = partials
                .Select(static p => p.Day.ToString("yyyyMMdd", CultureInfo.InvariantCulture))
                .ToArray(),
            Warnings = allWarnings,
        };
    }

    /// <summary>跨天同 trace 合并：时间取并集、计数累加、错误取或、完整性取与。</summary>
    public static TraceSummaryRow MergeSummary(TraceSummaryRow left, TraceSummaryRow right)
    {
        var start = left.StartTime <= right.StartTime ? left.StartTime : right.StartTime;
        var end = (left.EndTime, right.EndTime) switch
        {
            (null, null) => (DateTime?)null,
            (null, { } r) => r,
            ({ } l, null) => l,
            ({ } l, { } r) => l >= r ? l : r,
        };

        return new TraceSummaryRow(
            left.TraceId,
            left.RootService ?? right.RootService,
            left.RootOperation ?? right.RootOperation,
            start,
            end,
            end is null ? Math.Max(left.DurationUs, right.DurationUs) : (long)Math.Max(0, (end.Value - start).TotalMicroseconds),
            left.SpanCount + right.SpanCount,
            left.ErrorCount + right.ErrorCount,
            left.HasError || right.HasError,
            left.IsIncomplete && right.IsIncomplete);
    }

    /// <summary>按开始时间、再按 trace_id 升序比较。</summary>
    public static int CompareRows(TraceSummaryRow left, TraceSummaryRow right)
    {
        var byTime = left.StartTime.CompareTo(right.StartTime);

        return byTime != 0 ? byTime : string.CompareOrdinal(left.TraceId, right.TraceId);
    }
}
