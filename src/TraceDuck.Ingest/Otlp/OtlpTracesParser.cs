using System.Text;
using System.Text.Json;
using Google.Protobuf;
using TraceDuck.Core.Telemetry;

namespace TraceDuck.Ingest.Otlp;

/// <summary>
/// OTLP/HTTP Traces 的 Protobuf 解码。设计文档 §6.3。
/// <para>
/// 解码 <c>ExportTraceServiceRequest</c>（trace.proto）：
/// <code>
/// message ExportTraceServiceRequest { repeated ResourceSpans resource_spans = 1; }
/// message ResourceSpans { Resource resource = 1; repeated ScopeSpans scope_spans = 2; string schema_url = 3; }
/// message ScopeSpans { InstrumentationScope scope = 1; repeated Span spans = 2; string schema_url = 3; }
/// message Span {
///   bytes trace_id = 1; bytes span_id = 2; string trace_state = 3; bytes parent_span_id = 4;
///   string name = 5; SpanKind kind = 6; fixed64 start_time_unix_nano = 7; fixed64 end_time_unix_nano = 8;
///   repeated KeyValue attributes = 9; uint32 dropped_attributes_count = 10;
///   repeated Event events = 11; uint32 dropped_events_count = 12;
///   repeated Link links = 13; uint32 dropped_links_count = 14; Status status = 15; fixed32 flags = 16;
/// }
/// message Event { fixed64 time_unix_nano = 1; string name = 2; repeated KeyValue attributes = 3; }
/// message Status { string message = 2; StatusCode code = 3; }
/// </code>
/// </para>
/// </summary>
public static class OtlpTracesParser
{
    /// <summary>解码 Protobuf 载荷。</summary>
    public static ParseResult<SpanEntry> ParseProtobuf(ReadOnlySpan<byte> payload, TelemetryLimits? limits = null)
    {
        var effectiveLimits = limits ?? TelemetryLimits.Default;
        var result = new ParseResult<SpanEntry>();
        var state = new State(effectiveLimits, result);

        try
        {
            var root = new CodedInputStream(payload.ToArray());

            uint tag;
            while ((tag = root.ReadTag()) != 0)
            {
                if (tag == 10) // field 1: repeated ResourceSpans
                {
                    ReadResourceSpans(OtlpProto.OpenSubMessage(root), ResourceInfo.Empty, state);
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

    private static void ReadResourceSpans(CodedInputStream input, ResourceInfo inherited, State state)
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
                case 18: // field 2: repeated ScopeSpans
                    ReadScopeSpans(OtlpProto.OpenSubMessage(input), resource, state);
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }
    }

    private static void ReadScopeSpans(CodedInputStream input, ResourceInfo resource, State state)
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
                case 18: // field 2: repeated Span
                    ReadSpan(OtlpProto.OpenSubMessage(input), resource, scopeName, state);
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }
    }

    private static void ReadSpan(CodedInputStream input, ResourceInfo resource, string? scopeName, State state)
    {
        byte[]? traceIdBytes = null;
        byte[]? spanIdBytes = null;
        byte[]? parentSpanIdBytes = null;
        string? name = null;
        long kind = 0;
        long startNanos = 0;
        long endNanos = 0;
        long statusCode = 0;
        string? statusMessage = null;

        var attributes = new AttributeBuilder(state.Limits);
        var events = new List<SpanEvent>(4);
        var droppedEvents = 0;

        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 10: // field 1: trace_id
                    traceIdBytes = input.ReadBytes().ToByteArray();
                    break;
                case 18: // field 2: span_id
                    spanIdBytes = input.ReadBytes().ToByteArray();
                    break;
                case 34: // field 4: parent_span_id
                    parentSpanIdBytes = input.ReadBytes().ToByteArray();
                    break;
                case 42: // field 5: name
                    name = input.ReadString();
                    break;
                case 48: // field 6: kind
                    kind = input.ReadEnum();
                    break;
                case 57: // field 7: start_time_unix_nano
                    startNanos = unchecked((long)input.ReadFixed64());
                    break;
                case 65: // field 8: end_time_unix_nano
                    endNanos = unchecked((long)input.ReadFixed64());
                    break;
                case 74: // field 9: attributes
                    OtlpProto.ReadAttributesInto(OtlpProto.OpenSubMessage(input), attributes);
                    break;
                case 90: // field 11: events
                    if (events.Count < state.Limits.MaxSpanEvents)
                    {
                        events.Add(ReadEvent(OtlpProto.OpenSubMessage(input), state));
                    }
                    else
                    {
                        droppedEvents++;
                        input.SkipLastField();
                    }

                    break;
                case 122: // field 15: status
                    (statusCode, statusMessage) = ReadStatus(OtlpProto.OpenSubMessage(input));
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }

