namespace TraceDuck.Core.Query;

/// <summary>直方图的一根柱子（时间桶）。</summary>
/// <param name="From">桶起点（UTC）。</param>
/// <param name="To">桶终点（UTC）。</param>
/// <param name="Count">总数。</param>
/// <param name="ErrorCount">其中 Error/Fatal 的数量。</param>
public sealed record HistogramBucket(DateTime From, DateTime To, long Count, long ErrorCount);

/// <summary>facet 的一项。</summary>
/// <param name="Value">取值。</param>
/// <param name="Count">条数。</param>
public sealed record FacetValue(string Value, long Count);

/// <summary>
/// 日志检索结果。设计文档 §8.3、§9.3。
/// <para>
/// 与存储后端无关：DuckDB 与 SQLite 实现都返回这个形状，
/// 因此分页、直方图归并、facet 合并的语义在各后端保持同一口径。
/// </para>
/// </summary>
public sealed class LogSearchResult
{
    /// <summary>列表项。</summary>
    public required IReadOnlyList<LogListRow> Items { get; init; }

    /// <summary>总数；仅第一页统计。</summary>
    public long Total { get; init; }

    /// <summary>总数是否为精确值（跨天时可能略高）。</summary>
    public bool TotalIsExact { get; init; } = true;

    /// <summary>是否还有下一页。</summary>
    public bool HasMore { get; init; }

    /// <summary>下一页游标。</summary>
    public string? NextCursor { get; init; }

    /// <summary>直方图。</summary>
    public IReadOnlyList<HistogramBucket> Histogram { get; init; } = [];

    /// <summary>facet 计数，键为 `service` 或 `level`。</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<FacetValue>> Facets { get; init; } =
        new Dictionary<string, IReadOnlyList<FacetValue>>();

    /// <summary>实际扫描的日文件（yyyyMMdd）。</summary>
    public IReadOnlyList<string> ScannedDays { get; init; } = [];

    /// <summary>实际扫描的分区数。</summary>
    public int ScannedPartitions { get; init; }

    /// <summary>耗时（毫秒）。</summary>
    public long DurationMs { get; init; }

    /// <summary>是否因上限被截断。</summary>
    public bool Truncated { get; init; }

    /// <summary>警告（例如某天文件不可读）。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
