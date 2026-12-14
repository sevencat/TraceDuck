using TraceDuck.Core.Telemetry;
using TraceDuck.Ingest;
using TraceDuck.Ingest.Json;
using TraceDuck.Ingest.Otlp;
using TraceDuck.UnitTests.Support;

namespace TraceDuck.UnitTests;

public sealed class TelemetryLevelTests
{
    [Theory]
    [InlineData("Info", TelemetryLevel.Info)]
    [InlineData("info", TelemetryLevel.Info)]
    [InlineData("WARNING", TelemetryLevel.Warn)]
    [InlineData("warn", TelemetryLevel.Warn)]
    [InlineData("CRITICAL", TelemetryLevel.Fatal)]
    [InlineData("verbose", TelemetryLevel.Trace)]
    [InlineData("Information", TelemetryLevel.Info)]
    [InlineData("unknown-level", TelemetryLevel.Info)]
    [InlineData(null, TelemetryLevel.Info)]
    public void Parse_MapsAliases(string? text, TelemetryLevel expected)
    {
        Assert.Equal(expected, TelemetryLevels.Parse(text));
    }

    [Theory]
    [InlineData(0, TelemetryLevel.Info)]
    [InlineData(1, TelemetryLevel.Trace)]
    [InlineData(4, TelemetryLevel.Trace)]
    [InlineData(5, TelemetryLevel.Debug)]
    [InlineData(9, TelemetryLevel.Info)]
    [InlineData(13, TelemetryLevel.Warn)]
    [InlineData(17, TelemetryLevel.Error)]
    [InlineData(20, TelemetryLevel.Error)]
    [InlineData(21, TelemetryLevel.Fatal)]
    [InlineData(24, TelemetryLevel.Fatal)]
    [InlineData(99, TelemetryLevel.Info)]
    public void FromOtlpSeverity_FollowsDocumentedRanges(long severity, TelemetryLevel expected)
    {
        Assert.Equal(expected, TelemetryLevels.FromOtlpSeverity(severity));
    }

    [Theory]
    [InlineData("SEVERITY_NUMBER_WARN", 14L, TelemetryLevel.Warn)]
    [InlineData(null, 21L, TelemetryLevel.Fatal)]
    [InlineData("SEVERITY_NUMBER_DEBUG", null, TelemetryLevel.Debug)]
    [InlineData("SEVERITY_NUMBER_ERROR4", null, TelemetryLevel.Error)]
    [InlineData("garbage", null, TelemetryLevel.Info)]
    public void FromOtlpSeverityName_HandlesBothEncodings(string? name, long? number, TelemetryLevel expected)
    {
        Assert.Equal(expected, TelemetryLevels.FromOtlpSeverityName(name, number));
    }

    [Theory]
    [InlineData(0, SpanKind.Unspecified)]
    [InlineData(2, SpanKind.Server)]
    [InlineData(3, SpanKind.Client)]
    [InlineData(5, SpanKind.Consumer)]
    [InlineData(9, SpanKind.Unspecified)]
    public void SpanKind_MapsNumbers(int value, SpanKind expected)
    {
        Assert.Equal(expected, SpanEnums.KindFromOtlp(value));
        Assert.Equal(expected, SpanEnums.KindFromName(null, value));
    }

    [Fact]
    public void SpanKind_MapsNames()
    {
        Assert.Equal(SpanKind.Server, SpanEnums.KindFromName("SPAN_KIND_SERVER", null));
        Assert.Equal(SpanStatus.Error, SpanEnums.StatusFromName("STATUS_CODE_ERROR", null));
        Assert.Equal(SpanStatus.Ok, SpanEnums.StatusFromName(null, 1));
    }
}

