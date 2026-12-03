// What db-assert.sqlserver compares for a value, and that it never depends on the machine.
//
// These run the helper code the provider EMITS (SqlServerHelperProbe), on the value and the type name
// Microsoft.Data.SqlClient returns (SqlServerRenderCases), with no server. The Docker twin
// (DbAssertSqlServerDockerTests) runs the same queries against a real server.
//
//   - Canonical text: the date, time and exact-numeric rows compare exactly the listed ISO text
//     under en-US, en-GB, cs-CZ and the invariant culture.
//   - No compared text depends on the culture: the same cases under a synthetic culture whose every
//     separator, negative sign, AM/PM designator and calendar differ give the same text.
//   - No compared text depends on the process time zone (TZ).
//   - Types outside the rewritten ones keep the text they compared before.
using System.Globalization;
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Compilation;
using Xunit;

namespace Vouchfx.Steps.DbAssert.SqlServer.Tests;

[Collection(SqlServerPinCollectionDefinition.Name)]
public sealed class DbAssertSqlServerRenderingPinTests
{
    private static readonly string[] s_zones = { "UTC", "Asia/Tokyo", "America/New_York" };

    public static IEnumerable<object[]> CultureNames() =>
        SqlServerRenderCases.Cultures.Select(c => new object[] { c });

    private static async Task<IReadOnlyList<HelperEvaluation>> EvaluateCasesAsync(
        IReadOnlyList<SqlServerRenderCase> cases, CultureInfo culture) =>
        await SqlServerHelperProbe.UnderCultureAsync(
            culture,
            () => SqlServerHelperProbe.EvaluateAsync(
                cases.Select(c => ((object?)c.Value, c.TypeName, "\u0001 matches nothing")).ToList()));

    [Theory]
    [MemberData(nameof(CultureNames))]
    public async Task IsoTable_ComparesExactlyTheListedText_UnderEachCulture(string cultureName)
    {
        var cases = SqlServerRenderCases.IsoTable;

        var evaluations = await EvaluateCasesAsync(cases, SqlServerRenderCases.Culture(cultureName));

        for (var i = 0; i < cases.Count; i++)
        {
            Assert.True(
                string.Equals(cases[i].Text, evaluations[i].Actual, StringComparison.Ordinal),
                $"{cases[i].Query} under '{cultureName}': expected '{cases[i].Text}', rendered '{evaluations[i].Actual}'");
        }
    }

