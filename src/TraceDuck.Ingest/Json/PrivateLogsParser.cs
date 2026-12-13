using System.Globalization;
using System.Text.Json;
using TraceDuck.Core.Telemetry;

namespace TraceDuck.Ingest.Json;

/// <summary>
/// 私有 JSON 批量日志接口的解析。设计文档 §6.4。
/// <para>
/// 载荷形如：
/// <code>
/// {
///   "defaults": { "service": "order-api", "environment": "prod", "host": "h1", "logger": "OrderService" },
///   "items": [
///     { "timestamp": "2026-12-13T10:15:30.123Z", "level": "Error", "message": "...",
///       "traceId": "...", "spanId": "...", "exception": "...", "attributes": { "order.id": "ORD-1" } }
///   ]
/// }
/// </code>
/// </para>
/// </summary>
public static class PrivateLogsParser
{
    /// <summary>解析请求体。</summary>
    public static ParseResult<LogEntry> Parse(ReadOnlySpan<byte> payload, TelemetryLimits? limits = null)
    {
        var effectiveLimits = limits ?? TelemetryLimits.Default;
        var result = new ParseResult<LogEntry>();

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload.ToArray());
        }
        catch (JsonException ex)
        {
            result.Reject(0, "malformed JSON: " + ex.Message);
            return result;
        }

        using (document)
        {
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                result.Reject(0, "body must be a JSON object");
                return result;
            }

            var defaults = ReadDefaults(root, effectiveLimits);

            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                result.Reject(0, "items must be an array");
                return result;
            }

            var index = 0;

            foreach (var item in items.EnumerateArray())
            {
                var currentIndex = index++;

                if (index > effectiveLimits.MaxItemsPerRequest)
                {
                    result.Reject(currentIndex, $"more than {effectiveLimits.MaxItemsPerRequest} items");
                    continue;
                }

                ReadItem(item, defaults, effectiveLimits, result, currentIndex);
            }
        }

        return result;
    }

    private static void ReadItem(
        JsonElement item,
        Defaults defaults,
        TelemetryLimits limits,
        ParseResult<LogEntry> result,
        int index)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            result.Reject(index, "item must be an object");
            return;
        }

        var timestamp = ReadTimestamp(item)
                        ?? defaults.Timestamp
                        ?? DateTime.UtcNow;

        var attributes = new AttributeBuilder(limits);

        if (item.TryGetProperty("attributes", out var attributesElement)
            && attributesElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in attributesElement.EnumerateObject())
            {
                attributes.Add(property.Name, ScalarToString(property.Value));
            }
        }

        result.AddTruncated(attributes.TruncatedCount);

        result.Items.Add(new LogEntry
        {
            LogId = UuidV7.NewGuid(timestamp),
            Timestamp = timestamp,
            ObservedAt = DateTime.UtcNow,
            ServiceName = FirstNonEmpty(ReadString(item, "service"), defaults.Service) ?? ResourceInfoPlaceholder,
            Environment = FirstNonEmpty(ReadString(item, "environment"), defaults.Environment),
            HostName = FirstNonEmpty(ReadString(item, "host"), defaults.Host),
            LoggerName = FirstNonEmpty(ReadString(item, "logger"), defaults.Logger),
            Level = TelemetryLevels.Parse(ReadString(item, "level")),
            Message = Otlp.OtlpProto.Truncate(ReadString(item, "message"), limits.MaxMessageChars),
            Exception = Otlp.OtlpProto.Truncate(ReadString(item, "exception"), limits.MaxExceptionChars),
            TraceId = TelemetryIds.NormalizeTraceId(ReadString(item, "traceId")),
            SpanId = TelemetryIds.NormalizeSpanId(ReadString(item, "spanId")),
            Attributes = attributes.Build(),
            Resource = defaults.Resource,
        });
    }

    private const string ResourceInfoPlaceholder = "unknown_service";

    private static Defaults ReadDefaults(JsonElement root, TelemetryLimits limits)
    {
        if (!root.TryGetProperty("defaults", out var defaults) || defaults.ValueKind != JsonValueKind.Object)
        {
            return new Defaults(null, null, null, null, null, null);
        }

        var resource = new AttributeBuilder(limits);

        if (defaults.TryGetProperty("resource", out var resourceElement)
            && resourceElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in resourceElement.EnumerateObject())
            {
                resource.Add(property.Name, ScalarToString(property.Value));
            }
        }

        return new Defaults(
            ReadString(defaults, "service"),
            ReadString(defaults, "environment"),
            ReadString(defaults, "host"),
            ReadString(defaults, "logger"),
            ReadTimestamp(defaults),
            resource.Build());
    }

    private static DateTime? ReadTimestamp(JsonElement element)
    {
        if (!element.TryGetProperty("timestamp", out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String
            && DateTime.TryParse(
                value.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var parsed))
        {
            return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var unixMicroseconds))
        {
            // 数字按 Unix 微秒解释（与存储精度一致）
            return Core.Telemetry.UnixNanos.FromMicroseconds(unixMicroseconds);
        }

        return null;
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ScalarToString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => value.GetRawText(),
    };

    private static string? FirstNonEmpty(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) ? first
        : !string.IsNullOrWhiteSpace(second) ? second
        : null;

    private sealed record Defaults(
        string? Service,
        string? Environment,
        string? Host,
        string? Logger,
        DateTime? Timestamp,
        Dictionary<string, string>? Resource);
}
