// The hint a db-assert.sqlserver column mismatch carries when the expected text is not in the
// canonical form of the column's type (date, time, datetime, smalldatetime, datetime2, datetimeoffset,
// decimal, numeric, money, smallmoney).
//
// The hint is decided from the expected text alone: text that is not in the canonical form gets a hint
// naming the form and the actual value in it; text that is canonical but a different value does not.
// SQL NULL, bit, floating-point and sql_variant never get one. The observation otherwise keeps its keys
// (column, expected, actual). These run the helper code the provider EMITS (SqlServerHelperProbe).
using System.Text.Json;
using Xunit;

namespace Vouchfx.Steps.DbAssert.SqlServer.Tests;

[Collection(SqlServerPinCollectionDefinition.Name)]
public sealed class DbAssertSqlServerCanonicalHintTests
{
    private static readonly DateTime s_clock = new(2024, 1, 5, 13, 45, 30, DateTimeKind.Unspecified);

    private static async Task<JsonElement> MismatchAsync(object? value, string typeName, string expected, string actual)
    {
        var evaluation = await SqlServerHelperProbe.EvaluateAsync(value, typeName, expected);
        using var document = JsonDocument.Parse(evaluation.Mismatch);
        var root = document.RootElement.Clone();
        Assert.Equal("v", root.GetProperty("column").GetString());
        Assert.Equal(expected, root.GetProperty("expected").GetString());
        Assert.Equal(actual, root.GetProperty("actual").GetString());
        return root;
    }

    private static string HintOf(JsonElement observation)
    {
        Assert.True(observation.TryGetProperty("hint", out var hint), $"the observation has no hint: {observation.GetRawText()}");
        Assert.Equal(JsonValueKind.String, hint.ValueKind);
        var text = hint.GetString()!;
        Assert.All(text, ch => Assert.True(ch < 128, $"non-ASCII character U+{(int)ch:X4} in the hint"));
        return text;
    }

    private static void AssertNoHint(JsonElement observation) =>
        Assert.False(observation.TryGetProperty("hint", out _), $"the observation must have no hint: {observation.GetRawText()}");

