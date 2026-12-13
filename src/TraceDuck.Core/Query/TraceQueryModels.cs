namespace TraceDuck.Core.Query;

/// <summary>
/// 链路检索的过滤器。设计文档 §8.1、§8.4。
/// </summary>
public sealed class TraceQueryFilters
{
    /// <summary>根服务名（精确）。</summary>
    public string? RootService { get; init; }

    /// <summary>根操作名（精确）。</summary>
    public string? RootOperation { get; init; }

    /// <summary>最小耗时（微秒）。</summary>
    public long? MinDurationUs { get; init; }

    /// <summary>仅看有错误的链路。</summary>
    public bool OnlyError { get; init; }

    /// <summary>Tag 过滤（键 + 值 + 操作符）；v1 只支持 eq。</summary>
    public AttributeFilter? Tag { get; init; }
}

/// <summary>
/// 链路详情。设计文档 §8.5.3、§9.6。
/// </summary>
public sealed class TraceDetailResult
{
    /// <summary>链路 ID。</summary>
    public required string TraceId { get; init; }

    /// <summary>最早开始时间。</summary>
    public DateTime StartTime { get; init; }

    /// <summary>最晚结束时间。</summary>
    public DateTime? EndTime { get; init; }

    /// <summary>总跨度（微秒）；恒为正。</summary>
    public long TotalDurationUs { get; init; }

    /// <summary>根服务。</summary>
    public string? RootService { get; init; }

    /// <summary>根操作。</summary>
    public string? RootOperation { get; init; }

    /// <summary>Span 数（去重后）。</summary>
    public long SpanCount { get; init; }

    /// <summary>错误 Span 数。</summary>
    public long ErrorCount { get; init; }

    /// <summary>涉及的服务（去重、升序）。</summary>
    public IReadOnlyList<string> Services { get; init; } = [];

    /// <summary>是否缺少根 Span。</summary>
    public bool Incomplete { get; init; }

    /// <summary>孤儿 Span 数（父节点不存在）。</summary>
    public int OrphanCount { get; init; }

    /// <summary>是否因上限被截断。</summary>
    public bool Truncated { get; init; }

    /// <summary>警告。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>已建树的扁平 Span 列表。</summary>
    public IReadOnlyList<TraceTreeRow> Spans { get; init; } = [];

    /// <summary>关联日志（截断预览）。</summary>
    public IReadOnlyList<LogListRow> Logs { get; init; } = [];

    /// <summary>日志是否被截断。</summary>
    public bool LogsTruncated { get; init; }
}

/// <summary>
/// 链路列表结果。
/// </summary>
public sealed class TraceSearchResult
{
    /// <summary>列表项。</summary>
    public required IReadOnlyList<TraceSummaryRow> Items { get; init; }

    /// <summary>总数；跨天或带 Tag 过滤时可能不精确。</summary>
    public long Total { get; init; }

    /// <summary>总数是否精确。</summary>
    public bool TotalIsExact { get; init; } = true;

    /// <summary>是否还有下一页。</summary>
    public bool HasMore { get; init; }

    /// <summary>下一页游标。</summary>
    public string? NextCursor { get; init; }

    /// <summary>扫描的日文件。</summary>
    public IReadOnlyList<string> ScannedDays { get; init; } = [];

    /// <summary>耗时（毫秒）。</summary>
    public long DurationMs { get; init; }

    /// <summary>警告。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
