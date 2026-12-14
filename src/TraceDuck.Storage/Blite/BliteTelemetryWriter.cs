using System.Globalization;
using TraceDuck.Core.Ingest;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Time;

namespace TraceDuck.Storage.Blite;

/// <summary>
/// 把归一化条目写入 BLite 日文件：按天分文件、批量写文档、同步维护 traces 汇总。
/// 设计文档 §5.10、§7.4。
/// <para>
/// 与 SQLite 版同语义：写入串行化（<see cref="SemaphoreSlim"/>），
/// trace 汇总按 <c>TraceAggregator</c> 的结果与已有文档做合并（时间取并集、计数累加、
/// 根信息保留先到者、完整性取与）。
/// </para>
/// </summary>
public sealed class BliteTelemetryWriter : ITelemetrySink, IDisposable
{
    private readonly BliteDayStore _store;
    private readonly IMetaStore? _meta;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private bool _disposed;

    public BliteTelemetryWriter(BliteDayStore store, IMetaStore? meta = null)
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

            foreach (var group in GroupByDay(batch, static entry => entry.Day))
            {
                using var lease = await _store.OpenForWriteAsync(group.Key, cancellationToken).ConfigureAwait(false);

                var docs = new List<BliteLogDoc>(group.Value.Count);

                foreach (var entry in group.Value)
                {
                    docs.Add(ToLogDoc(entry));
                }

                await lease.Db.Logs.InsertBulkAsync(docs, cancellationToken).ConfigureAwait(false);
                _meta?.AddCounts(group.Key, docs.Count, 0, 0);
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

            foreach (var group in GroupByDay(batch, static entry => entry.Day))
            {
                using var lease = await _store.OpenForWriteAsync(group.Key, cancellationToken).ConfigureAwait(false);

                // 同一 trace 的 span_id 是唯一键；批内重复时保留最后一条，避免主键冲突
                var spanDocs = new Dictionary<string, BliteSpanDoc>(StringComparer.Ordinal);

                foreach (var entry in group.Value)
                {
                    var id = entry.TraceId + ":" + entry.SpanId;
                    spanDocs[id] = ToSpanDoc(id, entry);
                }

                await lease.Db.Spans.InsertBulkAsync(spanDocs.Values, cancellationToken).ConfigureAwait(false);

                var aggregates = TraceAggregator.Aggregate(group.Value.ToArray());
                await UpsertTracesAsync(lease.Db, aggregates, cancellationToken).ConfigureAwait(false);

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

    private static async Task UpsertTracesAsync(
        BliteDayDbContext db,
        IReadOnlyList<TraceAggregate> aggregates,
        CancellationToken cancellationToken)
    {
        if (aggregates.Count == 0)
        {
            return;
        }

        var now = NowMicros();

        foreach (var aggregate in aggregates)
        {
            var startUs = ToMicros(aggregate.StartTime);
            var endUs = ToMicros(aggregate.EndTime);
            var existing = await db.Traces.FindByIdAsync(aggregate.TraceId, cancellationToken).ConfigureAwait(false);

            BliteTraceDoc doc;

            if (existing is null)
            {
                doc = new BliteTraceDoc
                {
                    Id = aggregate.TraceId,
                    RootSpanId = aggregate.RootSpanId,
                    RootService = aggregate.RootService,
                    RootOperation = aggregate.RootOperation,
                    StartUs = startUs,
                    EndUs = endUs,
                    DurationUs = endUs - startUs,
                    SpanCount = aggregate.SpanCount,
                    ErrorCount = aggregate.ErrorCount,
                    HasError = aggregate.HasError,
                    IsIncomplete = aggregate.IsIncomplete,
                    UpdatedUs = now,
                };
            }
            else
            {
                // 与 SQLite 版 UPSERT 的合并语义保持一致
                var mergedStart = Math.Min(existing.StartUs, startUs);
                var mergedEnd = Math.Max(existing.EndUs ?? endUs, endUs);

                doc = new BliteTraceDoc
                {
                    Id = existing.Id,
                    RootSpanId = existing.RootSpanId ?? aggregate.RootSpanId,
                    RootService = existing.RootService ?? aggregate.RootService,
                    RootOperation = existing.RootOperation ?? aggregate.RootOperation,
                    StartUs = mergedStart,
                    EndUs = mergedEnd,
                    DurationUs = mergedEnd - mergedStart,
                    SpanCount = existing.SpanCount + aggregate.SpanCount,
                    ErrorCount = existing.ErrorCount + aggregate.ErrorCount,
                    HasError = existing.HasError || aggregate.HasError,
                    IsIncomplete = existing.IsIncomplete && aggregate.IsIncomplete,
                    UpdatedUs = now,
                };
            }

            await db.Traces.UpsertAsync(doc, cancellationToken).ConfigureAwait(false);
        }
    }

    private static BliteLogDoc ToLogDoc(LogEntry entry) => new()
    {
        Id = entry.LogId.ToString("D", CultureInfo.InvariantCulture),
        TsUs = ToMicros(entry.Timestamp),
        ObservedUs = entry.ObservedAt is null ? null : ToMicros(entry.ObservedAt.Value),
        ServiceName = entry.ServiceName,
        Environment = entry.Environment,
        HostName = entry.HostName,
        LoggerName = entry.LoggerName,
        Level = entry.Level.ToWireValue(),
        Message = entry.Message,
        Exception = entry.Exception,
        TraceId = entry.TraceId,
        SpanId = entry.SpanId,
        Attributes = SerializeAttributes(entry.Attributes),
        Resource = SerializeAttributes(entry.Resource),
    };

    private static BliteSpanDoc ToSpanDoc(string id, SpanEntry entry) => new()
    {
        Id = id,
        TraceId = entry.TraceId,
        SpanId = entry.SpanId,
        ParentSpanId = entry.ParentSpanId,
        ServiceName = entry.ServiceName,
        Environment = entry.Environment,
        OperationName = entry.OperationName,
        SpanKind = entry.Kind.ToWireValue(),
        StartUs = ToMicros(entry.StartTime),
        EndUs = ToMicros(entry.EndTime),
        DurationUs = entry.DurationUs,
        StatusCode = entry.Status.ToWireValue(),
        StatusMessage = entry.StatusMessage,
        ScopeName = entry.ScopeName,
        Attributes = SerializeAttributes(entry.Attributes),
        Events = entry.Events,
        Resource = SerializeAttributes(entry.Resource),
    };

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

    private static long NowMicros() => ToMicros(DateTime.UtcNow);

    private static long ToMicros(DateTime value) =>
        (Partitions.ToUtc(value) - DateTime.UnixEpoch).Ticks / 10;
}
