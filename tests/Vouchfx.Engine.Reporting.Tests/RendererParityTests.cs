// Renderer parity check (S09-D-01).
//
// The §14 invariant under test: ONE schema-versioned JSON Lines event stream feeds
// every renderer — "render the one stream differently, never a per-audience
// pipeline".  A renderer that mis-maps a verdict token (e.g. an HTML report that
// labels an Inconclusive scenario FAIL, or a JUnit writer that emits <failure> for an
// EnvironmentError) is a per-audience DIVERGENCE: two consumers of the same stream
// would disagree on the outcome.  Conflating an environment error with a defect, in
// particular, destroys trust in the tool (§12.1).
//
// Strategy:
//   • Build ONE fixed buffer covering all four §12.1 verdicts — a Pass scenario, a
//     Fail scenario, an EnvironmentError scenario, and an Inconclusive scenario —
//     each authored exactly as the runner would emit it (scenario-started + a
//     step-completed + scenario-completed; the env-error scenario also emits an
//     environment-error event, mirroring how the orchestration layer surfaces an
//     infra failure).  Buffer construction reuses EventStreamJson.ToLine<T>, the same
//     pattern the sibling renderer tests use.
//   • Render that SAME buffer through all three renderers (TerminalRenderer,
//     HtmlRenderer, JunitXmlRenderer), each to its own StringWriter.
//   • Extract the per-scenario verdict each renderer asserts and prove they AGREE
//     with the expected verdict set — and crucially that no renderer surfaces a
//     DIFFERENT verdict for a scenario.
//   • Also prove the aggregate counts agree where the renderers expose them
//     (JUnit <testsuite failures/errors/skipped>; terminal/HTML run-summary tallies).
//
// This is a TEST-ONLY guard.  It touches no renderer or production code; a genuine
// renderer disagreement would be a real bug to fix in the renderer, not here.
//
// Note on the env-error event line: the Reporting test project does not reference
// Vouchfx.Engine.Orchestration (where EnvironmentErrorEvent lives), so the
// environment-error line is hand-crafted as flat-wire JSON — exactly as
// TerminalRendererTests does — keeping the dependency graph unchanged.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Abstractions.Events;
using Vouchfx.Engine.Reporting;
using Xunit;

namespace Vouchfx.Engine.Reporting.Tests;

public sealed class RendererParityTests
{
    private static string Line<T>(T payload) => EventStreamJson.ToLine(payload);

    // The four scenarios, one per §12.1 verdict, and their canonical wire tokens.
    // Each scenario runs under its own runId so the buffer mirrors an aggregated
    // multi-run stream — the worst case for cross-resolution — while still keeping
    // each scenario unambiguous across all three renderers.
    private const string PassRun = "run-pass";
    private const string FailRun = "run-fail";
    private const string EnvRun = "run-env";
    private const string IncRun = "run-inc";

    private const string PassScenario = "checkout-happy-path";
    private const string FailScenario = "checkout-rejects-bad-card";
    private const string EnvScenario = "checkout-db-unreachable";
    private const string IncScenario = "checkout-webhook-timeout";

    private static readonly SortedDictionary<string, string> ExpectedVerdicts =
        new(StringComparer.Ordinal)
        {
            [PassScenario] = "PASS",
            [FailScenario] = "FAIL",
            [EnvScenario] = "ENV_ERROR",
            [IncScenario] = "INCONCLUSIVE",
        };

    // Newline separators for splitting rendered output line-by-line, hoisted to a
    // static field so the per-call array allocation (CA1861) is avoided.
    private static readonly string[] NewlineSeparators = { "\r\n", "\n" };

    // The three non-clean JUnit child primitives, hoisted to a static field so the
    // per-iteration array allocation in the mutual-exclusivity loop (CA1861) is avoided.
    private static readonly string[] JunitPrimitiveElements = { "failure", "error", "skipped" };

    // -------------------------------------------------------------------------
    // The fixed buffer: four scenarios, one per verdict, authored as the runner
    // would emit them.  Built ONCE and rendered three times.
    // -------------------------------------------------------------------------

    private static List<string> BuildFixedBuffer()
    {
        var buffer = new List<string>();

        // ---- Pass scenario: scenario-started → step PASS → scenario PASS. -------
        buffer.Add(Line(new ScenarioStartedEvent
        {
            RunId = PassRun,
            ScenarioId = PassScenario,
            File = "checkout-happy-path.e2e.yaml",
        }));
        buffer.Add(Line(new StepStartedEvent
        {
            RunId = PassRun,
            StepId = "place-order",
            Kind = "http.rest",
        }));
        buffer.Add(Line(new StepCompletedEvent
        {
            RunId = PassRun,
            StepId = "place-order",
            Verdict = Verdict.Pass,
            DurationMs = 42,
        }));
        buffer.Add(Line(new ScenarioCompletedEvent
        {
            RunId = PassRun,
            ScenarioId = PassScenario,
            Verdict = Verdict.Pass,
            Counts = new VerdictCounts { Pass = 1 },
        }));

        // ---- Fail scenario: scenario-started → step FAIL → scenario FAIL. -------
        buffer.Add(Line(new ScenarioStartedEvent
        {
            RunId = FailRun,
            ScenarioId = FailScenario,
            File = "checkout-rejects-bad-card.e2e.yaml",
        }));
        buffer.Add(Line(new StepStartedEvent
        {
            RunId = FailRun,
            StepId = "assert-status",
            Kind = "db-assert.postgres",
        }));
        buffer.Add(Line(new StepCompletedEvent
        {
            RunId = FailRun,
            StepId = "assert-status",
            Verdict = Verdict.Fail,
            DurationMs = 88,
        }));
        buffer.Add(Line(new ScenarioCompletedEvent
        {
            RunId = FailRun,
            ScenarioId = FailScenario,
            Verdict = Verdict.Fail,
            Counts = new VerdictCounts { Fail = 1 },
        }));

        // ---- EnvironmentError scenario: scenario-started → environment-error ----
        //      → step ENV_ERROR → scenario ENV_ERROR.  The environment-error event
        //      mirrors how the orchestration layer surfaces an infra failure; it is
        //      hand-crafted as flat-wire JSON (the test project does not reference
        //      Vouchfx.Engine.Orchestration where EnvironmentErrorEvent lives).
        buffer.Add(Line(new ScenarioStartedEvent
        {
            RunId = EnvRun,
            ScenarioId = EnvScenario,
            File = "checkout-db-unreachable.e2e.yaml",
        }));
        buffer.Add(EnvironmentErrorLine(
            runId: EnvRun,
            errorKind: "HealthGate",
            resourceName: "appdb",
            detail: "container 'appdb' never reported healthy"));
        buffer.Add(Line(new StepCompletedEvent
        {
            RunId = EnvRun,
            StepId = "query-orders",
            Verdict = Verdict.EnvironmentError,
            DurationMs = 5,
        }));
        buffer.Add(Line(new ScenarioCompletedEvent
        {
            RunId = EnvRun,
            ScenarioId = EnvScenario,
            Verdict = Verdict.EnvironmentError,
            Counts = new VerdictCounts { EnvError = 1 },
        }));

        // ---- Inconclusive scenario: scenario-started → step INCONCLUSIVE → ------
        //      scenario INCONCLUSIVE (e.g. a RETRY step that outlasted its grace).
        buffer.Add(Line(new ScenarioStartedEvent
        {
            RunId = IncRun,
            ScenarioId = IncScenario,
            File = "checkout-webhook-timeout.e2e.yaml",
        }));
        buffer.Add(Line(new StepStartedEvent
        {
            RunId = IncRun,
            StepId = "await-webhook",
            Kind = "webhook-listen.http",
            VerifyMode = "RETRY",
        }));
        buffer.Add(Line(new StepCompletedEvent
        {
            RunId = IncRun,
            StepId = "await-webhook",
            Verdict = Verdict.Inconclusive,
            DurationMs = 30_000,
        }));
        buffer.Add(Line(new ScenarioCompletedEvent
        {
            RunId = IncRun,
            ScenarioId = IncScenario,
            Verdict = Verdict.Inconclusive,
            Counts = new VerdictCounts { Inconclusive = 1 },
        }));

        return buffer;
    }

