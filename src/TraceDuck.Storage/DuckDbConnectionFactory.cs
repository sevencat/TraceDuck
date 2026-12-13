using DuckDB.NET.Data;

namespace TraceDuck.Storage;

/// <summary>
/// DuckDB 连接创建。集中处理连接字符串，避免各处手写配置。
/// <para>
/// 关键约束（M0 实测，见设计文档 §5.5）：同一进程内对同一文件，配置由首次打开时决定，
/// 之后以不同 <see cref="DuckDBAccessMode"/> 打开不会报错，而是**静默复用**首个配置。
/// 因此模式只能来自 <see cref="DayFileHandle"/>，不要在别处直接 new 连接。
/// </para>
/// </summary>
internal static class DuckDbConnectionFactory
{
    /// <summary>创建并打开一个连接。</summary>
    /// <param name="path">数据库文件路径。</param>
    /// <param name="mode">访问模式。</param>
    /// <param name="configureSession">是否应用会话级设置（内存上限等）。只读连接跳过。</param>
    /// <param name="options">存储配置，可为空。</param>
    public static DuckDBConnection Open(
        string path,
        DuckDBAccessMode mode,
        StorageOptions? options,
        bool configureSession)
    {
        var builder = new DuckDBConnectionStringBuilder
        {
            DataSource = path,
            AccessMode = mode,
        };

        var connection = new DuckDBConnection(builder.ConnectionString);
        connection.Open();

        if (configureSession)
        {
            ApplySessionSettings(connection, options);
        }

        return connection;
    }

    private static void ApplySessionSettings(DuckDBConnection connection, StorageOptions? options)
    {
        if (options is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(options.DuckDbMemoryLimit))
        {
            Execute(connection, $"SET memory_limit = '{EscapeLiteral(options.DuckDbMemoryLimit)}'");
        }

        if (options.DuckDbThreads > 0)
        {
            Execute(connection, $"SET threads = {options.DuckDbThreads}");
        }
    }

    private static void Execute(DuckDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string EscapeLiteral(string value) => value.Replace("'", "''", StringComparison.Ordinal);
}
