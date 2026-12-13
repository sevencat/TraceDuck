using System.Globalization;
using Microsoft.Data.Sqlite;
using TraceDuck.Core.Ingest;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Time;

namespace TraceDuck.Storage.Sqlite;

/// <summary>
/// 把归一化条目写入 SQLite 日文件：按天分文件、单事务批量 INSERT、同步维护 traces 汇总。
/// 设计文档 §5.10、§7.4。
/// <para>
/// 所有写入串行执行（<see cref="SemaphoreSlim"/>）：SQLite 本身只有单写入者，
/// 串行化同时也保证了共享写入连接的线程安全。
/// </para>
/// </summary>
public sealed class SqliteTelemetryWriter : ITelemetrySink, IDisposable
{
    private const string InsertLogSql = """
        INSERT INTO logs (log_id, ts_us, observed_us, service_name, environment, host_name,
                          logger_name, level, message, exception, trace_id, span_id, attributes, resource)
        VALUES ($p0, $p1, $p2, $p3, $p4, $p5, $p6, $p7, $p8, $p9, $p10, $p11, $p12, $p13)
        """;

    private const string InsertSpanSql = """
        INSERT INTO spans (trace_id, span_id, parent_span_id, service_name, environment, operation_name,
                           span_kind, start_us, end_us, duration_us, status_code, status_message,
                           scope_name, attributes, events, resource)
        VALUES ($p0, $p1, $p2, $p3, $p4, $p5, $p6, $p7, $p8, $p9, $p10, $p11, $p12, $p13, $p14, $p15)
        """;

    /// <summary>
    /// Trace 汇总 upsert。时间列都是 epoch 微秒，跨度直接用整数减法，不需要引擎的日期函数。
    /// </summary>
    private const string UpsertTraceSql = """
        INSERT INTO traces (trace_id, root_span_id, root_service, root_operation,
                            start_us, end_us, duration_us, span_count, error_count,
                            has_error, is_incomplete, updated_us)
        VALUES ($trace, $rootSpan, $rootService, $rootOperation,
                $start, $end, $end - $start, $spanCount, $errorCount,
                $hasError, $incomplete, $updated)
        ON CONFLICT (trace_id) DO UPDATE SET
            start_us       = MIN(traces.start_us, excluded.start_us),
            end_us         = MAX(COALESCE(traces.end_us, excluded.end_us), excluded.end_us),
            duration_us    = MAX(COALESCE(traces.end_us, excluded.end_us), excluded.end_us)
                             - MIN(traces.start_us, excluded.start_us),
            span_count     = traces.span_count + excluded.span_count,
            error_count    = traces.error_count + excluded.error_count,
            has_error      = MAX(traces.has_error, excluded.has_error),
            root_span_id   = COALESCE(traces.root_span_id, excluded.root_span_id),
            root_service   = COALESCE(traces.root_service, excluded.root_service),
            root_operation = COALESCE(traces.root_operation, excluded.root_operation),
            is_incomplete  = MIN(traces.is_incomplete, excluded.is_incomplete),
            updated_us     = excluded.updated_us
        """;

    private readonly SqliteDayStore _store;
    private readonly IMetaStore? _meta;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private bool _disposed;

