using TraceDuck.Core.Time;

namespace TraceDuck.Core.Telemetry;

/// <summary>
/// 归一化后的日志条目，对应日文件里的 <c>logs_HHmm</c>。设计文档 §5.3.2、§6.2。
/// </summary>
public sealed record LogEntry
{
    /// <summary>服务端生成的 UUIDv7，用于稳定分页与详情定位。</summary>
    public required Guid LogId { get; init; }

    /// <summary>事件时间（UTC，微秒精度）。</summary>
    public required DateTime Timestamp { get; init; }

    /// <summary>服务端接收时间（UTC）；来源未提供时为 <see langword="null"/>。</summary>
    public DateTime? ObservedAt { get; init; }

    /// <summary>服务名，缺失时为 <c>unknown_service</c>。</summary>
    public required string ServiceName { get; init; }

    /// <summary>部署环境。</summary>
    public string? Environment { get; init; }

    /// <summary>主机名或实例 ID。</summary>
    public string? HostName { get; init; }

    /// <summary>日志器 / OTLP scope 名。</summary>
    public string? LoggerName { get; init; }

    /// <summary>归一化级别。</summary>
    public required TelemetryLevel Level { get; init; }

    /// <summary>渲染后的正文。</summary>
    public string? Message { get; init; }

    /// <summary>异常堆栈。</summary>
    public string? Exception { get; init; }

    /// <summary>关联链路 ID（32 位小写十六进制）。</summary>
    public string? TraceId { get; init; }

    /// <summary>关联 Span ID（16 位小写十六进制）。</summary>
    public string? SpanId { get; init; }

    /// <summary>其余结构化属性（值已字符串化）。</summary>
    public Dictionary<string, string>? Attributes { get; init; }

    /// <summary>资源属性（<c>service.name</c> 等已提取的除外）。</summary>
    public Dictionary<string, string>? Resource { get; init; }

    /// <summary>该条目所属的 UTC 日。</summary>
    public DateOnly Day => Partitions.DayOf(Timestamp);

    /// <summary>该条目所属的分区表名，如 <c>logs_1030</c>。</summary>
    public string PartitionTable => Partitions.LogTable(Timestamp);
}
