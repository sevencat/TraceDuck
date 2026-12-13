using TraceDuck.Core.Security;

namespace TraceDuck.Core.Storage;

/// <summary>
/// API Key 的存储记录（不含明文）。设计文档 §5.2、§11.1。
/// </summary>
public sealed record ApiKeyRecord
{
    /// <summary>短 ID，如 <c>k_7f3a91c2d4e5</c>。</summary>
    public required string KeyId { get; init; }

    /// <summary>人类可读名称。</summary>
    public required string Name { get; init; }

    /// <summary>展示用前缀（含 `td_`）。</summary>
    public required string Prefix { get; init; }

    /// <summary>明文的 SHA-256（小写十六进制）。</summary>
    public required string Hash { get; init; }

    /// <summary>作用域。</summary>
    public required ApiKeyScope Scopes { get; init; }

    /// <summary>创建时间（UTC）。</summary>
    public DateTime CreatedAt { get; init; }

    /// <summary>最近使用时间（UTC）。</summary>
    public DateTime? LastUsedAt { get; init; }

    /// <summary>是否启用。</summary>
    public bool IsActive { get; init; } = true;
}
