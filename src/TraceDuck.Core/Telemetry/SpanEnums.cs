namespace TraceDuck.Core.Telemetry;

/// <summary>OTLP <c>span.kind</c>。设计文档 §4.5。</summary>
public enum SpanKind
{
    Unspecified,
    Internal,
    Server,
    Client,
    Producer,
    Consumer,
}

/// <summary>OTLP <c>status.code</c>。设计文档 §4.5。</summary>
public enum SpanStatus
{
    Unset,
    Ok,
    Error,
}

/// <summary>Span 枚举与 OTLP 数字 / 枚举名的映射。</summary>
public static class SpanEnums
{
    /// <summary>kind 的规范名称（写入 Span 表）。</summary>
    public static string ToWireValue(this SpanKind kind) => kind switch
    {
        SpanKind.Internal => "Internal",
        SpanKind.Server => "Server",
        SpanKind.Client => "Client",
        SpanKind.Producer => "Producer",
        SpanKind.Consumer => "Consumer",
        _ => "Unspecified",
    };

    /// <summary>status 的规范名称（写入 Span 表）。</summary>
    public static string ToWireValue(this SpanStatus status) => status switch
    {
        SpanStatus.Ok => "Ok",
        SpanStatus.Error => "Error",
        _ => "Unset",
    };

    /// <summary>OTLP <c>span.kind</c>：0~5。</summary>
    public static SpanKind KindFromOtlp(long value) => value switch
    {
        1 => SpanKind.Internal,
        2 => SpanKind.Server,
        3 => SpanKind.Client,
        4 => SpanKind.Producer,
        5 => SpanKind.Consumer,
        _ => SpanKind.Unspecified,
    };

    /// <summary>OTLP <c>status.code</c>：0~2。</summary>
    public static SpanStatus StatusFromOtlp(long value) => value switch
    {
        1 => SpanStatus.Ok,
        2 => SpanStatus.Error,
        _ => SpanStatus.Unset,
    };

    /// <summary>解析 OTLP JSON 的 kind：数字或 <c>SPAN_KIND_SERVER</c> 这类枚举名。</summary>
    public static SpanKind KindFromName(string? name, long? number)
    {
        if (number.HasValue)
        {
            return KindFromOtlp(number.Value);
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return SpanKind.Unspecified;
        }

        var value = name.Trim().ToUpperInvariant();
        const string prefix = "SPAN_KIND_";
        if (value.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = value[prefix.Length..];
        }

        return value switch
        {
            "INTERNAL" => SpanKind.Internal,
            "SERVER" => SpanKind.Server,
            "CLIENT" => SpanKind.Client,
            "PRODUCER" => SpanKind.Producer,
            "CONSUMER" => SpanKind.Consumer,
            _ => SpanKind.Unspecified,
        };
    }

    /// <summary>解析 OTLP JSON 的 status.code：数字或 <c>STATUS_CODE_ERROR</c> 这类枚举名。</summary>
    public static SpanStatus StatusFromName(string? name, long? number)
    {
        if (number.HasValue)
        {
            return StatusFromOtlp(number.Value);
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return SpanStatus.Unset;
        }

        var value = name.Trim().ToUpperInvariant();
        const string prefix = "STATUS_CODE_";
        if (value.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = value[prefix.Length..];
        }

        return value switch
        {
            "OK" => SpanStatus.Ok,
            "ERROR" => SpanStatus.Error,
            _ => SpanStatus.Unset,
        };
    }
}
