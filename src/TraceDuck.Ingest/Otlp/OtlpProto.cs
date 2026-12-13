using System.Globalization;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using TraceDuck.Core.Telemetry;

namespace TraceDuck.Ingest.Otlp;

/// <summary>
/// OTLP 资源三要素（service / environment / host）与其余资源属性。
/// </summary>
internal sealed record ResourceInfo(
    string? ServiceName,
    string? Environment,
    string? HostName,
    Dictionary<string, string>? Rest)
{
    /// <summary>缺失 service.name 时的占位值（设计文档 §6.2）。</summary>
    public const string UnknownService = "unknown_service";

    public static ResourceInfo Empty { get; } = new(null, null, null, null);

    public string EffectiveServiceName => ServiceName ?? UnknownService;
}

/// <summary>
/// OTLP Protobuf 的通用解码：AnyValue、KeyValue、Resource、InstrumentationScope。
/// <para>
/// 设计文档 §4.7 记录：<c>OpenTelemetry.Proto</c> 这个包里并不提供生成的 C# 类型，
/// 因此这里直接用 <see cref="CodedInputStream"/> 按官方 .proto 的字段号解码，只取需要的字段，
/// 其余字段跳过。字段号来自 opentelemetry-proto（common.proto / resource.proto / trace.proto / logs.proto）。
/// </para>
/// </summary>
internal static class OtlpProto
{
    /// <summary>
    /// 打开一个长度分隔的子消息流。
    /// <para>
    /// Google.Protobuf 的 <c>CodedInputStream.PushLimit</c> 是 internal，无法使用；
    /// 这里按长度直接取出子消息字节，再用新的流解析。代价是每条记录一次拷贝，换来实现简单可靠。
    /// </para>
    /// </summary>
    public static CodedInputStream OpenSubMessage(CodedInputStream input)
    {
        // ReadBytes() 会读长度前缀并校验剩余字节，因此不能再先调用 ReadLength()。
        var bytes = input.ReadBytes();

        if (bytes.Length > MaxSubMessageBytes)
        {
            throw new ArgumentException($"子消息过长：{bytes.Length} 字节", nameof(input));
        }

        return new CodedInputStream(bytes.ToByteArray());
    }

    /// <summary>单个子消息的长度上限（16 MB），防御畸形载荷。</summary>
    private const int MaxSubMessageBytes = 16 * 1024 * 1024;

    /// <summary>AnyValue 转成字符串；无法识别的类型返回 <see langword="null"/>。</summary>
    public static string? ReadAnyValueAsString(CodedInputStream input)
    {
        string? result = null;

        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 10: // field 1: string_value
                    result = input.ReadString();
                    break;
                case 16: // field 2: bool_value
                    result = input.ReadBool() ? "true" : "false";
                    break;
                case 24: // field 3: int_value
                    result = input.ReadInt64().ToString(CultureInfo.InvariantCulture);
                    break;
                case 33: // field 4: double_value
                    result = input.ReadDouble().ToString("R", CultureInfo.InvariantCulture);
                    break;
                case 42: // field 5: array_value
                    result = ReadArrayValue(input);
                    break;
                case 50: // field 6: kvlist_value
                    result = ReadKeyValueList(input);
                    break;
                case 58: // field 7: bytes_value
                    result = Convert.ToBase64String(input.ReadBytes().ToByteArray());
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }

        return result;
    }

    private static string ReadArrayValue(CodedInputStream input)
    {
        var values = new List<string?>();

        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (tag == 10) // field 1: repeated AnyValue
            {
                values.Add(ReadAnyValueAsString(OpenSubMessage(input)));
            }
            else
            {
                input.SkipLastField();
            }
        }

        return JsonSerializer.Serialize(values);
    }

    private static string ReadKeyValueList(CodedInputStream input)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (tag == 10) // field 1: repeated KeyValue
            {
                var (key, value) = ReadKeyValue(OpenSubMessage(input));
                if (!string.IsNullOrWhiteSpace(key))
                {
                    values[key] = value ?? string.Empty;
                }
            }
            else
            {
                input.SkipLastField();
            }
        }

        return JsonSerializer.Serialize(values);
    }

    /// <summary>读取一个 KeyValue 消息体（不含外层 tag/长度）。</summary>
    public static (string Key, string? Value) ReadKeyValue(CodedInputStream input)
    {
        string? key = null;
        string? value = null;

        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 10: // field 1: key
                    key = input.ReadString();
                    break;
                case 18: // field 2: value (AnyValue)
                    value = ReadAnyValueAsString(OpenSubMessage(input));
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }

        return (key ?? string.Empty, value);
    }

    /// <summary>读取 Resource 消息体。</summary>
    public static ResourceInfo ReadResource(CodedInputStream input, TelemetryLimits limits)
    {
        var builder = new AttributeBuilder(limits);

        string? service = null;
        string? environment = null;
        string? host = null;
        string? instance = null;

        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (tag == 10) // field 1: repeated KeyValue
            {
                var (key, value) = ReadKeyValue(OpenSubMessage(input));
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                switch (key)
                {
                    case "service.name":
                        service = value;
                        break;
                    case "deployment.environment.name":
                    case "deployment.environment":
                        environment = value;
                        break;
                    case "host.name":
                        host = value;
                        break;
                    case "service.instance.id":
                        instance = value;
                        break;
                    case "telemetry.sdk.name":
                    case "telemetry.sdk.language":
                    case "telemetry.sdk.version":
                        // SDK 元数据保留在 resource 里，便于排查客户端版本
                        builder.Add(key, value);
                        break;
                    default:
                        builder.Add(key, value);
                        break;
                }
            }
            else
            {
                input.SkipLastField();
            }
        }

        return new ResourceInfo(
            string.IsNullOrWhiteSpace(service) ? null : service,
            string.IsNullOrWhiteSpace(environment) ? null : environment,
            !string.IsNullOrWhiteSpace(host) ? host : instance,
            builder.Build());
    }

    /// <summary>读取 InstrumentationScope 的 name（field 1），并跳过其余字段。</summary>
    public static string? ReadScopeName(CodedInputStream input)
    {
        string? name = null;

        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (tag == 10)
            {
                name = input.ReadString();
            }
            else
            {
                input.SkipLastField();
            }
        }

        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    /// <summary>
    /// 读取一个 KeyValue 的属性内容。
    /// <para>
    /// 传入的流必须已经定位到 <c>KeyValue</c> 的**消息体**（调用方负责先 <see cref="OpenSubMessage"/>），
    /// 否则会把长度前缀当成字段读取。
    /// </para>
    /// </summary>
    public static AttributeBuilder ReadAttributesInto(CodedInputStream input, AttributeBuilder builder)
    {
        var (key, value) = ReadKeyValue(input);
        builder.Add(key, value);
        return builder;
    }

    /// <summary>
    /// 从 <c>exception.type</c> / <c>exception.message</c> / <c>exception.stacktrace</c> 拼出异常文本。
    /// </summary>
    public static string? ComposeException(
        IReadOnlyDictionary<string, string>? attributes,
        TelemetryLimits limits)
    {
        if (attributes is null)
        {
            return null;
        }

        attributes.TryGetValue("exception.stacktrace", out var stack);
        attributes.TryGetValue("exception.message", out var message);
        attributes.TryGetValue("exception.type", out var type);

        var text = Compose(type, message, stack);
        return text is null ? null : Truncate(text, limits.MaxExceptionChars);
    }

    /// <summary>按 <c>Type: message\nstack</c> 组合，与 .NET 的 <c>Exception.ToString()</c> 风格接近。</summary>
    public static string? Compose(string? type, string? message, string? stack)
    {
        if (string.IsNullOrWhiteSpace(type) && string.IsNullOrWhiteSpace(message) && string.IsNullOrWhiteSpace(stack))
        {
            return null;
        }

        var builder = new StringBuilder(256);

        if (!string.IsNullOrWhiteSpace(type))
        {
            builder.Append(type);
            if (!string.IsNullOrWhiteSpace(message))
            {
                builder.Append(": ");
            }
        }

        builder.Append(message);

        if (!string.IsNullOrWhiteSpace(stack))
        {
            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(stack);
        }

        return builder.ToString();
    }

    /// <summary>按字符数截断文本。</summary>
    public static string? Truncate(string? value, int maxChars) =>
        value is null || value.Length <= maxChars ? value : value[..maxChars];
}
