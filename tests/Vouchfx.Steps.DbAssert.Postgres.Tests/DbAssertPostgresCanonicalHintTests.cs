// The hint a db-assert.postgres column mismatch carries when the expected text is not in the
// canonical form of the column's type (date, time, timetz, timestamp, timestamptz, numeric).
//
// The hint is decided from the expected text alone: text that is not in the canonical form gets a
// hint naming the form and the actual value in it; text that is canonical but a different value does
// not. SQL NULL and every other type never get one. The observation otherwise keeps its keys
// (column, expected, actual). These run the REAL emitted step against the wire fake (no Docker).
using System.Text.Json;
using Vouchfx.Engine.Abstractions;
using Xunit;

namespace Vouchfx.Steps.DbAssert.Postgres.Tests;

[Collection(PostgresPinCollectionDefinition.Name)]
public sealed class DbAssertPostgresCanonicalHintTests : IClassFixture<PostgresWireFakeFixture>
{
    private readonly PostgresWireFakeFixture _fixture;

    public DbAssertPostgresCanonicalHintTests(PostgresWireFakeFixture fixture) => _fixture = fixture;

    private async Task<JsonElement> FailObservationAsync(string caseName, string expected)
    {
        var outcome = await PostgresStepHarness.CompiledFor(PostgresRenderCases.Find(caseName)).RunAsync(
            _fixture.ConnectionString(),
            new Dictionary<string, string>(StringComparer.Ordinal) { ["expected"] = expected });

        Assert.True(outcome.Verdict == Verdict.Fail, $"expected '{expected}' must fail; observed {outcome.Verdict}: {outcome.Observation}");
        using var document = JsonDocument.Parse(outcome.Observation!);
        var root = document.RootElement.Clone();
        Assert.Equal("v", root.GetProperty("column").GetString());
        Assert.Equal(expected, root.GetProperty("expected").GetString());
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
        var observation = await FailObservationAsync("date / single-digit day and month", "1/5/2024 12:00:00 AM");

        Assert.Equal("2024-01-05", observation.GetProperty("actual").GetString());
        Assert.Contains("2024-01-05", HintOf(observation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Date_ExpectedInTheOldCsCzText_FailsWithTheSameHint()
    {
        var enUs = HintOf(await FailObservationAsync("date / single-digit day and month", "1/5/2024 12:00:00 AM"));

        var observation = await FailObservationAsync("date / single-digit day and month", "05.01.2024 0:00:00");

        Assert.Equal("2024-01-05", observation.GetProperty("actual").GetString());
        Assert.Equal(enUs, HintOf(observation));
    }

    [Fact]
    public async Task Numeric_ExpectedWithADecimalComma_FailsWithAHintCarryingTheCanonicalText()
    {
        var observation = await FailObservationAsync("numeric / trailing zeros", "12,3400");

        Assert.Equal("12.3400", observation.GetProperty("actual").GetString());
        Assert.Contains("12.3400", HintOf(observation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Date_ExpectedInCanonicalFormButAnotherDay_FailsWithoutAHint()
    {
        var observation = await FailObservationAsync("date / single-digit day and month", "2024-01-06");

        Assert.Equal("2024-01-05", observation.GetProperty("actual").GetString());
        AssertNoHint(observation);
    }

    [Fact]
    public async Task SqlNull_ComparedWithNonCanonicalText_FailsWithActualNullAndNoHint()
    {
        var observation = await FailObservationAsync("date / NULL", "1/5/2024 12:00:00 AM");

        Assert.Equal("null", observation.GetProperty("actual").GetString());
        AssertNoHint(observation);
    }

    [Fact]
    public async Task Boolean_Mismatch_FailsWithoutAHint()
    {
        var observation = await FailObservationAsync("boolean / true", "true");

        Assert.Equal("True", observation.GetProperty("actual").GetString());
        AssertNoHint(observation);
    }

    [Theory]
    [InlineData("time / zero time of day", "00:00:00.000000", true)]
    [InlineData("time / fractional seconds", "13:45:30.1234560", true)]
    [InlineData("time / fractional seconds", "1:45:30 PM", true)]
    [InlineData("time / fractional seconds", "13:45:30.12345", false)]
    [InlineData("time with time zone / fractional seconds, +02", "01/02/0001 13:45:30 +02:00", true)]
    [InlineData("time with time zone / fractional seconds, +02", "13:45:30.123456+02:00", true)]
    [InlineData("time with time zone / fractional seconds, +02", "13:45:30.123456+03", false)]
    [InlineData("time with time zone / offset with minutes, +05:30", "13:45:30+05:45", false)]
    [InlineData("timestamp / fractional seconds", "01/05/2024 13:45:30", true)]
    [InlineData("timestamp / fractional seconds", "2024-01-05T13:45:30.123456", true)]
    [InlineData("timestamp / fractional seconds", "2024-01-05 13:45:30.12345", false)]
    [InlineData("timestamp with time zone / fractional seconds, +02", "2024-01-05 13:45:30.123456+02", true)]
    [InlineData("timestamp with time zone / fractional seconds, +02", "2024-01-05 11:45:30.123456", true)]
    [InlineData("timestamp with time zone / fractional seconds, +02", "2024-01-05 11:45:30.12345+00", false)]
    [InlineData("date / single-digit day and month", "2024-02-30", true)]
    [InlineData("numeric / trailing zeros", "1,234.5", true)]
    [InlineData("numeric / trailing zeros", "12.34", false)]
    [InlineData("numeric / negative fraction", "-.5000", true)]
    [InlineData("numeric / trailing zeros", "012.3400", true)]
    [InlineData("numeric / trailing zeros", "00012.3400", true)]
    [InlineData("numeric / trailing zeros", "-0", true)]
    [InlineData("numeric / trailing zeros", "-0.00", true)]
    [InlineData("numeric / trailing zeros", "0", false)]
    [InlineData("numeric / trailing zeros", "0.5", false)]
    [InlineData("numeric / trailing zeros", "-0.5", false)]
    [InlineData("numeric / trailing zeros", "-0.0001", false)]
    [InlineData("numeric / trailing zeros", "-", true)]
    [InlineData("numeric / trailing zeros", "1.", true)]
    [InlineData("numeric / trailing zeros", "1.2x", true)]
    [InlineData("timestamp(3) / fractional seconds", "01/05/2024 13:45:30", true)]
    [InlineData("timestamp(3) / fractional seconds", "2024-01-05 13:45:30.120", true)]
    [InlineData("timestamp(3) / fractional seconds", "2024-01-05 13:45:30.12", false)]
    [InlineData("timestamp with time zone(0) / UTC instant, +02", "01/05/2024 11:45:30", true)]
    [InlineData("timestamp with time zone(0) / UTC instant, +02", "2024-01-05 11:45:31+00", false)]
    [InlineData("time(2) / fractional seconds", "13:45:30.1200000", true)]
    [InlineData("time(2) / fractional seconds", "13:45:30.13", false)]
    [InlineData("time with time zone(1) / fractional seconds, +02", "01/02/0001 13:45:30 +02:00", true)]
    [InlineData("time with time zone(1) / fractional seconds, +02", "13:45:30.2+02", false)]
    [InlineData("numeric(10,2) / scale 2", "12,50", true)]
    [InlineData("numeric(10,2) / scale 2", "12.5", false)]
    [InlineData("time with time zone / zero time of day, UTC", "24:00:00+00", true)]
    [InlineData("time with time zone / zero time of day, UTC", "00:00:01+00", false)]
    [InlineData("time / zero time of day", "24:00:00", false)]
    public async Task Hint_IsAddedExactlyWhenTheExpectedTextIsNotInCanonicalForm(string caseName, string expected, bool hinted)
    {
        var observation = await FailObservationAsync(caseName, expected);
        var actual = observation.GetProperty("actual").GetString()!;

        if (hinted)
        {
            Assert.Contains(actual, HintOf(observation), StringComparison.Ordinal);
        }
        else
        {
            AssertNoHint(observation);
        }
    }

    [Fact]
    public async Task Hint_ForADate_IsThisText()
    {
        var observation = await FailObservationAsync("date / single-digit day and month", "1/5/2024 12:00:00 AM");

        Assert.Equal(
            "The expected text is not written the way db-assert.postgres compares a date value: YYYY-MM-DD, " +
            "whatever the machine's culture. Written that way, the actual value is 2024-01-05.",
            HintOf(observation));
    }

    [Fact]
    public async Task Numeric_DeclaredWithAPrecision_FailsWithAHintThatNamesTheTypeWithoutItsModifier()
    {
        var observation = await FailObservationAsync("numeric(10,2) / scale 2", "12,50");

        Assert.Equal("12.50", observation.GetProperty("actual").GetString());
        var hint = HintOf(observation);
        Assert.Contains("12.50", hint, StringComparison.Ordinal);
        Assert.Contains("compares a numeric value:", hint, StringComparison.Ordinal);
        Assert.DoesNotContain("(", hint, StringComparison.Ordinal);
        Assert.DoesNotContain("10", hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TimestampDeclaredWithAPrecision_FailsWithAHintThatNamesTheBaseType()
    {
        var observation = await FailObservationAsync("timestamp(3) / fractional seconds", "01/05/2024 13:45:30");

        Assert.Equal("2024-01-05 13:45:30.123", observation.GetProperty("actual").GetString());
        var hint = HintOf(observation);
        Assert.Contains("compares a timestamp without time zone value:", hint, StringComparison.Ordinal);
        Assert.Contains("2024-01-05 13:45:30.123", hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TimeTz_ExpectedAtTwentyFourHundred_FailsWithAHintStatingTheActualValue()
    {
        // The driver reads 24:00:00+00 as 00:00:00+00, so 24:00:00+00 never matches; it is not the
        // canonical text of a timetz, and the hint states the value the step compared.
        var observation = await FailObservationAsync("time with time zone / zero time of day, UTC", "24:00:00+00");

        Assert.Equal("00:00:00+00", observation.GetProperty("actual").GetString());
        Assert.Contains("the actual value is 00:00:00+00.", HintOf(observation), StringComparison.Ordinal);
    }
}
