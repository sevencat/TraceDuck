using TraceDuck.Core.Telemetry;

namespace TraceDuck.Core.Ingest;

/// <summary>
/// 一批 Span 聚合出的单条 Trace 汇总，对应日文件里的 <c>traces</c> 一行。设计文档 §5.3.4、§7.4。
/// </summary>
/// <param name="TraceId">链路 ID。</param>
/// <param name="RootSpanId">根 Span ID；本批未见根时为 <see langword="null"/>。</param>
/// <param name="RootService">根 Span 的服务名。</param>
/// <param name="RootOperation">根 Span 的操作名。</param>
/// <param name="StartTime">本批已知的最早开始时间。</param>
/// <param name="EndTime">本批已知的最晚结束时间。</param>
/// <param name="SpanCount">本批 Span 数（已按 <c>span_id</c> 去重）。</param>
/// <param name="ErrorCount">本批错误 Span 数。</param>
/// <param name="HasError">是否有错误 Span。</param>
/// <param name="IsIncomplete">本批是否缺少根 Span。</param>
public readonly record struct TraceAggregate(
    string TraceId,
    string? RootSpanId,
    string? RootService,
    string? RootOperation,
    DateTime StartTime,
    DateTime EndTime,
    long SpanCount,
    long ErrorCount,
    bool HasError,
    bool IsIncomplete)
{
    /// <summary>时间跨度（微秒），恒为非负。</summary>
    public long DurationUs
    {
        get
        {
            var span = EndTime - StartTime;
            return span <= TimeSpan.Zero ? 0 : (long)span.TotalMicroseconds;
        }
    }
}
