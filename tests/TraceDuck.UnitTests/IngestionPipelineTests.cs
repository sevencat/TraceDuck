using TraceDuck.Core.Ingest;
using TraceDuck.Core.Telemetry;
using TraceDuck.Ingest.Pipeline;

namespace TraceDuck.UnitTests;

public sealed class IngestionPipelineTests : IDisposable
{
    private readonly string _root;

    public IngestionPipelineTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "traceduck-pipeline", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void TryEnqueue_ReturnsFalse_WhenQueueFull()
    {
        var sink = new RecordingSink();
        var options = new IngestOptions { ChannelCapacity = 2 };

        var pipeline = new IngestionPipeline(options, sink);

        // 未启动攒批循环，队列不会被消费
        Assert.True(pipeline.TryEnqueueLog(Log("a")));
        Assert.True(pipeline.TryEnqueueLog(Log("b")));
        Assert.False(pipeline.TryEnqueueLog(Log("c")));

        Assert.Equal(3, pipeline.Metrics.LogsReceived);
        Assert.Equal(2, pipeline.Metrics.LogsAccepted);
        Assert.Equal(1, pipeline.Metrics.LogsRejected);
        Assert.Equal(2, pipeline.LogQueueDepth);
    }

    [Fact]
    public void TryEnqueueSpan_ReturnsFalse_WhenQueueFull()
    {
        var sink = new RecordingSink();
        var pipeline = new IngestionPipeline(new IngestOptions { ChannelCapacity = 1 }, sink);

        Assert.True(pipeline.TryEnqueueSpan(Span("t1", "s1")));
        Assert.False(pipeline.TryEnqueueSpan(Span("t2", "s2")));

        Assert.Equal(1, pipeline.Metrics.SpansRejected);
    }

    [Fact]
    public async Task Start_WritesBatch_WhenBatchSizeReached()
    {
        var sink = new RecordingSink();
        var pipeline = new IngestionPipeline(
            new IngestOptions { ChannelCapacity = 100, BatchSize = 5, FlushIntervalMs = 5_000 },
            sink);

        pipeline.Start();

        for (var i = 0; i < 5; i++)
        {
            pipeline.TryEnqueueLog(Log($"m{i}"));
        }

        Assert.True(await pipeline.FlushAsync(TimeSpan.FromSeconds(10)));

        var batch = Assert.Single(sink.LogBatches);
        Assert.Equal(5, batch.Count);
        Assert.Equal(5, pipeline.Metrics.LogsWritten);
        Assert.Equal(0, pipeline.LogQueueDepth);

        await pipeline.DisposeAsync();
    }

    [Fact]
    public async Task Start_FlushesPartialBatch_AfterInterval()
    {
        var sink = new RecordingSink();
        var pipeline = new IngestionPipeline(
            new IngestOptions { ChannelCapacity = 100, BatchSize = 1_000, FlushIntervalMs = 50 },
            sink);

        pipeline.Start();
        pipeline.TryEnqueueLog(Log("only"));

        Assert.True(await pipeline.FlushAsync(TimeSpan.FromSeconds(10)));

        var batch = Assert.Single(sink.LogBatches);
        Assert.Single(batch);

        await pipeline.DisposeAsync();
    }

    [Fact]
    public async Task Start_WritesSpansThroughSink()
    {
        var sink = new RecordingSink();
        var pipeline = new IngestionPipeline(
            new IngestOptions { ChannelCapacity = 100, BatchSize = 2, FlushIntervalMs = 50 },
            sink);

        pipeline.Start();
        pipeline.TryEnqueueSpan(Span("t1", "s1"));
        pipeline.TryEnqueueSpan(Span("t1", "s2"));

        Assert.True(await pipeline.FlushAsync(TimeSpan.FromSeconds(10)));

        Assert.Single(sink.SpanBatches);
        Assert.Equal(2, pipeline.Metrics.SpansWritten);

        await pipeline.DisposeAsync();
    }

    [Fact]
    public async Task WriteFailure_GoesToSpool()
    {
        var sink = new RecordingSink { ThrowOnWrite = true };
        var spoolDirectory = Path.Combine(_root, "spool");

        var pipeline = new IngestionPipeline(
            new IngestOptions
            {
                ChannelCapacity = 10,
                BatchSize = 1,
                FlushIntervalMs = 20,
                WriteRetries = 0,
                SpoolDirectory = spoolDirectory,
            },
            sink);

        pipeline.Start();
        pipeline.TryEnqueueLog(Log("boom"));

        Assert.True(await pipeline.FlushAsync(TimeSpan.FromSeconds(10)));

        var files = Directory.GetFiles(spoolDirectory, "logs_*.ndjson");
        var file = Assert.Single(files);
        Assert.Contains("boom", await File.ReadAllTextAsync(file), StringComparison.Ordinal);
        Assert.Equal(1, pipeline.Metrics.SpoiledBatches);
        Assert.True(pipeline.Metrics.WriteFailures > 0);

        await pipeline.DisposeAsync();
    }

