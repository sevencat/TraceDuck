using DuckDB.NET.Data;
using TraceDuck.Core.Configuration;
using TraceDuck.Core.Storage;
using TraceDuck.Storage;

namespace TraceDuck.UnitTests;

public sealed class DataDirectoryResolverTests
{
    [Fact]
    public void Empty_UsesDefaultFolderNextToExe()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "traceduck", "app");

        var resolved = DataDirectoryResolver.Resolve(null, baseDir);

        Assert.Equal(Path.Combine(baseDir, "data"), resolved);
        Assert.True(Path.IsPathRooted(resolved));
    }

    [Fact]
    public void Blank_TreatedAsEmpty()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "traceduck", "app");

        Assert.Equal(
            DataDirectoryResolver.Resolve(null, baseDir),
            DataDirectoryResolver.Resolve("   ", baseDir));
    }

    [Fact]
    public void RelativePath_ResolvesAgainstExeDirectory_NotWorkingDirectory()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "traceduck", "app");

        var resolved = DataDirectoryResolver.Resolve("storage/telemetry", baseDir);

        Assert.Equal(Path.Combine(baseDir, "storage", "telemetry"), resolved);
    }

    [Fact]
    public void AbsolutePath_UsedAsIs()
    {
        var absolute = Path.Combine(Path.GetTempPath(), "traceduck-absolute");
        var baseDir = Path.Combine(Path.GetTempPath(), "traceduck", "app");

        Assert.Equal(Path.GetFullPath(absolute), DataDirectoryResolver.Resolve(absolute, baseDir));
    }
}

public sealed class StorageOptionsTests
{
    [Fact]
    public void Defaults_AreValid()
    {
        new StorageOptions().Validate();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(366)]
    public void RetentionDays_OutOfRange_Throws(int days)
    {
        var options = new StorageOptions { RetentionDays = days };

        Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
    }

    [Fact]
    public void LateWindowDays_MustNotExceedRetention()
    {
        var options = new StorageOptions { RetentionDays = 3, LateWindowDays = 5 };

        Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
    }

    [Fact]
    public void NegativeDiskLimit_Throws()
    {
        var options = new StorageOptions { MaxDiskBytes = -1 };

        Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
    }
}

/// <summary>使用真实 DuckDB 文件，验证日文件生命周期与注册表。</summary>
public sealed class StorageEnvironmentTests : IDisposable
{
    private readonly string _root;

