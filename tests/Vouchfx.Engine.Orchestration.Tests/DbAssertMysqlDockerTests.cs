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
// And the compared text of the types whose text is rewritten (the tests below the "Compared text"
// banner): every date, time and exact-numeric row of the matrix passes with its ISO text under
// en-US, cs-CZ and the invariant culture, and the old culture-dependent text fails; a DOUBLE is read
// under cs-CZ; the types that keep their text keep it; a binary column fails whatever is expected
// (and passes expected "null" when it holds SQL NULL); a binary column the step does not name does
// not matter. One MySQL container serves all of those tests (the fixture starts it on first use).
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
using System.Globalization;
using System.Text.Json;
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
public sealed class DbAssertMysqlDockerTests : IClassFixture<DbAssertMysqlDockerTests.SharedServer>
{
    private readonly ITestOutputHelper _output;
    private readonly SharedServer _server;

    /// <summary>Short name of this test assembly (carries DCP metadata).</summary>
    private const string AppHostAssemblyName = "Vouchfx.Engine.Orchestration.Tests";

    /// <summary>Generous startup timeout: allows time for MySQL container image pull + init.</summary>
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(240);

    /// <summary>Logical name of the MySQL dependency under test.</summary>
    private const string DepName = "testdb";

    public DbAssertMysqlDockerTests(ITestOutputHelper output, SharedServer server)
    {
        _output = output;
        _server = server;
    }

    /// <summary>
    /// One MySQL container for the compared-text tests of this class, started the first time a test
    /// asks for it (so the tests above, which each start their own, pay nothing for it), seeded once
    /// with the table the matrix reads, and disposed with the class.
    /// </summary>
    public sealed class SharedServer : IAsyncLifetime
    {
        private SuiteTopology? _suite;
        private string? _connStr;

        /// <summary>The connection string of the shared server, starting and seeding it on first use.</summary>
        public async Task<string> ConnectionStringAsync()
        {
            if (_connStr is null)
            {
                _suite = await SuiteTopology.StartAsync(
                    environment: BuildEnv(),
                    appHostAssemblyName: AppHostAssemblyName,
                    startupTimeout: StartupTimeout);
                try
                {
                    var connStr = ConnectionStringOf(_suite);
                    await SeedValuesAsync(connStr);
                    _connStr = connStr;
                }
                catch
                {
                    // A failed seed must not leave a running server behind for the next call to overwrite.
                    await _suite.DisposeAsync();
                    _suite = null;
                    throw;
                }
            }

            return _connStr;
        }

        /// <inheritdoc />
        public Task InitializeAsync() => Task.CompletedTask;

        /// <inheritdoc />
        public async Task DisposeAsync()
        {
            if (_suite is not null)
            {
                await _suite.DisposeAsync();
            }
        }
    }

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

    // ── Compared text ─────────────────────────────────────────────────────────

