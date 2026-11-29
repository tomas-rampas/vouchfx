// DbAssertMysqlProvider Docker-gated end-to-end execution tests.
//
// Mirrors DbAssertSqlServerDockerTests.cs.  Proves that the emitted CSX fragment
// executes correctly against a real MySQL container started via SuiteTopology
// (the AppHost fixture with Aspire.AppHost.Sdk).
//
// Three verdict scenarios are exercised:
//   Pass          — query returns the expected row count and/or column value.
//   Fail          — query returns an unexpected row count (assertion mismatch).
//   EnvironmentError — connection key absent from Vars.
// Plus the cases that must never pass without comparing a real value: an expect.row column the
// result does not have, and expect.row over a query that returns no row (both Fail); SQL NULL
// still passes expected "null".
//
// Run with:  dotnet test --filter "requires=docker&FullyQualifiedName~DbAssertMysqlDocker"
// Excluded from non-Docker CI: dotnet test --filter "requires!=docker"
//
// Design notes:
//   • The test starts a SuiteTopology with a single MySQL dependency ("testdb").
//   • After startup, the conn string is read from DiscoveredServices and staged in
//     Vars under VarKeys.Connection("testdb").
//   • A seed MySqlConnection creates the test table + inserts a row.
//   • The provider emits a fragment; CsxAssembler + CompileOnce + RunIsolatedAsync
//     execute it.
//   • MySqlConnector is added to additionalReferencePaths (compile-ref only,
//     never collectible ALC).
//   • NOTE: Do NOT run this test locally or in CI unless Docker is available and
//     the mysql:9.7 image is pre-pulled (Aspire.Hosting.MySql 13.4.2 default).
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Authoring.Model;
using Vouchfx.Engine.Compilation;
using Vouchfx.Engine.Orchestration;
using Vouchfx.Sdk;
using Vouchfx.Steps.DbAssert.Mysql;
using Xunit;
using Xunit.Abstractions;

namespace Vouchfx.Engine.Orchestration.Tests;

/// <summary>
/// Docker-gated end-to-end execution tests for <see cref="DbAssertMysqlProvider"/>.
/// Requires a running Docker daemon with the MySQL 8.0 image available.
/// </summary>
/// <remarks>
/// This test class carries <c>[Trait("requires","docker")]</c> on every method so it is
/// excluded from the non-Docker CI filter (<c>dotnet test --filter "requires!=docker"</c>).
/// The test assembly already carries <c>&lt;IsAspireHost&gt;true&lt;/IsAspireHost&gt;</c>
/// and <c>Aspire.AppHost.Sdk</c>, which embed the <c>dcpclipath</c> metadata required by
/// <see cref="SuiteTopology.StartAsync"/>.
/// </remarks>
public sealed class DbAssertMysqlDockerTests
{
    private readonly ITestOutputHelper _output;

    /// <summary>Short name of this test assembly (carries DCP metadata).</summary>
    private const string AppHostAssemblyName = "Vouchfx.Engine.Orchestration.Tests";

    /// <summary>Generous startup timeout: allows time for MySQL container image pull + init.</summary>
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(240);

    /// <summary>Logical name of the MySQL dependency under test.</summary>
    private const string DepName = "testdb";

    public DbAssertMysqlDockerTests(ITestOutputHelper output) => _output = output;

    // ── Shared compile-reference paths ────────────────────────────────────────

    /// <summary>
    /// Additional Roslyn metadata references for the emitted CSX body.
    /// MySqlConnector and System.Text.Json are not in the default TPA
    /// subset so they must be supplied explicitly.  These are compile-time references
    /// only; at runtime the assemblies resolve from the Default ALC.
    /// </summary>
    private static readonly IReadOnlyList<string> s_additionalRefs = new[]
    {
        typeof(MySqlConnector.MySqlConnection).Assembly.Location,
        typeof(System.Text.Json.JsonSerializer).Assembly.Location,
        typeof(System.Globalization.CultureInfo).Assembly.Location,
    };

    // ── Test helpers ─────────────────────────────────────────────────────────

    /// <summary>Minimal <see cref="ICompileContext"/> for emit tests.</summary>
    private sealed class StubCompileContext : ICompileContext
    {
        /// <inheritdoc />
        public string SuiteDirectory => System.IO.Directory.GetCurrentDirectory();

        public StubCompileContext(string stepId) => StepId = stepId;

