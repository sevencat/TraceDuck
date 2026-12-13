using TraceDuck.Core.Telemetry;
using TraceDuck.Ingest.Otlp;
using TraceDuck.Ingest.Pipeline;
using TraceDuck.Storage;
using TraceDuck.Storage.Writers;
using TraceDuck.UnitTests.Support;

namespace TraceDuck.UnitTests;

/// <summary>
/// 端到端串起“解析 → 队列 → 攒批 → 写入 → 汇总”，验证 M2-1 与 M2-2 的接缝。
/// </summary>
public sealed class EndToEndIngestTests : IDisposable
{
    private const long BaseNanos = 1_797_156_000_000_000_000; // 2026-12-13 10:00:00Z

    private readonly string _root;
    private readonly StorageEnvironment _environment;
    private readonly TelemetryWriter _writer;
    private readonly IngestionPipeline _pipeline;

    public EndToEndIngestTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "traceduck-e2e", Guid.NewGuid().ToString("N"));
        _environment = StorageEnvironment.Open(new StorageOptions { DataDir = _root }, AppContext.BaseDirectory);
        _writer = new TelemetryWriter(_environment.DayFiles, _environment.Meta);

        _pipeline = new IngestionPipeline(
            new IngestOptions
            {
                ChannelCapacity = 1_000,
                BatchSize = 50,
                FlushIntervalMs = 30,
                SpoolDirectory = _environment.Paths.SpoolDirectory,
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

        var day = new DateOnly(2026, 12, 13);

        Assert.Equal(1, CountRows(day, "logs_1000"));
        Assert.Equal(1, CountRows(day, "spans_1000"));
        Assert.Equal(1, CountRows(day, "traces"));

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

            _pipeline.TryEnqueueSpan(parsed.Items[0]);
            Assert.True(await _pipeline.FlushAsync(TimeSpan.FromSeconds(15)));
        }

        await _pipeline.StopAsync();

        var day = new DateOnly(2026, 12, 13);
        using var connection = AcquireRead(day);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT span_count, error_count, has_error, root_span_id FROM traces";

        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());

        Assert.Equal(2, reader.GetInt64(0));
        Assert.Equal(1, reader.GetInt64(1));
        Assert.True(reader.GetBoolean(2));
        Assert.Equal(string.Concat(Enumerable.Repeat("01", 8)), reader.GetString(3));

        Release(connection);
    }

    public void Dispose()
    {
        _pipeline.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _writer.Dispose();
        _environment.Dispose();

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

    private long CountRows(DateOnly day, string table)
    {
        using var connection = AcquireRead(day);
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {table}";
        var value = Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        Release(connection);
        return value;
    }

    private DuckDB.NET.Data.DuckDBConnection AcquireRead(DateOnly day)
    {
        var handle = _environment.DayFiles.TryOpenForReadAsync(day).GetAwaiter().GetResult();
        Assert.NotNull(handle);
        return handle.Acquire();
    }

    private void Release(DuckDB.NET.Data.DuckDBConnection connection)
    {
        var day = new DateOnly(2026, 12, 13);
        var handle = _environment.DayFiles.TryOpenForReadAsync(day).GetAwaiter().GetResult();
        handle?.Release(connection);
    }
}
