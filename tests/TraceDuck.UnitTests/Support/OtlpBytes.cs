using Google.Protobuf;

namespace TraceDuck.UnitTests.Support;

/// <summary>
/// 测试用的 OTLP Protobuf 编码器：按 opentelemetry-proto 的字段号拼装请求体，
/// 用来验证解析器（而不是依赖被测代码自证）。
/// </summary>
internal static class OtlpBytes
{
    // ---------- 通用 ----------

    public static byte[] KeyValue(string key, string value) => Message(w =>
    {
        WriteString(w, 1, key);
        WriteMessage(w, 2, AnyString(value));
    });

    public static byte[] AnyString(string value) => Message(w => WriteString(w, 1, value));

    private static byte[] Message(Action<CodedOutputStream> write)
    {
        using var stream = new MemoryStream();
        var output = new CodedOutputStream(stream, leaveOpen: true);
        write(output);
        output.Flush();
        return stream.ToArray();
    }

    private static void WriteString(CodedOutputStream output, int field, string value)
    {
        output.WriteTag(field, WireFormat.WireType.LengthDelimited);
        output.WriteString(value);
    }

    private static void WriteBytes(CodedOutputStream output, int field, byte[] value)
    {
        output.WriteTag(field, WireFormat.WireType.LengthDelimited);
        output.WriteBytes(ByteString.CopyFrom(value));
    }

    private static void WriteMessage(CodedOutputStream output, int field, byte[] value) =>
        WriteBytes(output, field, value);

    private static void WriteVarint(CodedOutputStream output, int field, long value)
    {
        output.WriteTag(field, WireFormat.WireType.Varint);
        output.WriteInt64(value);
    }

    private static void WriteFixed64(CodedOutputStream output, int field, ulong value)
    {
        output.WriteTag(field, WireFormat.WireType.Fixed64);
        output.WriteFixed64(value);
    }

    // ---------- Logs ----------

    internal sealed record LogSpec
    {
        public long TimeNanos { get; init; }
        public long ObservedNanos { get; init; }
        public int SeverityNumber { get; init; }
        public string? SeverityText { get; init; }
        public string? Body { get; init; }
        public string? EventName { get; init; }
        public (string Key, string Value)[] Attributes { get; init; } = [];
        public byte[]? TraceId { get; init; }
        public byte[]? SpanId { get; init; }
    }

    public static byte[] LogsRequest(
        string? serviceName,
        IEnumerable<(string Key, string Value)>? resourceAttributes,
        string? scopeName,
        params LogSpec[] records) => Message(root =>
    {
        var resourceLogs = Message(inner =>
        {
            var resource = Message(res =>
            {
                if (!string.IsNullOrEmpty(serviceName))
                {
                    WriteMessage(res, 1, KeyValue("service.name", serviceName));
                }

                foreach (var (key, value) in resourceAttributes ?? [])
                {
                    WriteMessage(res, 1, KeyValue(key, value));
                }
            });

            WriteMessage(inner, 1, resource);

            var scopeLogs = Message(scope =>
            {
                if (!string.IsNullOrEmpty(scopeName))
                {
                    WriteMessage(scope, 1, Message(s => WriteString(s, 1, scopeName)));
                }

                foreach (var record in records)
                {
                    WriteMessage(scope, 2, LogRecord(record));
                }
            });

            WriteMessage(inner, 2, scopeLogs);
        });

        WriteMessage(root, 1, resourceLogs);
    });

    private static byte[] LogRecord(LogSpec spec) => Message(w =>
    {
        WriteFixed64(w, 1, (ulong)spec.TimeNanos);
        WriteVarint(w, 2, spec.SeverityNumber);

        if (!string.IsNullOrEmpty(spec.SeverityText))
        {
            WriteString(w, 3, spec.SeverityText);
        }

        if (spec.Body is not null)
        {
            WriteMessage(w, 5, AnyString(spec.Body));
        }

        foreach (var (key, value) in spec.Attributes)
        {
            WriteMessage(w, 6, KeyValue(key, value));
        }

        if (spec.TraceId is not null)
        {
            WriteBytes(w, 9, spec.TraceId);
        }

        if (spec.SpanId is not null)
        {
            WriteBytes(w, 10, spec.SpanId);
        }

        if (spec.ObservedNanos > 0)
        {
            WriteFixed64(w, 11, (ulong)spec.ObservedNanos);
        }

        if (!string.IsNullOrEmpty(spec.EventName))
        {
            WriteString(w, 12, spec.EventName);
        }
    });

