namespace TraceDuck.Storage.Sqlite;

/// <summary>
/// SQLite 日文件的结构定义：文件名、列清单、DDL、索引。设计文档 §5.10。
/// <para>
/// 与 DuckDB 版（<c>DayFileLayout</c>）的差别：
/// <list type="bullet">
/// <item>一天一个文件、<b>一张</b>日志表 + <b>一张</b> Span 表，不再切 96 个分区——
/// 行存引擎里分区只会让查询多拼 <c>UNION ALL</c>，实测反而不如单表 + 索引；</item>
/// <item>时间统一存 <c>INTEGER</c> 的 epoch 微秒（<c>ts_us</c>/<c>start_us</c>/<c>end_us</c>）：
/// 直方图分桶就是整数除法，也免去文本日期比较；</item>
/// <item>索引在日文件封存时建（见 <see cref="SqliteDayStore.TryCloseAsync"/>），
/// 批量导入比逐行维护索引快得多。</item>
/// </list>
/// </para>
/// </summary>
internal static class SqliteSchema
{
    /// <summary>当前日文件结构版本，写入 <c>_meta.schema_version</c>。</summary>
    public const int SchemaVersion = 1;

    /// <summary>日志表名。</summary>
    public const string LogTable = "logs";

    /// <summary>Span 表名。</summary>
    public const string SpanTable = "spans";

    /// <summary>Trace 汇总表名。</summary>
    public const string TracesTable = "traces";

    /// <summary>日志表列（顺序与插入语句一致）。</summary>
    public static readonly string[] LogColumns =
    [
        "log_id",
        "ts_us",
        "observed_us",
        "service_name",
        "environment",
        "host_name",
        "logger_name",
        "level",
        "message",
        "exception",
        "trace_id",
        "span_id",
        "attributes",
        "resource",
    ];

    /// <summary>Span 表列。</summary>
    public static readonly string[] SpanColumns =
    [
        "trace_id",
        "span_id",
        "parent_span_id",
        "service_name",
        "environment",
        "operation_name",
        "span_kind",
        "start_us",
        "end_us",
        "duration_us",
        "status_code",
        "status_message",
        "scope_name",
        "attributes",
        "events",
        "resource",
    ];

    /// <summary>Trace 汇总表列。</summary>
    public static readonly string[] TraceColumns =
    [
        "trace_id",
        "root_span_id",
        "root_service",
        "root_operation",
        "start_us",
        "end_us",
        "duration_us",
        "span_count",
        "error_count",
        "has_error",
        "is_incomplete",
        "updated_us",
    ];

    /// <summary>某天的日文件名，如 <c>data_20261213.sqlite</c>。</summary>
    public static string DayFileName(DateOnly day) => $"data_{day:yyyyMMdd}.sqlite";

    /// <summary>从文件名解析日期；不匹配返回 <see langword="null"/>。</summary>
    public static DateOnly? ParseDayFileName(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);

        if (name.Length != "data_yyyyMMdd".Length || !name.StartsWith("data_", StringComparison.Ordinal))
        {
            return null;
        }

        return DateOnly.TryParseExact(
            name[5..],
            "yyyyMMdd",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,
            out var day)
            ? day
            : null;
    }

    /// <summary>建表语句（含元信息表）。</summary>
    public static string CreateTablesSql() => $"""
        CREATE TABLE IF NOT EXISTS {LogTable} (
            log_id        TEXT    NOT NULL,
            ts_us         INTEGER NOT NULL,
            observed_us   INTEGER,
            service_name  TEXT    NOT NULL,
            environment   TEXT,
            host_name     TEXT,
            logger_name   TEXT,
            level         TEXT    NOT NULL,
            message       TEXT,
            exception     TEXT,
            trace_id      TEXT,
            span_id       TEXT,
            attributes    TEXT,
            resource      TEXT
        );

        CREATE TABLE IF NOT EXISTS {SpanTable} (
            trace_id       TEXT    NOT NULL,
            span_id        TEXT    NOT NULL,
            parent_span_id TEXT,
            service_name   TEXT    NOT NULL,
            environment    TEXT,
            operation_name TEXT    NOT NULL,
            span_kind      TEXT,
            start_us       INTEGER NOT NULL,
            end_us         INTEGER NOT NULL,
            duration_us    INTEGER NOT NULL,
            status_code    TEXT,
            status_message TEXT,
            scope_name     TEXT,
            attributes     TEXT,
            events         TEXT,
            resource       TEXT
        );

        CREATE TABLE IF NOT EXISTS {TracesTable} (
            trace_id      TEXT PRIMARY KEY,
            root_span_id  TEXT,
            root_service  TEXT,
            root_operation TEXT,
            start_us      INTEGER NOT NULL,
            end_us        INTEGER,
            duration_us   INTEGER,
            span_count    INTEGER NOT NULL DEFAULT 0,
            error_count   INTEGER NOT NULL DEFAULT 0,
            has_error     INTEGER NOT NULL DEFAULT 0,
            is_incomplete INTEGER NOT NULL DEFAULT 0,
            updated_us    INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS _meta (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        """;

    /// <summary>
    /// 索引语句。日文件封存时执行，之后不再写入，索引收益稳定。
    /// <para>
    /// <c>ix_logs_trace</c> 与 <c>ix_spans_trace</c> 是 <b>partial index</b>：
    /// 日志里只有带链路的那部分行有 <c>trace_id</c>，其余为 NULL。
    /// 对 NULL 行建索引既占页又没有查询价值（查询条件永远是 <c>trace_id = ?</c>），
    /// 实测可省约 3% 的日文件体积，且不影响任何现有查询的索引可用性。
    /// </para>
    /// </summary>
    public static string CreateIndexesSql() => $"""
        CREATE INDEX IF NOT EXISTS ix_logs_ts      ON {LogTable}(ts_us);
        CREATE INDEX IF NOT EXISTS ix_logs_trace   ON {LogTable}(trace_id) WHERE trace_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_spans_trace  ON {SpanTable}(trace_id) WHERE trace_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_spans_start  ON {SpanTable}(start_us);
        CREATE INDEX IF NOT EXISTS ix_traces_start ON {TracesTable}(start_us);
        """;

    /// <summary>
    /// 日文件的页大小（字节）。<b>只在建库时生效</b>，必须是 512 到 65536 之间 2 的幂。
    /// <para>
    /// 16 KB 相比默认 4 KB：B-tree 更浅、一次 I/O 取到更多行，
    /// 实测 300 万条日志的写入快约 25%，体积再省 3%（见 <c>spikes/SqliteSpaceProbe</c>）。
    /// </para>
    /// </summary>
    public const int PageSize = 16_384;

    /// <summary>
    /// 建库前的 PRAGMA。必须在 <c>CREATE TABLE</c> 之前执行，否则页大小沿用默认值。
    /// </summary>
    public static string PageSizePragma => $"PRAGMA page_size={PageSize}";

    /// <summary>索引是否已建（封存过的日期应返回 <see langword="true"/>）。</summary>
    public const string IndexProbeSql = "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'ix_logs_ts'";
}
