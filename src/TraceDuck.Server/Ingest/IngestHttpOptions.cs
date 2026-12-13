namespace TraceDuck.Server.Ingest;

/// <summary>
/// 接入端的 HTTP 限制与开关。设计文档 §6.5、§14。
/// </summary>
public sealed class IngestHttpOptions
{
    /// <summary>压缩后的请求体上限，默认 16 MB。</summary>
    public long MaxBodyBytes { get; set; } = 16L * 1024 * 1024;

    /// <summary>解压后的请求体上限，默认 64 MB。</summary>
    public long MaxDecompressedBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>每个 Key 每分钟的请求数，默认 2000。</summary>
    public int RequestsPerMinute { get; set; } = 2_000;

    /// <summary>是否启用限流；关闭后仅保留鉴权。</summary>
    public bool RateLimitEnabled { get; set; } = true;

    /// <summary>校验配置。</summary>
    public void Validate()
    {
        if (MaxBodyBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxBodyBytes), MaxBodyBytes, "MaxBodyBytes 必须大于 0。");
        }

        if (MaxDecompressedBytes < MaxBodyBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxDecompressedBytes),
                MaxDecompressedBytes,
                "解压后上限不能小于压缩后上限。");
        }

        if (RequestsPerMinute < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(RequestsPerMinute), RequestsPerMinute, "RequestsPerMinute 必须大于 0。");
        }
    }
}
