using TraceDuck.Core.Query;
using TraceDuck.Query.Sql;

namespace TraceDuck.UnitTests;

public sealed class LogSqlBuilderTests
{
    [Fact]
    public void PartitionTableName_MapsIndexToStartTime()
    {
        Assert.Equal("logs_0000", LogSqlBuilder.PartitionTableName(0));
        Assert.Equal("logs_0015", LogSqlBuilder.PartitionTableName(1));
        Assert.Equal("logs_1030", LogSqlBuilder.PartitionTableName(42));
        Assert.Equal("logs_2345", LogSqlBuilder.PartitionTableName(95));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(96)]
    public void PartitionTableName_RejectsOutOfRange(int index)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => LogSqlBuilder.PartitionTableName(index));
    }

    [Fact]
    public void BuildPartitionUnion_ListsOnlyGivenPartitions()
    {
        var sql = LogSqlBuilder.BuildPartitionUnion([40, 41]);

        Assert.Contains("FROM logs_1000", sql, StringComparison.Ordinal);
        Assert.Contains("FROM logs_1015", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("logs_1030", sql, StringComparison.Ordinal);
        Assert.Contains("UNION ALL", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildPartitionUnion_Empty_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, LogSqlBuilder.BuildPartitionUnion([]));
    }

    [Fact]
    public void BuildWhere_AlwaysIncludesHalfOpenTimeRange()
    {
        var args = new List<object?>();
        var where = LogSqlBuilder.BuildWhere(
            new LogQueryFilters(),
            new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc),
            args);

        Assert.Contains("timestamp >= ?", where, StringComparison.Ordinal);
        Assert.Contains("timestamp < ?", where, StringComparison.Ordinal);
        Assert.Equal(2, args.Count);
    }

    [Fact]
    public void BuildWhere_AddsInClauseForServicesAndLevels()
    {
        var args = new List<object?>();
        var where = LogSqlBuilder.BuildWhere(
            new LogQueryFilters { Services = ["a", "b"], Levels = ["Error"] },
            new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc),
            args);

        Assert.Contains("service_name IN (?, ?)", where, StringComparison.Ordinal);
        Assert.Contains("level IN (?)", where, StringComparison.Ordinal);
        Assert.Equal(5, args.Count);
        Assert.Equal("a", args[2]?.ToString());
        Assert.Equal("b", args[3]?.ToString());
        Assert.Equal("Error", args[4]?.ToString());
    }

    [Fact]
    public void BuildWhere_KeywordEscapesWildcards()
    {
        var args = new List<object?>();
        var where = LogSqlBuilder.BuildWhere(
            new LogQueryFilters { Keyword = "50%_done" },
            new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc),
            args);

        Assert.Contains("message ILIKE ? ESCAPE", where, StringComparison.Ordinal);
        Assert.Contains("exception ILIKE ? ESCAPE", where, StringComparison.Ordinal);

        // 用户输入的 % 与 _ 必须被转义，否则会变成通配符
        Assert.Equal("%50\\%\\_done%", args[2]);
        Assert.Equal(args[2], args[3]);
    }

    [Fact]
    public void BuildWhere_AttributeUsesQuotedJsonPath()
    {
        var args = new List<object?>();
        var where = LogSqlBuilder.BuildWhere(
            new LogQueryFilters { Attributes = [new AttributeFilter("order.id", AttributeOperator.Eq, "ORD-1")] },
            new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc),
            args);

        // M0 实测：不加引号会被当成嵌套路径，静默返回 NULL
        Assert.Contains("""json_extract_string(attributes, '$."order.id"') = ?""", where, StringComparison.Ordinal);
        Assert.Equal("ORD-1", args[2]);
    }

    [Fact]
    public void BuildWhere_AttributeNeqIncludesNull()
    {
        var args = new List<object?>();
        var where = LogSqlBuilder.BuildWhere(
            new LogQueryFilters { Attributes = [new AttributeFilter("k", AttributeOperator.Neq, "v")] },
            new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc),
            args);

        Assert.Contains("<> ?", where, StringComparison.Ordinal);
        Assert.Contains("IS NULL", where, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildWhere_AttributeExists_HasNoParameter()
    {
        var args = new List<object?>();
        var where = LogSqlBuilder.BuildWhere(
            new LogQueryFilters { Attributes = [new AttributeFilter("k", AttributeOperator.Exists, null)] },
            new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc),
            args);

        Assert.Contains("IS NOT NULL", where, StringComparison.Ordinal);
        Assert.Equal(2, args.Count);
    }

    [Fact]
    public void BuildWhere_RejectsInjectingAttributeKey()
    {
        var args = new List<object?>();

        Assert.Throws<ArgumentException>(() => LogSqlBuilder.BuildWhere(
            new LogQueryFilters { Attributes = [new AttributeFilter("k') OR 1=1 --", AttributeOperator.Eq, "x")] },
            new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc),
            args));
    }

    [Fact]
    public void BuildWhere_Cursor_DescendingUsesLessThan()
    {
        var args = new List<object?>();
        var cursorTime = new DateTime(2026, 12, 13, 10, 30, 0, DateTimeKind.Utc);
        var cursorId = Guid.NewGuid();

        var where = LogSqlBuilder.BuildWhere(
            new LogQueryFilters(),
            new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc),
            args,
            cursorTime,
            cursorId,
            descending: true);

        Assert.Contains("timestamp < ?", where, StringComparison.Ordinal);
        Assert.Contains("log_id < ?", where, StringComparison.Ordinal);
        Assert.Equal(5, args.Count);
    }

    [Fact]
    public void BuildWhere_Cursor_AscendingUsesGreaterThan()
    {
        var args = new List<object?>();

        var where = LogSqlBuilder.BuildWhere(
            new LogQueryFilters(),
            new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc),
            args,
            new DateTime(2026, 12, 13, 10, 30, 0, DateTimeKind.Utc),
            Guid.NewGuid(),
            descending: false);

        Assert.Contains("timestamp > ?", where, StringComparison.Ordinal);
        Assert.Contains("log_id > ?", where, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildListQuery_OrdersAndLimits()
    {
        var sql = LogSqlBuilder.BuildListQuery("SELECT 1", "timestamp >= ?", descending: true);

        Assert.Contains("ORDER BY timestamp DESC, log_id DESC", sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT ?", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildHistogramQuery_CountsErrorsInBucket()
    {
        var sql = LogSqlBuilder.BuildHistogramQuery("SELECT 1", "timestamp >= ?");

        Assert.Contains("floor(epoch_us(timestamp) / ?)", sql, StringComparison.Ordinal);
        Assert.Contains("FILTER (WHERE level IN ('Error', 'Fatal'))", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildFacetQuery_RejectsArbitraryColumn()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => LogSqlBuilder.BuildFacetQuery("SELECT 1", "1=1", "message"));
    }

    [Fact]
    public void EscapeLike_EscapesBackslashPercentUnderscore()
    {
        Assert.Equal("a\\\\b", LogSqlBuilder.EscapeLike("a\\b"));
        Assert.Equal("50\\%", LogSqlBuilder.EscapeLike("50%"));
        Assert.Equal("a\\_b", LogSqlBuilder.EscapeLike("a_b"));
    }
}

public sealed class LogQueryFiltersTests
{
    [Fact]
    public void WithoutFacetDimension_ServiceDropsOnlyServices()
    {
        var filters = new LogQueryFilters
        {
            Services = ["a"],
            Levels = ["Error"],
            Keyword = "kw",
        };

        var stripped = filters.WithoutFacetDimension("service");

        Assert.Empty(stripped.Services);
        Assert.Equal(["Error"], stripped.Levels);
        Assert.Equal("kw", stripped.Keyword);
    }

    [Fact]
    public void WithoutFacetDimension_LevelDropsOnlyLevels()
    {
        var filters = new LogQueryFilters { Services = ["a"], Levels = ["Error"] };

        var stripped = filters.WithoutFacetDimension("level");

        Assert.Equal(["a"], stripped.Services);
        Assert.Empty(stripped.Levels);
    }

    [Fact]
    public void IsEmpty_IsTrueForDefault()
    {
        Assert.True(new LogQueryFilters().IsEmpty);
        Assert.False(new LogQueryFilters { Keyword = "x" }.IsEmpty);
    }
}
