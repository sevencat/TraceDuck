using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TraceDuck.Core.Telemetry;

namespace TraceDuck.Ingest.Pipeline;

/// <summary>spool 重放结果。</summary>
/// <param name="Replayed">成功重放的文件数。</param>
/// <param name="Failed">失败的文件数。</param>
/// <param name="Errors">失败原因（最多 20 条）。</param>
public sealed record SpoolReplayResult(int Replayed, int Failed, IReadOnlyList<string> Errors)
{
    /// <summary>是否全部成功。</summary>
    public bool IsFullSuccess => Failed == 0;
}

/// <summary>
/// 写入失败批次的 NDJSON 暂存与重放。设计文档 §7.5。
/// <para>
/// 每个文件一个批次，文件名为 <c>{signal}_{utc 时间}_{序号}.ndjson</c>；重放成功后删除。
/// 总占用超过上限时删除最旧的文件并计数。
/// </para>
/// </summary>
public sealed class SpoolStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        // spool 文件用 camelCase 写，读回时要匹配 PascalCase 属性
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _directory;
    private readonly long _maxBytes;
    private readonly object _gate = new();
    private long _sequence;

    public SpoolStore(string directory, long maxBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        _directory = directory;
        _maxBytes = maxBytes;
    }

    /// <summary>spool 目录。</summary>
    public string Directory => _directory;

    /// <summary>当前 spool 占用（字节）。</summary>
    public long CurrentBytes
    {
        get
        {
            if (!System.IO.Directory.Exists(_directory))
            {
                return 0;
            }

            long total = 0;

            foreach (var file in System.IO.Directory.EnumerateFiles(_directory, "*.ndjson"))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (IOException)
                {
                    // 文件刚被删除
                }
            }

            return total;
        }
    }

    /// <summary>把一批日志写入 spool 文件。</summary>
    /// <returns>文件路径。</returns>
    public string SaveLogs(IReadOnlyList<LogEntry> batch) =>
        Save("logs", batch, static (writer, entry) => WriteLog(writer, entry));

    /// <summary>把一批 Span 写入 spool 文件。</summary>
    /// <returns>文件路径。</returns>
    public string SaveSpans(IReadOnlyList<SpanEntry> batch) =>
        Save("spans", batch, static (writer, entry) => WriteSpan(writer, entry));

    /// <summary>
    /// 重放全部 spool 文件。
    /// </summary>
    /// <param name="writeLogs">写入一批日志。</param>
    /// <param name="writeSpans">写入一批 Span。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>重放结果（成功数、失败数与失败原因）。</returns>
    public async Task<SpoolReplayResult> ReplayAsync(
        Func<IReadOnlyList<LogEntry>, CancellationToken, Task> writeLogs,
        Func<IReadOnlyList<SpanEntry>, CancellationToken, Task> writeSpans,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writeLogs);
        ArgumentNullException.ThrowIfNull(writeSpans);

        if (!System.IO.Directory.Exists(_directory))
        {
            return new SpoolReplayResult(0, 0, []);
        }

        var replayed = 0;
        var failed = 0;
        var errors = new List<string>();

        foreach (var file in System.IO.Directory.EnumerateFiles(_directory, "*.ndjson").OrderBy(static f => f, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var lines = await File.ReadAllLinesAsync(file, cancellationToken).ConfigureAwait(false);
                var name = Path.GetFileName(file);

                if (name.StartsWith("logs_", StringComparison.Ordinal))
                {
                    var batch = Deserialize<LogEntry>(lines);
                    await writeLogs(batch, cancellationToken).ConfigureAwait(false);
                }
                else if (name.StartsWith("spans_", StringComparison.Ordinal))
                {
                    var batch = Deserialize<SpanEntry>(lines);
                    await writeSpans(batch, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // 未知前缀：不动它，等人工处理
                    failed++;
                    errors.Add($"{name}: unknown spool file prefix");
                    continue;
                }

                File.Delete(file);
                replayed++;
            }
            catch (Exception ex) when (ex is IOException or JsonException or NotSupportedException)
            {
                failed++;
                errors.Add($"{Path.GetFileName(file)}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return new SpoolReplayResult(replayed, failed, errors);
    }

    /// <summary>删除超过大小上限的最旧文件。</summary>
    /// <returns>删除的文件数。</returns>
    public int TrimToLimit()
    {
        if (_maxBytes <= 0 || !System.IO.Directory.Exists(_directory))
        {
            return 0;
        }

        var files = new List<FileInfo>();

        foreach (var path in System.IO.Directory.EnumerateFiles(_directory, "*.ndjson"))
        {
            try
            {
                files.Add(new FileInfo(path));
            }
            catch (IOException)
            {
                // 已被删除
            }
        }

        files.Sort(static (left, right) => left.CreationTimeUtc.CompareTo(right.CreationTimeUtc));

        var total = files.Sum(static f => f.Length);
        var deleted = 0;

        foreach (var file in files)
        {
            if (total <= _maxBytes)
            {
                break;
            }

            try
            {
                var length = file.Length;
                file.Delete();
                total -= length;
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 跳过被占用的文件
            }
        }

        return deleted;
    }

    private string Save<T>(
        string signal,
        IReadOnlyList<T> batch,
        Action<Utf8JsonWriter, T> writeItem)
    {
        System.IO.Directory.CreateDirectory(_directory);

        var now = DateTime.UtcNow;
        var sequence = Interlocked.Increment(ref _sequence);
        var name = string.Create(
            CultureInfo.InvariantCulture,
            $"{signal}_{now:yyyyMMddTHHmmssfff}_{sequence:D5}.ndjson");

        var path = Path.Combine(_directory, name);
        var temp = path + ".tmp";

        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
            {
                foreach (var item in batch)
                {
                    writer.WriteStartObject();
                    writeItem(writer, item);
                    writer.WriteEndObject();
                    writer.Flush();
                    stream.WriteByte((byte)'\n');
                }
            }
        }

        File.Move(temp, path, overwrite: true);

        TrimToLimit();
        return path;
    }

    private static List<T> Deserialize<T>(string[] lines)
    {
        var items = new List<T>(lines.Length);

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var item = JsonSerializer.Deserialize<T>(line, JsonOptions);
            if (item is not null)
            {
                items.Add(item);
            }
        }

        return items;
    }

    private static void WriteLog(Utf8JsonWriter writer, LogEntry entry)
    {
        writer.WriteString("logId", entry.LogId);
        writer.WriteString("timestamp", entry.Timestamp.ToString("O", CultureInfo.InvariantCulture));

        if (entry.ObservedAt is not null)
        {
            writer.WriteString("observedAt", entry.ObservedAt.Value.ToString("O", CultureInfo.InvariantCulture));
        }

        writer.WriteString("serviceName", entry.ServiceName);

        if (entry.Environment is not null)
        {
            writer.WriteString("environment", entry.Environment);
        }

        if (entry.HostName is not null)
        {
            writer.WriteString("hostName", entry.HostName);
        }

        if (entry.LoggerName is not null)
        {
            writer.WriteString("loggerName", entry.LoggerName);
        }

        writer.WriteString("level", entry.Level.ToWireValue());

        if (entry.Message is not null)
        {
            writer.WriteString("message", entry.Message);
        }

        if (entry.Exception is not null)
        {
            writer.WriteString("exception", entry.Exception);
        }

        if (entry.TraceId is not null)
        {
            writer.WriteString("traceId", entry.TraceId);
        }

        if (entry.SpanId is not null)
        {
            writer.WriteString("spanId", entry.SpanId);
        }

        WriteMap(writer, "attributes", entry.Attributes);
        WriteMap(writer, "resource", entry.Resource);
    }

    private static void WriteSpan(Utf8JsonWriter writer, SpanEntry span)
    {
        writer.WriteString("traceId", span.TraceId);
        writer.WriteString("spanId", span.SpanId);

        if (span.ParentSpanId is not null)
        {
            writer.WriteString("parentSpanId", span.ParentSpanId);
        }

        writer.WriteString("serviceName", span.ServiceName);

        if (span.Environment is not null)
        {
            writer.WriteString("environment", span.Environment);
        }

        writer.WriteString("operationName", span.OperationName);
        writer.WriteString("kind", span.Kind.ToWireValue());
        writer.WriteString("startTime", span.StartTime.ToString("O", CultureInfo.InvariantCulture));
        writer.WriteString("endTime", span.EndTime.ToString("O", CultureInfo.InvariantCulture));
        writer.WriteNumber("durationUs", span.DurationUs);
        writer.WriteString("status", span.Status.ToWireValue());

        if (span.StatusMessage is not null)
        {
            writer.WriteString("statusMessage", span.StatusMessage);
        }

        if (span.ScopeName is not null)
        {
            writer.WriteString("scopeName", span.ScopeName);
        }

        if (span.Events is not null)
        {
            writer.WriteString("events", span.Events);
        }

        WriteMap(writer, "attributes", span.Attributes);
        WriteMap(writer, "resource", span.Resource);
    }

    private static void WriteMap(Utf8JsonWriter writer, string name, IReadOnlyDictionary<string, string>? map)
    {
        if (map is null || map.Count == 0)
        {
            return;
        }

        writer.WriteStartObject(name);

        foreach (var pair in map)
        {
            writer.WriteString(pair.Key, pair.Value);
        }

        writer.WriteEndObject();
    }
}
