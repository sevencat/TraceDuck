using TraceDuck.Core.Query;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Time;
using TraceDuck.Query.Sqlite;
using TraceDuck.Server.Storage;
using TraceDuck.Storage;
using TraceDuck.Storage.Sqlite;
using TraceDuck.Storage.Writers;

namespace TraceDuck.UnitTests;

/// <summary>
/// 存储后端的选择与装配。设计文档 §5.10、§14。
/// </summary>
public sealed class StorageBackendSelectionTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "traceduck-backend", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("duckdb", StorageBackendKind.DuckDb)]
    [InlineData("SQLite", StorageBackendKind.Sqlite)]
    [InlineData("  sqlite  ", StorageBackendKind.Sqlite)]
    [InlineData("", StorageBackendKind.DuckDb)]
    public void ResolveBackend_AcceptsKnownValues(string value, StorageBackendKind expected)
    {
        var options = new StorageOptions { Backend = value };

        Assert.Equal(expected, options.ResolveBackend());
        options.Validate();
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("duck")]
    public void ResolveBackend_UnknownValue_ReturnsNullAndFailsValidation(string value)
    {
        var options = new StorageOptions { Backend = value };

        Assert.Null(options.ResolveBackend());

        var ex = Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
        // 错误提示必须列出可选值，便于照着改配置
        Assert.Contains("duckdb", ex.Message, StringComparison.Ordinal);
        Assert.Contains("sqlite", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenAsync_DuckDb_ExposesConcreteEnvironment()
    {
        using var runtime = await StorageRuntime.OpenAsync(
            new StorageOptions { DataDir = Path.Combine(_root, "duck"), Backend = "duckdb" },
            new QueryLimits(),
            AppContext.BaseDirectory);

        Assert.Equal(StorageBackendKind.DuckDb, runtime.Backend);
        Assert.Equal("duckdb", runtime.BackendName);
        Assert.NotNull(runtime.DuckDbEnvironment);
        Assert.NotNull(runtime.Meta);
        Assert.NotNull(runtime.Catalog);
        Assert.NotNull(runtime.Writer);
        Assert.NotNull(runtime.Logs);
        Assert.NotNull(runtime.Traces);
        Assert.NotNull(runtime.Metadata);
        Assert.True(runtime.CheckReadiness().Ready);
    }

    [Fact]
    public async Task OpenAsync_Sqlite_ExposesSqliteImplementations()
    {
        using var runtime = await StorageRuntime.OpenAsync(
            new StorageOptions { DataDir = Path.Combine(_root, "sqlite"), Backend = "sqlite" },
            new QueryLimits(),
            AppContext.BaseDirectory);

        Assert.Equal(StorageBackendKind.Sqlite, runtime.Backend);
        Assert.Equal("sqlite", runtime.BackendName);
        // SQLite 没有日文件句柄概念
        Assert.Null(runtime.DuckDbEnvironment);

        Assert.IsType<SqliteMetaStore>(runtime.Meta);
        Assert.IsType<SqliteDayStore>(runtime.Catalog);
        Assert.IsType<SqliteTelemetryWriter>(runtime.Writer);
        Assert.IsType<SqliteLogQueryStore>(runtime.Logs);
        Assert.IsType<SqliteTraceQueryStore>(runtime.Traces);
        Assert.IsType<SqliteMetadataQueryStore>(runtime.Metadata);

        Assert.True(runtime.CheckReadiness().Ready);
        Assert.NotNull(runtime.GetFreeDiskBytes());
    }

    [Fact]
    public async Task OpenAsync_Sqlite_EndToEndWriteAndQuery()
    {
        using var runtime = await StorageRuntime.OpenAsync(
            new StorageOptions { DataDir = Path.Combine(_root, "endtoend"), Backend = "sqlite" },
            new QueryLimits(),
            AppContext.BaseDirectory);

        var timestamp = DateTime.UtcNow.Date.AddHours(10);
        var entry = new LogEntry
        {
            LogId = Guid.NewGuid(),
            Timestamp = timestamp,
            ServiceName = "svc",
            Environment = "prod",
            Level = TelemetryLevel.Info,
            Message = "backed by sqlite",
        };

        await runtime.Writer.WriteLogsAsync([entry], CancellationToken.None);

        var range = TimeRange.Create(timestamp.AddHours(-1), timestamp.AddHours(1), 7);
        var result = await runtime.Logs.SearchAsync(
            range, new LogQueryFilters { Keyword = "sqlite" }, 10, null, true, 0, [], CancellationToken.None);

        Assert.Equal(1, result.Total);
        Assert.Equal("backed by sqlite", result.Items[0].MessagePreview);

        var detail = await runtime.Logs.GetDetailAsync(entry.LogId, timestamp, CancellationToken.None);
        Assert.NotNull(detail);
        Assert.Equal("svc", detail.Service);

        // 目录接口能看到刚写入的那天
        Assert.Contains(DateOnly.FromDateTime(timestamp), runtime.Catalog.ListDays());
    }

    [Fact]
    public async Task OpenAsync_RejectsUnknownBackend()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => StorageRuntime.OpenAsync(
            new StorageOptions { DataDir = Path.Combine(_root, "bad"), Backend = "postgres" },
            new QueryLimits(),
            AppContext.BaseDirectory));
    }

    [Fact]
    public async Task OpenAsync_SameDirectoryTwice_SecondFailsOnLock()
    {
        var directory = Path.Combine(_root, "locked");

        using var first = await StorageRuntime.OpenAsync(
            new StorageOptions { DataDir = directory, Backend = "sqlite" },
            new QueryLimits(),
            AppContext.BaseDirectory);

        // 同一数据目录不能被两个实例（含两种后端）同时打开
        await Assert.ThrowsAsync<ServerLockException>(() => StorageRuntime.OpenAsync(
            new StorageOptions { DataDir = directory, Backend = "duckdb" },
            new QueryLimits(),
            AppContext.BaseDirectory));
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
            // 临时目录清理失败不影响结论
        }
    }
}
