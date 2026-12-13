namespace TraceDuck.Ingest.Pipeline;

/// <summary>
/// 接入管线配置。设计文档 §7.1、§7.2、§14。
/// </summary>
public sealed class IngestOptions
{
    /// <summary>每个信号的队列容量（条），默认 100,000。</summary>
    public int ChannelCapacity { get; set; } = 100_000;

    /// <summary>每批条数上限，默认 2,000。</summary>
    public int BatchSize { get; set; } = 2_000;

    /// <summary>攒批最长等待（毫秒），默认 1,000。</summary>
    public int FlushIntervalMs { get; set; } = 1_000;

    /// <summary>spool 目录；为空表示失败批次直接丢弃（只计数）。</summary>
    public string SpoolDirectory { get; set; } = string.Empty;

    /// <summary>spool 总大小上限（字节），默认 2 GB。</summary>
    public long SpoolMaxBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary>单批写入失败后的重试次数，默认 3。</summary>
    public int WriteRetries { get; set; } = 3;

    /// <summary>校验配置。</summary>
    public void Validate()
    {
        if (ChannelCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(ChannelCapacity), ChannelCapacity, "ChannelCapacity 必须大于 0。");
        }

        if (BatchSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(BatchSize), BatchSize, "BatchSize 必须大于 0。");
        }

        if (FlushIntervalMs < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(FlushIntervalMs), FlushIntervalMs, "FlushIntervalMs 必须大于 0。");
        }

        if (SpoolMaxBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(SpoolMaxBytes), SpoolMaxBytes, "SpoolMaxBytes 不能为负数。");
        }

        if (WriteRetries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(WriteRetries), WriteRetries, "WriteRetries 不能为负数。");
        }
    }
}
