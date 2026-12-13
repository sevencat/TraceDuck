using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using TraceDuck.Core.Query;
using TraceDuck.Core.Time;
using TraceDuck.Storage.Sqlite;

namespace TraceDuck.Query.Sqlite;

/// <summary>
/// SQLite 版元数据聚合：服务名、环境、操作名。设计文档 §9.7、§5.10。
/// <para>
/// 数据来源：日志与 Span 表都参与（只上报 Traces 的服务也要能出现在服务下拉里）。
/// 结果按 10 秒缓存，键为"时间窗 + 选项"，避免前端反复拉同一份列表。
/// </para>
/// </summary>
public sealed class SqliteMetadataQueryStore : IMetadataQueryStore
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(10);

    private readonly SqliteDayStore _store;
    private readonly TimeProvider _timeProvider;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);

    public SqliteMetadataQueryStore(SqliteDayStore store, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);

        _store = store;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<MetadataResult> QueryAsync(
        TimeRange range,
        bool withOperations,
        string? service,
        int limit,
        CancellationToken cancellationToken)
    {
        var cacheKey = string.Create(
            CultureInfo.InvariantCulture,
            $"{range.From.Ticks}|{range.To.Ticks}|{withOperations}|{service}|{limit}");

        if (TryGetCached(cacheKey, out var cached))
        {
            return cached!;
        }

        var stopwatch = Stopwatch.StartNew();
        var days = ResolveDays(range);

        var services = new Dictionary<string, long>(StringComparer.Ordinal);
        var environments = new Dictionary<string, long>(StringComparer.Ordinal);
        var operations = new Dictionary<string, long>(StringComparer.Ordinal);
        var warnings = new List<string>();

        foreach (var day in days)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var connection = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

            if (connection is null)
            {
                continue;
            }

            using (connection)
            {
                try
                {
                    // 日志侧：服务名 + 环境（环境只有日志带）
                    RunAggregate(
                        connection,
                        """
                        SELECT service_name, environment, count(*) AS total
                        FROM logs
                        WHERE ts_us >= $from AND ts_us < $to AND service_name IS NOT NULL
                        GROUP BY service_name, environment
                        """,
                        range,
                        services,
                        environments);

                    // Span 侧：服务名（只上报 Traces 的服务也要出现）
                    RunAggregate(
                        connection,
                        """
                        SELECT service_name, NULL AS second, count(*) AS total
                        FROM spans
                        WHERE start_us >= $from AND start_us < $to AND service_name IS NOT NULL
                        GROUP BY service_name
                        """,
                        range,
                        services);

                    if (withOperations)
                    {
                        // 服务名过滤放在外层：占位符只有一组，参数不必按天重复补
                        var sql = string.IsNullOrWhiteSpace(service)
                            ? """
                              SELECT operation_name, NULL AS second, count(*) AS total
                              FROM spans
                              WHERE start_us >= $from AND start_us < $to AND operation_name IS NOT NULL
                              GROUP BY operation_name
                              """
                            : """
                              SELECT operation_name, NULL AS second, count(*) AS total
                              FROM spans
                              WHERE start_us >= $from AND start_us < $to AND operation_name IS NOT NULL
                                AND service_name = $service
                              GROUP BY operation_name
                              """;

                        RunAggregate(connection, sql, range, operations, extra: service);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    warnings.Add($"{day:yyyyMMdd}：{ex.Message}");
                }
            }
        }

        stopwatch.Stop();

        var result = new MetadataResult
        {
            Services = Top(services, limit),
            Environments = Top(environments, limit),
            Operations = Top(operations, limit),
            ScannedDays = days.Select(static d => d.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).ToArray(),
            DurationMs = stopwatch.ElapsedMilliseconds,
            Warnings = warnings,
        };

        Store(cacheKey, result);
        return result;
    }

    /// <summary>清空缓存。</summary>
    public void Invalidate()
    {
        lock (_cacheGate)
        {
            _cache.Clear();
        }
    }

    // ---------------- 内部 ----------------

    private IReadOnlyList<DateOnly> ResolveDays(TimeRange range)
    {
        var existing = _store.ListDays();
        var days = new List<DateOnly>(existing.Count);

        foreach (var day in range.Days())
        {
            if (existing.Contains(day))
            {
                days.Add(day);
            }
        }

        return days;
    }

    /// <summary>
    /// 执行聚合查询并累加计数。SQL 的列约定为：(主维度, 次维度可空, 总数)。
    /// </summary>
    private static void RunAggregate(
        SqliteConnection connection,
        string sql,
        TimeRange range,
        Dictionary<string, long> primary,
        Dictionary<string, long>? secondary = null,
        string? extra = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;

        AddParameter(command, "$from", ToMicros(range.From));
        AddParameter(command, "$to", ToMicros(range.To));

        if (extra is not null)
        {
            AddParameter(command, "$service", extra);
        }

        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            var name = reader.IsDBNull(0) ? null : reader.GetString(0);

            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var count = Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture);

            Add(primary, name, count);

            if (secondary is null || reader.IsDBNull(1))
            {
                continue;
            }

            var second = reader.GetString(1);

            if (!string.IsNullOrWhiteSpace(second))
            {
                Add(secondary, second, count);
            }
        }
    }

    private static void AddParameter(SqliteCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private static void Add(Dictionary<string, long> map, string key, long value) =>
        map[key] = map.TryGetValue(key, out var current) ? current + value : value;

    private static IReadOnlyList<MetadataValue> Top(Dictionary<string, long> values, int limit) =>
        values
            .OrderByDescending(static pair => pair.Value)
            .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
            .Take(Math.Max(1, limit))
            .Select(static pair => new MetadataValue(pair.Key, pair.Value))
            .ToArray();

    private static long ToMicros(DateTime value) => (Partitions.ToUtc(value) - DateTime.UnixEpoch).Ticks / 10;

    private bool TryGetCached(string key, out MetadataResult? result)
    {
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(key, out var entry) && entry.ExpiresAt > _timeProvider.GetUtcNow())
            {
                result = entry.Result;
                return true;
            }

            _cache.Remove(key);
        }

        result = null;
        return false;
    }

    private void Store(string key, MetadataResult result)
    {
        lock (_cacheGate)
        {
            // 缓存项很少（时间窗有限），超过 64 条时整体清空即可
            if (_cache.Count > 64)
            {
                _cache.Clear();
            }

            _cache[key] = new CacheEntry(result, _timeProvider.GetUtcNow().Add(CacheTtl));
        }
    }

    private sealed record CacheEntry(MetadataResult Result, DateTimeOffset ExpiresAt);
}
