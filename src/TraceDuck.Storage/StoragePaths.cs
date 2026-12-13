using TraceDuck.Core.Time;

namespace TraceDuck.Storage;

/// <summary>
/// 数据目录下的固定路径。设计文档 §5.1。
/// </summary>
public sealed class StoragePaths
{
    private static readonly string[] SubDirectories = ["meta", "telemetry", "spool", "trash", "logs", "temp", "locks"];

    public StoragePaths(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);

        Root = Path.GetFullPath(root);
    }

    /// <summary>数据根目录（绝对路径）。</summary>
    public string Root { get; }

    /// <summary>系统元数据库目录。</summary>
    public string MetaDirectory => Path.Combine(Root, "meta");

    /// <summary>日文件目录。</summary>
    public string TelemetryDirectory => Path.Combine(Root, "telemetry");

    /// <summary>刷盘失败批次的暂存目录。</summary>
    public string SpoolDirectory => Path.Combine(Root, "spool");

    /// <summary>待删除日文件目录。</summary>
    public string TrashDirectory => Path.Combine(Root, "trash");

    /// <summary>服务自身日志目录。</summary>
    public string LogsDirectory => Path.Combine(Root, "logs");

    /// <summary>临时文件目录。</summary>
    public string TempDirectory => Path.Combine(Root, "temp");

    /// <summary>实例锁目录。</summary>
    public string LockDirectory => Path.Combine(Root, "locks");

    /// <summary>系统元数据库文件。</summary>
    public string MetaDatabasePath => Path.Combine(MetaDirectory, "system.duckdb");

    /// <summary>单实例锁文件。</summary>
    public string LockFilePath => Path.Combine(LockDirectory, "server.lock");

    /// <summary>某一天的日文件路径。</summary>
    public string DayFilePath(DateOnly day) => Path.Combine(TelemetryDirectory, Partitions.DayFileName(day));

    /// <summary>
    /// 创建全部子目录；已存在则忽略。
    /// </summary>
    /// <exception cref="IOException">目录无法创建（无权限、路径被占用）。</exception>
    public void EnsureCreated()
    {
        Directory.CreateDirectory(Root);

        foreach (var name in SubDirectories)
        {
            Directory.CreateDirectory(Path.Combine(Root, name));
        }
    }

    /// <summary>
    /// 探测根目录是否可写：写入并删除一个临时文件。
    /// </summary>
    public bool IsWritable()
    {
        try
        {
            Directory.CreateDirectory(Root);

            var probe = Path.Combine(Root, $".write-probe-{Guid.NewGuid():N}");
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                stream.WriteByte(0);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>已存在的日文件（按日期升序）。</summary>
    public IEnumerable<DateOnly> EnumerateDayFiles()
    {
        if (!Directory.Exists(TelemetryDirectory))
        {
            yield break;
        }

        var days = new List<DateOnly>();

        foreach (var file in Directory.EnumerateFiles(TelemetryDirectory, "data_*.duckdb"))
        {
            var name = Path.GetFileNameWithoutExtension(file);

            if (name.Length == "data_yyyyMMdd".Length
                && DateOnly.TryParseExact(
                    name[5..],
                    "yyyyMMdd",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None,
                    out var day))
            {
                days.Add(day);
            }
        }

        days.Sort();

        foreach (var day in days)
        {
            yield return day;
        }
    }
}
