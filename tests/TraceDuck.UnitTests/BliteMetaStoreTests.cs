using TraceDuck.Core.Security;
using TraceDuck.Core.Storage;
using TraceDuck.Storage.Blite;

namespace TraceDuck.UnitTests;

/// <summary>
/// BLite 版元数据库：设置、日文件注册表、API Key 的读写与持久化。设计文档 §5.2、§5.10。
/// </summary>
public sealed class BliteMetaStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "traceduck-blite-meta", Guid.NewGuid().ToString("N"));

    private readonly string _path;

    public BliteMetaStoreTests()
    {
        _path = Path.Combine(_root, "meta", BliteMetaStore.FileName);
    }

    [Fact]
    public void Settings_RoundTrip_AndPersistAcrossReopen()
    {
        using (var meta = new BliteMetaStore(_path))
        {
            Assert.Equal(BliteMetaStore.CurrentSchemaVersion, meta.SchemaVersion);
            Assert.Null(meta.GetSetting("missing"));
            Assert.Equal(7, meta.GetSettingInt("missing", 7));

            meta.SetSetting("retention_days", "9");
            meta.SetSetting("retention_days", "14");
            meta.SetSetting("note", "hello");

            Assert.Equal("14", meta.GetSetting("retention_days"));
            Assert.Equal(14, meta.GetSettingInt("retention_days", 7));
            Assert.Equal("hello", meta.GetSetting("note"));
        }

        using (var meta = new BliteMetaStore(_path))
        {
            Assert.Equal("14", meta.GetSetting("retention_days"));
            Assert.Equal("hello", meta.GetSetting("note"));
        }
    }

    [Fact]
    public void DayFiles_UpsertUpdateCountsAndRemove()
    {
        var day = new DateOnly(2026, 12, 14);

        using var meta = new BliteMetaStore(_path);

        Assert.Null(meta.GetDayFile(day));
        Assert.False(meta.UpdateStatus(day, DayFileStatus.Closed));
        Assert.False(meta.AddCounts(day, 1, 2, 3));
        Assert.False(meta.RemoveDayFile(day));

        meta.UpsertDayFile(new DayFileRecord
        {
            Day = day,
            FileName = "data_20261214.blite",
            Status = DayFileStatus.Active,
            PartitionMinutes = 0,
            SchemaVersion = 1,
            CreatedAt = new DateTime(2026, 12, 14, 1, 2, 3, DateTimeKind.Utc),
        });

        Assert.True(meta.AddCounts(day, 5, 2, 1));
        Assert.True(meta.AddCounts(day, 1, 0, 0));
        Assert.False(meta.AddCounts(day, 0, 0, 0));

        var record = meta.GetDayFile(day);
        Assert.NotNull(record);
        Assert.Equal("data_20261214.blite", record!.FileName);
        Assert.Equal(DayFileStatus.Active, record.Status);
        Assert.Equal(6, record.LogCount);
        Assert.Equal(2, record.SpanCount);
        Assert.Equal(1, record.TraceCount);

        Assert.True(meta.UpdateStatus(day, DayFileStatus.Closed, new DateTime(2026, 12, 14, 2, 0, 0, DateTimeKind.Utc)));

        var closed = meta.GetDayFile(day);
        Assert.NotNull(closed);
        Assert.Equal(DayFileStatus.Closed, closed!.Status);
        Assert.Equal(new DateTime(2026, 12, 14, 2, 0, 0, DateTimeKind.Utc), closed.ClosedAt);

        // 另一天也要按日期升序列出
        var other = day.AddDays(-1);
        meta.UpsertDayFile(new DayFileRecord { Day = other, FileName = "data_20261213.blite", CreatedAt = DateTime.UtcNow });

        Assert.Equal([other, day], meta.ListDayFiles().Select(static r => r.Day));

        Assert.True(meta.RemoveDayFile(day));
        Assert.Null(meta.GetDayFile(day));
        Assert.Single(meta.ListDayFiles());
    }

    [Fact]
    public void ApiKeys_CrudAndLookupByPrefix()
    {
        var generated = ApiKeyFormat.Generate();
        var createdAt = new DateTime(2026, 12, 14, 3, 0, 0, DateTimeKind.Utc);

        using (var meta = new BliteMetaStore(_path))
        {
            meta.UpsertApiKey(new ApiKeyRecord
            {
                KeyId = "k_test",
                Name = "first",
                Prefix = generated.Prefix,
                Hash = generated.Hash,
                Scopes = ApiKeyScope.Ingest | ApiKeyScope.Query,
                CreatedAt = createdAt,
            });

            var found = meta.FindApiKeysByPrefix(generated.Prefix);
            Assert.Single(found);
            Assert.Equal("k_test", found[0].KeyId);
            Assert.True(found[0].Scopes.HasFlag(ApiKeyScope.Ingest));
            Assert.True(found[0].Scopes.HasFlag(ApiKeyScope.Query));
            Assert.True(found[0].IsActive);
            Assert.Equal(createdAt, found[0].CreatedAt);
            Assert.Empty(meta.FindApiKeysByPrefix("td_other"));

            Assert.True(meta.RenameApiKey("k_test", "renamed"));
            Assert.True(meta.SetApiKeyActive("k_test", false));

            var usedAt = new DateTime(2026, 12, 14, 4, 0, 0, DateTimeKind.Utc);
            meta.TouchApiKey("k_test", usedAt);

            var updated = meta.GetApiKey("k_test");
            Assert.NotNull(updated);
            Assert.Equal("renamed", updated!.Name);
            Assert.False(updated.IsActive);
            Assert.Equal(usedAt, updated.LastUsedAt);
            // 更新不应改动原始创建时间
            Assert.Equal(createdAt, updated.CreatedAt);

            Assert.False(meta.RenameApiKey("k_missing", "x"));
            Assert.False(meta.SetApiKeyActive("k_missing", true));
            Assert.Null(meta.GetApiKey("k_missing"));
        }

        // 重新打开后仍可查到
        using (var meta = new BliteMetaStore(_path))
        {
            Assert.Equal("renamed", meta.GetApiKey("k_test")!.Name);
            Assert.True(meta.DeleteApiKey("k_test"));
            Assert.False(meta.DeleteApiKey("k_test"));
            Assert.Empty(meta.ListApiKeys());
        }

        // 修改创建时间再次 upsert：保留首次创建时间（与旧 SQL UPSERT 一致）
        using (var meta = new BliteMetaStore(_path))
        {
            meta.UpsertApiKey(new ApiKeyRecord
            {
                KeyId = "k_keep",
                Name = "v1",
                Prefix = generated.Prefix,
                Hash = generated.Hash,
                Scopes = ApiKeyScope.Ingest,
                CreatedAt = createdAt,
            });

            meta.UpsertApiKey(new ApiKeyRecord
            {
                KeyId = "k_keep",
                Name = "v2",
                Prefix = generated.Prefix,
                Hash = generated.Hash,
                Scopes = ApiKeyScope.Query,
                CreatedAt = createdAt.AddHours(5),
            });

            var record = meta.GetApiKey("k_keep");
            Assert.Equal("v2", record!.Name);
            Assert.Equal(createdAt, record.CreatedAt);
            Assert.Equal(ApiKeyScope.Query, record.Scopes);
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响结论
        }
    }
}
