using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using DuckDB.NET.Data;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Time;

namespace TraceDuck.Storage;

/// <summary>
/// 句柄正被借用，无法切换模式或删除。设计文档 §5.5 规则 7。
/// </summary>
public sealed class DayFileBusyException : InvalidOperationException
{
    public DayFileBusyException(DateOnly day, int leaseCount)
        : base($"日文件 {day:yyyyMMdd} 仍有 {leaseCount} 个连接借出，请稍后重试。")
    {
        Day = day;
        LeaseCount = leaseCount;
    }

    public DateOnly Day { get; }

    public int LeaseCount { get; }
}

/// <summary>
/// 日文件生命周期管理：创建、打开、切换模式、关闭、删除。设计文档 §5.1 ~ §5.5。
/// <para>
/// 同一日文件在任一时刻只有一个句柄、一种访问模式。查询可复用读写句柄（同配置多连接安全），
/// 但把只读句柄升级为读写、或删除文件，必须等全部连接归还。
/// </para>
/// </summary>
public sealed class DayFileManager : IStorageCatalog, IDisposable
{
    private readonly StoragePaths _paths;
    private readonly StorageOptions _options;
    private readonly MetaDatabase? _meta;
    private readonly ConcurrentDictionary<DateOnly, Entry> _entries = new();
    private bool _disposed;

    public DayFileManager(StoragePaths paths, StorageOptions options, MetaDatabase? meta = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(options);

        _paths = paths;
        _options = options;
        _meta = meta;
    }

    /// <summary>已打开句柄的日文件数量。</summary>
    public int OpenHandleCount => _entries.Count(entry => entry.Value.Handle is { IsDisposed: false });

    /// <summary>
    /// 打开（必要时创建）某天的日文件用于写入。
    /// </summary>
    /// <exception cref="DayFileBusyException">该日文件当前以只读模式打开且有连接未归还。</exception>
    public async Task<DayFileHandle> OpenForWriteAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        var entry = GetEntry(day);
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (entry.Handle is { IsDisposed: false } existing)
            {
                if (existing.Mode == DuckDBAccessMode.ReadWrite)
                {
                    return existing;
                }

                if (existing.LeaseCount > 0)
                {
                    throw new DayFileBusyException(day, existing.LeaseCount);
                }

                entry.Handle = null;
                existing.Dispose();
            }

            var created = !File.Exists(_paths.DayFilePath(day));

            if (created)
            {
                CreateDayFile(day);
            }

            var handle = OpenHandle(day, DuckDBAccessMode.ReadWrite);
            entry.Handle = handle;

            if (!created)
            {
                _meta?.UpdateStatus(day, DayFileStatus.Active);
            }