    // ---------- Traces ----------

    internal sealed record SpanSpec
    {
        public byte[]? TraceId { get; init; }
        public byte[]? SpanId { get; init; }
        public byte[]? ParentSpanId { get; init; }
        public string? Name { get; init; }
        public int Kind { get; init; }
        public long StartNanos { get; init; }
        public long EndNanos { get; init; }
        public int StatusCode { get; init; }
        public string? StatusMessage { get; init; }
        public (string Key, string Value)[] Attributes { get; init; } = [];
        public (string Name, long TimeNanos, (string Key, string Value)[] Attributes)[] Events { get; init; } = [];
    }

    public static byte[] TracesRequest(
        string? serviceName,
        string? scopeName,
        params SpanSpec[] spans) => Message(root =>
    {
        var resourceSpans = Message(outer =>
        {
            WriteMessage(outer, 1, Message(res =>
            {
                if (!string.IsNullOrEmpty(serviceName))
                {
                    WriteMessage(res, 1, KeyValue("service.name", serviceName));
                }
            }));

            WriteMessage(outer, 2, Message(scope =>
            {
                if (!string.IsNullOrEmpty(scopeName))
                {
                    WriteMessage(scope, 1, Message(s => WriteString(s, 1, scopeName)));
                }

                foreach (var span in spans)
                {
                    WriteMessage(scope, 2, Span(span));
                }
            }));
        });

        WriteMessage(root, 1, resourceSpans);
    });

    private static byte[] Span(SpanSpec spec) => Message(w =>
    {
        if (spec.TraceId is not null)
        {
            WriteBytes(w, 1, spec.TraceId);
        }

        if (spec.SpanId is not null)
        {
            WriteBytes(w, 2, spec.SpanId);
        }

        if (spec.ParentSpanId is not null)
        {
            WriteBytes(w, 4, spec.ParentSpanId);
        }

        if (!string.IsNullOrEmpty(spec.Name))
        {
            WriteString(w, 5, spec.Name);
        }

        WriteVarint(w, 6, spec.Kind);
        WriteFixed64(w, 7, (ulong)spec.StartNanos);
        WriteFixed64(w, 8, (ulong)spec.EndNanos);

        foreach (var (key, value) in spec.Attributes)
        {
            WriteMessage(w, 9, KeyValue(key, value));
        }

        foreach (var item in spec.Events)
        {
            WriteMessage(w, 11, Message(e =>
            {
                WriteFixed64(e, 1, (ulong)item.TimeNanos);
                WriteString(e, 2, item.Name);

                foreach (var (key, value) in item.Attributes)
                {
                    WriteMessage(e, 3, KeyValue(key, value));
                }
            }));
        }

        WriteMessage(w, 15, Message(s =>
        {
            if (!string.IsNullOrEmpty(spec.StatusMessage))
            {
                WriteString(s, 2, spec.StatusMessage);
            }

            WriteVarint(s, 3, spec.StatusCode);
        }));
    });

    // ---------- 辅助 ----------

    public static byte[] TraceIdBytes(byte fill)
    {
        var bytes = new byte[16];
        Array.Fill(bytes, fill);
        return bytes;
    }

    public static byte[] SpanIdBytes(byte fill)
    {
        var bytes = new byte[8];
        Array.Fill(bytes, fill);
        return bytes;
    }

    public static byte[] AllZeroTraceId() => new byte[16];

    public static byte[] AllZeroSpanId() => new byte[8];
}
