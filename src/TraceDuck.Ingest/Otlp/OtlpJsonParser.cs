using System.Globalization;
using System.Text.Json;
using TraceDuck.Core.Telemetry;

namespace TraceDuck.Ingest.Otlp;

/// <summary>
/// OTLP/HTTP 的 JSON 编码解码。设计文档 §6.2、§6.3、§6.6。
/// <para>
/// 与 Protobuf 编码的差异（OTLP 规范）：
/// <list type="bullet">
/// <item><c>int64</c> / <c>uint64</c>（含 <c>*UnixNano</c>）以字符串表示，兼容数字；</item>
/// <item><c>trace_id</c> / <c>span_id</c> 用十六进制字符串，而不是 base64；</item>
/// <item>枚举既可能是数字，也可能是 <c>SEVERITY_NUMBER_INFO</c> 这类名字。</item>
/// </list>
/// </para>
/// </summary>
public static class OtlpJsonParser
{
    /// <summary>解析 OTLP JSON 的 Logs 请求。</summary>
    public static ParseResult<LogEntry> ParseLogs(ReadOnlySpan<byte> payload, TelemetryLimits? limits = null)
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
            var index = 0;

            if (!document.RootElement.TryGetProperty("resourceLogs", out var resourceLogs)
                || resourceLogs.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var resourceLogsItem in resourceLogs.EnumerateArray())
            {
                var resource = ReadResource(resourceLogsItem, effectiveLimits);

                if (!resourceLogsItem.TryGetProperty("scopeLogs", out var scopeLogs)
                    || scopeLogs.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var scopeItem in scopeLogs.EnumerateArray())
                {
                    var scopeName = scopeItem.TryGetProperty("scope", out var scope)
                                    && scope.ValueKind == JsonValueKind.Object
                                    && scope.TryGetProperty("name", out var scopeNameElement)
                        ? scopeNameElement.GetString()
                        : null;

                    if (!scopeItem.TryGetProperty("logRecords", out var records)
                        || records.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var record in records.EnumerateArray())
                    {
                        index = ReadLogRecord(record, resource, scopeName, effectiveLimits, result, index);
                    }
                }
            }
        }

        return result;
    }

    /// <summary>解析 OTLP JSON 的 Traces 请求。</summary>
    public static ParseResult<SpanEntry> ParseTraces(ReadOnlySpan<byte> payload, TelemetryLimits? limits = null)
    {
        var effectiveLimits = limits ?? TelemetryLimits.Default;
        var result = new ParseResult<SpanEntry>();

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
            var index = 0;

            if (!document.RootElement.TryGetProperty("resourceSpans", out var resourceSpans)
                || resourceSpans.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var resourceSpansItem in resourceSpans.EnumerateArray())
            {
                var resource = ReadResource(resourceSpansItem, effectiveLimits);

                if (!resourceSpansItem.TryGetProperty("scopeSpans", out var scopeSpans)
                    || scopeSpans.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var scopeItem in scopeSpans.EnumerateArray())
                {
                    var scopeName = scopeItem.TryGetProperty("scope", out var scope)
                                    && scope.ValueKind == JsonValueKind.Object
                                    && scope.TryGetProperty("name", out var scopeNameElement)
                        ? scopeNameElement.GetString()
                        : null;

                    if (!scopeItem.TryGetProperty("spans", out var spans)
                        || spans.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var span in spans.EnumerateArray())
                    {
                        index = ReadSpan(span, resource, scopeName, effectiveLimits, result, index);
                    }
                }
            }
        }

        return result;
    }

    private static int ReadLogRecord(
        JsonElement record,
        ResourceInfo resource,
        string? scopeName,
        TelemetryLimits limits,
        ParseResult<LogEntry> result,
        int index)
    {
        var currentIndex = index++;
        var attributes = ReadAttributes(record, limits);

        var timestamp = ReadNanoTimestamp(record, "timeUnixNano")
                        ?? ReadNanoTimestamp(record, "observedTimeUnixNano")
                        ?? DateTime.UtcNow;

        var severityText = ReadString(record, "severityText");
        if (!string.IsNullOrWhiteSpace(severityText))
        {
            attributes.Add("otel.severity_text", severityText);
        }

        var eventName = ReadString(record, "eventName");
        if (!string.IsNullOrWhiteSpace(eventName))
        {
            attributes.Add("otel.event_name", eventName);
        }

        var attributeMap = attributes.Build();
        var body = record.TryGetProperty("body", out var bodyElement) ? AnyValueToString(bodyElement) : null;

        result.AddTruncated(attributes.TruncatedCount);

        result.Items.Add(new LogEntry
        {
            LogId = UuidV7.NewGuid(timestamp),
            Timestamp = timestamp,
            ObservedAt = ReadNanoTimestamp(record, "observedTimeUnixNano"),
            ServiceName = resource.EffectiveServiceName,
            Environment = resource.Environment,
            HostName = resource.HostName,
            LoggerName = scopeName,
            Level = TelemetryLevels.FromOtlpSeverityName(
                ReadEnumName(record, "severityNumber"),
                ReadEnum(record, "severityNumber").Number),
            Message = OtlpProto.Truncate(body, limits.MaxMessageChars),
            Exception = OtlpProto.ComposeException(attributeMap, limits),
            TraceId = TelemetryIds.NormalizeTraceId(ReadString(record, "traceId")),
            SpanId = TelemetryIds.NormalizeSpanId(ReadString(record, "spanId")),
            Attributes = attributeMap,
            Resource = resource.Rest,
        });

        return currentIndex;
    }

    private static int ReadSpan(
        JsonElement span,
        ResourceInfo resource,
        string? scopeName,
        TelemetryLimits limits,
        ParseResult<SpanEntry> result,
        int index)
    {
        var currentIndex = index++;

        var traceId = TelemetryIds.NormalizeTraceId(ReadString(span, "traceId"));
        if (traceId is null)
        {
            result.Reject(currentIndex, "invalid or missing traceId");
            return currentIndex;
        }

        var spanId = TelemetryIds.NormalizeSpanId(ReadString(span, "spanId"));
        if (spanId is null)
        {
            result.Reject(currentIndex, "invalid or missing spanId");
            return currentIndex;
        }

        var start = ReadNanoTimestamp(span, "startTimeUnixNano");
        if (start is null)
        {
            result.Reject(currentIndex, "missing startTimeUnixNano");
            return currentIndex;
        }

        var end = ReadNanoTimestamp(span, "endTimeUnixNano") ?? start.Value;
        if (end < start.Value)
        {
            end = start.Value;
        }

        var attributes = ReadAttributes(span, limits);
        var events = ReadEvents(span, limits, out var droppedEvents);

        var statusCode = 0L;
        string? statusMessage = null;
        string? statusName = null;
        if (span.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object)
        {
            var (codeName, codeNumber) = ReadEnum(status, "code");
            statusName = codeName;
            statusCode = codeNumber ?? 0;
            statusMessage = ReadString(status, "message");
        }

        var (kindName, kindNumber) = ReadEnum(span, "kind");

        result.AddTruncated(attributes.TruncatedCount + droppedEvents);

        result.Items.Add(new SpanEntry
        {
            TraceId = traceId,
            SpanId = spanId,
            ParentSpanId = TelemetryIds.NormalizeSpanId(ReadString(span, "parentSpanId")),
            ServiceName = resource.EffectiveServiceName,
            Environment = resource.Environment,
            OperationName = ReadString(span, "name") is { Length: > 0 } name ? name : "(unnamed)",
            Kind = SpanEnums.KindFromName(kindName, kindNumber),
            StartTime = start.Value,
            EndTime = end,
            DurationUs = (long)(end - start.Value).TotalMicroseconds,
            Status = SpanEnums.StatusFromName(statusName, statusCode is 0 && statusName is not null ? null : statusCode),
            StatusMessage = string.IsNullOrWhiteSpace(statusMessage) ? null : statusMessage,
            ScopeName = scopeName,
            Attributes = attributes.Build(),
            Events = events,
            Resource = resource.Rest,
        });

        return currentIndex;
    }

    private static ResourceInfo ReadResource(JsonElement container, TelemetryLimits limits)
    {
        if (!container.TryGetProperty("resource", out var resource) || resource.ValueKind != JsonValueKind.Object)
        {
            return ResourceInfo.Empty;
        }

        var builder = new AttributeBuilder(limits);
        string? service = null;
        string? environment = null;
        string? host = null;
        string? instance = null;

        if (resource.TryGetProperty("attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in attributes.EnumerateArray())
            {
                var (key, value) = ReadKeyValue(item);
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                switch (key)
                {
                    case "service.name":
                        service = value;
                        break;
                    case "deployment.environment.name":
                    case "deployment.environment":
                        environment = value;
                        break;
                    case "host.name":
                        host = value;
                        break;
                    case "service.instance.id":
                        instance = value;
                        break;
                    default:
                        builder.Add(key, value);
                        break;
                }
            }
        }

        return new ResourceInfo(
            string.IsNullOrWhiteSpace(service) ? null : service,
            string.IsNullOrWhiteSpace(environment) ? null : environment,
            !string.IsNullOrWhiteSpace(host) ? host : instance,
            builder.Build());
    }

    private static AttributeBuilder ReadAttributes(JsonElement container, TelemetryLimits limits)
    {
        var builder = new AttributeBuilder(limits);

        if (container.TryGetProperty("attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in attributes.EnumerateArray())
            {
                var (key, value) = ReadKeyValue(item);
                builder.Add(key, value);
            }
        }

        return builder;
    }

    private static (string Key, string? Value) ReadKeyValue(JsonElement item)
    {
        var key = ReadString(item, "key");
        if (string.IsNullOrWhiteSpace(key))
        {
            return (string.Empty, null);
        }

        var value = item.TryGetProperty("value", out var valueElement) ? AnyValueToString(valueElement) : null;
        return (key, value);
    }

    /// <summary>把 OTLP JSON 的 <c>AnyValue</c> 转成字符串。</summary>
    private static string? AnyValueToString(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return element.ValueKind == JsonValueKind.Null ? null : element.GetRawText();
        }

        if (element.TryGetProperty("stringValue", out var stringValue))
        {
            return stringValue.GetString();
        }

        if (element.TryGetProperty("boolValue", out var boolValue))
        {
            return boolValue.ValueKind switch
            {
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null,
            };
        }

        if (element.TryGetProperty("intValue", out var intValue))
        {
            return ReadScalarAsString(intValue);
        }

        if (element.TryGetProperty("doubleValue", out var doubleValue))
        {
            return doubleValue.ValueKind == JsonValueKind.Number
                ? doubleValue.GetDouble().ToString("R", CultureInfo.InvariantCulture)
                : ReadScalarAsString(doubleValue);
        }

        if (element.TryGetProperty("bytesValue", out var bytesValue))
        {
            return bytesValue.GetString();
        }

        if (element.TryGetProperty("arrayValue", out var arrayValue)
            && arrayValue.ValueKind == JsonValueKind.Object
            && arrayValue.TryGetProperty("values", out var values)
            && values.ValueKind == JsonValueKind.Array)
        {
            var items = new List<string?>();
            foreach (var item in values.EnumerateArray())
            {
                items.Add(AnyValueToString(item));
            }

            return JsonSerializer.Serialize(items);
        }

        if (element.TryGetProperty("kvlistValue", out var kvlist)
            && kvlist.ValueKind == JsonValueKind.Object
            && kvlist.TryGetProperty("values", out var kvValues)
            && kvValues.ValueKind == JsonValueKind.Array)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in kvValues.EnumerateArray())
            {
                var (key, value) = ReadKeyValue(item);
                if (!string.IsNullOrWhiteSpace(key))
                {
                    map[key] = value ?? string.Empty;
                }
            }

            return JsonSerializer.Serialize(map);
        }

        return null;
    }

    private static string? ReadScalarAsString(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null,
    };

    private static string? ReadEvents(JsonElement span, TelemetryLimits limits, out int dropped)
    {
        dropped = 0;

        if (!span.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        using var stream = new MemoryStream(256);
        var count = 0;

        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();

            foreach (var item in events.EnumerateArray())
            {
                if (count >= limits.MaxSpanEvents)
                {
                    dropped++;
                    continue;
                }

                writer.WriteStartObject();
                writer.WriteString("name", ReadString(item, "name") ?? string.Empty);

                var time = ReadNanoTimestamp(item, "timeUnixNano");
                if (time is not null)
                {
                    writer.WriteString("time", time.Value.ToString("O"));
                }

                var attributes = ReadAttributes(item, limits).Build();
                if (attributes is { Count: > 0 })
                {
                    writer.WriteStartObject("attributes");
                    foreach (var pair in attributes)
                    {
                        writer.WriteString(pair.Key, pair.Value);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
                count++;
            }

            writer.WriteEndArray();
        }

        return count == 0 ? null : System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// 读取枚举字段：可能是字符串枚举名，也可能是数字。
    /// <para>
    /// 只返回实际存在的那一种，避免"名字 + 默认数字 0"同时传给映射函数导致数字优先、把名字覆盖掉。
    /// </para>
    /// </summary>
    private static (string? Name, long? Number) ReadEnum(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return (null, null);
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => (value.GetString(), null),
            JsonValueKind.Number when value.TryGetInt64(out var number) => (null, number),
            _ => (null, null),
        };
    }

    /// <summary>读取枚举的字符串形式（如 <c>SEVERITY_NUMBER_INFO</c>）；数字形式返回 <see langword="null"/>。</summary>
    private static string? ReadEnumName(JsonElement element, string propertyName) =>
        ReadEnum(element, propertyName).Name;

    /// <summary>读取 int64：既接受字符串也接受数字。</summary>
    private static long? ReadInt64(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };
    }

    /// <summary>读取纳秒时间戳（字符串或数字），转成 UTC 时间。</summary>
    private static DateTime? ReadNanoTimestamp(JsonElement element, string propertyName)
    {
        var nanos = ReadInt64(element, propertyName);
        return nanos is null ? null : UnixNanos.FromNanoseconds(nanos.Value);
    }
}
