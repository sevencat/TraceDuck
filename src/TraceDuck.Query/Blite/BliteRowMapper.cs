using TraceDuck.Core.Query;
using TraceDuck.Core.Time;
using TraceDuck.Storage.Blite;

namespace TraceDuck.Query.Blite;

/// <summary>BLite 文档 → 查询结果 DTO 的映射，日志与链路两个查询 store 共用。</summary>
internal static class BliteRowMapper
{
    public static long ToMicros(DateTime value) =>
        (Partitions.ToUtc(value) - DateTime.UnixEpoch).Ticks / 10;

    public static DateTime FromMicros(long micros) => DateTime.UnixEpoch.AddTicks(micros * 10);

    public static LogListRow ToLogListRow(BliteLogDoc doc)
    {
        var message = doc.Message;
        // 与 SQLite 的 substr(message, 1, 2048) 对齐
        var preview = message is null
            ? null
            : message.Length > 2048 ? message[..2048] : message;

        return new LogListRow(
            Guid.Parse(doc.Id),
            FromMicros(doc.TsUs),
            doc.Level,
            doc.ServiceName,
            doc.Environment,
            doc.LoggerName,
            preview,
            message?.Length ?? 0,
            !string.IsNullOrEmpty(doc.Exception),
            doc.TraceId,
            doc.SpanId,
            AttributeJson.Parse(doc.Attributes));
    }

    public static LogDetailRow ToLogDetailRow(BliteLogDoc doc) => new(
        Guid.Parse(doc.Id),
        FromMicros(doc.TsUs),
        doc.ObservedUs is null ? null : FromMicros(doc.ObservedUs.Value),
        doc.Level,
        doc.ServiceName,
        doc.Environment,
        doc.HostName,
        doc.LoggerName,
        doc.Message,
        doc.Exception,
        doc.TraceId,
        doc.SpanId,
        AttributeJson.Parse(doc.Attributes),
        AttributeJson.Parse(doc.Resource));

    public static TraceSummaryRow ToTraceSummaryRow(BliteTraceDoc doc) => new(
        doc.Id,
        doc.RootService,
        doc.RootOperation,
        FromMicros(doc.StartUs),
        doc.EndUs is null ? null : FromMicros(doc.EndUs.Value),
        doc.DurationUs,
        doc.SpanCount,
        doc.ErrorCount,
        doc.HasError,
        doc.IsIncomplete);

    public static TraceSpanRow ToTraceSpanRow(BliteSpanDoc doc) => new(
        doc.TraceId,
        doc.SpanId,
        doc.ParentSpanId,
        doc.ServiceName,
        doc.OperationName,
        doc.SpanKind ?? "Unspecified",
        FromMicros(doc.StartUs),
        FromMicros(doc.EndUs),
        doc.DurationUs,
        doc.StatusCode ?? "Unset",
        doc.StatusMessage,
        AttributeJson.Parse(doc.Attributes),
        doc.Events);
}
