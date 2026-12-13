using TraceDuck.Core.Configuration;
using TraceDuck.Core.Ingest;
using TraceDuck.Core.Query;
using TraceDuck.Core.Storage;
using TraceDuck.Query;
using TraceDuck.Query.Sqlite;
using TraceDuck.Storage;
using TraceDuck.Storage.Sqlite;
using TraceDuck.Storage.Writers;

namespace TraceDuck.Server.Storage;

/// <summary>
/// 存储后端的组合根：按 <see cref="StorageOptions.Backend"/> 装配整套实现（元数据、目录、写入器、
/// 三类查询）。设计文档 §5.10。
/// <para>
/// 上层（端点、管线）只看到接口，因此切换后端不需要改业务代码；
/// 差异全部集中在这里，启动日志会打印实际使用的后端。
/// </para>
/// </summary>
public sealed class StorageRuntime : IDisposable
{
    private readonly ITelemetrySink _writer;
    private readonly StorageEnvironment? _duck;
    private readonly ServerLock? _lock;
    private readonly SqliteMetaStore? _sqliteMeta;
    private readonly SqliteDayStore? _sqliteStore;
    private readonly Func<(bool Ready, string? Reason)> _readiness;
    private bool _disposed;

    private StorageRuntime(
        StorageBackendKind backend,
        StoragePaths paths,
        StorageOptions options,
        IMetaStore meta,
        IStorageCatalog catalog,
        ITelemetrySink writer,
        ILogQueryStore logs,
        ITraceQueryStore traces,
        IMetadataQueryStore metadata,
        Func<(bool Ready, string? Reason)> readiness,
        StorageEnvironment? duck = null,
        ServerLock? serverLock = null,
        SqliteMetaStore? sqliteMeta = null,
        SqliteDayStore? sqliteStore = null)
    {
        Backend = backend;
        Paths = paths;
        Options = options;
        Meta = meta;
        Catalog = catalog;
        Writer = writer;
        Logs = logs;
        Traces = traces;
        Metadata = metadata;
        _readiness = readiness;
        _duck = duck;
        _lock = serverLock;
        _sqliteMeta = sqliteMeta;
        _sqliteStore = sqliteStore;
        _writer = writer;
    }

    /// <summary>实际使用的后端。</summary>
    public StorageBackendKind Backend { get; }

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
    public string BackendName => Backend == StorageBackendKind.Sqlite ? "sqlite" : "duckdb";

    /// <summary>
    /// DuckDB 后端的具体环境；SQLite 后端为 <see langword="null"/>。
    /// <para>
    /// 只给需要直接拿 <c>DayFileHandle</c> 的诊断/测试使用，业务代码不应依赖它。
    /// </para>
    /// </summary>
    public StorageEnvironment? DuckDbEnvironment => _duck;

    /// <summary>
    /// 按配置打开存储。DuckDB 走 <see cref="StorageEnvironment"/>；SQLite 复用同一套目录、
    /// 实例锁与元数据语义，只是换了实现。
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

        var backend = options.ResolveBackend()!.Value;

        return backend == StorageBackendKind.Sqlite
            ? await OpenSqliteAsync(options, limits, baseDirectory, cancellationToken).ConfigureAwait(false)
            : OpenDuckDb(options, limits, baseDirectory);
    }

    private static StorageRuntime OpenDuckDb(StorageOptions options, QueryLimits limits, string baseDirectory)
    {
        var environment = StorageEnvironment.Open(options, baseDirectory);
        var router = new QueryRouter(environment.DayFiles);

        return new StorageRuntime(
            StorageBackendKind.DuckDb,
            environment.Paths,
            environment.Options,
            environment.Meta,
            environment.DayFiles,
            new TelemetryWriter(environment.DayFiles, environment.Meta),
            new LogQueryService(router, limits),
            new TraceQueryService(router, limits),
            new MetadataQueryService(router),
            environment.CheckReadiness,
            duck: environment);
    }

    private static async Task<StorageRuntime> OpenSqliteAsync(
        StorageOptions options,
        QueryLimits limits,
        string baseDirectory,
        CancellationToken cancellationToken)
    {
        var root = DataDirectoryResolver.Resolve(options.DataDir, baseDirectory);
        options.DataDir = root;

        var paths = new StoragePaths(root);
        paths.EnsureCreated();

        if (!paths.IsWritable())
        {
            throw new IOException(
                $"数据目录不可写：{root}。请把 DataDir 配置到有写入权限的位置（例如应用安装目录之外）。");
        }

        // 与 DuckDB 后端共用同一把实例锁：同一个数据目录不能同时被两种后端打开
        var serverLock = ServerLock.Acquire(paths.LockFilePath);
        SqliteMetaStore? meta = null;
        SqliteDayStore? store = null;

        try
        {
            meta = new SqliteMetaStore(Path.Combine(paths.MetaDirectory, "system.sqlite"));
            store = new SqliteDayStore(paths, meta);

            // 历史日期封存：建索引并释放写入连接。
            // SQLite 的索引在导入后才建，否则旧日期永远缺索引（查询会退化成全表扫描）。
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
                StorageBackendKind.Sqlite,
                paths,
                options,
                meta,
                store,
                new SqliteTelemetryWriter(store, meta),
                new SqliteLogQueryStore(store, limits),
                new SqliteTraceQueryStore(store, limits),
                new SqliteMetadataQueryStore(store),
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
                serverLock: serverLock,
                sqliteMeta: meta,
                sqliteStore: store);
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

        _sqliteStore?.Dispose();
        _sqliteMeta?.Dispose();

        // DuckDB 的 StorageEnvironment 自己会释放 DayFiles / Meta / Lock
        _duck?.Dispose();
        _lock?.Dispose();
    }
}
