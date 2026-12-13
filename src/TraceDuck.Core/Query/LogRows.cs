namespace TraceDuck.Core.Query;

/// <summary>日志列表项（正文为截断预览）。设计文档 §9.3。</summary>
/// <param name="LogId">日志 ID。</param>
/// <param name="Timestamp">事件时间（UTC）。</param>
/// <param name="Level">级别。</param>
/// <param name="Service">服务名。</param>
/// <param name="Environment">环境。</param>
/// <param name="Logger">日志器。</param>
/// <param name="MessagePreview">正文预览（已截断）。</param>
/// <param name="MessageLength">正文完整长度。</param>
/// <param name="HasException">是否有异常堆栈。</param>
/// <param name="TraceId">链路 ID。</param>
/// <param name="SpanId">Span ID。</param>
/// <param name="Attributes">属性。</param>
public sealed record LogListRow(
    Guid LogId,
    DateTime Timestamp,
    string Level,
    string Service,
    string? Environment,
    string? Logger,
    string? MessagePreview,
    int MessageLength,
    bool HasException,
    string? TraceId,
    string? SpanId,
    IReadOnlyDictionary<string, string>? Attributes);

/// <summary>日志详情（完整正文与堆栈）。设计文档 §9.4。</summary>
/// <param name="LogId">日志 ID。</param>
/// <param name="Timestamp">事件时间（UTC）。</param>
/// <param name="ObservedAt">接收时间。</param>
/// <param name="Level">级别。</param>
/// <param name="Service">服务名。</param>
/// <param name="Environment">环境。</param>
/// <param name="Host">主机。</param>
/// <param name="Logger">日志器。</param>
/// <param name="Message">完整正文。</param>
/// <param name="Exception">异常堆栈。</param>
/// <param name="TraceId">链路 ID。</param>
/// <param name="SpanId">Span ID。</param>
/// <param name="Attributes">属性。</param>
/// <param name="Resource">资源属性。</param>
public sealed record LogDetailRow(
    Guid LogId,
    DateTime Timestamp,
    DateTime? ObservedAt,
    string Level,
    string Service,
    string? Environment,
    string? Host,
    string? Logger,
    string? Message,
    string? Exception,
    string? TraceId,
    string? SpanId,
    IReadOnlyDictionary<string, string>? Attributes,
    IReadOnlyDictionary<string, string>? Resource);