    [Fact]
    public async Task ReplaySpool_WritesAndDeletesFiles()
    {
        var spoolDirectory = Path.Combine(_root, "spool");

        // 先制造一个 spool 文件
        var failing = new RecordingSink { ThrowOnWrite = true };
        var producer = new IngestionPipeline(
            new IngestOptions
            {
                ChannelCapacity = 10,
                BatchSize = 1,
                FlushIntervalMs = 20,
                WriteRetries = 0,
                SpoolDirectory = spoolDirectory,
            },
            failing);

        producer.Start();
        producer.TryEnqueueLog(Log("replay-me"));
        Assert.True(await producer.FlushAsync(TimeSpan.FromSeconds(10)));
        await producer.DisposeAsync();

        Assert.Single(Directory.GetFiles(spoolDirectory, "logs_*.ndjson"));

        // 再重放到正常 sink
        var healthy = new RecordingSink();
        var consumer = new IngestionPipeline(new IngestOptions { SpoolDirectory = spoolDirectory }, healthy);

        var result = await consumer.ReplaySpoolAsync();

        Assert.True(result.IsFullSuccess, string.Join("; ", result.Errors));
        Assert.Equal(1, result.Replayed);
        Assert.Equal(0, result.Failed);
        Assert.Empty(Directory.GetFiles(spoolDirectory, "*.ndjson"));

        var batch = Assert.Single(healthy.LogBatches);
        Assert.Equal("replay-me", batch[0].Message);

        await consumer.DisposeAsync();
    }

    [Fact]
    public async Task StopAsync_DrainsRemainingItems()
    {
        var sink = new RecordingSink();
        var pipeline = new IngestionPipeline(
            new IngestOptions { ChannelCapacity = 100, BatchSize = 1_000, FlushIntervalMs = 10_000 },
            sink);

        pipeline.Start();

        for (var i = 0; i < 7; i++)
        {
            pipeline.TryEnqueueLog(Log($"m{i}"));
        }

        // 间隔很长，只能靠 Stop 排空
        await pipeline.StopAsync();

        Assert.Single(sink.LogBatches);
        Assert.Equal(7, sink.LogBatches[0].Count);
    }

    [Fact]
    public void Options_Validation_RejectsInvalidValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new IngestOptions { ChannelCapacity = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new IngestOptions { BatchSize = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new IngestOptions { FlushIntervalMs = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new IngestOptions { SpoolMaxBytes = -1 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new IngestOptions { WriteRetries = -1 }.Validate());
    }

    public void Dispose()
    {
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

    private static LogEntry Log(string message) => new()
    {
        LogId = Guid.NewGuid(),
        Timestamp = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
        ServiceName = "svc",
        Level = TelemetryLevel.Info,
        Message = message,
    };

    private static SpanEntry Span(string traceId, string spanId) => new()
    {
        TraceId = traceId,
        SpanId = spanId,
        ServiceName = "svc",
        OperationName = "op",
        StartTime = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
        EndTime = new DateTime(2026, 12, 13, 10, 0, 0, 1, DateTimeKind.Utc),
    };

    private sealed class RecordingSink : ITelemetrySink
    {
        private readonly object _gate = new();
        private readonly List<IReadOnlyList<LogEntry>> _logBatches = [];
        private readonly List<IReadOnlyList<SpanEntry>> _spanBatches = [];

        public bool ThrowOnWrite { get; init; }

        public IReadOnlyList<IReadOnlyList<LogEntry>> LogBatches
        {
            get
            {
                lock (_gate)
                {
                    return _logBatches.ToArray();
                }
            }
        }

        public IReadOnlyList<IReadOnlyList<SpanEntry>> SpanBatches
        {
            get
            {
                lock (_gate)
                {
                    return _spanBatches.ToArray();
                }
            }
        }

        public Task WriteLogsAsync(IReadOnlyList<LogEntry> batch, CancellationToken cancellationToken)
        {
            if (ThrowOnWrite)
            {
                throw new InvalidOperationException("simulated write failure");
            }

            lock (_gate)
            {
                _logBatches.Add(batch.ToArray());
            }

            return Task.CompletedTask;
        }

        public Task WriteSpansAsync(IReadOnlyList<SpanEntry> batch, CancellationToken cancellationToken)
        {
            if (ThrowOnWrite)
            {
                throw new InvalidOperationException("simulated write failure");
            }

            lock (_gate)
            {
                _spanBatches.Add(batch.ToArray());
            }

            return Task.CompletedTask;
        }
    }
}
