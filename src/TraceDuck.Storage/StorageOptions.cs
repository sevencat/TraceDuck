namespace TraceDuck.Storage;

/// <summary>遥测存储后端。设计文档 §5.10。</summary>
public enum StorageBackendKind
{
    /// <summary>DuckDB：按 UTC 天分库、库内 96 个 15 分钟分区。适合大数据量的聚合查询。</summary>
    DuckDb,

    /// <summary>SQLite：一天一个文件、一天一张表 + 索引。适合每天几百万条的单机场景。</summary>
    Sqlite,
}

/// <summary>
/// 存储相关配置。设计文档 §14。
/// </summary>
public sealed class StorageOptions
{
    /// <summary>数据根目录；空表示 <c>&lt;exe目录&gt;/data</c>。见 <see cref="TraceDuck.Core.Configuration.DataDirectoryResolver"/>。</summary>
    public string DataDir { get; set; } = string.Empty;

    /// <summary>
    /// 存储后端：<c>duckdb</c>（默认）或 <c>sqlite</c>。设计文档 §5.10。
    /// <para>
    /// 两者数据文件格式不同，切换后旧数据不可读——需要迁移时先把目录下的
    /// <c>telemetry/</c> 与 <c>meta/</c> 备份或清空。
    /// </para>
    /// </summary>
    public string Backend { get; set; } = "duckdb";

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
        if (ResolveBackend() is null)
        {
            throw new ArgumentOutOfRangeException(
                nameof(Backend),
                Backend,
                $"Backend 只支持 {SupportedBackends}，当前值：{Backend}。");
        }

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

    /// <summary>可选后端（用于错误提示）。</summary>
    public const string SupportedBackends = "duckdb、sqlite";

    /// <summary>
    /// 解析 <see cref="Backend"/>；无法识别时返回 <see langword="null"/>。
    /// 大小写与前后空白都不敏感。
    /// </summary>
    public StorageBackendKind? ResolveBackend() => Backend?.Trim().ToLowerInvariant() switch
    {
        "duckdb" or "" or null => StorageBackendKind.DuckDb,
        "sqlite" => StorageBackendKind.Sqlite,
        _ => null,
    };
}
