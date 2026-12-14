using Microsoft.Data.Sqlite;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Telemetry;
using TraceDuck.Storage;
using TraceDuck.Storage.Sqlite;

namespace TraceDuck.UnitTests;

/// <summary>
/// SQLite 存储基座：建表、批量写入、Trace 汇总、目录与元数据。
/// 设计文档 §5.10。
/// </summary>
public sealed class SqliteStorageTests : IDisposable
{
    private readonly string _root;
    private readonly StoragePaths _paths;
    private readonly SqliteMetaStore _meta;
    private readonly SqliteDayStore _store;
    private readonly SqliteTelemetryWriter _writer;

    public SqliteStorageTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "traceduck-sqlite", Guid.NewGuid().ToString("N"));
        _paths = new StoragePaths(_root);
        _paths.EnsureCreated();

        _meta = new SqliteMetaStore(_paths.MetaDatabasePath.Replace("system.duckdb", "system.sqlite", StringComparison.Ordinal));
        _store = new SqliteDayStore(_paths, _meta);
        _writer = new SqliteTelemetryWriter(_store, _meta);
    }

    [Fact]
    public async Task WriteLogs_CreatesDayFileAndCounts()
    {
        var day = new DateOnly(2026, 12, 13);
        var timestamp = new DateTime(2026, 12, 13, 10, 31, 0, DateTimeKind.Utc);

        await _writer.WriteLogsAsync([Log(timestamp, "hello timeout")], CancellationToken.None);

        Assert.True(File.Exists(_store.DayFilePath(day)));
        Assert.Equal(1, Scalar(day, "SELECT count(*) FROM logs"));
        Assert.Equal(1, _meta.GetDayFile(day)!.LogCount);
        Assert.Equal("hello timeout", ScalarString(day, "SELECT message FROM logs LIMIT 1"));
    }

    [Fact]
    public async Task WriteLogs_SplitsAcrossDays()
    {
        var first = new DateTime(2026, 12, 12, 23, 59, 0, DateTimeKind.Utc);
        var second = new DateTime(2026, 12, 13, 0, 1, 0, DateTimeKind.Utc);

        await _writer.WriteLogsAsync([Log(first, "a"), Log(second, "b")], CancellationToken.None);

        Assert.Equal(1, Scalar(new DateOnly(2026, 12, 12), "SELECT count(*) FROM logs"));
        Assert.Equal(1, Scalar(new DateOnly(2026, 12, 13), "SELECT count(*) FROM logs"));
        Assert.Equal([new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13)], _store.ListDays());
    }

    [Fact]
    public async Task WriteSpans_UpsertsTraceSummary()
    {
        var day = new DateOnly(2026, 12, 13);
        var root = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

        await _writer.WriteSpansAsync(
            [
                Span("trace1", "span1", null, root, 100, SpanStatus.Ok),
                Span("trace1", "span2", "span1", root.AddMilliseconds(10), 50, SpanStatus.Error),
            ],
            CancellationToken.None);

        Assert.Equal(2, Scalar(day, "SELECT span_count FROM traces WHERE trace_id = 'trace1'"));
        Assert.Equal(1, Scalar(day, "SELECT error_count FROM traces WHERE trace_id = 'trace1'"));
        Assert.Equal(1, Scalar(day, "SELECT has_error FROM traces WHERE trace_id = 'trace1'"));
        // 跨度 = 最晚结束（root + 100ms）- 最早开始（root）
        Assert.Equal(100_000, Scalar(day, "SELECT duration_us FROM traces WHERE trace_id = 'trace1'"));
        Assert.Equal(2, _meta.GetDayFile(day)!.SpanCount);
        Assert.Equal(1, _meta.GetDayFile(day)!.TraceCount);
    }

    [Fact]
    public async Task WriteSpans_AccumulatesAcrossBatches()
    {
        var day = new DateOnly(2026, 12, 13);
        var start = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

        await _writer.WriteSpansAsync([Span("t", "s1", null, start, 10, SpanStatus.Ok)], CancellationToken.None);
        await _writer.WriteSpansAsync([Span("t", "s2", "s1", start.AddMilliseconds(5), 20, SpanStatus.Ok)], CancellationToken.None);

        Assert.Equal(2, Scalar(day, "SELECT span_count FROM traces WHERE trace_id = 't'"));
        // 第二次批次让结束时间后移到 +25ms；跨度应重算（25ms）而不是把两次跨度相加（30ms）
        Assert.Equal(25_000, Scalar(day, "SELECT duration_us FROM traces WHERE trace_id = 't'"));
    }

    [Fact]
    public async Task TryClose_CreatesIndexes_AndMarksClosed()
    {
        var day = new DateOnly(2026, 12, 13);

        await _writer.WriteLogsAsync([Log(new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc), "x")], CancellationToken.None);

        Assert.False(await _store.HasIndexesAsync(day));

        Assert.True(await _store.TryCloseAsync(day));

        Assert.True(await _store.HasIndexesAsync(day));
        Assert.Equal(DayFileStatus.Closed, _meta.GetDayFile(day)!.Status);
        Assert.Equal(0, _store.OpenWriterCount);
    }

    /// <summary>
    /// 新建的日文件必须是 16 KB 页：这个 PRAGMA 只对空库生效，写错了会被静默忽略。
    /// </summary>
    [Fact]
    public async Task DayFile_Uses16KiloBytePages()
    {
        var day = new DateOnly(2026, 12, 13);

        await _writer.WriteLogsAsync([Log(new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc), "x")], CancellationToken.None);

        Assert.Equal(SqliteDayStore.PageSize, Scalar(day, "PRAGMA page_size"));
    }

    /// <summary>
    /// trace 索引是 partial index：只对非空 trace_id 建条目。
    /// 直接读 sqlite_master 的 DDL 确认，避免"看起来建了但其实还是全量索引"。
    /// </summary>
    [Fact]
    public async Task TraceIndexes_ArePartial()
    {
        var day = new DateOnly(2026, 12, 13);

        await _writer.WriteLogsAsync([Log(new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc), "x")], CancellationToken.None);
        await _store.TryCloseAsync(day);

        var logIndexSql = ScalarString(day, "SELECT sql FROM sqlite_master WHERE name = 'ix_logs_trace'");
        var spanIndexSql = ScalarString(day, "SELECT sql FROM sqlite_master WHERE name = 'ix_spans_trace'");

        Assert.NotNull(logIndexSql);
        Assert.Contains("WHERE trace_id IS NOT NULL", logIndexSql, StringComparison.Ordinal);
        Assert.NotNull(spanIndexSql);
        Assert.Contains("WHERE trace_id IS NOT NULL", spanIndexSql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TryDelete_MovesFileToTrash_AndRemovesRecord()
    {
        var day = new DateOnly(2026, 12, 13);

        await _writer.WriteLogsAsync([Log(new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc), "x")], CancellationToken.None);

        Assert.True(await _store.TryDeleteAsync(day));

        Assert.False(File.Exists(_store.DayFilePath(day)));
        Assert.True(File.Exists(Path.Combine(_paths.TrashDirectory, "data_20261213.sqlite")));
        Assert.Null(_meta.GetDayFile(day));
        Assert.Empty(_store.ListDays());
    }

    [Fact]
    public async Task TryDelete_MissingDay_ReturnsFalse()
    {
        Assert.False(await _store.TryDeleteAsync(new DateOnly(2020, 1, 1)));
    }

    [Fact]
    public async Task TryOpenForRead_MissingDay_ReturnsNull()
    {
        Assert.Null(await _store.TryOpenForReadAsync(new DateOnly(2020, 1, 1)));
    }

    [Fact]
    public void MetaClient_RetentionSettingsRoundTrip()
    {
        Assert.Null(_meta.GetSetting("retention_days"));

        _meta.SetSetting("retention_days", "7");
        Assert.Equal("7", _meta.GetSetting("retention_days"));

        _meta.SetSetting("retention_days", "14");
        Assert.Equal(14, _meta.GetSettingInt("retention_days", 7));
        Assert.Equal(3, _meta.GetSettingInt("missing", 3));
        Assert.Equal(1, _meta.SchemaVersion);
    }

    [Fact]
    public void MetaClient_ApiKeyLifecycle()
    {
        _meta.UpsertApiKey(new ApiKeyRecord
        {
            KeyId = "k_sqlite",
            Name = "prod",
            Prefix = "td_abc",
            Hash = "deadbeef",
            Scopes = TraceDuck.Core.Security.ApiKeyScope.Query,
            CreatedAt = DateTime.UtcNow,
        });

        Assert.Single(_meta.ListApiKeys());
        Assert.Single(_meta.FindApiKeysByPrefix("td_abc"));
        Assert.Empty(_meta.FindApiKeysByPrefix("td_none"));

        Assert.True(_meta.SetApiKeyActive("k_sqlite", false));
        Assert.False(_meta.GetApiKey("k_sqlite")!.IsActive);
        Assert.False(_meta.FindApiKeysByPrefix("td_abc").Single().IsActive);

        Assert.True(_meta.RenameApiKey("k_sqlite", "renamed"));
        Assert.Equal("renamed", _meta.GetApiKey("k_sqlite")!.Name);

        _meta.TouchApiKey("k_sqlite", new DateTime(2026, 12, 13, 1, 2, 3, DateTimeKind.Utc));
        Assert.Equal(new DateTime(2026, 12, 13, 1, 2, 3, DateTimeKind.Utc), _meta.GetApiKey("k_sqlite")!.LastUsedAt);

        Assert.True(_meta.DeleteApiKey("k_sqlite"));
        Assert.Null(_meta.GetApiKey("k_sqlite"));
    }

    [Fact]
    public async Task MetaClient_DayFileRegistry()
    {
        var day = new DateOnly(2026, 12, 13);

        _meta.UpsertDayFile(new DayFileRecord
        {
            Day = day,
            FileName = "data_20261213.sqlite",
            Status = DayFileStatus.Active,
            PartitionMinutes = 0,
            CreatedAt = DateTime.UtcNow,
        });

        Assert.Single(_meta.ListDayFiles());
        Assert.True(_meta.AddCounts(day, 10, 2, 1));

        var record = _meta.GetDayFile(day)!;
        Assert.Equal(10, record.LogCount);
        Assert.Equal(2, record.SpanCount);
        Assert.Equal(1, record.TraceCount);

        Assert.True(_meta.UpdateStatus(day, DayFileStatus.Closed, DateTime.UtcNow));
        Assert.Equal(DayFileStatus.Closed, _meta.GetDayFile(day)!.Status);
        Assert.NotNull(_meta.GetDayFile(day)!.ClosedAt);

        Assert.True(_meta.RemoveDayFile(day));
        Assert.Null(_meta.GetDayFile(day));
    }

    [Fact]
    public async Task MetaClient_Reopen_KeepsSchemaVersion()
    {
        var path = _meta.FilePath;
        _meta.SetSetting("retention_days", "9");
        _meta.Dispose();

        using var reopened = new SqliteMetaStore(path);

        Assert.Equal(1, reopened.SchemaVersion);
        Assert.Equal("9", reopened.GetSetting("retention_days"));
        await Task.CompletedTask;
    }

    /// <summary>日文件的 _meta 表应记录结构版本。</summary>
    [Fact]
    public async Task DayFile_RecordsSchemaVersion()
    {
        var day = new DateOnly(2026, 12, 13);

        await _writer.WriteLogsAsync([Log(new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc), "x")], CancellationToken.None);

        Assert.Equal("1", ScalarString(day, "SELECT value FROM _meta WHERE key = 'schema_version'"));
    }

    private static LogEntry Log(DateTime timestamp, string message) => new()
    {
        LogId = Guid.NewGuid(),
        Timestamp = timestamp,
        ServiceName = "svc",
        Environment = "prod",
        Level = TelemetryLevel.Info,
        Message = message,
        Attributes = new Dictionary<string, string> { ["order.id"] = "ORD-1" },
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

    private long Scalar(DateOnly day, string sql)
    {
        using var connection = Open(day);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private string? ScalarString(DateOnly day, string sql)
    {
        using var connection = Open(day);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = command.ExecuteScalar();
        return value is null or DBNull ? null : value.ToString();
    }

    private SqliteConnection Open(DateOnly day)
    {
        var connection = _store.TryOpenForReadAsync(day).GetAwaiter().GetResult();
        Assert.NotNull(connection);
        return connection;
    }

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
            // 临时目录清理失败不影响测试结论
        }
    }
}