        /// <inheritdoc />
        public string StepId { get; }

        /// <inheritdoc />
        public string SuiteNamespace => "Generated";

        /// <inheritdoc />
        public IReadOnlyDictionary<string, string> Captures { get; } =
            new Dictionary<string, string>(StringComparer.Ordinal);

        /// <inheritdoc />
        public IReadOnlyDictionary<string, CaptureExpr> CaptureExprs { get; } =
            new Dictionary<string, CaptureExpr>(StringComparer.Ordinal);
    }

    /// <summary>
    /// Builds the Aspire environment spec for a single MySQL dependency.
    /// </summary>
    private static EnvironmentSpec BuildEnv() =>
        new EnvironmentSpec(
            Services: null,
            Dependencies: new Dictionary<string, DependencySpec>
            {
                [DepName] = new DependencySpec(Type: "mysql", Version: null, Extra: null),
            },
            Seed: null,
            ImageRegistry: null,
            ImagePullPolicy: null);

    /// <summary>
    /// Creates the seed table and inserts one test row via a direct MySqlConnection.
    /// </summary>
    private static async Task SeedAsync(string connStr)
    {
        var conn = new MySqlConnector.MySqlConnection(connStr);
        try
        {
            await conn.OpenAsync().ConfigureAwait(false);
            var cmd = conn.CreateCommand();
            try
            {
                cmd.CommandText =
                    "CREATE TABLE IF NOT EXISTS orders " +
                    "(id INT PRIMARY KEY, status VARCHAR(50) NOT NULL); " +
                    "DELETE FROM orders; " +
                    "INSERT INTO orders (id, status) VALUES (1, 'SHIPPED');";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            finally
            {
                cmd.Dispose();
            }
        }
        finally
        {
            conn.Dispose();
        }
    }

    /// <summary>
    /// Emits the fragment for a <c>db-assert.mysql</c> step, assembles it,
    /// compiles it once, and executes it with the supplied <c>Vars</c> dictionary.
    /// Returns the <see cref="StepOutcome"/> written by the emitted helper.
    /// </summary>
    private static async Task<StepOutcome> RunStepAsync(
        DbAssertMysqlModel model,
        string stepId,
        Dictionary<string, object?> vars)
    {
        var provider = new DbAssertMysqlProvider();
        var ctx = new StubCompileContext(stepId);
        var fragment = provider.Emit(model, ctx);

        var assembled = CsxAssembler.Assemble(new[] { (stepId, fragment) });
        var compiled = RoslynScriptCompiler.CompileOnce(
            assembled.CsxSource,
            additionalReferencePaths: s_additionalRefs);

        var globals = new ScriptGlobalVariables(vars);
        await RoslynScriptCompiler.RunIsolatedAsync(compiled, globals);

        var safeId = CsxFragment.SanitiseId(stepId);
        var outcomeKey = VarKeys.Outcome(safeId);

        Assert.True(vars.ContainsKey(outcomeKey),
            $"Vars must contain outcome key '{outcomeKey}' after RunIsolatedAsync. " +
            $"Actual keys: [{string.Join(", ", vars.Keys)}]");

        return Assert.IsType<StepOutcome>(vars[outcomeKey]);
    }

    // ── Test cases ────────────────────────────────────────────────────────────

    /// <summary>
    /// When the seeded row matches <c>expect.rowCount=1</c> and
    /// <c>expect.row["status"]="SHIPPED"</c>, the step outcome must be
    /// <see cref="Verdict.Pass"/>.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Execute_MatchingRowCountAndColumn_ReturnsPass()
    {
        var env = BuildEnv();
        await using var suite = await SuiteTopology.StartAsync(
            environment: env,
            appHostAssemblyName: AppHostAssemblyName,
            startupTimeout: StartupTimeout);

        var connStr = suite.DiscoveredServices[DepName] as string;
        Assert.False(string.IsNullOrWhiteSpace(connStr),
            $"DiscoveredServices['{DepName}'] must be a non-empty connection string.");
        _output.WriteLine($"MySQL conn string: {connStr}");

        await SeedAsync(connStr!);
        _output.WriteLine("Seed: orders table created and populated.");

        var model = new DbAssertMysqlModel(
            Target: DepName,
            Query: "SELECT id, status FROM orders WHERE id = 1",
            Parameters: null,
            Expect: new MysqlExpectation(
                RowCount: 1,
                Row: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["status"] = "SHIPPED",
                }));

        var vars = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [VarKeys.Connection(DepName)] = connStr,
        };

