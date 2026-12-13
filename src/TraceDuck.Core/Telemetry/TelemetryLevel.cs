namespace TraceDuck.Core.Telemetry;

/// <summary>
/// 归一化后的日志级别。设计文档 §4.5。
/// </summary>
public enum TelemetryLevel
{
    /// <summary>OTLP severity 1~4。</summary>
    Trace,

    /// <summary>OTLP severity 5~8。</summary>
    Debug,

    /// <summary>OTLP severity 9~12；未知值默认归到这里。</summary>
    Info,

    /// <summary>OTLP severity 13~16。</summary>
    Warn,

    /// <summary>OTLP severity 17~20。</summary>
    Error,

    /// <summary>OTLP severity 21~24。</summary>
    Fatal,
}

/// <summary>
/// 级别的字符串与 OTLP severity 映射。设计文档 §4.5。
/// </summary>
public static class TelemetryLevels
{
    /// <summary>用于存储与比对的规范名称。</summary>
    public static string ToWireValue(this TelemetryLevel level) => level switch
    {
        TelemetryLevel.Trace => "Trace",
        TelemetryLevel.Debug => "Debug",
        TelemetryLevel.Info => "Info",
        TelemetryLevel.Warn => "Warn",
        TelemetryLevel.Error => "Error",
        TelemetryLevel.Fatal => "Fatal",
        _ => "Info",
    };

    /// <summary>
    /// 解析级别文本（大小写不敏感）。常见别名一并识别：<c>WARNING</c>、<c>CRITICAL</c>、<c>TRACE</c>、<c>VERBOSE</c>。
    /// </summary>
    /// <returns>无法识别时返回 <see cref="TelemetryLevel.Info"/>。</returns>
    public static TelemetryLevel Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return TelemetryLevel.Info;
        }

        return text.Trim().ToUpperInvariant() switch
        {
            "TRACE" or "VERBOSE" => TelemetryLevel.Trace,
            "DEBUG" => TelemetryLevel.Debug,
            "INFO" or "INFORMATION" or "INFORMATIONAL" or "NOTICE" => TelemetryLevel.Info,
            "WARN" or "WARNING" => TelemetryLevel.Warn,
            "ERROR" or "ERR" => TelemetryLevel.Error,
            "FATAL" or "CRITICAL" or "CRIT" or "ALERT" or "EMERGENCY" => TelemetryLevel.Fatal,
            _ => TelemetryLevel.Info,
        };
    }

    /// <summary>
    /// 按 OTLP <c>severity_number</c> 映射：1-4 Trace，5-8 Debug，9-12 Info，13-16 Warn，17-20 Error，21-24 Fatal。
    /// 0 与越界值归为 <see cref="TelemetryLevel.Info"/>。
    /// </summary>
    public static TelemetryLevel FromOtlpSeverity(long severityNumber) => severityNumber switch
    {
        >= 1 and <= 4 => TelemetryLevel.Trace,
        >= 5 and <= 8 => TelemetryLevel.Debug,
        >= 9 and <= 12 => TelemetryLevel.Info,
        >= 13 and <= 16 => TelemetryLevel.Warn,
        >= 17 and <= 20 => TelemetryLevel.Error,
        >= 21 and <= 24 => TelemetryLevel.Fatal,
        _ => TelemetryLevel.Info,
    };

    /// <summary>
    /// 解析 OTLP JSON 中的 <c>severityNumber</c>：既可能是数字，也可能是 <c>SEVERITY_NUMBER_INFO</c> 这类枚举名。
    /// </summary>
    public static TelemetryLevel FromOtlpSeverityName(string? name, long? number)
    {
        if (number.HasValue)
        {
            return FromOtlpSeverity(number.Value);
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return TelemetryLevel.Info;
        }

        var suffix = name.Trim().ToUpperInvariant();
        const string prefix = "SEVERITY_NUMBER_";
        if (suffix.StartsWith(prefix, StringComparison.Ordinal))
        {
            suffix = suffix[prefix.Length..];
        }

        return suffix switch
        {
            "TRACE" or "TRACE2" or "TRACE3" or "TRACE4" => TelemetryLevel.Trace,
            "DEBUG" or "DEBUG2" or "DEBUG3" or "DEBUG4" => TelemetryLevel.Debug,
            "INFO" or "INFO2" or "INFO3" or "INFO4" => TelemetryLevel.Info,
            "WARN" or "WARN2" or "WARN3" or "WARN4" => TelemetryLevel.Warn,
            "ERROR" or "ERROR2" or "ERROR3" or "ERROR4" => TelemetryLevel.Error,
            "FATAL" or "FATAL2" or "FATAL3" or "FATAL4" => TelemetryLevel.Fatal,
            _ => TelemetryLevel.Info,
        };
    }
}
