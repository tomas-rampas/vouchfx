// DbAssertMongodbProvider Docker-gated end-to-end execution tests.
//
// Mirrors DbAssertSqlServerDockerTests.cs.  Proves that the emitted CSX fragment
// executes correctly against a real MongoDB container started via SuiteTopology
// (the AppHost fixture with Aspire.AppHost.Sdk).
//
// Three verdict scenarios are exercised:
//   Pass          — filter matches the seeded document and count/field expectations are met.
//   Fail          — filter matches documents but count expectation is wrong.
//   EnvironmentError — connection key absent from Vars.
// Further scenarios pin the compared text of a BSON Date under non-Gregorian cultures, a field the
// document does not contain, an explicit BSON null, and a filter that matches no document.
//
// Run with:  dotnet test --filter "requires=docker&FullyQualifiedName~DbAssertMongodbDocker"
// Excluded from non-Docker CI: dotnet test --filter "requires!=docker"
//
// Design notes:
//   • The test starts a SuiteTopology with a single MongoDB dependency ("testmongo").
//   • EnvironmentMapper wires the dependency as builder.AddMongoDB("testmongo").AddDatabase("testmongodb"),
//     producing a connection string whose URI path is "/testmongodb".
//   • After startup, the conn string is read from DiscoveredServices and staged in
//     Vars under VarKeys.Connection("testmongo").
//   • A seed MongoClient inserts { orderId: 1, status: "SHIPPED" } into testmongodb.orders.
//   • The provider emits a fragment; CsxAssembler + CompileOnce + RunIsolatedAsync execute it.
//   • MongoDB.Driver and MongoDB.Bson are added to additionalReferencePaths (compile-ref only,
//     never collectible ALC — §5 memory-model invariant).
//   • Do NOT run this test locally or in CI unless Docker is available and
//     mongo:7 is pre-pulled (or Docker Hub is reachable).
using System.Globalization;
using System.Text.Json;
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Authoring.Model;
using Vouchfx.Engine.Compilation;
using Vouchfx.Engine.Orchestration;
using Vouchfx.Sdk;
using Vouchfx.Steps.DbAssert.Mongodb;
using Xunit;
using Xunit.Abstractions;

namespace Vouchfx.Engine.Orchestration.Tests;

/// <summary>
/// Docker-gated end-to-end execution tests for <see cref="DbAssertMongodbProvider"/>.
/// Requires a running Docker daemon with a MongoDB image available.
/// </summary>
/// <remarks>
/// This test class carries <c>[Trait("requires","docker")]</c> on every method so it is
/// excluded from the non-Docker CI filter (<c>dotnet test --filter "requires!=docker"</c>).
/// The test assembly already carries <c>&lt;IsAspireHost&gt;true&lt;/IsAspireHost&gt;</c>
/// and <c>Aspire.AppHost.Sdk</c>, which embed the <c>dcpclipath</c> metadata required by
/// <see cref="SuiteTopology.StartAsync"/>.
/// </remarks>
public sealed class DbAssertMongodbDockerTests
{
    private readonly ITestOutputHelper _output;

    /// <summary>Short name of this test assembly (carries DCP metadata).</summary>
    private const string AppHostAssemblyName = "Vouchfx.Engine.Orchestration.Tests";

    /// <summary>
    /// Startup timeout for MongoDB.  120 s is generous for docker pull + container start
    /// of mongo:7 on CI (typically completes in 20-40 s when the image is cached).
    /// </summary>
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Logical name of the MongoDB dependency under test.</summary>
    private const string DepName = "testmongo";

    /// <summary>
    /// Database name as produced by EnvironmentMapper for dependency name "testmongo":
    /// builder.AddMongoDB("testmongo").AddDatabase("testmongodb") → URI path "/testmongodb".
    /// </summary>
    private const string DbName = DepName + "db";

    /// <summary>Collection to insert seed documents into and query against.</summary>
    private const string CollectionName = "orders";

    public DbAssertMongodbDockerTests(ITestOutputHelper output) => _output = output;