        var outcome = await RunStepAsync(model, "assert-row", vars);

        _output.WriteLine($"Verdict: {outcome.Verdict}, DurationMs: {outcome.DurationMs}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Pass, outcome.Verdict);
        Assert.True(outcome.DurationMs >= 0, "DurationMs must be non-negative.");
        Assert.NotNull(outcome.Observation);
    }

    /// <summary>
    /// When the query returns 1 row but <c>expect.rowCount=99</c>, the step
    /// outcome must be <see cref="Verdict.Fail"/> with a row-count mismatch observation.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Execute_RowCountMismatch_ReturnsFail()
    {
        var env = BuildEnv();
        await using var suite = await SuiteTopology.StartAsync(
            environment: env,
            appHostAssemblyName: AppHostAssemblyName,
            startupTimeout: StartupTimeout);

        var connStr = suite.DiscoveredServices[DepName] as string;
        Assert.False(string.IsNullOrWhiteSpace(connStr));
        await SeedAsync(connStr!);

        var model = new DbAssertMysqlModel(
            Target: DepName,
            Query: "SELECT id FROM orders",
            Parameters: null,
            Expect: new MysqlExpectation(RowCount: 99, Row: null));

        var vars = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [VarKeys.Connection(DepName)] = connStr,
        };

        var outcome = await RunStepAsync(model, "assert-rowcount-fail", vars);

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Fail, outcome.Verdict);
        Assert.NotNull(outcome.Observation);
        Assert.Contains("rowCount", outcome.Observation, StringComparison.Ordinal);
    }

    /// <summary>The MySQL dependency's connection string from a started topology.</summary>
    private static string ConnectionStringOf(SuiteTopology suite)
    {
        var connStr = suite.DiscoveredServices[DepName] as string;
        Assert.False(string.IsNullOrWhiteSpace(connStr),
            $"DiscoveredServices['{DepName}'] must be a non-empty connection string.");
        return connStr!;
    }

    private static DbAssertMysqlModel Model(string query, int? rowCount, string? column, string? expected) =>
        new DbAssertMysqlModel(
            Target: DepName,
            Query: query,
            Parameters: null,
            Expect: new MysqlExpectation(
                RowCount: rowCount,
                Row: column is null
                    ? null
                    : new Dictionary<string, string>(StringComparer.Ordinal) { [column] = expected! }));

    private static Dictionary<string, object?> VarsFor(string connStr) =>
        new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [VarKeys.Connection(DepName)] = connStr,
        };

    /// <summary>
    /// An <c>expect.row</c> column the result does not have (<c>vv</c> over a result whose only
    /// column is <c>v</c>) fails whatever text is expected, <c>"null"</c> included, and the
    /// observation names the missing column and the column the result does have.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Execute_MisspeltColumn_FailsWhateverIsExpected_NamingTheMissingAndThePresentColumns()
    {
        await using var suite = await SuiteTopology.StartAsync(
            environment: BuildEnv(),
            appHostAssemblyName: AppHostAssemblyName,
            startupTimeout: StartupTimeout);
        var connStr = ConnectionStringOf(suite);

        foreach (var expected in new[] { "null", "1" })
        {
            var outcome = await RunStepAsync(
                Model("SELECT 1 AS v", rowCount: null, column: "vv", expected: expected),
                "assert-misspelt",
                VarsFor(connStr));

            _output.WriteLine($"expected '{expected}': Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
            Assert.Equal(Verdict.Fail, outcome.Verdict);
            Assert.NotNull(outcome.Observation);
            Assert.Contains("\"missingColumn\"", outcome.Observation, StringComparison.Ordinal);
            Assert.Contains("\"vv\"", outcome.Observation, StringComparison.Ordinal);
            Assert.Contains("\"expected\":\"" + expected + "\"", outcome.Observation, StringComparison.Ordinal);
            Assert.Contains("\"resultColumns\":[\"v\"]", outcome.Observation, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A column that exists and holds SQL NULL still passes <c>expect.row</c> text <c>"null"</c>.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Execute_SqlNullColumn_StillPassesExpectedNull()
    {
        await using var suite = await SuiteTopology.StartAsync(
            environment: BuildEnv(),
            appHostAssemblyName: AppHostAssemblyName,
            startupTimeout: StartupTimeout);
        var connStr = ConnectionStringOf(suite);

        var outcome = await RunStepAsync(
            Model("SELECT NULL AS v", rowCount: null, column: "v", expected: "null"),
            "assert-sql-null",
            VarsFor(connStr));

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Pass, outcome.Verdict);
    }

    /// <summary>
    /// A zero DATETIME (allowed by a relaxed session <c>sql_mode</c>) is a value the driver cannot
    /// read as <see cref="DateTime"/> under its default settings: the step fails with the
    /// unreadable-value observation (column and exception type name), never an error.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Execute_ZeroDateTime_TheDriverCannotRead_FailsWithUnreadableValue()
    {
        await using var suite = await SuiteTopology.StartAsync(
            environment: BuildEnv(),
            appHostAssemblyName: AppHostAssemblyName,
            startupTimeout: StartupTimeout);
        var connStr = ConnectionStringOf(suite);

        var outcome = await RunStepAsync(
            Model("SET SESSION sql_mode = ''; SELECT CAST('0000-00-00' AS DATETIME) AS v", rowCount: null, column: "v", expected: "null"),
            "assert-unreadable",
            VarsFor(connStr));

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Fail, outcome.Verdict);
        Assert.NotNull(outcome.Observation);
        Assert.Contains("\"unreadableValue\"", outcome.Observation, StringComparison.Ordinal);
        Assert.Contains("\"column\":\"v\"", outcome.Observation, StringComparison.Ordinal);
        Assert.Matches("\"exceptionType\":\"[A-Za-z0-9_.]+Exception\"", outcome.Observation);
        Assert.DoesNotContain("\"error\"", outcome.Observation, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>expect.row</c> over a query that returns no row fails with the no-row observation
    /// (with no <c>rowCount</c>, and with <c>rowCount: 0</c>); <c>rowCount: 0</c> alone over the
    /// same query still passes.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Execute_ZeroRows_WithExpectRow_FailsWithNoRow_AndRowCountZeroAloneStillPasses()
    {
        await using var suite = await SuiteTopology.StartAsync(
            environment: BuildEnv(),
            appHostAssemblyName: AppHostAssemblyName,
            startupTimeout: StartupTimeout);
        var connStr = ConnectionStringOf(suite);
        const string ZeroRows = "SELECT 1 AS v FROM DUAL WHERE 1 = 0";

        foreach (var rowCount in new int?[] { null, 0 })
        {
            var outcome = await RunStepAsync(
                Model(ZeroRows, rowCount: rowCount, column: "v", expected: "1"),
                "assert-zero-rows",
                VarsFor(connStr));

            _output.WriteLine($"rowCount {rowCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(none)"}: Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
            Assert.Equal(Verdict.Fail, outcome.Verdict);
            Assert.Equal("{\"noRow\":{\"rowCount\":0,\"expectedColumns\":[\"v\"]}}", outcome.Observation);
        }

        var countOnly = await RunStepAsync(
            Model(ZeroRows, rowCount: 0, column: null, expected: null),
            "assert-zero-rows-count",
            VarsFor(connStr));

        _output.WriteLine($"rowCount 0 alone: Verdict: {countOnly.Verdict}, Observation: {countOnly.Observation}");
        Assert.Equal(Verdict.Pass, countOnly.Verdict);
        Assert.Equal("{\"rowCount\":0}", countOnly.Observation);
    }

    /// <summary>
    /// When the <c>conn::</c> key is absent from <c>Vars</c>, the step outcome
    /// must be <see cref="Verdict.EnvironmentError"/> (§12.1: infrastructure failure,
    /// never conflated with a test failure).
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Execute_AbsentConnKey_ReturnsEnvironmentError()
    {
        // No topology needed — the EnvironmentError is detected before any network call.
        var model = new DbAssertMysqlModel(
            Target: "missing-dep",
            Query: "SELECT 1",
            Parameters: null,
            Expect: new MysqlExpectation(RowCount: 1, Row: null));

        // Deliberately absent: no VarKeys.Connection("missing-dep") in Vars.
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        var outcome = await RunStepAsync(model, "assert-env-error", vars);

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.EnvironmentError, outcome.Verdict);
        Assert.NotNull(outcome.Observation);
        Assert.Contains("connection string not found", outcome.Observation, StringComparison.OrdinalIgnoreCase);
    }
}
