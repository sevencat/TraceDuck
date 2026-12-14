namespace TraceDuck.Storage;

/// <summary>遥测存储后端。设计文档 §5.10。</summary>
public enum StorageBackendKind
{
    /// <summary>BLite：一天一个文件、三个类型化集合（logs / spans / traces）。</summary>
    Blite,
}

/// <summary>
/// 存储相关配置。设计文档 §14。
/// </summary>
public sealed class StorageOptions
{
    /// <summary>数据根目录；空表示 <c>&lt;exe目录&gt;/data</c>。见 <see cref="TraceDuck.Core.Configuration.DataDirectoryResolver"/>。</summary>
    public string DataDir { get; set; } = string.Empty;

    /// <summary>
    /// 存储后端：目前只有 <c>blite</c>。设计文档 §5.10。
    /// </summary>
    public string Backend { get; set; } = "blite";

    /// <summary>保留天数，默认 7（今天 + 前 6 天）。范围 1~365。</summary>
    public int RetentionDays { get; set; } = 7;

    /// <summary>最大磁盘占用；0 表示不限。</summary>
    public long MaxDiskBytes { get; set; }

    /// <summary>晚到数据可写回的历史天数；必须 ≤ <see cref="RetentionDays"/>。</summary>
    public int LateWindowDays { get; set; } = 3;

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
    }

    /// <summary>可选后端（用于错误提示）。</summary>
    public const string SupportedBackends = "blite";

    /// <summary>
    /// 解析 <see cref="Backend"/>；无法识别时返回 <see langword="null"/>。
    /// 大小写与前后空白都不敏感。
    /// </summary>
    public StorageBackendKind? ResolveBackend() => Backend?.Trim().ToLowerInvariant() switch
    {
        "blite" or "" or null => StorageBackendKind.Blite,
        _ => null,
    };
}
