namespace TraceDuck.Storage;

/// <summary>
/// 单实例独占锁。设计文档 §2.4。
/// <para>
/// 用 <c>locks/server.lock</c> 的独占文件句柄实现：拿不到就说明已有实例在使用同一数据目录。
/// </para>
/// </summary>
public sealed class ServerLock : IDisposable
{
    private readonly FileStream _stream;
    private bool _disposed;

    private ServerLock(FileStream stream)
    {
        _stream = stream;
    }

    /// <summary>锁文件路径。</summary>
    public string Path => _stream.Name;

    /// <summary>
    /// 获取锁。
    /// </summary>
    /// <exception cref="ServerLockException">已被其他实例占用。</exception>
    public static ServerLock Acquire(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        try
        {
            var stream = new FileStream(
                path,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.None);

            var payload = System.Text.Encoding.UTF8.GetBytes(
                $"{Environment.ProcessId}|{DateTime.UtcNow:O}");
            stream.SetLength(0);
            stream.Write(payload);
            stream.Flush(flushToDisk: false);

            return new ServerLock(stream);
        }
        catch (IOException ex)
        {
            throw new ServerLockException(
                $"数据目录已被其他 TraceDuck 实例占用（锁文件：{path}）。请先停止该实例，或为当前实例配置不同的 DataDir。",
                ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new ServerLockException($"无法创建实例锁文件：{path}。请检查目录权限。", ex);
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
        _stream.Dispose();
    }
}

/// <summary>
/// 无法获取单实例锁。
/// </summary>
public sealed class ServerLockException : InvalidOperationException
{
    public ServerLockException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
