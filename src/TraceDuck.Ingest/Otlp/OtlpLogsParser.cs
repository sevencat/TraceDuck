using Google.Protobuf;
using TraceDuck.Core.Telemetry;

namespace TraceDuck.Ingest.Otlp;

/// <summary>
/// OTLP/HTTP Logs 的 Protobuf 解码。设计文档 §6.2。
/// <para>
/// 解码 <c>ExportLogsServiceRequest</c>（logs.proto）：
/// <code>
/// message ExportLogsServiceRequest { repeated ResourceLogs resource_logs = 1; }
/// message ResourceLogs { Resource resource = 1; repeated ScopeLogs scope_logs = 2; string schema_url = 3; }
/// message ScopeLogs { InstrumentationScope scope = 1; repeated LogRecord log_records = 2; string schema_url = 3; }
/// message LogRecord {
///   fixed64 time_unix_nano = 1; fixed64 observed_time_unix_nano = 11;
///   SeverityNumber severity_number = 2; string severity_text = 3;
///   AnyValue body = 5; repeated KeyValue attributes = 6; uint32 dropped_attributes_count = 7;
///   fixed32 flags = 8; bytes trace_id = 9; bytes span_id = 10; string event_name = 12;
/// }
/// </code>
/// </para>
/// </summary>
public static class OtlpLogsParser
{
    /// <summary>解码 Protobuf 载荷。</summary>
    public static ParseResult<LogEntry> ParseProtobuf(ReadOnlySpan<byte> payload, TelemetryLimits? limits = null)
    {
        var effectiveLimits = limits ?? TelemetryLimits.Default;
        var result = new ParseResult<LogEntry>();
        var state = new State(effectiveLimits, result);

        try
        {
            var root = new CodedInputStream(payload.ToArray());

            uint tag;
            while ((tag = root.ReadTag()) != 0)
            {
                if (tag == 10) // field 1: repeated ResourceLogs
                {
                    ReadResourceLogs(OtlpProto.OpenSubMessage(root), ResourceInfo.Empty, state);
                }
                else
                {
                    root.SkipLastField();
                }
            }
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or ArgumentException or IndexOutOfRangeException)
        {
            result.Reject(state.Index, "malformed protobuf: " + ex.Message);
        }

        return result;
    }

    private static void ReadResourceLogs(CodedInputStream input, ResourceInfo inherited, State state)
    {
        var resource = inherited;

        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 10: // field 1: resource
                    resource = OtlpProto.ReadResource(OtlpProto.OpenSubMessage(input), state.Limits);
                    break;
                case 18: // field 2: repeated ScopeLogs
                    ReadScopeLogs(OtlpProto.OpenSubMessage(input), resource, state);
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }
    }

    private static void ReadScopeLogs(CodedInputStream input, ResourceInfo resource, State state)
    {
        string? scopeName = null;

        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 10: // field 1: scope
                    scopeName = OtlpProto.ReadScopeName(OtlpProto.OpenSubMessage(input));
                    break;
                case 18: // field 2: repeated LogRecord
                    ReadLogRecord(OtlpProto.OpenSubMessage(input), resource, scopeName, state);
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }
    }

    private static void ReadLogRecord(
        CodedInputStream input,
        ResourceInfo resource,
        string? scopeName,
        State state)
    {
        long timeNanos = 0;
        long observedNanos = 0;
        long severityNumber = 0;
        string? severityText = null;
        string? body = null;
        string? eventName = null;
        byte[]? traceIdBytes = null;
        byte[]? spanIdBytes = null;

        var attributes = new AttributeBuilder(state.Limits);

        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 9: // field 1: time_unix_nano (fixed64)
                    timeNanos = unchecked((long)input.ReadFixed64());
                    break;
                case 16: // field 2: severity_number
                    severityNumber = input.ReadEnum();
                    break;
                case 26: // field 3: severity_text
                    severityText = input.ReadString();
                    break;
                case 42: // field 5: body
                    body = OtlpProto.ReadAnyValueAsString(OtlpProto.OpenSubMessage(input));
                    break;
                case 50: // field 6: attributes
                    OtlpProto.ReadAttributesInto(OtlpProto.OpenSubMessage(input), attributes);
                    break;
                case 74: // field 9: trace_id
                    traceIdBytes = input.ReadBytes().ToByteArray();
                    break;
                case 82: // field 10: span_id
                    spanIdBytes = input.ReadBytes().ToByteArray();
                    break;
                case 90: // field 11: observed_time_unix_nano
                    observedNanos = unchecked((long)input.ReadFixed64());
                    break;
                case 98: // field 12: event_name
                    eventName = input.ReadString();
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }

        var index = state.NextIndex();

        if (state.Result.Items.Count >= state.Limits.MaxOtlpRecordsPerRequest)
        {
            state.Result.Reject(index, "too many records in one request");
            return;
        }

        var timestamp = UnixNanos.FromNanoseconds(timeNanos)
                        ?? UnixNanos.FromNanoseconds(observedNanos)
                        ?? DateTime.UtcNow;

        if (!string.IsNullOrWhiteSpace(severityText))
        {
            attributes.Add("otel.severity_text", severityText);
        }

        if (!string.IsNullOrWhiteSpace(eventName))
        {
            attributes.Add("otel.event_name", eventName);
        }

        var attributeMap = attributes.Build();
        var exceptionText = OtlpProto.ComposeException(attributeMap, state.Limits);

        state.Result.AddTruncated(attributes.TruncatedCount);

        state.Result.Items.Add(new LogEntry
        {
            LogId = UuidV7.NewGuid(timestamp),
            Timestamp = timestamp,
            ObservedAt = UnixNanos.FromNanoseconds(observedNanos),
            ServiceName = resource.EffectiveServiceName,
            Environment = resource.Environment,
            HostName = resource.HostName,
            LoggerName = scopeName,
            Level = TelemetryLevels.FromOtlpSeverity(severityNumber),
            Message = OtlpProto.Truncate(body, state.Limits.MaxMessageChars),
            Exception = exceptionText,
            TraceId = traceIdBytes is null ? null : TelemetryIds.TraceIdFromBytes(traceIdBytes),
            SpanId = spanIdBytes is null ? null : TelemetryIds.SpanIdFromBytes(spanIdBytes),
            Attributes = attributeMap,
            Resource = resource.Rest,
        });
    }

    private sealed class State(TelemetryLimits limits, ParseResult<LogEntry> result)
    {
        private int _index;

        public TelemetryLimits Limits { get; } = limits;

        public ParseResult<LogEntry> Result { get; } = result;

        public int Index => _index;

        public int NextIndex() => _index++;
    }
}
