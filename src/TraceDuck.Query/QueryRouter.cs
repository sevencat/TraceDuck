using TraceDuck.Core.Time;
using TraceDuck.Storage;

namespace TraceDuck.Query;

/// <summary>一次查询要命中的日文件与分区。</summary>
/// <param name="Day">UTC 日期。</param>
/// <param name="PartitionIndexes">命中的分区索引（0~95）。</param>
public sealed record QueryTarget(DateOnly Day, IReadOnlyList<int> PartitionIndexes);

/// <summary>
/// 查询路由：把时间窗解析成"日文件 + 分区"集合。设计文档 §8.2。
/// <para>
/// 只返回磁盘上确实存在的日文件；未命中的天直接跳过，不打开文件。
/// </para>
/// </summary>
public sealed class QueryRouter
{
    private readonly DayFileManager _dayFiles;

    public QueryRouter(DayFileManager dayFiles)
    {
        ArgumentNullException.ThrowIfNull(dayFiles);

        _dayFiles = dayFiles;
    }

    /// <summary>
    /// 解析目标集合，按日期升序。
    /// </summary>
    public IReadOnlyList<QueryTarget> Resolve(TimeRange range)
    {
        var existing = _dayFiles.ListDayFiles();
        var targets = new List<QueryTarget>(existing.Count);

        foreach (var day in range.Days())
        {
            if (!existing.Contains(day))
            {
                continue;
            }

            var partitions = range.PartitionIndexesOf(day).ToArray();

            if (partitions.Length == 0)
            {
                continue;
            }

            targets.Add(new QueryTarget(day, partitions));
        }

        return targets;
    }

    /// <summary>
    /// 以只读方式打开某天的日文件；不存在返回 <see langword="null"/>。
    /// </summary>
    public Task<DayFileHandle?> OpenAsync(QueryTarget target, CancellationToken cancellationToken) =>
        _dayFiles.TryOpenForReadAsync(target.Day, cancellationToken);
}
