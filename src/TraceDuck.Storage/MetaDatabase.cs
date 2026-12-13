using System.Data.Common;
using System.Globalization;
using DuckDB.NET.Data;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Time;

namespace TraceDuck.Storage;

/// <summary>
/// 系统元数据库 <c>meta/system.duckdb</c>：结构版本、设置、API Key、日文件注册表。设计文档 §5.2。
/// <para>
/// 单实例、单连接持有；所有方法串行执行（由调用方保证或由本类加锁）。
/// </para>
/// </summary>
public sealed class MetaDatabase : IMetaStore, IDisposable
{
    /// <summary>当前元数据库结构版本。</summary>
    public const int CurrentSchemaVersion = 1;

    private readonly object _gate = new();
    private readonly DuckDBConnection _connection;
    private bool _disposed;

    public MetaDatabase(string path, StorageOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        FilePath = path;
        _connection = DuckDbConnectionFactory.Open(path, DuckDBAccessMode.ReadWrite, options, configureSession: true);
        Initialize();
    }

    /// <summary>元数据库文件路径。</summary>
    public string FilePath { get; }

    /// <summary>当前结构版本（读取自 <c>schema_version</c>）。</summary>
    public int SchemaVersion { get; private set; }

    private void Initialize()
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS schema_version (
                component  VARCHAR PRIMARY KEY,
                version    INTEGER NOT NULL,
                updated_at TIMESTAMP NOT NULL
            );

            CREATE TABLE IF NOT EXISTS app_settings (
                setting_key   VARCHAR PRIMARY KEY,
                setting_value VARCHAR NOT NULL,
                updated_at    TIMESTAMP NOT NULL
            );

            CREATE TABLE IF NOT EXISTS api_keys (
                key_id       VARCHAR PRIMARY KEY,
                name         VARCHAR NOT NULL,
                key_prefix   VARCHAR NOT NULL,
                key_hash     VARCHAR NOT NULL,
                scopes       VARCHAR NOT NULL,
                created_at   TIMESTAMP NOT NULL,
                last_used_at TIMESTAMP,
                is_active    BOOLEAN NOT NULL DEFAULT TRUE
            );

