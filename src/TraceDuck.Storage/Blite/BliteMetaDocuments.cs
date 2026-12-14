using BLite.Core;
using BLite.Core.Collections;
using BLite.Core.Metadata;

namespace TraceDuck.Storage.Blite;

/// <summary>元数据库结构版本文档（对应原 <c>schema_version</c> 行）。</summary>
public class BliteMetaSchemaDoc
{
    /// <summary>组件名，固定 <c>meta</c>。</summary>
    public string Id { get; set; } = string.Empty;

    public int Version { get; set; }

    public long UpdatedUs { get; set; }
}

/// <summary>应用设置文档（对应原 <c>app_settings</c> 行）。</summary>
public class BliteMetaSettingDoc
{
    /// <summary>设置键。</summary>
    public string Id { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;

    public long UpdatedUs { get; set; }
}

/// <summary>API Key 文档（对应原 <c>api_keys</c> 行，只存哈希不存明文）。</summary>
public class BliteMetaApiKeyDoc
{
    /// <summary>短 ID，如 <c>k_7f3a91c2d4e5</c>。</summary>
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string KeyPrefix { get; set; } = string.Empty;

    public string KeyHash { get; set; } = string.Empty;

    /// <summary>作用域（逗号分隔的存储形式）。</summary>
    public string Scopes { get; set; } = string.Empty;

    public long CreatedUs { get; set; }

    public long? LastUsedUs { get; set; }

    public bool IsActive { get; set; } = true;
}

/// <summary>日文件注册表文档（对应原 <c>day_files</c> 行）。</summary>
public class BliteMetaDayFileDoc
{
    /// <summary>UTC 日期字符串，<c>yyyy-MM-dd</c>。</summary>
    public string Id { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    /// <summary>状态（<c>active</c> / <c>closed</c> / …，见 <c>DayFileRecord.ToDbValue</c>）。</summary>
    public string Status { get; set; } = string.Empty;

    public int PartitionMinutes { get; set; }

    public int SchemaVersion { get; set; }

    public long LogCount { get; set; }

    public long SpanCount { get; set; }

    public long TraceCount { get; set; }

    public long? SizeBytes { get; set; }

    public long? MinUs { get; set; }

    public long? MaxUs { get; set; }

    public long? CreatedUs { get; set; }

    public long? ClosedUs { get; set; }
}

/// <summary>
/// 元数据库（<c>meta/system.blite</c>）的上下文：结构版本、设置、API Key、日文件注册表。
/// 元数据量很小，与遥测数据分文件存放；单实例缓存一个上下文，由 <see cref="BliteMetaStore"/> 串行化访问。
/// </summary>
public partial class BliteMetaDbContext : DocumentDbContext
{
    public DocumentCollection<string, BliteMetaSchemaDoc> SchemaVersions { get; set; } = null!;

    public DocumentCollection<string, BliteMetaSettingDoc> Settings { get; set; } = null!;

    public DocumentCollection<string, BliteMetaApiKeyDoc> ApiKeys { get; set; } = null!;

    public DocumentCollection<string, BliteMetaDayFileDoc> DayFiles { get; set; } = null!;

    public BliteMetaDbContext(string path)
        : base(path)
    {
        InitializeCollections();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BliteMetaApiKeyDoc>().HasIndex(x => x.KeyPrefix, "idx_api_keys_prefix");
    }
}
