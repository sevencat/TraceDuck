using DuckDB.NET.Data;
using TraceDuck.Core.Telemetry;
using TraceDuck.Storage;
using TraceDuck.Storage.Writers;

namespace TraceDuck.UnitTests;

/// <summary>写入器：分区路由、跨天拆分、Trace 汇总 upsert。设计文档 §7.3、§7.4。</summary>
public sealed class TelemetryWriterTests : IDisposable
{
    private readonly string _root;
    private readonly StorageEnvironment _environment;
    private readonly TelemetryWriter _writer;

    public TelemetryWriterTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "traceduck-writer", Guid.NewGuid().ToString("N"));
        _environment = StorageEnvironment.Open(new StorageOptions { DataDir = _root }, AppContext.BaseDirectory);
        _writer = new TelemetryWriter(_environment.DayFiles, _environment.Meta);
    }

    [Fact]
    public async Task WriteLogs_RoutesToPartitionTable()
    {
        var timestamp = new DateTime(2026, 12, 13, 10, 31, 0, DateTimeKind.Utc);

        await _writer.WriteLogsAsync([Log(timestamp, "hello")], CancellationToken.None);

        var day = new DateOnly(2026, 12, 13);
        Assert.Equal(1, CountRows(day, "logs_1030"));
        Assert.Equal(0, CountRows(day, "logs_1015"));
        Assert.Equal(1, _environment.Meta.GetDayFile(day)!.LogCount);
    }

    [Fact]
    public async Task WriteLogs_SplitsAcrossDays()
    {
        var first = new DateTime(2026, 12, 12, 23, 59, 0, DateTimeKind.Utc);
        var second = new DateTime(2026, 12, 13, 0, 1, 0, DateTimeKind.Utc);

        await _writer.WriteLogsAsync([Log(first, "a"), Log(second, "b")], CancellationToken.None);

        Assert.Equal(1, CountRows(new DateOnly(2026, 12, 12), "logs_2345"));
        Assert.Equal(1, CountRows(new DateOnly(2026, 12, 13), "logs_0000"));
    }

    [Fact]
    public async Task WriteLogs_RoundTripsAllColumns()
    {
        var timestamp = new DateTime(2026, 12, 13, 9, 15, 30, 123, DateTimeKind.Utc);
        var entry = new LogEntry
        {
            LogId = Guid.NewGuid(),
            Timestamp = timestamp,
            ObservedAt = timestamp.AddMilliseconds(7),
            ServiceName = "order-api",
            Environment = "prod",
            HostName = "host-1",
            LoggerName = "OrderService",
            Level = TelemetryLevel.Warn,
            Message = "order slow",
            Exception = "System.TimeoutException: boom",
            TraceId = new string('a', 32),
            SpanId = new string('b', 16),
            Attributes = new Dictionary<string, string> { ["order.id"] = "ORD-1" },
            Resource = new Dictionary<string, string> { ["service.version"] = "1.2.3" },
        };

        await _writer.WriteLogsAsync([entry], CancellationToken.None);

        using var connection = OpenRead(new DateOnly(2026, 12, 13));
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT log_id, service_name, level, message, exception, trace_id, span_id,
                   json_extract_string(attributes, '$."order.id"') AS order_id,
                   json_extract_string(resource, '$."service.version"') AS version,
                   environment, host_name, logger_name, observed_at
            FROM logs_0915
            """;

        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());

        Assert.Equal(entry.LogId, reader.GetGuid(0));
        Assert.Equal("order-api", reader.GetString(1));
        Assert.Equal("Warn", reader.GetString(2));
        Assert.Equal("order slow", reader.GetString(3));
        Assert.Equal("System.TimeoutException: boom", reader.GetString(4));
        Assert.Equal(new string('a', 32), reader.GetString(5));
        Assert.Equal(new string('b', 16), reader.GetString(6));
        Assert.Equal("ORD-1", reader.GetString(7));
        Assert.Equal("1.2.3", reader.GetString(8));
        Assert.Equal("prod", reader.GetString(9));
        Assert.Equal("host-1", reader.GetString(10));
        Assert.Equal("OrderService", reader.GetString(11));
        Assert.Equal(timestamp.AddMilliseconds(7), reader.GetDateTime(12));
    }

    [Fact]
    public async Task WriteLogs_NullAttributes_AreStoredAsNull()
    {
        await _writer.WriteLogsAsync(
            [Log(new DateTime(2026, 12, 13, 1, 0, 0, DateTimeKind.Utc), "plain")],
            CancellationToken.None);

        using var connection = OpenRead(new DateOnly(2026, 12, 13));
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT attributes IS NULL, resource IS NULL FROM logs_0100";

        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.True(reader.GetBoolean(0));
        Assert.True(reader.GetBoolean(1));
    }

    [Fact]
    public async Task WriteSpans_CreatesTraceSummary()
    {
        var baseTime = new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc);
        var traceId = new string('c', 32);

        await _writer.WriteSpansAsync(
            [
                Span(traceId, "root0001", null, baseTime, 100, SpanStatus.Ok),
                Span(traceId, "child001", "root0001", baseTime.AddMilliseconds(10), 40, SpanStatus.Error),
            ],
            CancellationToken.None);

        Assert.Equal(2, CountRows(new DateOnly(2026, 12, 13), "spans_1100"));

        var summary = ReadTrace(new DateOnly(2026, 12, 13), traceId);

        Assert.Equal("root0001", summary.RootSpanId);
        Assert.Equal(2, summary.SpanCount);
        Assert.Equal(1, summary.ErrorCount);
        Assert.True(summary.HasError);
        Assert.False(summary.IsIncomplete);
        Assert.Equal("svc", summary.RootService);
        Assert.Equal(100_000, summary.DurationUs);
    }

    [Fact]
    public async Task WriteSpans_SecondBatch_AccumulatesSummary()
    {
        var baseTime = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        var traceId = new string('d', 32);

        await _writer.WriteSpansAsync(
            [Span(traceId, "root0001", null, baseTime, 50, SpanStatus.Ok)],
            CancellationToken.None);

        await _writer.WriteSpansAsync(
            [Span(traceId, "child001", "root0001", baseTime.AddMilliseconds(20), 30, SpanStatus.Error)],
            CancellationToken.None);

        var summary = ReadTrace(new DateOnly(2026, 12, 13), traceId);

        Assert.Equal(2, summary.SpanCount);
        Assert.Equal(1, summary.ErrorCount);
        Assert.True(summary.HasError);
        // 第二批没有根 Span，但仍保留了第一批的根信息
        Assert.Equal("root0001", summary.RootSpanId);
        Assert.Equal(50_000, summary.DurationUs);
    }

    [Fact]
    public async Task WriteSpans_DeduplicatesWithinBatch()
    {
        var baseTime = new DateTime(2026, 12, 13, 13, 0, 0, DateTimeKind.Utc);
        var traceId = new string('e', 32);
        var spanId = "dup00001";

        await _writer.WriteSpansAsync(
            [
                Span(traceId, spanId, null, baseTime, 10, SpanStatus.Ok),
                Span(traceId, spanId, null, baseTime, 10, SpanStatus.Ok),
            ],
            CancellationToken.None);

        // 表里仍会写两行（不去重），但汇总按 span_id 去重
        Assert.Equal(2, CountRows(new DateOnly(2026, 12, 13), "spans_1300"));
        Assert.Equal(1, ReadTrace(new DateOnly(2026, 12, 13), traceId).SpanCount);
    }

    [Fact]
    public async Task WriteSpans_RootlessBatch_MarksIncomplete()
    {
        var baseTime = new DateTime(2026, 12, 13, 14, 0, 0, DateTimeKind.Utc);
        var traceId = new string('f', 32);

        await _writer.WriteSpansAsync(
            [Span(traceId, "orphan01", "missing0", baseTime, 10, SpanStatus.Ok)],
            CancellationToken.None);

        var summary = ReadTrace(new DateOnly(2026, 12, 13), traceId);

        Assert.True(summary.IsIncomplete);
        Assert.Null(summary.RootSpanId);
    }

    public void Dispose()
    {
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

    private static LogEntry Log(DateTime timestamp, string message) => new()
    {
        LogId = Guid.NewGuid(),
        Timestamp = timestamp,
        ServiceName = "svc",
        Level = TelemetryLevel.Info,
        Message = message,
    };

    private static SpanEntry Span(
        string traceId,
        string spanId,
        string? parentSpanId,
        DateTime start,
        int durationMs,
        SpanStatus status) => new()
    {
        TraceId = traceId,
        SpanId = spanId,
        ParentSpanId = parentSpanId,
        ServiceName = "svc",
        OperationName = parentSpanId is null ? "GET /" : "child",
        StartTime = start,
        EndTime = start.AddMilliseconds(durationMs),
        DurationUs = durationMs * 1000L,
        Status = status,
    };

    private DuckDBConnection OpenRead(DateOnly day)
    {
        var handle = _environment.DayFiles.TryOpenForReadAsync(day).GetAwaiter().GetResult();
        Assert.NotNull(handle);

        return handle.Acquire();
    }

    private long CountRows(DateOnly day, string table)
    {
        var handle = _environment.DayFiles.TryOpenForReadAsync(day).GetAwaiter().GetResult();
        Assert.NotNull(handle);

        var connection = handle.Acquire();

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT count(*) FROM {table}";

            return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }
        finally
        {
            handle.Release(connection);
        }
    }

    private TraceRow ReadTrace(DateOnly day, string traceId)
    {
        var handle = _environment.DayFiles.TryOpenForReadAsync(day).GetAwaiter().GetResult();
        Assert.NotNull(handle);

        var connection = handle.Acquire();

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT root_span_id, root_service, span_count, error_count, has_error, is_incomplete, duration_us
                FROM traces WHERE trace_id = ?
                """;

            var parameter = command.CreateParameter();
            parameter.Value = traceId;
            command.Parameters.Add(parameter);

            using var reader = command.ExecuteReader();
            Assert.True(reader.Read(), $"trace {traceId} not found");

            return new TraceRow(
                reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetBoolean(4),
                reader.GetBoolean(5),
                reader.IsDBNull(6) ? 0 : Convert.ToInt64(reader.GetValue(6), System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            handle.Release(connection);
        }
    }

    private sealed record TraceRow(
        string? RootSpanId,
        string? RootService,
        long SpanCount,
        long ErrorCount,
        bool HasError,
        bool IsIncomplete,
        long DurationUs);
}
