using System.Text;
using TraceDuck.Core.Telemetry;
using TraceDuck.Ingest.Json;
using TraceDuck.Ingest.Otlp;

namespace TraceDuck.UnitTests;

public sealed class OtlpJsonTests
{
    private const string LogsJson = """
    {
      "resourceLogs": [
        {
          "resource": {
            "attributes": [
              { "key": "service.name", "value": { "stringValue": "order-api" } },
              { "key": "deployment.environment.name", "value": { "stringValue": "prod" } },
              { "key": "service.version", "value": { "stringValue": "1.8.2" } }
            ]
          },
          "scopeLogs": [
            {
              "scope": { "name": "OrderService" },
              "logRecords": [
                {
                  "timeUnixNano": "1797156000000000000",
                  "observedTimeUnixNano": "1797156000100000000",
                  "severityNumber": 17,
                  "severityText": "ERROR",
                  "body": { "stringValue": "create order failed" },
                  "attributes": [
                    { "key": "order.id", "value": { "stringValue": "ORD-8899" } },
                    { "key": "retry.count", "value": { "intValue": "2" } },
                    { "key": "sampled", "value": { "boolValue": true } },
                    { "key": "exception.type", "value": { "stringValue": "System.TimeoutException" } },
                    { "key": "exception.message", "value": { "stringValue": "gateway timeout" } }
                  ],
                  "traceId": "4BF92F3577B34DA6A3CE929D0E0E4736",
                  "spanId": "00F067AA0BA902B7"
                }
              ]
            }
          ]
        }
      ]
    }
    """;

    [Fact]
    public void Logs_MapsFieldsFromJson()
    {
        var result = OtlpJsonParser.ParseLogs(Encoding.UTF8.GetBytes(LogsJson));

        Assert.True(result.IsFullSuccess, string.Join("; ", result.Errors.Select(e => e.Reason)));

        var entry = Assert.Single(result.Items);

        Assert.Equal("order-api", entry.ServiceName);
        Assert.Equal("prod", entry.Environment);
        Assert.Equal("OrderService", entry.LoggerName);
        Assert.Equal(TelemetryLevel.Error, entry.Level);
        Assert.Equal("create order failed", entry.Message);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", entry.TraceId);
        Assert.Equal("00f067aa0ba902b7", entry.SpanId);
        Assert.Equal("ORD-8899", entry.Attributes!["order.id"]);
        Assert.Equal("2", entry.Attributes["retry.count"]);
        Assert.Equal("true", entry.Attributes["sampled"]);
        Assert.Equal("ERROR", entry.Attributes["otel.severity_text"]);
        Assert.Equal("System.TimeoutException: gateway timeout", entry.Exception);
        Assert.NotNull(entry.ObservedAt);
        Assert.Equal(100, entry.ObservedAt!.Value.Millisecond);
    }

