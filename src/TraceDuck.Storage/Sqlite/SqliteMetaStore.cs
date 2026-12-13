using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using TraceDuck.Core.Security;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Time;

namespace TraceDuck.Storage.Sqlite;

/// <summary>
/// SQLite 版元数据库 <c>meta/system.sqlite</c>：结构版本、设置、API Key、日文件注册表。
/// 设计文档 §5.2、§5.10。
/// <para>
/// 与 <see cref="MetaDatabase"/> 同语义，只是换成 SQLite 方言；时间统一存 epoch 微秒的
/// <c>INTEGER</c>，日期存 <c>yyyy-MM-dd</c> 文本，避免依赖引擎的日期类型解析。
/// </para>
/// </summary>
public sealed class SqliteMetaStore : IMetaStore, IDisposable
{
    /// <summary>当前元数据库结构版本。</summary>
    public const int CurrentSchemaVersion = 1;

    private readonly object _gate = new();
    private readonly SqliteConnection _connection;
    private bool _disposed;

    public SqliteMetaStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        FilePath = path;
        _connection = SqliteConnectionFactory.OpenReadWrite(path);
        Initialize();
    }

    /// <summary>元数据库文件路径。</summary>
    public string FilePath { get; }

    /// <inheritdoc />
    public int SchemaVersion { get; private set; }

    private void Initialize()
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS schema_version (
                component  TEXT PRIMARY KEY,
                version    INTEGER NOT NULL,
                updated_us INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS app_settings (
                setting_key   TEXT PRIMARY KEY,
                setting_value TEXT NOT NULL,
                updated_us    INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS api_keys (
                key_id       TEXT PRIMARY KEY,
                name         TEXT NOT NULL,
                key_prefix   TEXT NOT NULL,
                key_hash     TEXT NOT NULL,
                scopes       TEXT NOT NULL,
                created_us   INTEGER NOT NULL,
                last_used_us INTEGER,
                is_active    INTEGER NOT NULL DEFAULT 1
            );

            CREATE TABLE IF NOT EXISTS day_files (
                day               TEXT PRIMARY KEY,
                file_name         TEXT NOT NULL,
                status            TEXT NOT NULL,
                partition_minutes INTEGER NOT NULL,
                schema_version    INTEGER NOT NULL,
                log_count         INTEGER NOT NULL DEFAULT 0,
                span_count        INTEGER NOT NULL DEFAULT 0,
                trace_count       INTEGER NOT NULL DEFAULT 0,
                size_bytes        INTEGER,
                min_us            INTEGER,
                max_us            INTEGER,
                created_us        INTEGER,
                closed_us         INTEGER
            );

            CREATE INDEX IF NOT EXISTS ix_api_keys_prefix ON api_keys(key_prefix);
            """);

        var builder = new Args();
        var sql = $"SELECT version FROM schema_version WHERE component = {builder.P("meta")}";
        var rawVersion = QueryScalar(sql, builder.ToArray());

        if (rawVersion is null)
        {
            var insert = new Args();
            sql = $"""
                INSERT INTO schema_version (component, version, updated_us)
                VALUES ({insert.P("meta")}, {insert.P(CurrentSchemaVersion)}, {insert.P(NowMicros())})
                """;

            Execute(sql, insert.ToArray());
            SchemaVersion = CurrentSchemaVersion;
            return;
        }

        var version = Convert.ToInt32(rawVersion, CultureInfo.InvariantCulture);

        if (version > CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"元数据库结构版本 {version} 高于当前程序支持的 {CurrentSchemaVersion}，请升级 TraceDuck 或恢复备份。");
        }

        SchemaVersion = version;
    }

    // ---------------- 设置 ----------------

    /// <inheritdoc />
    public string? GetSetting(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var builder = new Args();
        var sql = $"SELECT setting_value FROM app_settings WHERE setting_key = {builder.P(key)}";

        return QueryScalar(sql, builder.ToArray())?.ToString();
    }

    /// <inheritdoc />
    public void SetSetting(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        var builder = new Args();
        var sql = $"""
            INSERT INTO app_settings (setting_key, setting_value, updated_us)
            VALUES ({builder.P(key)}, {builder.P(value)}, {builder.P(NowMicros())})
            ON CONFLICT (setting_key) DO UPDATE SET
                setting_value = excluded.setting_value,
                updated_us    = excluded.updated_us
            """;

        Execute(sql, builder.ToArray());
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

        var builder = new Args();
        var sql = $"""
            INSERT INTO day_files (day, file_name, status, partition_minutes, schema_version,
                                   log_count, span_count, trace_count, size_bytes, min_us, max_us,
                                   created_us, closed_us)
            VALUES ({builder.P(ToDate(record.Day))}, {builder.P(record.FileName)},
                    {builder.P(DayFileRecord.ToDbValue(record.Status))}, {builder.P(record.PartitionMinutes)},
                    {builder.P(record.SchemaVersion)}, {builder.P(record.LogCount)},
                    {builder.P(record.SpanCount)}, {builder.P(record.TraceCount)},
                    {builder.P(record.SizeBytes)}, {builder.P(ToMicros(record.MinTime))},
                    {builder.P(ToMicros(record.MaxTime))}, {builder.P(ToMicros(record.CreatedAt))},
                    {builder.P(ToMicros(record.ClosedAt))})
            ON CONFLICT (day) DO UPDATE SET
                file_name         = excluded.file_name,
                status            = excluded.status,
                partition_minutes = excluded.partition_minutes,
                schema_version    = excluded.schema_version,
                log_count         = excluded.log_count,
                span_count        = excluded.span_count,
                trace_count       = excluded.trace_count,
                size_bytes        = excluded.size_bytes,
                min_us            = excluded.min_us,
                max_us            = excluded.max_us,
                created_us        = excluded.created_us,
                closed_us         = excluded.closed_us
            """;

        Execute(sql, builder.ToArray());
    }

    /// <inheritdoc />
    public bool UpdateStatus(DateOnly day, DayFileStatus status, DateTime? closedAt = null)
    {
        var builder = new Args();
        var sql = $"""
            UPDATE day_files SET status = {builder.P(DayFileRecord.ToDbValue(status))},
                                closed_us = {builder.P(ToMicros(closedAt))}
            WHERE day = {builder.P(ToDate(day))}
            """;

        return ExecuteNonQuery(sql, builder.ToArray()) > 0;
    }

    /// <inheritdoc />
    public bool RemoveDayFile(DateOnly day)
    {
        var builder = new Args();
        var sql = $"DELETE FROM day_files WHERE day = {builder.P(ToDate(day))}";

        return ExecuteNonQuery(sql, builder.ToArray()) > 0;
    }

    /// <inheritdoc />
    public bool AddCounts(DateOnly day, long logs, long spans, long traces)
    {
        if (logs == 0 && spans == 0 && traces == 0)
        {
            return false;
        }

        var builder = new Args();
        var sql = $"""
            UPDATE day_files SET
                log_count   = log_count + {builder.P(logs)},
                span_count  = span_count + {builder.P(spans)},
                trace_count = trace_count + {builder.P(traces)}
            WHERE day = {builder.P(ToDate(day))}
            """;

        return ExecuteNonQuery(sql, builder.ToArray()) > 0;
    }

    /// <inheritdoc />
    public DayFileRecord? GetDayFile(DateOnly day)
    {
        var builder = new Args();
        var records = QueryDayFiles($"WHERE day = {builder.P(ToDate(day))}", builder.ToArray());
        return records.Count == 0 ? null : records[0];
    }

    /// <inheritdoc />
    public IReadOnlyList<DayFileRecord> ListDayFiles() => QueryDayFiles(null, []);

    // ---------------- API Key ----------------

    /// <inheritdoc />
    public void UpsertApiKey(ApiKeyRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var builder = new Args();
        var sql = $"""
            INSERT INTO api_keys (key_id, name, key_prefix, key_hash, scopes, created_us, last_used_us, is_active)
            VALUES ({builder.P(record.KeyId)}, {builder.P(record.Name)}, {builder.P(record.Prefix)},
                    {builder.P(record.Hash)}, {builder.P(ApiKeyScopes.ToStoreValue(record.Scopes))},
                    {builder.P(ToMicros(record.CreatedAt) ?? NowMicros())},
                    {builder.P(ToMicros(record.LastUsedAt))}, {builder.P(record.IsActive ? 1 : 0)})
            ON CONFLICT (key_id) DO UPDATE SET
                name         = excluded.name,
                key_prefix   = excluded.key_prefix,
                key_hash     = excluded.key_hash,
                scopes       = excluded.scopes,
                last_used_us = excluded.last_used_us,
                is_active    = excluded.is_active
            """;

        Execute(sql, builder.ToArray());
    }

    /// <inheritdoc />
    public IReadOnlyList<ApiKeyRecord> FindApiKeysByPrefix(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        var builder = new Args();
        return QueryApiKeys($"WHERE key_prefix = {builder.P(prefix)}", builder.ToArray());
    }

    /// <inheritdoc />
    public IReadOnlyList<ApiKeyRecord> ListApiKeys() => QueryApiKeys(null, []);

    /// <inheritdoc />
    public ApiKeyRecord? GetApiKey(string keyId)
    {
        var builder = new Args();
        var records = QueryApiKeys($"WHERE key_id = {builder.P(keyId)}", builder.ToArray());
        return records.Count == 0 ? null : records[0];
    }

    /// <inheritdoc />
    public bool SetApiKeyActive(string keyId, bool isActive)
    {
        var builder = new Args();
        var sql = $"""
            UPDATE api_keys SET is_active = {builder.P(isActive ? 1 : 0)} WHERE key_id = {builder.P(keyId)}
            """;

        return ExecuteNonQuery(sql, builder.ToArray()) > 0;
    }

    /// <inheritdoc />
    public bool RenameApiKey(string keyId, string name)
    {
        var builder = new Args();
        var sql = $"UPDATE api_keys SET name = {builder.P(name)} WHERE key_id = {builder.P(keyId)}";

        return ExecuteNonQuery(sql, builder.ToArray()) > 0;
    }

    /// <inheritdoc />
    public bool DeleteApiKey(string keyId)
    {
        var builder = new Args();
        var sql = $"DELETE FROM api_keys WHERE key_id = {builder.P(keyId)}";

        return ExecuteNonQuery(sql, builder.ToArray()) > 0;
    }

    /// <inheritdoc />
    public void TouchApiKey(string keyId, DateTime usedAt)
    {
        var builder = new Args();
        var sql = $"""
            UPDATE api_keys SET last_used_us = {builder.P(ToMicros(usedAt))} WHERE key_id = {builder.P(keyId)}
            """;

        ExecuteNonQuery(sql, builder.ToArray());
    }

    // ---------------- 内部 ----------------

    private IReadOnlyList<ApiKeyRecord> QueryApiKeys(string? where, object?[] args)
    {
        var sql = new StringBuilder("""
            SELECT key_id, name, key_prefix, key_hash, scopes, created_us, last_used_us, is_active
            FROM api_keys
            """);

        if (!string.IsNullOrEmpty(where))
        {
            sql.Append(' ').Append(where);
        }

        sql.Append(" ORDER BY created_us ASC");

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using var command = CreateCommand(sql.ToString(), args);
            using var reader = command.ExecuteReader();
            var records = new List<ApiKeyRecord>();

            while (reader.Read())
            {
                records.Add(new ApiKeyRecord
                {
                    KeyId = reader.GetString(0),
                    Name = reader.GetString(1),
                    Prefix = reader.GetString(2),
                    Hash = reader.GetString(3),
                    Scopes = ApiKeyScopes.FromStoreValue(reader.IsDBNull(4) ? null : reader.GetString(4)),
                    CreatedAt = FromMicros(reader.IsDBNull(5) ? null : reader.GetInt64(5)) ?? DateTime.UnixEpoch,
                    LastUsedAt = FromMicros(reader.IsDBNull(6) ? null : reader.GetInt64(6)),
                    IsActive = !reader.IsDBNull(7) && reader.GetInt64(7) != 0,
                });
            }

            return records;
        }
    }

    private IReadOnlyList<DayFileRecord> QueryDayFiles(string? where, object?[] args)
    {
        var sql = new StringBuilder("""
            SELECT day, file_name, status, partition_minutes, schema_version,
                   log_count, span_count, trace_count, size_bytes, min_us, max_us, created_us, closed_us
            FROM day_files
            """);

        if (!string.IsNullOrEmpty(where))
        {
            sql.Append(' ').Append(where);
        }

        sql.Append(" ORDER BY day ASC");

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using var command = CreateCommand(sql.ToString(), args);
            using var reader = command.ExecuteReader();
            var records = new List<DayFileRecord>();

            while (reader.Read())
            {
                records.Add(new DayFileRecord
                {
                    Day = DateOnly.ParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    FileName = reader.GetString(1),
                    Status = DayFileRecord.FromDbValue(reader.GetString(2)),
                    PartitionMinutes = (int)reader.GetInt64(3),
                    SchemaVersion = (int)reader.GetInt64(4),
                    LogCount = reader.GetInt64(5),
                    SpanCount = reader.GetInt64(6),
                    TraceCount = reader.GetInt64(7),
                    SizeBytes = reader.IsDBNull(8) ? null : reader.GetInt64(8),
                    MinTime = FromMicros(reader.IsDBNull(9) ? null : reader.GetInt64(9)),
                    MaxTime = FromMicros(reader.IsDBNull(10) ? null : reader.GetInt64(10)),
                    CreatedAt = FromMicros(reader.IsDBNull(11) ? null : reader.GetInt64(11)),
                    ClosedAt = FromMicros(reader.IsDBNull(12) ? null : reader.GetInt64(12)),
                });
            }

            return records;
        }
    }

    private void Execute(string sql, params object?[] args) => ExecuteNonQuery(sql, args);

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

    private SqliteCommand CreateCommand(string sql, object?[] args)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;

        for (var i = 0; i < args.Length; i++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "$p" + i.ToString(CultureInfo.InvariantCulture);
            parameter.Value = args[i] ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }

        return command;
    }

    private static long NowMicros() => ToMicros(DateTime.UtcNow)!.Value;

    private static object ToDate(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static long? ToMicros(DateTime? value) =>
        value is null ? null : (long)(Partitions.ToUtc(value.Value) - DateTime.UnixEpoch).TotalMicroseconds;

    private static DateTime? FromMicros(long? micros) =>
        micros is null ? null : DateTime.UnixEpoch.AddTicks(micros.Value * 10);

    /// <summary>
    /// 参数收集器：把值登记为 <c>$p0</c>、<c>$p1</c>…，SQL 里用插值拼进去。
    /// <para>
    /// Microsoft.Data.Sqlite 只按<b>名字</b>绑定参数（用 <c>?</c> 会报
    /// "Must add values for the following parameters"），所以统一走命名参数。
    /// </para>
    /// </summary>
    private sealed class Args
    {
        private readonly List<object?> _values = [];

        /// <summary>登记一个参数，返回它在 SQL 里的占位符。</summary>
        public string P(object? value)
        {
            _values.Add(value);
            return "$p" + (_values.Count - 1).ToString(CultureInfo.InvariantCulture);
        }

        public object?[] ToArray() => [.. _values];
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
}