    public SqliteTelemetryWriter(SqliteDayStore store, IMetaStore? meta = null)
    {
        ArgumentNullException.ThrowIfNull(store);

        _store = store;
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

            foreach (var group in GroupByDay(batch))
            {
                var connection = await _store.OpenForWriteAsync(group.Key, cancellationToken).ConfigureAwait(false);

                using var transaction = connection.BeginTransaction();
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = InsertLogSql;

                var parameters = AddParameters(command, 14);
                var written = 0;

                foreach (var entry in group.Value)
                {
                    BindLog(parameters, entry);
                    command.ExecuteNonQuery();
                    written++;
                }

                transaction.Commit();

                _meta?.AddCounts(group.Key, written, 0, 0);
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

            foreach (var group in GroupByDay(batch))
            {
                var connection = await _store.OpenForWriteAsync(group.Key, cancellationToken).ConfigureAwait(false);
                var aggregates = TraceAggregator.Aggregate(group.Value.ToArray());

                using (var transaction = connection.BeginTransaction())
                {
                    using (var command = connection.CreateCommand())
                    {
                        command.Transaction = transaction;
                        command.CommandText = InsertSpanSql;

                        var parameters = AddParameters(command, 16);

                        foreach (var entry in group.Value)
                        {
                            BindSpan(parameters, entry);
                            command.ExecuteNonQuery();
                        }
                    }

                    UpsertTraces(connection, transaction, aggregates);
                    transaction.Commit();
                }

                _meta?.AddCounts(group.Key, 0, group.Value.Count, aggregates.Count);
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

    // ---------------- 内部 ----------------

    private static void UpsertTraces(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<TraceAggregate> aggregates)
    {
        if (aggregates.Count == 0)
        {
            return;
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = UpsertTraceSql;

        var names = new[]
        {
            "$trace", "$rootSpan", "$rootService", "$rootOperation", "$start", "$end",
            "$spanCount", "$errorCount", "$hasError", "$incomplete", "$updated",
        };

        var parameters = new SqliteParameter[names.Length];

        for (var i = 0; i < names.Length; i++)
        {
            parameters[i] = command.CreateParameter();
            parameters[i].ParameterName = names[i];
            command.Parameters.Add(parameters[i]);
        }

        var now = NowMicros();

        foreach (var aggregate in aggregates)
        {
            parameters[0].Value = aggregate.TraceId;
            parameters[1].Value = (object?)aggregate.RootSpanId ?? DBNull.Value;
            parameters[2].Value = (object?)aggregate.RootService ?? DBNull.Value;
            parameters[3].Value = (object?)aggregate.RootOperation ?? DBNull.Value;
            parameters[4].Value = ToMicros(aggregate.StartTime);
            parameters[5].Value = ToMicros(aggregate.EndTime);
            parameters[6].Value = aggregate.SpanCount;
            parameters[7].Value = aggregate.ErrorCount;
            parameters[8].Value = aggregate.HasError ? 1 : 0;
            parameters[9].Value = aggregate.IsIncomplete ? 1 : 0;
            parameters[10].Value = now;
            command.ExecuteNonQuery();
        }
    }

    private static SqliteParameter[] AddParameters(SqliteCommand command, int count)
    {
        var parameters = new SqliteParameter[count];

        for (var i = 0; i < count; i++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "$p" + i.ToString(CultureInfo.InvariantCulture);
            parameters[i] = parameter;
            command.Parameters.Add(parameter);
        }

        return parameters;
    }

    private static void BindLog(SqliteParameter[] parameters, LogEntry entry)
    {
        parameters[0].Value = entry.LogId.ToString("D");
        parameters[1].Value = ToMicros(entry.Timestamp);
        parameters[2].Value = ToMicros(entry.ObservedAt) ?? (object)DBNull.Value;
        parameters[3].Value = entry.ServiceName;
        parameters[4].Value = (object?)entry.Environment ?? DBNull.Value;
        parameters[5].Value = (object?)entry.HostName ?? DBNull.Value;
        parameters[6].Value = (object?)entry.LoggerName ?? DBNull.Value;
        parameters[7].Value = entry.Level.ToWireValue();
        parameters[8].Value = (object?)entry.Message ?? DBNull.Value;
        parameters[9].Value = (object?)entry.Exception ?? DBNull.Value;
        parameters[10].Value = (object?)entry.TraceId ?? DBNull.Value;
        parameters[11].Value = (object?)entry.SpanId ?? DBNull.Value;
        parameters[12].Value = (object?)SerializeAttributes(entry.Attributes) ?? DBNull.Value;
        parameters[13].Value = (object?)SerializeAttributes(entry.Resource) ?? DBNull.Value;
    }

    private static void BindSpan(SqliteParameter[] parameters, SpanEntry entry)
    {
        parameters[0].Value = entry.TraceId;
        parameters[1].Value = entry.SpanId;
        parameters[2].Value = (object?)entry.ParentSpanId ?? DBNull.Value;
        parameters[3].Value = entry.ServiceName;
        parameters[4].Value = (object?)entry.Environment ?? DBNull.Value;
        parameters[5].Value = entry.OperationName;
        parameters[6].Value = entry.Kind.ToWireValue();
        parameters[7].Value = ToMicros(entry.StartTime);
        parameters[8].Value = ToMicros(entry.EndTime);
        parameters[9].Value = entry.DurationUs;
        parameters[10].Value = entry.Status.ToWireValue();
        parameters[11].Value = (object?)entry.StatusMessage ?? DBNull.Value;
        parameters[12].Value = (object?)entry.ScopeName ?? DBNull.Value;
        parameters[13].Value = (object?)SerializeAttributes(entry.Attributes) ?? DBNull.Value;
        parameters[14].Value = (object?)entry.Events ?? DBNull.Value;
        parameters[15].Value = (object?)SerializeAttributes(entry.Resource) ?? DBNull.Value;
    }

    private static string? SerializeAttributes(IReadOnlyDictionary<string, string>? map) =>
        map is null || map.Count == 0 ? null : AttributeBuilder.Serialize(map);

    private static IEnumerable<(DateOnly Key, List<T> Value)> GroupByDay<T>(
        IReadOnlyList<T> batch,
        Func<T, DateOnly> dayOf)
    {
        var groups = new Dictionary<DateOnly, List<T>>();

        foreach (var entry in batch)
        {
            var day = dayOf(entry);

            if (!groups.TryGetValue(day, out var list))
            {
                list = [];
                groups.Add(day, list);
            }

            list.Add(entry);
        }

        foreach (var pair in groups)
        {
            yield return (pair.Key, pair.Value);
        }
    }

    private static IEnumerable<(DateOnly Key, List<LogEntry> Value)> GroupByDay(IReadOnlyList<LogEntry> batch) =>
        GroupByDay(batch, static entry => entry.Day);

    private static IEnumerable<(DateOnly Key, List<SpanEntry> Value)> GroupByDay(IReadOnlyList<SpanEntry> batch) =>
        GroupByDay(batch, static entry => entry.Day);

    private static long NowMicros() => ToMicros(DateTime.UtcNow);

    private static long ToMicros(DateTime value) =>
        (Partitions.ToUtc(value) - DateTime.UnixEpoch).Ticks / 10;

    private static long? ToMicros(DateTime? value) => value is null ? null : ToMicros(value.Value);
}
