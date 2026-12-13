namespace TraceDuck.Core.Security;

/// <summary>
/// API Key 的作用域。设计文档 §11.1。
/// </summary>
[Flags]
public enum ApiKeyScope
{
    /// <summary>无权限。</summary>
    None = 0,

    /// <summary>写遥测数据（`/v1/logs`、`/v1/traces`、`/api/ingest/logs`）。</summary>
    Ingest = 1,

    /// <summary>读查询 API。</summary>
    Query = 2,

    /// <summary>管理（设置、Key、存储、统计）。自动包含 <see cref="Ingest"/> 与 <see cref="Query"/>。</summary>
    Admin = 4 | Ingest | Query,
}

/// <summary>
/// 作用域与字符串列表的互转。设计文档 §11.1。
/// </summary>
public static class ApiKeyScopes
{
    /// <summary>解析一个作用域名（大小写不敏感）。未知值返回 <see cref="ApiKeyScope.None"/>。</summary>
    public static ApiKeyScope Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "ingest" => ApiKeyScope.Ingest,
        "query" => ApiKeyScope.Query,
        "admin" => ApiKeyScope.Admin,
        _ => ApiKeyScope.None,
    };

    /// <summary>把作用域名合并成标志位；`admin` 会自动包含 ingest/query。</summary>
    public static ApiKeyScope Combine(IEnumerable<string>? values)
    {
        if (values is null)
        {
            return ApiKeyScope.None;
        }

        var result = ApiKeyScope.None;

        foreach (var value in values)
        {
            result |= Parse(value);
        }

        return result;
    }

    /// <summary>转成用于存储/展示的名字列表（`admin` 单独返回，不展开）。</summary>
    public static IReadOnlyList<string> ToNames(ApiKeyScope scopes)
    {
        if (scopes == ApiKeyScope.None)
        {
            return [];
        }

        if (scopes.HasFlag(ApiKeyScope.Admin))
        {
            return ["admin"];
        }

        var names = new List<string>(2);

        if (scopes.HasFlag(ApiKeyScope.Ingest))
        {
            names.Add("ingest");
        }

        if (scopes.HasFlag(ApiKeyScope.Query))
        {
            names.Add("query");
        }

        return names;
    }

    /// <summary>逗号分隔形式（数据库 `scopes` 列）。</summary>
    public static string ToStoreValue(ApiKeyScope scopes) => string.Join(',', ToNames(scopes));

    /// <summary>从数据库列值还原。</summary>
    public static ApiKeyScope FromStoreValue(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? ApiKeyScope.None
            : Combine(value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
