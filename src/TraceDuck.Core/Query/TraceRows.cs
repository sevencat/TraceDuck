namespace TraceDuck.Core.Query;

/// <summary>
/// 链路列表项（来自 <c>traces</c> 汇总表）。设计文档 §8.4、§9.5。
/// </summary>
/// <param name="TraceId">链路 ID。</param>
/// <param name="RootService">根服务。</param>
/// <param name="RootOperation">根操作。</param>
/// <param name="StartTime">最早开始时间。</param>
/// <param name="EndTime">最晚结束时间。</param>
/// <param name="DurationUs">时间跨度（微秒）。</param>
/// <param name="SpanCount">Span 数。</param>
/// <param name="ErrorCount">错误 Span 数。</param>
/// <param name="HasError">是否有错误。</param>
/// <param name="IsIncomplete">是否缺少根 Span。</param>
public sealed record TraceSummaryRow(
    string TraceId,
    string? RootService,
    string? RootOperation,
    DateTime StartTime,
    DateTime? EndTime,
    long DurationUs,
    long SpanCount,
    long ErrorCount,
    bool HasError,
    bool IsIncomplete);

/// <summary>
/// 链路里的一个 Span（从 Span 分区读出）。设计文档 §8.5。
/// </summary>
/// <param name="TraceId">链路 ID。</param>
/// <param name="SpanId">Span ID。</param>
/// <param name="ParentSpanId">父 Span ID；根为 <see langword="null"/>。</param>
/// <param name="Service">服务名。</param>
/// <param name="Operation">操作名。</param>
/// <param name="Kind">Span 类型。</param>
/// <param name="StartTime">开始时间。</param>
/// <param name="EndTime">结束时间。</param>
/// <param name="DurationUs">耗时（微秒）。</param>
/// <param name="Status">状态。</param>
/// <param name="StatusMessage">状态描述。</param>
/// <param name="Attributes">属性。</param>
/// <param name="Events">事件（JSON 文本）。</param>
public sealed record TraceSpanRow(
    string TraceId,
    string SpanId,
    string? ParentSpanId,
    string Service,
    string Operation,
    string Kind,
    DateTime StartTime,
    DateTime EndTime,
    long DurationUs,
    string Status,
    string? StatusMessage,
    IReadOnlyDictionary<string, string>? Attributes,
    string? Events);

/// <summary>
/// 建树后的扁平行（已带层级，前端直接渲染）。设计文档 §8.5.2。
/// </summary>
/// <param name="SpanId">Span ID。</param>
/// <param name="ParentSpanId">父 Span ID。</param>
/// <param name="Depth">层级（根为 0）。</param>
/// <param name="Path">从根到本节点的 Span ID 路径，用于折叠子树。</param>
/// <param name="Service">服务。</param>
/// <param name="Operation">操作。</param>
/// <param name="Kind">类型。</param>
/// <param name="StartTime">开始时间。</param>
/// <param name="OffsetUs">相对链路起点的偏移（微秒）。</param>
/// <param name="DurationUs">耗时（微秒）。</param>
/// <param name="Status">状态。</param>
/// <param name="StatusMessage">状态描述。</param>
/// <param name="HasError">是否错误。</param>
/// <param name="IsOrphan">父节点缺失（断链）。</param>
/// <param name="HasChildren">是否有子节点。</param>
/// <param name="Attributes">属性。</param>
/// <param name="Events">事件 JSON。</param>
public sealed record TraceTreeRow(
    string SpanId,
    string? ParentSpanId,
    int Depth,
    string Path,
    string Service,
    string Operation,
    string Kind,
    DateTime StartTime,
    long OffsetUs,
    long DurationUs,
    string Status,
    string? StatusMessage,
    bool HasError,
    bool IsOrphan,
    bool HasChildren,
    IReadOnlyDictionary<string, string>? Attributes,
    string? Events);
