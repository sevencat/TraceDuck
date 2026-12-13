using TraceDuck.Core.Telemetry;

namespace TraceDuck.Core.Ingest;

/// <summary>
/// 写入落地的抽象。设计文档 §7.4。
/// <para>
/// 实现必须是线程安全的；调用方（管线）可能并发提交日志与 Span 两条通道。
/// </para>
/// </summary>
public interface ITelemetrySink
{
    /// <summary>写入一批日志。</summary>
    Task WriteLogsAsync(IReadOnlyList<LogEntry> batch, CancellationToken cancellationToken);

    /// <summary>写入一批 Span，并同步维护当天的 <c>traces</c> 汇总。</summary>
    Task WriteSpansAsync(IReadOnlyList<SpanEntry> batch, CancellationToken cancellationToken);
}
