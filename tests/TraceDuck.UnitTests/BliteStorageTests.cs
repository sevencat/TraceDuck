using TraceDuck.Core.Query;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Time;
using TraceDuck.Query.Blite;
using TraceDuck.Storage;
using TraceDuck.Storage.Blite;
using TraceDuck.Storage.Meta;

namespace TraceDuck.UnitTests;

/// <summary>
/// BLite 后端的存储基座：日文件创建、封存/删除、跨批 trace 汇总合并。设计文档 §5.10。
/// </summary>
public sealed class BliteStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "traceduck-blite", Guid.NewGuid().ToString("N"));

    private readonly StoragePaths _paths;
    private readonly SqliteMetaStore _meta;
    private readonly BliteDayStore _store;
    private readonly BliteTelemetryWriter _writer;

    public BliteStorageTests()
    {
        _paths = new StoragePaths(_root);
        _paths.EnsureCreated();
        _meta = new SqliteMetaStore(Path.Combine(_paths.MetaDirectory, "system.sqlite"));
        _store = new BliteDayStore(_paths, _meta);
        _writer = new BliteTelemetryWriter(_store, _meta);
    }

    [Fact]
    public async Task WriteLogs_CreatesBliteDayFile_AndRegistersMeta()
    {
        var day = new DateOnly(2026, 12, 13);
        var timestamp = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        var entry = Log(timestamp, "hello blite");

        await _writer.WriteLogsAsync([entry], CancellationToken.None);

        var path = _store.DayFilePath(day);
        Assert.True(File.Exists(path));
        Assert.EndsWith(".blite", path, StringComparison.Ordinal);
        Assert.Contains(day, _store.ListDays());

        var record = _meta.GetDayFile(day);
        Assert.NotNull(record);
        Assert.Equal("data_20261213.blite", record.FileName);
        Assert.Equal(DayFileStatus.Active, record.Status);
        Assert.Equal(0, record.PartitionMinutes);
        Assert.Equal(1, record.LogCount);

        // 详情读回：跨上下文重开后仍可查到（插入数据已落盘）
        var logs = new BliteLogQueryStore(_store, new QueryLimits());
        var detail = await logs.GetDetailAsync(entry.LogId, timestamp, CancellationToken.None);
        Assert.NotNull(detail);
        Assert.Equal("hello blite", detail.Message);
        Assert.Equal("blite-svc", detail.Service);
    }

    [Fact]
    public async Task TryClose_AndDelete_ManageFileAndMeta()
    {
        var day = new DateOnly(2026, 12, 13);
        await _writer.WriteLogsAsync(
            [Log(new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc), "closable")],
            CancellationToken.None);

        Assert.True(await _store.TryCloseAsync(day));
        Assert.Equal(DayFileStatus.Closed, _meta.GetDayFile(day)!.Status);
        Assert.True(File.Exists(_store.DayFilePath(day)));

        Assert.True(await _store.TryDeleteAsync(day));
        Assert.False(File.Exists(_store.DayFilePath(day)));
        Assert.DoesNotContain(day, _store.ListDays());
        Assert.Null(_meta.GetDayFile(day));
        Assert.True(File.Exists(Path.Combine(_paths.TrashDirectory, "data_20261213.blite")));

        // 已删除的天再封存返回 false，不抛异常
        Assert.False(await _store.TryCloseAsync(day));
    }

    [Fact]
    public async Task WriteSpans_AcrossBatches_MergesTraceSummary()
    {
        var start = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        const string traceId = "trace-blite";

        await _writer.WriteSpansAsync(
            [
                Span(traceId, "s-root", null, "gateway", "GET /orders", start, 200, SpanStatus.Ok),
                Span(traceId, "s-db", "s-root", "pay", "ChargeCard", start.AddMilliseconds(20), 100, SpanStatus.Error),
            ],
            CancellationToken.None);

        await _writer.WriteSpansAsync(
            [Span(traceId, "s-mail", "s-db", "pay", "SendEmail", start.AddMilliseconds(60), 20, SpanStatus.Ok)],
            CancellationToken.None);

        var from = new DateTime(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        var traces = new BliteTraceQueryStore(_store, new QueryLimits());
        var detail = await traces.GetDetailAsync(traceId, from, to, 7, CancellationToken.None);

        Assert.NotNull(detail);
        // 两批合计 3 个 Span、1 个错误；根信息与层级都保留
        Assert.Equal(3, detail.SpanCount);
        Assert.Equal(1, detail.ErrorCount);
        Assert.Equal("gateway", detail.RootService);
        Assert.Equal("GET /orders", detail.RootOperation);
        Assert.Equal(3, detail.Spans.Count);
        Assert.Contains(detail.Spans, static s => s.SpanId == "s-mail" && s.Depth == 2);
    }

    private static LogEntry Log(DateTime timestamp, string message) => new()
    {
        LogId = Guid.NewGuid(),
        Timestamp = timestamp,
        ServiceName = "blite-svc",
        Environment = "prod",
        Level = TelemetryLevel.Info,
        Message = message,
    };

    private static SpanEntry Span(
        string traceId,
        string spanId,
        string? parentSpanId,
        string service,
        string operation,
        DateTime start,
        int durationMs,
        SpanStatus status) => new()
    {
        TraceId = traceId,
        SpanId = spanId,
        ParentSpanId = parentSpanId,
        ServiceName = service,
        Environment = "prod",
        OperationName = operation,
        Kind = SpanKind.Server,
        StartTime = start,
        EndTime = start.AddMilliseconds(durationMs),
        DurationUs = durationMs * 1000L,
        Status = status,
    };

    public void Dispose()
    {
        _writer.Dispose();
        _store.Dispose();
        _meta.Dispose();

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响结论
        }
    }
}
