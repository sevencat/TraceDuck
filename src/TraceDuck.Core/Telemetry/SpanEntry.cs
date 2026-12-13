using TraceDuck.Core.Time;

namespace TraceDuck.Core.Telemetry;

/// <summary>
/// 归一化后的 Span，对应日文件里的 <c>spans_HHmm</c>。设计文档 §5.3.3、§6.3。
/// </summary>
public sealed record SpanEntry
{
    /// <summary>trace_id（32 位小写十六进制）。</summary>
    public required string TraceId { get; init; }

    /// <summary>span_id（16 位小写十六进制）。</summary>
    public required string SpanId { get; init; }

    /// <summary>父 Span ID；根 Span 为 <see langword="null"/>（不使用空字符串）。</summary>
    public string? ParentSpanId { get; init; }

    /// <summary>服务名。</summary>
    public required string ServiceName { get; init; }

    /// <summary>部署环境。</summary>
    public string? Environment { get; init; }

    /// <summary>操作名（OTLP span.name）。</summary>
    public required string OperationName { get; init; }

    /// <summary>Span 类型。</summary>
    public SpanKind Kind { get; init; }

    /// <summary>开始时间（UTC，微秒精度）。</summary>
    public required DateTime StartTime { get; init; }

    /// <summary>结束时间（UTC，微秒精度）。</summary>
    public required DateTime EndTime { get; init; }

    /// <summary>耗时（微秒），恒为非负。</summary>
    public long DurationUs { get; init; }

    /// <summary>状态码。</summary>
    public SpanStatus Status { get; init; }

    /// <summary>状态描述。</summary>
    public string? StatusMessage { get; init; }

    /// <summary>OTLP scope 名。</summary>
    public string? ScopeName { get; init; }

    /// <summary>Span 属性（值已字符串化）。</summary>
    public Dictionary<string, string>? Attributes { get; init; }

    /// <summary>Span 事件（含 exception 事件），已序列化为 JSON 数组文本。</summary>
    public string? Events { get; init; }

    /// <summary>资源属性。</summary>
    public Dictionary<string, string>? Resource { get; init; }

    /// <summary>该 Span 所属的 UTC 日（按开始时间）。</summary>
    public DateOnly Day => Partitions.DayOf(StartTime);

    /// <summary>该 Span 所属的分区表名，如 <c>spans_1030</c>。</summary>
    public string PartitionTable => Partitions.SpanTable(StartTime);

    /// <summary>是否为根 Span。</summary>
    public bool IsRoot => ParentSpanId is null;

    /// <summary>是否为错误 Span。</summary>
    public bool HasError => Status == SpanStatus.Error;
}
