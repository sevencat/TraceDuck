using Google.Protobuf;

namespace TraceDuck.Server.Ingest;

/// <summary>
/// 生成 OTLP 的响应体。设计文档 §6.6。
/// <para>
/// 只编码两个字段：<c>partialSuccess.rejected*</c> 与 <c>partialSuccess.error_message</c>。
/// 字段号来自 opentelemetry-proto：
/// <code>
/// message ExportLogsServiceResponse { ExportLogsPartialSuccess partial_success = 1; }
/// message ExportLogsPartialSuccess { int64 rejected_log_records = 1; string error_message = 2; }
/// message ExportTraceServiceResponse { ExportTracePartialSuccess partial_success = 1; }
/// message ExportTracePartialSuccess { int64 rejected_spans = 1; string error_message = 2; }
/// </code>
/// </para>
/// </summary>
public static class OtlpResponseEncoder
{
    /// <summary>编码 Logs 响应。全部成功时返回空体（规范允许省略 partialSuccess）。</summary>
    public static byte[] EncodeLogsResponse(long rejected, string? errorMessage)
    {
        if (rejected <= 0 && string.IsNullOrEmpty(errorMessage))
        {
            return [];
        }

        return WrapPartialSuccess(rejected, errorMessage);
    }

    /// <summary>编码 Traces 响应。</summary>
    public static byte[] EncodeTracesResponse(long rejected, string? errorMessage)
    {
        if (rejected <= 0 && string.IsNullOrEmpty(errorMessage))
        {
            return [];
        }

        return WrapPartialSuccess(rejected, errorMessage);
    }

    private static byte[] WrapPartialSuccess(long rejected, string? errorMessage)
    {
        var partial = EncodePartialSuccess(rejected, errorMessage);

        using var stream = new MemoryStream(partial.Length + 4);
        var output = new CodedOutputStream(stream, leaveOpen: true);
        output.WriteTag(1, WireFormat.WireType.LengthDelimited);
        output.WriteBytes(ByteString.CopyFrom(partial));
        output.Flush();

        return stream.ToArray();
    }

    private static byte[] EncodePartialSuccess(long rejected, string? errorMessage)
    {
        using var stream = new MemoryStream(64);
        var output = new CodedOutputStream(stream, leaveOpen: true);

        if (rejected > 0)
        {
            output.WriteTag(1, WireFormat.WireType.Varint);
            output.WriteInt64(rejected);
        }

        if (!string.IsNullOrEmpty(errorMessage))
        {
            output.WriteTag(2, WireFormat.WireType.LengthDelimited);
            output.WriteString(errorMessage);
        }

        output.Flush();
        return stream.ToArray();
    }
}
