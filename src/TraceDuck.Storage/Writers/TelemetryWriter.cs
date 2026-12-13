using DuckDB.NET.Data;
using TraceDuck.Core.Ingest;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Telemetry;

namespace TraceDuck.Storage.Writers;

/// <summary>
/// 把归一化条目写入日文件：分区路由 + Appender 批量写入 + Trace 汇总 upsert。
/// 设计文档 §7.3、§7.4、§5.3。
/// <para>
/// 所有写入串行执行（<see cref="SemaphoreSlim"/>），因为 DuckDB 的写入在同一文件上不适合并发；
/// 查询仍可复用同一句柄的连接（同配置多连接安全）。
/// </para>
/// </summary>
public sealed class TelemetryWriter : ITelemetrySink, IDisposable
{
    /// <summary>
    /// Trace 汇总的 upsert。M0 实测：临时表 + 单条 INSERT SELECT 比逐行 upsert 快约 1000 倍（附录 C）。
    /// </summary>
    private const string TraceUpsertSql = """
        INSERT INTO traces (
            trace_id, root_span_id, root_service, root_operation,
            start_time, end_time, duration_us,
            span_count, error_count, has_error, is_incomplete, updated_at
        )
        SELECT
            trace_id, root_span_id, root_service, root_operation,
            start_time, end_time,
            CAST(epoch_us(end_time) - epoch_us(start_time) AS BIGINT),
            span_count, error_count, has_error, is_incomplete,
            CAST(now() AT TIME ZONE 'UTC' AS TIMESTAMP)
        FROM trace_stage
        ON CONFLICT (trace_id) DO UPDATE SET
            start_time    = LEAST(traces.start_time, excluded.start_time),
            end_time      = GREATEST(COALESCE(traces.end_time, excluded.end_time), excluded.end_time),
            duration_us   = CAST(epoch_us(GREATEST(COALESCE(traces.end_time, excluded.end_time), excluded.end_time))
                                 - epoch_us(LEAST(traces.start_time, excluded.start_time)) AS BIGINT),
            span_count    = traces.span_count + excluded.span_count,
            error_count   = traces.error_count + excluded.error_count,
            has_error     = traces.has_error OR excluded.has_error,
            root_span_id  = COALESCE(traces.root_span_id, excluded.root_span_id),
            root_service  = COALESCE(traces.root_service, excluded.root_service),
            root_operation= COALESCE(traces.root_operation, excluded.root_operation),
            is_incomplete = traces.is_incomplete AND excluded.is_incomplete,
            updated_at    = excluded.updated_at
        """;

    private const string CreateTraceStageSql = """
        CREATE OR REPLACE TEMP TABLE trace_stage (
            trace_id       VARCHAR,
            root_span_id   VARCHAR,
            root_service   VARCHAR,
            root_operation VARCHAR,
            start_time     TIMESTAMP,
            end_time       TIMESTAMP,
            span_count     BIGINT,
            error_count    BIGINT,
            has_error      BOOLEAN,
            is_incomplete  BOOLEAN
        )
        """;

    private readonly DayFileManager _dayFiles;
    private readonly MetaDatabase? _meta;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private bool _disposed;

    public TelemetryWriter(DayFileManager dayFiles, MetaDatabase? meta = null)
    {
        ArgumentNullException.ThrowIfNull(dayFiles);

        _dayFiles = dayFiles;
        _meta = meta;
    }

    /// <inheritdoc />
    public async Task WriteLogsAsync(IReadOnlyList<LogEntry> batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);

