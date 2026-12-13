namespace TraceDuck.Core.Telemetry;

/// <summary>
/// 接入侧的字段长度与体积上限。设计文档 §6.5。
/// <para>
/// 超限一律截断并计数，不拒绝整条记录——排障场景下“半条日志”也比“什么都没有”有用。
/// </para>
/// </summary>
public sealed class TelemetryLimits
{
    /// <summary>日志正文最大字符数，默认 64 KB。</summary>
    public int MaxMessageChars { get; set; } = 64 * 1024;

    /// <summary>异常堆栈最大字符数，默认 256 KB。</summary>
    public int MaxExceptionChars { get; set; } = 256 * 1024;

    /// <summary>单个属性键最大字符数。</summary>
    public int MaxAttributeKeyChars { get; set; } = 128;

    /// <summary>单个属性值最大字符数。</summary>
    public int MaxAttributeValueChars { get; set; } = 4096;

    /// <summary>单条记录全部属性的序列化体积上限（字节），默认 32 KB。</summary>
    public int MaxAttributesBytes { get; set; } = 32 * 1024;

    /// <summary>单个 Span 保留的事件数上限。</summary>
    public int MaxSpanEvents { get; set; } = 64;

    /// <summary>私有 JSON 接口单次请求的最大条数。</summary>
    public int MaxItemsPerRequest { get; set; } = 1000;

    /// <summary>OTLP 单次请求的最大记录数。</summary>
    public int MaxOtlpRecordsPerRequest { get; set; } = 20_000;

    /// <summary>默认实例（各字段取默认值）。</summary>
    public static TelemetryLimits Default { get; } = new();
}
