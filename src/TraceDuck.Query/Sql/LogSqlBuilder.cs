using System.Text;
using System.Text.RegularExpressions;
using TraceDuck.Core.Query;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Time;

namespace TraceDuck.Query.Sql;

/// <summary>
/// 日志检索 SQL 的构建。设计文档 §8.2、§8.3。
/// <para>
/// 约定：
/// <list type="bullet">
/// <item>分区表名由服务端枚举生成（<c>logs_HHmm</c>），绝不拼接用户输入；</item>
/// <item>JSON 键统一 <c>$."key"</c> 形式（M0 实测：不加引号会被当作嵌套路径，静默返回 NULL）；</item>
/// <item>参数统一 <c>?</c> 顺序绑定；</item>
/// <item>列清单显式写出，不用 <c>SELECT *</c>，便于 Schema 演进时补 NULL。</item>
/// </list>
/// </para>
/// </summary>
public static partial class LogSqlBuilder
{
    /// <summary>列表查询的投影列（正文只取预览，堆栈只取是否存在）。</summary>
    private const string ListProjection = """
        log_id,
        timestamp,
        level,
        service_name,
        environment,
        logger_name,
        CASE WHEN message IS NULL THEN NULL ELSE substring(message, 1, 2048) END AS message_preview,
        CASE WHEN message IS NULL THEN 0 ELSE length(message) END AS message_length,
        exception IS NOT NULL AND length(exception) > 0 AS has_exception,
        trace_id,
        span_id,
        attributes
        """;

    /// <summary>
    /// 分区 UNION ALL 的源列清单。
    /// <para>
    /// 必须保留全列：过滤条件（关键词搜 message/exception）在外层应用，
    /// 若子查询只投影预览列，外层就找不到 <c>message</c> 列。
    /// </para>
    /// </summary>
    private static readonly string SourceColumns = string.Join(", ", DayFileLayout.LogColumns);

    /// <summary>
    /// 生成命中的分区表的 <c>UNION ALL</c> 子查询（保留全列，过滤在外层做）。
    /// </summary>
    /// <param name="partitionIndexes">分区索引（0~95）。</param>
    public static string BuildPartitionUnion(IEnumerable<int> partitionIndexes)
    {
        var tables = new List<string>();

        foreach (var index in partitionIndexes)
        {
            tables.Add($"SELECT {SourceColumns} FROM {PartitionTableName(index)}");
        }

        return tables.Count == 0 ? string.Empty : string.Join("\nUNION ALL\n", tables);
    }

    /// <summary>
    /// 生成过滤条件（不含 <c>WHERE</c> 关键字），并把参数依次加入 <paramref name="args"/>。
    /// </summary>
    /// <param name="filters">过滤器。</param>
    /// <param name="from">起始时间（含）。</param>
    /// <param name="to">结束时间（不含）。</param>
    /// <param name="args">参数收集器。</param>
    /// <param name="cursorTimestamp">游标时间；为 <see langword="null"/> 表示第一页。</param>
    /// <param name="cursorLogId">游标 ID。</param>
    /// <param name="descending">排序方向（影响游标比较方向）。</param>
    public static string BuildWhere(
        LogQueryFilters filters,
        DateTime from,
        DateTime to,
        List<object?> args,
        DateTime? cursorTimestamp = null,
        Guid? cursorLogId = null,
        bool descending = true)
    {
        ArgumentNullException.ThrowIfNull(filters);
        ArgumentNullException.ThrowIfNull(args);

        var conditions = new List<string>
        {
            "timestamp >= ?",
            "timestamp < ?",
        };

        args.Add(from);
        args.Add(to);

        // 游标分页：跨天查询时同一条条件应用到每个日文件，保证整体顺序稳定
        if (cursorTimestamp is not null && cursorLogId is not null)
        {
            var comparison = descending ? '<' : '>';

            conditions.Add(
                $"(timestamp {comparison} ? OR (timestamp = ? AND log_id {comparison} ?))");

            args.Add(cursorTimestamp.Value);
            args.Add(cursorTimestamp.Value);
            args.Add(cursorLogId.Value);
        }

        if (filters.Services.Count > 0)
        {
            conditions.Add($"service_name IN ({Placeholders(filters.Services.Count)})");
            args.AddRange(filters.Services.Cast<object?>());
        }

        if (filters.Levels.Count > 0)
        {
            conditions.Add($"level IN ({Placeholders(filters.Levels.Count)})");
            args.AddRange(filters.Levels.Cast<object?>());
        }

        if (!string.IsNullOrWhiteSpace(filters.TraceId))
        {
            conditions.Add("trace_id = ?");
            args.Add(filters.TraceId);
        }

        if (!string.IsNullOrWhiteSpace(filters.SpanId))
        {
            conditions.Add("span_id = ?");
            args.Add(filters.SpanId);
        }

        if (!string.IsNullOrWhiteSpace(filters.Keyword))
        {
            // 关键词同时搜正文与异常堆栈；ESCAPE 处理用户输入里的 % 和 _
            var pattern = "%" + EscapeLike(filters.Keyword) + "%";

            conditions.Add("(message ILIKE ? ESCAPE '\\' OR exception ILIKE ? ESCAPE '\\')");
            args.Add(pattern);
            args.Add(pattern);
        }

        foreach (var attribute in filters.Attributes)
        {
            conditions.Add(BuildAttributeCondition(attribute, args));
        }

        return string.Join("\n  AND ", conditions);
    }