        if (batch.Count == 0)
        {
            return;
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            foreach (var dayGroup in GroupByDay(batch))
            {
                var handle = await _dayFiles.OpenForWriteAsync(dayGroup.Key, cancellationToken).ConfigureAwait(false);
                var connection = handle.Acquire();

                try
                {
                    var count = 0;

                    foreach (var tableGroup in dayGroup.GroupBy(static e => e.PartitionTable))
                    {
                        using var appender = connection.CreateAppender(tableGroup.Key);

                        foreach (var entry in tableGroup)
                        {
                            appender.AppendRow(entry, static (row, e) => AppendLog(row, e));
                            count++;
                        }
                    }

                    _meta?.AddCounts(dayGroup.Key, count, 0, 0);
                }
                finally
                {
                    handle.Release(connection);
                }
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task WriteSpansAsync(IReadOnlyList<SpanEntry> batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);

        if (batch.Count == 0)
        {
            return;
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            foreach (var dayGroup in GroupByDay(batch))
            {
                var handle = await _dayFiles.OpenForWriteAsync(dayGroup.Key, cancellationToken).ConfigureAwait(false);
                var connection = handle.Acquire();

                try
                {
                    var count = 0;

                    foreach (var tableGroup in dayGroup.GroupBy(static e => e.PartitionTable))
                    {
                        using var appender = connection.CreateAppender(tableGroup.Key);

                        foreach (var entry in tableGroup)
                        {
                            appender.AppendRow(entry, static (row, e) => AppendSpan(row, e));
                            count++;
                        }
                    }

                    var aggregates = TraceAggregator.Aggregate(dayGroup.ToArray());
                    UpsertTraceSummaries(connection, aggregates);

                    _meta?.AddCounts(dayGroup.Key, 0, count, aggregates.Count);
                }
                finally
                {
                    handle.Release(connection);
                }
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _writeGate.Dispose();
    }

    private static IEnumerable<IGrouping<DateOnly, LogEntry>> GroupByDay(IReadOnlyList<LogEntry> batch)
    {
        // 批次通常只跨一天；用字典手工分组避免 LINQ 的延迟执行被后续 await 打断
        var groups = new Dictionary<DateOnly, List<LogEntry>>();

        foreach (var entry in batch)
        {
            if (!groups.TryGetValue(entry.Day, out var list))
            {
                list = [];
                groups.Add(entry.Day, list);
            }

            list.Add(entry);
        }

        foreach (var pair in groups)
        {
            yield return new Grouping<DateOnly, LogEntry>(pair.Key, pair.Value);
        }
    }

    private static IEnumerable<IGrouping<DateOnly, SpanEntry>> GroupByDay(IReadOnlyList<SpanEntry> batch)
    {
        var groups = new Dictionary<DateOnly, List<SpanEntry>>();

        foreach (var entry in batch)
        {
            if (!groups.TryGetValue(entry.Day, out var list))
            {
                list = [];
                groups.Add(entry.Day, list);
            }

            list.Add(entry);
        }

        foreach (var pair in groups)
        {
            yield return new Grouping<DateOnly, SpanEntry>(pair.Key, pair.Value);
        }
    }

    private static void UpsertTraceSummaries(DuckDBConnection connection, IReadOnlyList<TraceAggregate> aggregates)
    {
        if (aggregates.Count == 0)
        {
            return;
        }

        Execute(connection, CreateTraceStageSql);

        using (var appender = connection.CreateAppender("trace_stage"))
        {
            foreach (var aggregate in aggregates)
            {
                appender.AppendRow(aggregate, static (row, a) =>
                {
                    row.AppendValue(a.TraceId);
                    row.AppendValue(a.RootSpanId);
                    row.AppendValue(a.RootService);
                    row.AppendValue(a.RootOperation);
                    row.AppendValue(a.StartTime);
                    row.AppendValue(a.EndTime);
                    row.AppendValue(a.SpanCount);
                    row.AppendValue(a.ErrorCount);
                    row.AppendValue(a.HasError);
                    row.AppendValue(a.IsIncomplete);
                });
            }
        }

        Execute(connection, TraceUpsertSql);
        Execute(connection, "DROP TABLE IF EXISTS trace_stage");
    }

    private static void AppendLog(IDuckDBAppenderRow row, LogEntry entry)
    {
        // 顺序必须与 DayFileLayout.CreateLogTableSql 的列顺序一致
        row.AppendValue(entry.LogId);
        row.AppendValue(entry.Timestamp);
        AppendNullable(row, entry.ObservedAt);
        row.AppendValue(entry.ServiceName);
        row.AppendValue(entry.Environment);
        row.AppendValue(entry.HostName);
        row.AppendValue(entry.LoggerName);
        row.AppendValue(entry.Level.ToWireValue());
        row.AppendValue(entry.Message);
        row.AppendValue(entry.Exception);
        row.AppendValue(entry.TraceId);
        row.AppendValue(entry.SpanId);
        AppendJson(row, entry.Attributes);
        AppendJson(row, entry.Resource);
    }

    private static void AppendSpan(IDuckDBAppenderRow row, SpanEntry entry)
    {
        // 顺序必须与 DayFileLayout.CreateSpanTableSql 的列顺序一致
        row.AppendValue(entry.TraceId);
        row.AppendValue(entry.SpanId);
        row.AppendValue(entry.ParentSpanId);
        row.AppendValue(entry.ServiceName);
        row.AppendValue(entry.Environment);
        row.AppendValue(entry.OperationName);
        row.AppendValue(entry.Kind.ToWireValue());
        row.AppendValue(entry.StartTime);
        row.AppendValue(entry.EndTime);
        row.AppendValue(entry.DurationUs);
        row.AppendValue(entry.Status.ToWireValue());
        row.AppendValue(entry.StatusMessage);
        row.AppendValue(entry.ScopeName);
        AppendJson(row, entry.Attributes);
        row.AppendValue(entry.Events);
        AppendJson(row, entry.Resource);
    }

    private static void AppendNullable(IDuckDBAppenderRow row, DateTime? value)
    {
        if (value is null)
        {
            row.AppendNullValue();
        }
        else
        {
            row.AppendValue(value);
        }
    }

    private static void AppendJson(IDuckDBAppenderRow row, IReadOnlyDictionary<string, string>? map)
    {
        if (map is null || map.Count == 0)
        {
            row.AppendNullValue();
            return;
        }

        row.AppendValue(AttributeBuilder.Serialize(map));
    }

    private static void Execute(DuckDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private sealed class Grouping<TKey, TElement>(TKey key, IReadOnlyList<TElement> items) : IGrouping<TKey, TElement>
    {
        public TKey Key => key;

        public IEnumerator<TElement> GetEnumerator() => items.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => items.GetEnumerator();
    }
}
