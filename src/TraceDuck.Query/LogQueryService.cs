using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using DuckDB.NET.Data;
using TraceDuck.Core.Query;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Time;
using TraceDuck.Query.Sql;

namespace TraceDuck.Query;

/// <summary>
/// 日志检索：过滤、分页、直方图、facets、详情。设计文档 §8.3、§9.3、§9.4。
/// <para>
/// 跨天策略：每个日文件独立查询（各自连接），服务层归并。设计文档 §5.5.3。
/// 不把多个日文件 ATTACH 到同一内存库，因为活跃文件的配置不能混。
/// </para>
/// </summary>
public sealed class LogQueryService : ILogQueryStore
{
    /// <summary>并行查询的日文件数上限。过多会同时占用多个 DuckDB 连接。</summary>
    private const int MaxParallelDays = 4;

    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 8 };

    private readonly QueryRouter _router;
    private readonly QueryLimits _limits;

    public LogQueryService(QueryRouter router, QueryLimits limits)
    {
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(limits);

        _router = router;
        _limits = limits;
    }

    /// <summary>
    /// 执行一次检索。
    /// </summary>
    /// <param name="range">时间窗（左闭右开）。</param>
    /// <param name="filters">过滤器。</param>
    /// <param name="pageSize">每页条数。</param>
    /// <param name="cursor">游标；<see langword="null"/> 表示第一页。</param>
    /// <param name="descending">是否按时间倒序。</param>
    /// <param name="bucketCount">直方图桶数；0 表示不返回直方图。</param>
    /// <param name="facetDimensions">需要计数的维度（`service` / `level`）。</param>
    /// <param name="cancellationToken">取消标记。</param>
    public async Task<LogSearchResult> SearchAsync(
        TimeRange range,
        LogQueryFilters filters,
        int pageSize,
        string? cursor,
        bool descending,
        int bucketCount,
        IReadOnlyList<string> facetDimensions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filters);

        var stopwatch = Stopwatch.StartNew();
        var effectivePageSize = Math.Clamp(pageSize, 1, _limits.MaxPageSize);

        var cursorTimestamp = default(DateTime?);
        var cursorLogId = default(Guid?);

        if (Core.Query.Cursor.TryDecode(cursor, out var cursorTime, out var cursorId)
            && Guid.TryParse(cursorId, out var parsedId))
        {
            cursorTimestamp = cursorTime;
            cursorLogId = parsedId;
        }

        var isFirstPage = cursorTimestamp is null;
        var targets = _router.Resolve(range);

        if (targets.Count == 0)
        {
            return new LogSearchResult
            {
                Items = [],
                Total = 0,
                DurationMs = stopwatch.ElapsedMilliseconds,
            };
        }

        // 第一页才统计总数、直方图与 facet：翻页时重复扫全量没有意义
        var needTotal = isFirstPage;
        var needHistogram = isFirstPage && bucketCount > 0;
        var needFacets = isFirstPage && facetDimensions.Count > 0;
        var bucketMicroseconds = needHistogram ? LogResultMerger.ChooseBucketMicroseconds(range, bucketCount) : 0;

        using var gate = new SemaphoreSlim(MaxParallelDays);
        var partials = new LogQueryPartial[targets.Count];

        var tasks = new List<Task>(targets.Count);

        for (var i = 0; i < targets.Count; i++)
        {
            var index = i;
            var target = targets[index];

            tasks.Add(Task.Run(async () =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

                try
                {
                    partials[index] = await QueryDayAsync(
                            target,
                            range,
                            filters,
                            effectivePageSize,
                            cursorTimestamp,
                            cursorLogId,
                            descending,
                            needTotal,
                            needHistogram,
                            bucketMicroseconds,
                            needFacets,
                            facetDimensions,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    partials[index] = LogQueryPartial.Failed(target.Day, ex.Message);
                }
                finally
                {
                    gate.Release();
                }
            }, cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        stopwatch.Stop();

        return LogResultMerger.Merge(
            partials,
            range,
            effectivePageSize,
            descending,
            bucketMicroseconds,
            needFacets ? facetDimensions : [],
            targets.Sum(static t => t.PartitionIndexes.Count),
            stopwatch.ElapsedMilliseconds);
    }

    /// <summary>
    /// 按 <paramref name="timestamp"/> 定位分区后取单条日志。设计文档 §8.3.4。
    /// </summary>
    /// <returns>找不到返回 <see langword="null"/>。</returns>
    public async Task<LogDetailRow?> GetDetailAsync(
        Guid logId,
        DateTime timestamp,
        CancellationToken cancellationToken)
    {
        var day = Core.Time.Partitions.DayOf(timestamp);
        var handle = await _router.OpenAsync(new QueryTarget(day, [Core.Time.Partitions.IndexOf(timestamp)]), cancellationToken)
            .ConfigureAwait(false);

        if (handle is null)
        {
            return null;
        }

        var connection = handle.Acquire();

        try
        {
            var table = LogSqlBuilder.PartitionTableName(Core.Time.Partitions.IndexOf(timestamp));

            using var command = connection.CreateCommand();
            command.CommandText = LogSqlBuilder.BuildDetailQuery(table);
            AddParameter(command, logId);

            using var reader = command.ExecuteReader();

            if (!reader.Read())
            {
                return null;
            }

            return new LogDetailRow(
                reader.GetGuid(0),
                AsUtc(reader.GetDateTime(1)),
                reader.IsDBNull(2) ? null : AsUtc(reader.GetDateTime(2)),
                reader.GetString(3),
                reader.GetString(4),
                ReadNullableString(reader, 5),
                ReadNullableString(reader, 6),
                ReadNullableString(reader, 7),
                ReadNullableString(reader, 8),
                ReadNullableString(reader, 9),
                ReadNullableString(reader, 10),
                ReadNullableString(reader, 11),
                AttributeJson.Parse(ReadNullableString(reader, 12)),
                AttributeJson.Parse(ReadNullableString(reader, 13)));
        }
        finally
        {
            handle.Release(connection);
        }
    }

    // ---------------- 单日查询 ----------------

    private async Task<LogQueryPartial> QueryDayAsync(
        QueryTarget target,
        TimeRange range,
        LogQueryFilters filters,
        int pageSize,
        DateTime? cursorTimestamp,
        Guid? cursorLogId,
        bool descending,
        bool needTotal,
        bool needHistogram,
        long bucketMicroseconds,
        bool needFacets,
        IReadOnlyList<string> facetDimensions,
        CancellationToken cancellationToken)
    {
        var handle = await _router.OpenAsync(target, cancellationToken).ConfigureAwait(false);

        if (handle is null)
        {
            return LogQueryPartial.Failed(target.Day, "日文件不存在");
        }

        var connection = handle.Acquire();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var partitionUnion = LogSqlBuilder.BuildPartitionUnion(target.PartitionIndexes);

            // 列表：多取一条判断 hasMore
            var listArgs = new List<object?>();
            var where = LogSqlBuilder.BuildWhere(filters, range.From, range.To, listArgs, cursorTimestamp, cursorLogId, descending);
            var sql = LogSqlBuilder.BuildListQuery(partitionUnion, where, descending);

            var items = ReadList(connection, sql, listArgs, pageSize + 1, cancellationToken);

            long total = 0;

            if (needTotal)
            {
                var countArgs = new List<object?>();
                var countWhere = LogSqlBuilder.BuildWhere(filters, range.From, range.To, countArgs);
                total = ExecuteScalarLong(
                    connection,
                    LogSqlBuilder.BuildCountQuery(partitionUnion, countWhere),
                    countArgs);
            }

            IReadOnlyList<HistogramCount> histogram = [];

            if (needHistogram)
            {
                var histogramArgs = new List<object?>();
                var histogramWhere = LogSqlBuilder.BuildWhere(filters, range.From, range.To, histogramArgs);
                histogram = ReadHistogram(
                    connection,
                    LogSqlBuilder.BuildHistogramQuery(partitionUnion, histogramWhere),
                    histogramArgs,
                    bucketMicroseconds);
            }

            var facets = new Dictionary<string, IReadOnlyList<FacetValue>>(StringComparer.Ordinal);

            if (needFacets)
            {
                foreach (var dimension in facetDimensions)
                {
                    var column = dimension switch
                    {
                        "service" => "service_name",
                        "level" => "level",
                        _ => null,
                    };

                    if (column is null)
                    {
                        continue;
                    }

                    // facet 计数排除该维度自身的筛选：这样"切到某个值会有多少条"才准确
                    var facetFilters = filters.WithoutFacetDimension(dimension);
                    var facetArgs = new List<object?>();
                    var facetWhere = LogSqlBuilder.BuildWhere(facetFilters, range.From, range.To, facetArgs);

                    facets[dimension] = ReadFacets(
                        connection,
                        LogSqlBuilder.BuildFacetQuery(partitionUnion, facetWhere, column),
                        facetArgs,
                        _limits.MaxFacetValues);
                }
            }

            return new LogQueryPartial
            {
                Day = target.Day,
                Items = items,
                Total = total,
                Histogram = histogram,
                Facets = facets,
            };
        }
        finally
        {
            handle.Release(connection);
        }
    }

    private static List<LogListRow> ReadList(
        DuckDBConnection connection,
        string sql,
        List<object?> args,
        int limit,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;

        foreach (var arg in args)
        {
            AddParameter(command, arg);
        }

        AddParameter(command, limit);

        using var reader = command.ExecuteReader();
        var rows = new List<LogListRow>(Math.Min(limit, 128));

        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();

            rows.Add(new LogListRow(
                reader.GetGuid(0),
                AsUtc(reader.GetDateTime(1)),
                reader.GetString(2),
                reader.GetString(3),
                ReadNullableString(reader, 4),
                ReadNullableString(reader, 5),
                ReadNullableString(reader, 6),
                reader.IsDBNull(7) ? 0 : Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture),
                !reader.IsDBNull(8) && reader.GetBoolean(8),
                ReadNullableString(reader, 9),
                ReadNullableString(reader, 10),
                AttributeJson.Parse(ReadNullableString(reader, 11))));
        }

        return rows;
    }

    private static long ExecuteScalarLong(DuckDBConnection connection, string sql, List<object?> args)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;

        foreach (var arg in args)
        {
            AddParameter(command, arg);
        }

        var value = command.ExecuteScalar();

        return value is null or DBNull
            ? 0
            : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static List<HistogramCount> ReadHistogram(
        DuckDBConnection connection,
        string sql,
        List<object?> args,
        long bucketMicroseconds)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;

        // bucket_us 是 SQL 里的第一个参数（SELECT 子句），必须在 WHERE 参数之前加入
        var ordered = new List<object?> { bucketMicroseconds };
        ordered.AddRange(args);

        foreach (var arg in ordered)
        {
            AddParameter(command, arg);
        }

        using var reader = command.ExecuteReader();
        var buckets = new List<HistogramCount>();

        while (reader.Read())
        {
            buckets.Add(new HistogramCount(
                reader.GetInt64(0),
                Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture)));
        }

        return buckets;
    }

    private static List<FacetValue> ReadFacets(
        DuckDBConnection connection,
        string sql,
        List<object?> args,
        int limit)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;

        foreach (var arg in args)
        {
            AddParameter(command, arg);
        }

        AddParameter(command, limit);

        using var reader = command.ExecuteReader();
        var values = new List<FacetValue>();

        while (reader.Read())
        {
            values.Add(new FacetValue(
                reader.GetString(0),
                Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)));
        }

        return values;
    }

    // ---------------- 读取辅助 ----------------

    private static void AddParameter(DuckDBCommand command, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static string? ReadNullableString(System.Data.Common.DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
