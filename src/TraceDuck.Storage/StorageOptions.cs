namespace TraceDuck.Storage;

/// <summary>
/// 存储相关配置。设计文档 §14。
/// </summary>
public sealed class StorageOptions
{
    /// <summary>数据根目录；空表示 <c>&lt;exe目录&gt;/data</c>。见 <see cref="TraceDuck.Core.Configuration.DataDirectoryResolver"/>。</summary>
    public string DataDir { get; set; } = string.Empty;

    /// <summary>保留天数，默认 7（今天 + 前 6 天）。范围 1~365。</summary>
    public int RetentionDays { get; set; } = 7;

    /// <summary>最大磁盘占用；0 表示不限。</summary>
    public long MaxDiskBytes { get; set; }

    /// <summary>晚到数据可写回的历史天数；必须 ≤ <see cref="RetentionDays"/>。</summary>
    public int LateWindowDays { get; set; } = 3;

    /// <summary>日文件从 RW 切回 RO 前的空闲秒数。</summary>
    public int IdleSwitchSeconds { get; set; } = 120;

    /// <summary>DuckDB 内存上限，如 <c>1GB</c>；空表示不设置。</summary>
    public string DuckDbMemoryLimit { get; set; } = "1GB";

    /// <summary>DuckDB 线程数；0 表示自动。</summary>
    public int DuckDbThreads { get; set; }

    /// <summary>校验配置；非法值抛出 <see cref="ArgumentOutOfRangeException"/>。</summary>
    public void Validate()
    {
        if (RetentionDays is < 1 or > 365)
        {
            throw new ArgumentOutOfRangeException(
                nameof(RetentionDays),
                RetentionDays,
                "RetentionDays 必须在 1~365 之间。");
        }

        if (MaxDiskBytes < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxDiskBytes),
                MaxDiskBytes,
                "MaxDiskBytes 不能为负数（0 表示不限）。");
        }

        if (LateWindowDays < 0 || LateWindowDays > RetentionDays)
        {
            throw new ArgumentOutOfRangeException(
                nameof(LateWindowDays),
                LateWindowDays,
                $"LateWindowDays 必须在 0~{RetentionDays}（RetentionDays）之间。");
        }

        if (IdleSwitchSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(IdleSwitchSeconds),
                IdleSwitchSeconds,
                "IdleSwitchSeconds 不能为负数（0 表示立即切换）。");
        }

        if (DuckDbThreads < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(DuckDbThreads),
                DuckDbThreads,
                "DuckDbThreads 不能为负数（0 表示自动）。");
        }
    }
}