    /// <summary>
    /// Builds an <c>environment-error</c> event line as flat-wire JSON, mirroring the
    /// shape of <c>Vouchfx.Engine.Orchestration.EnvironmentErrorEvent</c> without
    /// referencing that assembly (the same technique <c>TerminalRendererTests</c> uses).
    /// </summary>
    private static string EnvironmentErrorLine(
        string runId,
        string errorKind,
        string resourceName,
        string detail) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "{{\"v\":1,\"schemaVersion\":\"v1\",\"type\":\"environment-error\","
            + "\"ts\":\"2026-01-01T00:00:00Z\",\"runId\":\"{0}\",\"verdict\":\"ENV_ERROR\","
            + "\"errorKind\":\"{1}\",\"resourceName\":\"{2}\",\"detail\":\"{3}\"}}",
            runId,
            errorKind,
            resourceName,
            detail);

    // -------------------------------------------------------------------------
    // THE parity gate: all three renderers agree on every scenario's verdict.
    // -------------------------------------------------------------------------

    [Fact]
    public void AllThreeRenderers_AgreeOnEveryScenarioVerdict()
    {
        // ONE fixed buffer, rendered three times — exactly the §14 single-stream model.
        var buffer = BuildFixedBuffer();

        using var terminalWriter = new StringWriter();
        using var htmlWriter = new StringWriter();
        using var junitWriter = new StringWriter();

        TerminalRenderer.Render(buffer, terminalWriter, diffLookup: null);
        HtmlRenderer.Render(buffer, htmlWriter, diffLookup: null);
        JunitXmlRenderer.Render(buffer, junitWriter);

        var terminalOutput = terminalWriter.ToString();
        var htmlOutput = htmlWriter.ToString();
        var junitOutput = junitWriter.ToString();

        // Derive each renderer's per-scenario verdict set independently of the others.
        var terminalVerdicts = ExtractTerminalVerdicts(terminalOutput);
        var htmlVerdicts = ExtractHtmlVerdicts(htmlOutput);
        var junitVerdicts = ExtractJunitVerdicts(junitOutput);

        // Each renderer surfaces EXACTLY the expected verdict for EXACTLY the four
        // scenarios — same keys, same tokens.  Equality over the dictionary catches
        // both a mis-mapped token AND a missing/extra scenario.
        Assert.Equal(ExpectedVerdicts, terminalVerdicts);
        Assert.Equal(ExpectedVerdicts, htmlVerdicts);
        Assert.Equal(ExpectedVerdicts, junitVerdicts);

        // And, transitively, the three renderers agree with one another — the
        // load-bearing "render the one stream differently, never per-audience
        // pipelines" guarantee.  Asserted explicitly so a failure names the divergence.
        Assert.Equal(terminalVerdicts, htmlVerdicts);
        Assert.Equal(htmlVerdicts, junitVerdicts);
    }

    // -------------------------------------------------------------------------
    // The JUnit primitive must MATCH the verdict (Pass⇒no child, Fail⇒<failure>,
    // EnvError⇒<error>, Inconclusive⇒<skipped>) — the verdict must not collapse onto
    // a single primitive when crossing into the JUnit audience.
    // -------------------------------------------------------------------------

    [Fact]
    public void JunitPrimitive_MatchesVerdict_ForEveryScenario()
    {
        var buffer = BuildFixedBuffer();

        using var junitWriter = new StringWriter();
        JunitXmlRenderer.Render(buffer, junitWriter);
        var doc = XDocument.Parse(junitWriter.ToString());

        // Pass: a clean <testcase>, no failure/error/skipped child.
        var pass = Testcase(doc, PassScenario);
        Assert.Null(pass.Element("failure"));
        Assert.Null(pass.Element("error"));
        Assert.Null(pass.Element("skipped"));

        // Fail: a <failure>, and ONLY a <failure>.
        var fail = Testcase(doc, FailScenario);
        Assert.NotNull(fail.Element("failure"));
        Assert.Null(fail.Element("error"));
        Assert.Null(fail.Element("skipped"));

        // EnvironmentError: an <error> (JUnit's distinct "infra broke" primitive),
        // NOT a <failure> — conflating the two destroys trust (§12.1).
        var env = Testcase(doc, EnvScenario);
        Assert.NotNull(env.Element("error"));
        Assert.Null(env.Element("failure"));
        Assert.Null(env.Element("skipped"));

        // Inconclusive: a <skipped>, NOT a <failure>.
        var inc = Testcase(doc, IncScenario);
        Assert.NotNull(inc.Element("skipped"));
        Assert.Null(inc.Element("failure"));
        Assert.Null(inc.Element("error"));
    }

    // -------------------------------------------------------------------------
    // S10-G-02: each .NET surface represents the FOUR §12.1 verdicts MUTUALLY
    // DISTINCTLY.  The parity test above proves the three renderers AGREE on each
    // scenario's verdict; these three tests additionally prove that no single
    // surface silently COLLAPSES any two of the four verdicts onto the same
    // representation — the failure mode §12.1 warns about (conflating an
    // environment error with a defect destroys trust).  One fixed 4-verdict
    // buffer; the four verdicts must map to four DISTINCT tokens/classes/primitives
    // on every surface.
    // -------------------------------------------------------------------------

    /// <summary>
    /// Terminal (plain mode): the four distinct verdict TEXT tokens
    /// <c>PASS</c>/<c>FAIL</c>/<c>ENV_ERROR</c>/<c>INCONCLUSIVE</c> are each present in
    /// the output and are mutually distinct (four scenarios → four distinct tokens).
    /// </summary>
    [Fact]
    public void Terminal_RepresentsFourVerdicts_MutuallyDistinctly()
    {
        var buffer = BuildFixedBuffer();

        using var terminalWriter = new StringWriter();
        TerminalRenderer.Render(buffer, terminalWriter, diffLookup: null);
        var output = terminalWriter.ToString();

        // The four canonical verdict tokens must all appear in the plain-mode output.
        Assert.Contains("PASS", output, StringComparison.Ordinal);
        Assert.Contains("FAIL", output, StringComparison.Ordinal);
        Assert.Contains("ENV_ERROR", output, StringComparison.Ordinal);
        Assert.Contains("INCONCLUSIVE", output, StringComparison.Ordinal);

        // The per-scenario verdict the terminal asserts must be four DISTINCT tokens —
        // one per scenario, none collapsed onto another.  ExtractTerminalVerdicts reads
        // the token from each scenario-completed summary line.
        var perScenario = ExtractTerminalVerdicts(output);
        var distinctTokens = perScenario.Values.ToHashSet(StringComparer.Ordinal);
        Assert.Equal(4, distinctTokens.Count);
        Assert.Equal(
            new HashSet<string>(StringComparer.Ordinal)
            {
                "PASS", "FAIL", "ENV_ERROR", "INCONCLUSIVE",
            },
            distinctTokens);
    }

    /// <summary>
    /// HTML: the four distinct per-verdict CSS classes
    /// (<c>verdict-pass</c>/<c>verdict-fail</c>/<c>verdict-env-error</c>/<c>verdict-inconclusive</c>)
    /// each appear, AND each is co-emitted with its distinct human-readable label — four
    /// distinct (class, label) pairs, so the report never colours two verdicts the same
    /// nor labels two distinct classes identically.
    /// </summary>
    [Fact]
    public void Html_RepresentsFourVerdicts_AsDistinctClassLabelPairs()
    {
        var buffer = BuildFixedBuffer();

        using var htmlWriter = new StringWriter();
        HtmlRenderer.Render(buffer, htmlWriter, diffLookup: null);
        var output = htmlWriter.ToString();

        // The canonical (CSS class → label) pairing for each of the four verdicts.
        var expectedPairs = new (string CssClass, string Label)[]
        {
            ("verdict-pass", "PASS"),
            ("verdict-fail", "FAIL"),
            ("verdict-env-error", "ENV_ERROR"),
            ("verdict-inconclusive", "INCONCLUSIVE"),
        };

        // Each distinct class must appear, and so must its distinct label.  The four
        // classes are mutually distinct (set count 4) and the four labels likewise.
        Assert.Equal(4, expectedPairs.Select(p => p.CssClass).ToHashSet(StringComparer.Ordinal).Count);
        Assert.Equal(4, expectedPairs.Select(p => p.Label).ToHashSet(StringComparer.Ordinal).Count);

        foreach (var (cssClass, label) in expectedPairs)
        {
            Assert.Contains(cssClass, output, StringComparison.Ordinal);
            // The label is rendered inside a verdict span as ">{LABEL}</span>"; assert that
            // distinct shape so a bare substring (e.g. PASS inside INCONCLUSIVE-free text)
            // cannot accidentally satisfy the check.
            Assert.Contains(">" + label + "</span>", output, StringComparison.Ordinal);
        }

        // The per-scenario (class, label) pairs the HTML emits must themselves be four
        // distinct pairs — proving no two scenarios share a class or a label.  The
        // ExtractHtmlVerdicts helper already cross-checks, per scenario, that the section
        // CSS-class token AGREES with the heading's label text; here we assert the four
        // resulting verdict tokens are mutually distinct.
        var perScenario = ExtractHtmlVerdicts(output);
        var distinctTokens = perScenario.Values.ToHashSet(StringComparer.Ordinal);
        Assert.Equal(4, distinctTokens.Count);
        Assert.Equal(
            new HashSet<string>(StringComparer.Ordinal)
            {
                "PASS", "FAIL", "ENV_ERROR", "INCONCLUSIVE",
            },
            distinctTokens);
    }

    /// <summary>
    /// JUnit: the four verdicts map to the four DISTINCT JUnit primitives — Pass → a clean
    /// <c>&lt;testcase&gt;</c> (no child), Fail → <c>&lt;failure&gt;</c>, EnvironmentError →
    /// <c>&lt;error&gt;</c>, Inconclusive → <c>&lt;skipped&gt;</c> — across the WHOLE
    /// 4-scenario document: exactly ONE of each primitive, and the original vouchfx verdict
    /// survives via the <c>vouchfx.verdict</c> property on every testcase.  This proves the
    /// verdict never collapses onto a single JUnit primitive when crossing the audience.
    /// </summary>
    [Fact]
    public void Junit_RepresentsFourVerdicts_AsFourDistinctPrimitives()
    {
        var buffer = BuildFixedBuffer();

        using var junitWriter = new StringWriter();
        JunitXmlRenderer.Render(buffer, junitWriter);
        var doc = XDocument.Parse(junitWriter.ToString());

        var testcases = doc.Descendants("testcase").ToList();
        Assert.Equal(4, testcases.Count);

        // Across the four-scenario document there is EXACTLY one of each non-clean
        // primitive, and exactly one CLEAN testcase (Pass).  Distinctness over the whole
        // document — not just per scenario — is what proves no two verdicts collapsed onto
        // the same primitive (e.g. EnvError emitted as <failure> like Fail).
        var failureCount = testcases.Count(tc => tc.Element("failure") is not null);
        var errorCount = testcases.Count(tc => tc.Element("error") is not null);
        var skippedCount = testcases.Count(tc => tc.Element("skipped") is not null);
        var cleanCount = testcases.Count(tc =>
            tc.Element("failure") is null &&
            tc.Element("error") is null &&
            tc.Element("skipped") is null);

        Assert.Equal(1, failureCount);
        Assert.Equal(1, errorCount);
        Assert.Equal(1, skippedCount);
        Assert.Equal(1, cleanCount);

        // No testcase carries more than one primitive (a clean+failure hybrid would be a
        // mapping bug); the four counts already sum to 4 over 4 testcases, but assert the
        // mutual exclusivity directly so a regression names itself.
        foreach (var tc in testcases)
        {
            var children = JunitPrimitiveElements
                .Count(name => tc.Element(name) is not null);
            Assert.True(
                children <= 1,
                $"JUnit testcase '{(string?)tc.Attribute("name")}' carries {children} verdict "
                + "primitives; each verdict must map to exactly one distinct primitive.");
        }

        // The original vouchfx verdict survives on every testcase via the
        // vouchfx.verdict property, and those four surviving verdicts are themselves the
        // four distinct §12.1 tokens — so the lossless mapping is bijective, not collapsed.
        var survivingVerdicts = ExtractJunitVerdicts(junitWriter.ToString());
        Assert.Equal(ExpectedVerdicts, survivingVerdicts);
        Assert.Equal(4, survivingVerdicts.Values.ToHashSet(StringComparer.Ordinal).Count);
    }

    // -------------------------------------------------------------------------
    // S10-G-02: the canonical EDITOR-SURFACE mapping table (the contract the
    // VSCode TestController — task T4 / S10-G-01 — must honour) is pinned HERE as
    // the .NET-side source of truth.  The editor renderer is TypeScript, so this
    // table cannot be asserted by exercising a renderer; instead it is pinned as a
    // pure data table the TS side MUST mirror (Pass→passed, Fail→failed,
    // EnvironmentError→errored, Inconclusive→skipped), guarding cross-surface
    // consistency.  This mirrors the JUnit primitive mapping above (clean/failure/
    // error/skipped) one-for-one, which is the cross-surface invariant: the editor's
    // four TestRun states line up with JUnit's four primitives line up with the
    // four §12.1 verdicts.
    // -------------------------------------------------------------------------

    /// <summary>
    /// The canonical, frozen mapping from each §12.1 verdict to the VSCode
    /// <c>TestRun</c> state the editor TestController must report.  The four verdicts
    /// map to the four standard <c>vscode.TestRun</c> outcomes
    /// (<c>passed</c>/<c>failed</c>/<c>errored</c>/<c>skipped</c>) — the TypeScript editor
    /// surface MUST mirror this table.  Pinned as a dictionary so a drift in the .NET-side
    /// contract is a red test; the editor's own tests assert the TS mirror against it.
    /// </summary>
    private static readonly SortedDictionary<Verdict, string> EditorStateMapping =
        new()
        {
            [Verdict.Pass] = "passed",
            [Verdict.Fail] = "failed",
            [Verdict.EnvironmentError] = "errored",
            [Verdict.Inconclusive] = "skipped",
        };

    /// <summary>
    /// Pins the canonical editor-state mapping: each verdict maps to its expected VSCode
    /// <c>TestRun</c> state, and the four states are mutually distinct.  This is the
    /// source-of-truth table the TypeScript TestController mirrors (S10-G-01 / T4).
    /// </summary>
    [Theory]
    [InlineData(Verdict.Pass, "passed")]
    [InlineData(Verdict.Fail, "failed")]
    [InlineData(Verdict.EnvironmentError, "errored")]
    [InlineData(Verdict.Inconclusive, "skipped")]
    public void EditorStateMapping_PinsCanonicalVerdictToTestRunState(Verdict verdict, string expectedState)
    {
        Assert.True(
            EditorStateMapping.TryGetValue(verdict, out var actualState),
            $"The editor-state mapping table has no entry for verdict '{verdict}'. Every "
            + "§12.1 verdict MUST map to a VSCode TestRun state the TestController honours.");
        Assert.Equal(expectedState, actualState);
    }

    /// <summary>
    /// The editor-state mapping is total over the four §12.1 verdicts and injective: all
    /// four verdicts are covered, and the four TestRun states are mutually distinct (no two
    /// verdicts collapse onto the same editor outcome).  This locks the table as a 1:1
    /// mapping — the cross-surface guarantee for the editor audience.
    /// </summary>
    [Fact]
    public void EditorStateMapping_IsTotalAndInjective_OverFourVerdicts()
    {
        // Total: every declared Verdict enum value has a mapping (so a future verdict
        // forces a deliberate update here).
        foreach (var verdict in Enum.GetValues<Verdict>())
        {
            Assert.True(
                EditorStateMapping.ContainsKey(verdict),
                $"Verdict '{verdict}' is not mapped to an editor TestRun state. The taxonomy "
                + "is the four §12.1 verdicts; every one must have a distinct editor state.");
        }

        // Exactly the four §12.1 verdicts, and exactly four distinct editor states.
        Assert.Equal(4, EditorStateMapping.Count);
        Assert.Equal(4, EditorStateMapping.Values.ToHashSet(StringComparer.Ordinal).Count);

        // The states are the four standard vscode.TestRun outcomes.
        Assert.Equal(
            new HashSet<string>(StringComparer.Ordinal) { "passed", "failed", "errored", "skipped" },
            EditorStateMapping.Values.ToHashSet(StringComparer.Ordinal));
    }

    // -------------------------------------------------------------------------
    // The aggregate counts agree across the renderers that expose them.
    // -------------------------------------------------------------------------

    [Fact]
    public void AggregateCounts_AgreeAcrossRenderers()
    {
        var buffer = BuildFixedBuffer();

        using var terminalWriter = new StringWriter();
        using var htmlWriter = new StringWriter();
        using var junitWriter = new StringWriter();

        TerminalRenderer.Render(buffer, terminalWriter, diffLookup: null);
        HtmlRenderer.Render(buffer, htmlWriter, diffLookup: null);
        JunitXmlRenderer.Render(buffer, junitWriter);

        var htmlOutput = htmlWriter.ToString();

        // The fixed buffer holds exactly one scenario per verdict.
        const int expectedTests = 4;
        const int expectedFailures = 1;
        const int expectedErrors = 1;
        const int expectedSkipped = 1;

        // JUnit: the <testsuite> aggregate attributes mirror the verdict mix exactly
        // (Fail→failures, EnvError→errors, Inconclusive→skipped); Pass contributes only
        // to the total tests count.  The <testsuites> root mirrors the same shape.
        var doc = XDocument.Parse(junitWriter.ToString());
        var suite = doc.Descendants("testsuite").Single();
        Assert.Equal(expectedTests, ParseInt(suite, "tests"));
        Assert.Equal(expectedFailures, ParseInt(suite, "failures"));
        Assert.Equal(expectedErrors, ParseInt(suite, "errors"));
        Assert.Equal(expectedSkipped, ParseInt(suite, "skipped"));

        var suites = doc.Root!;
        Assert.Equal("testsuites", suites.Name.LocalName);
        Assert.Equal(expectedTests, ParseInt(suites, "tests"));
        Assert.Equal(expectedFailures, ParseInt(suites, "failures"));
        Assert.Equal(expectedErrors, ParseInt(suites, "errors"));
        Assert.Equal(expectedSkipped, ParseInt(suites, "skipped"));

        // HTML: the run-summary block tallies one of each verdict, consistent with the
        // JUnit aggregate (the per-scenario VerdictCounts summed across scenarios).  The
        // summary is now a real <table> (WCAG 1.3.1): each verdict is a row whose label
        // sits in a <th scope="row"> and whose count sits in the adjacent <td>, so the
        // markup is "…<span class="verdict">PASS</span></th><td>1</td>".  Assert each
        // count of 1 is present for its verdict label in that row shape.
        Assert.Contains(">PASS</span></th><td>1</td>", htmlOutput, StringComparison.Ordinal);
        Assert.Contains(">FAIL</span></th><td>1</td>", htmlOutput, StringComparison.Ordinal);
        Assert.Contains(">ENV_ERROR</span></th><td>1</td>", htmlOutput, StringComparison.Ordinal);
        Assert.Contains(">INCONCLUSIVE</span></th><td>1</td>", htmlOutput, StringComparison.Ordinal);

        // Terminal: each scenario-completed summary line carries its own per-verdict
        // count of 1.  The single passing scenario's summary line shows pass=1, the
        // failing one fail=1, the env-error one envError=1, the inconclusive one
        // inconclusive=1 — proving the terminal renderer's counts agree with the others.
        Assert.Equal(1, CountTerminalScenarioField(terminalWriter.ToString(), PassScenario, "pass"));
        Assert.Equal(1, CountTerminalScenarioField(terminalWriter.ToString(), FailScenario, "fail"));
        Assert.Equal(1, CountTerminalScenarioField(terminalWriter.ToString(), EnvScenario, "envError"));
        Assert.Equal(1, CountTerminalScenarioField(terminalWriter.ToString(), IncScenario, "inconclusive"));
    }

    // -------------------------------------------------------------------------
    // Scenario-duration derivation parity: the frozen v1 wire contract gives
    // ScenarioCompletedEvent no durationMs field, so JUnit, HTML AND the terminal
    // (issue #569) all derive the scenario's duration from the SAME
    // scenario-started/scenario-completed timestamp delta (see the fix note on
    // JunitXmlRenderer.DeriveScenarioDurationMs / HtmlRenderer.DeriveScenarioDurationMs /
    // TerminalRenderer.DeriveScenarioDurationMs). This is what pins the three
    // independent helpers together: ONE stream, fed to all three renderers, must
    // yield the identical derived millisecond value.
    // -------------------------------------------------------------------------

    public static IEnumerable<object[]> ScenarioDurationDeltaCases()
    {
        // A genuine, low-second-order delta (1.234s, NOT sub-second): all three
        // renderers must show 1234 ms.
        yield return new object[] { TimeSpan.FromMilliseconds(1234), "1.234", 1234L };

        // A sub-millisecond delta that rounds DOWN to zero: all three renderers must
        // agree on a zero duration (JUnit "0.000", HTML "0 ms", terminal "total=0 ms"),
        // not merely all be non-null.
        yield return new object[] { TimeSpan.FromMilliseconds(0.4), "0.000", 0L };

        // completed PRECEDES started (clock skew / reordering): the derivation clamps
        // at zero rather than a negative duration, and all three renderers must agree.
        yield return new object[] { TimeSpan.FromSeconds(-5), "0.000", 0L };

        // A MIDPOINT value: MidpointRounding.AwayFromZero must round 2.5 UP to 3, not
        // down to 2 (ToEven) and not truncate to 2. This row fails if any of the three
        // helpers switches to ToEven or truncation.
        yield return new object[] { TimeSpan.FromMilliseconds(2.5), "0.003", 3L };

        // A non-midpoint fractional value: 1234.6 rounds UP to 1235 under
        // AwayFromZero. Distinct from the 2.5ms row because a rounding-mode bug that
        // only misfires exactly at the midpoint would pass this row and fail that one
        // (or vice versa for a bug that only misfires on ordinary fractions).
        yield return new object[] { TimeSpan.FromMilliseconds(1234.6), "1.235", 1235L };
    }

    [Theory]
    [MemberData(nameof(ScenarioDurationDeltaCases))]
    public void AllRenderers_DeriveSameScenarioDuration_FromTimestampDelta(
        TimeSpan delta,
        string expectedJunitTime,
        long expectedDerivedDurationMs)
    {
        var startedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var completedAt = startedAt + delta;

        // ONE stream, fed to all three renderers — the §14 single-stream model applied
        // to the duration derivation specifically.
        var buffer = new[]
        {
            Line(new ScenarioStartedEvent
            {
                RunId = "run-duration-parity",
                ScenarioId = "duration-flow",
                Timestamp = startedAt,
            }),
            Line(new ScenarioCompletedEvent
            {
                RunId = "run-duration-parity",
                ScenarioId = "duration-flow",
                Verdict = Verdict.Pass,
                Counts = new VerdictCounts { Pass = 1 },
                Timestamp = completedAt,
            }),
        };

        using var terminalWriter = new StringWriter();
        using var htmlWriter = new StringWriter();
        using var junitWriter = new StringWriter();

        TerminalRenderer.Render(buffer, terminalWriter, diffLookup: null);
        HtmlRenderer.Render(buffer, htmlWriter, diffLookup: null);
        JunitXmlRenderer.Render(buffer, junitWriter);

        // JUnit: the <testcase> time attribute names ITS derivation.
        var junitDoc = XDocument.Parse(junitWriter.ToString());
        var testcase = junitDoc.Descendants("testcase").Single();
        Assert.Equal(expectedJunitTime, (string?)testcase.Attribute("time"));

        // HTML: the scenario heading's duration suffix names ITS derivation, scoped to
        // the heading (immediately after the verdict span) so a step-level suffix
        // elsewhere in the document cannot satisfy this by accident.
        var htmlOutput = htmlWriter.ToString();
        var expectedHtmlSuffix = string.Format(
            CultureInfo.InvariantCulture,
            "<span class=\"verdict\">PASS</span> ({0} ms)</h2>",
            expectedDerivedDurationMs);
        Assert.True(
            htmlOutput.Contains(expectedHtmlSuffix, StringComparison.Ordinal),
            "HTML scenario heading did not carry the expected duration suffix "
            + $"'{expectedHtmlSuffix}' for a {delta.TotalMilliseconds}ms timestamp delta, "
            + $"while JUnit derived time=\"{expectedJunitTime}\" from the SAME stream — "
            + "HtmlRenderer.DeriveScenarioDurationMs disagrees with its siblings.");

        // Terminal (issue #569): the scenario summary line's ` total=N ms` suffix names
        // ITS derivation — same stream, same expected millisecond value as JUnit/HTML.
        var terminalOutput = terminalWriter.ToString();
        var expectedTerminalSuffix = string.Format(
            CultureInfo.InvariantCulture,
            " total={0} ms)",
            expectedDerivedDurationMs);
        Assert.True(
            terminalOutput.Contains(expectedTerminalSuffix, StringComparison.Ordinal),
            "Terminal scenario summary line did not carry the expected duration suffix "
            + $"'{expectedTerminalSuffix}' for a {delta.TotalMilliseconds}ms timestamp delta, "
            + $"while JUnit derived time=\"{expectedJunitTime}\" from the SAME stream — "
            + "TerminalRenderer's derived total disagrees with its siblings.");
    }

    // -------------------------------------------------------------------------
    // Scenario-duration derivation parity, the ABSENT-duration branches: all three
    // renderers must agree that no duration could be derived at all — JUnit falls
    // back to "0.000", and HTML/the terminal each omit their own duration suffix
    // entirely (not merely a derived zero, which the theory above already covers).
    // -------------------------------------------------------------------------

    public static IEnumerable<object[]> ScenarioDurationAbsentCases()
    {
        // No scenario-started at all: StartedAt is never recorded, so none of the
        // three helpers' derivation can run.
        yield return new object[] { /* includeStartedEvent */ false, /* completedTimestampIsDefault */ false };

        // A scenario-started IS present and carries a real timestamp, but the
        // scenario-completed event's OWN Timestamp is left at the default (unset)
        // value — treated as absent by the same default-Timestamp rule the
        // scenario-started side applies (see the fix note on the ScenarioStarted
        // case in all three renderers).
        yield return new object[] { /* includeStartedEvent */ true, /* completedTimestampIsDefault */ true };
    }

    [Theory]
    [MemberData(nameof(ScenarioDurationAbsentCases))]
    public void AllRenderers_AgreeOnAbsentScenarioDuration(
        bool includeStartedEvent,
        bool completedTimestampIsDefault)
    {
        var startedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var buffer = new List<string>();
        if (includeStartedEvent)
        {
            buffer.Add(Line(new ScenarioStartedEvent
            {
                RunId = "run-duration-absent",
                ScenarioId = "duration-flow",
                Timestamp = startedAt,
            }));
        }

        var completedEvent = new ScenarioCompletedEvent
        {
            RunId = "run-duration-absent",
            ScenarioId = "duration-flow",
            Verdict = Verdict.Pass,
            Counts = new VerdictCounts { Pass = 1 },
        };
        if (!completedTimestampIsDefault)
        {
            completedEvent = completedEvent with { Timestamp = startedAt.AddSeconds(5) };
        }

        buffer.Add(Line(completedEvent));

        using var terminalWriter = new StringWriter();
        using var htmlWriter = new StringWriter();
        using var junitWriter = new StringWriter();

        TerminalRenderer.Render(buffer, terminalWriter, diffLookup: null);
        HtmlRenderer.Render(buffer, htmlWriter, diffLookup: null);
        JunitXmlRenderer.Render(buffer, junitWriter);

        // JUnit: no duration could be derived, so the pre-#566 zero rendering applies.
        var junitDoc = XDocument.Parse(junitWriter.ToString());
        var testcase = junitDoc.Descendants("testcase").Single();
        Assert.Equal("0.000", (string?)testcase.Attribute("time"));

        // HTML: the scenario heading must carry NO " ms)" suffix at all (distinct from
        // the derived-zero "(0 ms)" case) — isolate the heading so a step-level
        // suffix elsewhere in the document cannot satisfy this by accident.
        var htmlOutput = htmlWriter.ToString();
        var headingStart = htmlOutput.IndexOf("<h2>Scenario:", StringComparison.Ordinal);
        Assert.True(headingStart >= 0, "The scenario heading must be present to be asserted over.");
        var headingEnd = htmlOutput.IndexOf("</h2>", headingStart, StringComparison.Ordinal);
        Assert.True(headingEnd > headingStart, "The scenario heading must be a well-formed <h2>.");
        var heading = htmlOutput[headingStart..(headingEnd + "</h2>".Length)];
        Assert.DoesNotContain("ms)", heading, StringComparison.Ordinal);

        // Terminal (issue #569): agrees with HTML's absent branch — no " total=N ms"
        // suffix at all, isolated to the scenario summary line so a step-level suffix
        // elsewhere cannot satisfy this by accident.
        var terminalOutput = terminalWriter.ToString();
        var terminalLine = terminalOutput
            .Split(NewlineSeparators, StringSplitOptions.None)
            .Single(line => line.StartsWith("Scenario 'duration-flow': ", StringComparison.Ordinal));
        Assert.DoesNotContain("total=", terminalLine, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Two rules no prior renderer test pinned: FIRST-WINS on a duplicate
    // scenario-started, and the default-Timestamp scenario-started NOT being
    // recorded at all.  The first fails under a last-wins rule, the second under an
    // accept-default rule, in any of the three renderers.
    // -------------------------------------------------------------------------

    [Fact]
    public void AllRenderers_FirstScenarioStartedWins_OnDuplicate()
    {
        var firstStartedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var duplicateStartedAt = firstStartedAt.AddSeconds(1);
        var completedAt = firstStartedAt.AddMilliseconds(1234);

        // A LAST-WINS mutation would derive completedAt - duplicateStartedAt = 234ms
        // instead of the correct completedAt - firstStartedAt = 1234ms.
        var buffer = new[]
        {
            Line(new ScenarioStartedEvent
            {
                RunId = "run-first-wins",
                ScenarioId = "duplicate-start-flow",
                Timestamp = firstStartedAt,
            }),
            Line(new ScenarioStartedEvent
            {
                RunId = "run-first-wins",
                ScenarioId = "duplicate-start-flow",
                Timestamp = duplicateStartedAt,
            }),
            Line(new ScenarioCompletedEvent
            {
                RunId = "run-first-wins",
                ScenarioId = "duplicate-start-flow",
                Verdict = Verdict.Pass,
                Counts = new VerdictCounts { Pass = 1 },
                Timestamp = completedAt,
            }),
        };

        using var terminalWriter = new StringWriter();
        using var htmlWriter = new StringWriter();
        using var junitWriter = new StringWriter();

        TerminalRenderer.Render(buffer, terminalWriter, diffLookup: null);
        HtmlRenderer.Render(buffer, htmlWriter, diffLookup: null);
        JunitXmlRenderer.Render(buffer, junitWriter);

        var junitDoc = XDocument.Parse(junitWriter.ToString());
        var testcase = junitDoc.Descendants("testcase").Single();
        Assert.Equal("1.234", (string?)testcase.Attribute("time"));

        Assert.Contains(
            "<span class=\"verdict\">PASS</span> (1234 ms)</h2>",
            htmlWriter.ToString(),
            StringComparison.Ordinal);

        Assert.Contains(" total=1234 ms)", terminalWriter.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AllRenderers_DefaultTimestampScenarioStarted_IsNotRecorded()
    {
        // scenario-started's OWN Timestamp is left default (unset) — the
        // "envelope.Timestamp != default" recording guard must skip it entirely, exactly
        // as if no scenario-started had been seen at all. An ACCEPT-DEFAULT-TS mutation
        // (dropping that guard) would instead record it and derive a bogus multi-year
        // delta from default(DateTimeOffset) (0001-01-01) against the real completed
        // timestamp below, rather than reporting an absent duration.
        var buffer = new[]
        {
            Line(new ScenarioStartedEvent
            {
                RunId = "run-default-ts",
                ScenarioId = "default-ts-flow",
                // Timestamp deliberately left unset (default(DateTimeOffset)).
            }),
            Line(new ScenarioCompletedEvent
            {
                RunId = "run-default-ts",
                ScenarioId = "default-ts-flow",
                Verdict = Verdict.Pass,
                Counts = new VerdictCounts { Pass = 1 },
                Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 5, TimeSpan.Zero),
            }),
        };

        using var terminalWriter = new StringWriter();
        using var htmlWriter = new StringWriter();
        using var junitWriter = new StringWriter();

        TerminalRenderer.Render(buffer, terminalWriter, diffLookup: null);
        HtmlRenderer.Render(buffer, htmlWriter, diffLookup: null);
        JunitXmlRenderer.Render(buffer, junitWriter);

        var junitDoc = XDocument.Parse(junitWriter.ToString());
        var testcase = junitDoc.Descendants("testcase").Single();
        Assert.Equal("0.000", (string?)testcase.Attribute("time"));

        var htmlOutput = htmlWriter.ToString();
        var headingStart = htmlOutput.IndexOf("<h2>Scenario:", StringComparison.Ordinal);
        Assert.True(headingStart >= 0, "The scenario heading must be present to be asserted over.");
        var headingEnd = htmlOutput.IndexOf("</h2>", headingStart, StringComparison.Ordinal);
        Assert.True(headingEnd > headingStart, "The scenario heading must be a well-formed <h2>.");
        var heading = htmlOutput[headingStart..(headingEnd + "</h2>".Length)];
        Assert.DoesNotContain("ms)", heading, StringComparison.Ordinal);

        var terminalOutput = terminalWriter.ToString();
        var terminalLine = terminalOutput
            .Split(NewlineSeparators, StringSplitOptions.None)
            .Single(line => line.StartsWith("Scenario 'default-ts-flow': ", StringComparison.Ordinal));
        Assert.DoesNotContain("total=", terminalLine, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // #571: a "runId": null line must be tolerated IDENTICALLY by all three
    // renderers — none may render the invalid scenario, and the two valid
    // scenarios surrounding it must still render on every surface.  Before the
    // fix this diverged: HtmlRenderer threw ArgumentNullException and aborted its
    // whole document (ReportModel.GetOrAddScenario -> _lastScenarioByRun[runId] =
    // scenario, with a null dictionary key), while JunitXmlRenderer and
    // TerminalRenderer tolerated the line via their ValueTuple (runId, scenarioId)
    // cache — which accepts a null element — and went on to render a scenario
    // FROM the invalid line, using each renderer's own GetStr(envelope, "scenarioId")
    // ?? "(unknown)" fallback (not a value the wire itself carries) for any field
    // the line happened to omit.
    // -------------------------------------------------------------------------

    [Fact]
    public void AllRenderers_IgnoreAnEnvelopeWithNullRunId()
    {
        // `required` enforces presence only, not non-nullness, so this line
        // satisfies `required string RunId` on the untyped envelope and would otherwise
        // deserialise to a null RunId.
        const string nullRunIdScenarioStarted =
            """{"v":1,"schemaVersion":"v1","type":"scenario-started","ts":"2026-01-01T00:00:00Z","runId":null,"scenarioId":"poisoned-flow"}""";
        const string nullRunIdScenarioCompleted =
            """{"v":1,"schemaVersion":"v1","type":"scenario-completed","ts":"2026-01-01T00:00:05Z","runId":null,"scenarioId":"poisoned-flow","verdict":"PASS"}""";

        var buffer = new List<string>
        {
            Line(new ScenarioStartedEvent { RunId = "run-before", ScenarioId = "before-flow" }),
            Line(new StepCompletedEvent
            {
                RunId = "run-before",
                StepId = "before-step",
                Verdict = Verdict.Pass,
                DurationMs = 10,
            }),
            Line(new ScenarioCompletedEvent
            {
                RunId = "run-before",
                ScenarioId = "before-flow",
                Verdict = Verdict.Pass,
                Counts = new VerdictCounts { Pass = 1 },
            }),
            nullRunIdScenarioStarted,
            nullRunIdScenarioCompleted,
            Line(new ScenarioStartedEvent { RunId = "run-after", ScenarioId = "after-flow" }),
            Line(new StepCompletedEvent
            {
                RunId = "run-after",
                StepId = "after-step",
                Verdict = Verdict.Fail,
                DurationMs = 15,
            }),
            Line(new ScenarioCompletedEvent
            {
                RunId = "run-after",
                ScenarioId = "after-flow",
                Verdict = Verdict.Fail,
                Counts = new VerdictCounts { Fail = 1 },
            }),
        };

        using var terminalWriter = new StringWriter();
        using var htmlWriter = new StringWriter();
        using var junitWriter = new StringWriter();

        var terminalEx = Record.Exception(() => TerminalRenderer.Render(buffer, terminalWriter, diffLookup: null));
        var htmlEx = Record.Exception(() => HtmlRenderer.Render(buffer, htmlWriter, diffLookup: null));
        var junitEx = Record.Exception(() => JunitXmlRenderer.Render(buffer, junitWriter));

        Assert.Null(terminalEx);
        Assert.Null(htmlEx);
        Assert.Null(junitEx);

        var terminalOutput = terminalWriter.ToString();
        var htmlOutput = htmlWriter.ToString();
        var junitOutput = junitWriter.ToString();

        // None of the three renderers surfaces the poisoned scenario's id anywhere.
        Assert.DoesNotContain("poisoned-flow", terminalOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("poisoned-flow", htmlOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("poisoned-flow", junitOutput, StringComparison.Ordinal);

        // Each renderer still renders BOTH valid scenarios' verdicts.
        var expectedSurvivingVerdicts = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["before-flow"] = "PASS",
            ["after-flow"] = "FAIL",
        };

        Assert.Equal(expectedSurvivingVerdicts, ExtractTerminalVerdicts(terminalOutput, expectedSurvivingVerdicts.Keys));
        Assert.Equal(expectedSurvivingVerdicts, ExtractHtmlVerdicts(htmlOutput, expectedSurvivingVerdicts.Keys));
        Assert.Equal(expectedSurvivingVerdicts, ExtractJunitVerdicts(junitOutput, expectedSurvivingVerdicts.Keys));

        // Issue #588: BOTH null-runId lines (scenario-started + scenario-completed) are
        // individually unreadable, so all three renderers surface a count of 2 — the
        // SAME count, on the SAME stream.
        var terminalTrailing = SplitLines(terminalOutput).Where(l => l.Length > 0).ToArray();
        Assert.Equal(
            "2 event-stream lines could not be read, so the output above may be incomplete.",
            terminalTrailing[^1]);

        Assert.Contains(
            "<p class=\"skipped-lines\">2 event-stream lines could not be read, so this report may be incomplete.</p>",
            htmlOutput,
            StringComparison.Ordinal);

        var junitDoc = XDocument.Parse(junitOutput);
        var junitSkipped = junitDoc.Root!.Element("testsuite")!.Element("properties")!
            .Elements("property")
            .Single(p => (string?)p.Attribute("name") == "vouchfx.skippedEventLines");
        Assert.Equal("2", (string?)junitSkipped.Attribute("value"));
    }

    // -------------------------------------------------------------------------
    // Issue #588: every renderer reads the event stream only inside its per-line guard,
    // so a renderer counts a line when a read it makes on that line throws.  The
    // counts therefore agree for a line that fails where every renderer reads it, and
    // differ only by which values each renderer reads:
    //   • a malformed-JSON line, or a FromLine refusal (e.g. a null runId/type, #571),
    //     fails in the untyped envelope parse and FromLine's own guard — common code
    //     every renderer's per-line loop shares — so all three count it (the
    //     malformed-JSON row below is the simplest case);
    //   • an undecodable VALUE is counted by every renderer that reads it: `scenarioId`
    //     by all three (AllRenderers_MixedUnreadableLines_..., further down, where all
    //     three count 4); `file` on scenario-started by JunitXmlRenderer alone
    //     (OnlyJunitRenderer_...); a step-completed line's `captured` entries, and the
    //     `observation` a diff lookup reads, by the terminal and HTML renderers but not
    //     by JunitXmlRenderer, which reads only the verdict of a step-completed line and,
    //     when that is INCONCLUSIVE, its stepId and observation (TerminalAndHtml_...).
    // -------------------------------------------------------------------------

    [Fact]
    public void AllRenderers_PlainMalformedJsonLines_SurfaceTheSameSkippedCount()
    {
        var buffer = new List<string>
        {
            "{ not valid json 1",
            "{ not valid json 2",
            Line(new ScenarioStartedEvent { RunId = "run-clean", ScenarioId = "clean-flow" }),
            Line(new ScenarioCompletedEvent
            {
                RunId = "run-clean",
                ScenarioId = "clean-flow",
                Verdict = Verdict.Pass,
                Counts = new VerdictCounts { Pass = 1 },
            }),
        };

        using var terminalWriter = new StringWriter();
        using var htmlWriter = new StringWriter();
        using var junitWriter = new StringWriter();

        TerminalRenderer.Render(buffer, terminalWriter, diffLookup: null);
        HtmlRenderer.Render(buffer, htmlWriter, diffLookup: null);
        JunitXmlRenderer.Render(buffer, junitWriter);

        var terminalTrailing = SplitLines(terminalWriter.ToString()).Where(l => l.Length > 0).ToArray();
        Assert.Equal(
            "2 event-stream lines could not be read, so the output above may be incomplete.",
            terminalTrailing[^1]);

        Assert.Contains(
            "<p class=\"skipped-lines\">2 event-stream lines could not be read, so this report may be incomplete.</p>",
            htmlWriter.ToString(),
            StringComparison.Ordinal);

        var junitDoc = XDocument.Parse(junitWriter.ToString());
        var junitSkipped = junitDoc.Root!.Element("testsuite")!.Element("properties")!
            .Elements("property")
            .Single(p => (string?)p.Attribute("name") == "vouchfx.skippedEventLines");
        Assert.Equal("2", (string?)junitSkipped.Attribute("value"));
    }

    [Fact]
    public void AllRenderers_MixedUnreadableLines_SurfaceTheSameCount_AndNeverLeakTheMarker()
    {
        // Four independently-unreadable lines, each exercising a DIFFERENT branch of
        // the per-line tolerance catch: two plain malformed-JSON lines (one carrying a
        // distinctive marker the buffer must never leak — malformed text is never
        // parsed, so the marker can never reach any renderer's output), one
        // "runId": null line (#571's typed-envelope guard), and one lone-surrogate
        // scenarioId line (parses, throws on GetString — RendererSurrogateToleranceTests).
        //
        // scenarioId is read by ALL THREE renderers' per-line-guarded extraction (issue
        // #588: HtmlRenderer.GetStr no longer catches its own read
        // failure — see its remarks), so this particular poison line is one every
        // renderer rejects identically: all three surface 4 (2 malformed + 1 null-runId
        // + 1 lone-surrogate). This is the "value all three read" case from this
        // section's header comment, NOT a counter-example to it — a scenario-started
        // line with an unreadable FIELD ONLY JunitXmlRenderer READS (e.g. `file`) would
        // instead diverge, which this buffer does not exercise.
        const string Marker = "HOSTILE_MARKER_9f3a2";
        const string NullRunIdLine =
            """{"v":1,"schemaVersion":"v1","type":"scenario-started","ts":"2026-01-01T00:00:00Z","runId":null,"scenarioId":"poisoned-null-runid"}""";
        const string LoneSurrogateLine =
            "{\"v\":1,\"schemaVersion\":\"v1\",\"type\":\"scenario-completed\","
            + "\"ts\":\"2026-01-01T00:00:00Z\",\"runId\":\"run-bad\","
            + "\"scenarioId\":\"bad\\uD800scn\",\"verdict\":\"FAIL\","
            + "\"counts\":{\"pass\":0,\"fail\":1,\"envError\":0,\"inconclusive\":0}}";

        var buffer = new List<string>
        {
            Line(new ScenarioStartedEvent { RunId = "run-before", ScenarioId = "before-flow" }),
            Line(new ScenarioCompletedEvent
            {
                RunId = "run-before",
                ScenarioId = "before-flow",
                Verdict = Verdict.Pass,
                Counts = new VerdictCounts { Pass = 1 },
            }),

            "{ malformed with no marker",
            "{ malformed carrying " + Marker,
            NullRunIdLine,
            LoneSurrogateLine,

            Line(new ScenarioStartedEvent { RunId = "run-after", ScenarioId = "after-flow" }),
            Line(new ScenarioCompletedEvent
            {
                RunId = "run-after",
                ScenarioId = "after-flow",
                Verdict = Verdict.Pass,
                Counts = new VerdictCounts { Pass = 1 },
            }),
        };

        using var terminalWriter = new StringWriter();
        using var htmlWriter = new StringWriter();
        using var junitWriter = new StringWriter();

        TerminalRenderer.Render(buffer, terminalWriter, diffLookup: null);
        HtmlRenderer.Render(buffer, htmlWriter, diffLookup: null);
        JunitXmlRenderer.Render(buffer, junitWriter);

        var terminalOutput = terminalWriter.ToString();
        var htmlOutput = htmlWriter.ToString();
        var junitOutput = junitWriter.ToString();

        // The marker is inside MALFORMED text — it is never parsed, so it can never
        // reach any renderer's output.
        Assert.DoesNotContain(Marker, terminalOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(Marker, htmlOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(Marker, junitOutput, StringComparison.Ordinal);

        // Terminal: 4 (2 malformed + 1 null-runId + 1 lone-surrogate).
        var terminalTrailing = SplitLines(terminalOutput).Where(l => l.Length > 0).ToArray();
        Assert.Equal(
            "4 event-stream lines could not be read, so the output above may be incomplete.",
            terminalTrailing[^1]);
        Assert.Single(terminalTrailing, l => l.Contains("event-stream line", StringComparison.Ordinal));

        // JUnit: 4, same four lines — every renderer's untyped-envelope parse and
        // FromLine's own guard are shared code, and scenarioId is read by all three.
        var junitDoc = XDocument.Parse(junitOutput);
        var junitSkipped = junitDoc.Root!.Element("testsuite")!.Element("properties")!
            .Elements("property")
            .Single(p => (string?)p.Attribute("name") == "vouchfx.skippedEventLines");
        Assert.Equal("4", (string?)junitSkipped.Attribute("value"));

        // HTML: also 4 — GetStr propagates the lone-surrogate scenarioId failure to
        // BuildModel's own per-line catch exactly like its siblings.
        Assert.Contains(
            "<p class=\"skipped-lines\">4 event-stream lines could not be read, so this report may be incomplete.</p>",
            htmlOutput,
            StringComparison.Ordinal);

        // The two surrounding valid scenarios still render on every surface.
        Assert.Contains("before-flow", terminalOutput, StringComparison.Ordinal);
        Assert.Contains("after-flow", terminalOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("poisoned-null-runid", terminalOutput, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Issue #588: a VALUE-level failure — a field unreadable inside an otherwise-valid
    // envelope — is counted only by a renderer that actually reads that field.  This is
    // the genuine divergence this section's header comment describes, distinct from the
    // line-level rejection cases above (which all three renderers share).
    // -------------------------------------------------------------------------

    [Fact]
    public void OnlyJunitRenderer_CountsAScenarioStartedLine_WhoseUnreadableFileFieldOnlyItReads()
    {
        // scenarioId is clean; `file` carries a lone-surrogate escape.  JunitXmlRenderer
        // reads `file` (for classname) inside its per-line-guarded BuildModel
        // (`scenario.File ??= GetStr(envelope, "file")`), so the read failure propagates
        // to ITS per-line catch and the line is counted. Neither TerminalRenderer nor
        // HtmlRenderer reads `file` on a scenario-started event AT ALL — the field simply
        // never gets extracted — so the line parses and renders normally for both, and
        // neither counts it as skipped.
        const string PoisonedFileLine =
            "{\"v\":1,\"schemaVersion\":\"v1\",\"type\":\"scenario-started\","
            + "\"ts\":\"2026-01-01T00:00:00Z\",\"runId\":\"run-file\","
            + "\"scenarioId\":\"file-poisoned\",\"file\":\"bad\\uD800.e2e.yaml\"}";

        var buffer = new List<string>
        {
            PoisonedFileLine,
            Line(new ScenarioCompletedEvent
            {
                RunId = "run-file",
                ScenarioId = "file-poisoned",
                Verdict = Verdict.Pass,
                Counts = new VerdictCounts { Pass = 1 },
            }),
        };

        using var terminalWriter = new StringWriter();
        using var htmlWriter = new StringWriter();
        using var junitWriter = new StringWriter();

        TerminalRenderer.Render(buffer, terminalWriter, diffLookup: null);
        HtmlRenderer.Render(buffer, htmlWriter, diffLookup: null);
        JunitXmlRenderer.Render(buffer, junitWriter);

        // Terminal and HTML: neither reads `file` on scenario-started, so this line is
        // fully readable to both — 0 skipped, no note/paragraph surfaced.
        Assert.DoesNotContain("could not be read", terminalWriter.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("skipped-lines", htmlWriter.ToString(), StringComparison.Ordinal);
        Assert.Contains("file-poisoned", terminalWriter.ToString(), StringComparison.Ordinal);

        // JUnit: DOES read `file`, so the poisoned value propagates to its per-line
        // catch and this scenario-started line is counted skipped.  The FOLLOWING
        // scenario-completed line for the same (runId, scenarioId) still supplies the
        // testcase's verdict independently (GetOrAddScenario resolves to the SAME
        // ScenarioModel by key regardless of which line first touched it) — this test
        // pins only the skip COUNT, not the testcase's own verdict.
        var junitDoc = XDocument.Parse(junitWriter.ToString());
        var junitSkipped = junitDoc.Root!.Element("testsuite")!.Element("properties")!
            .Elements("property")
            .Single(p => (string?)p.Attribute("name") == "vouchfx.skippedEventLines");
        Assert.Equal("1", (string?)junitSkipped.Attribute("value"));
    }

    [Fact]
    public void TerminalAndHtml_CountAStepCompletedLine_WhoseCapturedNameIsUnreadable_JunitDoesNot()
    {
        // captured[0].name carries a lone-surrogate escape in its VALUE. The terminal and
        // HTML renderers both read a step-completed line's captured entries inside their
        // per-line guard, so both count the line. JunitXmlRenderer never reads captured
        // entries (of a PASS step's line it reads the verdict only), so the value is never
        // decoded there and nothing is counted.
        const string PoisonedCaptureLine =
            """{"v":1,"schemaVersion":"v1","type":"step-completed","ts":"2026-01-01T00:00:01Z","runId":"run-cap","stepId":"cap-step","verdict":"PASS","durationMs":3,"captured":[{"name":"bad\uD800var","path":"$.id","matched":true}]}""";

        var buffer = new List<string>
        {
            Line(new ScenarioStartedEvent { RunId = "run-cap", ScenarioId = "cap-flow" }),
            PoisonedCaptureLine,
            Line(new ScenarioCompletedEvent
            {
                RunId = "run-cap",
                ScenarioId = "cap-flow",
                Verdict = Verdict.Pass,
                Counts = new VerdictCounts { Pass = 1 },
            }),
        };

        using var terminalWriter = new StringWriter();
        using var htmlWriter = new StringWriter();
        using var junitWriter = new StringWriter();

        TerminalRenderer.Render(buffer, terminalWriter, diffLookup: null);
        HtmlRenderer.Render(buffer, htmlWriter, diffLookup: null);
        JunitXmlRenderer.Render(buffer, junitWriter);

        var terminalTrailing = SplitLines(terminalWriter.ToString()).Where(l => l.Length > 0).ToArray();
        Assert.Equal(
            "1 event-stream line could not be read, so the output above may be incomplete.",
            terminalTrailing[^1]);

        Assert.Contains(
            "<p class=\"skipped-lines\">1 event-stream line could not be read, so this report may be incomplete.</p>",
            htmlWriter.ToString(),
            StringComparison.Ordinal);

        Assert.DoesNotContain("vouchfx.skippedEventLines", junitWriter.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TerminalAndHtml_CountAFailedStepLine_WhoseDiffLookupCannotReadTheObservation()
    {
        // The same diff lookup, handed to both renderers, calls GetString() on an
        // observation value carrying a lone-surrogate escape, as a real IStepDiffRenderer
        // does. Both renderers call the lookup inside their per-line guard, so both count
        // the line. JunitXmlRenderer takes no diff lookup and is not part of this row.
        const string StepStartedLine =
            """{"v":1,"schemaVersion":"v1","type":"step-started","ts":"2026-01-01T00:00:01Z","runId":"run-diff","stepId":"diff-step","kind":"db-assert.postgres"}""";
        const string PoisonedObservationLine =
            """{"v":1,"schemaVersion":"v1","type":"step-completed","ts":"2026-01-01T00:00:02Z","runId":"run-diff","stepId":"diff-step","verdict":"FAIL","durationMs":3,"observation":{"actual":"x\uD800"}}""";

        var buffer = new List<string>
        {
            Line(new ScenarioStartedEvent { RunId = "run-diff", ScenarioId = "diff-flow" }),
            StepStartedLine,
            PoisonedObservationLine,
            Line(new ScenarioCompletedEvent
            {
                RunId = "run-diff",
                ScenarioId = "diff-flow",
                Verdict = Verdict.Fail,
                Counts = new VerdictCounts { Fail = 1 },
            }),
        };

        static string? DiffLookup(string kind, JsonElement observation)
            => "observed " + observation.GetProperty("actual").GetString();

        using var terminalWriter = new StringWriter();
        using var htmlWriter = new StringWriter();

        TerminalRenderer.Render(buffer, terminalWriter, DiffLookup);
        HtmlRenderer.Render(buffer, htmlWriter, DiffLookup);

        var terminalTrailing = SplitLines(terminalWriter.ToString()).Where(l => l.Length > 0).ToArray();
        Assert.Equal(
            "1 event-stream line could not be read, so the output above may be incomplete.",
            terminalTrailing[^1]);

        Assert.Contains(
            "<p class=\"skipped-lines\">1 event-stream line could not be read, so this report may be incomplete.</p>",
            htmlWriter.ToString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void TerminalAndHtml_KeepTheSamePrefix_OfAStepCompletedLineWhoseSecondCaptureIsUnreadable()
    {
        // The SECOND capture's name carries a lone-surrogate escape. Both renderers read
        // the provenance in the same order — captures, then substitutions — and keep what
        // they read before the failing read: the first capture renders in both, and the
        // capture and substitution after the poisoned one are never read by either. Both
        // count the line exactly once.
        const string PoisonedSecondCaptureLine =
            """{"v":1,"schemaVersion":"v1","type":"step-completed","ts":"2026-01-01T00:00:01Z","runId":"run-pfx","stepId":"pfx-step","verdict":"PASS","durationMs":3,"captured":[{"name":"good1","path":"$.g1","matched":true},{"name":"bad\uD800","path":"$.b","matched":true},{"name":"later2","path":"$.l2","matched":true}],"substitutions":[{"placeholder":"latersub","secretDerived":false,"originStepId":"s0"}]}""";

        var buffer = new List<string>
        {
            Line(new ScenarioStartedEvent { RunId = "run-pfx", ScenarioId = "pfx-flow" }),
            PoisonedSecondCaptureLine,
            Line(new ScenarioCompletedEvent
            {
                RunId = "run-pfx",
                ScenarioId = "pfx-flow",
                Verdict = Verdict.Pass,
                Counts = new VerdictCounts { Pass = 1 },
            }),
        };

        using var terminalWriter = new StringWriter();
        using var htmlWriter = new StringWriter();

        TerminalRenderer.Render(buffer, terminalWriter, diffLookup: null);
        HtmlRenderer.Render(buffer, htmlWriter, diffLookup: null);

        var terminalOutput = terminalWriter.ToString();
        var htmlOutput = htmlWriter.ToString();

        foreach (var output in new[] { terminalOutput, htmlOutput })
        {
            Assert.Contains("good1", output, StringComparison.Ordinal);
            Assert.DoesNotContain("later2", output, StringComparison.Ordinal);
            Assert.DoesNotContain("latersub", output, StringComparison.Ordinal);
        }

        var terminalTrailing = SplitLines(terminalOutput).Where(l => l.Length > 0).ToArray();
        Assert.Equal(
            "1 event-stream line could not be read, so the output above may be incomplete.",
            terminalTrailing[^1]);
        Assert.Single(terminalTrailing, l => l.Contains("event-stream line", StringComparison.Ordinal));

        Assert.Contains(
            "<p class=\"skipped-lines\">1 event-stream line could not be read, so this report may be incomplete.</p>",
            htmlOutput,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TerminalAndHtml_DrawNoDiff_ForAStepCompletedLineReadBeforeItsStepStarted()
    {
        // Both renderers resolve a step's kind from the step-started lines read BEFORE
        // the step-completed line. Here the FAIL step-completed (with an observation)
        // arrives first, so neither renderer has a kind for it yet, neither calls the
        // lookup, and neither draws the marker — even though the kind is known by the end
        // of the stream.
        const string Marker = "KIND_RESOLVED_DIFF_MARKER";
        const string StepCompletedFirst =
            """{"v":1,"schemaVersion":"v1","type":"step-completed","ts":"2026-01-01T00:00:01Z","runId":"run-ooo","stepId":"ooo-step","verdict":"FAIL","durationMs":3,"observation":{"actual":"x"}}""";
        const string StepStartedAfter =
            """{"v":1,"schemaVersion":"v1","type":"step-started","ts":"2026-01-01T00:00:02Z","runId":"run-ooo","stepId":"ooo-step","kind":"db-assert.postgres"}""";

        var buffer = new List<string>
        {
            Line(new ScenarioStartedEvent { RunId = "run-ooo", ScenarioId = "ooo-flow" }),
            StepCompletedFirst,
            StepStartedAfter,
            Line(new ScenarioCompletedEvent
            {
                RunId = "run-ooo",
                ScenarioId = "ooo-flow",
                Verdict = Verdict.Fail,
                Counts = new VerdictCounts { Fail = 1 },
            }),
        };

        static string? DiffLookup(string kind, JsonElement observation) => Marker + " " + kind;

        using var terminalWriter = new StringWriter();
        using var htmlWriter = new StringWriter();

        TerminalRenderer.Render(buffer, terminalWriter, DiffLookup);
        HtmlRenderer.Render(buffer, htmlWriter, DiffLookup);

        // The step itself renders in both, so the absence of the marker is not an
        // absence of the step.
        Assert.Contains("ooo-step", terminalWriter.ToString(), StringComparison.Ordinal);
        Assert.Contains("ooo-step", htmlWriter.ToString(), StringComparison.Ordinal);

        Assert.DoesNotContain(Marker, terminalWriter.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Marker, htmlWriter.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AllRenderers_BlankLinesAndUnknownEventType_RenderByteIdentical_ToStreamWithoutThem()
    {
        // Blank lines and an unknown-but-VALID event type are not "unreadable" — they
        // must not be counted or surfaced, and the rendered output must be
        // byte-identical to the same stream with those lines simply absent.
        const string UnknownLine =
            """{"v":1,"schemaVersion":"v1","type":"future-event-2099","ts":"2025-01-01T00:00:00Z","runId":"run-x","somethingNew":{"x":1}}""";

        var cleanBuffer = new List<string>
        {
            Line(new ScenarioStartedEvent { RunId = "run-clean", ScenarioId = "clean-flow" }),
            Line(new ScenarioCompletedEvent
            {
                RunId = "run-clean",
                ScenarioId = "clean-flow",
                Verdict = Verdict.Pass,
                Counts = new VerdictCounts { Pass = 1 },
            }),
        };

        var noisyBuffer = new List<string>
        {
            string.Empty,
            "   ",
            UnknownLine,
            cleanBuffer[0],
            cleanBuffer[1],
            string.Empty,
        };

        AssertByteIdentical(TerminalRenderer.Render, cleanBuffer, noisyBuffer);
        AssertByteIdentical(HtmlRenderer.Render, cleanBuffer, noisyBuffer);
        AssertJunitByteIdentical(cleanBuffer, noisyBuffer);
    }

    private static void AssertByteIdentical(
        Action<IEnumerable<string>, TextWriter> render, List<string> cleanBuffer, List<string> noisyBuffer)
    {
        using var cleanWriter = new StringWriter();
        using var noisyWriter = new StringWriter();

        render(cleanBuffer, cleanWriter);
        render(noisyBuffer, noisyWriter);

        Assert.Equal(cleanWriter.ToString(), noisyWriter.ToString());

        // No skipped-lines surfacing on either rendering — nothing was unreadable.
        Assert.DoesNotContain("could not be read", cleanWriter.ToString(), StringComparison.Ordinal);
    }

    private static void AssertJunitByteIdentical(List<string> cleanBuffer, List<string> noisyBuffer)
    {
        using var cleanWriter = new StringWriter();
        using var noisyWriter = new StringWriter();

        JunitXmlRenderer.Render(cleanBuffer, cleanWriter);
        JunitXmlRenderer.Render(noisyBuffer, noisyWriter);

        Assert.Equal(cleanWriter.ToString(), noisyWriter.ToString());
        Assert.DoesNotContain("vouchfx.skippedEventLines", cleanWriter.ToString(), StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Per-renderer verdict extraction.
    // -------------------------------------------------------------------------

    /// <summary>
    /// Extracts each scenario's verdict token from the terminal output.  The terminal
    /// renderer prints one summary line per scenario:
    /// <c>Scenario '{id}': {TOKEN}  (pass=… fail=… envError=… inconclusive=…)</c>.
    /// The token sits between the scenario-id quote+colon and the counts parenthesis.
    /// </summary>
    private static SortedDictionary<string, string> ExtractTerminalVerdicts(
        string output, IEnumerable<string>? scenarioIds = null)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);

        foreach (var scenarioId in scenarioIds ?? ExpectedVerdicts.Keys)
        {
            // Match only the scenario-COMPLETED summary line: it begins
            // "Scenario '{id}': " (the started line is "Scenario '{id}' started",
            // with no colon after the closing quote, so it cannot match).
            var prefix = string.Format(CultureInfo.InvariantCulture, "Scenario '{0}': ", scenarioId);

            string? token = null;
            foreach (var line in SplitLines(output))
            {
                if (!line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                // The verdict token is the run of non-space characters immediately
                // after the prefix (the renderer separates it from the counts with two
                // spaces).
                var rest = line.Substring(prefix.Length).TrimStart();
                var space = rest.IndexOf(' ', StringComparison.Ordinal);
                token = space < 0 ? rest : rest.Substring(0, space);
                break;
            }

            Assert.True(
                token is not null,
                $"Terminal output has no scenario-completed summary line for '{scenarioId}'.");
            result[scenarioId] = token!;
        }

        return result;
    }

    /// <summary>
    /// Extracts each scenario's verdict token from the HTML output.  The report is an
    /// HTML5 document (void elements such as <c>&lt;meta charset="utf-8"&gt;</c> and the
    /// <c>&lt;!DOCTYPE html&gt;</c> preamble), so it is NOT XML-parseable; the sibling
    /// <c>HtmlRendererTests</c> deliberately assert on the string for the same reason.
    /// This extractor therefore scans the markup line-by-line.
    /// </summary>
    /// <remarks>
    /// Each scenario is rendered as a section opened by
    /// <c>&lt;section class="scenario verdict-{token}"&gt;</c> immediately followed by
    /// <c>&lt;h2&gt;Scenario: {id} &lt;span class="verdict"&gt;{TOKEN}&lt;/span&gt;…&lt;/h2&gt;</c>.
    /// For each scenario section the extractor reads the verdict from the SECTION CLASS
    /// (the machine-facing cue) AND confirms the heading's human-readable TOKEN text
    /// agrees with it — a class/label divergence inside one renderer is itself a defect.
    /// The run-summary block also uses <c>verdict-*</c> classes but is NOT a
    /// <c>scenario</c> section, so it is skipped.
    /// </remarks>
    private static SortedDictionary<string, string> ExtractHtmlVerdicts(
        string output, IEnumerable<string>? scenarioIds = null)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var candidateIds = (scenarioIds ?? ExpectedVerdicts.Keys).ToList();

        var lines = SplitLines(output);
        string? pendingClassToken = null;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();

            // A scenario section opening tag carries the verdict CSS class.  Capture the
            // token and wait for the very next scenario heading to bind it to an id.
            if (line.StartsWith("<section class=\"scenario", StringComparison.Ordinal))
            {
                var classes = ExtractClassList(line);
                pendingClassToken = VerdictTokenFromCssClass(classes);
                continue;
            }

            // The scenario heading: "<h2>Scenario: {id} <span class="verdict">{TOKEN}</span>…".
            const string headingMarker = "<h2>Scenario: ";
            if (!line.StartsWith(headingMarker, StringComparison.Ordinal))
            {
                continue;
            }

            var afterMarker = line.Substring(headingMarker.Length);
            var scenarioId = candidateIds.FirstOrDefault(id =>
                afterMarker.StartsWith(id, StringComparison.Ordinal));
            if (scenarioId is null)
            {
                continue;
            }

            Assert.True(
                pendingClassToken is not null,
                $"HTML scenario section for '{scenarioId}' carries no recognised verdict-* class.");

            // The heading's human-readable token (inside the <span class="verdict">) must
            // agree with the section's CSS-class token.
            Assert.Contains(
                ">" + pendingClassToken + "</span>",
                line,
                StringComparison.Ordinal);

            result[scenarioId] = pendingClassToken!;
            pendingClassToken = null;
        }

        return result;
    }

    /// <summary>
    /// Pulls the space-separated CSS class list out of a <c>class="…"</c> attribute on
    /// a single markup line.  Returns an empty array when no class attribute is present.
    /// </summary>
    private static string[] ExtractClassList(string line)
    {
        const string attr = "class=\"";
        var start = line.IndexOf(attr, StringComparison.Ordinal);
        if (start < 0)
        {
            return Array.Empty<string>();
        }

        start += attr.Length;
        var end = line.IndexOf('"', start);
        if (end < 0)
        {
            return Array.Empty<string>();
        }

        return line.Substring(start, end - start)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Extracts each scenario's verdict from the JUnit XML output via the authoritative
    /// <c>vouchfx.verdict</c> property on its <c>&lt;testcase&gt;</c>.
    /// </summary>
    private static SortedDictionary<string, string> ExtractJunitVerdicts(
        string output, IEnumerable<string>? scenarioIds = null)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var candidateIds = (scenarioIds ?? ExpectedVerdicts.Keys).ToHashSet(StringComparer.Ordinal);
        var doc = XDocument.Parse(output);

        foreach (var testcase in doc.Descendants("testcase"))
        {
            var name = (string?)testcase.Attribute("name");
            if (name is null || !candidateIds.Contains(name))
            {
                continue;
            }

            var property = testcase
                .Descendants("property")
                .SingleOrDefault(p => (string?)p.Attribute("name") == "vouchfx.verdict");

            Assert.True(
                property is not null,
                $"JUnit testcase '{name}' carries no vouchfx.verdict property.");

            result[name] = (string?)property!.Attribute("value")
                ?? throw new Xunit.Sdk.XunitException(
                    $"JUnit vouchfx.verdict property for '{name}' has no value attribute.");
        }

        return result;
    }

    // -------------------------------------------------------------------------
    // Small helpers.
    // -------------------------------------------------------------------------

    private static XElement Testcase(XDocument doc, string scenarioId) =>
        doc.Descendants("testcase").Single(tc => (string?)tc.Attribute("name") == scenarioId);

    private static int ParseInt(XElement element, string attribute) =>
        int.Parse((string?)element.Attribute(attribute) ?? "0", CultureInfo.InvariantCulture);

    /// <summary>
    /// Maps a scenario section's CSS classes to the verdict token they encode, or
    /// <see langword="null"/> when no <c>verdict-*</c> class is present.
    /// </summary>
    private static string? VerdictTokenFromCssClass(IEnumerable<string> classes)
    {
        foreach (var cssClass in classes)
        {
            switch (cssClass)
            {
                case "verdict-pass":
                    return "PASS";
                case "verdict-fail":
                    return "FAIL";
                case "verdict-env-error":
                    return "ENV_ERROR";
                case "verdict-inconclusive":
                    return "INCONCLUSIVE";
                default:
                    break;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads the value of a single per-verdict field (e.g. <c>pass</c>, <c>envError</c>)
    /// from a scenario's terminal summary line:
    /// <c>Scenario '{id}': {TOKEN}  (pass=1 fail=0 envError=0 inconclusive=0)</c>.
    /// </summary>
    private static int CountTerminalScenarioField(string output, string scenarioId, string field)
    {
        var prefix = string.Format(CultureInfo.InvariantCulture, "Scenario '{0}': ", scenarioId);

        foreach (var line in SplitLines(output))
        {
            if (!line.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var token = field + "=";
            var index = line.IndexOf(token, StringComparison.Ordinal);
            Assert.True(
                index >= 0,
                $"Terminal summary line for '{scenarioId}' has no '{field}=' field: {line}");

            var start = index + token.Length;
            var end = start;
            while (end < line.Length && char.IsDigit(line[end]))
            {
                end++;
            }

            return int.Parse(line.AsSpan(start, end - start), CultureInfo.InvariantCulture);
        }

        throw new Xunit.Sdk.XunitException(
            $"Terminal output has no scenario-completed summary line for '{scenarioId}'.");
    }

    private static string[] SplitLines(string text) =>
        text.Split(NewlineSeparators, StringSplitOptions.None);
}