    /// <summary>
    /// The table the matrix reads columns from. Row 1 holds one value of each column type; row 2 holds
    /// SQL NULL in the binary column. The session time zone is set to UTC for the insert, so the two
    /// TIMESTAMP values are stored as the instants whose UTC text is the one written here.
    /// </summary>
    private static async Task SeedValuesAsync(string connStr)
    {
        var conn = new MySqlConnector.MySqlConnection(connStr);
        try
        {
            await conn.OpenAsync().ConfigureAwait(false);
            var cmd = conn.CreateCommand();
            try
            {
                cmd.CommandText =
                    "CREATE TABLE pin_values (id INT PRIMARY KEY, ti1 TINYINT(1), b BIT(1), y YEAR, i INT, bi BIGINT, " +
                    "si SMALLINT, ti TINYINT, mi MEDIUMINT, ui INT UNSIGNED, j JSON, g CHAR(36), e ENUM('a','b'), " +
                    "c CHAR(5), vc VARCHAR(10), dbl DOUBLE, fl FLOAT, bl BLOB, ts6 TIMESTAMP(6) NULL, " +
                    "ts0 TIMESTAMP NULL, neg INT); " +
                    "SET time_zone = '+00:00'; " +
                    "INSERT INTO pin_values VALUES (1, 1, b'1', 2024, 42, 42, 7, 7, 7, 42, '{\"a\": 1}', " +
                    "'6f9619ff-8b86-d011-b42d-00c04fc964ff', 'a', 'abc', 'abc', 1234567.891, 1234.5, 0x0102, " +
                    "'2024-01-05 13:45:30.123456', '2024-01-05 13:45:30', -5); " +
                    "INSERT INTO pin_values (id) VALUES (2);";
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
    /// A row of a matrix: one query returning one value in a column named <c>v</c> (the query is written
    /// without the alias, which <see cref="Sql"/> adds), the text the
    /// step must compare for it, and the CLR type and type name MySqlConnector reports. The
    /// non-Docker twin (DbAssertMysqlRenderingPinTests) runs the emitted code on the same values and
    /// type names.
    /// </summary>
    private sealed record TextRow(string Query, string Text, string ClrType, string TypeName)
    {
        public string Sql => Query.Contains(" FROM ", StringComparison.Ordinal)
            ? "SELECT " + Query.Replace(" FROM ", " AS v FROM ", StringComparison.Ordinal)
            : "SELECT " + Query + " AS v";
    }

    // The texts recorded for each type under en-US before the change, written with an ordinary space (a
    // current .NET runtime with ICU puts a narrow no-break space, U+202F, before AM and PM; either
    // spelling fails the same way). The same literal serves every row of a type, so the assertion that uses
    // them pins that such text fails and that the actual text is the canonical one, not that it reproduces
    // what the old code produced for that particular row.
    private const string EnUsDate = "1/5/2024 12:00:00 AM";
    private const string EnUsDateTime = "1/5/2024 1:45:30 PM";

    /// <summary>
    /// Every row of the canonical-text table, and the two TIME rows of the negative-fraction edge case.
    /// The second element, where the type has one (DATE, DATETIME, TIMESTAMP), is the type's old en-US
    /// text described above: it must now fail.
    /// </summary>
    private static readonly (TextRow Row, string? OldText)[] s_isoTable =
    {
        (new("CAST('2024-01-05' AS DATE)", "2024-01-05", "System.DateTime", "DATE"), EnUsDate),
        (new("CAST('2024-01-05 13:45:30' AS DATETIME)", "2024-01-05 13:45:30", "System.DateTime", "DATETIME"), EnUsDateTime),
        (new("CAST('2024-01-05 13:45:30.123456' AS DATETIME(6))", "2024-01-05 13:45:30.123456", "System.DateTime", "DATETIME"), EnUsDateTime),
        (new("CAST('2024-01-05 13:45:30.120000' AS DATETIME(6))", "2024-01-05 13:45:30.12", "System.DateTime", "DATETIME"), EnUsDateTime),
        // A TIMESTAMP(6) column holding 2024-01-05 13:45:30.123456, on a server whose time zone is UTC.
        (new("ts6 FROM pin_values WHERE id = 1", "2024-01-05 13:45:30.123456", "System.DateTime", "TIMESTAMP"), EnUsDateTime),
        // A TIMESTAMP column holding 2024-01-05 13:45:30, on a server whose time zone is UTC.
        (new("ts0 FROM pin_values WHERE id = 1", "2024-01-05 13:45:30", "System.DateTime", "TIMESTAMP"), EnUsDateTime),
        (new("CAST('13:45:30' AS TIME)", "13:45:30", "System.TimeSpan", "TIME"), null),
        (new("CAST('13:45:30.120000' AS TIME(6))", "13:45:30.12", "System.TimeSpan", "TIME"), null),
        (new("CAST('-01:30:00' AS TIME)", "-01:30:00", "System.TimeSpan", "TIME"), null),
        (new("CAST('25:00:00' AS TIME)", "25:00:00", "System.TimeSpan", "TIME"), null),
        (new("CAST('-838:59:59' AS TIME)", "-838:59:59", "System.TimeSpan", "TIME"), null),
        (new("CAST('-00:00:01.5' AS TIME(6))", "-00:00:01.5", "System.TimeSpan", "TIME"), null),
        (new("CAST('00:00:00' AS TIME)", "00:00:00", "System.TimeSpan", "TIME"), null),
        (new("CAST(12.34 AS DECIMAL(10,4))", "12.3400", "System.Decimal", "DECIMAL"), null),
        (new("CAST(-0.5 AS DECIMAL(10,4))", "-0.5000", "System.Decimal", "DECIMAL"), null),
    };

    /// <summary>
    /// The types that keep the text they compared before (tinyint(1), BIT, YEAR, integers, JSON,
    /// CHAR(36), ENUM, characters). The texts are what the unmodified <c>origin/main</c> provider
    /// compared for these columns: the query was run through that provider's emitted step under
    /// <c>CultureInfo.InvariantCulture</c> with an expected text that matches nothing, and the
    /// <c>actual</c> of the Fail observation was read.
    /// </summary>
    private static readonly TextRow[] s_unchangedTypes =
    {
        new("ti1 FROM pin_values WHERE id = 1", "True", "System.Boolean", "BOOL"),
        new("b FROM pin_values WHERE id = 1", "1", "System.UInt64", "BIT"),
        new("y FROM pin_values WHERE id = 1", "2024", "System.Int32", "YEAR"),
        new("i FROM pin_values WHERE id = 1", "42", "System.Int32", "INT"),
        new("bi FROM pin_values WHERE id = 1", "42", "System.Int64", "BIGINT"),
        new("si FROM pin_values WHERE id = 1", "7", "System.Int16", "SMALLINT"),
        new("ti FROM pin_values WHERE id = 1", "7", "System.SByte", "TINYINT"),
        new("mi FROM pin_values WHERE id = 1", "7", "System.Int32", "MEDIUMINT"),
        new("ui FROM pin_values WHERE id = 1", "42", "System.UInt32", "INT"),
        new("j FROM pin_values WHERE id = 1", "{\"a\": 1}", "System.String", "JSON"),
        new("g FROM pin_values WHERE id = 1", "6f9619ff-8b86-d011-b42d-00c04fc964ff", "System.Guid", "CHAR(36)"),
        new("e FROM pin_values WHERE id = 1", "a", "System.String", "ENUM"),
        new("c FROM pin_values WHERE id = 1", "abc", "System.String", "CHAR(5)"),
        new("vc FROM pin_values WHERE id = 1", "abc", "System.String", "VARCHAR"),
    };

    /// <summary>Rows beyond the table whose type and name are measured too: floating point, negative integers.</summary>
    private static readonly TextRow[] s_extraTypes =
    {
        new("dbl FROM pin_values WHERE id = 1", "1234567.891", "System.Double", "DOUBLE"),
        new("fl FROM pin_values WHERE id = 1", "1234.5", "System.Single", "FLOAT"),
        new("CAST(-1.5 AS DOUBLE)", "-1.5", "System.Double", "DOUBLE"),
        new("neg FROM pin_values WHERE id = 1", "-5", "System.Int32", "INT"),
        new("CAST(-5 AS SIGNED)", "-5", "System.Int64", "BIGINT"),
        new("CAST('0999-12-31' AS DATE)", "0999-12-31", "System.DateTime", "DATE"),
        new("1e20", "1E+20", "System.Double", "DOUBLE"),
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CompiledScript> s_compiledSteps =
        new(StringComparer.Ordinal);

    private const string TextStepId = "pin";

    /// <summary>
    /// Compiles (once per query) a step asserting <c>column = "{expected}"</c>, so the candidate text
    /// is supplied per run through <c>Vars["expected"]</c>.
    /// </summary>
    private static CompiledScript CompiledFor(string sql, string column = "v") =>
        s_compiledSteps.GetOrAdd(column + "|" + sql, _ =>
        {
            var fragment = new DbAssertMysqlProvider().Emit(
                Model(sql, rowCount: null, column: column, expected: "{expected}"),
                new StubCompileContext(TextStepId));
            var assembled = CsxAssembler.Assemble(new[] { (TextStepId, fragment) });
            return RoslynScriptCompiler.CompileOnce(assembled.CsxSource, additionalReferencePaths: s_additionalRefs);
        });

    /// <summary>Runs the compiled step for <paramref name="sql"/> with <paramref name="expected"/> under <paramref name="culture"/>.</summary>
    private static async Task<StepOutcome> RunTextAsync(
        string connStr, string sql, string expected, string culture, string column = "v")
    {
        var compiled = CompiledFor(sql, column);
        var vars = VarsFor(connStr);
        vars["expected"] = expected;
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            await RoslynScriptCompiler.RunIsolatedAsync(compiled, new ScriptGlobalVariables(vars));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }

        return Assert.IsType<StepOutcome>(vars[VarKeys.Outcome(CsxFragment.SanitiseId(TextStepId))]);
    }

    private static readonly string[] s_cultures = { "en-US", "cs-CZ", string.Empty };

    private static string Describe(string culture) => culture.Length == 0 ? "the invariant culture" : culture;

    /// <summary>
    /// What the driver returns for column 0 of the first row of <paramref name="sql"/>: the CLR type
    /// of <c>reader.GetValue</c> (the read the emitted helper makes) and <c>GetDataTypeName</c>.
    /// </summary>
    private static async Task<(string ClrType, string TypeName)> MeasureAsync(string connStr, string sql)
    {
        var conn = new MySqlConnector.MySqlConnection(connStr);
        try
        {
            await conn.OpenAsync();
            var cmd = conn.CreateCommand();
            try
            {
                cmd.CommandText = sql;
                var reader = await cmd.ExecuteReaderAsync();
                try
                {
                    Assert.True(await reader.ReadAsync());
                    return (reader.GetValue(0).GetType().FullName!, reader.GetDataTypeName(0));
                }
                finally
                {
                    reader.Dispose();
                }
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
    /// The driver returns, for every row of the matrices, the CLR type and type name the rendering
    /// rules and the non-Docker tests assume. If it did not, the rendering rules must be revisited
    /// rather than an expected text changed.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Driver_ReturnsTheClrTypeAndTypeName_EveryMatrixRowAssumes()
    {
        var connStr = await _server.ConnectionStringAsync();
        var rows = s_isoTable.Select(r => r.Row).Concat(s_extraTypes).Concat(s_unchangedTypes).ToList();

        foreach (var row in rows)
        {
            var (clrType, typeName) = await MeasureAsync(connStr, row.Sql);
            _output.WriteLine($"{row.Query}: {clrType}, {typeName}");
            Assert.Equal(row.ClrType, clrType);
            Assert.Equal(row.TypeName, typeName);
        }
    }

    /// <summary>
    /// The driver reports BINARY, VARBINARY and BLOB columns alike as <c>System.Byte[]</c> with the type
    /// name <c>BLOB</c>, and a spatial value as <c>System.Byte[]</c> with <c>GEOMETRY</c>.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Driver_ReportsBinaryVarbinaryAndBlob_AsByteArraysNamedBlob()
    {
        var connStr = await _server.ConnectionStringAsync();

        foreach (var query in new[]
        {
            "SELECT CAST('abc' AS BINARY) AS v",
            "SELECT UNHEX('41') AS v",
            "SELECT bl AS v FROM pin_values WHERE id = 1",
            "SELECT CAST('abc' AS BINARY(5)) AS v",
        })
        {
            var (clrType, typeName) = await MeasureAsync(connStr, query);
            _output.WriteLine($"{query}: {clrType}, {typeName}");
            Assert.Equal("System.Byte[]", clrType);
            Assert.Equal("BLOB", typeName);
        }
    }

    /// <summary>
    /// Records a known limitation: a <c>VECTOR</c> value is not a byte array, so the step compares it as
    /// the text of its .NET type and its content is never compared. Convert it in the query with
    /// <c>VECTOR_TO_STRING</c> to compare the content. Expected text matching the type name would pass
    /// today, which is why nothing here expects it.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task VectorColumn_ComparesAsTheTypeName_SoItsContentIsConvertedInTheQuery()
    {
        var connStr = await _server.ConnectionStringAsync();
        const string Vector = "SELECT STRING_TO_VECTOR('[1.5,2]') AS v";
        const string Converted = "SELECT VECTOR_TO_STRING(STRING_TO_VECTOR('[1.5,2]')) AS v";

        var (clrType, typeName) = await MeasureAsync(connStr, Vector);
        _output.WriteLine($"{Vector}: {clrType}, {typeName}");
        Assert.StartsWith("System.ReadOnlyMemory`1[[System.Single,", clrType, StringComparison.Ordinal);
        Assert.Equal("VECTOR", typeName);

        foreach (var culture in s_cultures)
        {
            var fail = await RunTextAsync(connStr, Vector, "[1.5,2]", culture);
            _output.WriteLine($"{Describe(culture)}: {fail.Verdict} {fail.Observation}");
            Assert.Equal(Verdict.Fail, fail.Verdict);
            using var observed = JsonDocument.Parse(fail.Observation!);
            Assert.Equal("System.ReadOnlyMemory<Single>[2]", observed.RootElement.GetProperty("actual").GetString());
        }

        // The server's own text for the vector: five fractional digits and an exponent per element.
        foreach (var culture in s_cultures)
        {
            var pass = await RunTextAsync(connStr, Converted, "[1.50000e+00,2.00000e+00]", culture);
            _output.WriteLine($"{Describe(culture)} converted: {pass.Verdict} {pass.Observation}");
            Assert.Equal(Verdict.Pass, pass.Verdict);
        }
    }

    /// <summary>
    /// The server's time zone is UTC, as the TIMESTAMP rows assume: the step's own session reads the
    /// stored instants back in UTC (its offset from UTC is zero). The provider is not told anything
    /// about the zone; this is a property of the server the matrix runs on.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Server_RunsInUtc_SoTheTimestampRowsAreReadAsStored()
    {
        var connStr = await _server.ConnectionStringAsync();

        var offset = await RunTextAsync(
            connStr, "SELECT TIMESTAMPDIFF(SECOND, UTC_TIMESTAMP(), NOW()) AS v", "0", string.Empty);
        var zone = await RunTextAsync(connStr, "SELECT @@system_time_zone AS v", "UTC", string.Empty);

        _output.WriteLine($"offset: {offset.Observation}; zone: {zone.Observation}");
        Assert.Equal(Verdict.Pass, offset.Verdict);
        Assert.Equal(Verdict.Pass, zone.Verdict);
    }

    /// <summary>
    /// Every date, time and exact-numeric row compares exactly its ISO text under en-US, cs-CZ and
    /// the invariant culture: that text passes <c>expect.row</c>. For the types that had a
    /// culture-dependent text (DATE, DATETIME, TIMESTAMP) the old en-US text fails and the
    /// observation's <c>actual</c> is the canonical text.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task CanonicalTable_EveryRowPassesWithItsIsoText_UnderEachCulture_AndTheOldTextFails()
    {
        var connStr = await _server.ConnectionStringAsync();

        foreach (var culture in s_cultures)
        {
            foreach (var (row, oldText) in s_isoTable)
            {
                var pass = await RunTextAsync(connStr, row.Sql, row.Text, culture);
                _output.WriteLine($"{Describe(culture)}: {row.Query} => {pass.Verdict} {pass.Observation}");
                Assert.True(
                    pass.Verdict == Verdict.Pass,
                    $"{row.Query} under {Describe(culture)}: '{row.Text}' was expected to pass; observed {pass.Verdict}: {pass.Observation}");

                if (oldText is not null)
                {
                    var fail = await RunTextAsync(connStr, row.Sql, oldText, culture);
                    Assert.True(
                        fail.Verdict == Verdict.Fail,
                        $"{row.Query} under {Describe(culture)}: the old text '{oldText}' was expected to fail; observed {fail.Verdict}: {fail.Observation}");
                    using var observed = JsonDocument.Parse(fail.Observation!);
                    Assert.Equal(row.Text, observed.RootElement.GetProperty("actual").GetString());
                }
            }
        }
    }

    /// <summary>
    /// On a connection whose connection string has <c>AllowZeroDateTime=true</c> the driver returns a
    /// <c>MySqlConnector.MySqlDateTime</c> for DATE, DATETIME and TIMESTAMP; a valid one compares the
    /// same ISO text as the <c>DateTime</c> it holds, fractional seconds included, and the old text
    /// fails. The option is appended to the connection string staged in the step's variables.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task AllowZeroDateTime_DateAndTimeColumns_CompareTheSameIsoText_FractionalSecondsIncluded()
    {
        var connStr = await _server.ConnectionStringAsync() + ";AllowZeroDateTime=true";
        var rows = new (TextRow Row, string OldText)[]
        {
            (new("CAST('2024-01-05' AS DATE)", "2024-01-05", string.Empty, "DATE"), EnUsDate),
            (new("CAST('2024-01-05 13:45:30.123456' AS DATETIME(6))", "2024-01-05 13:45:30.123456", string.Empty, "DATETIME"), EnUsDateTime),
            (new("ts6 FROM pin_values WHERE id = 1", "2024-01-05 13:45:30.123456", string.Empty, "TIMESTAMP"), EnUsDateTime),
        };

        foreach (var culture in s_cultures)
        {
            foreach (var (row, oldText) in rows)
            {
                var sql = row.Sql;
                var text = row.Text;
                var (clrType, measuredName) = await MeasureAsync(connStr, sql);
                Assert.Equal("MySqlConnector.MySqlDateTime", clrType);
                Assert.Equal(row.TypeName, measuredName);

                var pass = await RunTextAsync(connStr, sql, text, culture);
                _output.WriteLine($"{Describe(culture)}: {sql} => {pass.Verdict} {pass.Observation}");
                Assert.True(
                    pass.Verdict == Verdict.Pass,
                    $"{sql} under {Describe(culture)}: '{text}' was expected to pass; observed {pass.Verdict}: {pass.Observation}");

                var fail = await RunTextAsync(connStr, sql, oldText, culture);
                Assert.Equal(Verdict.Fail, fail.Verdict);
            }
        }
    }

    /// <summary>
    /// Two DATETIME(6) values that differ only in their fractional seconds give different compared
    /// text: the step passes for one expected text and fails for the other.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task TwoDateTime6Values_ThatDifferOnlyInFractionalSeconds_GiveDifferentComparedText()
    {
        var connStr = await _server.ConnectionStringAsync();
        const string First = "SELECT CAST('2024-01-05 13:45:30.123456' AS DATETIME(6)) AS v";
        const string Second = "SELECT CAST('2024-01-05 13:45:30.123457' AS DATETIME(6)) AS v";
        const string FirstText = "2024-01-05 13:45:30.123456";
        const string SecondText = "2024-01-05 13:45:30.123457";

        Assert.Equal(Verdict.Pass, (await RunTextAsync(connStr, First, FirstText, string.Empty)).Verdict);
        Assert.Equal(Verdict.Fail, (await RunTextAsync(connStr, First, SecondText, string.Empty)).Verdict);
        Assert.Equal(Verdict.Pass, (await RunTextAsync(connStr, Second, SecondText, string.Empty)).Verdict);
        Assert.Equal(Verdict.Fail, (await RunTextAsync(connStr, Second, FirstText, string.Empty)).Verdict);
    }

    /// <summary>
    /// A <c>DOUBLE</c> column holding 1234567.891 compares as <c>1234567.891</c> under cs-CZ, where the
    /// culture's own text would be <c>1234567,891</c>.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Double_ReadUnderCsCz_ComparesAsTheInvariantText()
    {
        var connStr = await _server.ConnectionStringAsync();

        var outcome = await RunTextAsync(
            connStr, "SELECT dbl AS v FROM pin_values WHERE id = 1", "1234567.891", "cs-CZ");

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Pass, outcome.Verdict);
        Assert.Equal("1234567,891", 1234567.891d.ToString(CultureInfo.GetCultureInfo("cs-CZ")));
    }

    /// <summary>The floating-point and negative-integer rows compare their text under each culture.</summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task FloatingPointAndNegativeIntegers_ComparePortableText_UnderEachCulture()
    {
        var connStr = await _server.ConnectionStringAsync();

        foreach (var culture in s_cultures)
        {
            foreach (var row in s_extraTypes)
            {
                var outcome = await RunTextAsync(connStr, row.Sql, row.Text, culture);
                Assert.True(
                    outcome.Verdict == Verdict.Pass,
                    $"{row.Query} under {Describe(culture)}: '{row.Text}' was expected to pass; observed {outcome.Verdict}: {outcome.Observation}");
            }
        }
    }

    /// <summary>
    /// The types whose text is not rewritten (tinyint(1), BIT, YEAR, integers, JSON, CHAR(36), ENUM,
    /// characters) compare the text the unmodified provider compared under the invariant culture.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task TypesOutsideTheRewrite_KeepTheTextTheyComparedBefore()
    {
        var connStr = await _server.ConnectionStringAsync();

        foreach (var row in s_unchangedTypes)
        {
            var outcome = await RunTextAsync(connStr, row.Sql, row.Text, string.Empty);
            _output.WriteLine($"{row.Query} => {outcome.Verdict} {outcome.Observation}");
            Assert.True(
                outcome.Verdict == Verdict.Pass,
                $"{row.Query}: '{row.Text}' was expected to pass; observed {outcome.Verdict}: {outcome.Observation}");
        }
    }

    /// <summary>
    /// Expected text that is not in the canonical form of the column's type fails with a hint that
    /// carries the canonical text of the actual value; canonical text that is another value fails
    /// without one.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Date_ExpectedInTheOldText_FailsWithAHint_AndAnotherCanonicalDayFailsWithout()
    {
        var connStr = await _server.ConnectionStringAsync();
        const string Sql = "SELECT CAST('2024-01-05' AS DATE) AS v";

        var old = await RunTextAsync(connStr, Sql, EnUsDate, "en-US");
        var other = await RunTextAsync(connStr, Sql, "2024-01-06", "en-US");

        _output.WriteLine($"old: {old.Observation}");
        Assert.Equal(Verdict.Fail, old.Verdict);
        using (var document = JsonDocument.Parse(old.Observation!))
        {
            Assert.Equal("2024-01-05", document.RootElement.GetProperty("actual").GetString());
            Assert.Contains("2024-01-05", document.RootElement.GetProperty("hint").GetString(), StringComparison.Ordinal);
        }

        Assert.Equal(Verdict.Fail, other.Verdict);
        using (var document = JsonDocument.Parse(other.Observation!))
        {
            Assert.False(document.RootElement.TryGetProperty("hint", out _));
        }
    }

    /// <summary>
    /// A TIME beyond 24 hours written the way .NET writes a TimeSpan fails with a hint carrying the
    /// MySQL text.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Time_BeyondTwentyFourHours_ExpectedInTheClrText_FailsWithAHintCarryingTheMysqlText()
    {
        var connStr = await _server.ConnectionStringAsync();

        var outcome = await RunTextAsync(connStr, "SELECT CAST('25:00:00' AS TIME) AS v", "1.01:00:00", string.Empty);

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Fail, outcome.Verdict);
        using var document = JsonDocument.Parse(outcome.Observation!);
        Assert.Equal("25:00:00", document.RootElement.GetProperty("actual").GetString());
        Assert.Contains("25:00:00", document.RootElement.GetProperty("hint").GetString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// A binary column (a <c>BLOB</c> holding two bytes) fails whatever the expected text is
    /// (<c>System.Byte[]</c> and <c>null</c> included): the observation names the column and the
    /// driver's type name and never reports <c>System.Byte[]</c> as the actual value.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task BinaryColumn_FailsWhateverIsExpected_NamingTheColumnAndTheTypeName()
    {
        var connStr = await _server.ConnectionStringAsync();
        const string Sql = "SELECT bl AS v FROM pin_values WHERE id = 1";
        var (clrType, typeName) = await MeasureAsync(connStr, Sql);
        Assert.Equal("System.Byte[]", clrType);
        Assert.Equal("BLOB", typeName);

        foreach (var expected in new[] { "System.Byte[]", "null" })
        {
            var outcome = await RunTextAsync(connStr, Sql, expected, string.Empty);

            _output.WriteLine($"expected '{expected}': Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
            Assert.Equal(Verdict.Fail, outcome.Verdict);
            Assert.NotNull(outcome.Observation);
            using var document = JsonDocument.Parse(outcome.Observation!);
            var body = document.RootElement.GetProperty("binaryColumn");
            Assert.Equal("v", body.GetProperty("column").GetString());
            Assert.Equal(expected, body.GetProperty("expected").GetString());
            Assert.Equal(typeName, body.GetProperty("typeName").GetString());
            Assert.False(document.RootElement.TryGetProperty("actual", out _));

            // System.Byte[] appears nowhere but in the expected value.
            var withoutExpected = outcome.Observation!.Replace(
                JsonSerializer.Serialize(expected), "\"\"", StringComparison.Ordinal);
            Assert.DoesNotContain("System.Byte[]", withoutExpected, StringComparison.Ordinal);
        }
    }

    /// <summary>The same binary column holding SQL NULL still passes expected <c>null</c>.</summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task BinaryColumn_HoldingSqlNull_StillPassesExpectedNull()
    {
        var connStr = await _server.ConnectionStringAsync();

        var outcome = await RunTextAsync(
            connStr, "SELECT bl AS v FROM pin_values WHERE id = 2", "null", string.Empty);

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Pass, outcome.Verdict);
    }

    /// <summary>
    /// A result that contains a binary column the step does not name is unaffected: only the named
    /// text column is compared.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task BinaryColumn_NotNamedInExpectRow_DoesNotMatter()
    {
        var connStr = await _server.ConnectionStringAsync();

        var outcome = await RunTextAsync(
            connStr, "SELECT bl AS b, vc AS t FROM pin_values WHERE id = 1", "abc", string.Empty, column: "t");

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Pass, outcome.Verdict);
    }
}