            CREATE TABLE IF NOT EXISTS day_files (
                day               DATE PRIMARY KEY,
                file_name         VARCHAR NOT NULL,
                status            VARCHAR NOT NULL,
                partition_minutes INTEGER NOT NULL,
                schema_version    INTEGER NOT NULL,
                log_count         BIGINT NOT NULL DEFAULT 0,
                span_count        BIGINT NOT NULL DEFAULT 0,
                trace_count       BIGINT NOT NULL DEFAULT 0,
                size_bytes        BIGINT,
                min_time          TIMESTAMP,
                max_time          TIMESTAMP,
                created_at        TIMESTAMP,
                closed_at         TIMESTAMP
            );
            """);

        var rawVersion = QueryScalar(
            "SELECT version FROM schema_version WHERE component = ?",
            args: ["meta"]);

        if (rawVersion is null)
        {
            Execute(
                "INSERT INTO schema_version (component, version, updated_at) VALUES (?, ?, ?)",
                "meta",
                CurrentSchemaVersion,
                DateTime.UtcNow);
            SchemaVersion = CurrentSchemaVersion;
        }
        else
        {
            var version = Convert.ToInt32(rawVersion, CultureInfo.InvariantCulture);

            if (version > CurrentSchemaVersion)
            {
                throw new InvalidOperationException(
                    $"元数据库结构版本 {version} 高于当前程序支持的 {CurrentSchemaVersion}，请升级 TraceDuck 或恢复备份。");
            }

            SchemaVersion = version;
        }
    }

    /// <summary>读取设置；不存在返回 <c>null</c>。</summary>
    public string? GetSetting(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        return QueryScalar(
            "SELECT setting_value FROM app_settings WHERE setting_key = ?",
            args: [key])?.ToString();
    }

    /// <summary>写入或覆盖设置。</summary>
    public void SetSetting(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        Execute(
            """
            INSERT INTO app_settings (setting_key, setting_value, updated_at)
            VALUES (?, ?, ?)
            ON CONFLICT (setting_key) DO UPDATE SET
                setting_value = excluded.setting_value,
                updated_at    = excluded.updated_at
            """,
            key,
            value,
            DateTime.UtcNow);
    }

    /// <summary>读取整数设置；缺失或非法时返回 <paramref name="fallback"/>。</summary>
    public int GetSettingInt(string key, int fallback)
    {
        var text = GetSetting(key);

        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
    }

    /// <summary>写入或覆盖日文件记录。</summary>
    public void UpsertDayFile(DayFileRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        Execute(
            """
            INSERT INTO day_files (day, file_name, status, partition_minutes, schema_version,
                                   log_count, span_count, trace_count, size_bytes, min_time, max_time,
                                   created_at, closed_at)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
            ON CONFLICT (day) DO UPDATE SET
                file_name         = excluded.file_name,
                status            = excluded.status,
                partition_minutes = excluded.partition_minutes,
                schema_version    = excluded.schema_version,
                log_count         = excluded.log_count,
                span_count        = excluded.span_count,
                trace_count       = excluded.trace_count,
                size_bytes        = excluded.size_bytes,
                min_time          = excluded.min_time,
                max_time          = excluded.max_time,
                created_at        = excluded.created_at,
                closed_at         = excluded.closed_at
            """,
            ToDate(record.Day),
            record.FileName,
            DayFileRecord.ToDbValue(record.Status),
            record.PartitionMinutes,
            record.SchemaVersion,
            record.LogCount,
            record.SpanCount,
            record.TraceCount,
            record.SizeBytes,
            ToTimestamp(record.MinTime),
            ToTimestamp(record.MaxTime),
            ToTimestamp(record.CreatedAt),
            ToTimestamp(record.ClosedAt));
    }

    /// <summary>更新状态；记录不存在时返回 <c>false</c>。</summary>
    public bool UpdateStatus(DateOnly day, DayFileStatus status, DateTime? closedAt = null)
    {
        var affected = ExecuteNonQuery(
            "UPDATE day_files SET status = ?, closed_at = ? WHERE day = ?",
            DayFileRecord.ToDbValue(status),
            ToTimestamp(closedAt),
            ToDate(day));

        return affected > 0;
    }

    /// <summary>删除注册表记录。</summary>
    public bool RemoveDayFile(DateOnly day) =>
        ExecuteNonQuery("DELETE FROM day_files WHERE day = ?", ToDate(day)) > 0;

    // ---------------- API Key ----------------

    /// <summary>新增或覆盖一个 API Key（明文不入库，只存哈希）。</summary>
    public void UpsertApiKey(ApiKeyRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        Execute(
            """
            INSERT INTO api_keys (key_id, name, key_prefix, key_hash, scopes, created_at, last_used_at, is_active)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?)
            ON CONFLICT (key_id) DO UPDATE SET
                name         = excluded.name,
                key_prefix   = excluded.key_prefix,
                key_hash     = excluded.key_hash,
                scopes       = excluded.scopes,
                last_used_at = excluded.last_used_at,
                is_active    = excluded.is_active
            """,
            record.KeyId,
            record.Name,
            record.Prefix,
            record.Hash,
            Core.Security.ApiKeyScopes.ToStoreValue(record.Scopes),
            ToTimestamp(record.CreatedAt) ?? ToTimestamp(DateTime.UtcNow),
            ToTimestamp(record.LastUsedAt),
            record.IsActive);
    }

    /// <summary>按前缀查找 Key（前缀不唯一时会返回多条，由调用方逐个比对哈希）。</summary>
    public IReadOnlyList<ApiKeyRecord> FindApiKeysByPrefix(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        return QueryApiKeys("WHERE key_prefix = ?", [prefix]);
    }

    /// <summary>列出全部 Key，按创建时间升序。</summary>
    public IReadOnlyList<ApiKeyRecord> ListApiKeys() => QueryApiKeys(null, null);

    /// <summary>读取单个 Key。</summary>
    public ApiKeyRecord? GetApiKey(string keyId)
    {
        var records = QueryApiKeys("WHERE key_id = ?", [keyId]);
        return records.Count == 0 ? null : records[0];
    }

    /// <summary>启用/禁用。</summary>
    public bool SetApiKeyActive(string keyId, bool isActive) =>
        ExecuteNonQuery("UPDATE api_keys SET is_active = ? WHERE key_id = ?", isActive, keyId) > 0;

    /// <summary>改名。</summary>
    public bool RenameApiKey(string keyId, string name) =>
        ExecuteNonQuery("UPDATE api_keys SET name = ? WHERE key_id = ?", name, keyId) > 0;

    /// <summary>删除。</summary>
    public bool DeleteApiKey(string keyId) =>
        ExecuteNonQuery("DELETE FROM api_keys WHERE key_id = ?", keyId) > 0;

    /// <summary>更新最近使用时间（调用方负责限频，避免每次请求写库）。</summary>
    public void TouchApiKey(string keyId, DateTime usedAt) =>
        ExecuteNonQuery("UPDATE api_keys SET last_used_at = ? WHERE key_id = ?", ToTimestamp(usedAt), keyId);

    private IReadOnlyList<ApiKeyRecord> QueryApiKeys(string? where, object[]? args)
    {
        var sql = """
            SELECT key_id, name, key_prefix, key_hash, scopes, created_at, last_used_at, is_active
            FROM api_keys
            """;

        if (!string.IsNullOrEmpty(where))
        {
            sql += " " + where;
        }

        sql += " ORDER BY created_at ASC";

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using var command = CreateCommand(sql, args);
            using var reader = command.ExecuteReader();

            var records = new List<ApiKeyRecord>();

            while (reader.Read())
            {
                records.Add(new ApiKeyRecord
                {
                    KeyId = reader.GetString(reader.GetOrdinal("key_id")),
                    Name = reader.GetString(reader.GetOrdinal("name")),
                    Prefix = reader.GetString(reader.GetOrdinal("key_prefix")),
                    Hash = reader.GetString(reader.GetOrdinal("key_hash")),
                    Scopes = Core.Security.ApiKeyScopes.FromStoreValue(GetNullableString(reader, "scopes")),
                    CreatedAt = GetNullableTimestamp(reader, "created_at") ?? DateTime.UnixEpoch,
                    LastUsedAt = GetNullableTimestamp(reader, "last_used_at"),
                    IsActive = reader.GetBoolean(reader.GetOrdinal("is_active")),
                });
            }

            return records;
        }
    }

    /// <summary>
    /// 增量累加某天的日志/Span/Trace 计数。设计文档 §5.2（计数允许小幅偏差）。
    /// </summary>
    /// <param name="day">UTC 日期。</param>
    /// <param name="logs">本次新增日志条数。</param>
    /// <param name="spans">本次新增 Span 条数。</param>
    /// <param name="traces">本次涉及的 trace 数。</param>
    /// <returns>是否有对应记录被更新。</returns>
    public bool AddCounts(DateOnly day, long logs, long spans, long traces)
    {
        if (logs == 0 && spans == 0 && traces == 0)
        {
            return false;
        }

        var affected = ExecuteNonQuery(
            """
            UPDATE day_files SET
                log_count   = log_count + ?,
                span_count  = span_count + ?,
                trace_count = trace_count + ?
            WHERE day = ?
            """,
            logs,
            spans,
            traces,
            ToDate(day));

        return affected > 0;
    }

    /// <summary>读取单条记录；不存在返回 <c>null</c>。</summary>
    public DayFileRecord? GetDayFile(DateOnly day)
    {
        var all = QueryDayFiles("WHERE day = ?", [ToDate(day)]);
        return all.Count == 0 ? null : all[0];
    }

    /// <summary>列出全部日文件记录，按日期升序。</summary>
    public IReadOnlyList<DayFileRecord> ListDayFiles() => QueryDayFiles(null, null);

    private IReadOnlyList<DayFileRecord> QueryDayFiles(string? where, object[]? args)
    {
        var sql = """
            SELECT day, file_name, status, partition_minutes, schema_version,
                   log_count, span_count, trace_count, size_bytes, min_time, max_time, created_at, closed_at
            FROM day_files
            """;

        if (!string.IsNullOrEmpty(where))
        {
            sql += " " + where;
        }

        sql += " ORDER BY day ASC";

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using var command = CreateCommand(sql, args);
            using var reader = command.ExecuteReader();

            var records = new List<DayFileRecord>();

            while (reader.Read())
            {
                records.Add(new DayFileRecord
                {
                    Day = ReadDay(reader, "day"),
                    FileName = reader.GetString(reader.GetOrdinal("file_name")),
                    Status = DayFileRecord.FromDbValue(GetNullableString(reader, "status")),
                    PartitionMinutes = reader.GetInt32(reader.GetOrdinal("partition_minutes")),
                    SchemaVersion = reader.GetInt32(reader.GetOrdinal("schema_version")),
                    LogCount = reader.GetInt64(reader.GetOrdinal("log_count")),
                    SpanCount = reader.GetInt64(reader.GetOrdinal("span_count")),
                    TraceCount = reader.GetInt64(reader.GetOrdinal("trace_count")),
                    SizeBytes = GetNullableInt64(reader, "size_bytes"),
                    MinTime = GetNullableTimestamp(reader, "min_time"),
                    MaxTime = GetNullableTimestamp(reader, "max_time"),
                    CreatedAt = GetNullableTimestamp(reader, "created_at"),
                    ClosedAt = GetNullableTimestamp(reader, "closed_at"),
                });
            }

            return records;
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
            _connection.Dispose();
        }
    }

    private void Execute(string sql, params object?[] args)
    {
        ExecuteNonQuery(sql, args);
    }

    private int ExecuteNonQuery(string sql, params object?[] args)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using var command = CreateCommand(sql, args);
            return command.ExecuteNonQuery();
        }
    }

    private object? QueryScalar(string sql, params object?[] args)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using var command = CreateCommand(sql, args);
            var value = command.ExecuteScalar();

            return value is null or DBNull ? null : value;
        }
    }

    private DbCommand CreateCommand(string sql, object?[]? args)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;

        if (args is null)
        {
            return command;
        }

        foreach (var value in args)
        {
            var parameter = command.CreateParameter();
            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }

        return command;
    }

    private static object ToDate(DateOnly day) => new DateTime(day.Year, day.Month, day.Day, 0, 0, 0, DateTimeKind.Unspecified);

    private static object? ToTimestamp(DateTime? value) =>
        value is null ? null : DateTime.SpecifyKind(value.Value, DateTimeKind.Unspecified);

    private static DateOnly ReadDay(DbDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        var value = reader.GetValue(ordinal);

        return value switch
        {
            DateTime dateTime => DateOnly.FromDateTime(dateTime),
            DateOnly dateOnly => dateOnly,
            string text => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => throw new InvalidOperationException($"无法把 {value.GetType().Name} 解析为日期。"),
        };
    }

    private static string? GetNullableString(DbDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static long? GetNullableInt64(DbDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    private static DateTime? GetNullableTimestamp(DbDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);

        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        var value = reader.GetValue(ordinal);

        return value switch
        {
            DateTime dateTime => DateTime.SpecifyKind(dateTime, DateTimeKind.Utc),
            string text => DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal),
            _ => throw new InvalidOperationException($"无法把 {value.GetType().Name} 解析为时间。"),
        };
    }

    /// <summary>把 <see cref="DateOnly"/> 规范为 UTC 日（供外部使用）。</summary>
    public static DateOnly UtcDayOf(DateTime value) => Partitions.DayOf(value);
}
