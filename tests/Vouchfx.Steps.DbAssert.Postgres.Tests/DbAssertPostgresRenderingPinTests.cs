// Pins what db-assert.postgres compares and reports for PostgreSQL date/time and other
// "driver-rendered" column types on Npgsql 8.0.9, so that a later driver major shows exactly what
// it changes (the dependency update policy holds Npgsql above 8 for this reason).
//
// The emitted helper reads each column with the non-generic reader.GetValue and compares the text
// RenderValue makes of it ordinally with the suite's expect.row text. That text never depends on the
// process culture: date/time types and numeric are written as psql writes them in the ISO date
// style, everything else with the invariant culture. These tests run the REAL emitted step against
// a loopback fake of the PostgreSQL wire protocol (no Docker), returning binary-format values
// encoded as the server encodes them. Their Docker-backed twin
// (DbAssertPostgresRenderingPinDockerTests) runs the same matrix against a real server.
//
// What is pinned is TODAY'S behaviour, including behaviour that is arguably a defect. Those are
// listed once, as R3, in the header of PostgresRenderCases.cs, and every test here that pins one
// carries [Trait("pins", "defect")]. Do not "fix" an expectation here without deciding that the
// engine's behaviour is meant to change. A value whose read throws has no compared text: its matrix
// row asserts the step's unreadable-value Fail instead (PostgresStepHarness.AssertRenderingAsync).
using System.Globalization;
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Compilation;
using Xunit;

namespace Vouchfx.Steps.DbAssert.Postgres.Tests;

/// <summary>Starts the wire fake with every rendering case's canned row.</summary>
public sealed class PostgresWireFakeFixture : IDisposable
{
    private readonly PostgresWireFake _fake;

    public PostgresWireFakeFixture()
    {
        var results = PostgresRenderCases.All.ToDictionary(
            c => c.Sql,
            c => (IReadOnlyList<FakeColumn>?)new[] { new FakeColumn("v", c.Oid, c.Binary(), c.TypeModifier) },
            StringComparer.Ordinal);
        foreach (var (sql, column) in PostgresRenderCases.ExtraResults)
        {
            results[sql] = new[] { column };
        }

        _fake = new PostgresWireFake(sql => results.TryGetValue(sql, out var row) ? row : null);
    }

    internal PostgresWireFake Fake => _fake;

    /// <summary>
    /// Connection string for the fake. Pooling is off so every run opens a fresh connection (and so
    /// sends a startup message); "NoTypeLoading" skips the pg_type catalogue query the fake does not
    /// answer. Neither changes how a value is read or rendered.
    /// </summary>
    public string ConnectionString(string extra = "") =>
        $"Host=127.0.0.1;Port={_fake.Port};Username=u;Password=p;Database=d;Pooling=false;" +
        "SSL Mode=Disable;Server Compatibility Mode=NoTypeLoading" + extra;

    public void Dispose() => _fake.Dispose();
}

[Collection(PostgresPinCollectionDefinition.Name)]
public sealed class DbAssertPostgresRenderingPinTests : IClassFixture<PostgresWireFakeFixture>
{
    private static readonly short[] s_binary = { 1 };

    private static readonly string[] s_otherCultures = { "en-US", "cs-CZ", string.Empty };

    public static IEnumerable<object[]> IsoTableByCultureTheory() => PostgresRenderCases.IsoTableByCultureTheory();

    private readonly PostgresWireFakeFixture _fixture;

    public DbAssertPostgresRenderingPinTests(PostgresWireFakeFixture fixture) => _fixture = fixture;

    public static IEnumerable<object[]> CaseTheory() => PostgresRenderCases.Theory();

    public static IEnumerable<object[]> CaseByCultureTheory() =>
        PostgresRenderCases.All.SelectMany(c =>
            PostgresRenderCases.Cultures.Select(culture => new object[] { c.ToString(), culture }));

    [Fact]
    public void Cultures_UsedByThePins_AreBackedByGlobalizationData()
    {
        // The per-culture literals below need real culture data. Under invariant-globalization mode
        // (DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1, or no ICU) every culture formats like the
        // invariant culture and this assertion names the cause instead of a confusing text diff.
        Assert.Equal(",", CultureInfo.GetCultureInfo("cs-CZ").NumberFormat.NumberDecimalSeparator);
        Assert.Equal("dd/MM/yyyy", CultureInfo.GetCultureInfo("en-GB").DateTimeFormat.ShortDatePattern);
    }

