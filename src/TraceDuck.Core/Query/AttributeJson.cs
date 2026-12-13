using System.Text.Json;

namespace TraceDuck.Core.Query;

/// <summary>
/// 属性 JSON 列的解析。设计文档 §4.7。
/// <para>
/// 存储里 <c>attributes</c>/<c>resource</c> 是一个"键 → 字符串值"的 JSON 对象
/// （值在写入时已字符串化），两个后端共用这套解析，保证返回给前端的形状一致。
/// </para>
/// </summary>
public static class AttributeJson
{
    private static readonly JsonDocumentOptions Options = new() { MaxDepth = 8 };

    /// <summary>解析成字典；空串、非法 JSON、根不是对象时返回 <see langword="null"/>。</summary>
    public static IReadOnlyDictionary<string, string>? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json, Options);

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var map = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var property in document.RootElement.EnumerateObject())
            {
                map[property.Name] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString() ?? string.Empty
                    : property.Value.GetRawText();
            }

            return map;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
