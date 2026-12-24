using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Vouchfx.Engine.Authoring.Model;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Vouchfx.Engine.Orchestration.Tests;

/// <summary>
/// Docker-free tests of what a run shows about start-up readiness: nothing per failed health-check
/// attempt, one line per ready dependency, the last health-check error once on failure, and
/// ordinary health-check logging once start-up has completed, or from the beginning in a direct
/// start.
/// </summary>
/// <remarks>
/// The logger factory is configured by the registration method production uses, so these tests
/// exercise the shipped filter rule rather than a copy of it.
/// </remarks>
public sealed class StartupReadinessReporterTests
{
    // The category Aspire's pollers really log under: longer than the filter's own prefix.
    private const string PollerCategory =
        "Microsoft.Extensions.Diagnostics.HealthChecks.DefaultHealthCheckService";

    private const string GateTimeoutMessage =
        "Resource 'pgdb' failed to become healthy: the operation timed out.";

    private static readonly DateTime s_firstRun = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly Action<ILogger, string, Exception?> s_debug =
        LoggerMessage.Define<string>(LogLevel.Debug, new EventId(1), "{Text}");

    private static readonly Action<ILogger, string, Exception?> s_information =
        LoggerMessage.Define<string>(LogLevel.Information, new EventId(2), "{Text}");