    [Theory]
    [MemberData(nameof(CaseTheory))]
    public async Task ClrType_ReturnedByNpgsql8_IsPinned(string caseName)
    {
        await PostgresStepHarness.AssertClrTypeAsync(PostgresRenderCases.Find(caseName), _fixture.ConnectionString());
    }

    [Theory]
    [MemberData(nameof(CaseByCultureTheory))]
    public async Task RenderedText_UnderEachCulture_IsPinned(string caseName, string culture)
    {
        await PostgresStepHarness.AssertRenderingAsync(PostgresRenderCases.Find(caseName), culture, _fixture.ConnectionString());
    }

    [Fact]
    public async Task Npgsql_RequestsBinaryFormat_ForEveryResultColumn()
    {
        // The fake only speaks binary; this proves Npgsql asked for it (so the cases above exercise the
        // binary decode path a real server's rows take) rather than silently falling back to text.
        var renderCase = PostgresRenderCases.All[0];
        await PostgresStepHarness.RenderedAsync(renderCase, _fixture.ConnectionString());

        Assert.All(_fixture.Fake.ResultFormats, formats => Assert.Equal(s_binary, formats));
    }

    [Fact]
    public async Task CultureIndependence_ASuiteWrittenUnderOneCulture_PassesUnderAnother()
    {
        // The text an author copies from a run under en-GB is the text the step compares under every
        // other culture, so an expect.row written on one machine passes on another.
        var date = PostgresRenderCases.Find("date / single-digit day and month");
        var connection = _fixture.ConnectionString();
        var step = PostgresStepHarness.CompiledFor(date);

        var enGb = await PostgresStepHarness.UnderCultureAsync(
            "en-GB", () => PostgresStepHarness.RenderedAsync(date, connection));
        Assert.Equal("2024-01-05", enGb);

        foreach (var other in s_otherCultures)
        {
            var underOther = await PostgresStepHarness.UnderCultureAsync(other, () => step.RunAsync(
                connection, new Dictionary<string, string>(StringComparer.Ordinal) { ["expected"] = enGb }));
            Assert.True(
                underOther.Verdict == Verdict.Pass,
                $"Under culture '{other}' the text '{enGb}' written under en-GB was expected to pass; " +
                $"observed {underOther.Verdict}: {underOther.Observation}");
        }

        var underSynthetic = await PostgresStepHarness.UnderCultureAsync(PostgresStepHarness.SyntheticCulture(), () => step.RunAsync(
            connection, new Dictionary<string, string>(StringComparer.Ordinal) { ["expected"] = enGb }));
        Assert.True(
            underSynthetic.Verdict == Verdict.Pass,
            $"Under the synthetic culture the text '{enGb}' was expected to pass; observed {underSynthetic.Verdict}: {underSynthetic.Observation}");
    }

    [Fact]
    public async Task RangeRendering_RestoresTheCallersCulture_AfterTheSwapToInvariant()
    {
        // A range is not IFormattable, so RenderValue runs its ToString() under the invariant culture
        // and must put the previous culture back. The test calls the emitted helper's private
        // RenderValue synchronously from the script body and records the culture before the call
        // and after it. Checking CurrentCulture after RunAsync returns would pass either way: the
        // step's async method hands its caller the caller's own culture back.
        const string probe = """
            {
                var __render = typeof(DbAssertPostgres_Helpers).GetMethod(
                    "RenderValue", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                var __range = new NpgsqlTypes.NpgsqlRange<System.DateTime>(
                    new System.DateTime(2024, 1, 5), true, new System.DateTime(2024, 1, 7), false);
                Vars["culture-before"] = System.Globalization.CultureInfo.CurrentCulture.Name;
                Vars["rendered"] = (string)__render.Invoke(null, new object?[] { __range, "daterange" })!;
                Vars["culture-after"] = System.Globalization.CultureInfo.CurrentCulture.Name;
            }
            """;
        var compiled = PostgresStepHarness.CompileHelperProbe(probe);
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        await PostgresStepHarness.UnderCultureAsync("cs-CZ", async () =>
        {
            await RoslynScriptCompiler.RunIsolatedAsync(compiled, new ScriptGlobalVariables(vars));
            return 0;
        });

        // The script ran under cs-CZ, where the range's own text would use dd.MM.yyyy dates.
        Assert.Equal("cs-CZ", vars["culture-before"]);
        // The swap happened: the text is the invariant one.
        Assert.Equal("[01/05/2024 00:00:00,01/07/2024 00:00:00)", vars["rendered"]);
        // The restore happened.
        Assert.Equal("cs-CZ", vars["culture-after"]);
    }

