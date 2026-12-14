using BLite.Core.Query;
using TraceDuck.Core.Telemetry;
using TraceDuck.Ingest.Otlp;
using TraceDuck.Ingest.Pipeline;
using TraceDuck.Storage;
using TraceDuck.Storage.Blite;
using TraceDuck.Storage.Meta;
using TraceDuck.UnitTests.Support;

namespace TraceDuck.UnitTests;

/// <summary>
/// 端到端串起“解析 → 队列 → 攒批 → 写入 → 汇总”，验证 M2-1 与 M2-2 的接缝。
/// </summary>
public sealed class EndToEndIngestTests : IDisposable
{
    private const long BaseNanos = 1_797_156_000_000_000_000; // 2026-12-13 10:00:00Z
    private static readonly DateOnly Day = new(2026, 12, 13);

    private readonly string _root;
    private readonly StoragePaths _paths;
    private readonly SqliteMetaStore _meta;
    private readonly BliteDayStore _store;
    private readonly BliteTelemetryWriter _writer;
    private readonly IngestionPipeline _pipeline;

    public EndToEndIngestTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "traceduck-e2e", Guid.NewGuid().ToString("N"));
        _paths = new StoragePaths(_root);
        _paths.EnsureCreated();
        _meta = new SqliteMetaStore(Path.Combine(_paths.MetaDirectory, "system.sqlite"));
        _store = new BliteDayStore(_paths, _meta);
        _writer = new BliteTelemetryWriter(_store, _meta);

        _pipeline = new IngestionPipeline(
            new IngestOptions
            {
                ChannelCapacity = 1_000,
                BatchSize = 50,
                FlushIntervalMs = 30,
                SpoolDirectory = _paths.SpoolDirectory,
            },
            _writer);
    }

    [Fact]
    public async Task OtlpPayload_FlowsThroughPipeline_IntoDayFile()
    {
        var logPayload = OtlpBytes.LogsRequest(
            "order-api",
            [("deployment.environment.name", "prod")],
            "OrderService",
            new OtlpBytes.LogSpec
            {
                TimeNanos = BaseNanos,
                SeverityNumber = 17,
                Body = "create order failed",
                TraceId = OtlpBytes.TraceIdBytes(0x4B),
                SpanId = OtlpBytes.SpanIdBytes(0x7A),
                Attributes = [("order.id", "ORD-8899")],
            });

        var spanPayload = OtlpBytes.TracesRequest(
            "order-api",
            "OrderService",
            new OtlpBytes.SpanSpec
            {
                TraceId = OtlpBytes.TraceIdBytes(0x4B),
                SpanId = OtlpBytes.SpanIdBytes(0x01),
                Name = "POST /orders",
                Kind = 2,
                StartNanos = BaseNanos,
                EndNanos = BaseNanos + 2_000_000,
                StatusCode = 2,
                Attributes = [("order.id", "ORD-8899")],
            });

        var logs = OtlpLogsParser.ParseProtobuf(logPayload);
        var spans = OtlpTracesParser.ParseProtobuf(spanPayload);

        Assert.True(logs.IsFullSuccess);
        Assert.True(spans.IsFullSuccess);

        _pipeline.Start();

        foreach (var entry in logs.Items)
        {
            Assert.True(_pipeline.TryEnqueueLog(entry));
        }

        foreach (var entry in spans.Items)
        {
            Assert.True(_pipeline.TryEnqueueSpan(entry));
        }

        Assert.True(await _pipeline.FlushAsync(TimeSpan.FromSeconds(15)));
        await _pipeline.StopAsync();

        using var lease = await _store.TryOpenForReadAsync(Day);
        Assert.NotNull(lease);

        // 2026-12-13 10:00 落在 1000 分区（10:00~10:15）
        var bucketStart = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        var bucketEnd = bucketStart.AddMinutes(15);
        var startUs = ToMicros(bucketStart);
        var endUs = ToMicros(bucketEnd);

        var logDocs = await lease.Db.Logs.AsQueryable().ToListAsync();
        Assert.Equal(1, logDocs.Count(l => l.TsUs >= startUs && l.TsUs < endUs));

        var spanDocs = await lease.Db.Spans.AsQueryable().ToListAsync();
        Assert.Equal(1, spanDocs.Count(s => s.StartUs >= startUs && s.StartUs < endUs));

        var traceDocs = await lease.Db.Traces.AsQueryable().ToListAsync();
        Assert.Single(traceDocs);

        Assert.Equal(1, _pipeline.Metrics.LogsWritten);
        Assert.Equal(1, _pipeline.Metrics.SpansWritten);
        Assert.Equal(0, _pipeline.Metrics.LogsRejected);
        Assert.Equal(0, _pipeline.Metrics.SpansRejected);
        Assert.Equal(0, _pipeline.Metrics.WriteFailures);
    }

    [Fact]
    public async Task MultipleBatches_AccumulateTraceSummary()
    {
        _pipeline.Start();

        string? traceId = null;

        // 两个批次分别写根与子 Span：汇总应累加，根信息来自第一批
        for (var batch = 0; batch < 2; batch++)
        {
            var span = batch == 0
                ? new OtlpBytes.SpanSpec
                {
                    TraceId = OtlpBytes.TraceIdBytes(0x5C),
                    SpanId = OtlpBytes.SpanIdBytes(0x01),
                    Name = "GET /a",
                    StartNanos = BaseNanos,
                    EndNanos = BaseNanos + 1_000_000,
                }
                : new OtlpBytes.SpanSpec
                {
                    TraceId = OtlpBytes.TraceIdBytes(0x5C),
                    SpanId = OtlpBytes.SpanIdBytes(0x02),
                    ParentSpanId = OtlpBytes.SpanIdBytes(0x01),
                    Name = "GET /b",
                    StartNanos = BaseNanos + 500_000,
                    EndNanos = BaseNanos + 1_500_000,
                    StatusCode = 2,
                };

            var payload = OtlpBytes.TracesRequest("svc", null, span);
            var parsed = OtlpTracesParser.ParseProtobuf(payload);
            Assert.True(parsed.IsFullSuccess);

            traceId = parsed.Items[0].TraceId;
            _pipeline.TryEnqueueSpan(parsed.Items[0]);
            Assert.True(await _pipeline.FlushAsync(TimeSpan.FromSeconds(15)));
        }

        await _pipeline.StopAsync();

        Assert.NotNull(traceId);

        using var lease = await _store.TryOpenForReadAsync(Day);
        Assert.NotNull(lease);

        var summary = await lease.Db.Traces.FindByIdAsync(traceId!);
        Assert.NotNull(summary);

        Assert.Equal(2, summary!.SpanCount);
        Assert.Equal(1, summary.ErrorCount);
        Assert.True(summary.HasError);
        Assert.Equal(string.Concat(Enumerable.Repeat("01", 8)), summary.RootSpanId);
    }

    public void Dispose()
    {
        _pipeline.DisposeAsync().AsTask().GetAwaiter().GetResult();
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
            // 清理失败不影响结论
        }
    }

    private static long ToMicros(DateTime value) =>
        (value - DateTime.UnixEpoch).Ticks / 10;
}
