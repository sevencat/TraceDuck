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
public sealed class LogQueryService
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
        var bucketMicroseconds = needHistogram ? ChooseBucketMicroseconds(range, bucketCount) : 0;

        using var gate = new SemaphoreSlim(MaxParallelDays);
        var partials = new DayPartial[targets.Count];
        var warnings = new List<string>();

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
                    partials[index] = DayPartial.Failed(target.Day, ex.Message);
                }
                finally
                {
                    gate.Release();
                }
            }, cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        foreach (var partial in partials)
        {
            if (partial.Error is not null)
            {
                warnings.Add($"{partial.Day:yyyyMMdd}：{partial.Error}");
            }
        }

        // ---- 归并列表 ----
        var merged = partials
            .Where(static p => p.Error is null)
            .SelectMany(static p => p.Items)
            .ToList();

        merged.Sort(descending
            ? static (left, right) => CompareRows(left, right)
            : static (left, right) => CompareRows(right, left));

        var hasMore = merged.Count > effectivePageSize;
        var page = hasMore ? merged.Take(effectivePageSize).ToList() : merged;

        string? nextCursor = null;

        if (hasMore && page.Count > 0)
        {
            var last = page[^1];
            nextCursor = Core.Query.Cursor.Encode(last.Timestamp, last.LogId.ToString("D"));
        }

        // ---- 归并总数 ----
        var total = partials.Where(static p => p.Error is null).Sum(static p => p.Total);

        // ---- 归并直方图 ----
        var histogram = needHistogram ? MergeHistogram(partials, range, bucketMicroseconds) : [];

        // ---- 归并 facet ----
        var facets = needFacets ? MergeFacets(partials, facetDimensions) : new Dictionary<string, IReadOnlyList<FacetValue>>();

        stopwatch.Stop();

        return new LogSearchResult
        {
            Items = page,
            Total = total,
            TotalIsExact = true,
            HasMore = hasMore,
            NextCursor = nextCursor,
            Histogram = histogram,
            Facets = facets,
            ScannedDays = targets.Select(static t => t.Day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).ToArray(),
            ScannedPartitions = targets.Sum(static t => t.PartitionIndexes.Count),
            DurationMs = stopwatch.ElapsedMilliseconds,
            Warnings = warnings,
        };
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
                ParseJsonMap(ReadNullableString(reader, 12)),
                ParseJsonMap(ReadNullableString(reader, 13)));
        }
        finally
        {
            handle.Release(connection);
        }
    }

    // ---------------- 单日查询 ----------------

    private async Task<DayPartial> QueryDayAsync(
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
            return DayPartial.Failed(target.Day, "日文件不存在");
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

            IReadOnlyList<(long Bucket, long Total, long Errors)> histogram = [];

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

            return new DayPartial(target.Day, items, total, histogram, facets, null);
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
                ParseJsonMap(ReadNullableString(reader, 11))));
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

    private static List<(long Bucket, long Total, long Errors)> ReadHistogram(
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
        var buckets = new List<(long Bucket, long Total, long Errors)>();

        while (reader.Read())
        {
            buckets.Add((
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

    // ---------------- 归并 ----------------

    private static int CompareRows(LogListRow left, LogListRow right)
    {
        var byTime = right.Timestamp.CompareTo(left.Timestamp);

        if (byTime != 0)
        {
            return byTime;
        }

        return string.CompareOrdinal(right.LogId.ToString("D"), left.LogId.ToString("D"));
    }

    private static IReadOnlyList<HistogramBucket> MergeHistogram(
        DayPartial[] partials,
        TimeRange range,
        long bucketMicroseconds)
    {
        var merged = new SortedDictionary<long, (long Total, long Errors)>();

        foreach (var partial in partials)
        {
            if (partial.Error is not null)
            {
                continue;
            }

            foreach (var (bucket, total, errors) in partial.Histogram)
            {
                var current = merged.TryGetValue(bucket, out var existing) ? existing : (0L, 0L);
                merged[bucket] = (current.Item1 + total, current.Item2 + errors);
            }
        }

        if (merged.Count == 0)
        {
            return [];
        }

        // 桶范围由查询窗口决定，而不是由"有数据的桶"决定：
        // 否则稀疏数据会被压缩成一根宽柱，看不出时间分布（设计文档 §8.3.2 要求补齐空桶）。
        var first = UnixNanos.ToMicroseconds(range.From) / bucketMicroseconds;
        var last = UnixNanos.ToMicroseconds(range.To.AddTicks(-1)) / bucketMicroseconds;
        var result = new List<HistogramBucket>((int)Math.Min(int.MaxValue, last - first + 1));

        for (var bucket = first; bucket <= last; bucket++)
        {
            var value = merged.TryGetValue(bucket, out var entry) ? entry : (0L, 0L);

            var fromTicks = bucket * bucketMicroseconds * 10;
            var from = DateTime.UnixEpoch.AddTicks(fromTicks);
            var to = from.AddTicks(bucketMicroseconds * 10);

            // 桶边界夹到查询窗口内，避免前端画出越界的柱子
            if (from < range.From)
            {
                from = range.From;
            }

            if (to > range.To)
            {
                to = range.To;
            }

            result.Add(new HistogramBucket(from, to, value.Item1, value.Item2));
        }

        return result;
    }

    private static Dictionary<string, IReadOnlyList<FacetValue>> MergeFacets(
        DayPartial[] partials,
        IReadOnlyList<string> dimensions)
    {
        var result = new Dictionary<string, IReadOnlyList<FacetValue>>(StringComparer.Ordinal);

        foreach (var dimension in dimensions)
        {
            var counts = new Dictionary<string, long>(StringComparer.Ordinal);

            foreach (var partial in partials)
            {
                if (partial.Error is not null)
                {
                    continue;
                }

                if (!partial.Facets.TryGetValue(dimension, out var values))
                {
                    continue;
                }

                foreach (var value in values)
                {
                    counts[value.Value] = counts.TryGetValue(value.Value, out var current)
                        ? current + value.Count
                        : value.Count;
                }
            }

            result[dimension] = counts
                .OrderByDescending(static pair => pair.Value)
                .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => new FacetValue(pair.Key, pair.Value))
                .ToArray();
        }

        return result;
    }

    /// <summary>
    /// 选一个"整齐"的桶宽：1s / 5s / 10s / 30s / 1m / 5m / 10m / 30m / 1h …
    /// </summary>
    private static long ChooseBucketMicroseconds(TimeRange range, int bucketCount)
    {
        var target = range.Duration.TotalMicroseconds / Math.Max(1, bucketCount);
        long[] candidates =
        [
            1_000_000, 5_000_000, 10_000_000, 30_000_000,
            60_000_000, 300_000_000, 600_000_000, 1_800_000_000,
            3_600_000_000, 10_800_000_000, 21_600_000_000, 43_200_000_000,
        ];

        foreach (var candidate in candidates)
        {
            if (candidate >= target)
            {
                return candidate;
            }
        }

        return candidates[^1];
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

    private static IReadOnlyDictionary<string, string>? ParseJsonMap(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json, JsonOptions);

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var map = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var property in document.RootElement.EnumerateObject())
            {
                map[property.Name] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString() ?? string.Empty
                    : property.Value.GetRawText();
            }

            return map;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>单日查询的部分结果。</summary>
    private sealed record DayPartial(
        DateOnly Day,
        IReadOnlyList<LogListRow> Items,
        long Total,
        IReadOnlyList<(long Bucket, long Total, long Errors)> Histogram,
        IReadOnlyDictionary<string, IReadOnlyList<FacetValue>> Facets,
        string? Error)
    {
        public static DayPartial Failed(DateOnly day, string error) =>
            new(day, [], 0, [], new Dictionary<string, IReadOnlyList<FacetValue>>(), error);
    }
}
