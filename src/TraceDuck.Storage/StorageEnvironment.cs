using TraceDuck.Core.Configuration;
using TraceDuck.Core.Time;

namespace TraceDuck.Storage;

/// <summary>
/// 存储环境的组合根：解析目录、创建子目录、获取实例锁、打开元数据库与日文件管理器。
/// 设计文档 §2.5（启动顺序）。
/// </summary>
public sealed class StorageEnvironment : IDisposable
{
    private StorageEnvironment(
        StoragePaths paths,
        StorageOptions options,
        ServerLock serverLock,
        MetaDatabase meta,
        DayFileManager dayFiles)
    {
        Paths = paths;
        Options = options;
        Lock = serverLock;
        Meta = meta;
        DayFiles = dayFiles;
    }

    /// <summary>目录布局。</summary>
    public StoragePaths Paths { get; }

    /// <summary>生效的配置（<see cref="StorageOptions.DataDir"/> 已替换为绝对路径）。</summary>
    public StorageOptions Options { get; }

    /// <summary>单实例锁。</summary>
    public ServerLock Lock { get; }

    /// <summary>元数据库。</summary>
    public MetaDatabase Meta { get; }

    /// <summary>日文件管理器。</summary>
    public DayFileManager DayFiles { get; }

    /// <summary>今天（UTC）。</summary>
    public static DateOnly UtcToday => DateOnly.FromDateTime(DateTime.UtcNow);

    /// <summary>
    /// 按启动顺序初始化存储。
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">配置非法。</exception>
    /// <exception cref="IOException">数据目录不可写。</exception>
    /// <exception cref="ServerLockException">已有实例占用数据目录。</exception>
    public static StorageEnvironment Open(StorageOptions options, string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        options.Validate();

        var root = DataDirectoryResolver.Resolve(options.DataDir, baseDirectory);
        options.DataDir = root;

        var paths = new StoragePaths(root);
        paths.EnsureCreated();

        if (!paths.IsWritable())
        {
            throw new IOException(
                $"数据目录不可写：{root}。请把 DataDir 配置到有写入权限的位置（例如应用安装目录之外）。");
        }

        var serverLock = ServerLock.Acquire(paths.LockFilePath);

        MetaDatabase? meta = null;
        DayFileManager? dayFiles = null;

        try
        {
            meta = new MetaDatabase(paths.MetaDatabasePath, options);
            dayFiles = new DayFileManager(paths, options, meta);

            return new StorageEnvironment(paths, options, serverLock, meta, dayFiles);
        }
        catch
        {
            dayFiles?.Dispose();
            meta?.Dispose();
            serverLock.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 就绪检查：元数据库可读、数据目录可写。
    /// </summary>
    public (bool Ready, string? Reason) CheckReadiness()
    {
        try
        {
            _ = Meta.GetSetting("readiness_probe");
        }
        catch (Exception ex)
        {
            return (false, $"元数据库不可用：{ex.Message}");
        }

        if (!Paths.IsWritable())
        {
            return (false, $"数据目录不可写：{Paths.Root}");
        }

        return (true, null);
    }

    /// <summary>今天（UTC）的日文件路径。</summary>
    public string TodayFilePath => Paths.DayFilePath(DateOnly.FromDateTime(DateTime.UtcNow));

    /// <summary>剩余磁盘空间（字节）；查询失败返回 <see langword="null"/>。</summary>
    public long? GetFreeDiskBytes()
    {
        try
        {
            var root = Path.GetPathRoot(Paths.Root);
            if (string.IsNullOrEmpty(root))
            {
                return null;
            }

            var drive = new DriveInfo(root);
            return drive.AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        DayFiles.Dispose();
        Meta.Dispose();
        Lock.Dispose();
    }
}
