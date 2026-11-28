// A db-assert.postgres step must never pass without comparing something real: a column the result
// does not have, a value the driver cannot read, and a query that returns no row while expect.row is
// declared are each a Fail that says what was missing. SQL NULL still compares as "null".
//
// These run the REAL emitted step (provider.Emit -> CsxAssembler -> Roslyn -> RunIsolatedAsync)
// against the loopback wire fake, so they run in the non-Docker lanes. The MySQL and SQL Server
// helpers carry the same statements from the column read to the comparison (asserted at emit level
// by DbAssertHelperReadPathIdentityTests in Vouchfx.Engine.Compilation.Tests), so these tests prove
// the behaviour for all three; their Docker classes add a real-server check of each case.
using System.Text.Json;
using Vouchfx.Engine.Abstractions;
using Xunit;

namespace Vouchfx.Steps.DbAssert.Postgres.Tests;

/// <summary>Starts a wire fake that knows the queries the false-pass tests run.</summary>
public sealed class PostgresFalsePassFakeFixture : IDisposable
{
    /// <summary>One row, one int4 column <c>v</c> holding 1.</summary>
    public const string OneRowSql = "SELECT 1 AS v";

    /// <summary>The same column description as <see cref="OneRowSql"/>, and no row.</summary>
    public const string ZeroRowSql = "SELECT 1 AS v WHERE 1 = 0";

    private readonly PostgresWireFake _fake;

    public PostgresFalsePassFakeFixture()
    {
        var oneInt = new[] { new FakeColumn("v", PgBinary.OidInt4, PgBinary.Int4(1)) };
        var results = new Dictionary<string, IReadOnlyList<FakeColumn>>(StringComparer.Ordinal)
        {
            [OneRowSql] = oneInt,
            [ZeroRowSql] = oneInt,
        };
        foreach (var renderCase in PostgresRenderCases.All)
        {
            results[renderCase.Sql] = new[] { new FakeColumn("v", renderCase.Oid, renderCase.Binary(), renderCase.TypeModifier) };
        }

        _fake = new PostgresWireFake(
            sql => results.TryGetValue(sql, out var row) ? row : null,
            sql => sql == ZeroRowSql ? 0 : 1);
    }

    /// <summary>Connection string for the fake (the same settings as <see cref="PostgresWireFakeFixture.ConnectionString"/>).</summary>
    public string ConnectionString() =>
        $"Host=127.0.0.1;Port={_fake.Port};Username=u;Password=p;Database=d;Pooling=false;" +
        "SSL Mode=Disable;Server Compatibility Mode=NoTypeLoading";

    public void Dispose() => _fake.Dispose();
}

public sealed class DbAssertPostgresFalsePassTests : IClassFixture<PostgresFalsePassFakeFixture>
{
    private readonly PostgresFalsePassFakeFixture _fixture;

    public DbAssertPostgresFalsePassTests(PostgresFalsePassFakeFixture fixture) => _fixture = fixture;

    private static Dictionary<string, string> Row(string column, string expected) =>
        new(StringComparer.Ordinal) { [column] = expected };

