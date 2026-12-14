using Microsoft.Data.Sqlite;

namespace TraceDuck.Storage.Meta;

/// <summary>
/// 元数据库（<c>meta/system.sqlite</c>）的连接打开方式。设计文档 §5.10。
/// <para>
/// SQLite 允许"一个写入者 + 多个读者"（WAL 模式），元数据库体量很小，
/// 写入与查询共用一个长连接并串行化访问。
/// </para>
/// </summary>
internal static class SqliteConnectionFactory
{
    /// <summary>页大小 16 KB（与遥测数据日文件相同的取值）。</summary>
    private const int PageSize = 16_384;

    /// <summary>页缓存 256 MB：默认 2 MB 会让区间扫描退化成随机 I/O（对比 spike 实测）。</summary>
    private const int CacheSizeKib = -262_144;

    /// <summary>
    /// 打开读写连接（文件不存在则创建）。
    /// <para>
    /// 新建文件时<b>第一件事</b>就是设页大小：<c>PRAGMA page_size</c> 只对尚未初始化的数据库生效，
    /// 而 <c>journal_mode=WAL</c> 本身就会写数据库头、把页大小定死。
    /// 顺序写反了会被静默忽略（实测过）。
    /// </para>
    /// </summary>
    public static SqliteConnection OpenReadWrite(string path)
    {
        var created = !File.Exists(path);
        var connection = Create(path, SqliteOpenMode.ReadWriteCreate);

        try
        {
            if (created)
            {
                Execute(connection, $"PRAGMA page_size={PageSize}");
            }

            ApplyPragmas(connection, readOnly: false);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 打开只读用途的连接；文件不存在时返回 <see langword="null"/>。
    /// <para>
    /// 用 <c>ReadWrite</c> 模式而不是 <c>ReadOnly</c> 打开，再用 <c>query_only=1</c> 兜住写操作：
    /// SQLite 的只读连接在 WAL 文件在场但 <c>-shm</c> 缺失时会直接打不开，
    /// 而数据目录本来就必须可写（启动时已校验），这样更稳。
    /// </para>
    /// </summary>
    public static SqliteConnection? TryOpenReadOnly(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var connection = Create(path, SqliteOpenMode.ReadWrite);
        ApplyPragmas(connection, readOnly: true);
        return connection;
    }

    private static SqliteConnection Create(string path, SqliteOpenMode mode)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            // 关闭连接池：按天分文件，池化只会让文件句柄难以回收
            Pooling = false,
            DefaultTimeout = 30,
        };

        var connection = new SqliteConnection(builder.ConnectionString);
        connection.Open();
        return connection;
    }

    private static void ApplyPragmas(SqliteConnection connection, bool readOnly)
    {
        // busy_timeout 让并发写在锁冲突时等待而不是立刻报 SQLITE_BUSY
        Execute(connection, "PRAGMA busy_timeout=5000");
        Execute(connection, $"PRAGMA cache_size={CacheSizeKib}");

        if (readOnly)
        {
            Execute(connection, "PRAGMA query_only=1");
            return;
        }

        // WAL 写进文件本身，之后只读连接也能正常读
        Execute(connection, "PRAGMA journal_mode=WAL");
        Execute(connection, "PRAGMA synchronous=NORMAL");
        Execute(connection, "PRAGMA temp_store=MEMORY");
    }

    internal static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
