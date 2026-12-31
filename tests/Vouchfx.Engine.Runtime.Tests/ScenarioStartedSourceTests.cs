// Vouchfx.Engine.Runtime.Tests — the `file` and `contentHash` of `scenario-started` events. No Docker.
//
// The scenarios here are either refused before any topology, or run against an in-memory topology
// handed over by a registered environment driver, so nothing on these paths starts a container.

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Abstractions.Events;
using Vouchfx.Engine.Authoring;
using Vouchfx.Engine.Authoring.Ast;
using Vouchfx.Engine.Authoring.Model;
using Vouchfx.Engine.Orchestration;
using Vouchfx.Engine.Orchestration.Environments;
using Vouchfx.Sdk;
using Vouchfx.Steps.Script.Csharp;
using Xunit;

namespace Vouchfx.Engine.Runtime.Tests;

public sealed class ScenarioStartedSourceTests : IDisposable
{
    // The published SHA-256 test vector for the three bytes "abc" (FIPS 180-2, appendix B.1).
    private const string AbcHash = "sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

    private static readonly System.Reflection.Assembly[] s_providers = { typeof(ScriptCsharpProvider).Assembly };
    private static readonly StepKindRegistry s_kinds = StepKindRegistry.BuildAndFreeze(s_providers);

    // Schema-invalid (an unknown key on the step), but the YAML parses and the AST builds.
    private const string RefusedYaml = """
        steps:
          - id: noop
            type: script.csharp
            bogus: nope
            code: |
              Vars["k"] = "v";
        """;

    private const string RunnableYaml = """
        environment:
          source:
            driver: in-memory
            config: unused.yaml
        steps:
          - id: noop
            type: script.csharp
            code: |
              Vars["k"] = "v";
        """;

    private const string DuplicateStepIdYaml = """
        steps:
          - id: dup
            type: script.csharp
            code: |
              Vars["k"] = "one";
          - id: dup
            type: script.csharp
            code: |
              Vars["k"] = "two";
        """;