    // ── Shared compile-reference paths ────────────────────────────────────────

    /// <summary>
    /// Additional Roslyn metadata references for the emitted CSX body.
    /// MongoDB.Driver and MongoDB.Bson are required by the emitted helper class.
    /// These are compile-time references only; at runtime the assemblies resolve
    /// from the Default ALC (§5 memory-model invariant).
    /// </summary>
    private static readonly IReadOnlyList<string> s_additionalRefs = new[]
    {
        typeof(MongoDB.Driver.MongoClient).Assembly.Location,
        typeof(MongoDB.Bson.BsonDocument).Assembly.Location,
        typeof(System.Text.Json.JsonSerializer).Assembly.Location,
        typeof(System.Text.RegularExpressions.Regex).Assembly.Location,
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
    /// Builds the Aspire environment spec for a single MongoDB dependency.
    /// </summary>
    private static EnvironmentSpec BuildEnv() =>
        new EnvironmentSpec(
            Services: null,
            Dependencies: new Dictionary<string, DependencySpec>
            {
                [DepName] = new DependencySpec(Type: "mongodb", Version: null, Extra: null),
            },
            Seed: null,
            ImageRegistry: null,
            ImagePullPolicy: null);

    /// <summary>
    /// Seeds the test database by inserting one document via a direct MongoClient.
    /// Explicit Dispose() in finally (§13.3.1 — no using var).
    /// </summary>
    private static async Task SeedAsync(string connStr)
    {
        MongoDB.Driver.MongoClient? client = null;
        try
        {
            client = new MongoDB.Driver.MongoClient(connStr);
            var db = client.GetDatabase(DbName);
            var coll = db.GetCollection<MongoDB.Bson.BsonDocument>(CollectionName);

            // Drop and recreate to guarantee a known state for repeated runs.
            await coll.DeleteManyAsync(MongoDB.Bson.BsonDocument.Parse("{}")).ConfigureAwait(false);

            var doc = MongoDB.Bson.BsonDocument.Parse("{\"orderId\": 1, \"status\": \"SHIPPED\"}");
            await coll.InsertOneAsync(doc).ConfigureAwait(false);
        }
        finally
        {
            client?.Dispose();
        }
    }

    /// <summary>
    /// Replaces the contents of the orders collection with the given documents.
    /// Explicit Dispose() in finally (§13.3.1 — no using var).
    /// </summary>
    private static async Task SeedDocumentsAsync(string connStr, params MongoDB.Bson.BsonDocument[] documents)
    {
        MongoDB.Driver.MongoClient? client = null;
        try
        {
            client = new MongoDB.Driver.MongoClient(connStr);
            var coll = client.GetDatabase(DbName).GetCollection<MongoDB.Bson.BsonDocument>(CollectionName);
            await coll.DeleteManyAsync(MongoDB.Bson.BsonDocument.Parse("{}")).ConfigureAwait(false);
            if (documents.Length > 0)
            {
                await coll.InsertManyAsync(documents).ConfigureAwait(false);
            }
        }
        finally
        {
            client?.Dispose();
        }
    }

    private static DbAssertMongodbModel ModelFor(string filter, long? count, params (string Field, string Value)[] expected) =>
        new(
            Target: DepName,
            Collection: CollectionName,
            Filter: filter,
            Expect: new MongoExpectation(
                Count: count,
                Document: expected.Length == 0
                    ? null
                    : expected.ToDictionary(e => e.Field, e => e.Value, StringComparer.Ordinal)));

    /// <summary>Starts a MongoDB topology and seeds it; returns the topology and the staged Vars.</summary>
    private static async Task<(SuiteTopology Suite, Dictionary<string, object?> Vars)> StartSeededAsync(
        params MongoDB.Bson.BsonDocument[] documents)
    {
        var suite = await SuiteTopology.StartAsync(
            environment: BuildEnv(),
            appHostAssemblyName: AppHostAssemblyName,
            startupTimeout: StartupTimeout);
        try
        {
            var connStr = suite.DiscoveredServices[DepName] as string;
            Assert.False(string.IsNullOrWhiteSpace(connStr),
                $"DiscoveredServices['{DepName}'] must be a non-empty connection string.");
            await SeedDocumentsAsync(connStr!, documents);
            var vars = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [VarKeys.Connection(DepName)] = connStr,
            };
            return (suite, vars);
        }
        catch
        {
            await suite.DisposeAsync();
            throw;
        }
    }

