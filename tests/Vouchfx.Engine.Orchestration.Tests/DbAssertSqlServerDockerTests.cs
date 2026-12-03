// DbAssertSqlServerProvider Docker-gated end-to-end execution tests.
//
// Mirrors DbAssertPostgresDockerTests.cs.  Proves that the emitted CSX fragment
// executes correctly against a real SQL Server container started via SuiteTopology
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
// en-US, cs-CZ and the invariant culture, and the old culture-dependent text fails; a float is read
// under cs-CZ; the types that keep their text keep it; a binary column fails whatever is expected
// (and passes expected "null" when it holds SQL NULL); a binary column the step does not name does
// not matter. One SQL Server container serves all of those tests (the fixture starts it on first use).
//
// Run with:  dotnet test --filter "requires=docker&FullyQualifiedName~DbAssertSqlServerDocker"
// Excluded from non-Docker CI: dotnet test --filter "requires!=docker"
//
// Design notes:
//   • The test starts a SuiteTopology with a single SQL Server dependency ("testdb").
//   • After startup, the conn string is read from DiscoveredServices and staged in
//     Vars under VarKeys.Connection("testdb").
//   • A seed SqlConnection creates the test table + inserts a row.
//   • The provider emits a fragment; CsxAssembler + CompileOnce + RunIsolatedAsync
//     execute it.
//   • Microsoft.Data.SqlClient is added to additionalReferencePaths (compile-ref only,
//     never collectible ALC).
//   • NOTE: Do NOT run this test locally or in CI unless Docker is available and
//     mcr.microsoft.com/mssql/server:2022-latest is pre-pulled.
using System.Globalization;
using System.Text.Json;
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Authoring.Model;
using Vouchfx.Engine.Compilation;
using Vouchfx.Engine.Orchestration;
using Vouchfx.Sdk;
using Vouchfx.Steps.DbAssert.SqlServer;
using Xunit;
using Xunit.Abstractions;

namespace Vouchfx.Engine.Orchestration.Tests;

/// <summary>
/// Docker-gated end-to-end execution tests for <see cref="DbAssertSqlServerProvider"/>.
/// Requires a running Docker daemon with the SQL Server 2022 image available.
/// </summary>
/// <remarks>
/// This test class carries <c>[Trait("requires","docker")]</c> on every method so it is
/// excluded from the non-Docker CI filter (<c>dotnet test --filter "requires!=docker"</c>).
/// The test assembly already carries <c>&lt;IsAspireHost&gt;true&lt;/IsAspireHost&gt;</c>
/// and <c>Aspire.AppHost.Sdk</c>, which embed the <c>dcpclipath</c> metadata required by
/// <see cref="SuiteTopology.StartAsync"/>.
/// </remarks>
public sealed class DbAssertSqlServerDockerTests : IClassFixture<DbAssertSqlServerDockerTests.SharedServer>
{
    private readonly ITestOutputHelper _output;
    private readonly SharedServer _server;

    /// <summary>Short name of this test assembly (carries DCP metadata).</summary>
    private const string AppHostAssemblyName = "Vouchfx.Engine.Orchestration.Tests";

    /// <summary>Generous startup timeout: SQL Server is slower to start than Postgres.</summary>
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(240);

    /// <summary>Logical name of the SQL Server dependency under test.</summary>
    private const string DepName = "testdb";

    public DbAssertSqlServerDockerTests(ITestOutputHelper output, SharedServer server)
    {
        _output = output;
        _server = server;
    }

    /// <summary>
    /// One SQL Server container for the compared-text tests of this class, started the first time a
    /// test asks for it (so the tests above, which each start their own, pay nothing for it) and
    /// disposed with the class.
    /// </summary>
    public sealed class SharedServer : IAsyncLifetime
    {
        private SuiteTopology? _suite;