    [Fact]
    public async Task FractionalSeconds_AreCompared_SoADifferentMicrosecondValueFails()
    {
        // Two timestamps that differ only in their microseconds compare as different text, so the
        // expect.row written for one fails for the other.
        var first = PostgresRenderCases.Find("timestamp / fractional seconds");
        var connection = _fixture.ConnectionString();
        var text = await PostgresStepHarness.RenderedAsync(first, connection);
        Assert.Equal("2024-01-05 13:45:30.123456", text);

        var otherText = await PostgresStepHarness.RenderedAsync(PostgresRenderCases.TimestampOtherMicrosecondsSql, connection);
        Assert.Equal("2024-01-05 13:45:30.654321", otherText);
        Assert.NotEqual(text, otherText);

        var other = await PostgresStepHarness.CompiledForQuery(PostgresRenderCases.TimestampOtherMicrosecondsSql).RunAsync(
            connection, new Dictionary<string, string>(StringComparer.Ordinal) { ["expected"] = text });
        Assert.True(
            other.Verdict == Verdict.Fail,
            $"'{text}' was expected to FAIL for the value 530865 microseconds later; observed {other.Verdict}: {other.Observation}");
    }

    [Theory]
    [MemberData(nameof(IsoTableByCultureTheory))]
    public async Task IsoTable_ComparesExactlyTheListedText_UnderEachCulture(string query, string text, string culture)
    {
        // The table of compared text, row by row, under en-US, en-GB, cs-CZ and the invariant culture:
        // the step reports exactly this text, and this text passes.
        var renderCase = PostgresRenderCases.ForQuery(query);
        Assert.Equal(text, renderCase.RenderedUnder(culture));
        var connection = _fixture.ConnectionString();

        var actual = await PostgresStepHarness.UnderCultureAsync(
            culture, () => PostgresStepHarness.RenderedAsync(renderCase, connection));
        Assert.Equal(text, actual);

        var exact = await PostgresStepHarness.UnderCultureAsync(culture, () => PostgresStepHarness.CompiledFor(renderCase).RunAsync(
            connection, new Dictionary<string, string>(StringComparer.Ordinal) { ["expected"] = text }));
        Assert.Equal(Verdict.Pass, exact.Verdict);
    }

    [Fact]
    public async Task EveryCase_ComparesTheSameText_UnderTheInvariantAndASyntheticCulture()
    {
        // No compared text depends on the culture, for any type in the matrix: the synthetic culture
        // changes every separator, the negative sign and the AM/PM designators, and nothing moves.
        var connection = _fixture.ConnectionString();
        var synthetic = PostgresStepHarness.SyntheticCulture();
        Assert.Equal("−1,5", (-1.5).ToString(synthetic));

        foreach (var renderCase in PostgresRenderCases.All)
        {
            if (renderCase.ReadThrows)
            {
                continue; // No compared text under any culture: the step fails with unreadableValue.
            }

            var invariant = await PostgresStepHarness.UnderCultureAsync(
                string.Empty, () => PostgresStepHarness.RenderedAsync(renderCase, connection));
            var underSynthetic = await PostgresStepHarness.UnderCultureAsync(
                synthetic, () => PostgresStepHarness.RenderedAsync(renderCase, connection));
            Assert.True(
                string.Equals(invariant, underSynthetic, StringComparison.Ordinal),
                $"{renderCase}: invariant '{invariant}', synthetic '{underSynthetic}'");
        }
    }

