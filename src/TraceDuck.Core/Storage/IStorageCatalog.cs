namespace TraceDuck.Core.Storage;

/// <summary>
/// 遥测数据的目录视图：有哪些天、能否关闭或删除。设计文档 §5.7。
/// <para>
/// 接口只暴露"按天管理"的语义，不暴露连接、分区或访问模式，
/// 因此 DuckDB 的日文件与 SQLite 的按天分表都能实现它。
/// </para>
/// </summary>
public interface IStorageCatalog
{
    /// <summary>磁盘上已存在的日期，按升序。</summary>
    IReadOnlyList<DateOnly> ListDays();

    /// <summary>
    /// 关闭某天的存储句柄。仍有借用中的连接时返回 <see langword="false"/>。
    /// </summary>
    Task<bool> TryCloseAsync(DateOnly day, CancellationToken cancellationToken = default);

    /// <summary>
    /// 删除某天的数据（进入回收区，便于误删恢复）。
    /// </summary>
    /// <returns>该天不存在返回 <see langword="false"/>；成功返回 <see langword="true"/>。</returns>
    Task<bool> TryDeleteAsync(DateOnly day, CancellationToken cancellationToken = default);
}
