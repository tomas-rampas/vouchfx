// The hint a db-assert.mysql column mismatch carries when the expected text is not in the canonical
// form of the column's type (DATE, TIME, DATETIME, TIMESTAMP, DECIMAL).
//
// The hint is decided from the expected text alone: text that is not in the canonical form gets a hint
// naming the form and the actual value in it; text that is canonical but a different value does not.
// SQL NULL and every unlisted type (tinyint(1), floating point, integers, characters) never get one. The
// observation otherwise keeps its keys (column, expected, actual). These run the helper code the provider
// EMITS (MysqlHelperProbe).
using System.Text.Json;
using Xunit;

namespace Vouchfx.Steps.DbAssert.Mysql.Tests;

[Collection(MysqlPinCollectionDefinition.Name)]
public sealed class DbAssertMysqlCanonicalHintTests
{
    private static readonly DateTime s_clock = new(2024, 1, 5, 13, 45, 30, DateTimeKind.Unspecified);

    private static async Task<JsonElement> MismatchAsync(object? value, string typeName, string expected, string actual)
    {
        var evaluation = await MysqlHelperProbe.EvaluateAsync(value, typeName, expected);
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
        var observation = await MismatchAsync(new DateTime(2024, 1, 5), "DATE", "1/5/2024 12:00:00 AM", "2024-01-05");

        Assert.Contains("2024-01-05", HintOf(observation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Date_ExpectedInTheOldCsCzText_FailsWithTheSameHint()
    {
        var enUs = HintOf(await MismatchAsync(new DateTime(2024, 1, 5), "DATE", "1/5/2024 12:00:00 AM", "2024-01-05"));

        var observation = await MismatchAsync(new DateTime(2024, 1, 5), "DATE", "05.01.2024 0:00:00", "2024-01-05");

        Assert.Equal(enUs, HintOf(observation));
        Assert.Contains("2024-01-05", enUs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DateTime6_ExpectedWithTrailingZerosInTheFraction_FailsWithAHintCarryingTheCanonicalText()
    {
        var observation = await MismatchAsync(
            s_clock.AddTicks(1200000), "DATETIME", "2024-01-05 13:45:30.120000", "2024-01-05 13:45:30.12");

        Assert.Contains("2024-01-05 13:45:30.12", HintOf(observation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Time_BeyondTwentyFourHours_ExpectedInTheClrText_FailsWithAHintCarryingTheMysqlText()
    {
        var observation = await MismatchAsync(TimeSpan.FromHours(25), "TIME", "1.01:00:00", "25:00:00");

        Assert.Contains("25:00:00", HintOf(observation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Decimal_ExpectedWithADecimalComma_FailsWithAHintCarryingTheCanonicalText()
    {
        var observation = await MismatchAsync(12.3400m, "DECIMAL", "12,3400", "12.3400");

        Assert.Contains("12.3400", HintOf(observation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExpectedTextNotCanonical_WhenTheActualValueIsNotCanonicalEither_FailsWithoutAHint()
    {
        // A CLR type that does not match the type name falls back to the invariant text, which is not in
        // the canonical form of a TIME: there is no canonical text to show, so no hint.
        var observation = await MismatchAsync(-1.5d, "TIME", "1:30", "-1.5");

        AssertNoHint(observation);
    }

    [Fact]
    public async Task ValidMySqlDateTimeDate_ExpectedInTheOldText_FailsWithAHintCarryingTheCanonicalText()
    {
        var value = new MySqlConnector.MySqlDateTime(new DateTime(2024, 1, 5));

        var observation = await MismatchAsync(value, "DATE", "1/5/2024 12:00:00 AM", "2024-01-05");

        Assert.Contains("2024-01-05", HintOf(observation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ZeroMySqlDateTime_ExpectedInNonCanonicalText_FailsWithoutAHintAndWithoutThrowing()
    {
        var value = new MySqlConnector.MySqlDateTime(0, 0, 0, 0, 0, 0, 0);

        var observation = await MismatchAsync(value, "DATE", "1/5/2024 12:00:00 AM", "0000-00-00");

        AssertNoHint(observation);
    }

    [Fact]
    public async Task Date_ExpectedInCanonicalFormButAnotherDay_FailsWithoutAHint()
    {
        var observation = await MismatchAsync(new DateTime(2024, 1, 5), "DATE", "2024-01-06", "2024-01-05");

        AssertNoHint(observation);
    }

    [Fact]
    public async Task Decimal_ExpectedWithFewerDecimalPlaces_FailsWithTheActualTextAndNoHint()
    {
        // 12.34 is in canonical form (for another scale), so it is simply a different value.
        var observation = await MismatchAsync(12.3400m, "DECIMAL", "12.34", "12.3400");

        AssertNoHint(observation);
    }

    [Theory]
    [InlineData("DATE")]
    [InlineData("TIME")]
    [InlineData("DATETIME")]
    [InlineData("TIMESTAMP")]
    [InlineData("DECIMAL")]
    public async Task SqlNull_ComparedWithNonCanonicalText_FailsWithActualNullAndNoHint(string typeName)
    {
        var observation = await MismatchAsync(DBNull.Value, typeName, "1/5/2024 12:00:00 AM", "null");

        AssertNoHint(observation);
    }

    public static IEnumerable<object[]> UnlistedTypes()
    {
        yield return new object[] { true, "BOOL", "1", "True" };
        yield return new object[] { 1UL, "BIT", "True", "1" };
        yield return new object[] { 2024, "YEAR", "24", "2024" };
        yield return new object[] { 1234567.891d, "DOUBLE", "1234567,891", "1234567.891" };
        yield return new object[] { 1234.5f, "FLOAT", "1234,5", "1234.5" };
        yield return new object[] { 42, "INT", "42,0", "42" };
        yield return new object[] { "abc", "VARCHAR", "1/5/2024", "abc" };
        yield return new object[] { "{\"a\": 1}", "JSON", "1/5/2024", "{\"a\": 1}" };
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
        yield return new object[] { "DATE", "2024-02-30", true };
        yield return new object[] { "DATE", "2024-1-6", true };
        yield return new object[] { "DATE", "2024-01-06", false };
        yield return new object[] { "TIME", "13:45:30.120000", true };
        yield return new object[] { "TIME", "13:45:30.1234560", true };
        yield return new object[] { "TIME", "13:45:30.1234567", true };
        yield return new object[] { "TIME", "1:45:30 PM", true };
        yield return new object[] { "TIME", "1.01:00:00", true };
        yield return new object[] { "TIME", "5:00:00", true };
        yield return new object[] { "TIME", "-0:30:00", true };
        yield return new object[] { "TIME", "-00:00:00", true };
        yield return new object[] { "TIME", "-00:00:00.000", true };
        yield return new object[] { "TIME", "0025:00:00", true };
        yield return new object[] { "TIME", "025:00:00", true };
        yield return new object[] { "TIME", "839:00:00", true };
        yield return new object[] { "TIME", "13:60:00", true };
        yield return new object[] { "TIME", "13:45:60", true };
        yield return new object[] { "TIME", "−01:30:00", true };
        yield return new object[] { "TIME", "13:45:30.", true };
        yield return new object[] { "TIME", "13:45:30.123457", false };
        yield return new object[] { "TIME", "13:45:31", false };
        yield return new object[] { "TIME", "25:00:00", false };
        yield return new object[] { "TIME", "100:00:00", false };
        yield return new object[] { "TIME", "838:59:59", false };
        yield return new object[] { "TIME", "-838:59:59", false };
        yield return new object[] { "TIME", "-00:00:01.5", false };
        yield return new object[] { "TIME", "00:00:00", false };
        yield return new object[] { "DATETIME", "2024-01-05T13:45:30", true };
        yield return new object[] { "DATETIME", "2024-01-05", true };
        yield return new object[] { "DATETIME", "01/05/2024 13:45:30", true };
        yield return new object[] { "DATETIME", "2024-01-05 24:00:00", true };
        yield return new object[] { "DATETIME", "2024-01-05 13:45", true };
        yield return new object[] { "DATETIME", "2024-01-05 13:45:30.1234560", true };
        yield return new object[] { "DATETIME", "2024-01-05 13:45:30.1234567", true };
        yield return new object[] { "DATETIME", "2024-01-05 13:45:30.", true };
        yield return new object[] { "DATETIME", "2024-01-05 1:45:30", true };
        yield return new object[] { "DATETIME", "2024-01-05 13:45:30.12", false };
        yield return new object[] { "DATETIME", "2024-01-05 13:45:31", false };
        yield return new object[] { "TIMESTAMP", "2024-01-05 13:45:30.123450", true };
        yield return new object[] { "TIMESTAMP", "2024-01-05 13:45:30.123456", false };
        yield return new object[] { "TIMESTAMP", "5.1.2024 13:45:30", true };
        yield return new object[] { "DECIMAL", "-0.0000", true };
        yield return new object[] { "DECIMAL", "-0", true };
        yield return new object[] { "DECIMAL", "12,3400", true };
        yield return new object[] { "DECIMAL", "1,234.5", true };
        yield return new object[] { "DECIMAL", "−12.34", true };
        yield return new object[] { "DECIMAL", "012.34", true };
        yield return new object[] { "DECIMAL", "12.", true };
        yield return new object[] { "DECIMAL", "12.3x", true };
        yield return new object[] { "DECIMAL", "", true };
        yield return new object[] { "DECIMAL", "12.34", false };
        yield return new object[] { "DECIMAL", "-12", false };
        yield return new object[] { "DECIMAL", "0.5", false };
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
        "DATE" => (new DateTime(2024, 1, 5), "2024-01-05"),
        "TIME" => (new TimeSpan(13, 45, 30) + TimeSpan.FromTicks(1234560), "13:45:30.123456"),
        "DATETIME" => (s_clock.AddTicks(1230000), "2024-01-05 13:45:30.123"),
        "TIMESTAMP" => (s_clock.AddTicks(1234560), "2024-01-05 13:45:30.123456"),
        _ => (12.3400m, "12.3400"),
    };

    [Fact]
    public async Task AValueWhoseClrTypeIsNotTheOneItsTypeNamePromises_NeverMakesTheObservationThrow()
    {
        // The mismatch observation is built outside the read's try: it must never throw, and a hint
        // that cannot be worked out is left out.
        var odd = new (object? Value, string TypeName)[]
        {
            ("text", "DATE"),
            (42, "TIMESTAMP"),
            (new byte[] { 1, 2 }, "DECIMAL"),
            (new DateTime(2024, 1, 5), "DECIMAL"),
            (-1.5d, "TIME"),
            (new TimeSpan(-1, 0, 0), "DATETIME"),
            (TimeSpan.MinValue, "TIME"),
            (TimeSpan.MaxValue, "TIME"),
            (DateTime.MinValue, "DATE"),
            (DateTime.MaxValue, "DATETIME"),
        };

        foreach (var (value, typeName) in odd)
        {
            var evaluation = await MysqlHelperProbe.EvaluateAsync(value, typeName, "1/5/2024 12:00:00 AM");
            using var document = JsonDocument.Parse(evaluation.Mismatch);
            Assert.Equal("v", document.RootElement.GetProperty("column").GetString());
        }
    }
}
