namespace TraceDuck.Core.Storage;

/// <summary>
/// 日文件的物理布局约定：文件名、表名、列清单、DDL。设计文档 §5.1 ~ §5.3。
/// <para>
/// 查询层不写 <c>SELECT *</c>，按这里声明的列清单显式选择，便于 Schema 演进时补 NULL 列。
/// </para>
/// </summary>
public static class DayFileLayout
{
    /// <summary>当前日文件结构版本，写入 <c>_meta.schema_version</c>。</summary>
    public const int SchemaVersion = 1;

    /// <summary>分区表数量（96 张日志 + 96 张 Span）。</summary>
    public const int PartitionTables = 96;

    /// <summary>元信息表。</summary>
    public const string MetaTable = "_meta";

    /// <summary>Trace 汇总表。</summary>
    public const string TracesTable = "traces";

    /// <summary>日志表列（顺序与 Appender 写入一致）。</summary>
    public static readonly string[] LogColumns =
    [
        "log_id",
        "timestamp",
        "observed_at",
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

    /// <summary>Span 表列（顺序与 Appender 写入一致）。</summary>
    public static readonly string[] SpanColumns =
    [
        "trace_id",
        "span_id",
        "parent_span_id",
        "service_name",
        "environment",
        "operation_name",
        "span_kind",
        "start_time",
        "end_time",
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
        "start_time",
        "end_time",
        "duration_us",
        "span_count",
        "error_count",
        "has_error",
        "is_incomplete",
        "updated_at",
    ];

    /// <summary>所有分区后缀：<c>0000</c>、<c>0015</c> …… <c>2345</c>。</summary>
    public static IEnumerable<string> PartitionSuffixes()
    {
        for (var minutes = 0; minutes < 24 * 60; minutes += 15)
        {
            yield return $"{minutes / 60:D2}{minutes % 60:D2}";
        }
    }

    /// <summary>日志分区表 DDL。</summary>
    public static string CreateLogTableSql(string table) =>
        $"""
        CREATE TABLE IF NOT EXISTS {table} (
            log_id        UUID NOT NULL,
            timestamp     TIMESTAMP NOT NULL,
            observed_at   TIMESTAMP,
            service_name  VARCHAR NOT NULL,
            environment   VARCHAR,
            host_name     VARCHAR,
            logger_name   VARCHAR,
            level         VARCHAR NOT NULL,
            message       VARCHAR,
            exception     VARCHAR,
            trace_id      VARCHAR,
            span_id       VARCHAR,
            attributes    JSON,
            resource      JSON
        );
        """;

    /// <summary>Span 分区表 DDL。</summary>
    public static string CreateSpanTableSql(string table) =>
        $"""
        CREATE TABLE IF NOT EXISTS {table} (
            trace_id        VARCHAR NOT NULL,
            span_id         VARCHAR NOT NULL,
            parent_span_id  VARCHAR,
            service_name    VARCHAR NOT NULL,
            environment     VARCHAR,
            operation_name  VARCHAR NOT NULL,
            span_kind       VARCHAR,
            start_time      TIMESTAMP NOT NULL,
            end_time        TIMESTAMP NOT NULL,
            duration_us     BIGINT NOT NULL,
            status_code     VARCHAR,
            status_message  VARCHAR,
            scope_name      VARCHAR,
            attributes      JSON,
            events          JSON,
            resource        JSON
        );
        """;

    /// <summary>Trace 汇总表 DDL。</summary>
    public const string CreateTracesTableSql = """
        CREATE TABLE IF NOT EXISTS traces (
            trace_id        VARCHAR PRIMARY KEY,
            root_span_id    VARCHAR,
            root_service    VARCHAR,
            root_operation  VARCHAR,
            start_time      TIMESTAMP NOT NULL,
            end_time        TIMESTAMP,
            duration_us     BIGINT,
            span_count      BIGINT NOT NULL DEFAULT 0,
            error_count     BIGINT NOT NULL DEFAULT 0,
            has_error       BOOLEAN NOT NULL DEFAULT FALSE,
            is_incomplete   BOOLEAN NOT NULL DEFAULT FALSE,
            updated_at      TIMESTAMP NOT NULL
        );
        """;

    /// <summary>元信息表 DDL。</summary>
    public const string CreateMetaTableSql = """
        CREATE TABLE IF NOT EXISTS _meta (
            key   VARCHAR PRIMARY KEY,
            value VARCHAR NOT NULL
        );
        """;
}