    [Fact]
    public async Task Date_ExpectedInTheOldEnUsText_FailsWithAHintCarryingTheCanonicalText()
    {
        var observation = await MismatchAsync(new DateTime(2024, 1, 5), "date", "1/5/2024 12:00:00 AM", "2024-01-05");

        Assert.Contains("2024-01-05", HintOf(observation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Date_ExpectedInTheOldCsCzText_FailsWithTheSameHint()
    {
        var enUs = HintOf(await MismatchAsync(new DateTime(2024, 1, 5), "date", "1/5/2024 12:00:00 AM", "2024-01-05"));

        var observation = await MismatchAsync(new DateTime(2024, 1, 5), "date", "05.01.2024 0:00:00", "2024-01-05");

        Assert.Equal(enUs, HintOf(observation));
        Assert.Contains("2024-01-05", enUs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Datetime2_ExpectedWithTrailingZerosInTheFraction_FailsWithAHintCarryingTheCanonicalText()
    {
        var observation = await MismatchAsync(
            s_clock.AddTicks(5000000), "datetime2", "2024-01-05 13:45:30.5000000", "2024-01-05 13:45:30.5");

        Assert.Contains("2024-01-05 13:45:30.5", HintOf(observation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Decimal_ExpectedWithADecimalComma_FailsWithAHintCarryingTheCanonicalText()
    {
        var observation = await MismatchAsync(12.3400m, "decimal", "12,3400", "12.3400");

        Assert.Contains("12.3400", HintOf(observation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Date_ExpectedInCanonicalFormButAnotherDay_FailsWithoutAHint()
    {
        var observation = await MismatchAsync(new DateTime(2024, 1, 5), "date", "2024-01-06", "2024-01-05");

        AssertNoHint(observation);
    }

    [Fact]
    public async Task Decimal_ExpectedWithFewerDecimalPlaces_FailsWithTheActualTextAndNoHint()
    {
        // 12.34 is in canonical form (for another scale), so it is simply a different value.
        var observation = await MismatchAsync(12.3400m, "decimal", "12.34", "12.3400");

        AssertNoHint(observation);
    }

    [Theory]
    [InlineData("date")]
    [InlineData("time")]
    [InlineData("datetime")]
    [InlineData("smalldatetime")]
    [InlineData("datetime2")]
    [InlineData("datetimeoffset")]
    [InlineData("decimal")]
    [InlineData("numeric")]
    [InlineData("money")]
    [InlineData("smallmoney")]
    public async Task SqlNull_ComparedWithNonCanonicalText_FailsWithActualNullAndNoHint(string typeName)
    {
        var observation = await MismatchAsync(DBNull.Value, typeName, "1/5/2024 12:00:00 AM", "null");

        AssertNoHint(observation);
    }

    public static IEnumerable<object[]> UnlistedTypes()
    {
        yield return new object[] { true, "bit", "1", "True" };
        yield return new object[] { 1234567.891d, "float", "1234567,891", "1234567.891" };
        yield return new object[] { 1234.5f, "real", "1234,5", "1234.5" };
        yield return new object[] { new DateTime(2024, 1, 5), "sql_variant", "1/5/2024 12:00:00 AM", "2024-01-05 00:00:00" };
        yield return new object[] { 42, "int", "42,0", "42" };
        yield return new object[] { "abc", "varchar", "1/5/2024", "abc" };
    }

    [Theory]
    [MemberData(nameof(UnlistedTypes))]
    public async Task AMismatchOnAnUnlistedType_FailsWithoutAHint(object value, string typeName, string expected, string actual)
    {
        var observation = await MismatchAsync(value, typeName, expected, actual);

        AssertNoHint(observation);
    }

    public static IEnumerable<object[]> CanonicalityRows()
    {
        // type, expected text, whether it is NOT canonical (so a hint is expected)
        yield return new object[] { "date", "2024-02-30", true };
        yield return new object[] { "date", "2024-01-06", false };
        yield return new object[] { "time", "13:45:30.5000000", true };
        yield return new object[] { "time", "1:45:30 PM", true };
        yield return new object[] { "time", "13:45:30.12345678", true };
        yield return new object[] { "time", "24:00:00", true };
        yield return new object[] { "time", "13:45:30.1234567", false };
        yield return new object[] { "time", "13:45:31", false };
        yield return new object[] { "datetime", "2024-01-05T13:45:30", true };
        yield return new object[] { "datetime", "01/05/2024 13:45:30", true };
        yield return new object[] { "datetime", "2024-01-05 13:45:30.12", false };
        yield return new object[] { "smalldatetime", "2024-01-05 13:45", true };
        yield return new object[] { "smalldatetime", "2024-01-05 13:46:00", false };
        yield return new object[] { "datetime2", "2024-01-05 13:45:30.12345670", true };
        yield return new object[] { "datetime2", "2024-01-05 13:45:30.1234567", false };
        yield return new object[] { "datetimeoffset", "2024-01-05 13:45:30.1234567 +02", true };
        yield return new object[] { "datetimeoffset", "2024-01-05 13:45:30.1234567 +0200", true };
        yield return new object[] { "datetimeoffset", "2024-01-05 13:45:30.1234567+02:00", true };
        yield return new object[] { "datetimeoffset", "2024-01-05 13:45:30.1234567 -00:00", true };
        yield return new object[] { "datetimeoffset", "01/05/2024 13:45:30 +02:00", true };
        yield return new object[] { "datetimeoffset", "2024-01-05 13:45:30.1234567 +03:00", false };
        yield return new object[] { "datetimeoffset", "2024-01-05 13:45:30 -05:30", false };
        yield return new object[] { "datetimeoffset", "2024-01-05 13:45:30 +14:00", false };
        yield return new object[] { "datetimeoffset", "2024-01-05 13:45:30 +14:30", true };
        yield return new object[] { "datetimeoffset", "2024-01-05 13:45:30 +05:60", true };
        yield return new object[] { "datetimeoffset", "2024-01-05 13:45:30 +15:00", true };
        yield return new object[] { "decimal", "-0.0000", true };
        yield return new object[] { "decimal", "12,3400", true };
        yield return new object[] { "decimal", "1,234.5", true };
        yield return new object[] { "decimal", "−12.34", true };
        yield return new object[] { "decimal", "012.34", true };
        yield return new object[] { "decimal", "12.", true };
        yield return new object[] { "decimal", "12.34", false };
        yield return new object[] { "decimal", "-12", false };
        yield return new object[] { "money", "$12.34", true };
        yield return new object[] { "smallmoney", "12.3", false };
        yield return new object[] { "numeric", "12 34", true };
    }

    [Theory]
    [MemberData(nameof(CanonicalityRows))]
    public async Task TheHintAppears_OnlyWhenTheExpectedTextIsNotInCanonicalForm(string typeName, string expected, bool hintExpected)
    {
        var (value, actual) = ValueFor(typeName);

        var observation = await MismatchAsync(value, typeName, expected, actual);

        if (hintExpected)
        {
            Assert.Contains(actual, HintOf(observation), StringComparison.Ordinal);
        }
        else
        {
            AssertNoHint(observation);
        }
    }

    private static (object Value, string Actual) ValueFor(string typeName) => typeName switch
    {
        "date" => (new DateTime(2024, 1, 5), "2024-01-05"),
        "time" => (new TimeSpan(13, 45, 30) + TimeSpan.FromTicks(1234567), "13:45:30.1234567"),
        "datetime" => (s_clock.AddTicks(1230000), "2024-01-05 13:45:30.123"),
        "smalldatetime" => (new DateTime(2024, 1, 5, 13, 45, 0), "2024-01-05 13:45:00"),
        "datetime2" => (s_clock.AddTicks(5000000), "2024-01-05 13:45:30.5"),
        "datetimeoffset" => (new DateTimeOffset(s_clock.AddTicks(1234567), TimeSpan.FromHours(2)), "2024-01-05 13:45:30.1234567 +02:00"),
        _ => (12.3400m, "12.3400"),
    };

    [Fact]
    public async Task AValueWhoseClrTypeIsNotTheOneItsTypeNamePromises_NeverMakesTheObservationThrow()
    {
        // The mismatch observation is built outside the read's try: it must never throw, and a hint
        // that cannot be worked out is left out.
        var odd = new (object? Value, string TypeName)[]
        {
            ("text", "date"),
            (42, "datetimeoffset"),
            (new byte[] { 1, 2 }, "decimal"),
            (new DateTime(2024, 1, 5), "decimal"),
            (-1.5d, "time"),
            (new TimeSpan(-1, 0, 0), "time"),
            (TimeSpan.FromDays(2), "time"),
        };

        foreach (var (value, typeName) in odd)
        {
            var evaluation = await SqlServerHelperProbe.EvaluateAsync(value, typeName, "1/5/2024 12:00:00 AM");
            using var document = JsonDocument.Parse(evaluation.Mismatch);
            Assert.Equal("v", document.RootElement.GetProperty("column").GetString());
        }
    }
}
