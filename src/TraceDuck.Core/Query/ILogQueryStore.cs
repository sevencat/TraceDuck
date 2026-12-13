using TraceDuck.Core.Time;

namespace TraceDuck.Core.Query;

/// <summary>
/// 日志检索后端。设计文档 §8.3、§9.3。
/// <para>
/// 接口刻意不暴露连接、分区、日文件等存储细节：DuckDB 按 96 个 15 分钟分区实现，
/// SQLite 按一天一张表实现，调用方（端点、前端契约）都只依赖这里的结果形状。
/// </para>
/// </summary>
public interface ILogQueryStore
{
    /// <summary>
    /// 执行一次检索。
    /// </summary>
    /// <param name="range">时间窗（左闭右开）。</param>
    /// <param name="filters">过滤器。</param>
    /// <param name="pageSize">每页条数。</param>
    /// <param name="cursor">游标；<see langword="null"/> 表示第一页。</param>
    /// <param name="descending">是否按时间倒序。</param>
    /// <param name="bucketCount">直方图桶数；0 表示不返回直方图。</param>
    /// <param name="facetDimensions">需要计数的维度（`service` / `level`）。</param>
    /// <param name="cancellationToken">取消标记。</param>
    Task<LogSearchResult> SearchAsync(
        TimeRange range,
        LogQueryFilters filters,
        int pageSize,
        string? cursor,
        bool descending,
        int bucketCount,
        IReadOnlyList<string> facetDimensions,
        CancellationToken cancellationToken);

    /// <summary>
    /// 读取单条日志的完整内容（正文、异常、属性、资源）。
    /// </summary>
    /// <param name="logId">日志 ID。</param>
    /// <param name="timestamp">时间戳，用于定位所在分区或日文件。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>找不到返回 <see langword="null"/>。</returns>
    Task<LogDetailRow?> GetDetailAsync(
        Guid logId,
        DateTime timestamp,
        CancellationToken cancellationToken);
}
