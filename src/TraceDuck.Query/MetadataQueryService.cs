using System.Diagnostics;
using System.Globalization;
using System.Text;
using DuckDB.NET.Data;
using TraceDuck.Core.Time;
using TraceDuck.Query.Sql;

namespace TraceDuck.Query;

/// <summary>一个元数据取值及其条数。</summary>
/// <param name="Name">取值。</param>
/// <param name="Count">条数。</param>
public sealed record MetadataValue(string Name, long Count);

/// <summary>元数据聚合结果。</summary>
public sealed class MetadataResult
{
    /// <summary>服务列表（按条数降序）。</summary>
    public IReadOnlyList<MetadataValue> Services { get; init; } = [];

    /// <summary>环境列表（按条数降序）。</summary>
    public IReadOnlyList<MetadataValue> Environments { get; init; } = [];

    /// <summary>操作名列表（按条数降序）。</summary>
    public IReadOnlyList<MetadataValue> Operations { get; init; } = [];

    /// <summary>扫描的日文件。</summary>
    public IReadOnlyList<string> ScannedDays { get; init; } = [];

    /// <summary>耗时（毫秒）。</summary>
    public long DurationMs { get; init; }

    /// <summary>警告。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// 元数据聚合：服务名、环境、操作名。设计文档 §9.7。
/// <para>
/// 数据来源：日志与 Span 分区都参与（只上报 Traces 的服务也要能出现在服务下拉里）。
/// 结果按 10 秒缓存，键为"时间窗 + 选项"，避免前端反复拉同一份列表。
/// </para>
/// </summary>
public sealed class MetadataQueryService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(10);

