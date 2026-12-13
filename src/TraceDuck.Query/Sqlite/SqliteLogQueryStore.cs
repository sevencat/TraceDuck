using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using TraceDuck.Core.Query;
using TraceDuck.Core.Time;
using TraceDuck.Storage.Sqlite;

namespace TraceDuck.Query.Sqlite;

/// <summary>
/// SQLite 版日志检索。设计文档 §8.3、§9.3、§9.4、§5.10。
/// <para>
/// 与 DuckDB 版的差异只在"取数"这一层：一天一张表（<c>logs</c>），不做分区。
/// 排序、分页、游标、直方图补桶、facet 合并全部交给 <see cref="LogResultMerger"/>，
/// 因此两个后端返回的结果形状与语义完全一致。
/// </para>
/// <para>
/// SQL 方言上的取舍：
/// <list type="bullet">
/// <item>关键词用 <c>LIKE ... ESCAPE '\'</c>：SQLite 的 LIKE 对 ASCII 不区分大小写，
/// 与 DuckDB 的 ILIKE 在 ASCII 上等价；非 ASCII 的大小写折叠 SQLite 不支持（中文无大小写，影响有限），
/// 这点在 §5.10 里记为已知差异。</item>
/// <item>属性用 <c>json_extract(attributes, '$."key"')</c>（JSON1 内建）。</item>
/// <item>直方图分桶是整数除法 <c>ts_us / $bucket</c>，不需要日期函数。</item>
/// </list>
/// </para>
/// </summary>
public sealed class SqliteLogQueryStore : ILogQueryStore
{
    /// <summary>并行查询的日文件数上限。</summary>
    private const int MaxParallelDays = 4;

    private readonly SqliteDayStore _store;
    private readonly QueryLimits _limits;

    public SqliteLogQueryStore(SqliteDayStore store, QueryLimits limits)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(limits);