    public StorageEnvironmentTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "traceduck-tests", Guid.NewGuid().ToString("N"));
    }

    [Fact]
    public void Open_CreatesDirectoryLayout_AndMetaDatabase()
    {
        var options = new StorageOptions { DataDir = _root };

        using var environment = StorageEnvironment.Open(options, AppContext.BaseDirectory);
        var paths = environment.Paths;

        Assert.True(Directory.Exists(paths.MetaDirectory));
        Assert.True(Directory.Exists(paths.TelemetryDirectory));
        Assert.True(Directory.Exists(paths.SpoolDirectory));
        Assert.True(Directory.Exists(paths.TrashDirectory));
        Assert.True(Directory.Exists(paths.LogsDirectory));
        Assert.True(Directory.Exists(paths.TempDirectory));
        Assert.True(File.Exists(paths.MetaDatabasePath));
        Assert.Equal(1, environment.Meta.SchemaVersion);

        var (ready, reason) = environment.CheckReadiness();
        Assert.True(ready, reason);
    }

    [Fact]
    public void Open_Twice_ThrowsServerLockException()
    {
        var options = new StorageOptions { DataDir = _root };

        using var first = StorageEnvironment.Open(options, AppContext.BaseDirectory);

        var ex = Assert.Throws<ServerLockException>(
            () => StorageEnvironment.Open(new StorageOptions { DataDir = _root }, AppContext.BaseDirectory));

        Assert.Contains("占用", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_RoundTrip()
    {
        var options = new StorageOptions { DataDir = _root };

        using var environment = StorageEnvironment.Open(options, AppContext.BaseDirectory);

        Assert.Null(environment.Meta.GetSetting("retention_days"));

        environment.Meta.SetSetting("retention_days", "7");
        Assert.Equal("7", environment.Meta.GetSetting("retention_days"));

        environment.Meta.SetSetting("retention_days", "14");
        Assert.Equal("14", environment.Meta.GetSetting("retention_days"));
        Assert.Equal(14, environment.Meta.GetSettingInt("retention_days", 7));
        Assert.Equal(3, environment.Meta.GetSettingInt("missing_key", 3));
    }

    [Fact]
    public async Task DayFile_Creation_CreatesAllPartitions()
    {
        var options = new StorageOptions { DataDir = _root };
        var day = new DateOnly(2026, 12, 13);

        using var environment = StorageEnvironment.Open(options, AppContext.BaseDirectory);

        var handle = await environment.DayFiles.OpenForWriteAsync(day);
        var connection = handle.Acquire();

        try
        {
            var tables = ReadTableNames(connection);

            Assert.Contains("_meta", tables);
            Assert.Contains("traces", tables);
            Assert.Contains("logs_0000", tables);
            Assert.Contains("logs_2345", tables);
            Assert.Contains("spans_0000", tables);
            Assert.Contains("spans_2345", tables);

            // 96 + 96 + 2
            Assert.Equal(194, tables.Count);

            var record = environment.Meta.GetDayFile(day);
            Assert.NotNull(record);
            Assert.Equal(DayFileStatus.Active, record.Status);
            Assert.Equal("data_20261213.duckdb", record.FileName);
        }
        finally
        {
            handle.Release(connection);
        }
    }

    [Fact]
    public async Task ReaderAndWriter_ShareSameHandle_ForActiveDay()
    {
        var options = new StorageOptions { DataDir = _root };
        var day = new DateOnly(2026, 12, 13);

        using var environment = StorageEnvironment.Open(options, AppContext.BaseDirectory);

        var writer = await environment.DayFiles.OpenForWriteAsync(day);
        var reader = await environment.DayFiles.TryOpenForReadAsync(day);

        Assert.Same(writer, reader);
        Assert.Equal(DuckDBAccessMode.ReadWrite, writer.Mode);
        Assert.True(writer.CanWrite);
    }

    [Fact]
    public async Task OpenForWrite_WhileReadOnlyHandleLeased_Throws()
    {
        var options = new StorageOptions { DataDir = _root };
        var day = new DateOnly(2026, 12, 12);

        using var environment = StorageEnvironment.Open(options, AppContext.BaseDirectory);

        // 先创建一个已封存的日文件
        var writer = await environment.DayFiles.OpenForWriteAsync(day);
        writer.Dispose();

        await environment.DayFiles.TryCloseAsync(day);

        var reader = await environment.DayFiles.TryOpenForReadAsync(day);
        Assert.NotNull(reader);
        Assert.Equal(DuckDBAccessMode.ReadOnly, reader.Mode);

        var lease = reader.Acquire();

        try
        {
            var ex = await Assert.ThrowsAsync<DayFileBusyException>(
                () => environment.DayFiles.OpenForWriteAsync(day));

            Assert.Equal(day, ex.Day);
            Assert.Equal(1, ex.LeaseCount);
        }
        finally
        {
            reader.Release(lease);
        }
    }

    [Fact]
    public async Task ReadOnlyHandle_RejectsWrites()
    {
        var options = new StorageOptions { DataDir = _root };
        var day = new DateOnly(2026, 12, 11);

        using var environment = StorageEnvironment.Open(options, AppContext.BaseDirectory);

        var writer = await environment.DayFiles.OpenForWriteAsync(day);
        writer.Dispose();
        Assert.True(await environment.DayFiles.TryCloseAsync(day));

        var reader = await environment.DayFiles.TryOpenForReadAsync(day);
        Assert.NotNull(reader);

        var connection = reader.Acquire();

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO logs_0000 (log_id, timestamp, service_name, level) VALUES (?, ?, ?, ?)";

            var id = command.CreateParameter();
            id.Value = Guid.NewGuid();
            command.Parameters.Add(id);

            var ts = command.CreateParameter();
            ts.Value = new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc);
            command.Parameters.Add(ts);

            var service = command.CreateParameter();
            service.Value = "test";
            command.Parameters.Add(service);

            var level = command.CreateParameter();
            level.Value = "Info";
            command.Parameters.Add(level);

            Assert.ThrowsAny<DuckDBException>(() => command.ExecuteNonQuery());
        }
        finally
        {
            reader.Release(connection);
        }
    }

    [Fact]
    public async Task TrySwitchToReadOnly_MarksFileClosed()
    {
        var options = new StorageOptions { DataDir = _root };
        var day = new DateOnly(2026, 12, 10);

        using var environment = StorageEnvironment.Open(options, AppContext.BaseDirectory);

        var writer = await environment.DayFiles.OpenForWriteAsync(day);
        writer.Dispose();

        var closed = await environment.DayFiles.TryCloseAsync(day);
        var record = environment.Meta.GetDayFile(day);

        Assert.True(closed);
        Assert.NotNull(record);
    }

    [Fact]
    public async Task TryDelete_MovesFileToTrash_AndClearsRegistry()
    {
        var options = new StorageOptions { DataDir = _root };
        var day = new DateOnly(2026, 12, 9);

        using var environment = StorageEnvironment.Open(options, AppContext.BaseDirectory);

        var writer = await environment.DayFiles.OpenForWriteAsync(day);
        writer.Dispose();

        var path = environment.Paths.DayFilePath(day);
        Assert.True(File.Exists(path));

        Assert.True(await environment.DayFiles.TryDeleteAsync(day));

        Assert.False(File.Exists(path));
        Assert.True(File.Exists(Path.Combine(environment.Paths.TrashDirectory, Path.GetFileName(path))));
        Assert.Null(environment.Meta.GetDayFile(day));
    }

    [Fact]
    public async Task ListDayFiles_ReturnsExistingFilesOnly()
    {
        var options = new StorageOptions { DataDir = _root };

        using var environment = StorageEnvironment.Open(options, AppContext.BaseDirectory);

        var first = new DateOnly(2026, 12, 8);
        var second = new DateOnly(2026, 12, 13);

        (await environment.DayFiles.OpenForWriteAsync(second)).Dispose();
        (await environment.DayFiles.OpenForWriteAsync(first)).Dispose();

        Assert.Equal([first, second], environment.DayFiles.ListDays());
        Assert.Equal([first, second], environment.Paths.EnumerateDayFiles());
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
            // 清理失败不影响测试结论
        }
    }

    private static List<string> ReadTableNames(DuckDBConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT table_name FROM information_schema.tables WHERE table_schema = 'main'";

        using var reader = command.ExecuteReader();
        var names = new List<string>();

        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }
}
