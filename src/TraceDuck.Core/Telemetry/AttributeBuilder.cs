using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TraceDuck.Core.Telemetry;

/// <summary>
/// 属性集合的收集与清洗。设计文档 §4.3、§6.5。
/// <para>
/// 所有值统一转成字符串；键去空白与不可打印字符并限长；单值限长；整体序列化体积有上限。
/// </para>
/// </summary>
public sealed class AttributeBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private readonly TelemetryLimits _limits;
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private int _estimatedBytes;
    private int _truncatedValues;
    private int _truncatedKeys;
    private int _droppedBySize;

    public AttributeBuilder(TelemetryLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        _limits = limits;
    }

    /// <summary>已收集的属性数量。</summary>
    public int Count => _values.Count;

    /// <summary>因超限被截断或丢弃的属性数量（含键、值、总体积）。</summary>
    public int TruncatedCount => _truncatedValues + _truncatedKeys + _droppedBySize;

    /// <summary>
    /// 加入一个属性。键为空或清洗后为空时忽略。
    /// </summary>
    public void Add(string? key, string? value)
    {
        var cleanKey = SanitizeKey(key);
        if (cleanKey is null)
        {
            return;
        }

        var cleanValue = Truncate(value ?? string.Empty, _limits.MaxAttributeValueChars, ref _truncatedValues);

        var estimated = cleanKey.Length + cleanValue.Length + 6;
        if (_estimatedBytes + estimated > _limits.MaxAttributesBytes)
        {
            _droppedBySize++;
            return;
        }

        _estimatedBytes += estimated;

        // 同名键后写覆盖前写，OTLP 属性列表按顺序生效
        _values[cleanKey] = cleanValue;
    }

    /// <summary>
    /// 产出只读字典；没有属性时返回 <see langword="null"/>（数据库写 NULL，不写空对象）。
    /// </summary>
    public Dictionary<string, string>? Build() => _values.Count == 0 ? null : _values;

    private string? SanitizeKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        var trimmed = key.Trim();
        var builder = new StringBuilder(Math.Min(trimmed.Length, _limits.MaxAttributeKeyChars));

        foreach (var c in trimmed)
        {
            if (builder.Length >= _limits.MaxAttributeKeyChars)
            {
                _truncatedKeys++;
                break;
            }

            // 去掉控制字符，保留其余字符（中文、点号、冒号等都可能出现在真实属性里）
            if (!char.IsControl(c))
            {
                builder.Append(c);
            }
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    private static string Truncate(string value, int maxChars, ref int truncated)
    {
        if (value.Length <= maxChars)
        {
            return value;
        }

        truncated++;
        return value[..maxChars];
    }

    /// <summary>把属性字典序列化为 JSON 文本（紧凑、不转义中文）。</summary>
    public static string Serialize(IReadOnlyDictionary<string, string>? attributes)
    {
        if (attributes is null || attributes.Count == 0)
        {
            return "null";
        }

        return JsonSerializer.Serialize(attributes, JsonOptions);
    }
}
