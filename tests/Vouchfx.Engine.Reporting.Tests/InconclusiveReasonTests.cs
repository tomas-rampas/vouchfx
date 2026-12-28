// Vouchfx.Engine.Reporting.Tests — the three renderers say why a step is Inconclusive, in
// fixed sentences for the reason codes the engine writes, and print no other observation.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Abstractions.Events;
using Xunit;

namespace Vouchfx.Engine.Reporting.Tests;

public sealed class InconclusiveReasonTests
{
    private const string StepId = "the-step";
    private const string Marker = "MARKER-7f3a";
    private const string InconclusiveSummary =
        "Scenario 'flow' INCONCLUSIVE (pass=0 fail=0 envError=0 inconclusive=1)";

    [Fact]
    public void Terminal_StepTimeout_ShowsReasonLine()
    {
        var lines = RenderTerminal(InconclusiveStream("""{"reason":"step-timeout","timeoutMs":5000}"""))
            .Split(Environment.NewLine);

        var verdictLine = Array.IndexOf(lines, "  step 'the-step': INCONCLUSIVE (7 ms)");
        Assert.True(verdictLine >= 0, "the verdict line is missing");
        Assert.Equal(
            "    reason: the step did not finish within its 5000 ms timeout [step-timeout]",
            lines[verdictLine + 1]);
    }