    [Fact]
    public void IsoTable_HasTheSixteenRowsOfTheTableAndTheTwoPrecisionRows()
    {
        Assert.Equal(18, SqlServerRenderCases.IsoTable.Count);
        Assert.Equal(
            SqlServerRenderCases.IsoTable.Count,
            SqlServerRenderCases.IsoTable.Select(c => c.Query).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task EveryCase_ComparesTheSameText_UnderTheInvariantAndASyntheticCulture()
    {
        var synthetic = SqlServerHelperProbe.SyntheticCulture();

        // The synthetic culture must really differ, or this test would pass without testing anything.
        Assert.IsNotType<GregorianCalendar>(synthetic.Calendar);
        Assert.IsNotType<GregorianCalendar>(synthetic.DateTimeFormat.Calendar);
        Assert.Equal("−1,5", (-1.5).ToString(synthetic));
        Assert.NotEqual("2024", new DateTime(2024, 1, 5).ToString("yyyy", synthetic));

        var cases = SqlServerRenderCases.IsoTable
            .Concat(SqlServerRenderCases.Extras)
            .Concat(SqlServerRenderCases.Unchanged)
            .ToList();

        var invariant = await EvaluateCasesAsync(cases, CultureInfo.InvariantCulture);
        var underSynthetic = await EvaluateCasesAsync(cases, synthetic);

        for (var i = 0; i < cases.Count; i++)
        {
            Assert.True(
                string.Equals(invariant[i].Actual, underSynthetic[i].Actual, StringComparison.Ordinal),
                $"{cases[i].Query}: invariant '{invariant[i].Actual}', synthetic '{underSynthetic[i].Actual}'");
        }
    }

    [Theory]
    [MemberData(nameof(CultureNames))]
    public async Task FloatingPointAndNegativeNumbers_UseTheAsciiRoundTripText_UnderEachCulture(string cultureName)
    {
        var evaluations = await EvaluateCasesAsync(SqlServerRenderCases.Extras, SqlServerRenderCases.Culture(cultureName));

        for (var i = 0; i < SqlServerRenderCases.Extras.Count; i++)
        {
            Assert.Equal(SqlServerRenderCases.Extras[i].Text, evaluations[i].Actual);
        }
    }

    [Fact]
    public async Task ExtraCases_UnderTheSyntheticCulture_RenderTheListedText()
    {
        var evaluations = await EvaluateCasesAsync(SqlServerRenderCases.Extras, SqlServerHelperProbe.SyntheticCulture());

        Assert.Equal("1234567.891", evaluations[0].Actual);
        Assert.Equal("1234.5", evaluations[1].Actual);
        Assert.Equal("-1.5", evaluations[2].Actual);
        Assert.Equal("-5", evaluations[3].Actual);
        Assert.Equal("2024-01-05 00:00:00", evaluations[4].Actual);
        Assert.Equal("2024-01-05 13:45:30.5 +02:00", evaluations[5].Actual);
        Assert.Equal("13:45:30.5", evaluations[6].Actual);
        Assert.All(evaluations.Skip(2).Take(2), e => Assert.Equal('-', e.Actual[0]));
    }

    [Theory]
    [MemberData(nameof(CultureNames))]
    public async Task TypesOutsideTheRewrittenOnes_KeepTheTextTheyComparedBefore(string cultureName)
    {
        var cases = SqlServerRenderCases.Unchanged;

        var evaluations = await EvaluateCasesAsync(cases, SqlServerRenderCases.Culture(cultureName));

        for (var i = 0; i < cases.Count; i++)
        {
            Assert.Equal(cases[i].Text, evaluations[i].Actual);
        }
    }

    [Fact]
    public async Task SqlNull_IsTheTextNull_ForEveryType()
    {
        var inputs = SqlServerRenderCases.IsoTable
            .Concat(SqlServerRenderCases.Extras)
            .Select(c => ((object?)DBNull.Value, c.TypeName, "null"))
            .ToList();

        var evaluations = await SqlServerHelperProbe.EvaluateAsync(inputs);

        Assert.All(evaluations, e => Assert.Equal("null", e.Actual));
    }

    [Fact]
    public async Task ADateTimeInASqlVariant_IsWrittenAsADateAndATime_WhateverTheCulture()
    {
        var value = new DateTime(2024, 1, 5, 13, 45, 30).AddTicks(1230000);

        var invariant = await SqlServerHelperProbe.UnderCultureAsync(
            CultureInfo.InvariantCulture, () => SqlServerHelperProbe.EvaluateAsync(value, "sql_variant"));
        var synthetic = await SqlServerHelperProbe.UnderCultureAsync(
            SqlServerHelperProbe.SyntheticCulture(), () => SqlServerHelperProbe.EvaluateAsync(value, "sql_variant"));

        Assert.Equal("2024-01-05 13:45:30.123", invariant.Actual);
        Assert.Equal(invariant.Actual, synthetic.Actual);
    }

    [Fact]
    public async Task ATimeSpanOfTwoDays_IsWrittenInTheInvariantForm()
    {
        var evaluation = await SqlServerHelperProbe.UnderCultureAsync(
            SqlServerHelperProbe.SyntheticCulture(), () => SqlServerHelperProbe.EvaluateAsync(TimeSpan.FromDays(2), "time"));

        Assert.Equal("2.00:00:00", evaluation.Actual);
    }

    [Fact]
    public async Task ATimeSpanOfOneDay_IsWrittenInTheInvariantForm()
    {
        var evaluation = await SqlServerHelperProbe.UnderCultureAsync(
            SqlServerHelperProbe.SyntheticCulture(), () => SqlServerHelperProbe.EvaluateAsync(TimeSpan.FromDays(1), "time"));

        Assert.Equal("1.00:00:00", evaluation.Actual);
    }

    [Fact]
    public async Task ANegativeTimeSpan_IsWrittenInTheInvariantForm()
    {
        var evaluation = await SqlServerHelperProbe.UnderCultureAsync(
            SqlServerHelperProbe.SyntheticCulture(), () => SqlServerHelperProbe.EvaluateAsync(new TimeSpan(-1, -30, 0), "time"));

        Assert.Equal("-01:30:00", evaluation.Actual);
    }

    [Fact]
    public async Task TwoVariantOffsetsThatDifferOnlyInFractionalSeconds_AreWrittenAsDifferentText()
    {
        var whole = new DateTimeOffset(2024, 1, 5, 13, 45, 30, TimeSpan.FromHours(2));

        var first = await SqlServerHelperProbe.EvaluateAsync(whole, "sql_variant");
        var second = await SqlServerHelperProbe.EvaluateAsync(whole.AddTicks(5000000), "sql_variant");

        Assert.Equal("2024-01-05 13:45:30 +02:00", first.Actual);
        Assert.Equal("2024-01-05 13:45:30.5 +02:00", second.Actual);
        Assert.NotEqual(first.Actual, second.Actual);
    }

    [Fact]
    public async Task RenderingAValueThatIsNotFormattable_RestoresTheCallersCulture_AfterTheSwapToInvariant()
    {
        // A bool is not IFormattable, so RenderValue runs its ToString() under the invariant culture
        // and must put the previous culture back. The probe calls the emitted helper's private
        // RenderValue synchronously from the script body and records the culture before the call and
        // after it. Checking CurrentCulture after RunIsolatedAsync returns would pass either way: the
        // async flow hands its caller the caller's own culture back.
        const string probe = """
            {
                var __render = typeof(DbAssertSqlServer_Helpers).GetMethod(
                    "RenderValue", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                Vars["culture-before"] = System.Globalization.CultureInfo.CurrentCulture.Name;
                Vars["rendered"] = (string)__render.Invoke(null, new object?[] { true, "bit" })!;
                Vars["culture-after"] = System.Globalization.CultureInfo.CurrentCulture.Name;
            }
            """;
        var compiled = SqlServerHelperProbe.CompileHelperProbe(probe);
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        await SqlServerHelperProbe.UnderCultureAsync(CultureInfo.GetCultureInfo("cs-CZ"), async () =>
        {
            await RoslynScriptCompiler.RunIsolatedAsync(compiled, new ScriptGlobalVariables(vars));
            return 0;
        });

        Assert.Equal("cs-CZ", vars["culture-before"]);
        Assert.Equal("True", vars["rendered"]);
        Assert.Equal("cs-CZ", vars["culture-after"]);
    }

    [Fact]
    public async Task AValueThatIsNotFormattable_IsWrittenWithoutTheCulture()
    {
        var value = new KeyValuePair<double, double>(1.5, -2.5);

        var evaluation = await SqlServerHelperProbe.UnderCultureAsync(
            SqlServerHelperProbe.SyntheticCulture(), () => SqlServerHelperProbe.EvaluateAsync(value, "sql_variant"));

        Assert.Equal("[1.5, -2.5]", evaluation.Actual);
    }

    [Fact]
    public async Task AValueWhoseClrTypeIsNotTheOneItsTypeNamePromises_IsStillWrittenWithoutTheCulture()
    {
        // A defensive path: the driver never does this, but a value must never take the culture in.
        var synthetic = SqlServerHelperProbe.SyntheticCulture();

        var evaluation = await SqlServerHelperProbe.UnderCultureAsync(
            synthetic, () => SqlServerHelperProbe.EvaluateAsync(-1.5d, "decimal"));

        Assert.Equal("-1.5", evaluation.Actual);
    }

    private static readonly string[] s_dateAndTimeTypes = { "date", "time", "datetime", "smalldatetime", "datetime2", "datetimeoffset" };

    public static IEnumerable<object[]> DateAndTimeQueries() =>
        SqlServerRenderCases.IsoTable
            .Where(c => s_dateAndTimeTypes.Contains(c.TypeName, StringComparer.Ordinal))
            .Select(c => new object[] { c.Query });

    [Theory]
    [MemberData(nameof(DateAndTimeQueries))]
    public async Task RenderedText_DoesNotDependOnTheProcessTimeZone(string query)
    {
        var rendered = SqlServerRenderCases.IsoTable.Single(c => string.Equals(c.Query, query, StringComparison.Ordinal));
        var originalTz = Environment.GetEnvironmentVariable("TZ");
        try
        {
            var texts = new List<string>();
            var zones = new List<string>();
            foreach (var tz in s_zones)
            {
                Environment.SetEnvironmentVariable("TZ", tz);
                TimeZoneInfo.ClearCachedData();
                zones.Add(TimeZoneInfo.Local.BaseUtcOffset.ToString("c", CultureInfo.InvariantCulture));
                texts.Add((await SqlServerHelperProbe.UnderCultureAsync(
                    CultureInfo.InvariantCulture,
                    () => SqlServerHelperProbe.EvaluateAsync(rendered.Value, rendered.TypeName))).Actual);
            }

            // The TZ variable is honoured on Unix only; on Windows the three runs share one zone and the
            // independence below is trivially true there, so only insist the zones moved where they can.
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(3, zones.Distinct(StringComparer.Ordinal).Count());
            }

            Assert.Single(texts.Distinct(StringComparer.Ordinal));
            Assert.Equal(rendered.Text, texts[0]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TZ", originalTz);
            TimeZoneInfo.ClearCachedData();
        }
    }

    [Fact]
    public async Task ADatetimeoffset_IsNeverConvertedToTheLocalZone()
    {
        var originalTz = Environment.GetEnvironmentVariable("TZ");
        try
        {
            Environment.SetEnvironmentVariable("TZ", "Asia/Tokyo");
            TimeZoneInfo.ClearCachedData();
            var value = new DateTimeOffset(2024, 1, 5, 13, 45, 30, new TimeSpan(-5, -30, 0));

            var evaluation = await SqlServerHelperProbe.EvaluateAsync(value, "datetimeoffset");

            Assert.Equal("2024-01-05 13:45:30 -05:30", evaluation.Actual);

            var variant = await SqlServerHelperProbe.EvaluateAsync(value, "sql_variant");

            Assert.Equal("2024-01-05 13:45:30 -05:30", variant.Actual);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TZ", originalTz);
            TimeZoneInfo.ClearCachedData();
        }
    }
}
