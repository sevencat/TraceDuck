using DuckDB.NET.Data;

namespace TraceDuck.Storage;

/// <summary>
/// 单个日文件的连接持有者。设计文档 §5.5。
/// <para>
/// 一个句柄在生命周期内只有一种访问模式。模式由首次打开决定，M0 实测证明之后用另一种模式打开
/// 不会报错而是静默复用首个配置（写保护会失效），所以禁止绕过句柄直接建连接。
/// </para>
/// </summary>
public sealed class DayFileHandle : IDisposable
{
    private readonly StorageOptions? _options;
    private readonly object _gate = new();
    private readonly HashSet<DuckDBConnection> _connections = [];
    private bool _disposed;

    internal DayFileHandle(DateOnly day, string filePath, DuckDBAccessMode mode, StorageOptions? options)
    {
        Day = day;
        FilePath = filePath;
        Mode = mode;
        _options = options;
    }

    /// <summary>该句柄对应的 UTC 日期。</summary>
    public DateOnly Day { get; }

    /// <summary>日文件的绝对路径。</summary>
    public string FilePath { get; }

    /// <summary>访问模式，创建后不可变。</summary>
    public DuckDBAccessMode Mode { get; }

    /// <summary>是否可写。</summary>
    public bool CanWrite => Mode != DuckDBAccessMode.ReadOnly;

    /// <summary>当前借出的连接数；为 0 才允许切换模式或删除文件。</summary>
    public int LeaseCount
    {
        get
        {
            lock (_gate)
            {
                return _connections.Count;
            }
        }
    }

    /// <summary>是否已释放。</summary>
    public bool IsDisposed
    {
        get
        {
            lock (_gate)
            {
                return _disposed;
            }
        }
    }

    /// <summary>
    /// 借出一个连接。调用方必须 <see cref="Release"/>，否则句柄无法切换或关闭。
    /// </summary>
    /// <exception cref="ObjectDisposedException">句柄已释放。</exception>
    public DuckDBConnection Acquire()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var connection = DuckDbConnectionFactory.Open(
                FilePath,
                Mode,
                _options,
                configureSession: Mode == DuckDBAccessMode.ReadWrite);

            _connections.Add(connection);
            return connection;
        }
    }

    /// <summary>归还连接（内部会关闭并释放）。</summary>
    public void Release(DuckDBConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        lock (_gate)
        {
            if (_connections.Remove(connection))
            {
                connection.Dispose();
            }
        }
    }

    /// <summary>
    /// 强制刷盘。只在没有其他借用时执行，避免与写入竞争。
    /// </summary>
    /// <returns>实际执行返回 <c>true</c>；有连接借出时跳过并返回 <c>false</c>。</returns>
    public bool Checkpoint()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_connections.Count > 0)
            {
                return false;
            }

            using var connection = DuckDbConnectionFactory.Open(FilePath, Mode, _options, configureSession: false);
            using var command = connection.CreateCommand();
            command.CommandText = "CHECKPOINT";
            command.ExecuteNonQuery();
            return true;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            foreach (var connection in _connections)
            {
                connection.Dispose();
            }

            _connections.Clear();
        }
    }
}