    private static void AssertMissingColumn(StepOutcome outcome, string column, string expected, params string[] resultColumns)
    {
        Assert.True(
            outcome.Verdict == Verdict.Fail,
            $"A column the result does not have must fail; observed {outcome.Verdict}: {outcome.Observation}");
        Assert.Contains(column, outcome.Observation!, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(outcome.Observation!);
        var root = document.RootElement;
        Assert.False(root.TryGetProperty("actual", out _), "A missing column has no compared text.");
        var missing = root.GetProperty("missingColumn");
        Assert.Equal(column, missing.GetProperty("column").GetString());
        Assert.Equal(expected, missing.GetProperty("expected").GetString());
        Assert.Equal(resultColumns, missing.GetProperty("resultColumns").EnumerateArray().Select(e => e.GetString()!).ToArray());
    }

    private static void AssertNoRow(StepOutcome outcome, params string[] expectedColumns)
    {
        Assert.True(
            outcome.Verdict == Verdict.Fail,
            $"expect.row over zero rows must fail; observed {outcome.Verdict}: {outcome.Observation}");
        using var document = JsonDocument.Parse(outcome.Observation!);
        var noRow = document.RootElement.GetProperty("noRow");
        Assert.Equal(0, noRow.GetProperty("rowCount").GetInt32());
        Assert.Equal(expectedColumns, noRow.GetProperty("expectedColumns").EnumerateArray().Select(e => e.GetString()!).ToArray());
    }

    // ── A column the result does not have ────────────────────────────────────

    [Theory]
    [InlineData("null")]
    [InlineData("1")]
    public async Task MisspeltColumn_FailsWhateverIsExpected_AndNamesTheMissingAndThePresentColumns(string expected)
    {
        // "vv" is not a column of the result, whose only column is "v". Before this fix the read's
        // exception became the text "null", so expect "null" passed.
        var step = PostgresStepHarness.Compile("misspelt", PostgresFalsePassFakeFixture.OneRowSql, Row("vv", expected));

        var outcome = await step.RunAsync(_fixture.ConnectionString());

        AssertMissingColumn(outcome, "vv", expected, "v");
    }

    // ── A value the driver cannot read ───────────────────────────────────────

    [Fact]
    public async Task UnreadableValue_IntervalWithMonths_FailsForExpectedNull_NamingTheColumnAndTheExceptionType()
    {
        // Npgsql 8 cannot hand back an interval with a months part through the non-generic read; that
        // exception used to become the text "null", so expect "null" passed for a value that is not NULL.
        var withMonths = PostgresRenderCases.Find("interval / months, days and time");
        Assert.Equal("SELECT '1 mon 2 days 03:04:05'::interval AS v", withMonths.Sql);
        var step = PostgresStepHarness.Compile("unreadable", withMonths.Sql, Row("v", "null"));

        var outcome = await step.RunAsync(_fixture.ConnectionString());

        PostgresStepHarness.AssertUnreadableValue(outcome, "v", "null", typeof(InvalidCastException));
        Assert.Contains("InvalidCastException", outcome.Observation!, StringComparison.Ordinal);
    }

    // ── SQL NULL still compares as "null" ────────────────────────────────────

    [Fact]
    public async Task SqlNull_InEveryNullRowOfTheMatrix_StillPassesExpectedNull()
    {
        var nullRows = PostgresRenderCases.All.Where(c => c.Label == "NULL").ToList();
        Assert.NotEmpty(nullRows);

        foreach (var renderCase in nullRows)
        {
            var outcome = await PostgresStepHarness.CompiledFor(renderCase).RunAsync(
                _fixture.ConnectionString(), new Dictionary<string, string>(StringComparer.Ordinal) { ["expected"] = "null" });
            Assert.True(
                outcome.Verdict == Verdict.Pass,
                $"{renderCase}: SQL NULL with expected \"null\" must pass; observed {outcome.Verdict}: {outcome.Observation}");
        }
    }

    // ── No row returned ──────────────────────────────────────────────────────

    [Fact]
    public async Task ZeroRows_WithExpectRowAndNoRowCount_IsAFailThatSaysNoRowWasReturned()
    {
        // Before this fix the column expectations were only evaluated inside the row loop, so with no
        // row they were never checked: this step PASSED with observation {"rowCount":0}.
        var step = PostgresStepHarness.Compile(
            "zero-rows", PostgresFalsePassFakeFixture.ZeroRowSql, Row("v", "1"));

        var outcome = await step.RunAsync(_fixture.ConnectionString());

        AssertNoRow(outcome, "v");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ZeroRows_WithExpectRowAndARowCount_IsTheNoRowFail_WhichTakesPrecedence(int rowCount)
    {
        // rowCount 0 is satisfied and rowCount 1 is not; either way the no-row observation is reported.
        var step = PostgresStepHarness.Compile(
            "zero-rows-count", PostgresFalsePassFakeFixture.ZeroRowSql, Row("v", "1"), expectRowCount: rowCount);

        var outcome = await step.RunAsync(_fixture.ConnectionString());

        AssertNoRow(outcome, "v");
    }

    [Fact]
    public async Task ZeroRows_WithRowCountZeroAndNoExpectRow_StillPasses()
    {
        var step = PostgresStepHarness.Compile(
            "zero-rows-ok", PostgresFalsePassFakeFixture.ZeroRowSql, expectRow: null, expectRowCount: 0);

        var outcome = await step.RunAsync(_fixture.ConnectionString());

        Assert.Equal(Verdict.Pass, outcome.Verdict);
        Assert.Equal("{\"rowCount\":0}", outcome.Observation);
    }

    // ── verifyMode: RETRY ────────────────────────────────────────────────────

    [Fact]
    public async Task Retry_OverZeroRowsForTheWholeBudget_NeverPasses_AndEveryAttemptIsANonPass()
    {
        var step = PostgresStepHarness.CompileRetry(
            "retry-zero-rows", PostgresFalsePassFakeFixture.ZeroRowSql, Row("v", "1"), timeoutMs: 2000, pollIntervalMs: 50);

        var (outcome, attempts) = await step.RunWithAttemptsAsync(_fixture.ConnectionString());

        // The budget runs out with every attempt failing: Inconclusive, after polling continued.
        Assert.Equal(Verdict.Inconclusive, outcome.Verdict);
        Assert.True(attempts.Count >= 2, $"expected at least 2 attempts, got {attempts.Count}");
        Assert.All(attempts, attempt =>
        {
            Assert.NotEqual(Verdict.Pass, attempt.Verdict);
            Assert.Contains("\"noRow\"", attempt.Observation!, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Retry_WithAMisspeltColumn_NeverPassesAtTheEndOfTheBudget_AndEveryAttemptIsANonPass()
    {
        var step = PostgresStepHarness.CompileRetry(
            "retry-misspelt", PostgresFalsePassFakeFixture.OneRowSql, Row("vv", "null"), timeoutMs: 2000, pollIntervalMs: 50);

        var (outcome, attempts) = await step.RunWithAttemptsAsync(_fixture.ConnectionString());

        // The budget runs out with every attempt failing: Inconclusive, after polling continued.
        Assert.Equal(Verdict.Inconclusive, outcome.Verdict);
        Assert.True(attempts.Count >= 2, $"expected at least 2 attempts, got {attempts.Count}");
        Assert.All(attempts, attempt =>
        {
            Assert.NotEqual(Verdict.Pass, attempt.Verdict);
            Assert.Contains("\"missingColumn\"", attempt.Observation!, StringComparison.Ordinal);
        });
    }

    // ── Column-name matching stays the driver's ──────────────────────────────

    [Fact]
    public async Task ExpectRowKey_DifferingOnlyInCase_KeepsTheDriversOwnColumnMatching()
    {
        // Npgsql resolves a column name exactly first and then case-insensitively, so key "V" finds
        // result column "v". That is the driver's lookup and the helper does not add its own: the step
        // PASSED on the branch point before the helper was changed (observed, not assumed) and passes here.
        var step = PostgresStepHarness.Compile(
            "case-key", PostgresFalsePassFakeFixture.OneRowSql, Row("V", "1"));

        var outcome = await step.RunAsync(_fixture.ConnectionString());

        Assert.True(
            outcome.Verdict == Verdict.Pass,
            $"Key 'V' over column 'v' holding 1 was expected to pass; observed {outcome.Verdict}: {outcome.Observation}");
    }
}
