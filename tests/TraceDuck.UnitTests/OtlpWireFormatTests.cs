using TraceDuck.Ingest.Otlp;

namespace TraceDuck.UnitTests;

/// <summary>
/// 手工计算字节的 Protobuf 最小用例，用来区分“解析器错”还是“测试编码器错”。
/// </summary>
public sealed class OtlpWireFormatTests
{
    [Fact]
    public void ResourceWithOneAttribute_IsParsedFromHandCraftedBytes()
    {
        // ExportLogsServiceRequest.resource_logs[0].resource.attributes[0] = ("service.name", "svc")
        // 逐层手工编码，长度均为十进制手工核算，不经过测试编码器。
        var keyValue = new byte[]
        {
            0x0A, 0x0C, (byte)'s', (byte)'e', (byte)'r', (byte)'v', (byte)'i', (byte)'c', (byte)'e',
            0x2E, (byte)'n', (byte)'a', (byte)'m', (byte)'e',       // key = "service.name" (12 字节)
            0x12, 0x05, 0x0A, 0x03, (byte)'s', (byte)'v', (byte)'c', // value = { string_value: "svc" }
        };

        var resource = Concat(new byte[] { 0x0A, (byte)keyValue.Length }, keyValue);
        var resourceLogs = Concat(new byte[] { 0x0A, (byte)resource.Length }, resource);
        var request = Concat(new byte[] { 0x0A, (byte)resourceLogs.Length }, resourceLogs);

        // 一条空记录，让 resource 被真正读取（否则解析器还没触碰 resource 就结束了）
        var emptyRecord = new byte[] { 0x08, 0x01 }; // time_unix_nano = 1
        var scopeLogs = Concat(
            new byte[] { 0x12, (byte)(emptyRecord.Length + 2), 0x12, (byte)emptyRecord.Length },
            emptyRecord);
        var resourceLogsWithRecord = Concat(
            new byte[] { 0x0A, (byte)resource.Length },
            resource,
            new byte[] { 0x12, (byte)scopeLogs.Length },
            scopeLogs);

        var payload = Concat(new byte[] { 0x0A, (byte)resourceLogsWithRecord.Length }, resourceLogsWithRecord);

        var result = OtlpLogsParser.ParseProtobuf(payload);

        Assert.True(result.IsFullSuccess, string.Join("; ", result.Errors.Select(e => e.Reason)));

        var entry = Assert.Single(result.Items);
        Assert.Equal("svc", entry.ServiceName);
    }

    [Fact]
    public void MinimalRequest_WithNoRecords_ParsesWithoutError()
    {
        // 只有空的 ResourceLogs：0A 00（field 1，长度 0）
        var result = OtlpLogsParser.ParseProtobuf(new byte[] { 0x0A, 0x00 });

        Assert.True(result.IsFullSuccess);
        Assert.Empty(result.Items);
    }

    [Fact]
    public void EmptyPayload_ReturnsEmptyResult()
    {
        var result = OtlpTracesParser.ParseProtobuf([]);

        Assert.True(result.IsFullSuccess);
        Assert.Empty(result.Items);
    }

    [Fact]
    public void TestEncoder_MatchesHandCraftedKeyValue()
    {
        var hand = new byte[]
        {
            0x0A, 0x0C, (byte)'s', (byte)'e', (byte)'r', (byte)'v', (byte)'i', (byte)'c', (byte)'e',
            0x2E, (byte)'n', (byte)'a', (byte)'m', (byte)'e',
            0x12, 0x05, 0x0A, 0x03, (byte)'s', (byte)'v', (byte)'c',
        };

        var encoded = Support.OtlpBytes.KeyValue("service.name", "svc");

        Assert.Equal(Convert.ToHexString(hand), Convert.ToHexString(encoded));
    }

    [Fact]
    public void TwoResourceAttributes_AreBothParsed()
    {
        var first = new byte[]
        {
            0x0A, 0x0C, (byte)'s', (byte)'e', (byte)'r', (byte)'v', (byte)'i', (byte)'c', (byte)'e',
            0x2E, (byte)'n', (byte)'a', (byte)'m', (byte)'e',
            0x12, 0x05, 0x0A, 0x03, (byte)'s', (byte)'v', (byte)'c',
        };

        var second = new byte[]
        {
            0x0A, 0x09, (byte)'h', (byte)'o', (byte)'s', (byte)'t', (byte)'.', (byte)'n', (byte)'a',
            (byte)'m', (byte)'e',
            0x12, 0x04, 0x0A, 0x02, (byte)'h', (byte)'1',
        };

        var resource = Concat(
            new byte[] { 0x0A, (byte)first.Length },
            first,
            new byte[] { 0x0A, (byte)second.Length },
            second);

        var emptyRecord = new byte[] { 0x08, 0x01 };
        var scopeLogs = Concat(
            new byte[] { 0x12, (byte)(emptyRecord.Length + 2), 0x12, (byte)emptyRecord.Length },
            emptyRecord);
        var resourceLogs = Concat(
            new byte[] { 0x0A, (byte)resource.Length },
            resource,
            new byte[] { 0x12, (byte)scopeLogs.Length },
            scopeLogs);
        var payload = Concat(new byte[] { 0x0A, (byte)resourceLogs.Length }, resourceLogs);

        var result = OtlpLogsParser.ParseProtobuf(payload);

        Assert.True(result.IsFullSuccess, string.Join("; ", result.Errors.Select(e => e.Reason)));

        var entry = Assert.Single(result.Items);
        Assert.Equal("svc", entry.ServiceName);
        Assert.Equal("h1", entry.HostName);
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var length = parts.Sum(p => p.Length);
        var buffer = new byte[length];
        var offset = 0;

        foreach (var part in parts)
        {
            part.CopyTo(buffer, offset);
            offset += part.Length;
        }

        return buffer;
    }
}
