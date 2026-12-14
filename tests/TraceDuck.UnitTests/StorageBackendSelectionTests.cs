using TraceDuck.Core.Query;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Time;
using TraceDuck.Query.Blite;
using TraceDuck.Server.Storage;
using TraceDuck.Storage;
using TraceDuck.Storage.Blite;
using TraceDuck.Storage.Meta;

namespace TraceDuck.UnitTests;

/// <summary>
/// 存储后端的配置解析与装配。设计文档 §5.10、§14。
/// </summary>
public sealed class StorageBackendSelectionTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "traceduck-backend", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("blite", StorageBackendKind.Blite)]
    [InlineData("BLITE", StorageBackendKind.Blite)]
    [InlineData("  blite  ", StorageBackendKind.Blite)]
    [InlineData("", StorageBackendKind.Blite)]
    public void ResolveBackend_AcceptsBliteValues(string value, StorageBackendKind expected)
    {
        var options = new StorageOptions { Backend = value };

        Assert.Equal(expected, options.ResolveBackend());
        options.Validate();
    }

    [Theory]
    [InlineData("duckdb")]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void ResolveBackend_UnknownValue_ReturnsNullAndFailsValidation(string value)
    {
        var options = new StorageOptions { Backend = value };

        Assert.Null(options.ResolveBackend());

        var ex = Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
        // 错误提示必须列出可选值，便于照着改配置
        Assert.Contains("blite", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenAsync_Blite_ExposesBliteImplementations()
    {
        using var runtime = await StorageRuntime.OpenAsync(
            new StorageOptions { DataDir = Path.Combine(_root, "blite"), Backend = "blite" },
            new QueryLimits(),
            AppContext.BaseDirectory);

        Assert.Equal(StorageBackendKind.Blite, runtime.Backend);
        Assert.Equal("blite", runtime.BackendName);

        // 元数据库沿用 SQLite（与遥测存储解耦）
        Assert.IsType<SqliteMetaStore>(runtime.Meta);
        Assert.IsType<BliteDayStore>(runtime.Catalog);
        Assert.IsType<BliteTelemetryWriter>(runtime.Writer);
        Assert.IsType<BliteLogQueryStore>(runtime.Logs);
        Assert.IsType<BliteTraceQueryStore>(runtime.Traces);
        Assert.IsType<BliteMetadataQueryStore>(runtime.Metadata);

        Assert.True(runtime.CheckReadiness().Ready);
        Assert.NotNull(runtime.GetFreeDiskBytes());
    }

    [Fact]
    public async Task OpenAsync_Blite_EndToEndWriteAndQuery()
    {
        using var runtime = await StorageRuntime.OpenAsync(
            new StorageOptions { DataDir = Path.Combine(_root, "blite-e2e"), Backend = "blite" },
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
            Message = "backed by blite",
        };

        await runtime.Writer.WriteLogsAsync([entry], CancellationToken.None);

        var range = TimeRange.Create(timestamp.AddHours(-1), timestamp.AddHours(1), 7);
        var result = await runtime.Logs.SearchAsync(
            range, new LogQueryFilters { Keyword = "blite" }, 10, null, true, 0, [], CancellationToken.None);

        Assert.Equal(1, result.Total);
        Assert.Equal("backed by blite", result.Items[0].MessagePreview);

        var detail = await runtime.Logs.GetDetailAsync(entry.LogId, timestamp, CancellationToken.None);
        Assert.NotNull(detail);
        Assert.Equal("svc", detail.Service);

        // 目录接口能看到刚写入的那天，日文件是 .blite
        Assert.Contains(DateOnly.FromDateTime(timestamp), runtime.Catalog.ListDays());
        Assert.True(File.Exists(((BliteDayStore)runtime.Catalog).DayFilePath(DateOnly.FromDateTime(timestamp))));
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
            new StorageOptions { DataDir = directory, Backend = "blite" },
            new QueryLimits(),
            AppContext.BaseDirectory);

        // 同一数据目录不能被两个实例同时打开
        await Assert.ThrowsAsync<ServerLockException>(() => StorageRuntime.OpenAsync(
            new StorageOptions { DataDir = directory, Backend = "blite" },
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
