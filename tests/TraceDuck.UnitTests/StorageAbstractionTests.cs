using Microsoft.AspNetCore.Http;
using TraceDuck.Core.Security;
using TraceDuck.Core.Storage;
using TraceDuck.Server.Auth;

namespace TraceDuck.UnitTests;

/// <summary>
/// 存储抽象的可替换性。设计文档 §5.10。
/// <para>
/// 用一份纯内存的 <see cref="IMetaStore"/> 驱动鉴权，证明接入层不再依赖 DuckDB 的具体实现：
/// 将来换 SQLite 后端时，只要实现同样的接口就能直接接上。
/// </para>
/// </summary>
public sealed class StorageAbstractionTests
{
    [Fact]
    public void ApiKeyAuthenticator_WorksAgainstInMemoryMetaStore()
    {
        var store = new InMemoryMetaStore();
        var generated = ApiKeyFormat.Generate();

        store.UpsertApiKey(new ApiKeyRecord
        {
            KeyId = "k_memory",
            Name = "memory",
            Prefix = generated.Prefix,
            Hash = generated.Hash,
            Scopes = ApiKeyScope.Query,
            CreatedAt = DateTime.UtcNow,
        });

        var authenticator = new ApiKeyAuthenticator(store);
        var result = authenticator.Authenticate(generated.Plaintext);

        Assert.True(result.IsAuthenticated);
        Assert.Equal("k_memory", result.KeyId);
        Assert.True(result.HasScope(ApiKeyScope.Query));
        // 命中后应回写 last_used_at
        Assert.NotNull(store.GetApiKey("k_memory")!.LastUsedAt);
    }

    [Fact]
    public void ApiKeyAuthenticator_RejectsKeyFromAnyMetaStoreAfterInvalidation()
    {
        var store = new InMemoryMetaStore();
        var generated = ApiKeyFormat.Generate();

        store.UpsertApiKey(new ApiKeyRecord
        {
            KeyId = "k_disable",
            Name = "disable",
            Prefix = generated.Prefix,
            Hash = generated.Hash,
            Scopes = ApiKeyScope.Ingest,
            CreatedAt = DateTime.UtcNow,
        });

        var authenticator = new ApiKeyAuthenticator(store);

        Assert.True(authenticator.Authenticate(generated.Plaintext).IsAuthenticated);

        // 禁用后必须让前缀缓存失效才生效（生产环境由管理接口调用）
        store.SetApiKeyActive("k_disable", false);
        authenticator.InvalidateCache();

        Assert.False(authenticator.Authenticate(generated.Plaintext).IsAuthenticated);
    }

    [Fact]
    public async Task StorageCatalog_ListsAndDeletesDays()
    {
        // 目录接口只要求"按天"语义，不需要连接或分区概念
        var catalog = new InMemoryCatalog();

        Assert.True(await catalog.TryDeleteAsync(new DateOnly(2026, 12, 13)));
        Assert.Equal([new DateOnly(2026, 12, 12)], catalog.ListDays());
    }

    /// <summary>纯内存实现，仅覆盖鉴权与目录接口所需的成员。</summary>
    private sealed class InMemoryMetaStore : IMetaStore
    {
        private readonly Dictionary<string, ApiKeyRecord> _keys = new(StringComparer.Ordinal);

        public int SchemaVersion => 1;

        public string? GetSetting(string key) => null;

        public void SetSetting(string key, string value) { }

        public int GetSettingInt(string key, int fallback) => fallback;

        public void UpsertDayFile(DayFileRecord record) { }

        public bool UpdateStatus(DateOnly day, DayFileStatus status, DateTime? closedAt = null) => false;

        public bool RemoveDayFile(DateOnly day) => false;

        public bool AddCounts(DateOnly day, long logs, long spans, long traces) => false;

        public DayFileRecord? GetDayFile(DateOnly day) => null;

        public IReadOnlyList<DayFileRecord> ListDayFiles() => [];

        public void UpsertApiKey(ApiKeyRecord record) => _keys[record.KeyId] = record;

        public IReadOnlyList<ApiKeyRecord> FindApiKeysByPrefix(string prefix) =>
            _keys.Values.Where(record => record.Prefix == prefix).ToArray();

        public IReadOnlyList<ApiKeyRecord> ListApiKeys() => _keys.Values.ToArray();

        public ApiKeyRecord? GetApiKey(string keyId) => _keys.GetValueOrDefault(keyId);

        public bool SetApiKeyActive(string keyId, bool isActive)
        {
            if (!_keys.TryGetValue(keyId, out var record))
            {
                return false;
            }

            _keys[keyId] = record with { IsActive = isActive };
            return true;
        }

        public bool RenameApiKey(string keyId, string name)
        {
            if (!_keys.TryGetValue(keyId, out var record))
            {
                return false;
            }

            _keys[keyId] = record with { Name = name };
            return true;
        }

        public bool DeleteApiKey(string keyId) => _keys.Remove(keyId);

        public void TouchApiKey(string keyId, DateTime usedAt)
        {
            if (_keys.TryGetValue(keyId, out var record))
            {
                _keys[keyId] = record with { LastUsedAt = usedAt };
            }
        }
    }

    private sealed class InMemoryCatalog : IStorageCatalog
    {
        private readonly List<DateOnly> _days = [new(2026, 12, 12), new(2026, 12, 13)];

        public IReadOnlyList<DateOnly> ListDays() => _days;

        public Task<bool> TryCloseAsync(DateOnly day, CancellationToken cancellationToken = default) =>
            Task.FromResult(_days.Contains(day));

        public Task<bool> TryDeleteAsync(DateOnly day, CancellationToken cancellationToken = default) =>
            Task.FromResult(_days.Remove(day));
    }
}
