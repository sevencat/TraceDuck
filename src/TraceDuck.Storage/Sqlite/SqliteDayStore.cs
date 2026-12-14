using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.Sqlite;
using TraceDuck.Core.Storage;

namespace TraceDuck.Storage.Sqlite;

/// <summary>
/// SQLite 日文件管理：一天一个 <c>data_yyyyMMdd.sqlite</c>，内含 logs / spans / traces 三张表。
/// 设计文档 §5.10。
/// <para>
/// 连接策略：写入侧长期持有一个连接（由 <c>SqliteTelemetryWriter</c> 串行使用）；
/// 查询侧每次操作开独立连接并在用完后释放，因此不需要 DuckDB 那套"读写/只读模式切换"。
/// </para>
/// </summary>
public sealed class SqliteDayStore : IStorageCatalog, IDisposable
{
    private readonly StoragePaths _paths;
    private readonly IMetaStore? _meta;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly ConcurrentDictionary<DateOnly, SqliteConnection> _writers = new();
    private bool _disposed;

    public SqliteDayStore(StoragePaths paths, IMetaStore? meta = null)
    {
        ArgumentNullException.ThrowIfNull(paths);

        _paths = paths;
        _meta = meta;
    }

    /// <summary>日文件的页大小（字节）。见 <see cref="SqliteSchema.PageSize"/>。</summary>
    public static int PageSize => SqliteSchema.PageSize;

    /// <summary>某天日文件的绝对路径。</summary>
    public string DayFilePath(DateOnly day) => Path.Combine(_paths.TelemetryDirectory, SqliteSchema.DayFileName(day));

    /// <summary>已打开的写入连接数量。</summary>
    public int OpenWriterCount => _writers.Count;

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

        foreach (var file in Directory.EnumerateFiles(_paths.TelemetryDirectory, "*.sqlite"))
        {
            if (SqliteSchema.ParseDayFileName(file) is { } day)
            {
                days.Add(day);
            }
        }

        days.Sort();
        return days;
    }

    /// <summary>
    /// 取某天的写入连接（不存在则建表）。
    /// <para>
    /// 返回的连接<b>不是线程安全</b>的：调用方（写入器）已用自己的闸门串行化全部写入。
    /// </para>
    /// </summary>
    /// <exception cref="ObjectDisposedException">已释放。</exception>
    public async Task<SqliteConnection> OpenForWriteAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_writers.TryGetValue(day, out var existing))
        {
            return existing;
        }

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_writers.TryGetValue(day, out existing))
            {
                return existing;
            }

            Directory.CreateDirectory(_paths.TelemetryDirectory);

            var path = DayFilePath(day);
            var created = !File.Exists(path);
            var connection = SqliteConnectionFactory.OpenReadWrite(path);

            try
            {
                SqliteConnectionFactory.Execute(connection, SqliteSchema.CreateTablesSql());

                if (created)
                {
                    WriteMeta(connection, "schema_version", SqliteSchema.SchemaVersion.ToString(CultureInfo.InvariantCulture));
                    WriteMeta(connection, "created_at", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                }
            }
            catch
            {
                connection.Dispose();
                throw;
            }

            _writers[day] = connection;

            _meta?.UpsertDayFile(new DayFileRecord
            {
                Day = day,
                FileName = SqliteSchema.DayFileName(day),
                Status = DayFileStatus.Active,
                PartitionMinutes = 0,
                SchemaVersion = SqliteSchema.SchemaVersion,
                CreatedAt = DateTime.UtcNow,
            });

            return connection;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// 打开某天的只读查询连接；文件不存在返回 <see langword="null"/>。
    /// 调用方负责释放。
    /// </summary>
    public Task<SqliteConnection?> TryOpenForReadAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(SqliteConnectionFactory.TryOpenReadOnly(DayFilePath(day)));
    }

    /// <summary>
    /// 封存某天：关闭写入连接、补齐索引、标记为 closed。
    /// </summary>
    public async Task<bool> TryCloseAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_writers.TryRemove(day, out var connection))
            {
                connection.Dispose();
            }

            var path = DayFilePath(day);

            if (!File.Exists(path))
            {
                return false;
            }

            // 索引在封存时才建：批量导入阶段逐行维护索引会拖慢写入（对比 spike 实测）
            using (var connection2 = SqliteConnectionFactory.OpenReadWrite(path))
            {
                SqliteConnectionFactory.Execute(connection2, SqliteSchema.CreateIndexesSql());
                SqliteConnectionFactory.Execute(connection2, "ANALYZE");
                SqliteConnectionFactory.Execute(connection2, "PRAGMA wal_checkpoint(TRUNCATE)");
            }

            _meta?.UpdateStatus(day, DayFileStatus.Closed, DateTime.UtcNow);
            return true;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// 删除某天：关闭连接后把主文件与 WAL/SHM 一并移到 <c>trash/</c>（保留 7 天便于恢复）。
    /// </summary>
    public async Task<bool> TryDeleteAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_writers.TryRemove(day, out var connection))
            {
                connection.Dispose();
            }

            var path = DayFilePath(day);

            if (!File.Exists(path))
            {
                _meta?.RemoveDayFile(day);
                return false;
            }

            Directory.CreateDirectory(_paths.TrashDirectory);

            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                var source = path + suffix;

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

    /// <summary>该天是否已经建过索引（封存过的日期应为 <see langword="true"/>）。</summary>
    public async Task<bool> HasIndexesAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        using var connection = await TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

        if (connection is null)
        {
            return false;
        }

        using var command = connection.CreateCommand();
        command.CommandText = SqliteSchema.IndexProbeSql;

        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        foreach (var connection in _writers.Values)
        {
            connection.Dispose();
        }

        _writers.Clear();
        _lifecycleGate.Dispose();
    }

    private static void WriteMeta(SqliteConnection connection, string key, string value)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO _meta (key, value) VALUES ($key, $value)";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }
}