    /// <summary>Runs the step with <see cref="CultureInfo.CurrentCulture"/> set, then restores it.</summary>
    private static async Task<StepOutcome> RunUnderCultureAsync(
        CultureInfo culture,
        DbAssertMongodbModel model,
        string stepId,
        Dictionary<string, object?> vars)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            return await RunStepAsync(model, stepId, vars);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    /// <summary>
    /// Emits the fragment for a <c>db-assert.mongodb</c> step, assembles it,
    /// compiles it once, and executes it with the supplied <c>Vars</c> dictionary.
    /// Returns the <see cref="StepOutcome"/> written by the emitted helper.
    /// </summary>
    private static async Task<StepOutcome> RunStepAsync(
        DbAssertMongodbModel model,
        string stepId,
        Dictionary<string, object?> vars)
    {
        var provider = new DbAssertMongodbProvider();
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
    /// When the seeded document matches <c>expect.count=1</c> and
    /// <c>expect.document["status"]="SHIPPED"</c>, the step outcome must be
    /// <see cref="Verdict.Pass"/>.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Execute_MatchingCountAndField_ReturnsPass()
    {
        var env = BuildEnv();
        await using var suite = await SuiteTopology.StartAsync(
            environment: env,
            appHostAssemblyName: AppHostAssemblyName,
            startupTimeout: StartupTimeout);

        var connStr = suite.DiscoveredServices[DepName] as string;
        Assert.False(string.IsNullOrWhiteSpace(connStr),
            $"DiscoveredServices['{DepName}'] must be a non-empty connection string.");

        await SeedAsync(connStr!);
        _output.WriteLine("Seed: orders collection populated with {orderId:1, status:\"SHIPPED\"}.");

        var model = new DbAssertMongodbModel(
            Target: DepName,
            Collection: CollectionName,
            Filter: "{\"orderId\": 1}",
            Expect: new MongoExpectation(
                Count: 1L,
                Document: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["status"] = "SHIPPED",
                }));

        var vars = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [VarKeys.Connection(DepName)] = connStr,
        };

        var outcome = await RunStepAsync(model, "assert-mongo", vars);

        _output.WriteLine($"Verdict: {outcome.Verdict}, DurationMs: {outcome.DurationMs}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Pass, outcome.Verdict);
        Assert.True(outcome.DurationMs >= 0, "DurationMs must be non-negative.");
        Assert.NotNull(outcome.Observation);
    }

    /// <summary>
    /// When the seeded collection has 1 document but <c>expect.count=99</c>, the step
    /// outcome must be <see cref="Verdict.Fail"/> with a count-mismatch observation.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Execute_CountMismatch_ReturnsFail()
    {
        var env = BuildEnv();
        await using var suite = await SuiteTopology.StartAsync(
            environment: env,
            appHostAssemblyName: AppHostAssemblyName,
            startupTimeout: StartupTimeout);

        var connStr = suite.DiscoveredServices[DepName] as string;
        Assert.False(string.IsNullOrWhiteSpace(connStr));
        await SeedAsync(connStr!);

        var model = new DbAssertMongodbModel(
            Target: DepName,
            Collection: CollectionName,
            Filter: "{}",
            Expect: new MongoExpectation(Count: 99L, Document: null));

        var vars = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [VarKeys.Connection(DepName)] = connStr,
        };

