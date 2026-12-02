// What db-assert.mysql compares for a value, and that it never depends on the machine.
//
// These run the helper code the provider EMITS (MysqlHelperProbe), on the value and the type name
// MySqlConnector returns (MysqlRenderCases), with no server. The Docker twin
// (DbAssertMysqlDockerTests) runs the same queries against a real server.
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

namespace Vouchfx.Steps.DbAssert.Mysql.Tests;

[Collection(MysqlPinCollectionDefinition.Name)]
public sealed class DbAssertMysqlRenderingPinTests
{
    private static readonly string[] s_zones = { "UTC", "Asia/Tokyo", "America/New_York" };

    public static IEnumerable<object[]> CultureNames() =>
        MysqlRenderCases.Cultures.Select(c => new object[] { c });

    private static async Task<IReadOnlyList<HelperEvaluation>> EvaluateCasesAsync(
        IReadOnlyList<MysqlRenderCase> cases, CultureInfo culture) =>
        await MysqlHelperProbe.UnderCultureAsync(
            culture,
            () => MysqlHelperProbe.EvaluateAsync(
                cases.Select(c => ((object?)c.Value, c.TypeName, "\u0001 matches nothing")).ToList()));

    [Theory]
    [MemberData(nameof(CultureNames))]
    public async Task IsoTable_ComparesExactlyTheListedText_UnderEachCulture(string cultureName)
    {
        var cases = MysqlRenderCases.IsoTable;

        var evaluations = await EvaluateCasesAsync(cases, MysqlRenderCases.Culture(cultureName));

        for (var i = 0; i < cases.Count; i++)
        {
            Assert.True(
                string.Equals(cases[i].Text, evaluations[i].Actual, StringComparison.Ordinal),
                $"{cases[i].Query} under '{cultureName}': expected '{cases[i].Text}', rendered '{evaluations[i].Actual}'");
        }
    }

    [Theory]
    [MemberData(nameof(CultureNames))]
    public async Task ValidMySqlDateTimeValues_AreWrittenAsTheDateTimeTheyHold_UnderEachCulture(string cultureName)
    {
        var cases = MysqlRenderCases.AllowZeroDateTimeRows;

        var evaluations = await EvaluateCasesAsync(cases, MysqlRenderCases.Culture(cultureName));

        for (var i = 0; i < cases.Count; i++)
        {
            Assert.True(
                string.Equals(cases[i].Text, evaluations[i].Actual, StringComparison.Ordinal),
                $"{cases[i].Query} under '{cultureName}': expected '{cases[i].Text}', rendered '{evaluations[i].Actual}'");
        }
    }

    [Theory]
    [MemberData(nameof(CultureNames))]
    public async Task ZeroDates_KeepTheirOwnText_UnderEachCulture(string cultureName)
    {
        var cases = MysqlRenderCases.ZeroDates;

        var evaluations = await EvaluateCasesAsync(cases, MysqlRenderCases.Culture(cultureName));

        for (var i = 0; i < cases.Count; i++)
        {
            Assert.Equal(cases[i].Text, evaluations[i].Actual);
        }
    }

    [Fact]
    public async Task MySqlDateTimeValues_CompareTheSameText_UnderTheSyntheticCulture()
    {
        var cases = MysqlRenderCases.AllowZeroDateTimeRows.Concat(MysqlRenderCases.ZeroDates).ToList();

        var evaluations = await EvaluateCasesAsync(cases, MysqlHelperProbe.SyntheticCulture());

        for (var i = 0; i < cases.Count; i++)
        {
            Assert.Equal(cases[i].Text, evaluations[i].Actual);
        }
    }