        _store = store;
        _limits = limits;
    }

    /// <inheritdoc />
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
        ArgumentNullException.ThrowIfNull(facetDimensions);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var effectivePageSize = Math.Clamp(pageSize, 1, _limits.MaxPageSize);

        var cursorTimestamp = default(DateTime?);
        var cursorLogId = default(Guid?);

        if (Cursor.TryDecode(cursor, out var cursorTime, out var cursorId)
            && Guid.TryParse(cursorId, out var parsedId))
        {
            cursorTimestamp = cursorTime;
            cursorLogId = parsedId;
        }

        var isFirstPage = cursorTimestamp is null;
        var days = ResolveDays(range);

        if (days.Count == 0)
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
        var partials = new LogQueryPartial[days.Count];
        var tasks = new List<Task>(days.Count);

        for (var i = 0; i < days.Count; i++)
        {
            var index = i;
            var day = days[index];

            tasks.Add(Task.Run(async () =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

                try
                {
                    partials[index] = await QueryDayAsync(
                            day,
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
                    partials[index] = LogQueryPartial.Failed(day, ex.Message);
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
            days.Count,
            stopwatch.ElapsedMilliseconds);
    }

    /// <inheritdoc />
    public async Task<LogDetailRow?> GetDetailAsync(
        Guid logId,
        DateTime timestamp,
        CancellationToken cancellationToken)
    {
        var day = Partitions.DayOf(timestamp);
        var connection = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

        if (connection is null)
        {
            return null;
        }

        using (connection)
        {
            var builder = new Args();
            var sql = $"""
                SELECT log_id, ts_us, observed_us, level, service_name, environment, host_name, logger_name,
                       message, exception, trace_id, span_id, attributes, resource
                FROM logs
                WHERE log_id = {builder.P(logId.ToString("D"))}
                """;

            using var command = connection.CreateCommand();
            command.CommandText = sql;
            Bind(command, builder);

            using var reader = command.ExecuteReader();

            if (!reader.Read())
            {
                return null;
            }

            return new LogDetailRow(
                Guid.Parse(reader.GetString(0)),
                FromMicros(reader.GetInt64(1)),
                reader.IsDBNull(2) ? null : FromMicros(reader.GetInt64(2)),
                reader.GetString(3),
                reader.GetString(4),
                NullableString(reader, 5),
                NullableString(reader, 6),
                NullableString(reader, 7),
                NullableString(reader, 8),
                NullableString(reader, 9),
                NullableString(reader, 10),
                NullableString(reader, 11),
                AttributeJson.Parse(NullableString(reader, 12)),
                AttributeJson.Parse(NullableString(reader, 13)));
        }
    }

    // ---------------- 单日查询 ----------------

    private async Task<LogQueryPartial> QueryDayAsync(
        DateOnly day,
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
        var connection = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

        if (connection is null)
        {
            return LogQueryPartial.Failed(day, "日文件不存在");
        }

        using (connection)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 列表：多取一条判断 hasMore
            var listBuilder = new Args();
            var where = BuildWhere(filters, range, listBuilder, cursorTimestamp, cursorLogId, descending);
            var items = ReadList(connection, where, listBuilder, pageSize + 1, descending, cancellationToken);

            long total = 0;

            if (needTotal)
            {
                var countBuilder = new Args();
                var countWhere = BuildWhere(filters, range, countBuilder, null, null, descending);
                total = ExecuteScalarLong(connection, countWhere, countBuilder);
            }

            IReadOnlyList<HistogramCount> histogram = [];

            if (needHistogram)
            {
                var histogramBuilder = new Args();
                var histogramWhere = BuildWhere(filters, range, histogramBuilder, null, null, descending);
                histogram = ReadHistogram(connection, histogramWhere, histogramBuilder, bucketMicroseconds);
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
                    var facetBuilder = new Args();
                    var facetWhere = BuildWhere(facetFilters, range, facetBuilder, null, null, descending);

                    facets[dimension] = ReadFacets(connection, facetWhere, facetBuilder, column, _limits.MaxFacetValues);
                }
            }

            return new LogQueryPartial
            {
                Day = day,
                Items = items,
                Total = total,
                Histogram = histogram,
                Facets = facets,
            };
        }
    }

    /// <summary>
    /// 命中该时间窗的日文件（升序）。SQLite 一天一个文件，因此不需要分区裁剪。
    /// </summary>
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

    // ---------------- 列表 / 聚合 ----------------

    private static List<LogListRow> ReadList(
        SqliteConnection connection,
        string where,
        Args args,
        int limit,
        bool descending,
        CancellationToken cancellationToken)
    {
        var direction = descending ? "DESC" : "ASC";

        // 正文只取预览，堆栈只取是否存在（与 DuckDB 版一致）
        var sql = $"""
            SELECT log_id, ts_us, level, service_name, environment, logger_name,
                   substr(message, 1, 2048) AS message_preview,
                   coalesce(length(message), 0) AS message_length,
                   exception IS NOT NULL AND length(exception) > 0 AS has_exception,
                   trace_id, span_id, attributes
            FROM logs
            WHERE {where}
            ORDER BY ts_us {direction}, log_id {direction}
            LIMIT {limit.ToString(CultureInfo.InvariantCulture)}
            """;

        using var command = connection.CreateCommand();
        command.CommandText = sql;
        Bind(command, args);

        using var reader = command.ExecuteReader();
        var rows = new List<LogListRow>(Math.Min(limit, 128));

        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();

            rows.Add(new LogListRow(
                Guid.Parse(reader.GetString(0)),
                FromMicros(reader.GetInt64(1)),
                reader.GetString(2),
                reader.GetString(3),
                NullableString(reader, 4),
                NullableString(reader, 5),
                NullableString(reader, 6),
                reader.IsDBNull(7) ? 0 : (int)reader.GetInt64(7),
                !reader.IsDBNull(8) && reader.GetInt64(8) != 0,
                NullableString(reader, 9),
                NullableString(reader, 10),
                AttributeJson.Parse(NullableString(reader, 11))));
        }

        return rows;
    }

    private static long ExecuteScalarLong(SqliteConnection connection, string where, Args args)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM logs WHERE {where}";
        Bind(command, args);

        var value = command.ExecuteScalar();

        return value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static List<HistogramCount> ReadHistogram(
        SqliteConnection connection,
        string where,
        Args args,
        long bucketMicroseconds)
    {
        var sql = $"""
            SELECT ts_us / {bucketMicroseconds.ToString(CultureInfo.InvariantCulture)} AS bucket,
                   count(*) AS total,
                   sum(CASE WHEN level IN ('Error', 'Fatal') THEN 1 ELSE 0 END) AS errors
            FROM logs
            WHERE {where}
            GROUP BY bucket
            ORDER BY bucket
            """;

        using var command = connection.CreateCommand();
        command.CommandText = sql;
        Bind(command, args);

        using var reader = command.ExecuteReader();
        var buckets = new List<HistogramCount>();

        while (reader.Read())
        {
            buckets.Add(new HistogramCount(
                reader.GetInt64(0),
                Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                reader.IsDBNull(2) ? 0 : Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture)));
        }

        return buckets;
    }

    private static List<FacetValue> ReadFacets(
        SqliteConnection connection,
        string where,
        Args args,
        string column,
        int limit)
    {
        var sql = $"""
            SELECT {column} AS value, count(*) AS total
            FROM logs
            WHERE {where}
            GROUP BY {column}
            ORDER BY total DESC, value ASC
            LIMIT {limit.ToString(CultureInfo.InvariantCulture)}
            """;

        using var command = connection.CreateCommand();
        command.CommandText = sql;
        Bind(command, args);

        using var reader = command.ExecuteReader();
        var values = new List<FacetValue>();

        while (reader.Read())
        {
            values.Add(new FacetValue(
                reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)));
        }

        return values;
    }

    // ---------------- WHERE 构建 ----------------

    /// <summary>
    /// 生成过滤条件（不含 <c>WHERE</c>），参数按顺序登记到 <paramref name="args"/>。
    /// </summary>
    private static string BuildWhere(
        LogQueryFilters filters,
        TimeRange range,
        Args args,
        DateTime? cursorTimestamp,
        Guid? cursorLogId,
        bool descending)
    {
        var conditions = new List<string>
        {
            $"ts_us >= {args.P(ToMicros(range.From))}",
            $"ts_us < {args.P(ToMicros(range.To))}",
        };

        // 游标分页：跨天查询时同一条条件应用到每个日文件，保证整体顺序稳定
        if (cursorTimestamp is not null && cursorLogId is not null)
        {
            var comparison = descending ? '<' : '>';
            var cursorMicros = ToMicros(cursorTimestamp.Value);
            var cursorId = cursorLogId.Value.ToString("D");

            conditions.Add(
                $"(ts_us {comparison} {args.P(cursorMicros)}"
                + $" OR (ts_us = {args.P(cursorMicros)} AND log_id {comparison} {args.P(cursorId)}))");
        }

        if (filters.Services.Count > 0)
        {
            conditions.Add($"service_name IN ({Placeholders(filters.Services, args)})");
        }

        if (filters.Levels.Count > 0)
        {
            conditions.Add($"level IN ({Placeholders(filters.Levels, args)})");
        }

        if (!string.IsNullOrWhiteSpace(filters.TraceId))
        {
            conditions.Add($"trace_id = {args.P(filters.TraceId)}");
        }

        if (!string.IsNullOrWhiteSpace(filters.SpanId))
        {
            conditions.Add($"span_id = {args.P(filters.SpanId)}");
        }

        if (!string.IsNullOrWhiteSpace(filters.Keyword))
        {
            // 关键词同时搜正文与异常堆栈；转义用户输入里的 % 与 _
            var pattern = "%" + EscapeLike(filters.Keyword) + "%";
            var condition = $"((message LIKE {args.P(pattern)} ESCAPE '\\')"
                            + $" OR (exception LIKE {args.P(pattern)} ESCAPE '\\'))";

            conditions.Add(condition);
        }

        foreach (var attribute in filters.Attributes)
        {
            conditions.Add(BuildAttributeCondition(attribute, args));
        }

        return string.Join("\n  AND ", conditions);
    }

    private static string BuildAttributeCondition(AttributeFilter filter, Args args)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(filter.Key, @"^[A-Za-z0-9._:\-/@]{1,128}$"))
        {
            throw new ArgumentException($"属性键不合法：{filter.Key}", nameof(filter));
        }

        var path = $"$.\"{filter.Key}\"";
        var extract = $"json_extract(attributes, '{path}')";

        switch (filter.Operator)
        {
            case AttributeOperator.Exists:
                return $"{extract} IS NOT NULL";

            case AttributeOperator.Eq:
                return $"{extract} = {args.P(filter.Value ?? string.Empty)}";

            case AttributeOperator.Neq:
                return $"({extract} <> {args.P(filter.Value ?? string.Empty)} OR {extract} IS NULL)";

            case AttributeOperator.Contains:
                return $"{extract} LIKE {args.P("%" + EscapeLike(filter.Value ?? string.Empty) + "%")} ESCAPE '\\'";

            default:
                throw new ArgumentOutOfRangeException(nameof(filter), filter.Operator, "未知的属性操作符。");
        }
    }

    private static string Placeholders(IReadOnlyList<string> values, Args args)
    {
        var builder = new StringBuilder(values.Count * 8);

        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append(args.P(values[i]));
        }

        return builder.ToString();
    }

    /// <summary>转义 LIKE 的通配符，配合 <c>ESCAPE '\'</c> 使用。</summary>
    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    // ---------------- 读取辅助 ----------------

    private static void Bind(SqliteCommand command, Args args)
    {
        var values = args.ToArray();

        for (var i = 0; i < values.Length; i++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "$p" + i.ToString(CultureInfo.InvariantCulture);
            parameter.Value = values[i] ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
    }

    private static long ToMicros(DateTime value) => (Partitions.ToUtc(value) - DateTime.UnixEpoch).Ticks / 10;

    private static DateTime FromMicros(long micros) => DateTime.UnixEpoch.AddTicks(micros * 10);

    private static string? NullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    /// <summary>参数收集器：把值登记为 <c>$p0</c>…，与 <c>SqliteMetaStore</c> 同一套约定。</summary>
    private sealed class Args
    {
        private readonly List<object?> _values = [];

        public string P(object? value)
        {
            _values.Add(value);
            return "$p" + (_values.Count - 1).ToString(CultureInfo.InvariantCulture);
        }

        public object?[] ToArray() => [.. _values];
    }
}
