using System.Reflection;
using System.Xml.Linq;
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Abstractions.Events;
using Vouchfx.Engine.Authoring;
using Vouchfx.Engine.Authoring.Model;
using Vouchfx.Engine.Orchestration;
using Vouchfx.Engine.Orchestration.Environments;
using Vouchfx.Sdk;
using Vouchfx.Steps.Script.Csharp;
using Xunit;

namespace Vouchfx.Engine.Runtime.Tests;

/// <summary>
/// <c>continueOnFailure</c> from YAML to verdict, without Docker: the field reaches the
/// assembled script, and what the script records reaches the event streams and the reports.
/// </summary>
public sealed class ContinueOnFailureRunTests
{
    private static readonly string[] s_scenarioNames = { "stop-on-fail" };
    private static readonly Assembly[] s_providers = { typeof(ScriptCsharpProvider).Assembly };
    private static readonly StepKindRegistry s_registry = StepKindRegistry.BuildAndFreeze(s_providers);

    [Fact]
    public async Task RunSuite_FailedStep_SkipsTheNextStepAndReportsWhy()
    {
        var run = await RunAsync(continueOnFailure: false);

        Assert.True(run.Verdict == Verdict.Fail, run.Terminal);
        foreach (var completed in new[] { run.Archived, run.Live })
        {
            Assert.Equal(Verdict.Fail, Assert.Single(completed, e => e.StepId == "check-order").Verdict);

            var skipped = Assert.Single(completed, e => e.StepId == "clean-up");
            Assert.Equal(Verdict.Inconclusive, skipped.Verdict);
            Assert.Equal(0L, skipped.DurationMs);
            var observation = Assert.NotNull(skipped.Observation);
            Assert.Equal("upstream-step-failed", observation.GetProperty("reason").GetString());
            Assert.Equal("check-order", observation.GetProperty("failedStepId").GetString());
        }

        // The terminal and HTML reports show the skipped step with its verdict and the reason,
        // which names the step that failed.
        Assert.Matches("(?m)^.*'clean-up'.*INCONCLUSIVE", run.Terminal);
        Assert.Contains(
            "    reason: not run because step 'check-order' failed [upstream-step-failed]",
            run.Terminal,
            StringComparison.Ordinal);
        Assert.Contains("clean-up", run.Html, StringComparison.Ordinal);
        Assert.Contains(
            "not run because step &#39;check-order&#39; failed [upstream-step-failed]",
            run.Html,
            StringComparison.Ordinal);

        // JUnit has one case per scenario: it stays a failure, and its message counts the skip.
        var failure = Assert.Single(XDocument.Parse(run.JUnit).Descendants("testcase")).Element("failure");
        Assert.NotNull(failure);
        Assert.Contains("fail=1 envError=0 inconclusive=1", failure.Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunSuite_FailedStepWithContinueOnFailure_RunsTheNextStepAndStaysFail()
    {
        var run = await RunAsync(continueOnFailure: true);

        Assert.True(run.Verdict == Verdict.Fail, run.Terminal);
        foreach (var completed in new[] { run.Archived, run.Live })
        {
            Assert.Equal(Verdict.Fail, Assert.Single(completed, e => e.StepId == "check-order").Verdict);
            Assert.Equal(Verdict.Pass, Assert.Single(completed, e => e.StepId == "clean-up").Verdict);
        }
    }

    private static async Task<RunRecord> RunAsync(bool continueOnFailure)
    {
        var yaml = $$"""
            environment:
              source: { driver: stop-on-fail, config: unused.fixture }
            steps:
              - id: check-order
                type: script.csharp{{(continueOnFailure ? "\n    continueOnFailure: true" : "")}}
                code: |
                  throw new System.Exception("the order is wrong");
              - id: clean-up
                type: script.csharp
                code: |
                  Vars["cleaned"] = true;
            """;

        var directory = Path.Combine(Path.GetTempPath(), "vouchfx-stop-on-fail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var events = Path.Combine(directory, "events.jsonl");
            var live = Path.Combine(directory, "live.jsonl");
            var html = Path.Combine(directory, "report.html");
            var junit = Path.Combine(directory, "report.xml");
            var output = new StringWriter();
            var result = await ScenarioRunner.RunSuiteAsync(
                new[] { AstBuilder.Build(YamlDocumentParser.Parse(yaml), s_registry) },
                s_scenarioNames, new[] { yaml }, s_providers, "unused-host", output, seedBaseDirectory: directory,
                eventsReportPath: events, eventsStreamPath: live, htmlReportPath: html, junitReportPath: junit,
                environmentDrivers: new EnvironmentDriverRegistry(new[] { new EmptyDriver() }));

            return new RunRecord(
                result.Verdict,
                await ReadCompletedAsync(events),
                await ReadCompletedAsync(live),
                output.ToString(),
                await File.ReadAllTextAsync(html),
                await File.ReadAllTextAsync(junit));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<StepCompletedEvent[]> ReadCompletedAsync(string path) =>
        (await File.ReadAllLinesAsync(path))
            .Where(line => EventStreamJson.FromLine(line).Type == EventTypes.StepCompleted)
            .Select(EventStreamJson.FromLine<StepCompletedEvent>)
            .ToArray();

    private sealed record RunRecord(
        Verdict Verdict,
        StepCompletedEvent[] Archived,
        StepCompletedEvent[] Live,
        string Terminal,
        string Html,
        string JUnit);

    private sealed class EmptyDriver : IEnvironmentDriver
    {
        public string Id => "stop-on-fail";

        public EnvironmentPlan Bind(EnvironmentSourceSpec source, string suiteDirectory) => new(
            new EnvironmentDeclarations(new Dictionary<string, DeclaredServiceInfo>(), new Dictionary<string, string>()),
            "stop-on-fail", EnvironmentStatePolicy.Inline, (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult<IKeptTopology>(new EmptyTopology());
            });
    }

    private sealed class EmptyTopology : IKeptTopology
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