    [Theory]
    [InlineData("'-1.5'::float8", "-1.5")]
    [InlineData("'-5'::int4", "-5")]
    [InlineData("'[-10,-5)'::int8range", "[-10,-5)")]
    [InlineData("'[-10,-5)'::int4range", "[-10,-5)")]
    public async Task NegativeNumbers_UseTheAsciiHyphenMinus_UnderTheSyntheticCulture(string query, string expected)
    {
        var renderCase = PostgresRenderCases.ForQuery(query);

        var actual = await PostgresStepHarness.UnderCultureAsync(
            PostgresStepHarness.SyntheticCulture(),
            () => PostgresStepHarness.RenderedAsync(renderCase, _fixture.ConnectionString()));

        Assert.Equal(expected, actual);
    }

    [Fact]
    [Trait("pins", "defect")]
    public async Task ByteaAndArrays_RenderAsClrTypeNames_TheirContentIsNeverCompared()
    {
        // The recorded DEFECT R3: the text is the CLR type name, so two byteas with different content
        // satisfy the same expect.row, and an array's elements never appear in it.
        var connection = _fixture.ConnectionString();
        var expectations = new[]
        {
            (PostgresRenderCases.Find("bytea / value").Sql, "System.Byte[]"),
            (PostgresRenderCases.ByteaOtherContentSql, "System.Byte[]"),
            (PostgresRenderCases.Find("integer[] / value").Sql, "System.Int32[]"),
        };

        foreach (var (sql, text) in expectations)
        {
            var outcome = await PostgresStepHarness.CompiledForQuery(sql).RunAsync(
                connection, new Dictionary<string, string>(StringComparer.Ordinal) { ["expected"] = text });
            Assert.True(
                outcome.Verdict == Verdict.Pass,
                $"'{text}' was expected to pass for {sql}; observed {outcome.Verdict}: {outcome.Observation}");
        }
    }

    [Fact]
    public async Task TimeTz_Text_HasNoDatePart()
    {
        // A time with time zone is read as a DateTimeOffset on 0001-01-02; the compared text is the
        // time and the offset only, which is PostgreSQL's own spelling, so that spelling passes.
        var timeTz = PostgresRenderCases.Find("time with time zone / fractional seconds, +02");
        var connection = _fixture.ConnectionString();

        var actual = await PostgresStepHarness.RenderedAsync(timeTz, connection);
        Assert.Equal("13:45:30.123456+02", actual);
        Assert.DoesNotContain("0001", actual, StringComparison.Ordinal);
        Assert.DoesNotContain("/", actual, StringComparison.Ordinal);

        var outcome = await PostgresStepHarness.CompiledFor(timeTz).RunAsync(
            connection, new Dictionary<string, string>(StringComparer.Ordinal) { ["expected"] = "13:45:30.123456+02" });
        Assert.True(
            outcome.Verdict == Verdict.Pass,
            $"The server's own spelling was expected to pass; observed {outcome.Verdict}: {outcome.Observation}");
    }

    [Fact]
    public async Task CultureDependence_MeasuredFromRealRenders_IsNone()
    {
        // Which pinned types vary with culture, computed from what the step actually reports under
        // each culture, so a change that let a culture back into a type's text would show up here
        // instead of leaving a table to agree with itself. There are none.
        var connection = _fixture.ConnectionString();
        var dependent = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var renderCase in PostgresRenderCases.All)
        {
            if (renderCase.ReadThrows)
            {
                continue; // No compared text under any culture: the step fails with unreadableValue.
            }

            var texts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var culture in PostgresRenderCases.Cultures)
            {
                texts.Add(PostgresStepHarness.NormaliseSpaces(await PostgresStepHarness.UnderCultureAsync(
                    culture, () => PostgresStepHarness.RenderedAsync(renderCase, connection))));
            }

            if (texts.Count > 1)
            {
                dependent.Add(renderCase.Type);
            }
        }

        Assert.Empty(dependent);
    }
}

/// <summary>
/// One serial collection for the pin tests that mutate process-wide state (current culture, the
/// TZ environment variable) or start containers, so they cannot interleave with each other.
/// </summary>
[CollectionDefinition(Name)]
public sealed class PostgresPinCollectionDefinition
{
    public const string Name = "db-assert-postgres-npgsql-pins";
}
