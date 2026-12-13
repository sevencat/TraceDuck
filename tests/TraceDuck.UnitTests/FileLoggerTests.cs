using Microsoft.Extensions.Logging;
using TraceDuck.Storage.Logging;

namespace TraceDuck.UnitTests;

/// <summary>内部文件日志：按 UTC 天滚动、保留清理、大小上限、级别过滤。设计文档 §12。</summary>
public sealed class FileLoggerTests : IDisposable
{
    private readonly string _root;

    public FileLoggerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "traceduck-logs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void Log_CreatesUtcDailyFile_WithContent()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 10, 15, 30, TimeSpan.Zero));
        using var provider = new FileLoggerProvider(Options(_root), clock);

        var logger = provider.CreateLogger("TraceDuck.Test");
        logger.LogInformation("hello {Name}", "world");

        var expected = Path.Combine(_root, "traceduck-20261213.log");

        Assert.True(File.Exists(expected));

        var text = ReadLog(expected);
        Assert.Contains("2026-12-13T10:15:30.000Z", text, StringComparison.Ordinal);
        Assert.Contains("[Information]", text, StringComparison.Ordinal);
        Assert.Contains("TraceDuck.Test", text, StringComparison.Ordinal);
        Assert.Contains("hello world", text, StringComparison.Ordinal);
        Assert.Equal(expected, provider.CurrentFilePath);
    }

    [Fact]
    public void Log_WritesExceptionWithStack()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
        using var provider = new FileLoggerProvider(Options(_root), clock);

        provider.CreateLogger("Test").Log(
            LogLevel.Error,
            new EventId(1, "boom"),
            "failed",
            new InvalidOperationException("disk is not writable"),
            static (state, _) => state);

        var text = ReadLog(Path.Combine(_root, "traceduck-20261213.log"));

        Assert.Contains("[Error]", text, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", text, StringComparison.Ordinal);
        Assert.Contains("disk is not writable", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Log_RespectsMinLevel()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
        var options = Options(_root);
        options.MinLevel = LogLevel.Warning;

        using var provider = new FileLoggerProvider(options, clock);
        var logger = provider.CreateLogger("Test");

        logger.LogInformation("should be skipped");
        logger.LogWarning("should be written");

        var text = ReadLog(Path.Combine(_root, "traceduck-20261213.log"));

        Assert.DoesNotContain("should be skipped", text, StringComparison.Ordinal);
        Assert.Contains("should be written", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Log_RollsOverAtMidnight()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 23, 59, 0, TimeSpan.Zero));
        using var provider = new FileLoggerProvider(Options(_root), clock);
        var logger = provider.CreateLogger("Test");

        logger.LogInformation("day one");

        clock.Now = new DateTimeOffset(2026, 12, 14, 0, 1, 0, TimeSpan.Zero);
        logger.LogInformation("day two");

        Assert.True(File.Exists(Path.Combine(_root, "traceduck-20261213.log")));
        Assert.True(File.Exists(Path.Combine(_root, "traceduck-20261214.log")));

        Assert.Contains("day one", ReadLog(Path.Combine(_root, "traceduck-20261213.log")), StringComparison.Ordinal);
        Assert.Contains("day two", ReadLog(Path.Combine(_root, "traceduck-20261214.log")), StringComparison.Ordinal);
        Assert.Equal(Path.Combine(_root, "traceduck-20261214.log"), provider.CurrentFilePath);
    }

    [Fact]
    public void Purge_DeletesFilesOlderThanRetention_KeepsRecent()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero));

        var expired = Path.Combine(_root, "traceduck-20261201.log");
        var boundary = Path.Combine(_root, "traceduck-20261207.log");
        var recent = Path.Combine(_root, "traceduck-20261212.log");
        var unrelated = Path.Combine(_root, "other-20260101.log");

        File.WriteAllText(expired, "old");
        File.WriteAllText(boundary, "keep boundary");
        File.WriteAllText(recent, "keep");
        File.WriteAllText(unrelated, "not ours");

        using var provider = new FileLoggerProvider(Options(_root, retainDays: 7), clock);
        var deleted = provider.PurgeExpiredFiles();

        Assert.Equal(1, deleted);
        Assert.False(File.Exists(expired));
        Assert.True(File.Exists(boundary));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void Purge_IsTriggeredOnFirstWrite()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero));
        var expired = Path.Combine(_root, "traceduck-20260101.log");
        File.WriteAllText(expired, "old");

        using var provider = new FileLoggerProvider(Options(_root, retainDays: 7), clock);
        provider.CreateLogger("Test").LogInformation("trigger rotation");

        Assert.False(File.Exists(expired));
    }

    [Fact]
    public void MaxFileBytes_RollsToBackupFile()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero));
        var options = Options(_root);
        options.MaxFileBytes = 200;

        using var provider = new FileLoggerProvider(options, clock);
        var logger = provider.CreateLogger("Test");

        for (var i = 0; i < 40; i++)
        {
            logger.LogInformation("line {Index} with padding to exceed the limit quickly", i);
        }

        var current = Path.Combine(_root, "traceduck-20261213.log");
        var backup = current + ".1";

        Assert.True(File.Exists(current));
        Assert.True(File.Exists(backup));
        Assert.True(new FileInfo(current).Length <= 4096);
    }

    [Fact]
    public void MissingDirectory_IsCreatedOnFirstWrite()
    {
        var nested = Path.Combine(_root, "deep", "logs");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero));

        using var provider = new FileLoggerProvider(Options(nested), clock);
        provider.CreateLogger("Test").LogInformation("created");

        Assert.True(Directory.Exists(nested));
        Assert.True(File.Exists(Path.Combine(nested, "traceduck-20261213.log")));
    }

    [Fact]
    public void EmptyDirectory_DisablesFileOutput()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero));
        using var provider = new FileLoggerProvider(Options(string.Empty), clock);

        provider.CreateLogger("Test").LogInformation("ignored");

        Assert.Null(provider.CurrentFilePath);
        Assert.Equal(0, provider.PurgeExpiredFiles());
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

    private static FileLoggerOptions Options(string directory, int retainDays = 7) => new()
    {
        Directory = directory,
        RetainDays = retainDays,
    };

    /// <summary>
    /// 读取正在被写入的日志文件。写入方以 <see cref="FileShare.ReadWrite"/> 打开，
    /// 读取方也必须声明共享写，否则 Windows 会拒绝打开。
    /// </summary>
    private static string ReadLog(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
