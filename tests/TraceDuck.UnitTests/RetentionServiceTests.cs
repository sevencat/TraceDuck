using TraceDuck.Core.Storage;
using TraceDuck.Core.Telemetry;
using TraceDuck.Storage;
using TraceDuck.Storage.Blite;

namespace TraceDuck.UnitTests;

/// <summary>
/// 保留策略清理（§5.7.1）：过期日文件移入 trash、今天与窗口内保留、trash 过期文件清理。
/// </summary>
public sealed class RetentionServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "traceduck-retention", Guid.NewGuid().ToString("N"));

    private readonly StoragePaths _paths;
    private readonly BliteMetaStore _meta;
    private readonly BliteDayStore _store;
    private readonly BliteTelemetryWriter _writer;
    private readonly FixedTimeProvider _clock = new(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));

    public RetentionServiceTests()
    {
        _paths = new StoragePaths(_root);
        _paths.EnsureCreated();
        _meta = new BliteMetaStore(Path.Combine(_paths.MetaDirectory, BliteMetaStore.FileName));
        _store = new BliteDayStore(_paths, _meta);
        _writer = new BliteTelemetryWriter(_store, _meta);
    }

    [Fact]
    public async Task RunAsync_DeletesExpiredDays_KeepsTodayAndWindow()
    {
        // 固定 "今天" = 2026-12-14；保留 7 天 => 保留 12-08 ~ 12-14，12-07 及更早过期
        await WriteDayAsync(new DateOnly(2026, 12, 14), "today");
        await WriteDayAsync(new DateOnly(2026, 12, 13), "yesterday");
        await WriteDayAsync(new DateOnly(2026, 12, 8), "boundary");
        await WriteDayAsync(new DateOnly(2026, 12, 7), "expired");
        await WriteDayAsync(new DateOnly(2026, 12, 6), "older");

        var service = new RetentionService(_meta, _store, _paths, _clock);
        var result = await service.RunAsync(7, CancellationToken.None);

        Assert.Equal(new[] { new DateOnly(2026, 12, 6), new DateOnly(2026, 12, 7) }, result.DeletedDays);
        Assert.Empty(result.Failures);

        Assert.Equal(
            new[] { new DateOnly(2026, 12, 8), new DateOnly(2026, 12, 13), new DateOnly(2026, 12, 14) },
            _store.ListDays());

        // 过期文件在注册表里被移除、文件移入 trash
        Assert.Null(_meta.GetDayFile(new DateOnly(2026, 12, 7)));
        Assert.True(File.Exists(Path.Combine(_paths.TrashDirectory, "data_20261207.blite")));

        // 历史日文件被顺带封存（长期运行跨天后不会一直挂着 active）
        Assert.Equal(DayFileStatus.Closed, _meta.GetDayFile(new DateOnly(2026, 12, 8))!.Status);
        Assert.Equal(DayFileStatus.Closed, _meta.GetDayFile(new DateOnly(2026, 12, 13))!.Status);
        // 今天仍然是 active
        Assert.Equal(DayFileStatus.Active, _meta.GetDayFile(new DateOnly(2026, 12, 14))!.Status);
    }

    [Fact]
    public async Task RunAsync_RetentionOneDay_KeepsOnlyToday()
    {
        await WriteDayAsync(new DateOnly(2026, 12, 14), "today");
        await WriteDayAsync(new DateOnly(2026, 12, 13), "yesterday");

        var service = new RetentionService(_meta, _store, _paths, _clock);
        var result = await service.RunAsync(1, CancellationToken.None);

        Assert.Equal(new[] { new DateOnly(2026, 12, 13) }, result.DeletedDays);
        Assert.Equal(new[] { new DateOnly(2026, 12, 14) }, _store.ListDays());
    }

    [Fact]
    public async Task RunAsync_PurgesTrashOlderThanSevenDays()
    {
        var trash = _paths.TrashDirectory;
        var oldFile = Path.Combine(trash, "data_20261201.blite");
        var recentFile = Path.Combine(trash, "data_20261210.blite");

        await File.WriteAllTextAsync(oldFile, "old");
        await File.WriteAllTextAsync(recentFile, "recent");

        // trash 清理按文件最后写入时间判断：早于 7 天的删掉，窗口内的保留
        var now = _clock.GetUtcNow();
        File.SetLastWriteTimeUtc(oldFile, now.AddDays(-8).UtcDateTime);
        File.SetLastWriteTimeUtc(recentFile, now.AddDays(-2).UtcDateTime);

        var service = new RetentionService(_meta, _store, _paths, _clock);
        var result = await service.RunAsync(7, CancellationToken.None);

        Assert.Equal(1, result.TrashDeletedFiles);
        Assert.False(File.Exists(oldFile));
        Assert.True(File.Exists(recentFile));
        Assert.Empty(result.DeletedDays);
    }

    [Fact]
    public async Task RunAsync_NoExpiredDays_ReturnsEmptyResult()
    {
        await WriteDayAsync(new DateOnly(2026, 12, 14), "today");

        var service = new RetentionService(_meta, _store, _paths, _clock);
        var result = await service.RunAsync(7, CancellationToken.None);

        Assert.Empty(result.DeletedDays);
        Assert.Empty(result.Failures);
        Assert.Equal(0, result.TrashDeletedFiles);
        Assert.Equal(0, result.ReclaimedBytes);
    }

    private Task WriteDayAsync(DateOnly day, string message) =>
        _writer.WriteLogsAsync(
            [new LogEntry
            {
                LogId = Guid.NewGuid(),
                Timestamp = new DateTime(day.Year, day.Month, day.Day, 10, 0, 0, DateTimeKind.Utc),
                ServiceName = "svc",
                Environment = "prod",
                Level = TelemetryLevel.Info,
                Message = message,
            }],
            CancellationToken.None);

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

    /// <summary>固定 "今天" 的时间源。</summary>
    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