    [Fact]
    public void Logs_AcceptsEnumNameAndNumericTimestamps()
    {
        const string json = """
        {
          "resourceLogs": [
            {
              "scopeLogs": [
                {
                  "logRecords": [
                    {
                      "timeUnixNano": 1797156000000000000,
                      "severityNumber": "SEVERITY_NUMBER_WARN",
                      "body": { "stringValue": "slow" }
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var entry = Assert.Single(OtlpJsonParser.ParseLogs(Encoding.UTF8.GetBytes(json)).Items);

        Assert.Equal(TelemetryLevel.Warn, entry.Level);
        Assert.Equal("unknown_service", entry.ServiceName);
        Assert.Equal("2026-12-13 10:00:00", entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss"));
    }

    [Fact]
    public void Logs_NestedValues_AreSerializedAsStrings()
    {
        const string json = """
        {
          "resourceLogs": [
            {
              "scopeLogs": [
                {
                  "logRecords": [
                    {
                      "timeUnixNano": "1797156000000000000",
                      "body": { "stringValue": "x" },
                      "attributes": [
                        { "key": "arr", "value": { "arrayValue": { "values": [ { "stringValue": "a" }, { "intValue": "1" } ] } } },
                        { "key": "obj", "value": { "kvlistValue": { "values": [ { "key": "k", "value": { "stringValue": "v" } } ] } } }
                      ]
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var entry = Assert.Single(OtlpJsonParser.ParseLogs(Encoding.UTF8.GetBytes(json)).Items);

        Assert.Equal("[\"a\",\"1\"]", entry.Attributes!["arr"]);
        Assert.Equal("{\"k\":\"v\"}", entry.Attributes["obj"]);
    }

    [Fact]
    public void Traces_MapsFieldsFromJson()
    {
        const string json = """
        {
          "resourceSpans": [
            {
              "resource": { "attributes": [ { "key": "service.name", "value": { "stringValue": "pay-api" } } ] },
              "scopeSpans": [
                {
                  "scope": { "name": "PayService" },
                  "spans": [
                    {
                      "traceId": "11111111111111111111111111111111",
                      "spanId": "2222222222222222",
                      "parentSpanId": "3333333333333333",
                      "name": "POST /pay",
                      "kind": "SPAN_KIND_SERVER",
                      "startTimeUnixNano": "1797156000000000000",
                      "endTimeUnixNano": "1797156001500000000",
                      "attributes": [ { "key": "order.id", "value": { "stringValue": "ORD-1" } } ],
                      "events": [
                        {
                          "timeUnixNano": "1797156000500000000",
                          "name": "exception",
                          "attributes": [ { "key": "exception.type", "value": { "stringValue": "System.TimeoutException" } } ]
                        }
                      ],
                      "status": { "code": "STATUS_CODE_ERROR", "message": "gateway timeout" }
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var result = OtlpJsonParser.ParseTraces(Encoding.UTF8.GetBytes(json));

        Assert.True(result.IsFullSuccess, string.Join("; ", result.Errors.Select(e => e.Reason)));

        var span = Assert.Single(result.Items);

        Assert.Equal("pay-api", span.ServiceName);
        Assert.Equal("PayService", span.ScopeName);
        Assert.Equal("POST /pay", span.OperationName);
        Assert.Equal(SpanKind.Server, span.Kind);
        Assert.Equal(SpanStatus.Error, span.Status);
        Assert.Equal("gateway timeout", span.StatusMessage);
        Assert.Equal(1_500_000, span.DurationUs); // 1.5 秒
        Assert.Equal("3333333333333333", span.ParentSpanId);
        Assert.Contains("\"exception\"", span.Events!, StringComparison.Ordinal);
        Assert.Contains("System.TimeoutException", span.Events!, StringComparison.Ordinal);
    }

    [Fact]
    public void Traces_RejectsInvalidTraceId()
    {
        const string json = """
        {
          "resourceSpans": [
            {
              "scopeSpans": [
                {
                  "spans": [
                    {
                      "traceId": "00000000000000000000000000000000",
                      "spanId": "2222222222222222",
                      "startTimeUnixNano": "1797156000000000000"
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var result = OtlpJsonParser.ParseTraces(Encoding.UTF8.GetBytes(json));

        Assert.Empty(result.Items);
        Assert.Equal(1, result.Rejected);
        Assert.Contains("traceId", result.Errors[0].Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void MalformedJson_IsReported()
    {
        var result = OtlpJsonParser.ParseLogs(Encoding.UTF8.GetBytes("{not json"));

        Assert.Empty(result.Items);
        Assert.True(result.Rejected > 0);
        Assert.Contains("JSON", result.Errors[0].Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingResourceLogs_ReturnsEmpty()
    {
        var result = OtlpJsonParser.ParseLogs(Encoding.UTF8.GetBytes("{}"));

        Assert.True(result.IsFullSuccess);
        Assert.Empty(result.Items);
    }
}

public sealed class PrivateLogsJsonTests
{
    [Fact]
    public void Parse_UsesDefaultsAndItemOverrides()
    {
        const string json = """
        {
          "defaults": {
            "service": "order-api",
            "environment": "prod",
            "host": "order-api-1",
            "logger": "OrderService"
          },
          "items": [
            {
              "timestamp": "2026-12-13T10:15:30.123Z",
              "level": "Error",
              "message": "create order failed: timeout",
              "traceId": "4bf92f3577b34da6a3ce929d0e0e4736",
              "spanId": "00f067aa0ba902b7",
              "exception": "System.TimeoutException: boom",
              "attributes": { "order.id": "ORD-8899", "http.status_code": 504, "cached": false }
            },
            {
              "level": "info",
              "message": "plain",
              "service": "pay-api"
            }
          ]
        }
        """;

        var result = PrivateLogsParser.Parse(Encoding.UTF8.GetBytes(json));

        Assert.True(result.IsFullSuccess, string.Join("; ", result.Errors.Select(e => e.Reason)));
        Assert.Equal(2, result.Items.Count);

        var first = result.Items[0];
        Assert.Equal("order-api", first.ServiceName);
        Assert.Equal("prod", first.Environment);
        Assert.Equal("order-api-1", first.HostName);
        Assert.Equal("OrderService", first.LoggerName);
        Assert.Equal(TelemetryLevel.Error, first.Level);
        Assert.Equal("create order failed: timeout", first.Message);
        Assert.Equal("System.TimeoutException: boom", first.Exception);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", first.TraceId);
        Assert.Equal("00f067aa0ba902b7", first.SpanId);
        Assert.Equal("ORD-8899", first.Attributes!["order.id"]);
        Assert.Equal("504", first.Attributes["http.status_code"]);
        Assert.Equal("false", first.Attributes["cached"]);
        Assert.Equal(new DateTime(2026, 12, 13, 10, 15, 30, 123, DateTimeKind.Utc), first.Timestamp);

        var second = result.Items[1];
        Assert.Equal("pay-api", second.ServiceName);
        Assert.Equal(TelemetryLevel.Info, second.Level);
        Assert.Null(second.Attributes);
    }

    [Fact]
    public void Parse_MissingService_FallsBackToUnknown()
    {
        const string json = """{ "items": [ { "message": "hi" } ] }""";

        var entry = Assert.Single(PrivateLogsParser.Parse(Encoding.UTF8.GetBytes(json)).Items);

        Assert.Equal("unknown_service", entry.ServiceName);
        Assert.Equal(TelemetryLevel.Info, entry.Level);
    }

    [Fact]
    public void Parse_EnforcesItemLimit()
    {
        var limits = new TelemetryLimits { MaxItemsPerRequest = 2 };
        var json = """{ "items": [ { "message": "1" }, { "message": "2" }, { "message": "3" } ] }""";

        var result = PrivateLogsParser.Parse(Encoding.UTF8.GetBytes(json), limits);

        Assert.Equal(2, result.Items.Count);
        Assert.Equal(1, result.Rejected);
        Assert.Contains("more than 2 items", result.Errors[0].Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_TruncatesOversizedMessage()
    {
        var limits = new TelemetryLimits { MaxMessageChars = 5 };
        var json = """{ "items": [ { "message": "0123456789" } ] }""";

        var entry = Assert.Single(PrivateLogsParser.Parse(Encoding.UTF8.GetBytes(json), limits).Items);

        Assert.Equal("01234", entry.Message);
    }

    [Fact]
    public void Parse_RejectsNonArrayItems()
    {
        var result = PrivateLogsParser.Parse(Encoding.UTF8.GetBytes("""{ "items": 5 }"""));

        Assert.Empty(result.Items);
        Assert.Equal(1, result.Rejected);
        Assert.Contains("items", result.Errors[0].Reason, StringComparison.Ordinal);
    }
}
