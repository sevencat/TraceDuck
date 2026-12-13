namespace TraceDuck.Core.Query;

/// <summary>一个元数据取值及其条数。</summary>
/// <param name="Name">取值。</param>
/// <param name="Count">条数。</param>
public sealed record MetadataValue(string Name, long Count);

/// <summary>元数据聚合结果。与存储后端无关。</summary>
public sealed class MetadataResult
{
    /// <summary>服务列表（按条数降序）。</summary>
    public IReadOnlyList<MetadataValue> Services { get; init; } = [];

    /// <summary>环境列表（按条数降序）。</summary>
    public IReadOnlyList<MetadataValue> Environments { get; init; } = [];

    /// <summary>操作名列表（按条数降序）。</summary>
    public IReadOnlyList<MetadataValue> Operations { get; init; } = [];

    /// <summary>扫描的日文件。</summary>
    public IReadOnlyList<string> ScannedDays { get; init; } = [];

    /// <summary>耗时（毫秒）。</summary>
    public long DurationMs { get; init; }

    /// <summary>警告。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