    /// <summary>生成列表查询 SQL。多取一条用于判断是否还有下一页。</summary>
    /// <param name="partitionUnion">分区 UNION ALL 子查询。</param>
    /// <param name="where">过滤条件。</param>
    /// <param name="descending">是否按时间倒序。</param>
    public static string BuildListQuery(string partitionUnion, string where, bool descending)
    {
        var direction = descending ? "DESC" : "ASC";

        return $"""
            SELECT {ListProjection} FROM (
            {Indent(partitionUnion)}
            ) t
            WHERE {where}
            ORDER BY timestamp {direction}, log_id {direction}
            LIMIT ?
            """;
    }

    /// <summary>生成总数查询 SQL。</summary>
    public static string BuildCountQuery(string partitionUnion, string where) => $"""
        SELECT count(*) FROM (
        {Indent(partitionUnion)}
        ) t
        WHERE {where}
        """;

    /// <summary>
    /// 生成直方图查询。桶按 <c>epoch_us / bucket_us</c> 取整，前端负责补空桶。
    /// </summary>
    public static string BuildHistogramQuery(string partitionUnion, string where) => $"""
        SELECT
            CAST(floor(epoch_us(timestamp) / ?) AS BIGINT) AS bucket,
            count(*) AS total,
            count(*) FILTER (WHERE level IN ('Error', 'Fatal')) AS errors
        FROM (
        {Indent(partitionUnion)}
        ) t
        WHERE {where}
        GROUP BY bucket
        ORDER BY bucket
        """;

    /// <summary>生成 facet 查询（按某一列的计数）。</summary>
    /// <param name="partitionUnion">分区 UNION ALL 子查询。</param>
    /// <param name="where">过滤条件（应已排除该维度自身）。</param>
    /// <param name="column">列名，只允许 <c>service_name</c> / <c>level</c>。</param>
    public static string BuildFacetQuery(string partitionUnion, string where, string column)
    {
        if (column is not ("service_name" or "level"))
        {
            throw new ArgumentOutOfRangeException(nameof(column), column, "只支持 service_name 与 level 两个维度。");
        }

        return $"""
            SELECT {column} AS value, count(*) AS total
            FROM (
            {Indent(partitionUnion)}
            ) t
            WHERE {where}
            GROUP BY {column}
            ORDER BY total DESC
            LIMIT ?
            """;
    }

    /// <summary>生成按 <c>log_id</c> 定位详情 SQL（必须在单个分区内查，调用方负责传对表名）。</summary>
    public static string BuildDetailQuery(string table) => $"""
        SELECT log_id, timestamp, observed_at, level, service_name, environment, host_name, logger_name,
               message, exception, trace_id, span_id, attributes, resource
        FROM {table}
        WHERE log_id = ?
        """;

    /// <summary>
    /// 构建一条属性过滤条件。键名先过白名单，再以 <c>$."key"</c> 形式嵌入。
    /// </summary>
    private static string BuildAttributeCondition(AttributeFilter filter, List<object?> args)
    {
        if (!AttributeKeyPattern().IsMatch(filter.Key))
        {
            throw new ArgumentException($"属性键不合法：{filter.Key}", nameof(filter));
        }

        var path = $"$.\"{filter.Key}\"";

        switch (filter.Operator)
        {
            case AttributeOperator.Exists:
                return $"json_extract_string(attributes, '{path}') IS NOT NULL";

            case AttributeOperator.Eq:
                args.Add(filter.Value ?? string.Empty);
                return $"json_extract_string(attributes, '{path}') = ?";

            case AttributeOperator.Neq:
                args.Add(filter.Value ?? string.Empty);
                return $"(json_extract_string(attributes, '{path}') <> ? OR json_extract_string(attributes, '{path}') IS NULL)";

            case AttributeOperator.Contains:
                args.Add("%" + EscapeLike(filter.Value ?? string.Empty) + "%");
                return $"json_extract_string(attributes, '{path}') ILIKE ? ESCAPE '\\'";

            default:
                throw new ArgumentOutOfRangeException(nameof(filter), filter.Operator, "未知的属性操作符。");
        }
    }

    /// <summary>分区索引 → 表名。索引越界时抛异常，避免拼出空表名。</summary>
    public static string PartitionTableName(int index)
    {
        if (index < 0 || index >= DayFileLayout.PartitionTables)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "分区索引必须在 0~95 之间。");
        }

        return $"logs_{index * Partitions.Minutes / 60:D2}{index * Partitions.Minutes % 60:D2}";
    }

    /// <summary>转义 LIKE 的通配符，配合 <c>ESCAPE '\'</c> 使用。</summary>
    public static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static string Placeholders(int count)
    {
        var builder = new StringBuilder(count * 3);

        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append('?');
        }

        return builder.ToString();
    }

    private static string Indent(string sql)
    {
        var lines = sql.Split('\n');
        var builder = new StringBuilder(sql.Length + lines.Length * 2);

        foreach (var line in lines)
        {
            builder.Append("  ").Append(line).Append('\n');
        }

        return builder.ToString().TrimEnd('\n');
    }

    /// <summary>
    /// 属性键白名单：字母、数字、点、下划线、短横线、冒号、斜杠、@。
    /// 不允许引号、花括号等能破坏 JSON 路径的字符。
    /// </summary>
    [GeneratedRegex(@"^[A-Za-z0-9._:\-/@]{1,128}$", RegexOptions.CultureInvariant)]
    public static partial Regex AttributeKeyPattern();
}
