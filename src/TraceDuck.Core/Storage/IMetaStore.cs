namespace TraceDuck.Core.Storage;

/// <summary>
/// 系统元数据存储：结构版本、设置、API Key、日文件注册表。设计文档 §5.2。
/// <para>
/// 接口不含任何引擎概念：DuckDB 用 <c>meta/system.duckdb</c> 实现，
/// SQLite 后端可以用自己的文件实现，接入层（鉴权、管理接口）只依赖这里。
/// </para>
/// <para>
/// 实现必须是线程安全的：调用方（鉴权缓存、管理接口）可能并发调用。
/// </para>
/// </summary>
public interface IMetaStore
{
    /// <summary>元数据存储的结构版本（读取自注册表）。</summary>
    int SchemaVersion { get; }

    /// <summary>读取设置；不存在返回 <see langword="null"/>。</summary>
    string? GetSetting(string key);

    /// <summary>写入或覆盖设置。</summary>
    void SetSetting(string key, string value);

    /// <summary>读取整数设置；缺失或非法时返回 <paramref name="fallback"/>。</summary>
    int GetSettingInt(string key, int fallback);

    // ---------------- 日文件注册表 ----------------

    /// <summary>写入或覆盖日文件记录。</summary>
    void UpsertDayFile(DayFileRecord record);

    /// <summary>更新状态；记录不存在时返回 <see langword="false"/>。</summary>
    bool UpdateStatus(DateOnly day, DayFileStatus status, DateTime? closedAt = null);

    /// <summary>删除注册表记录。</summary>
    bool RemoveDayFile(DateOnly day);

    /// <summary>增量累加某天的日志/Span/Trace 计数；无对应记录时返回 <see langword="false"/>。</summary>
    bool AddCounts(DateOnly day, long logs, long spans, long traces);

    /// <summary>读取单条记录；不存在返回 <see langword="null"/>。</summary>
    DayFileRecord? GetDayFile(DateOnly day);

    /// <summary>列出全部日文件记录，按日期升序。</summary>
    IReadOnlyList<DayFileRecord> ListDayFiles();

    // ---------------- API Key ----------------

    /// <summary>新增或覆盖一个 API Key（只存哈希，不存明文）。</summary>
    void UpsertApiKey(ApiKeyRecord record);

    /// <summary>按前缀查找（前缀不唯一时返回多条，由调用方逐个比对哈希）。</summary>
    IReadOnlyList<ApiKeyRecord> FindApiKeysByPrefix(string prefix);

    /// <summary>列出全部 Key，按创建时间升序。</summary>
    IReadOnlyList<ApiKeyRecord> ListApiKeys();

    /// <summary>读取单个 Key；不存在返回 <see langword="null"/>。</summary>
    ApiKeyRecord? GetApiKey(string keyId);

    /// <summary>启用/禁用。</summary>
    bool SetApiKeyActive(string keyId, bool isActive);

    /// <summary>改名。</summary>
    bool RenameApiKey(string keyId, string name);

    /// <summary>删除。</summary>
    bool DeleteApiKey(string keyId);

    /// <summary>更新最近使用时间（调用方负责限频）。</summary>
    void TouchApiKey(string keyId, DateTime usedAt);
}