    [Fact]
    public void Html_StepTimeout_ShowsReasonLine()
    {
        var html = RenderHtml(InconclusiveStream("""{"reason":"step-timeout","timeoutMs":5000}"""));

        Assert.Contains(
            "<strong>reason:</strong> the step did not finish within its 5000 ms timeout [step-timeout]",
            StepBlock(html, StepId),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Junit_StepTimeout_ShowsReasonInSkippedMessage()
    {
        var skipped = Skipped(RenderJunit(InconclusiveStream("""{"reason":"step-timeout","timeoutMs":5000}""")));

        const string Expected = InconclusiveSummary
            + "; step 'the-step': the step did not finish within its 5000 ms timeout [step-timeout]";
        Assert.Equal(Expected, (string?)skipped.Attribute("message"));
        Assert.Equal(Expected, skipped.Value);
    }

    [Fact]
    public void TerminalAndHtml_ShowTheReasonBeforeTheProvenanceSection()
    {
        var step = Step(StepId, Verdict.Inconclusive, """{"reason":"step-timeout","timeoutMs":5000}""") with
        {
            Captured = new[] { new CapturedVar("id", "$.id", Matched: false) },
        };
        var stream = Scenario(Verdict.Inconclusive, new VerdictCounts { Inconclusive = 1 }, step);

        foreach (var output in new[] { RenderTerminal(stream), RenderHtml(stream) })
        {
            var reason = output.IndexOf("reason:", StringComparison.Ordinal);
            Assert.True(reason >= 0, "the reason is missing");
            Assert.True(
                reason < output.IndexOf("provenance:", StringComparison.Ordinal),
                "the reason must come before the provenance section");
        }
    }

    [Fact]
    public void AllRenderers_UnmetCapture_NameTheCapturingStep()
    {
        AssertReasonEverywhere(
            """{"captureUnmet":"MARKER-7f3a","reason":"upstream-capture-unmet","originStepId":"create-user"}""",
            "depends on a value that step 'create-user' did not capture [upstream-capture-unmet]");
    }

    [Theory]
    [InlineData("retry-timeout", "the retry window ended before the step passed (attempts: 6) [retry-timeout]")]
    [InlineData("retry-exhausted", "the retry limit was reached before the step passed (attempts: 6) [retry-exhausted]")]
    public void AllRenderers_RetryTimeout_ShowsReason(string code, string expected)
    {
        AssertReasonEverywhere("{\"reason\":\"" + code + "\",\"attempts\":6}", expected);
    }

    [Theory]
    [InlineData("""{"reason":"MARKER-7f3a","timeoutMs":5000,"extra":"MARKER-7f3a"}""")]
    [InlineData("""{"reason":"STEP-TIMEOUT","detail":"MARKER-7f3a"}""")]
    [InlineData("""{"reason":"step-timeout ","detail":"MARKER-7f3a"}""")]
    [InlineData("""{"placeholderUnmet":"MARKER-7f3a"}""")]
    [InlineData("""{"reason":{"step-timeout":"MARKER-7f3a"}}""")]
    [InlineData("""{"reason":["step-timeout","MARKER-7f3a"]}""")]
    [InlineData("""{"reason":null,"detail":"MARKER-7f3a"}""")]
    [InlineData("\"MARKER-7f3a step-timeout\"")]
    [InlineData("""["step-timeout","MARKER-7f3a"]""")]
    [InlineData("null")]
    public void AllRenderers_UnknownObservation_IsNotPrinted(string observation)
    {
        var stream = InconclusiveStream(observation);
        var terminal = RenderTerminal(stream);
        var html = RenderHtml(stream);
        var junit = RenderJunit(stream);

        Assert.DoesNotContain("reason:", terminal, StringComparison.Ordinal);
        Assert.DoesNotContain("reason:", html, StringComparison.Ordinal);
        Assert.Equal(InconclusiveSummary, (string?)Skipped(junit).Attribute("message"));
        AssertNoMarker(terminal, html, junit);
    }

    // The known-code half of the rule above: only the one field the code names is read, and a
    // field of the wrong type gives the fallback wording.
    [Theory]
    [InlineData(
        """{"reason":"step-timeout","timeoutMs":5000,"supersededVerdict":"MARKER-7f3a","x":"MARKER-7f3a"}""",
        "the step did not finish within its 5000 ms timeout [step-timeout]")]
    [InlineData(
        """{"reason":"step-timeout","timeoutMs":"MARKER-7f3a"}""",
        "the step did not finish within its timeout [step-timeout]")]
    [InlineData(
        """{"reason":"step-timeout","timeoutMs":12.5}""",
        "the step did not finish within its timeout [step-timeout]")]
    [InlineData(
        """{"reason":"step-timeout"}""",
        "the step did not finish within its timeout [step-timeout]")]
    [InlineData(
        """{"reason":"retry-timeout","attempts":{"n":"MARKER-7f3a"}}""",
        "the retry window ended before the step passed [retry-timeout]")]
    [InlineData(
        """{"reason":"retry-exhausted","attempts":["MARKER-7f3a"]}""",
        "the retry limit was reached before the step passed [retry-exhausted]")]
    [InlineData(
        """{"reason":"upstream-capture-unmet","originStepId":["MARKER-7f3a"]}""",
        "depends on a value that an earlier step did not capture [upstream-capture-unmet]")]
    [InlineData(
        """{"reason":"upstream-capture-unmet","originStepId":""}""",
        "depends on a value that an earlier step did not capture [upstream-capture-unmet]")]
    [InlineData(
        """{"reason":"upstream-step-failed","failedStepId":{"id":"MARKER-7f3a"}}""",
        "not run because an earlier step failed [upstream-step-failed]")]
    [InlineData(
        """{"reason":"upstream-step-failed"}""",
        "not run because an earlier step failed [upstream-step-failed]")]
    public void AllRenderers_KnownCode_PrintsOnlyTheFieldItNames(string observation, string expected)
    {
        AssertReasonEverywhere(observation, expected);
    }

    [Theory]
    [InlineData(Verdict.Pass)]
    [InlineData(Verdict.Fail)]
    [InlineData(Verdict.EnvironmentError)]
    public void AllRenderers_KnownCodeOnAnotherVerdict_IsNotPrinted(Verdict verdict)
    {
        // The scenario is Inconclusive so that the JUnit report has a <skipped> message to check.
        var stream = Scenario(
            Verdict.Inconclusive,
            new VerdictCounts { Inconclusive = 1 },
            Step(StepId, verdict, """{"reason":"step-timeout","timeoutMs":5000}"""));

        Assert.DoesNotContain("reason:", RenderTerminal(stream), StringComparison.Ordinal);
        Assert.DoesNotContain("reason:", RenderHtml(stream), StringComparison.Ordinal);
        Assert.Equal(InconclusiveSummary, (string?)Skipped(RenderJunit(stream)).Attribute("message"));
    }

    [Fact]
    public void TerminalAndHtml_UpstreamStepFailed_NameTheFailedStep()
    {
        var stream = Scenario(
            Verdict.Fail,
            new VerdictCounts { Fail = 1, Inconclusive = 1 },
            Step("create-order", Verdict.Fail, """{"status":500}"""),
            Step(StepId, Verdict.Inconclusive, """{"reason":"upstream-step-failed","failedStepId":"create-order"}"""));
        const string Reason = "not run because step 'create-order' failed [upstream-step-failed]";

        Assert.Contains("    reason: " + Reason + Environment.NewLine, RenderTerminal(stream), StringComparison.Ordinal);
        var html = RenderHtml(stream);
        Assert.Contains(HtmlQuotes(Reason), StepBlock(html, StepId), StringComparison.Ordinal);
        Assert.DoesNotContain("reason:", StepBlock(html, "create-order"), StringComparison.Ordinal);

        // JUnit writes this scenario as <failure>, whose text carries no step reason.
        var failure = Assert.Single(XDocument.Parse(RenderJunit(stream)).Descendants("failure"));
        const string Summary = "Scenario 'flow' FAIL (pass=0 fail=1 envError=0 inconclusive=1)";
        Assert.Equal(Summary, (string?)failure.Attribute("message"));
        Assert.Equal(Summary, failure.Value);
    }

    [Fact]
    public void Terminal_StepIdWithControlCharacters_StaysOnTheReasonLine()
    {
        var output = RenderTerminal(InconclusiveStream(
            """{"reason":"upstream-step-failed","failedStepId":"a\nb\tc\r\u001b[31md"}"""));

        Assert.Contains(
            "    reason: not run because step 'a b cd' failed [upstream-step-failed]" + Environment.NewLine,
            output,
            StringComparison.Ordinal);
    }

    [Fact]
    public void HtmlAndJunit_StepIdWithMarkup_IsEscaped()
    {
        var stream = InconclusiveStream(
            """{"reason":"upstream-step-failed","failedStepId":"<b>&\u001b"}""");

        var html = RenderHtml(stream);
        Assert.Contains("&lt;b&gt;&amp;&#39; failed", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", html, StringComparison.Ordinal);
        Assert.EndsWith(
            "not run because step '<b>&' failed [upstream-step-failed]",
            (string?)Skipped(RenderJunit(stream)).Attribute("message"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void HtmlAndJunit_LaterLineForTheSameStep_ReplacesTheReason()
    {
        const string Timeout = """{"reason":"step-timeout","timeoutMs":5000}""";

        // "second" loses its reason; "first" gets a new one and keeps its place.
        var stream = Scenario(
            Verdict.Inconclusive,
            new VerdictCounts { Inconclusive = 1 },
            Step("first", Verdict.Inconclusive, Timeout),
            Step("second", Verdict.Inconclusive, Timeout),
            Step("third", Verdict.Inconclusive, Timeout),
            Step("second", Verdict.Inconclusive, """{"matched":0}"""),
            Step("first", Verdict.Inconclusive, """{"reason":"retry-timeout","attempts":2}"""));

        var html = RenderHtml(stream);
        Assert.Contains("[retry-timeout]", StepBlock(html, "first"), StringComparison.Ordinal);
        Assert.DoesNotContain("[step-timeout]", StepBlock(html, "first"), StringComparison.Ordinal);
        Assert.DoesNotContain("reason:", StepBlock(html, "second"), StringComparison.Ordinal);

        Assert.Equal(
            InconclusiveSummary
                + "; step 'first': the retry window ended before the step passed (attempts: 2) [retry-timeout]"
                + "; step 'third': the step did not finish within its 5000 ms timeout [step-timeout]",
            (string?)Skipped(RenderJunit(stream)).Attribute("message"));
    }

    [Fact]
    public void Junit_AttachesAReasonToTheScenarioOfItsRun()
    {
        var first = InconclusiveStream("""{"reason":"step-timeout","timeoutMs":1}""", "run-1");
        var second = InconclusiveStream("""{"reason":"step-timeout","timeoutMs":2}""", "run-2");

        // Interleaved, as parallel scenarios are in the live event stream; the last line belongs
        // to a run with no scenario.
        var orphan = Step("orphan", Verdict.Inconclusive, """{"reason":"step-timeout","timeoutMs":3}""", "run-3");
        var stream = first.Zip(second)
            .SelectMany(pair => new[] { pair.First, pair.Second })
            .Append(EventStreamJson.ToLine(orphan))
            .ToArray();

        var messages = XDocument.Parse(RenderJunit(stream))
            .Descendants("skipped")
            .Select(e => (string?)e.Attribute("message"))
            .ToArray();
        Assert.Equal(2, messages.Length);
        Assert.EndsWith("within its 1 ms timeout [step-timeout]", messages[0], StringComparison.Ordinal);
        Assert.EndsWith("within its 2 ms timeout [step-timeout]", messages[1], StringComparison.Ordinal);
    }

    [Fact]
    public void AllRenderers_CountALineWhoseReasonCannotBeRead()
    {
        // A lone surrogate parses but cannot be read as a string.
        var stream = InconclusiveStream("""{"reason":"step-timeout","timeoutMs":5000}""");
        stream[1] = stream[1].Replace("\"step-timeout\"", "\"\\uD800\"", StringComparison.Ordinal);
        Assert.Contains("\\uD800", stream[1], StringComparison.Ordinal);

        Assert.Contains("1 event-stream line could not be read", RenderTerminal(stream), StringComparison.Ordinal);
        Assert.Contains("1 event-stream line could not be read", RenderHtml(stream), StringComparison.Ordinal);
        var junit = RenderJunit(stream);
        Assert.Contains("name=\"vouchfx.skippedEventLines\" value=\"1\"", junit, StringComparison.Ordinal);
        Assert.Equal(InconclusiveSummary, (string?)Skipped(junit).Attribute("message"));
    }

    [Fact]
    public void Junit_UnreadableLaterLine_ClearsTheReason()
    {
        const string Timeout = """{"reason":"step-timeout","timeoutMs":5000}""";
        var stream = Scenario(
            Verdict.Inconclusive,
            new VerdictCounts { Inconclusive = 1 },
            Step(StepId, Verdict.Inconclusive, Timeout),
            Step(StepId, Verdict.Inconclusive, Timeout));
        stream[2] = stream[2].Replace("\"step-timeout\"", "\"\\uD800\"", StringComparison.Ordinal);
        Assert.Contains("\\uD800", stream[2], StringComparison.Ordinal);

        var junit = RenderJunit(stream);
        Assert.Contains("name=\"vouchfx.skippedEventLines\" value=\"1\"", junit, StringComparison.Ordinal);
        Assert.Equal(InconclusiveSummary, (string?)Skipped(junit).Attribute("message"));
    }

    [Fact]
    public void Junit_EnvironmentErrorScenario_CarriesNoStepReason()
    {
        var stream = Scenario(
            Verdict.EnvironmentError,
            new VerdictCounts { EnvError = 1, Inconclusive = 1 },
            Step(StepId, Verdict.Inconclusive, """{"reason":"step-timeout","timeoutMs":5000}"""));

        var error = Assert.Single(XDocument.Parse(RenderJunit(stream)).Descendants("error"));
        const string Summary = "Scenario 'flow' ENV_ERROR (pass=0 fail=0 envError=1 inconclusive=1)";
        Assert.Equal(Summary, (string?)error.Attribute("message"));
        Assert.Equal(Summary, error.Value);
    }

    private static void AssertReasonEverywhere(string observation, string expected)
    {
        var stream = InconclusiveStream(observation);
        var terminal = RenderTerminal(stream);
        var html = RenderHtml(stream);
        var junit = RenderJunit(stream);

        Assert.Contains("    reason: " + expected + Environment.NewLine, terminal, StringComparison.Ordinal);
        Assert.Contains(
            "<strong>reason:</strong> " + HtmlQuotes(expected) + "<",
            StepBlock(html, StepId),
            StringComparison.Ordinal);
        Assert.Equal(
            InconclusiveSummary + "; step 'the-step': " + expected,
            (string?)Skipped(junit).Attribute("message"));
        AssertNoMarker(terminal, html, junit);
    }

    private static void AssertNoMarker(params string[] outputs)
    {
        foreach (var output in outputs)
        {
            Assert.DoesNotContain(Marker, output, StringComparison.Ordinal);
        }
    }

    private static string HtmlQuotes(string text) => text.Replace("'", "&#39;", StringComparison.Ordinal);

    /// <summary>The markup of one step, up to the next step or the end of its scenario.</summary>
    private static string StepBlock(string html, string stepId) =>
        html.Split("<div class=\"step ")
            .Skip(1)
            .Single(part => part.Contains("<span class=\"mono\">" + stepId + "</span>", StringComparison.Ordinal))
            .Split("</section>")[0];

    private static XElement Skipped(string junit) => XDocument.Parse(junit).Descendants("skipped").Single();

    private static string[] InconclusiveStream(string observation, string runId = "run-1") =>
        Scenario(
            Verdict.Inconclusive,
            new VerdictCounts { Inconclusive = 1 },
            Step(StepId, Verdict.Inconclusive, observation, runId));

    private static string[] Scenario(Verdict verdict, VerdictCounts counts, params StepCompletedEvent[] steps)
    {
        var runId = steps[0].RunId;
        return steps
            .Select(EventStreamJson.ToLine)
            .Prepend(EventStreamJson.ToLine(new ScenarioStartedEvent { RunId = runId, ScenarioId = "flow" }))
            .Append(EventStreamJson.ToLine(new ScenarioCompletedEvent
            {
                RunId = runId,
                ScenarioId = "flow",
                Verdict = verdict,
                Counts = counts,
            }))
            .ToArray();
    }

    private static StepCompletedEvent Step(
        string stepId,
        Verdict verdict,
        string observation,
        string runId = "run-1") => new()
        {
            RunId = runId,
            StepId = stepId,
            Verdict = verdict,
            DurationMs = 7,
            Observation = JsonSerializer.Deserialize<JsonElement>(observation),
        };

    private static string RenderTerminal(string[] stream)
    {
        using var writer = new StringWriter();
        TerminalRenderer.Render(stream, writer);
        return writer.ToString();
    }

    private static string RenderHtml(string[] stream)
    {
        using var writer = new StringWriter();
        HtmlRenderer.Render(stream, writer);
        return writer.ToString();
    }

    private static string RenderJunit(string[] stream)
    {
        using var writer = new StringWriter();
        JunitXmlRenderer.Render(stream, writer);
        return writer.ToString();
    }
}