    private readonly QueryRouter _router;
    private readonly TimeProvider _timeProvider;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);

    public MetadataQueryService(QueryRouter router, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(router);

        _router = router;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// 聚合服务名、环境，可选返回操作名。
    /// </summary>
    /// <param name="range">时间窗。</param>
    /// <param name="withOperations">是否同时聚合操作名（Trace 筛选需要）。</param>
    /// <param name="service">只统计该服务的操作名；为空则统计全部。</param>
    /// <param name="limit">每组最多返回多少个值。</param>
    /// <param name="cancellationToken">取消标记。</param>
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
        var targets = _router.Resolve(range);

        var services = new Dictionary<string, long>(StringComparer.Ordinal);
        var environments = new Dictionary<string, long>(StringComparer.Ordinal);
        var operations = new Dictionary<string, long>(StringComparer.Ordinal);
        var warnings = new List<string>();

        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var handle = await _router.OpenAsync(target, cancellationToken).ConfigureAwait(false);

            if (handle is null)
            {
                continue;
            }

            var connection = handle.Acquire();

            try
            {
                // 日志侧：服务名 + 环境（环境只有日志带）
                RunAggregate(
                    connection,
                    LogServicesSql(target.PartitionIndexes),
                    target.PartitionIndexes.Count,
                    range,
                    services,
                    environments);

                // Span 侧：服务名（只上报 Traces 的服务也要出现）
                RunAggregate(
                    connection,
                    SpanServicesSql(target.PartitionIndexes),
                    target.PartitionIndexes.Count,
                    range,
                    services);

                if (withOperations)
                {
                    RunAggregate(
                        connection,
                        OperationsSql(target.PartitionIndexes, service),
                        target.PartitionIndexes.Count,
                        range,
                        operations,
                        extraParameters: string.IsNullOrWhiteSpace(service) ? null : [service]);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add($"{target.Day:yyyyMMdd}：{ex.Message}");
            }
            finally
            {
                handle.Release(connection);
            }
        }

        stopwatch.Stop();

        var result = new MetadataResult
        {
            Services = Top(services, limit),
            Environments = Top(environments, limit),
            Operations = Top(operations, limit),
            ScannedDays = targets.Select(static t => t.Day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).ToArray(),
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

    // ---------------- SQL ----------------

    /// <summary>日志侧：<c>service_name, environment, count(*)</c>。</summary>
    private static string LogServicesSql(IReadOnlyList<int> partitions)
    {
        var union = string.Join(
            "\nUNION ALL\n",
            partitions.Select(index =>
                $"SELECT service_name, environment FROM {TraceSqlBuilder.LogTable(index)} WHERE timestamp >= ? AND timestamp < ? AND service_name IS NOT NULL"));

        return $"""
            SELECT service_name, environment, count(*) AS total
            FROM ({union}) t
            GROUP BY service_name, environment
            """;
    }

    /// <summary>Span 侧：<c>service_name, count(*)</c>。</summary>
    private static string SpanServicesSql(IReadOnlyList<int> partitions)
    {
        var union = string.Join(
            "\nUNION ALL\n",
            partitions.Select(index =>
                $"SELECT service_name FROM {TraceSqlBuilder.SpanTable(index)} WHERE start_time >= ? AND start_time < ? AND service_name IS NOT NULL"));

        return $"""
            SELECT service_name, NULL AS second, count(*) AS total
            FROM ({union}) t
            GROUP BY service_name
            """;
    }

    /// <summary>
    /// 操作名：<c>operation_name, count(*)</c>，可按服务名过滤。
    /// <para>
    /// 服务名过滤放在**外层**：这样不管有几个分区子查询，占位符都只有一个，
    /// 参数补起来不容易错（内层过滤会让占位符数量随分区数增长）。
    /// </para>
    /// </summary>
    private static string OperationsSql(IReadOnlyList<int> partitions, string? service)
    {
        var union = string.Join(
            "\nUNION ALL\n",
            partitions.Select(index =>
                $"SELECT operation_name, service_name FROM {TraceSqlBuilder.SpanTable(index)} WHERE start_time >= ? AND start_time < ? AND operation_name IS NOT NULL"));

        var filter = string.IsNullOrWhiteSpace(service) ? string.Empty : "\n  AND service_name = ?";

        return $"""
            SELECT operation_name, NULL AS second, count(*) AS total
            FROM ({union}) t
            WHERE operation_name IS NOT NULL{filter}
            GROUP BY operation_name
            """;
    }

    /// <summary>
    /// 执行聚合查询并累加计数。SQL 的列约定为：(主维度, 次维度可空, 总数)。
    /// </summary>
    /// <param name="connection">连接。</param>
    /// <param name="sql">聚合 SQL。</param>
    /// <param name="partitionCount">分区子查询数（每个消耗两个时间参数）。</param>
    /// <param name="range">时间窗。</param>
    /// <param name="primary">主维度累加器。</param>
    /// <param name="secondary">次维度累加器。</param>
    /// <param name="extraParameters">SQL 里除时间之外的额外参数（如服务名过滤）。</param>
    private static void RunAggregate(
        DuckDBConnection connection,
        string sql,
        int partitionCount,
        TimeRange range,
        Dictionary<string, long> primary,
        Dictionary<string, long>? secondary = null,
        object?[]? extraParameters = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;

        for (var i = 0; i < partitionCount; i++)
        {
            AddParameter(command, range.From);
            AddParameter(command, range.To);
        }

        if (extraParameters is not null)
        {
            foreach (var parameter in extraParameters)
            {
                AddParameter(command, parameter);
            }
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

    private static void Add(Dictionary<string, long> map, string key, long value) =>
        map[key] = map.TryGetValue(key, out var current) ? current + value : value;

    private static IReadOnlyList<MetadataValue> Top(Dictionary<string, long> values, int limit) =>
        values
            .OrderByDescending(static pair => pair.Value)
            .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
            .Take(Math.Max(1, limit))
            .Select(static pair => new MetadataValue(pair.Key, pair.Value))
            .ToArray();

    private static void AddParameter(DuckDBCommand command, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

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