        var index = state.NextIndex();

        if (state.Result.Items.Count >= state.Limits.MaxOtlpRecordsPerRequest)
        {
            state.Result.Reject(index, "too many spans in one request");
            return;
        }

        var traceId = traceIdBytes is null ? null : TelemetryIds.TraceIdFromBytes(traceIdBytes);
        if (traceId is null)
        {
            state.Result.Reject(index, "invalid or missing trace_id");
            return;
        }

        var spanId = spanIdBytes is null ? null : TelemetryIds.SpanIdFromBytes(spanIdBytes);
        if (spanId is null)
        {
            state.Result.Reject(index, "invalid or missing span_id");
            return;
        }

        var start = UnixNanos.FromNanoseconds(startNanos);
        if (start is null)
        {
            state.Result.Reject(index, "missing start_time_unix_nano");
            return;
        }

        var end = UnixNanos.FromNanoseconds(endNanos) ?? start.Value;
        if (end < start.Value)
        {
            // 时钟倒挂：按零耗时处理，避免负的色块宽度
            end = start.Value;
        }

        var attributeMap = attributes.Build();
        state.Result.AddTruncated(attributes.TruncatedCount + droppedEvents);

        state.Result.Items.Add(new SpanEntry
        {
            TraceId = traceId,
            SpanId = spanId,
            ParentSpanId = parentSpanIdBytes is null ? null : TelemetryIds.SpanIdFromBytes(parentSpanIdBytes),
            ServiceName = resource.EffectiveServiceName,
            Environment = resource.Environment,
            OperationName = string.IsNullOrWhiteSpace(name) ? "(unnamed)" : name,
            Kind = SpanEnums.KindFromOtlp(kind),
            StartTime = start.Value,
            EndTime = end,
            DurationUs = (long)(end - start.Value).TotalMicroseconds,
            Status = SpanEnums.StatusFromOtlp(statusCode),
            StatusMessage = string.IsNullOrWhiteSpace(statusMessage) ? null : statusMessage,
            ScopeName = scopeName,
            Attributes = attributeMap,
            Events = events.Count == 0 ? null : SerializeEvents(events),
            Resource = resource.Rest,
        });
    }

    private static SpanEvent ReadEvent(CodedInputStream input, State state)
    {
        long timeNanos = 0;
        string? name = null;
        var attributes = new AttributeBuilder(state.Limits);

        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 9: // field 1: time_unix_nano
                    timeNanos = unchecked((long)input.ReadFixed64());
                    break;
                case 18: // field 2: name
                    name = input.ReadString();
                    break;
                case 26: // field 3: attributes
                    OtlpProto.ReadAttributesInto(OtlpProto.OpenSubMessage(input), attributes);
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }

        return new SpanEvent(name ?? string.Empty, UnixNanos.FromNanoseconds(timeNanos), attributes.Build());
    }

    private static (long Code, string? Message) ReadStatus(CodedInputStream input)
    {
        long code = 0;
        string? message = null;

        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 18: // field 2: message
                    message = input.ReadString();
                    break;
                case 24: // field 3: code
                    code = input.ReadEnum();
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }

        return (code, string.IsNullOrWhiteSpace(message) ? null : message);
    }

    private static string SerializeEvents(List<SpanEvent> events)
    {
        using var stream = new MemoryStream(256);

        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();

            foreach (var item in events)
            {
                writer.WriteStartObject();
                writer.WriteString("name", item.Name);

                if (item.Time is not null)
                {
                    writer.WriteString("time", item.Time.Value.ToString("O"));
                }

                if (item.Attributes is { Count: > 0 })
                {
                    writer.WriteStartObject("attributes");
                    foreach (var pair in item.Attributes)
                    {
                        writer.WriteString(pair.Key, pair.Value);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private readonly record struct SpanEvent(string Name, DateTime? Time, Dictionary<string, string>? Attributes);

    private sealed class State(TelemetryLimits limits, ParseResult<SpanEntry> result)
    {
        private int _index;

        public TelemetryLimits Limits { get; } = limits;

        public ParseResult<SpanEntry> Result { get; } = result;

        public int Index => _index;

        public int NextIndex() => _index++;
    }
}