    [Fact]
    public void IsoTable_HasTheThirteenRowsOfTheTableAndTheTwoTimeEdgeRows()
    {
        Assert.Equal(15, MysqlRenderCases.IsoTable.Count);
        Assert.Equal(
            MysqlRenderCases.IsoTable.Count,
            MysqlRenderCases.IsoTable.Select(c => c.Query).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(MysqlRenderCases.IsoTable, c => c.Text == "-00:00:01.5");
        Assert.Contains(MysqlRenderCases.IsoTable, c => c.Text == "00:00:00");
    }

    [Fact]
    public async Task EveryCase_ComparesTheSameText_UnderTheInvariantAndASyntheticCulture()
    {
        var synthetic = MysqlHelperProbe.SyntheticCulture();

        // The synthetic culture must really differ, or this test would pass without testing anything.
        Assert.IsNotType<GregorianCalendar>(synthetic.Calendar);
        Assert.IsNotType<GregorianCalendar>(synthetic.DateTimeFormat.Calendar);
        Assert.Equal("−1,5", (-1.5).ToString(synthetic));
        Assert.NotEqual("2024", new DateTime(2024, 1, 5).ToString("yyyy", synthetic));

        var cases = MysqlRenderCases.IsoTable
            .Concat(MysqlRenderCases.Extras)
            .Concat(MysqlRenderCases.Unchanged)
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
        var evaluations = await EvaluateCasesAsync(MysqlRenderCases.Extras, MysqlRenderCases.Culture(cultureName));

        for (var i = 0; i < MysqlRenderCases.Extras.Count; i++)
        {
            Assert.Equal(MysqlRenderCases.Extras[i].Text, evaluations[i].Actual);
        }
    }

    [Fact]
    public async Task ExtraCases_UnderTheSyntheticCulture_RenderTheListedText()
    {
        var evaluations = await EvaluateCasesAsync(MysqlRenderCases.Extras, MysqlHelperProbe.SyntheticCulture());

        Assert.Equal("1234567.891", evaluations[0].Actual);
        Assert.Equal("1234.5", evaluations[1].Actual);
        Assert.Equal("-1.5", evaluations[2].Actual);
        Assert.Equal("-5", evaluations[3].Actual);
        Assert.All(evaluations.Skip(2).Take(3), e => Assert.Equal('-', e.Actual[0]));
        Assert.Equal("0999-12-31", evaluations[5].Actual);
        Assert.Equal("1E+20", evaluations[6].Actual);
    }

    [Theory]
    [MemberData(nameof(CultureNames))]
    public async Task TypesOutsideTheRewrittenOnes_KeepTheTextTheyComparedBefore(string cultureName)
    {
        var cases = MysqlRenderCases.Unchanged;

        var evaluations = await EvaluateCasesAsync(cases, MysqlRenderCases.Culture(cultureName));

        for (var i = 0; i < cases.Count; i++)
        {
            Assert.Equal(cases[i].Text, evaluations[i].Actual);
        }
    }

    [Fact]
    public async Task SqlNull_IsTheTextNull_ForEveryType()
    {
        var inputs = MysqlRenderCases.IsoTable
            .Concat(MysqlRenderCases.Extras)
            .Concat(MysqlRenderCases.Unchanged)
            .Select(c => ((object?)DBNull.Value, c.TypeName, "null"))
            .ToList();

        var evaluations = await MysqlHelperProbe.EvaluateAsync(inputs);

        Assert.All(evaluations, e => Assert.Equal("null", e.Actual));
    }

    [Fact]
    public async Task ANegativeTimeWithAFraction_KeepsItsSign_AndANegativeTimeBelowOneMicrosecondHasNone()
    {
        var inputs = new (object? Value, string TypeName, string Expected)[]
        {
            (TimeSpan.FromTicks(-15000000), "TIME", "x"),
            (TimeSpan.FromTicks(-1), "TIME", "x"),
            (TimeSpan.FromTicks(-10), "TIME", "x"),
            (TimeSpan.MinValue, "TIME", "x"),
            (TimeSpan.MaxValue, "TIME", "x"),
        };

        var evaluations = await MysqlHelperProbe.UnderCultureAsync(
            MysqlHelperProbe.SyntheticCulture(), () => MysqlHelperProbe.EvaluateAsync(inputs));

        Assert.Equal("-00:00:01.5", evaluations[0].Actual);
        Assert.Equal("00:00:00", evaluations[1].Actual);
        Assert.Equal("-00:00:00.000001", evaluations[2].Actual);
        Assert.Equal("-256204778:48:05.47758", evaluations[3].Actual);
        Assert.Equal("256204778:48:05.47758", evaluations[4].Actual);
    }

    [Theory]
    [InlineData(1L, "2024-01-05 13:45:30")]
    [InlineData(10L, "2024-01-05 13:45:30.000001")]
    [InlineData(100L, "2024-01-05 13:45:30.00001")]
    [InlineData(1000000L, "2024-01-05 13:45:30.1")]
    [InlineData(1200000L, "2024-01-05 13:45:30.12")]
    [InlineData(9999990L, "2024-01-05 13:45:30.999999")]
    [InlineData(9999999L, "2024-01-05 13:45:30.999999")]
    public async Task TheFractionOfADateTime_HasNoTrailingZerosAndAtMostSixDigits(long ticks, string expectedText)
    {
        var value = new DateTime(2024, 1, 5, 13, 45, 30).AddTicks(ticks);

        var evaluation = await MysqlHelperProbe.UnderCultureAsync(
            MysqlHelperProbe.SyntheticCulture(), () => MysqlHelperProbe.EvaluateAsync(value, "DATETIME"));

        Assert.Equal(expectedText, evaluation.Actual);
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
                var __render = typeof(DbAssertMysql_Helpers).GetMethod(
                    "RenderValue", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                Vars["culture-before"] = System.Globalization.CultureInfo.CurrentCulture.Name;
                Vars["rendered"] = (string)__render.Invoke(null, new object?[] { true, "BOOL" })!;
                Vars["culture-after"] = System.Globalization.CultureInfo.CurrentCulture.Name;
            }
            """;
        var compiled = MysqlHelperProbe.CompileHelperProbe(probe);
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        await MysqlHelperProbe.UnderCultureAsync(CultureInfo.GetCultureInfo("cs-CZ"), async () =>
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

        var evaluation = await MysqlHelperProbe.UnderCultureAsync(
            MysqlHelperProbe.SyntheticCulture(), () => MysqlHelperProbe.EvaluateAsync(value, "JSON"));

        Assert.Equal("[1.5, -2.5]", evaluation.Actual);
    }

    [Theory]
    [InlineData("DECIMAL")]
    [InlineData("DATE")]
    [InlineData("DATETIME")]
    [InlineData("TIMESTAMP")]
    [InlineData("TIME")]
    public async Task AValueWhoseClrTypeIsNotTheOneItsTypeNamePromises_IsStillWrittenWithoutTheCulture(string typeName)
    {
        // A defensive path: the driver never does this, but a value must never take the culture in,
        // and must never make the rendering throw.
        var synthetic = MysqlHelperProbe.SyntheticCulture();

        var evaluation = await MysqlHelperProbe.UnderCultureAsync(
            synthetic, () => MysqlHelperProbe.EvaluateAsync(-1.5d, typeName));

        Assert.Equal("-1.5", evaluation.Actual);
    }

    private static readonly string[] s_dateAndTimeTypes = { "DATE", "TIME", "DATETIME", "TIMESTAMP" };

    public static IEnumerable<object[]> DateAndTimeQueries() =>
        MysqlRenderCases.IsoTable
            .Where(c => s_dateAndTimeTypes.Contains(c.TypeName, StringComparer.Ordinal))
            .Select(c => new object[] { c.Query });

    [Theory]
    [MemberData(nameof(DateAndTimeQueries))]
    public async Task RenderedText_DoesNotDependOnTheProcessTimeZone(string query)
    {
        var rendered = MysqlRenderCases.IsoTable.Single(c => string.Equals(c.Query, query, StringComparison.Ordinal));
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
                texts.Add((await MysqlHelperProbe.UnderCultureAsync(
                    CultureInfo.InvariantCulture,
                    () => MysqlHelperProbe.EvaluateAsync(rendered.Value, rendered.TypeName))).Actual);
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
}