    private readonly string _directory = Directory.CreateTempSubdirectory("vouchfx-started-source-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort temp cleanup; a locked file must not fail the test.
        }
    }

    // ── The recorded values ───────────────────────────────────────────────────

    [Fact]
    public void ScenarioStartedLine_CarriesRelativeFileAndContentHash()
    {
        var file = Path.Combine(_directory, "payments", "refunds", "orders.e2e.yaml");

        var started = Started(ScenarioFileIdentity.Create(_directory, file, "abc"u8));

        Assert.Equal("payments/refunds/orders.e2e.yaml", started.File);
        Assert.Equal(AbcHash, started.ContentHash);
    }

    [Fact]
    public void ScenarioStartedLine_NeverCarriesARootedPath()
    {
        // A file outside the root: a sibling directory, whose relative path starts with "..".
        var outside = Path.Combine(_directory, "other", "orders.e2e.yaml");
        var started = Started(ScenarioFileIdentity.Create(Path.Combine(_directory, "suites"), outside, "abc"u8));
        Assert.Equal("orders.e2e.yaml", started.File);

        // Path.GetRelativePath returns a rooted path when the two paths share no root. Both forms
        // are given as text, so each is checked on every operating system.
        Assert.Equal("orders.e2e.yaml", ScenarioFileIdentity.ToRecordedPath("/srv/suites/orders.e2e.yaml"));
        Assert.Equal("orders.e2e.yaml", ScenarioFileIdentity.ToRecordedPath(@"D:\suites\orders.e2e.yaml"));
        Assert.Equal("orders.e2e.yaml", ScenarioFileIdentity.ToRecordedPath("d:/suites/orders.e2e.yaml"));
        Assert.Equal("orders.e2e.yaml", ScenarioFileIdentity.ToRecordedPath(@"\\server\share\orders.e2e.yaml"));
        Assert.Equal("orders.e2e.yaml", ScenarioFileIdentity.ToRecordedPath(@"..\..\orders.e2e.yaml"));
        Assert.Equal("orders.e2e.yaml", ScenarioFileIdentity.ToRecordedPath(@"x\..\..\orders.e2e.yaml"));

        // Only a segment of exactly ".." counts; a name that starts with two dots does not.
        Assert.Equal("..drafts/orders.e2e.yaml", ScenarioFileIdentity.ToRecordedPath(@"..drafts\orders.e2e.yaml"));
    }

    // ── Every runner path ─────────────────────────────────────────────────────

    [Fact]
    public async Task SequentialAndParallelRunners_EmitTheSameFileAndHash()
    {
        var names = new[] { "first", "second" };
        var identities = names.Select(Identity).ToArray();
        var asts = new[] { Build(RefusedYaml), Build(RefusedYaml) };
        var yamls = new[] { RefusedYaml, RefusedYaml };
        var sequentialPath = Path.Combine(_directory, "sequential.jsonl");
        var parallelPath = Path.Combine(_directory, "parallel.jsonl");

        await ScenarioRunner.RunSuiteAsync(asts, names, yamls, s_providers, "no-host", new StringWriter(),
            eventsReportPath: sequentialPath, fileIdentities: identities);
        await ParallelSuiteRunner.RunParallelAsync(asts, names, yamls, s_providers, "no-host", new StringWriter(),
            eventsReportPath: parallelPath, fileIdentities: identities);

        var expected = Expected(names);
        Assert.Equal(expected, StartedLines(File.ReadAllLines(sequentialPath)));
        Assert.Equal(expected, StartedLines(File.ReadAllLines(parallelPath)));
    }

    /// <summary>
    /// A refused scenario ahead of runnable ones passes through the shared-topology loop, not the
    /// completion path without a topology, so this pins that the loop indexes the identities by
    /// scenario.
    /// </summary>
    [Fact]
    public async Task SequentialRunner_RefusedScenarioBesideRunnableOnes_EachCarriesItsOwnFile()
    {
        var names = new[] { "refused", "second", "third" };
        var yamls = new[] { RefusedYaml, RunnableYaml, RunnableYaml };
        var archive = Path.Combine(_directory, "events.jsonl");
        var driver = new InMemoryDriver();

        var result = await ScenarioRunner.RunSuiteAsync(yamls.Select(Build).ToArray(), names, yamls, s_providers,
            "no-host", new StringWriter(), eventsReportPath: archive,
            environmentDrivers: new EnvironmentDriverRegistry(new[] { driver }),
            fileIdentities: names.Select(Identity).ToArray());

        Assert.Equal(1, driver.Acquisitions);
        Assert.Equal(
            new[] { Verdict.Inconclusive, Verdict.Pass, Verdict.Pass },
            result.ScenarioVerdicts.Select(s => s.Verdict));
        Assert.Equal(Expected(names), StartedLines(File.ReadAllLines(archive)));
    }

    /// <summary>
    /// An environment that must be recreated makes the sequential runner delegate to the parallel
    /// one, where a list that is not forwarded would compile and lose the fields silently.
    /// </summary>
    [Fact]
    public async Task SequentialRunner_EnvironmentIsRecreated_ForwardsTheFiles()
    {
        var names = new[] { "first", "second" };
        var yamls = new[] { RunnableYaml, RunnableYaml };
        var archive = Path.Combine(_directory, "events.jsonl");
        var driver = new InMemoryDriver { Reuse = EnvironmentReusePolicy.Recreate };

        await ScenarioRunner.RunSuiteAsync(yamls.Select(Build).ToArray(), names, yamls, s_providers,
            "no-host", new StringWriter(), eventsReportPath: archive,
            environmentDrivers: new EnvironmentDriverRegistry(new[] { driver }),
            fileIdentities: names.Select(Identity).ToArray());

        Assert.Equal(2, driver.Acquisitions);
        Assert.Equal(Expected(names), StartedLines(File.ReadAllLines(archive)));
    }

    /// <summary>The doors of the scenario core that end a scenario before it runs.</summary>
    [Theory]
    [InlineData("parse", DuplicateStepIdYaml, "Parse / AST error")]
    [InlineData("authoring", RunnableYaml, "environment.source.driver")]
    [InlineData("configuration", RunnableYaml, "Environment configuration error")]
    [InlineData("startup", RunnableYaml, "in-memory start-up failure")]
    public async Task ScenarioCore_EndsBeforeRunning_StillCarriesTheFile(string door, string yaml, string cause)
    {
        var driver = new InMemoryDriver
        {
            StartFailure = door switch
            {
                "configuration" => new ArgumentException("in-memory configuration failure"),
                "startup" => new OrchestrationException(new OrchestrationErrorInfo(
                    OrchestrationErrorKind.Provision, "in-memory", null, null, "in-memory start-up failure")),
                _ => null,
            },
        };
        var drivers = door == "authoring"
            ? EnvironmentDriverRegistry.BuiltIn
            : new EnvironmentDriverRegistry(new[] { driver });

        var result = await ScenarioRunner.RunScenarioOwningTopologyAsync(s_kinds, yaml, "only",
            Array.Empty<SecurityDeclarationIdentity>(), "no-host", new StringWriter(), null, null,
            CancellationToken.None, drivers, Identity("only"));

        Assert.Contains(result.Buffer, line => line.Contains(cause, StringComparison.Ordinal));
        Assert.Equal(Expected("only"), StartedLines(result.Buffer));
    }

    [Theory]
    [InlineData("""Vars["k"] = "v";""", Verdict.Pass)]
    [InlineData("this is not C# &&&", Verdict.Inconclusive)]
    public async Task RunningScenario_LiveStreamAndArchive_CarryTheSameFileAndHash(string code, Verdict expectedVerdict)
    {
        var yaml = $"""
            steps:
              - id: only-step
                type: script.csharp
                code: |
                  {code}
            """;
        var pipeline = ProviderPipeline.Compile(Build(yaml), s_kinds, "started-source");
        Assert.Null(pipeline.Failure);
        var livePath = Path.Combine(_directory, "live.jsonl");
        var archive = new List<string>();
        Verdict verdict;

        await using (var pump = new LiveEventPump(livePath))
        {
            verdict = await ScenarioRunner.RunScenarioAgainstTopologyAsync(
                Build(yaml), "only", "run-1", new InMemoryTopology(), pipeline.Assembled!,
                pipeline.CompileReferencePaths, pipeline.HostResourcePlan, archive,
                new NullScenarioIsolation(), new StringWriter(), seedBaseDirectory: null,
                CancellationToken.None, livePump: pump, fileIdentity: Identity("only"));
        }

        Assert.Equal(expectedVerdict, verdict);
        Assert.Equal(Expected("only"), StartedLines(archive));
        Assert.Equal(Expected("only"), StartedLines(File.ReadAllLines(livePath)));
    }

    /// <summary>
    /// The three places where the fan-out writes a slot's buffer itself, because no core returned one.
    /// </summary>
    [Theory]
    [InlineData("before-start", Verdict.Inconclusive, "Cancelled before this scenario started")]
    [InlineData("mid-run", Verdict.Inconclusive, "Cancelled while this scenario was running.")]
    [InlineData("crash", Verdict.EnvironmentError, "Scenario did not complete: InvalidOperationException.")]
    public async Task ParallelRunner_SlotCancelledOrCrashed_StillCarriesTheFile(
        string door, Verdict expectedVerdict, string cause)
    {
        var names = new[] { "first", "second" };
        var archive = Path.Combine(_directory, "events.jsonl");
        using var cancellation = new CancellationTokenSource();
        if (door == "before-start")
        {
            cancellation.Cancel();
        }

        var result = await ParallelSuiteRunner.RunParallelCoreAsync(
            s_kinds, new[] { Build(RefusedYaml), Build(RefusedYaml) }, names, new[] { RefusedYaml, RefusedYaml },
            appHostAssemblyName: null, new StringWriter(), diffLookup: (_, _) => null, maxConcurrency: 2,
            runScenario: (_, _, _, _, _, _, _, _, _, _) => throw (door == "mid-run"
                ? new OperationCanceledException()
                : new InvalidOperationException("boom")),
            seedBaseDirectory: null, eventsReportPath: archive,
            fileIdentities: names.Select(Identity).ToArray(), ct: cancellation.Token);

        var lines = File.ReadAllLines(archive);
        Assert.Equal(expectedVerdict, result.Verdict);
        Assert.Equal(2, lines.Count(line => line.Contains(cause, StringComparison.Ordinal)));
        Assert.Equal(Expected(names), StartedLines(lines));
    }

    // ── The optional list ─────────────────────────────────────────────────────

    [Fact]
    public async Task FileIdentitiesOfTheWrongLength_ThrowInBothRunners()
    {
        var asts = new[] { Build(RefusedYaml), Build(RefusedYaml) };
        var names = new[] { "first", "second" };
        var yamls = new[] { RefusedYaml, RefusedYaml };
        var tooShort = new[] { Identity("first") };

        var sequential = await Assert.ThrowsAsync<ArgumentException>(() => ScenarioRunner.RunSuiteAsync(
            asts, names, yamls, s_providers, "no-host", new StringWriter(), fileIdentities: tooShort));
        var parallel = await Assert.ThrowsAsync<ArgumentException>(() => ParallelSuiteRunner.RunParallelAsync(
            asts, names, yamls, s_providers, "no-host", new StringWriter(), fileIdentities: tooShort));

        Assert.Contains("fileIdentities", sequential.Message, StringComparison.Ordinal);
        Assert.Contains("fileIdentities", parallel.Message, StringComparison.Ordinal);

        // No scenarios at all: the list is still one too long, and neither runner may ignore it.
        var noAsts = Array.Empty<ScenarioAst>();
        var noText = Array.Empty<string>();
        await Assert.ThrowsAsync<ArgumentException>(() => ScenarioRunner.RunSuiteAsync(
            noAsts, noText, noText, s_providers, "no-host", new StringWriter(), fileIdentities: tooShort));
        await Assert.ThrowsAsync<ArgumentException>(() => ParallelSuiteRunner.RunParallelAsync(
            noAsts, noText, noText, s_providers, "no-host", new StringWriter(), fileIdentities: tooShort));
    }

    [Fact]
    public async Task FileIdentitiesOmitted_LeaveBothFieldsOffTheLine()
    {
        var asts = new[] { Build(RefusedYaml) };
        var names = new[] { "only" };
        var yamls = new[] { RefusedYaml };
        var sequentialPath = Path.Combine(_directory, "sequential.jsonl");
        var parallelPath = Path.Combine(_directory, "parallel.jsonl");

        await ScenarioRunner.RunSuiteAsync(asts, names, yamls, s_providers, "no-host", new StringWriter(),
            eventsReportPath: sequentialPath);
        await ParallelSuiteRunner.RunParallelAsync(asts, names, yamls, s_providers, "no-host", new StringWriter(),
            eventsReportPath: parallelPath);

        foreach (var path in new[] { sequentialPath, parallelPath })
        {
            var line = Assert.Single(File.ReadAllLines(path), IsStarted);
            using var document = JsonDocument.Parse(line);
            Assert.False(document.RootElement.TryGetProperty("file", out _));
            Assert.False(document.RootElement.TryGetProperty("contentHash", out _));
        }
    }

    // ── The source gate ───────────────────────────────────────────────────────

    /// <summary>
    /// A <c>scenario-started</c> event constructed outside <c>StepEventBuilder</c> would compile
    /// without the file identity and drop both fields for the scenarios that reach it.
    /// </summary>
    [Fact]
    public void EveryScenarioStartedEmission_InRuntime_GoesThroughScenarioStartedLine()
    {
        var runtimeRoot = Path.Combine(RepositoryRoot(), "src", "Engine", "Vouchfx.Engine.Runtime");
        var separator = Path.DirectorySeparatorChar;

        var constructing = Directory
            .GetFiles(runtimeRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{separator}bin{separator}", StringComparison.Ordinal)
                && !path.Contains($"{separator}obj{separator}", StringComparison.Ordinal))
            .SelectMany(path => Regex
                .Matches(
                    File.ReadAllText(path),
                    @"new\s+(?:[\w.:]+\.)?ScenarioStartedEvent\b|\bScenarioStartedEvent\??\s+\w+\s*=\s*new\s*\(")
                .Select(_ => Path.GetRelativePath(runtimeRoot, path)));

        Assert.Equal("StepEventBuilder.cs", Assert.Single(constructing));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static ScenarioAst Build(string yaml) => AstBuilder.Build(YamlDocumentParser.Parse(yaml), s_kinds);

    /// <summary>A distinct path and hash for each scenario name.</summary>
    private ScenarioFileIdentity Identity(string name) => ScenarioFileIdentity.Create(
        _directory, Path.Combine(_directory, "nested", name + ".e2e.yaml"), Encoding.UTF8.GetBytes(name));

    private (string? ScenarioId, string? File, string? ContentHash)[] Expected(params string[] names) => names
        .Select(name => ((string?)name, (string?)$"nested/{name}.e2e.yaml", (string?)Identity(name).ContentHash))
        .ToArray();

    private static (string? ScenarioId, string? File, string? ContentHash)[] StartedLines(IEnumerable<string> lines)
        => lines.Where(IsStarted).Select(Read).ToArray();

    private static bool IsStarted(string line)
    {
        using var document = JsonDocument.Parse(line);
        return document.RootElement.GetProperty("type").GetString() == EventTypes.ScenarioStarted;
    }

    private static (string? ScenarioId, string? File, string? ContentHash) Read(string line)
    {
        using var document = JsonDocument.Parse(line);
        string? Text(string name) =>
            document.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
        return (Text("scenarioId"), Text("file"), Text("contentHash"));
    }

    private static (string? ScenarioId, string? File, string? ContentHash) Started(ScenarioFileIdentity identity)
        => Read(StepEventBuilder.ScenarioStartedLine("run-1", DateTimeOffset.UnixEpoch, "only", identity));

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "vouchfx.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }

    /// <summary>An environment driver that hands over an empty in-memory topology.</summary>
    private sealed class InMemoryDriver : IEnvironmentDriver
    {
        public string Id => "in-memory";

        internal EnvironmentReusePolicy Reuse { get; init; } = EnvironmentReusePolicy.Reuse;

        internal Exception? StartFailure { get; init; }

        internal int Acquisitions { get; private set; }

        public EnvironmentPlan Bind(EnvironmentSourceSpec source, string suiteDirectory) => new(
            new EnvironmentDeclarations(
                new Dictionary<string, DeclaredServiceInfo>(), new Dictionary<string, string>()),
            "in-memory-v1",
            new EnvironmentStatePolicy(EnvironmentOwnership.Owned, Reuse, CanReset: false),
            (_, _) =>
            {
                Acquisitions++;
                return StartFailure is null
                    ? Task.FromResult<IKeptTopology>(new InMemoryTopology())
                    : Task.FromException<IKeptTopology>(StartFailure);
            });
    }

    private sealed class InMemoryTopology : IKeptTopology
    {
        public IReadOnlyList<SecurityConfirmation> SecurityConfirmations => Array.Empty<SecurityConfirmation>();

        public IReadOnlyList<EndpointSelectionNotice> EndpointSelectionNotices => Array.Empty<EndpointSelectionNotice>();

        public IReadOnlyList<EndpointTrustNotice> EndpointTrustNotices => Array.Empty<EndpointTrustNotice>();

        public IReadOnlyDictionary<string, object> DiscoveredServices { get; } = new Dictionary<string, object>();

        public IReadOnlyList<string> DependencyNames => Array.Empty<string>();

        public IReadOnlyDictionary<string, string> DependencyTypes { get; } = new Dictionary<string, string>();

        public Task ReseedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