public sealed class TelemetryIdsTests
{
    [Fact]
    public void Normalize_LowercasesAndValidates()
    {
        Assert.Equal(
            "4bf92f3577b34da6a3ce929d0e0e4736",
            TelemetryIds.NormalizeTraceId("4BF92F3577B34DA6A3CE929D0E0E4736"));

        Assert.Equal("00f067aa0ba902b7", TelemetryIds.NormalizeSpanId("00F067AA0BA902B7"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("xyz")]
    [InlineData("4bf92f3577b34da6a3ce929d0e0e473")] // 31 浣?    [InlineData("00000000000000000000000000000000")] // 鍏ㄩ浂
    public void Normalize_RejectsInvalid(string value)
    {
        Assert.Null(TelemetryIds.NormalizeTraceId(value));
    }

    [Fact]
    public void FromBytes_ConvertsToLowercaseHex()
    {
        var bytes = new byte[16];
        bytes[0] = 0xAB;
        bytes[15] = 0x01;

        Assert.Equal("ab000000000000000000000000000001", TelemetryIds.TraceIdFromBytes(bytes));
        Assert.Null(TelemetryIds.TraceIdFromBytes(new byte[16]));
        Assert.Null(TelemetryIds.TraceIdFromBytes(new byte[8]));
    }
}

public sealed class AttributeBuilderTests
{
    [Fact]
    public void Add_StringifiesAndKeepsOrder()
    {
        var builder = new AttributeBuilder(TelemetryLimits.Default);

        builder.Add("order.id", "ORD-1");
        builder.Add("http.status_code", "200");

        var result = builder.Build();

        Assert.NotNull(result);
        Assert.Equal("ORD-1", result["order.id"]);
        Assert.Equal("200", result["http.status_code"]);
    }

    [Fact]
    public void Add_IgnoresEmptyKeys_AndStripsControlCharacters()
    {
        var builder = new AttributeBuilder(TelemetryLimits.Default);

        builder.Add(null, "x");
        builder.Add("   ", "x");
        builder.Add("a\u0001b", "v");

        var result = builder.Build();

        Assert.NotNull(result);
        Assert.Single(result);
        Assert.Equal("v", result["ab"]);
    }

    [Fact]
    public void Add_TruncatesLongValues()
    {
        var limits = new TelemetryLimits { MaxAttributeValueChars = 5 };
        var builder = new AttributeBuilder(limits);

        builder.Add("k", "0123456789");

        Assert.Equal("01234", builder.Build()!["k"]);
        Assert.Equal(1, builder.TruncatedCount);
    }

    [Fact]
    public void Add_EnforcesTotalSizeLimit()
    {
        var limits = new TelemetryLimits { MaxAttributesBytes = 64 };
        var builder = new AttributeBuilder(limits);

        for (var i = 0; i < 20; i++)
        {
            builder.Add($"key{i}", new string('x', 8));
        }

        Assert.True(builder.TruncatedCount > 0);
        Assert.True(builder.Count < 20);
    }

    [Fact]
    public void Build_ReturnsNullWhenEmpty()
    {
        Assert.Null(new AttributeBuilder(TelemetryLimits.Default).Build());
        Assert.Equal("null", AttributeBuilder.Serialize(null));
    }

    [Fact]
    public void Serialize_KeepsNonAsciiReadable()
    {
        var json = AttributeBuilder.Serialize(new Dictionary<string, string> { ["\u8ba2\u5355"] = "\u5df2\u5b8c\u6210" });

        Assert.Contains("\u8ba2\u5355", json, StringComparison.Ordinal);
        Assert.Contains("\u5df2\u5b8c\u6210", json, StringComparison.Ordinal);
    }
}

public sealed class UuidV7Tests
{
    [Fact]
    public void NewGuid_HasVersion7AndRfcVariant()
    {
        var guid = UuidV7.NewGuid();
        var text = guid.ToString("D");

        Assert.Equal('7', text[14]);

        var variant = text[19];
        Assert.True(variant is '8' or '9' or 'a' or 'b', $"unexpected variant nibble: {variant}");
    }

    [Fact]
    public void NewGuid_IsTimeOrderedByStringRepresentation()
    {
        var first = UuidV7.NewGuid(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
        var second = UuidV7.NewGuid(new DateTimeOffset(2026, 12, 13, 10, 0, 1, TimeSpan.Zero));

        Assert.True(
            string.CompareOrdinal(first.ToString("D"), second.ToString("D")) < 0,
            $"{first} should sort before {second}");
    }

    [Fact]
    public void NewGuid_IsUnique()
    {
        var set = new HashSet<Guid>();

        for (var i = 0; i < 10_000; i++)
        {
            Assert.True(set.Add(UuidV7.NewGuid()));
        }
    }
}

public sealed class OtlpProtobufTests
{
    private const long BaseNanos = 1_797_156_000_000_000_000; // 2026-12-13 10:00:00Z

    private static string Describe<T>(ParseResult<T> result) =>
        string.Join("; ", result.Errors.Select(e => $"#{e.Index}: {e.Reason}"));

    [Fact]
    public void Logs_MapsAllFields()
    {
        var payload = OtlpBytes.LogsRequest(
            "order-api",
            [("deployment.environment.name", "prod"), ("host.name", "order-api-1"), ("service.version", "1.8.2")],
            "OrderService",
            new OtlpBytes.LogSpec
            {
                TimeNanos = BaseNanos,
                SeverityNumber = 17,
                SeverityText = "ERROR",
                Body = "create order failed",
                TraceId = OtlpBytes.TraceIdBytes(0x4B),
                SpanId = OtlpBytes.SpanIdBytes(0x7A),
                Attributes =
                [
                    ("order.id", "ORD-8899"),
                    ("exception.type", "System.TimeoutException"),
                    ("exception.message", "gateway timeout"),
                    ("exception.stacktrace", "at Foo()"),
                ],
            });

        var result = OtlpLogsParser.ParseProtobuf(payload);

        Assert.True(result.IsFullSuccess, Describe(result));
        var entry = Assert.Single(result.Items);

        Assert.Equal("order-api", entry.ServiceName);
        Assert.Equal("prod", entry.Environment);
        Assert.Equal("order-api-1", entry.HostName);
        Assert.Equal("OrderService", entry.LoggerName);
        Assert.Equal(TelemetryLevel.Error, entry.Level);
        Assert.Equal("create order failed", entry.Message);
        Assert.Equal("2026-12-13 10:00:00", entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss"));
        Assert.Equal(string.Concat(Enumerable.Repeat("4b", 16)), entry.TraceId!);
        Assert.Equal(string.Concat(Enumerable.Repeat("7a", 8)), entry.SpanId!);
        Assert.Equal("System.TimeoutException: gateway timeout\nat Foo()", entry.Exception);
        Assert.Equal("ORD-8899", entry.Attributes!["order.id"]);
        Assert.Equal("ERROR", entry.Attributes["otel.severity_text"]);
        Assert.Equal("1.8.2", entry.Resource!["service.version"]);
        Assert.Equal(new DateOnly(2026, 12, 13), entry.Day);
    }

    [Fact]
    public void Logs_MissingServiceName_FallsBackToUnknownService()
    {
        var payload = OtlpBytes.LogsRequest(
            null,
            null,
            null,
            new OtlpBytes.LogSpec { TimeNanos = BaseNanos, SeverityNumber = 9, Body = "hello" });

        var entry = Assert.Single(OtlpLogsParser.ParseProtobuf(payload).Items);

        Assert.Equal("unknown_service", entry.ServiceName);
        Assert.Null(entry.LoggerName);
        Assert.Equal(TelemetryLevel.Info, entry.Level);
    }

    [Fact]
    public void Logs_TruncatesLongMessage()
    {
        var limits = new TelemetryLimits { MaxMessageChars = 10 };
        var payload = OtlpBytes.LogsRequest(
            "svc",
            null,
            null,
            new OtlpBytes.LogSpec { TimeNanos = BaseNanos, Body = new string('x', 100) });

        var result = OtlpLogsParser.ParseProtobuf(payload, limits);
        var entry = Assert.Single(result.Items);

        Assert.Equal(10, entry.Message!.Length);
    }

    [Fact]
    public void Logs_AllZeroTraceId_IsNull()
    {
        var payload = OtlpBytes.LogsRequest(
            "svc",
            null,
            null,
            new OtlpBytes.LogSpec
            {
                TimeNanos = BaseNanos,
                Body = "hi",
                TraceId = OtlpBytes.AllZeroTraceId(),
                SpanId = OtlpBytes.AllZeroSpanId(),
            });

        var entry = Assert.Single(OtlpLogsParser.ParseProtobuf(payload).Items);

        Assert.Null(entry.TraceId);
        Assert.Null(entry.SpanId);
    }

    [Fact]
    public void Logs_GarbagePayload_IsRejectedNotThrown()
    {
        var result = OtlpLogsParser.ParseProtobuf(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F, 0x01 });

        Assert.Empty(result.Items);
        Assert.True(result.Rejected > 0);
        Assert.Contains("protobuf", result.Errors[0].Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Traces_MapsSpanFields()
    {
        var payload = OtlpBytes.TracesRequest(
            "pay-api",
            "PayService",
            new OtlpBytes.SpanSpec
            {
                TraceId = OtlpBytes.TraceIdBytes(0x11),
                SpanId = OtlpBytes.SpanIdBytes(0x22),
                ParentSpanId = OtlpBytes.SpanIdBytes(0x33),
                Name = "POST /pay",
                Kind = 2, // Server
                StartNanos = BaseNanos,
                EndNanos = BaseNanos + 1_500_000, // 1.5 ms
                StatusCode = 2, // Error
                StatusMessage = "gateway timeout",
                Attributes = [("order.id", "ORD-1")],
                Events =
                [
                    ("exception", BaseNanos + 500_000, new[] { ("exception.type", "System.TimeoutException") }),
                ],
            });

        var result = OtlpTracesParser.ParseProtobuf(payload);

        Assert.True(result.IsFullSuccess, Describe(result));
        var span = Assert.Single(result.Items);

        Assert.Equal("pay-api", span.ServiceName);
        Assert.Equal("PayService", span.ScopeName);
        Assert.Equal("POST /pay", span.OperationName);
        Assert.Equal(SpanKind.Server, span.Kind);
        Assert.Equal(SpanStatus.Error, span.Status);
        Assert.Equal("gateway timeout", span.StatusMessage);
        Assert.Equal(1500, span.DurationUs);
        Assert.Equal(string.Concat(Enumerable.Repeat("22", 8)), span.SpanId);
        Assert.Equal(string.Concat(Enumerable.Repeat("11", 16)), span.TraceId);
        Assert.NotNull(span.ParentSpanId);
        Assert.False(span.IsRoot);
        Assert.True(span.HasError);
        Assert.Equal("ORD-1", span.Attributes!["order.id"]);
        Assert.Contains("\"exception\"", span.Events!, StringComparison.Ordinal);
        Assert.Equal(new DateOnly(2026, 12, 13), span.Day);
    }

    [Fact]
    public void Traces_RootSpan_HasNullParent()
    {
        var payload = OtlpBytes.TracesRequest(
            "svc",
            null,
            new OtlpBytes.SpanSpec
            {
                TraceId = OtlpBytes.TraceIdBytes(0x11),
                SpanId = OtlpBytes.SpanIdBytes(0x22),
                Name = "GET /",
                StartNanos = BaseNanos,
                EndNanos = BaseNanos + 1000,
            });

        var span = Assert.Single(OtlpTracesParser.ParseProtobuf(payload).Items);

        Assert.Null(span.ParentSpanId);
        Assert.True(span.IsRoot);
        Assert.Equal(SpanKind.Unspecified, span.Kind);
        Assert.Equal(SpanStatus.Unset, span.Status);
    }

    [Fact]
    public void Traces_InvalidIds_AreRejected()
    {
        var payload = OtlpBytes.TracesRequest(
            "svc",
            null,
            new OtlpBytes.SpanSpec
            {
                TraceId = OtlpBytes.AllZeroTraceId(),
                SpanId = OtlpBytes.SpanIdBytes(0x22),
                Name = "bad",
                StartNanos = BaseNanos,
                EndNanos = BaseNanos + 1000,
            },
            new OtlpBytes.SpanSpec
            {
                TraceId = OtlpBytes.TraceIdBytes(0x11),
                SpanId = OtlpBytes.AllZeroSpanId(),
                Name = "bad2",
                StartNanos = BaseNanos,
                EndNanos = BaseNanos + 1000,
            });

        var result = OtlpTracesParser.ParseProtobuf(payload);

        Assert.Empty(result.Items);
        Assert.Equal(2, result.Rejected);
        Assert.Contains(result.Errors, e => e.Reason.Contains("trace_id", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Reason.Contains("span_id", StringComparison.Ordinal));
    }

    [Fact]
    public void Traces_EndBeforeStart_ClampsToZeroDuration()
    {
        var payload = OtlpBytes.TracesRequest(
            "svc",
            null,
            new OtlpBytes.SpanSpec
            {
                TraceId = OtlpBytes.TraceIdBytes(0x11),
                SpanId = OtlpBytes.SpanIdBytes(0x22),
                Name = "skewed",
                StartNanos = BaseNanos,
                EndNanos = BaseNanos - 5_000_000,
            });

        var span = Assert.Single(OtlpTracesParser.ParseProtobuf(payload).Items);

        Assert.Equal(0, span.DurationUs);
        Assert.Equal(span.StartTime, span.EndTime);
    }

    [Fact]
    public void Traces_MissingStartTime_IsRejected()
    {
        var payload = OtlpBytes.TracesRequest(
            "svc",
            null,
            new OtlpBytes.SpanSpec
            {
                TraceId = OtlpBytes.TraceIdBytes(0x11),
                SpanId = OtlpBytes.SpanIdBytes(0x22),
                Name = "no-time",
            });

        var result = OtlpTracesParser.ParseProtobuf(payload);

        Assert.Empty(result.Items);
        Assert.Contains("start_time", result.Errors[0].Reason, StringComparison.Ordinal);
    }
}