            return handle;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>
    /// 以只读方式打开某天的日文件；文件不存在返回 <c>null</c>。若已有读写句柄则直接复用。
    /// </summary>
    public async Task<DayFileHandle?> TryOpenForReadAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_paths.DayFilePath(day)))
        {
            return null;
        }

        var entry = GetEntry(day);
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (entry.Handle is { IsDisposed: false } existing)
            {
                return existing;
            }

            var handle = OpenHandle(day, DuckDBAccessMode.ReadOnly);
            entry.Handle = handle;
            return handle;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>
    /// 把已打开的日文件切回只读（例如跨天后）。有连接未归还时返回 <c>false</c>。
    /// </summary>
    public async Task<bool> TrySwitchToReadOnlyAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        var entry = GetEntry(day);
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (entry.Handle is not { IsDisposed: false } existing)
            {
                return true;
            }

            if (existing.Mode == DuckDBAccessMode.ReadOnly)
            {
                return true;
            }

            if (existing.LeaseCount > 0 || !existing.Checkpoint())
            {
                return false;
            }

            entry.Handle = null;
            existing.Dispose();

            entry.Handle = OpenHandle(day, DuckDBAccessMode.ReadOnly);

            _meta?.UpdateStatus(day, DayFileStatus.Closed, DateTime.UtcNow);
            return true;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>
    /// 关闭某天的句柄。有连接未归还时返回 <c>false</c>。
    /// </summary>
    public async Task<bool> TryCloseAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        if (!_entries.TryGetValue(day, out var entry))
        {
            return true;
        }

        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (entry.Handle is not { IsDisposed: false } handle)
            {
                return true;
            }

            if (handle.LeaseCount > 0)
            {
                return false;
            }

            handle.Checkpoint();
            entry.Handle = null;
            handle.Dispose();
            _entries.TryRemove(day, out _);
            return true;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>
    /// 删除某天的日文件：先关闭句柄，再连同 <c>.wal</c> 移到 <c>trash/</c>（保留 7 天便于误删恢复）。
    /// </summary>
    /// <returns>文件不存在返回 <c>false</c>；成功返回 <c>true</c>。</returns>
    /// <exception cref="DayFileBusyException">仍有连接借出。</exception>
    public async Task<bool> TryDeleteAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        var entry = GetEntry(day);
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var path = _paths.DayFilePath(day);
            if (!File.Exists(path))
            {
                _entries.TryRemove(day, out _);
                return false;
            }

            if (entry.Handle is { IsDisposed: false } handle)
            {
                if (handle.LeaseCount > 0)
                {
                    throw new DayFileBusyException(day, handle.LeaseCount);
                }

                handle.Checkpoint();
                entry.Handle = null;
                handle.Dispose();
            }

            Directory.CreateDirectory(_paths.TrashDirectory);

            var target = Path.Combine(_paths.TrashDirectory, Path.GetFileName(path));
            if (File.Exists(target))
            {
                File.Delete(target);
            }

            File.Move(path, target);

            var wal = path + ".wal";
            if (File.Exists(wal))
            {
                var walTarget = target + ".wal";
                if (File.Exists(walTarget))
                {
                    File.Delete(walTarget);
                }

                File.Move(wal, walTarget);
            }

            _entries.TryRemove(day, out _);
            _meta?.RemoveDayFile(day);
            return true;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>已存在的日文件日期，按升序。</summary>
    public IReadOnlyList<DateOnly> ListDays() => _paths.EnumerateDayFiles().ToArray();

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        foreach (var entry in _entries.Values)
        {
            entry.Handle?.Dispose();
            entry.Gate.Dispose();
        }

        _entries.Clear();
    }

    private Entry GetEntry(DateOnly day) => _entries.GetOrAdd(day, static _ => new Entry());

    private DayFileHandle OpenHandle(DateOnly day, DuckDBAccessMode mode) =>
        new(day, _paths.DayFilePath(day), mode, _options);

    private void CreateDayFile(DateOnly day)
    {
        Directory.CreateDirectory(_paths.TelemetryDirectory);

        var path = _paths.DayFilePath(day);

        using (var connection = DuckDbConnectionFactory.Open(path, DuckDBAccessMode.ReadWrite, _options, configureSession: true))
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = BuildSchemaSql();
                command.ExecuteNonQuery();
            }

            using (var command = connection.CreateCommand())
            {
                command.CommandText = "INSERT OR REPLACE INTO _meta (key, value) VALUES (?, ?)";
                WriteMeta(command, "schema_version", DayFileLayout.SchemaVersion.ToString(CultureInfo.InvariantCulture));
                WriteMeta(command, "partition_minutes", Partitions.Minutes.ToString(CultureInfo.InvariantCulture));
                WriteMeta(command, "created_at", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                WriteMeta(command, "data_version", "1");
            }
        }

        _meta?.UpsertDayFile(new DayFileRecord
        {
            Day = day,
            FileName = Path.GetFileName(path),
            Status = DayFileStatus.Active,
            PartitionMinutes = Partitions.Minutes,
            SchemaVersion = DayFileLayout.SchemaVersion,
            CreatedAt = DateTime.UtcNow,
        });
    }

    private static void WriteMeta(DuckDBCommand command, string key, string value)
    {
        command.Parameters.Clear();

        var k = command.CreateParameter();
        k.Value = key;
        command.Parameters.Add(k);

        var v = command.CreateParameter();
        v.Value = value;
        command.Parameters.Add(v);

        command.ExecuteNonQuery();
    }

    private static string BuildSchemaSql()
    {
        var builder = new StringBuilder(64 * 1024);

        builder.AppendLine(DayFileLayout.CreateMetaTableSql);
        builder.AppendLine(DayFileLayout.CreateTracesTableSql);

        foreach (var suffix in DayFileLayout.PartitionSuffixes())
        {
            builder.AppendLine(DayFileLayout.CreateLogTableSql($"logs_{suffix}"));
            builder.AppendLine(DayFileLayout.CreateSpanTableSql($"spans_{suffix}"));
        }

        return builder.ToString();
    }

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public DayFileHandle? Handle { get; set; }
    }
}
