using TraceDuck.Core.Time;

namespace TraceDuck.Core.Query;

/// <summary>
/// 元数据聚合后端（服务名、环境、操作名）。设计文档 §9.7。
/// </summary>
public interface IMetadataQueryStore
{
    /// <summary>
    /// 聚合服务名、环境，可选返回操作名。
    /// </summary>
    /// <param name="range">时间窗。</param>
    /// <param name="withOperations">是否同时聚合操作名（Trace 筛选需要）。</param>
    /// <param name="service">只统计该服务的操作名；为空则统计全部。</param>
    /// <param name="limit">每组最多返回多少个值。</param>
    /// <param name="cancellationToken">取消标记。</param>
    Task<MetadataResult> QueryAsync(
        TimeRange range,
        bool withOperations,
        string? service,
        int limit,
        CancellationToken cancellationToken);
}
