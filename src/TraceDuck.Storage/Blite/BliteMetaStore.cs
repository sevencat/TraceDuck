using System.Globalization;
using BLite.Core.Query;
using TraceDuck.Core.Security;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Time;

namespace TraceDuck.Storage.Blite;

/// <summary>
/// BLite 版元数据库（<c>meta/system.blite</c>）：结构版本、设置、API Key、日文件注册表。
/// 设计文档 §5.2、§5.10。
/// <para>
/// 与遥测数据一样改用 BLite 引擎（文档型），元数据量很小，但语义与原先的 SQLite 元数据库保持一致：
/// 时间统一存 epoch 微秒，日期存 <c>yyyy-MM-dd</c> 文本；全部操作通过一把锁串行化
/// （<see cref="IMetaStore"/> 可能是并发调用的），异步的 BLite API 用同步阻塞封装。
/// </para>
/// </summary>
public sealed class BliteMetaStore : IMetaStore, IDisposable
{
    /// <summary>当前元数据库结构版本。</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>元数据库文件名（位于 <c>meta/</c> 目录下）。</summary>
    public const string FileName = "system.blite";

    private readonly object _gate = new();
    private readonly BliteMetaDbContext _db;
    private bool _disposed;

    public BliteMetaStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        FilePath = path;
        _db = new BliteMetaDbContext(path);
        Initialize();
    }

    /// <summary>元数据库文件路径。</summary>
    public string FilePath { get; }

    /// <inheritdoc />
    public int SchemaVersion { get; private set; }

    private void Initialize()
    {
        lock (_gate)
        {
            var doc = RunSync(_db.SchemaVersions.FindByIdAsync("meta"));

            if (doc is null)
            {
                RunSync(_db.SchemaVersions.UpsertAsync(new BliteMetaSchemaDoc
                {
                    Id = "meta",
                    Version = CurrentSchemaVersion,
                    UpdatedUs = NowMicros(),
                }));

                SchemaVersion = CurrentSchemaVersion;
                return;
            }

            if (doc.Version > CurrentSchemaVersion)
            {
                throw new InvalidOperationException(
                    $"元数据库结构版本 {doc.Version} 高于当前程序支持的 {CurrentSchemaVersion}，请升级 TraceDuck 或恢复备份。");
            }

            SchemaVersion = doc.Version;
        }
    }

    // ---------------- 设置 ----------------

    /// <inheritdoc />
    public string? GetSetting(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var doc = RunSync(_db.Settings.FindByIdAsync(key));
            return doc?.Value;
        }
    }

    /// <inheritdoc />
    public void SetSetting(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            RunSync(_db.Settings.UpsertAsync(new BliteMetaSettingDoc
            {
                Id = key,
                Value = value,
                UpdatedUs = NowMicros(),
            }));
        }
    }

    /// <inheritdoc />
    public int GetSettingInt(string key, int fallback)
    {
        var text = GetSetting(key);

        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
    }

    // ---------------- 日文件注册表 ----------------

    /// <inheritdoc />
    public void UpsertDayFile(DayFileRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            RunSync(_db.DayFiles.UpsertAsync(ToDayFileDoc(record)));
        }
    }

    /// <inheritdoc />
    public bool UpdateStatus(DateOnly day, DayFileStatus status, DateTime? closedAt = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var doc = RunSync(_db.DayFiles.FindByIdAsync(ToDate(day)));

            if (doc is null)
            {
                return false;
            }

            doc.Status = DayFileRecord.ToDbValue(status);
            doc.ClosedUs = ToMicros(closedAt);
            RunSync(_db.DayFiles.UpsertAsync(doc));
            return true;
        }
    }

    /// <inheritdoc />
    public bool RemoveDayFile(DateOnly day)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            return RunSync(_db.DayFiles.DeleteAsync(ToDate(day)));
        }
    }

    /// <inheritdoc />
    public bool AddCounts(DateOnly day, long logs, long spans, long traces)
    {
        if (logs == 0 && spans == 0 && traces == 0)
        {
            return false;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var doc = RunSync(_db.DayFiles.FindByIdAsync(ToDate(day)));

            if (doc is null)
            {
                return false;
            }

            doc.LogCount += logs;
            doc.SpanCount += spans;
            doc.TraceCount += traces;
            RunSync(_db.DayFiles.UpsertAsync(doc));
            return true;
        }
    }

    /// <inheritdoc />
    public DayFileRecord? GetDayFile(DateOnly day)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var doc = RunSync(_db.DayFiles.FindByIdAsync(ToDate(day)));
            return doc is null ? null : ToDayFileRecord(doc);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<DayFileRecord> ListDayFiles()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var docs = RunSync(_db.DayFiles.AsQueryable().ToListAsync());

            return docs
                .OrderBy(static doc => doc.Id, StringComparer.Ordinal)
                .Select(ToDayFileRecord)
                .ToArray();
        }
    }

    // ---------------- API Key ----------------

    /// <inheritdoc />
    public void UpsertApiKey(ApiKeyRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var doc = ToApiKeyDoc(record);
            var existing = RunSync(_db.ApiKeys.FindByIdAsync(record.KeyId));

            // 与原先的 SQL UPSERT 一致：更新已有记录时保留原始创建时间
            if (existing is not null)
            {
                doc.CreatedUs = existing.CreatedUs;
            }

            RunSync(_db.ApiKeys.UpsertAsync(doc));
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ApiKeyRecord> FindApiKeysByPrefix(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var docs = RunSync(_db.ApiKeys.AsQueryable().Where(doc => doc.KeyPrefix == prefix).ToListAsync());

            return docs
                .OrderBy(static doc => doc.CreatedUs)
                .Select(ToApiKeyRecord)
                .ToArray();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ApiKeyRecord> ListApiKeys()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var docs = RunSync(_db.ApiKeys.AsQueryable().ToListAsync());

            return docs
                .OrderBy(static doc => doc.CreatedUs)
                .Select(ToApiKeyRecord)
                .ToArray();
        }
    }

    /// <inheritdoc />
    public ApiKeyRecord? GetApiKey(string keyId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var doc = RunSync(_db.ApiKeys.FindByIdAsync(keyId));
            return doc is null ? null : ToApiKeyRecord(doc);
        }
    }

    /// <inheritdoc />
    public bool SetApiKeyActive(string keyId, bool isActive)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var doc = RunSync(_db.ApiKeys.FindByIdAsync(keyId));

            if (doc is null)
            {
                return false;
            }

            doc.IsActive = isActive;
            RunSync(_db.ApiKeys.UpsertAsync(doc));
            return true;
        }
    }

    /// <inheritdoc />
    public bool RenameApiKey(string keyId, string name)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var doc = RunSync(_db.ApiKeys.FindByIdAsync(keyId));

            if (doc is null)
            {
                return false;
            }

            doc.Name = name;
            RunSync(_db.ApiKeys.UpsertAsync(doc));
            return true;
        }
    }

    /// <inheritdoc />
    public bool DeleteApiKey(string keyId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            return RunSync(_db.ApiKeys.DeleteAsync(keyId));
        }
    }

    /// <inheritdoc />
    public void TouchApiKey(string keyId, DateTime usedAt)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var doc = RunSync(_db.ApiKeys.FindByIdAsync(keyId));

            if (doc is null)
            {
                return;
            }

            doc.LastUsedUs = ToMicros(usedAt);
            RunSync(_db.ApiKeys.UpsertAsync(doc));
        }
    }

    // ---------------- 映射与辅助 ----------------

    private static BliteMetaDayFileDoc ToDayFileDoc(DayFileRecord record) => new()
    {
        Id = ToDate(record.Day),
        FileName = record.FileName,
        Status = DayFileRecord.ToDbValue(record.Status),
        PartitionMinutes = record.PartitionMinutes,
        SchemaVersion = record.SchemaVersion,
        LogCount = record.LogCount,
        SpanCount = record.SpanCount,
        TraceCount = record.TraceCount,
        SizeBytes = record.SizeBytes,
        MinUs = ToMicros(record.MinTime),
        MaxUs = ToMicros(record.MaxTime),
        CreatedUs = ToMicros(record.CreatedAt),
        ClosedUs = ToMicros(record.ClosedAt),
    };

    private static DayFileRecord ToDayFileRecord(BliteMetaDayFileDoc doc) => new()
    {
        Day = DateOnly.ParseExact(doc.Id, "yyyy-MM-dd", CultureInfo.InvariantCulture),
        FileName = doc.FileName,
        Status = DayFileRecord.FromDbValue(doc.Status),
        PartitionMinutes = doc.PartitionMinutes,
        SchemaVersion = doc.SchemaVersion,
        LogCount = doc.LogCount,
        SpanCount = doc.SpanCount,
        TraceCount = doc.TraceCount,
        SizeBytes = doc.SizeBytes,
        MinTime = FromMicros(doc.MinUs),
        MaxTime = FromMicros(doc.MaxUs),
        CreatedAt = FromMicros(doc.CreatedUs),
        ClosedAt = FromMicros(doc.ClosedUs),
    };

    private static BliteMetaApiKeyDoc ToApiKeyDoc(ApiKeyRecord record) => new()
    {
        Id = record.KeyId,
        Name = record.Name,
        KeyPrefix = record.Prefix,
        KeyHash = record.Hash,
        Scopes = ApiKeyScopes.ToStoreValue(record.Scopes),
        CreatedUs = ToMicros(record.CreatedAt) ?? NowMicros(),
        LastUsedUs = ToMicros(record.LastUsedAt),
        IsActive = record.IsActive,
    };

    private static ApiKeyRecord ToApiKeyRecord(BliteMetaApiKeyDoc doc) => new()
    {
        KeyId = doc.Id,
        Name = doc.Name,
        Prefix = doc.KeyPrefix,
        Hash = doc.KeyHash,
        Scopes = ApiKeyScopes.FromStoreValue(doc.Scopes),
        CreatedAt = FromMicros(doc.CreatedUs) ?? DateTime.UnixEpoch,
        LastUsedAt = FromMicros(doc.LastUsedUs),
        IsActive = doc.IsActive,
    };

    private static void RunSync(ValueTask task) => task.AsTask().GetAwaiter().GetResult();

    private static T RunSync<T>(ValueTask<T> task) => task.AsTask().GetAwaiter().GetResult();

    private static void RunSync(Task task) => task.GetAwaiter().GetResult();

    private static T RunSync<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private static long NowMicros() => ToMicros(DateTime.UtcNow)!.Value;

    private static string ToDate(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static long? ToMicros(DateTime? value) =>
        value is null ? null : (long)(Partitions.ToUtc(value.Value) - DateTime.UnixEpoch).TotalMicroseconds;

    private static DateTime? FromMicros(long? micros) =>
        micros is null ? null : DateTime.UnixEpoch.AddTicks(micros.Value * 10);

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

            try
            {
                RunSync(_db.CheckpointAsync());
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // 检查点失败也要释放上下文
            }

            _db.Dispose();
        }
    }
}
