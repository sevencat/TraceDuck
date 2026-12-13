using TraceDuck.Core.Time;

namespace TraceDuck.Core.Query;

/// <summary>
/// 链路查询后端。设计文档 §8.4 ~ §8.6。
/// <para>
/// 与 <see cref="ILogQueryStore"/> 同理：建树、孤儿根兜底等逻辑留在
/// <c>TraceTreeBuilder</c>，后端只负责把汇总、Span、关联日志取回来。
/// </para>
/// </summary>
public interface ITraceQueryStore
{
    /// <summary>检索链路列表。</summary>
    /// <param name="range">时间窗。</param>
    /// <param name="filters">过滤器。</param>
    /// <param name="pageSize">每页条数。</param>
    /// <param name="cursor">游标。</param>
    /// <param name="descending">是否按开始时间倒序。</param>
    /// <param name="cancellationToken">取消标记。</param>
    Task<TraceSearchResult> SearchAsync(
        TimeRange range,
        TraceQueryFilters filters,
        int pageSize,
        string? cursor,
        bool descending,
        CancellationToken cancellationToken);

    /// <summary>读取链路详情；找不到返回 <see langword="null"/>。</summary>
    /// <param name="traceId">链路 ID。</param>
    /// <param name="from">可选的加速提示起点。</param>
    /// <param name="to">可选的加速提示终点。</param>
    /// <param name="retentionDays">保留期（用于兜底扫描）。</param>
    /// <param name="cancellationToken">取消标记。</param>
    Task<TraceDetailResult?> GetDetailAsync(
        string traceId,
        DateTime? from,
        DateTime? to,
        int retentionDays,
        CancellationToken cancellationToken);
}