        var outcome = await RunStepAsync(model, "assert-mongo-count-fail", vars);

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Fail, outcome.Verdict);
        Assert.NotNull(outcome.Observation);
        Assert.Contains("count", outcome.Observation, StringComparison.Ordinal);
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
        var model = new DbAssertMongodbModel(
            Target: "missing-dep",
            Collection: CollectionName,
            Filter: "{}",
            Expect: new MongoExpectation(Count: 1L, Document: null));

        // Deliberately absent: no VarKeys.Connection("missing-dep") in Vars.
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        var outcome = await RunStepAsync(model, "assert-mongo-env-error", vars);

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.EnvironmentError, outcome.Verdict);
        Assert.NotNull(outcome.Observation);
        Assert.Contains("error", outcome.Observation, StringComparison.OrdinalIgnoreCase);
    }

    // ── BSON Date text ────────────────────────────────────────────────────────

    /// <summary>
    /// A BSON Date compares as <c>2024-01-05T13:45:30.123Z</c> whatever the calendar of the
    /// process culture: the same text passes under <c>ar-SA</c> (Umm al-Qura, a culture built with that
    /// calendar explicitly because the default calendar of <c>ar-SA</c> depends on the platform's ICU data)
    /// and <c>th-TH</c> (Thai Buddhist).
    /// </summary>
    [Theory]
    [InlineData("ar-SA")]
    [InlineData("th-TH")]
    [Trait("requires", "docker")]
    public async Task Execute_BsonDate_PassesTheIsoTextUnderNonGregorianCultures(string cultureName)
    {
        // Built as MongodbEvaluationHarness.ArabicSaudiArabiaUmmAlQuraCulture builds it in the provider's unit tests.
        var culture = (CultureInfo)CultureInfo.GetCultureInfo(cultureName).Clone();
        if (cultureName == "ar-SA")
        {
            culture.DateTimeFormat.Calendar = new UmAlQuraCalendar();
        }

        Assert.False(
            culture.DateTimeFormat.Calendar is GregorianCalendar,
            $"{cultureName}, as the test builds it, is Gregorian; the test would prove nothing.");
        var (suite, vars) = await StartSeededAsync(new MongoDB.Bson.BsonDocument
        {
            { "orderId", 1 },
            { "placedAt", new MongoDB.Bson.BsonDateTime(new DateTime(2024, 1, 5, 13, 45, 30, 123, DateTimeKind.Utc)) },
        });
        await using var _ = suite;

        var outcome = await RunUnderCultureAsync(
            culture,
            ModelFor("{\"orderId\": 1}", 1L, ("placedAt", "2024-01-05T13:45:30.123Z")),
            "assert-mongo-date",
            vars);

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Pass, outcome.Verdict);
    }

    // ── A field the document does not contain ─────────────────────────────────

    /// <summary>
    /// A field the document does not contain fails whatever the expected text (including
    /// <c>null</c>), naming the field and listing the field names present, never their values.
    /// </summary>
    [Theory]
    [InlineData("null")]
    [InlineData("SHIPPED")]
    [Trait("requires", "docker")]
    public async Task Execute_MissingField_FailsWhateverTheExpectedText(string expected)
    {
        var (suite, vars) = await StartSeededAsync(
            MongoDB.Bson.BsonDocument.Parse("{\"orderId\": 1, \"status\": \"SHIPPED\"}"));
        await using var _ = suite;

        var outcome = await RunStepAsync(
            ModelFor("{\"orderId\": 1}", null, ("statuz", expected)),
            "assert-mongo-missing-field",
            vars);

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Fail, outcome.Verdict);
        using var json = JsonDocument.Parse(outcome.Observation!);
        var body = json.RootElement.GetProperty("missingField");
        Assert.Equal("statuz", body.GetProperty("field").GetString());
        Assert.Equal(expected, body.GetProperty("expected").GetString());
        var names = body.GetProperty("documentFields").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("status", names);
        Assert.Contains("orderId", names);
        Assert.Contains("_id", names);
        Assert.DoesNotContain("SHIPPED", names);
        var withoutExpected = outcome.Observation!.Replace(
            "\"expected\":" + JsonSerializer.Serialize(expected), string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("SHIPPED", withoutExpected, StringComparison.Ordinal);
    }

    // ── An explicit BSON null ─────────────────────────────────────────────────

    /// <summary>A field that is present and holds BSON null passes <c>null</c> and fails other text with actual <c>null</c>.</summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Execute_ExplicitBsonNull_PassesNullAndFailsOtherTextWithActualNull()
    {
        var (suite, vars) = await StartSeededAsync(MongoDB.Bson.BsonDocument.Parse("{\"orderId\": 1, \"f\": null}"));
        await using var _ = suite;

        var pass = await RunStepAsync(
            ModelFor("{\"orderId\": 1}", null, ("f", "null")), "assert-mongo-null-pass", vars);
        Assert.Equal(Verdict.Pass, pass.Verdict);

        var fail = await RunStepAsync(
            ModelFor("{\"orderId\": 1}", null, ("f", "x")), "assert-mongo-null-fail", vars);
        _output.WriteLine($"Verdict: {fail.Verdict}, Observation: {fail.Observation}");
        Assert.Equal(Verdict.Fail, fail.Verdict);
        using var json = JsonDocument.Parse(fail.Observation!);
        Assert.Equal("f", json.RootElement.GetProperty("field").GetString());
        Assert.Equal("x", json.RootElement.GetProperty("expected").GetString());
        Assert.Equal("null", json.RootElement.GetProperty("actual").GetString());
    }

    // ── No document matched ───────────────────────────────────────────────────

    private static void AssertNoDocumentObservation(StepOutcome outcome)
    {
        Assert.Equal(Verdict.Fail, outcome.Verdict);
        using var json = JsonDocument.Parse(outcome.Observation!);
        var body = json.RootElement.GetProperty("noDocument");
        Assert.Equal(0, body.GetProperty("matched").GetInt32());
        Assert.Equal(
            "status",
            Assert.Single(body.GetProperty("expectedFields").EnumerateArray()).GetString());
        Assert.False(json.RootElement.TryGetProperty("count", out _));
        Assert.DoesNotContain("\"actual\"", outcome.Observation!, StringComparison.Ordinal);
    }

    /// <summary><c>expect.document</c> over a filter that matches nothing fails as "no document matched", with no actual.</summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Execute_DocumentExpectationOverNoMatch_FailsAsNoDocument()
    {
        var (suite, vars) = await StartSeededAsync(MongoDB.Bson.BsonDocument.Parse("{\"orderId\": 1, \"status\": \"SHIPPED\"}"));
        await using var _ = suite;

        var outcome = await RunStepAsync(
            ModelFor("{\"orderId\": 99}", null, ("status", "null")), "assert-mongo-no-document", vars);

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        AssertNoDocumentObservation(outcome);
    }

    /// <summary>With <c>count: 1</c> added, the no-document observation still takes precedence over the count mismatch.</summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Execute_DocumentExpectationOverNoMatchWithCount_StillFailsAsNoDocument()
    {
        var (suite, vars) = await StartSeededAsync(MongoDB.Bson.BsonDocument.Parse("{\"orderId\": 1, \"status\": \"SHIPPED\"}"));
        await using var _ = suite;

        var outcome = await RunStepAsync(
            ModelFor("{\"orderId\": 99}", 1L, ("status", "null")), "assert-mongo-no-document-count", vars);

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        AssertNoDocumentObservation(outcome);
    }

    /// <summary><c>count: 0</c> with no <c>document</c> over a filter that matches nothing still passes.</summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Execute_CountZeroWithoutDocumentOverNoMatch_Passes()
    {
        var (suite, vars) = await StartSeededAsync(MongoDB.Bson.BsonDocument.Parse("{\"orderId\": 1, \"status\": \"SHIPPED\"}"));
        await using var _ = suite;

        var outcome = await RunStepAsync(
            ModelFor("{\"orderId\": 99}", 0L), "assert-mongo-count-zero", vars);

        _output.WriteLine($"Verdict: {outcome.Verdict}, Observation: {outcome.Observation}");
        Assert.Equal(Verdict.Pass, outcome.Verdict);
    }
}
