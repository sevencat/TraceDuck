using TraceDuck.Core.Configuration;
using TraceDuck.Core.Ingest;
using TraceDuck.Core.Query;
using TraceDuck.Core.Storage;
using TraceDuck.Query.Blite;
using TraceDuck.Storage;
using TraceDuck.Storage.Blite;
using TraceDuck.Storage.Meta;

namespace TraceDuck.Server.Storage;

/// <summary>
/// 存储后端的组合根：按 <see cref="StorageOptions.Backend"/> 装配整套实现（元数据、目录、写入器、
/// 三类查询）。设计文档 §5.10。
/// <para>
/// 上层（端点、管线）只看到接口，因此切换或调整存储实现不需要改业务代码；
/// 差异全部集中在这里，启动日志会打印实际使用的后端。
/// </para>
/// </summary>
public sealed class StorageRuntime : IDisposable
{
    private readonly ITelemetrySink _writer;
    private readonly ServerLock _lock;
    private readonly SqliteMetaStore _metaStore;
    private readonly BliteDayStore _bliteStore;
    private readonly Func<(bool Ready, string? Reason)> _readiness;
    private bool _disposed;

    private StorageRuntime(
        StoragePaths paths,
        StorageOptions options,
        SqliteMetaStore meta,
        BliteDayStore store,
        ITelemetrySink writer,
        ILogQueryStore logs,
        ITraceQueryStore traces,
        IMetadataQueryStore metadata,
        Func<(bool Ready, string? Reason)> readiness,
        ServerLock serverLock)
    {
        Paths = paths;
        Options = options;
        Meta = meta;
        Catalog = store;
        Writer = writer;
        Logs = logs;
        Traces = traces;
        Metadata = metadata;
        _readiness = readiness;
        _metaStore = meta;
        _bliteStore = store;
        _writer = writer;
        _lock = serverLock;
    }

    /// <summary>实际使用的后端。</summary>
    public StorageBackendKind Backend => StorageBackendKind.Blite;

    /// <summary>目录布局。</summary>
    public StoragePaths Paths { get; }

    /// <summary>生效的配置（<c>DataDir</c> 已替换为绝对路径）。</summary>
    public StorageOptions Options { get; }

    /// <summary>元数据（设置、API Key、日文件注册表）。</summary>
    public IMetaStore Meta { get; }

    /// <summary>按天管理遥测数据。</summary>
    public IStorageCatalog Catalog { get; }

    /// <summary>写入落地。</summary>
    public ITelemetrySink Writer { get; }

    /// <summary>日志检索。</summary>
    public ILogQueryStore Logs { get; }

    /// <summary>链路检索。</summary>
    public ITraceQueryStore Traces { get; }

    /// <summary>元数据聚合。</summary>
    public IMetadataQueryStore Metadata { get; }

    /// <summary>后端名（小写），用于日志与统计页。</summary>
    public string BackendName => "blite";

    /// <summary>
    /// 按配置打开存储。当前只支持 BLite：一天一个 <c>data_yyyyMMdd.blite</c>；
    /// 元数据使用 <c>meta/system.sqlite</c>（与遥测数据解耦，体量很小）。
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">配置非法（含未知后端）。</exception>
    /// <exception cref="IOException">数据目录不可写。</exception>
    /// <exception cref="ServerLockException">已有实例占用数据目录。</exception>
    public static async Task<StorageRuntime> OpenAsync(
        StorageOptions options,
        QueryLimits limits,
        string baseDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        // 未知后端在 Validate 里就抛，启动失败并列出可选值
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

        // 同一数据目录只能被一个实例打开
        var serverLock = ServerLock.Acquire(paths.LockFilePath);
        SqliteMetaStore? meta = null;
        BliteDayStore? store = null;

        try
        {
            meta = new SqliteMetaStore(Path.Combine(paths.MetaDirectory, "system.sqlite"));
            store = new BliteDayStore(paths, meta);

            // 历史日期封存：释放上下文并标记 closed
            var today = DateOnly.FromDateTime(DateTime.UtcNow);

            foreach (var day in store.ListDays())
            {
                if (day < today)
                {
                    await store.TryCloseAsync(day, cancellationToken).ConfigureAwait(false);
                }
            }

            var readinessMeta = meta;

            return new StorageRuntime(
                paths,
                options,
                meta,
                store,
                new BliteTelemetryWriter(store, meta),
                new BliteLogQueryStore(store, limits),
                new BliteTraceQueryStore(store, limits),
                new BliteMetadataQueryStore(store),
                () =>
                {
                    try
                    {
                        _ = readinessMeta.GetSetting("readiness_probe");
                    }
                    catch (Exception ex)
                    {
                        return (false, $"元数据库不可用：{ex.Message}");
                    }

                    return paths.IsWritable() ? (true, null) : (false, $"数据目录不可写：{paths.Root}");
                },
                serverLock);
        }
        catch
        {
            store?.Dispose();
            meta?.Dispose();
            serverLock.Dispose();
            throw;
        }
    }

    /// <summary>就绪检查：元数据可读、数据目录可写。</summary>
    public (bool Ready, string? Reason) CheckReadiness() => _readiness();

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

            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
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

        // 先关写入器，再关存储，最后放锁
        if (_writer is IDisposable disposableWriter)
        {
            disposableWriter.Dispose();
        }

        _bliteStore.Dispose();
        _metaStore.Dispose();
        _lock.Dispose();
    }
}