    private static readonly Action<ILogger, string, Exception?> s_warning =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(3), "{Text}");

    private static readonly Action<ILogger, string, Exception?> s_error =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(4), "{Text}");

    // -----------------------------------------------------------------------
    // Health-check log entries
    // -----------------------------------------------------------------------

    [Fact]
    public void UnhealthyAttemptsDuringGate_AreNotWrittenPerAttempt()
    {
        var collector = new CapturingLoggerProvider();
        var reporter = new StartupReadinessReporter();
        using var factory = CreateFactory(reporter, collector);
        var poller = factory.CreateLogger(PollerCategory);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            s_error(poller, "unhealthy", new InvalidOperationException("the database system is starting up"));
        }

        // An unrelated category still gets through, so an empty capture is not a dead pipeline.
        s_error(factory.CreateLogger("Some.Other.Category"), "other", null);

        Assert.Equal("other", Assert.Single(collector.Entries).Message);
    }

    [Fact]
    public void UnhealthyAfterGatePassed_IsLoggedAtOriginalLevel()
    {
        var collector = new CapturingLoggerProvider();
        var reporter = new StartupReadinessReporter();
        using var factory = CreateFactory(reporter, collector);

        // Created BEFORE completion, as Aspire's pollers are: the rule must be re-read per entry.
        var poller = factory.CreateLogger(PollerCategory);
        s_error(poller, "during start-up", null);

        reporter.MarkStartupCompleted();
        reporter.MarkStartupCompleted();

        s_error(poller, "died", new InvalidOperationException("connection refused"));
        s_warning(poller, "degraded", null);
        s_information(poller, "chatter", null);
        s_debug(poller, "chatter", null);

        Assert.Equal(2, collector.Entries.Count);
        Assert.Equal(LogLevel.Error, Assert.Single(collector.Entries, e => e.Message == "died").Level);
        Assert.Equal(LogLevel.Warning, Assert.Single(collector.Entries, e => e.Message == "degraded").Level);
    }

    [Fact]
    public void DirectStart_HealthCheckWarningsAndErrorsPassWithoutCompletion()
    {
        var collector = new CapturingLoggerProvider();

        // What the public HeadlessTopology.StartAsync asks for: its caller has no public way to
        // report the end of start-up, so MarkStartupCompleted is never called.
        var reporter = new StartupReadinessReporter(holdBackUntilCompleted: false);
        using var factory = CreateFactory(reporter, collector);
        var poller = factory.CreateLogger(PollerCategory);

        s_error(poller, "unhealthy", new InvalidOperationException("connection refused"));
        s_warning(poller, "degraded", null);
        s_information(poller, "chatter", null);
        s_debug(poller, "chatter", null);

        Assert.Equal(2, collector.Entries.Count);
        Assert.Equal(LogLevel.Error, Assert.Single(collector.Entries, e => e.Message == "unhealthy").Level);
        Assert.Equal(LogLevel.Warning, Assert.Single(collector.Entries, e => e.Message == "degraded").Level);
    }

    // -----------------------------------------------------------------------
    // Ready lines
    // -----------------------------------------------------------------------

    [Fact]
    public void ResourceBecomesReady_WritesExactlyOneLinePerDependency()
    {
        // The gate names come from the real mapper: 'pg' gates on 'pgdb', 'events' on two gates.
        var mapped = EnvironmentMapper.Map(new EnvironmentSpec(
            Services: new Dictionary<string, ServiceSpec>
            {
                ["web"] = new ServiceSpec(Image: "traefik/whoami:v1.11.0", Project: null, ImagePullPolicy: null, HttpPort: null, Env: null),
            },
            Dependencies: new Dictionary<string, DependencySpec>
            {
                ["pg"] = new DependencySpec(Type: "postgres", Version: null, Extra: null),
                ["events"] = new DependencySpec(
                    Type: "kafka",
                    Version: null,
                    Extra: new YamlMappingNode
                    {
                        { new YamlScalarNode("schemaRegistry"), new YamlScalarNode("true") },
                    }),
            },
            Seed: null,
            ImageRegistry: null,
            ImagePullPolicy: null));
        Assert.Equal("pgdb,events,events-sr,web", string.Join(',', mapped.HealthGateResourceNames));

        var collector = new CapturingLoggerProvider();
        var reporter = new StartupReadinessReporter();
        using var factory = CreateFactory(reporter, collector);
        reporter.BindLogger(factory);

        reporter.ReportGatePassed("pgdb", mapped.DependencyNamesByHealthGate);
        AssertReady(collector, "pg");

        // The broker alone is not the dependency: its schema registry is still starting.
        reporter.ReportGatePassed("events", mapped.DependencyNamesByHealthGate);
        AssertReady(collector, "pg");

        reporter.ReportGatePassed("events-sr", mapped.DependencyNamesByHealthGate);
        AssertReady(collector, "pg", "events");

        // Repeats, and the service under test, add nothing.
        foreach (var gate in mapped.HealthGateResourceNames)
        {
            reporter.ReportGatePassed(gate, mapped.DependencyNamesByHealthGate);
        }

        AssertReady(collector, "pg", "events");
    }

    // -----------------------------------------------------------------------
    // The last health-check error
    // -----------------------------------------------------------------------

    [Fact]
    public void GateFails_EnvironmentErrorDetailContainsLastErrorExactlyOnce()
    {
        var exception = new TimeoutException(GateTimeoutMessage);
        var reports = new[]
        {
            Report(HealthStatus.Unhealthy, "older error", lastRunAt: s_firstRun),
            Report(HealthStatus.Unhealthy, "undated error"),
            Report(HealthStatus.Degraded, "newest error", lastRunAt: s_firstRun.AddSeconds(9)),
            Report(HealthStatus.Healthy, "healthy text", lastRunAt: s_firstRun.AddSeconds(20)),
            Report(null, "no result yet", lastRunAt: s_firstRun.AddSeconds(30)),
        };

        // Attaching twice must not repeat the text either.
        StartupReadinessReporter.AttachLastError(exception, reports);
        StartupReadinessReporter.AttachLastError(exception, reports);

        Assert.Equal(
            GateTimeoutMessage + " | last health-check error: newest error",
            Classify(exception).Detail);
    }

    [Fact]
    public void GateFails_NewestUnhealthyReportHasNoText_UsesTheMostRecentOneThatHas()
    {
        var exception = new TimeoutException(GateTimeoutMessage);

        // Neither the first nor the last report is the right one, so the order they come in
        // cannot stand in for their dates.
        StartupReadinessReporter.AttachLastError(exception, new[]
        {
            Report(HealthStatus.Unhealthy, "oldest error", lastRunAt: s_firstRun),
            Report(HealthStatus.Unhealthy, " ", exceptionText: "\r\n ", lastRunAt: s_firstRun.AddSeconds(9)),
            Report(HealthStatus.Unhealthy, "middle error", lastRunAt: s_firstRun.AddSeconds(5)),
            Report(HealthStatus.Unhealthy, "older error", lastRunAt: s_firstRun.AddSeconds(2)),
        });

        Assert.Equal(
            GateTimeoutMessage + " | last health-check error: middle error",
            Classify(exception).Detail);
    }

    [Fact]
    public void GateFails_ErrorAlreadyInTheMessage_IsNotRepeated()
    {
        var exception = new TimeoutException("Health gate timed out: connection refused by host");

        StartupReadinessReporter.AttachLastError(
            exception, new[] { Report(HealthStatus.Unhealthy, "connection refused by host") });

        Assert.Equal(exception.Message, Classify(exception).Detail);
    }

    [Fact]
    public void GateFails_LastErrorFollowsTheDcpCaptureSummary()
    {
        var exception = new TimeoutException(GateTimeoutMessage);
        DcpCapture.Attach(exception, "dcp-capture: not written");
        StartupReadinessReporter.AttachLastError(
            exception, new[] { Report(HealthStatus.Unhealthy, "connection refused") });

        Assert.Equal(
            GateTimeoutMessage + " | dcp-capture: not written | last health-check error: connection refused",
            Classify(exception).Detail);
    }

    [Fact]
    public void GateFails_LastErrorNeverChangesTheClassification()
    {
        var exception = new TimeoutException(GateTimeoutMessage);

        StartupReadinessReporter.AttachLastError(
            exception, new[] { Report(HealthStatus.Unhealthy, "image pull access denied: manifest not found") });

        // An image reference is the harder case: it is what lets "denied" mean an image pull.
        var info = OrchestrationErrorClassifier.Classify(exception, "traefik/whoami", "web");

        Assert.Equal(OrchestrationErrorKind.HealthGate, info.Kind);
        Assert.Null(info.AuthStatus);
        Assert.Contains("access denied: manifest not found", info.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void GateFails_WithNoUnhealthyReport_DetailIsUnchanged()
    {
        var expected = Classify(new TimeoutException(GateTimeoutMessage)).Detail;
        var cases = new[]
        {
            Array.Empty<HealthReportSnapshot>(),
            new[] { Report(HealthStatus.Healthy, "fine") },
            new[] { Report(null, "no result yet") },
            new[] { Report(HealthStatus.Unhealthy, " ", exceptionText: "\r\n ") },
        };

        foreach (var reports in cases)
        {
            var exception = new TimeoutException(GateTimeoutMessage);
            StartupReadinessReporter.AttachLastError(exception, reports);
            Assert.Equal(expected, Classify(exception).Detail);
        }
    }

    [Fact]
    public void GateFails_LongMultiLineExceptionText_IsOneCappedAsciiLineWithoutStackFrames()
    {
        var exceptionText = "Npgsql.NpgsqlException: caf\u00e9\t" + new string('x', 400)
            + "\r\n ---> System.Net.Sockets.SocketException: refused"
            + "\r\n   at Npgsql.Internal.NpgsqlConnector.Connect()";
        var exception = new TimeoutException(GateTimeoutMessage);

        StartupReadinessReporter.AttachLastError(
            exception, new[] { Report(HealthStatus.Unhealthy, description: null, exceptionText) });

        var detail = Classify(exception).Detail;
        var separator = GateTimeoutMessage + " | ";
        Assert.StartsWith(separator, detail, StringComparison.Ordinal);

        var appended = detail[separator.Length..];
        Assert.StartsWith(
            "last health-check error: Npgsql.NpgsqlException: caf? xxx", appended, StringComparison.Ordinal);
        Assert.EndsWith("x...", appended, StringComparison.Ordinal);
        Assert.Equal(StartupReadinessReporter.MaxLastErrorLength, appended.Length);
        Assert.All(appended, c => Assert.InRange(c, ' ', '~'));
        Assert.DoesNotContain("SocketException", appended, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", appended, StringComparison.Ordinal);
    }

    // Short on purpose: in the test above the cap alone would remove the later lines.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GateFails_ShortMultiLineText_KeepsOnlyTheFirstLine(bool viaDescription)
    {
        const string text = "boom\r\n ---> Inner: refused\r\n   at X.Y()";
        var exception = new TimeoutException(GateTimeoutMessage);
        var report = viaDescription
            ? Report(HealthStatus.Unhealthy, description: text, exceptionText: null)
            : Report(HealthStatus.Unhealthy, description: null, exceptionText: text);

        StartupReadinessReporter.AttachLastError(exception, new[] { report });

        Assert.Equal(
            GateTimeoutMessage + " | last health-check error: boom",
            Classify(exception).Detail);
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private static ILoggerFactory CreateFactory(
        StartupReadinessReporter reporter, CapturingLoggerProvider collector) =>
        LoggerFactory.Create(lb =>
        {
            lb.SetMinimumLevel(LogLevel.Trace);
            lb.AddProvider(collector);
            reporter.Register(lb);
        });

    private static void AssertReady(CapturingLoggerProvider collector, params string[] dependencies)
    {
        Assert.All(collector.Entries, e => Assert.Equal(LogLevel.Information, e.Level));
        Assert.All(
            collector.Entries,
            e => Assert.StartsWith("Vouchfx.Engine.Orchestration", e.Category, StringComparison.Ordinal));
        Assert.Equal(
            dependencies.Select(d => $"Dependency '{d}' is ready.").Order(StringComparer.Ordinal),
            collector.Entries.Select(e => e.Message).Order(StringComparer.Ordinal));
    }

    private static OrchestrationErrorInfo Classify(Exception exception) =>
        OrchestrationErrorClassifier.Classify(exception, imageRef: null, resourceName: "pgdb");

    private static HealthReportSnapshot Report(
        HealthStatus? status,
        string? description,
        string? exceptionText = null,
        DateTime? lastRunAt = null) =>
        new("check", status, description, exceptionText) { LastRunAt = lastRunAt };
}
