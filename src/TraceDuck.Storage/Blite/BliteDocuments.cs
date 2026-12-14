using BLite.Core;
using BLite.Core.Collections;
using BLite.Core.Metadata;

namespace TraceDuck.Storage.Blite;

/// <summary>日志文档（对应 SQLite 后端的 <c>logs</c> 表）。设计文档 §5.10。</summary>
public class BliteLogDoc
{
    /// <summary>日志 ID，<c>Guid.ToString("D")</c>。</summary>
    public string Id { get; set; } = string.Empty;

    public long TsUs { get; set; }

    public long? ObservedUs { get; set; }

    public string ServiceName { get; set; } = string.Empty;

    public string? Environment { get; set; }

    public string? HostName { get; set; }

    public string? LoggerName { get; set; }

    public string Level { get; set; } = string.Empty;

    public string? Message { get; set; }

    public string? Exception { get; set; }

    public string? TraceId { get; set; }

    public string? SpanId { get; set; }

    /// <summary>属性 JSON 文本（值为字符串）。</summary>
    public string? Attributes { get; set; }

    /// <summary>资源属性 JSON 文本。</summary>
    public string? Resource { get; set; }
}

/// <summary>Span 文档（对应 SQLite 后端的 <c>spans</c> 表）。</summary>
public class BliteSpanDoc
{
    /// <summary>主键：<c>traceId:spanId</c>。</summary>
    public string Id { get; set; } = string.Empty;

    public string TraceId { get; set; } = string.Empty;

    public string SpanId { get; set; } = string.Empty;

    public string? ParentSpanId { get; set; }

    public string ServiceName { get; set; } = string.Empty;

    public string? Environment { get; set; }

    public string OperationName { get; set; } = string.Empty;

    public string? SpanKind { get; set; }

    public long StartUs { get; set; }

    public long EndUs { get; set; }

    public long DurationUs { get; set; }

    public string? StatusCode { get; set; }

    public string? StatusMessage { get; set; }

    public string? ScopeName { get; set; }

    public string? Attributes { get; set; }

    public string? Events { get; set; }

    public string? Resource { get; set; }
}

/// <summary>链路汇总文档（对应 SQLite 后端的 <c>traces</c> 表）。</summary>
public class BliteTraceDoc
{
    /// <summary>主键：<c>trace_id</c>。</summary>
    public string Id { get; set; } = string.Empty;

    public string? RootSpanId { get; set; }

    public string? RootService { get; set; }

    public string? RootOperation { get; set; }

    public long StartUs { get; set; }

    public long? EndUs { get; set; }

    public long DurationUs { get; set; }

    public long SpanCount { get; set; }

    public long ErrorCount { get; set; }

    public bool HasError { get; set; }

    public bool IsIncomplete { get; set; }

    public long UpdatedUs { get; set; }
}

/// <summary>
/// BLite 日文件的上下文：三个类型化集合与索引。
/// 每个日文件一个上下文（BLite 同一文件不能同时开两个上下文），由 <see cref="BliteDayStore"/> 缓存。
/// </summary>
public partial class BliteDayDbContext : DocumentDbContext
{
    public DocumentCollection<string, BliteLogDoc> Logs { get; set; } = null!;

    public DocumentCollection<string, BliteSpanDoc> Spans { get; set; } = null!;

    public DocumentCollection<string, BliteTraceDoc> Traces { get; set; } = null!;

    public BliteDayDbContext(string path)
        : base(path)
    {
        InitializeCollections();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BliteLogDoc>().HasIndex(x => x.TsUs, "idx_logs_ts");
        modelBuilder.Entity<BliteLogDoc>().HasIndex(x => x.TraceId, "idx_logs_trace");
        modelBuilder.Entity<BliteSpanDoc>().HasIndex(x => x.TraceId, "idx_spans_trace");
        modelBuilder.Entity<BliteSpanDoc>().HasIndex(x => x.StartUs, "idx_spans_start");
        modelBuilder.Entity<BliteTraceDoc>().HasIndex(x => x.StartUs, "idx_traces_start");
    }
}
