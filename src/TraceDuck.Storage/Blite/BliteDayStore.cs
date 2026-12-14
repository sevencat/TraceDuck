using TraceDuck.Core.Storage;

namespace TraceDuck.Storage.Blite;

/// <summary>
/// BLite 日文件管理：一天一个 <c>data_yyyyMMdd.blite</c>，内含 logs / spans / traces 三个集合。
/// 设计文档 §5.10。
/// <para>
/// BLite 在同一个进程内不能对同一文件同时打开两个上下文（第二次打开会抛
/// <see cref="IOException"/>），因此这里缓存"每天一个上下文"，读与写共用，
/// 每天一把信号量把同一文件上的操作串行化；封存/删除时先等手上的操作结束再释放上下文。
/// </para>
/// </summary>
public sealed class BliteDayStore : IStorageCatalog, IDisposable
{
    private readonly StoragePaths _paths;
    private readonly IMetaStore? _meta;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly Dictionary<DateOnly, DayDatabase> _open = [];
    private bool _disposed;

    public BliteDayStore(StoragePaths paths, IMetaStore? meta = null)
    {
        ArgumentNullException.ThrowIfNull(paths);

        _paths = paths;
        _meta = meta;
    }

    /// <summary>某天日文件的绝对路径。</summary>
    public string DayFilePath(DateOnly day) => Path.Combine(_paths.TelemetryDirectory, BliteSchema.DayFileName(day));

    /// <summary>该天是否已有数据文件。</summary>
    public bool Exists(DateOnly day) => File.Exists(DayFilePath(day));

    /// <inheritdoc />
    public IReadOnlyList<DateOnly> ListDays()
    {
        if (!Directory.Exists(_paths.TelemetryDirectory))
        {
            return [];
        }

        var days = new List<DateOnly>();

        foreach (var file in Directory.EnumerateFiles(_paths.TelemetryDirectory, "*.blite"))
        {
            if (BliteSchema.ParseDayFileName(file) is { } day)
            {
                days.Add(day);
            }
        }

        days.Sort();
        return days;
    }

    /// <summary>
    /// 获取某天的读取租约；文件不存在返回 <see langword="null"/>。
    /// 调用方用 <c>using</c> 释放，期间享有该日文件的独占操作权。
    /// </summary>
    public async Task<BliteDayLease?> TryOpenForReadAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        while (true)
        {
            var database = await GetDatabaseAsync(day, createIfMissing: false, cancellationToken).ConfigureAwait(false);

            if (database is null)
            {
                return null;
            }

            await database.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);

            if (!database.Disposed)
            {
                return new BliteDayLease(database);
            }

            database.Gate.Release();
        }
    }

    /// <summary>
    /// 获取某天的写入租约；文件/上下文不存在则创建并登记日文件记录。
    /// </summary>
    public async Task<BliteDayLease> OpenForWriteAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        while (true)
        {
            var database = (await GetDatabaseAsync(day, createIfMissing: true, cancellationToken).ConfigureAwait(false))!;

            await database.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);

            if (!database.Disposed)
            {
                return new BliteDayLease(database);
            }

            database.Gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> TryCloseAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await DisposeOpenAsync(day, cancellationToken).ConfigureAwait(false);

            if (!File.Exists(DayFilePath(day)))
            {
                return false;
            }

            _meta?.UpdateStatus(day, DayFileStatus.Closed, DateTime.UtcNow);
            return true;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> TryDeleteAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await DisposeOpenAsync(day, cancellationToken).ConfigureAwait(false);

            var path = DayFilePath(day);

            if (!File.Exists(path))
            {
                _meta?.RemoveDayFile(day);
                return false;
            }

            Directory.CreateDirectory(_paths.TrashDirectory);

            // 主文件 + 伴生 WAL 文件一起移走
            foreach (var source in new[] { path, Path.ChangeExtension(path, ".wal") })
            {
                if (!File.Exists(source))
                {
                    continue;
                }

                var target = Path.Combine(_paths.TrashDirectory, Path.GetFileName(source));

                if (File.Exists(target))
                {
                    File.Delete(target);
                }

                File.Move(source, target);
            }

            _meta?.RemoveDayFile(day);
            return true;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        foreach (var database in _open.Values)
        {
            try
            {
                database.Disposed = true;
                database.Db.Dispose();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // 释放失败不影响进程退出
            }
        }

        _open.Clear();
        _lifecycleGate.Dispose();
    }

    private async Task<DayDatabase?> GetDatabaseAsync(DateOnly day, bool createIfMissing, CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_open.TryGetValue(day, out var existing))
            {
                return existing;
            }

            var path = DayFilePath(day);

            if (!createIfMissing && !File.Exists(path))
            {
                return null;
            }

            Directory.CreateDirectory(_paths.TelemetryDirectory);
            var created = !File.Exists(path);

            var database = new DayDatabase(new BliteDayDbContext(path));
            _open[day] = database;

            if (created)
            {
                _meta?.UpsertDayFile(new DayFileRecord
                {
                    Day = day,
                    FileName = BliteSchema.DayFileName(day),
                    Status = DayFileStatus.Active,
                    PartitionMinutes = 0,
                    SchemaVersion = BliteSchema.SchemaVersion,
                    CreatedAt = DateTime.UtcNow,
                });
            }

            return database;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task DisposeOpenAsync(DateOnly day, CancellationToken cancellationToken)
    {
        if (!_open.Remove(day, out var database))
        {
            return;
        }

        await database.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            database.Disposed = true;

            try
            {
                await database.Db.CheckpointAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // 检查点失败也要把上下文释放掉
            }

            database.Db.Dispose();
        }
        finally
        {
            database.Gate.Release();
        }
    }
}

/// <summary>某天 BLite 上下文的租约；释放时归还该日文件的信号量。</summary>
public sealed class BliteDayLease : IDisposable
{
    private readonly DayDatabase _database;
    private int _disposed;

    internal BliteDayLease(DayDatabase database)
    {
        _database = database;
    }

    /// <summary>该日文件的上下文。</summary>
    public BliteDayDbContext Db => _database.Db;

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _database.Gate.Release();
        }
    }
}

/// <summary>一天的文件上下文与操作信号量。</summary>
internal sealed class DayDatabase
{
    public DayDatabase(BliteDayDbContext db)
    {
        Db = db;
    }

    public BliteDayDbContext Db { get; }

    public SemaphoreSlim Gate { get; } = new(1, 1);

    public bool Disposed { get; set; }
}
