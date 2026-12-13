using TraceDuck.Core.Query;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Time;

namespace TraceDuck.UnitTests;

public sealed class PartitionsTests
{
    [Fact]
    public void IndexOf_UsesFifteenMinuteBuckets()
    {
        Assert.Equal(0, Partitions.IndexOf(Utc(0, 0, 0)));
        Assert.Equal(0, Partitions.IndexOf(Utc(0, 14, 59)));
        Assert.Equal(1, Partitions.IndexOf(Utc(0, 15, 0)));
        Assert.Equal(95, Partitions.IndexOf(Utc(23, 45, 0)));
        Assert.Equal(95, Partitions.IndexOf(Utc(23, 59, 59)));
    }

    [Fact]
    public void TableNames_UsePartitionStart()
    {
        Assert.Equal("logs_0000", Partitions.LogTable(Utc(0, 3, 7)));
        Assert.Equal("logs_1030", Partitions.LogTable(Utc(10, 44, 59)));
        Assert.Equal("spans_2345", Partitions.SpanTable(Utc(23, 59, 59)));
    }

    [Fact]
    public void PartitionSuffixes_CoverWholeDay()
    {
        var suffixes = DayFileLayout.PartitionSuffixes().ToArray();

        Assert.Equal(96, suffixes.Length);
        Assert.Equal(DayFileLayout.PartitionTables, suffixes.Length);
        Assert.Equal("0000", suffixes[0]);
        Assert.Equal("2345", suffixes[^1]);
        Assert.Equal(suffixes.Length, suffixes.Distinct().Count());
    }

    [Fact]
    public void TruncateToMicroseconds_DropsSubMicrosecondTicks()
    {
        var value = new DateTime(2026, 12, 13, 10, 15, 30, DateTimeKind.Utc).AddTicks(7);
        var truncated = Partitions.TruncateToMicroseconds(value);

        Assert.Equal(0, truncated.Ticks % 10);
        Assert.True(truncated <= value);
        Assert.True(value - truncated < TimeSpan.FromTicks(10));
    }

    [Fact]
    public void UnspecifiedKind_IsTreatedAsUtc()
    {
        var unspecified = new DateTime(2026, 12, 13, 10, 30, 0, DateTimeKind.Unspecified);

        Assert.Equal(DateTimeKind.Utc, Partitions.ToUtc(unspecified).Kind);
        Assert.Equal("logs_1030", Partitions.LogTable(unspecified));
    }

    [Fact]
    public void DayFileName_IsSortable()
    {
        Assert.Equal("data_20261213.duckdb", Partitions.DayFileName(new DateOnly(2026, 12, 13)));
        Assert.Equal("data_20260103.duckdb", Partitions.DayFileName(new DateOnly(2026, 1, 3)));
    }

    private static DateTime Utc(int hour, int minute, int second) =>
        new(2026, 12, 13, hour, minute, second, DateTimeKind.Utc);
}

public sealed class TimeRangeTests
{
    [Fact]
    public void Create_RejectsEmptyOrInvertedRange()
    {
        var moment = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

        Assert.Throws<ArgumentOutOfRangeException>(() => TimeRange.Create(moment, moment, 7));
        Assert.Throws<ArgumentOutOfRangeException>(() => TimeRange.Create(moment, moment.AddSeconds(-1), 7));
    }

    [Fact]
    public void Create_RejectsRangeBeyondLimit()
    {
        var from = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

        Assert.Throws<ArgumentOutOfRangeException>(() => TimeRange.Create(from, from.AddDays(8), 7));
        _ = TimeRange.Create(from, from.AddDays(7), 7);
    }

    [Fact]
    public void PartitionIndexesOf_SingleDay_IsHalfOpen()
    {
        // 10:07 ~ 10:52 应命中 1000 / 1015 / 1030 / 1045 四个分区
        var range = TimeRange.Create(Utc(10, 7, 0), Utc(10, 52, 0), 7);
        var day = new DateOnly(2026, 12, 13);

        Assert.Equal([40, 41, 42, 43], range.PartitionIndexesOf(day).ToArray());
    }

    [Fact]
    public void PartitionIndexesOf_ExactBoundary_DoesNotLeakNextPartition()
    {
        // 10:00 ~ 10:15 只应命中 1000
        var range = TimeRange.Create(Utc(10, 0, 0), Utc(10, 15, 0), 7);

        Assert.Equal([40], range.PartitionIndexesOf(new DateOnly(2026, 12, 13)).ToArray());
    }

    [Fact]
    public void PartitionIndexesOf_OtherDays_AreEmpty()
    {
        var range = TimeRange.Create(Utc(10, 7, 0), Utc(10, 52, 0), 7);

        Assert.Empty(range.PartitionIndexesOf(new DateOnly(2026, 12, 12)));
        Assert.Empty(range.PartitionIndexesOf(new DateOnly(2026, 12, 14)));
    }

    [Fact]
    public void Days_AcrossMidnight_ListsBothDays()
    {
        var range = TimeRange.Create(
            new DateTime(2026, 12, 13, 23, 50, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 14, 0, 10, 0, DateTimeKind.Utc),
            7);

        Assert.Equal(
            [new DateOnly(2026, 12, 13), new DateOnly(2026, 12, 14)],
            range.Days().ToArray());

        Assert.Equal([95], range.PartitionIndexesOf(new DateOnly(2026, 12, 13)).ToArray());
        Assert.Equal([0], range.PartitionIndexesOf(new DateOnly(2026, 12, 14)).ToArray());
    }

    [Fact]
    public void Days_CoversFullRange_ForSevenDays()
    {
        var from = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
        var range = TimeRange.Create(from, from.AddDays(7), 7);

        var days = range.Days().ToArray();

        Assert.Equal(7, days.Length);
        Assert.Equal(new DateOnly(2026, 12, 7), days[0]);
        Assert.Equal(new DateOnly(2026, 12, 13), days[^1]);

        // 每天 96 个分区全部命中
        Assert.All(days, day => Assert.Equal(96, range.PartitionIndexesOf(day).Count()));
    }

    private static DateTime Utc(int hour, int minute, int second) =>
        new(2026, 12, 13, hour, minute, second, DateTimeKind.Utc);
}

public sealed class CursorTests
{
    [Fact]
    public void EncodeThenDecode_RoundTrips()
    {
        var timestamp = new DateTime(2026, 12, 13, 9, 59, 58, 123, DateTimeKind.Utc).AddTicks(4);
        var id = "0192f0c4-8a3e-7c2b-9d1f-6a0b3c4d5e6f";

        var cursor = Cursor.Encode(timestamp, id);

        Assert.True(Cursor.TryDecode(cursor, out var decodedTime, out var decodedId));
        Assert.Equal(id, decodedId);
        Assert.Equal(9, decodedTime.Hour);
        Assert.Equal(59, decodedTime.Minute);
        Assert.Equal(123, decodedTime.Millisecond);
    }

    [Fact]
    public void Encode_IsUrlSafe()
    {
        var cursor = Cursor.Encode(DateTime.UnixEpoch, "abc|def");

        Assert.DoesNotContain('+', cursor);
        Assert.DoesNotContain('/', cursor);
        Assert.DoesNotContain('=', cursor);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-base64!!")]
    [InlineData("YWJj")] // "abc"，缺少分隔符
    public void TryDecode_RejectsInvalidInput(string? cursor)
    {
        Assert.False(Cursor.TryDecode(cursor, out _, out _));
    }
}
