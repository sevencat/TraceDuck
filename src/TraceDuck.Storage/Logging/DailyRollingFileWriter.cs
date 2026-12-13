using System.Globalization;
using System.Text;

namespace TraceDuck.Storage.Logging;

/// <summary>
/// 按 UTC 天滚动的文本日志写入器。设计文档 §12。
/// <para>
/// 行为：
/// <list type="bullet">
/// <item>文件名为 <c>{prefix}-yyyyMMdd.log</c>，日期变化时自动切换；</item>
/// <item>每次重开文件时清理超过保留天数的旧文件（含 <c>.1</c> 备份）；</item>
/// <item>单文件超过上限时改名为 <c>.1</c> 并重开（只保留一份备份）；</item>
/// <item>所有 IO 失败都被吞掉——日志系统自身不能把进程带崩。</item>
/// </list>
/// </para>
/// </summary>
internal sealed class DailyRollingFileWriter : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly FileLoggerOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();

    private StreamWriter? _writer;
    private DateOnly _currentDay;
    private bool _disposed;

    public DailyRollingFileWriter(FileLoggerOptions options, TimeProvider timeProvider)
    {
        _options = options;
        _timeProvider = timeProvider;
    }

    /// <summary>当前 UTC 时间（来自注入的 <see cref="TimeProvider"/>，便于测试）。</summary>
    public DateTimeOffset UtcNow => _timeProvider.GetUtcNow();

    /// <summary>当前日志文件路径；尚未写入过时返回 <see langword="null"/>。</summary>
    public string? CurrentFilePath
    {
        get
        {
            lock (_gate)
            {
                return _writer is null ? null : Path.Combine(_options.Directory, BuildFileName(_currentDay));
            }
        }
    }

    /// <summary>
    /// 写入一行。内部已加锁；任何 IO 异常都被忽略。
    /// </summary>
    public void WriteLine(string line)
    {
        if (string.IsNullOrEmpty(_options.Directory))
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                EnsureWriter();

                if (_writer is null)
                {
                    return;
                }

                _writer.WriteLine(line);
                _writer.Flush();
                _writer.BaseStream.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // 磁盘满、被独占、目录被删：先关掉，下次写入再尝试重开。
                CloseWriter();
            }
        }
    }

    /// <summary>
    /// 清理过期日志文件。
    /// </summary>
    /// <returns>删除的文件数。</returns>
    public int PurgeExpiredFiles()
    {
        if (string.IsNullOrEmpty(_options.Directory) || !Directory.Exists(_options.Directory))
        {
            return 0;
        }

        // RetainDays = 7 表示保留今天 + 前 6 天
        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        var keepFrom = today.AddDays(-(Math.Max(1, _options.RetainDays) - 1));
        var deleted = 0;

        foreach (var file in Directory.EnumerateFiles(_options.Directory, $"{_options.FileNamePrefix}-*.log*"))
        {
            if (!TryParseDay(Path.GetFileName(file), _options.FileNamePrefix, out var day) || day >= keepFrom)
            {
                continue;
            }

            try
            {
                File.Delete(file);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 被占用时跳过，下一轮再试
            }
        }

        return deleted;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CloseWriter();
        }
    }

    private void EnsureWriter()
    {
        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);

        if (_writer is not null && today == _currentDay && !IsOverSize())
        {
            return;
        }

        var overSize = _writer is not null && IsOverSize();

        CloseWriter();
        Directory.CreateDirectory(_options.Directory);

        _currentDay = today;
        var path = Path.Combine(_options.Directory, BuildFileName(today));

        if (overSize)
        {
            RollToBackup(path);
        }

        var stream = new FileStream(
            path,
            FileMode.Append,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1,
            FileOptions.None);

        // AutoFlush + 无缓冲流：每行立即落到操作系统，便于 tail/排查，也避免崩溃时丢掉缓冲内容
        _writer = new StreamWriter(stream, Utf8NoBom) { AutoFlush = true };

        // 每次重开（启动、跨天、超限）都做一次清理，低频且开销可忽略
        PurgeExpiredFiles();
    }

    private bool IsOverSize() =>
        _options.MaxFileBytes > 0
        && _writer?.BaseStream is FileStream stream
        && stream.Length >= _options.MaxFileBytes;

    private static void RollToBackup(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            var backup = path + ".1";
            if (File.Exists(backup))
            {
                File.Delete(backup);
            }

            File.Move(path, backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 改名失败就继续追加原文件，不阻塞写入
        }
    }

    private void CloseWriter()
    {
        if (_writer is null)
        {
            return;
        }

        try
        {
            _writer.Flush();
            _writer.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException)
        {
            // 关闭失败不影响后续
        }
        finally
        {
            _writer = null;
        }
    }

    private string BuildFileName(DateOnly day) => $"{_options.FileNamePrefix}-{day:yyyyMMdd}.log";

    internal static bool TryParseDay(string fileName, string prefix, out DateOnly day)
    {
        day = default;

        if (!fileName.StartsWith(prefix + "-", StringComparison.Ordinal))
        {
            return false;
        }

        var rest = fileName[(prefix.Length + 1)..];
        if (rest.Length < 8)
        {
            return false;
        }

        return DateOnly.TryParseExact(
            rest[..8],
            "yyyyMMdd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out day);
    }
}
