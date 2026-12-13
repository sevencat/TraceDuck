namespace TraceDuck.Core.Storage;

/// <summary>
/// 日文件状态。设计文档 §5.2、§5.5.1。
/// </summary>
public enum DayFileStatus
{
    /// <summary>正在写入（或今天）。</summary>
    Active,

    /// <summary>已封存，只读。</summary>
    Closed,

    /// <summary>正在被保留任务删除。</summary>
    Deleting,

    /// <summary>WAL 恢复失败或文件损坏，等待人工处理。</summary>
    Unreadable,
}

/// <summary>
/// 日文件注册表记录。计数字段由写入者增量维护，允许小幅偏差（§5.2 注）。
/// </summary>
public sealed record DayFileRecord
{
    /// <summary>UTC 日期。</summary>
    public required DateOnly Day { get; init; }

    /// <summary>文件名，如 <c>data_20261213.duckdb</c>。</summary>
    public required string FileName { get; init; }

    /// <summary>状态。</summary>
    public DayFileStatus Status { get; init; } = DayFileStatus.Active;

    /// <summary>分区粒度（分钟）。</summary>
    public int PartitionMinutes { get; init; } = 15;

    /// <summary>文件结构版本。</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>日志条数（近似）。</summary>
    public long LogCount { get; init; }

    /// <summary>Span 条数（近似）。</summary>
    public long SpanCount { get; init; }

    /// <summary>Trace 条数（近似）。</summary>
    public long TraceCount { get; init; }

    /// <summary>文件字节数。</summary>
    public long? SizeBytes { get; init; }

    /// <summary>最早数据时间（UTC）。</summary>
    public DateTime? MinTime { get; init; }

    /// <summary>最晚数据时间（UTC）。</summary>
    public DateTime? MaxTime { get; init; }

    /// <summary>创建时间（UTC）。</summary>
    public DateTime? CreatedAt { get; init; }

    /// <summary>封存时间（UTC）。</summary>
    public DateTime? ClosedAt { get; init; }

    /// <summary>状态与数据库中的字符串互转。</summary>
    public static string ToDbValue(DayFileStatus status) => status switch
    {
        DayFileStatus.Active => "active",
        DayFileStatus.Closed => "closed",
        DayFileStatus.Deleting => "deleting",
        DayFileStatus.Unreadable => "unreadable",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "未知的日文件状态。"),
    };

    /// <summary>解析数据库中的状态字符串；未知值视为 <see cref="DayFileStatus.Unreadable"/>。</summary>
    public static DayFileStatus FromDbValue(string? value) => value switch
    {
        "active" => DayFileStatus.Active,
        "closed" => DayFileStatus.Closed,
        "deleting" => DayFileStatus.Deleting,
        "unreadable" => DayFileStatus.Unreadable,
        _ => DayFileStatus.Unreadable,
    };
}