        /// <summary>The connection string of the shared server, starting it on first use.</summary>
        public async Task<string> ConnectionStringAsync()
        {
            _suite ??= await SuiteTopology.StartAsync(
                environment: BuildEnv(),
                appHostAssemblyName: AppHostAssemblyName,
                startupTimeout: StartupTimeout);
            return ConnectionStringOf(_suite);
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
    /// Microsoft.Data.SqlClient and System.Text.Json are not in the default TPA
    /// subset so they must be supplied explicitly.  These are compile-time references
    /// only; at runtime the assemblies resolve from the Default ALC.
    /// </summary>
    private static readonly IReadOnlyList<string> s_additionalRefs = new[]
    {
        typeof(Microsoft.Data.SqlClient.SqlConnection).Assembly.Location,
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
    /// Builds the Aspire environment spec for a single SQL Server dependency.
    /// </summary>
    private static EnvironmentSpec BuildEnv() =>
        new EnvironmentSpec(
            Services: null,
            Dependencies: new Dictionary<string, DependencySpec>
            {
                [DepName] = new DependencySpec(Type: "sqlserver", Version: null, Extra: null),
            },
            Seed: null,
            ImageRegistry: null,
            ImagePullPolicy: null);

    /// <summary>
    /// Creates the seed table and inserts one test row via a direct SqlConnection.
    /// </summary>
    private static async Task SeedAsync(string connStr)
    {
        var conn = new Microsoft.Data.SqlClient.SqlConnection(connStr);
        try
        {
            await conn.OpenAsync().ConfigureAwait(false);
            var cmd = conn.CreateCommand();
            try
            {
                cmd.CommandText =
                    "IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'orders') " +
                    "CREATE TABLE orders (id INT PRIMARY KEY, status NVARCHAR(50) NOT NULL); " +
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
    /// Emits the fragment for a <c>db-assert.sqlserver</c> step, assembles it,
    /// compiles it once, and executes it with the supplied <c>Vars</c> dictionary.
    /// Returns the <see cref="StepOutcome"/> written by the emitted helper.
    /// </summary>
    private static async Task<StepOutcome> RunStepAsync(
        DbAssertSqlServerModel model,
        string stepId,
        Dictionary<string, object?> vars)
    {
        var provider = new DbAssertSqlServerProvider();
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
        _output.WriteLine($"SQL Server conn string: {connStr}");

        await SeedAsync(connStr!);
        _output.WriteLine("Seed: orders table created and populated.");

        var model = new DbAssertSqlServerModel(
            Target: DepName,
            Query: "SELECT id, status FROM orders WHERE id = 1",
            Parameters: null,
            Expect: new SqlServerExpectation(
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

        var model = new DbAssertSqlServerModel(
            Target: DepName,
            Query: "SELECT id FROM orders",
            Parameters: null,
            Expect: new SqlServerExpectation(RowCount: 99, Row: null));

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

    /// <summary>The SQL Server dependency's connection string from a started topology.</summary>
    private static string ConnectionStringOf(SuiteTopology suite)
    {
        var connStr = suite.DiscoveredServices[DepName] as string;
        Assert.False(string.IsNullOrWhiteSpace(connStr),
            $"DiscoveredServices['{DepName}'] must be a non-empty connection string.");
        return connStr!;
    }

    private static DbAssertSqlServerModel Model(string query, int? rowCount, string? column, string? expected) =>
        new DbAssertSqlServerModel(
            Target: DepName,
            Query: query,
            Parameters: null,
            Expect: new SqlServerExpectation(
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
            Model("SELECT CAST(NULL AS INT) AS v", rowCount: null, column: "v", expected: "null"),
            "assert-sql-null",
            VarsFor(connStr));

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Pass, outcome.Verdict);
    }

    /// <summary>
    /// A <c>geography</c> column (a CLR user-defined type the driver cannot materialise without
    /// its types assembly) is a value the driver cannot read, even when it is NULL: the step fails
    /// with the unreadable-value observation (column and exception type name), never an error.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Execute_GeographyColumn_TheDriverCannotRead_FailsWithUnreadableValue()
    {
        await using var suite = await SuiteTopology.StartAsync(
            environment: BuildEnv(),
            appHostAssemblyName: AppHostAssemblyName,
            startupTimeout: StartupTimeout);
        var connStr = ConnectionStringOf(suite);

        var outcome = await RunStepAsync(
            Model("SELECT CAST(NULL AS geography) AS v", rowCount: null, column: "v", expected: "null"),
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
        const string ZeroRows = "SELECT 1 AS v WHERE 1 = 0";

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
        var model = new DbAssertSqlServerModel(
            Target: "missing-dep",
            Query: "SELECT 1",
            Parameters: null,
            Expect: new SqlServerExpectation(RowCount: 1, Row: null));

        // Deliberately absent: no VarKeys.Connection("missing-dep") in Vars.
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        var outcome = await RunStepAsync(model, "assert-env-error", vars);

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.EnvironmentError, outcome.Verdict);
        Assert.NotNull(outcome.Observation);
        Assert.Contains("error", outcome.Observation, StringComparison.OrdinalIgnoreCase);
    }

    // ── Compared text ─────────────────────────────────────────────────────────

    /// <summary>
    /// A row of a matrix: one query returning one value in a column named <c>v</c>, the text the
    /// step must compare for it, and the CLR type and type name Microsoft.Data.SqlClient reports.
    /// The non-Docker twin (DbAssertSqlServerRenderingPinTests) runs the emitted code on the same
    /// values and type names.
    /// </summary>
    private sealed record TextRow(string Query, string Text, string ClrType, string TypeName)
    {
        public string Sql => "SELECT " + Query + " AS v";
    }

    // The texts recorded for each type under en-US before the change, written with an ordinary space. The
    // same literal serves every row of a type, so the assertion that uses them pins that such text fails
    // and that the actual text is the canonical one, not that it reproduces what the old code produced
    // for that particular row.
    private const string EnUsDate = "1/5/2024 12:00:00 AM";
    private const string EnUsDateTime = "1/5/2024 1:45:30 PM";
    private const string EnUsDateTimeOffset = "1/5/2024 1:45:30 PM +02:00";

    /// <summary>
    /// Every row of the canonical-text table, and the two datetime rows of the precision edge case.
    /// The second element, where the type has one (date, datetime, datetime2, datetimeoffset), is the
    /// type's old en-US text described above: it must now fail.
    /// </summary>
    private static readonly (TextRow Row, string? OldText)[] s_isoTable =
    {
        (new("CAST('2024-01-05' AS date)", "2024-01-05", "System.DateTime", "date"), EnUsDate),
        (new("CAST('13:45:30' AS time(7))", "13:45:30", "System.TimeSpan", "time"), null),
        (new("CAST('13:45:30.5' AS time(7))", "13:45:30.5", "System.TimeSpan", "time"), null),
        (new("CAST('13:45:30.1234567' AS time(7))", "13:45:30.1234567", "System.TimeSpan", "time"), null),
        (new("CAST('2024-01-05 00:00:00' AS datetime)", "2024-01-05 00:00:00", "System.DateTime", "datetime"), EnUsDateTime),
        (new("CAST('2024-01-05 13:45:30.123' AS datetime)", "2024-01-05 13:45:30.123", "System.DateTime", "datetime"), EnUsDateTime),
        (new("CAST('2024-01-05 13:45:30.127' AS datetime)", "2024-01-05 13:45:30.127", "System.DateTime", "datetime"), EnUsDateTime),
        (new("CAST('2024-01-05 13:45:30.120' AS datetime)", "2024-01-05 13:45:30.12", "System.DateTime", "datetime"), EnUsDateTime),
        (new("CAST('2024-01-05 13:45:00' AS smalldatetime)", "2024-01-05 13:45:00", "System.DateTime", "smalldatetime"), null),
        (new("CAST('2024-01-05 13:45:30.5' AS datetime2(7))", "2024-01-05 13:45:30.5", "System.DateTime", "datetime2"), EnUsDateTime),
        (new("CAST('2024-01-05 13:45:30.1234567' AS datetime2(7))", "2024-01-05 13:45:30.1234567", "System.DateTime", "datetime2"), EnUsDateTime),
        (new("CAST('2024-01-05 13:45:30.1234567 +02:00' AS datetimeoffset(7))", "2024-01-05 13:45:30.1234567 +02:00", "System.DateTimeOffset", "datetimeoffset"), EnUsDateTimeOffset),
        (new("CAST('2024-01-05 13:45:30 -05:30' AS datetimeoffset(7))", "2024-01-05 13:45:30 -05:30", "System.DateTimeOffset", "datetimeoffset"), EnUsDateTimeOffset),
        (new("CAST('2024-01-05 13:45:30 +00:00' AS datetimeoffset(7))", "2024-01-05 13:45:30 +00:00", "System.DateTimeOffset", "datetimeoffset"), EnUsDateTimeOffset),
        (new("CAST(12.34 AS decimal(10,4))", "12.3400", "System.Decimal", "decimal"), null),
        (new("CAST(-0.5 AS numeric(10,4))", "-0.5000", "System.Decimal", "decimal"), null),
        (new("CAST(12.34 AS money)", "12.3400", "System.Decimal", "money"), null),
        (new("CAST(12.34 AS smallmoney)", "12.3400", "System.Decimal", "smallmoney"), null),
    };

    /// <summary>
    /// The types that keep the text they compared before. The texts are what these queries compared
    /// under the invariant culture, measured on the unmodified provider against a real server.
    /// </summary>
    private static readonly TextRow[] s_unchangedTypes =
    {
        new("CAST(1 AS bit)", "True", "System.Boolean", "bit"),
        new("CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier)", "6f9619ff-8b86-d011-b42d-00c04fc964ff", "System.Guid", "uniqueidentifier"),
        new("CAST('<a x=\"1\">t</a>' AS xml)", "<a x=\"1\">t</a>", "System.String", "xml"),
        new("CAST(42 AS int)", "42", "System.Int32", "int"),
        new("CAST(42 AS bigint)", "42", "System.Int64", "bigint"),
        new("CAST(7 AS smallint)", "7", "System.Int16", "smallint"),
        new("CAST(7 AS tinyint)", "7", "System.Byte", "tinyint"),
        new("CAST('abc' AS varchar(10))", "abc", "System.String", "varchar"),
        new("CAST(N'abc' AS nvarchar(10))", "abc", "System.String", "nvarchar"),
        new("CAST('abc' AS char(5))", "abc  ", "System.String", "char"),
    };

    /// <summary>Rows beyond the table whose type and name are measured too: floating point, a negative integer, a sql_variant.</summary>
    private static readonly TextRow[] s_extraTypes =
    {
        new("CAST(1234567.891 AS float)", "1234567.891", "System.Double", "float"),
        new("CAST(1234.5 AS real)", "1234.5", "System.Single", "real"),
        new("CAST(-1.5 AS float)", "-1.5", "System.Double", "float"),
        new("CAST(-5 AS int)", "-5", "System.Int32", "int"),
        new("CAST(CAST('2024-01-05' AS date) AS sql_variant)", "2024-01-05 00:00:00", "System.DateTime", "sql_variant"),
        new("CAST(CAST('2024-01-05 13:45:30.5 +02:00' AS datetimeoffset(7)) AS sql_variant)", "2024-01-05 13:45:30.5 +02:00", "System.DateTimeOffset", "sql_variant"),
        new("CAST(CAST('13:45:30.5' AS time(7)) AS sql_variant)", "13:45:30.5", "System.TimeSpan", "sql_variant"),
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
            var fragment = new DbAssertSqlServerProvider().Emit(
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
        var conn = new Microsoft.Data.SqlClient.SqlConnection(connStr);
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
    /// rules and the non-Docker tests assume. If it did not, the build must stop for a spec
    /// amendment rather than change an expected text.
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
    /// Every date, time and exact-numeric row compares exactly its ISO text under en-US, cs-CZ and
    /// the invariant culture: that text passes <c>expect.row</c>. For the types that had a
    /// culture-dependent text (date, datetime, datetime2, datetimeoffset) the old en-US text fails.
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
    /// A <c>float</c> holding 1234567.891 compares as <c>1234567.891</c> under cs-CZ, where the
    /// culture's own text would be <c>1234567,891</c>.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Float_ReadUnderCsCz_ComparesAsTheInvariantText()
    {
        var connStr = await _server.ConnectionStringAsync();

        var outcome = await RunTextAsync(connStr, "SELECT CAST(1234567.891 AS float) AS v", "1234567.891", "cs-CZ");

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Pass, outcome.Verdict);
        Assert.Equal("1234567,891", 1234567.891d.ToString(CultureInfo.GetCultureInfo("cs-CZ")));
    }

    /// <summary>The floating-point, negative-integer and sql_variant rows compare their text under each culture.</summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task FloatingPointNegativeIntegerAndSqlVariant_ComparePortableText_UnderEachCulture()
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
    /// The types whose text is not rewritten (bit, uniqueidentifier, xml, integers, characters)
    /// compare the text the unmodified provider compared under the invariant culture.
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
        const string Sql = "SELECT CAST('2024-01-05' AS date) AS v";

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
    /// A binary column fails whatever the expected text is (<c>System.Byte[]</c> and <c>null</c>
    /// included): the observation names the column and the driver's type name and never reports
    /// <c>System.Byte[]</c> as the actual value.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task BinaryColumn_FailsWhateverIsExpected_NamingTheColumnAndTheTypeName()
    {
        var connStr = await _server.ConnectionStringAsync();
        const string Sql = "SELECT CAST(0x0102 AS varbinary(8)) AS v";
        var (_, typeName) = await MeasureAsync(connStr, Sql);
        Assert.Equal("varbinary", typeName);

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

        var outcome = await RunTextAsync(connStr, "SELECT CAST(NULL AS varbinary(8)) AS v", "null", string.Empty);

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
            connStr, "SELECT CAST(0x0102 AS varbinary(8)) AS b, N'ok' AS t", "ok", string.Empty, column: "t");

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Pass, outcome.Verdict);
    }
}
