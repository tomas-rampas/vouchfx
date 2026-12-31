// Self-contained HTML report renderer for the vouchfx structured JSON Lines event
// stream (§14, S09-G-01).
//
// Design — a sibling of TerminalRenderer, deliberately mirroring it:
//   • Same SIGNATURE: a static Render(IEnumerable<string> jsonLines, TextWriter
//     output, Func<string,JsonElement,string?>? diffLookup) plus a two-argument
//     convenience overload.  It is driven by the SAME buffered JSON Lines event
//     stream the terminal renderer consumes — "render the one stream differently,
//     never a per-audience pipeline" (§14).  This class adds no field to the event
//     contract and does not touch the runners or the CLI.
//   • Same TOLERANCE: blank / whitespace-only lines are skipped, malformed JSON is
//     caught per-line, unknown event types and unknown fields are ignored (they
//     ride in EventEnvelope.Extra and are never surfaced) — the §14
//     forward-compatibility guarantee.
//   • Same (runId, stepId) → kind cache, populated from step-started events, so an
//     aggregated multi-run stream does not cross-resolve a shared step id when a
//     diff is looked up.
//
// Differences from the terminal renderer (what the HTML report adds):
//   • Emits ONE self-contained HTML document: <!DOCTYPE html> + an inline <style>.
//     There are NO external fetches — no CDN links, no remote fonts/css/js — so the
//     report is a single portable artefact.
//   • Renders the reproducibility-envelope event (which the terminal renderer
//     ignores) as a panel of secret REFERENCE digests + fixture digests.
//   • Shows all four §12.1 verdicts DISTINCTLY with a non-colour cue (a per-verdict
//     CSS class AND a text token), satisfying WCAG AA.
//
// SECRET SAFETY (the load-bearing invariant, §17) — identical discipline to the
// terminal renderer, ported verbatim:
//   • A secret-derived substitution renders as "${secret:<ref>} (redacted)" — the
//     reference label only, never a value.  The value is never in the stream to
//     begin with; the marker makes the secret-derived provenance visible WITHOUT it.
//   • An observation is summarised by SHAPE / value-KIND only (<string>/<number>/
//     <bool> for a scalar, {keys} for an object, [n item(s)] for an array) — never
//     its literal value.  There are two exceptions: a FAIL step's provider diff, which
//     can show observed values, and the reason of an Inconclusive step: for the reason
//     codes the engine writes, InconclusiveReason gives a fixed sentence that holds the
//     code and at most one step id or integer.
//   • EVERY dynamic string emitted (step ids, scenario names, observations,
//     references, diffs, hashes) is HTML-escaped via HtmlEscape — both to neutralise
//     HTML/script injection and so that no value can sneak through the markup.

using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using Vouchfx.Engine.Abstractions.Events;

namespace Vouchfx.Engine.Reporting;

/// <summary>
/// Consumes the schema-versioned JSON Lines event stream and writes a single,
/// self-contained HTML report to a <see cref="TextWriter"/> (S09-G-01).
/// </summary>
/// <remarks>
/// <para>
/// The renderer is a sibling of <see cref="TerminalRenderer"/>: it consumes the same
/// buffered event stream and is equally tolerant of blank lines, malformed JSON,
/// unknown event types, and unknown fields (§14 forward-compatibility).  It differs
/// only in its output medium — one self-contained HTML document with an inline
/// stylesheet and <strong>no external fetches</strong> — and in that it renders the
/// <c>reproducibility-envelope</c> event (which the terminal renderer ignores).
/// </para>
/// <para>
/// <strong>Secret-safety (§17).</strong>  The report contains no resolved secret
/// value: secret-derived substitutions render the reference label plus a
/// <c>(redacted)</c> marker, observations are summarised by shape / value-kind only
/// (apart from a failed step's provider diff and the fixed sentence for a known reason of
/// an Inconclusive step), and every dynamic string is HTML-escaped.  This is the same
/// discipline the terminal renderer applies, ported here verbatim.
/// </para>
/// </remarks>
public sealed class HtmlRenderer
{
    /// <summary>
    /// Renders the supplied JSON Lines event stream to <paramref name="output"/> as a
    /// self-contained HTML document.
    /// </summary>
    /// <param name="jsonLines">
    /// The sequence of JSON Lines strings to render.  Blank and whitespace-only lines
    /// are skipped silently.  A line that cannot be read — malformed JSON, a line
    /// <c>EventStreamJson.FromLine</c> refuses, or a value on it this renderer reads
    /// that cannot be decoded (e.g. a lone-surrogate escape) — is COUNTED (issue #588),
    /// and the count is surfaced as a run-summary paragraph when it is above zero;
    /// whatever the line contributed before the failing read stays in the report.  The
    /// sequence is enumerated once.
    /// </param>
    /// <param name="output">
    /// The <see cref="TextWriter"/> that receives the rendered HTML.  Typical call
    /// sites pass a file writer (production) or a
    /// <see cref="System.IO.StringWriter"/> (tests).
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="jsonLines"/> or <paramref name="output"/> is
    /// <see langword="null"/>.
    /// </exception>
    public static void Render(IEnumerable<string> jsonLines, TextWriter output)
        => Render(jsonLines, output, diffLookup: null);

    /// <summary>
    /// Renders the supplied JSON Lines event stream to <paramref name="output"/> as a
    /// self-contained HTML document, optionally drawing a provider-specific
    /// expected-vs-observed diff under each failed step.
    /// </summary>
    /// <param name="jsonLines">
    /// The sequence of JSON Lines strings to render.  Blank and whitespace-only lines
    /// are skipped silently.  A line that cannot be read — malformed JSON, a line
    /// <c>EventStreamJson.FromLine</c> refuses, or a value on it this renderer reads
    /// that cannot be decoded (e.g. a lone-surrogate escape), including one
    /// <paramref name="diffLookup"/> reads — is COUNTED (issue #588), and the count is
    /// surfaced as a run-summary paragraph when it is above zero; whatever the line
    /// contributed before the failing read stays in the report.  The sequence is
    /// enumerated once.
    /// </param>
    /// <param name="output">
    /// The <see cref="TextWriter"/> that receives the rendered HTML.
    /// </param>
    /// <param name="diffLookup">
    /// An optional delegate that, given a step <c>kind</c> (e.g.
    /// <c>"db-assert.postgres"</c>) and the step's structured observation, returns the
    /// rendered diff text for that observation, or <see langword="null"/> when no diff
    /// is applicable.  Invoked only for a <c>step-completed</c> event whose verdict is
    /// <c>FAIL</c> and which carries an <c>observation</c>, while that line is read, with
    /// the step kind recorded by the <c>step-started</c> lines already read for the same
    /// run and step (none recorded yet, no call).  An <see cref="InvalidOperationException"/>
    /// or <see cref="JsonException"/> it throws counts the line as unreadable, like the
    /// terminal renderer.  Any other exception it throws propagates out of this method
    /// before anything is written to <paramref name="output"/>, because the diff is
    /// computed while the stream is read, before the document is written.  The delegate is
    /// a plain <see cref="Func{T1, T2, TResult}"/> over <see cref="JsonElement"/> so this
    /// assembly stays decoupled from <c>Vouchfx.Sdk</c> and the <c>IStepDiffRenderer</c>
    /// type.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="jsonLines"/> or <paramref name="output"/> is
    /// <see langword="null"/>.
    /// </exception>
    public static void Render(
        IEnumerable<string> jsonLines,
        TextWriter output,
        Func<string, JsonElement, string?>? diffLookup)
    {
        ArgumentNullException.ThrowIfNull(jsonLines);
        ArgumentNullException.ThrowIfNull(output);

        // Materialise the stream into an in-memory model so the HTML can be laid out
        // top-down (head → body → per-scenario sections → run summary).  EVERY read of
        // the event stream happens here, inside BuildModel's per-line guard, including
        // the provenance and reproducibility entries and the provider diff (issue #588):
        // WriteDocument reads only the typed model, so a value that cannot be read is
        // counted with its line rather than rendered as a default.
        var model = BuildModel(jsonLines, diffLookup);

        WriteDocument(output, model);
    }

    // -------------------------------------------------------------------------
    // Model construction — fold the stream into scenarios → steps.
    // -------------------------------------------------------------------------

    private static ReportModel BuildModel(
        IEnumerable<string> jsonLines,
        Func<string, JsonElement, string?>? diffLookup)
    {
        var model = new ReportModel();

        // (runId, stepId) → kind map, populated from step-started events as the stream
        // is read, so a step-completed line resolves the kind recorded BEFORE it, as in
        // the terminal renderer.  Keying by (runId, stepId) — not stepId alone —
        // disambiguates an aggregated multi-run stream where two runs reuse the same step
        // id, so a later run's step-started cannot overwrite an earlier run's kind and
        // make its step-completed resolve the wrong diff.
        var stepKinds = new Dictionary<(string RunId, string StepId), string>();

        foreach (var line in jsonLines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            // The parse AND the per-line field extraction share one try/catch so a single
            // unreadable line is skipped without aborting the whole render.  A lone /
            // unpaired UTF-16 surrogate in a string VALUE (e.g. the JSON escape "\uD800"
            // with no low-surrogate partner) PARSES fine — JsonDocument.Parse succeeds and
            // the value lands in Extra as a JsonElement of kind String — but throws
            // InvalidOperationException ("Cannot read incomplete UTF-16…") LATER, when
            // GetString() reads it during model-building.  That read happens here, in the
            // switch, so the guard must span the extraction too; catching only JsonException
            // (which fires at parse time) would let the InvalidOperationException escape and
            // abort the entire report.  Both are tolerated per-line per §14 — the offending
            // line is skipped and the rest of the stream still renders.
            try
            {
                var envelope = EventStreamJson.FromLine(line);

                switch (envelope.Type)
                {
                    case EventTypes.SecurityConfirmation:
                        model.SecurityConfirmations.Add(EventStreamJson.FromLine<SecurityConfirmationEvent>(line));
                        break;
                    case EventTypes.ScenarioStarted:
                        {
                            var scenarioId = GetStr(envelope, "scenarioId") ?? "(unknown)";
                            var startedScenario = model.GetOrAddScenario(envelope.RunId, scenarioId);

                            // First scenario-started for this (runId, scenarioId) wins — a later
                            // duplicate must never overwrite the timestamp an earlier one already
                            // recorded. A default (unset) Timestamp counts as absent (the same rule
                            // applied to the scenario-completed side below) because EventEnvelope.Timestamp
                            // is NOT `required`: a hand-written or truncated line carrying no `ts` field
                            // deserialises to default(DateTimeOffset) — the same fact EventHistoryReader
                            // relies on, in its own equivalent check, to treat a missing `ts` as
                            // unrecognisable rather than a legitimate epoch instant.
                            if (startedScenario.StartedAt is null && envelope.Timestamp != default)
                            {
                                startedScenario.StartedAt = envelope.Timestamp;
                            }

                            break;
                        }

                    case EventTypes.StepStarted:
                        {
                            var startedRunId = envelope.RunId;
                            var startedStepId = GetStr(envelope, "stepId");
                            var startedKind = GetStr(envelope, "kind");
                            if (!string.IsNullOrEmpty(startedRunId)
                                && startedStepId is not null
                                && startedKind is not null)
                            {
                                stepKinds[(startedRunId, startedStepId)] = startedKind;
                            }

                            break;
                        }

                    case EventTypes.StepAttempt:
                        {
                            var stepId = GetStr(envelope, "stepId");
                            if (stepId is null)
                            {
                                break;
                            }

                            var step = model.GetOrAddStep(envelope.RunId, stepId);

                            // Display-only, InvariantCulture — but a negative tMs (a hostile or
                            // malformed stream) is never a truthful value, so clamp at zero at the
                            // point of read, mirroring the scenario-level clamp below (issue #569).
                            var attemptTMs = GetLong(envelope, "tMs");
                            step.Attempts.Add(new AttemptRow(
                                Attempt: GetInt(envelope, "attempt"),
                                TMs: attemptTMs.HasValue ? Math.Max(0L, attemptTMs.Value) : null,
                                Outcome: GetStr(envelope, "outcome"),
                                ObservationSummary: SummariseObservation(envelope)));
                            break;
                        }

                    case EventTypes.StepCompleted:
                        {
                            var stepId = GetStr(envelope, "stepId");
                            if (stepId is null)
                            {
                                break;
                            }

                            var step = model.GetOrAddStep(envelope.RunId, stepId);
                            step.Verdict = GetStr(envelope, "verdict");

                            // Display-only, InvariantCulture — but a negative durationMs (a hostile
                            // or malformed stream) is never a truthful value, so clamp at zero at the
                            // point of read, mirroring the scenario-level clamp below (issue #569).
                            var stepDurationMs = GetLong(envelope, "durationMs");
                            step.DurationMs = stepDurationMs.HasValue ? Math.Max(0L, stepDurationMs.Value) : null;

                            // A later step-completed line for the same step replaces what an
                            // earlier one recorded (last line wins), so clear it first.
                            step.Reason = null;
                            step.Diff = null;
                            step.HasProvenance = false;
                            step.Captures.Clear();
                            step.Substitutions.Clear();

                            // Same order as TerminalRenderer's step-completed case: the reason,
                            // the diff, then the provenance thread.  A read that throws part-way
                            // leaves what was read before it in the model, the same prefix the
                            // terminal renderer prints before its own per-line catch fires.
                            step.Reason = InconclusiveReason.Describe(step.Verdict, envelope);
                            step.Diff = ComputeStepDiff(envelope, stepId, step.Verdict, stepKinds, diffLookup);
                            ReadProvenance(envelope, step);
                            break;
                        }

                    case EventTypes.ScenarioCompleted:
                        {
                            var scenarioId = GetStr(envelope, "scenarioId") ?? "(unknown)";
                            var scenario = model.GetOrAddScenario(envelope.RunId, scenarioId);
                            scenario.Verdict = GetStr(envelope, "verdict");

                            // WHY: the frozen v1 wire contract never gave ScenarioCompletedEvent a
                            // durationMs field — only StepCompletedEvent carries one (docs/01 §14
                            // golden: event-stream-wire-contract.v1.txt). The tolerant wire read is
                            // tried FIRST and wins whenever present — clamped at 0 (Math.Max) because
                            // a hostile or malformed stream can carry a negative durationMs, which
                            // must never render as a negative duration suffix — so an additive future
                            // field is honoured without touching this renderer. Otherwise the
                            // duration is DERIVED from the wall-clock gap between this event's
                            // timestamp and its scenario-started sibling — a contract-neutral
                            // fallback that adds no field to the frozen contract. Issue #566: the
                            // engine now stamps scenario-started at the scenario's REAL start and
                            // scenario-completed after the reproducibility envelope is built
                            // (ScenarioRunner.RunScenarioCoreAsync), so this is the scenario's wall
                            // clock including the engine's in-scenario staging (variables, secret
                            // scope, security configuration) and script compilation BEFORE the step
                            // runs, plus its post-step bookkeeping AFTER. Topology startup and any
                            // host-resource listener (webhook/OTLP) start EARLIER in the call chain,
                            // before scenarioStartedAt is captured, and so fall OUTSIDE this interval.
                            // It cannot fall below the sum of that scenario's step durations, barring
                            // a wall-clock adjustment mid-scenario (both timestamps are adjustable
                            // UtcNow reads, not a monotonic clock).
                            var wireDurationMs = GetLong(envelope, "durationMs");
                            scenario.DurationMs = wireDurationMs.HasValue
                                ? Math.Max(0L, wireDurationMs.Value)
                                : DeriveScenarioDurationMs(scenario.StartedAt, envelope.Timestamp);
                            scenario.Counts = ReadCounts(envelope);

                            // #372 (issue #588): read LAST, deliberately
                            // AFTER DurationMs/Counts above. Read tolerantly (§14): absent on an
                            // ordinary pass and on any stream an older engine wrote, in which case
                            // nothing is rendered. Since GetStr no longer catches its own read
                            // failure, an unreadable `message` (e.g. a lone surrogate)
                            // throws and aborts this case — reading it LAST means only the optional
                            // message itself is lost; the verdict, duration and counts already
                            // committed above survive, and the line is still counted as skipped by
                            // BuildModel's per-line catch. Reading it FIRST (the pre-#588 order)
                            // would abort before Counts was ever stored, silently undercounting the
                            // run-summary tally for a scenario whose ONLY defect is an unreadable
                            // message.
                            scenario.Message = GetStr(envelope, "message");
                            break;
                        }

                    case EventTypes.EnvironmentError:
                        {
                            model.EnvironmentErrors.Add(new EnvironmentErrorRow(
                                ResourceName: GetStr(envelope, "resourceName") ?? "(unknown)",
                                ErrorKind: GetStr(envelope, "errorKind") ?? "(unknown)",
                                RegistryHost: GetStr(envelope, "registryHost"),
                                Detail: GetStr(envelope, "detail")));
                            break;
                        }

                    case EventTypes.ReproducibilityEnvelope:
                        {
                            // The two header fields first: if either cannot be read, nothing
                            // is added.  Then the row, then each entry as it is read, so an
                            // unreadable entry leaves the entries before it in place.
                            var envelopeScenarioId = GetStr(envelope, "scenarioId") ?? "(unknown)";
                            var envSchemaVersion = GetStr(envelope, "envSchemaVersion");
                            var envelopeRow = new EnvelopeRow(envelopeScenarioId, envSchemaVersion);
                            model.Envelopes.Add(envelopeRow);
                            ReadEnvelopeEntries(envelope, envelopeRow);
                            break;
                        }

                    // Unknown / unrendered event types (suite-started, suite-completed, and
                    // any type a future engine release introduces) are silently ignored —
                    // the core §14 forward-compatibility guarantee.
                    default:
                        break;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Malformed JSON (JsonException at parse) OR an unreadable string value such
                // as a lone surrogate (InvalidOperationException at GetString) — skip this
                // line and continue, exactly like the terminal renderer (§14 tolerance).
                // This ALSO tolerates a line whose EventStreamJson.FromLine itself throws
                // InvalidOperationException — the line was the JSON literal null, or a null
                // runId/type (#571) — which is skipped here just like malformed JSON.
                // Issue #588: this IS the tolerance catch the skip count measures.  Every
                // read this renderer makes of the event stream runs inside THIS try: the
                // GetStr reads in the switch, and — through ComputeStepDiff, ReadProvenance
                // and ReadEnvelopeEntries — the diff lookup and every GetStrFromObject /
                // GetBoolFromObject read.  None of those accessors catches, so a value that
                // cannot be decoded (e.g. a lone surrogate, in a value or in a property name
                // TryGetProperty scans) propagates here and is counted, as in the terminal
                // and JUnit renderers.  WriteDocument reads only the typed model, so nothing
                // after this loop can fail on the stream's content.
                model.SkippedEventLines++;
                continue;
            }
        }

        return model;
    }

    /// <summary>
    /// Returns the provider-specific expected-vs-observed diff for a <c>step-completed</c>
    /// line, or <see langword="null"/> when none applies: no <paramref name="diffLookup"/>,
    /// a verdict other than <c>FAIL</c>, no <c>observation</c>, or no step kind recorded
    /// yet for the line's run and step.  The diff is computed while the stream is read —
    /// the stream carries only the structured observation, never rendered text (§14).
    /// </summary>
    /// <remarks>
    /// Called only from <see cref="BuildModel"/>'s per-line try, so an
    /// <see cref="InvalidOperationException"/> or <see cref="JsonException"/> from the
    /// lookup (e.g. its <c>GetString()</c> on an observation value carrying a lone
    /// surrogate) counts the line there instead of being caught here.
    /// </remarks>
    private static string? ComputeStepDiff(
        EventEnvelope envelope,
        string stepId,
        string? verdict,
        // Concrete Dictionary, not IReadOnlyDictionary: this private helper has a single
        // call site that already holds the concrete map (CA1859).
        Dictionary<(string RunId, string StepId), string> stepKinds,
        Func<string, JsonElement, string?>? diffLookup)
    {
        if (diffLookup is null
            || !string.Equals(verdict, "FAIL", StringComparison.Ordinal))
        {
            return null;
        }

        if (envelope.Extra is null
            || !envelope.Extra.TryGetValue("observation", out var observation)
            || observation.ValueKind == JsonValueKind.Null
            || observation.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }

        var runId = envelope.RunId;
        if (string.IsNullOrEmpty(runId)
            || !stepKinds.TryGetValue((runId, stepId), out var kind))
        {
            return null;
        }

        return diffLookup(kind, observation);
    }

    /// <summary>
    /// Reads a <c>step-completed</c> line's <c>captured</c> and <c>substitutions</c>
    /// arrays into <paramref name="step"/>'s typed provenance rows.  Non-object entries
    /// are skipped; an absent or wrong-kind field takes the default the terminal renderer
    /// prints for it.  Each row is appended as soon as it has been read, so a read that
    /// throws leaves the rows before it in place and the line is counted by
    /// <see cref="BuildModel"/>'s per-line catch.
    /// </summary>
    private static void ReadProvenance(EventEnvelope envelope, StepModel step)
    {
        var captured = ReadArray(envelope, "captured");
        var substitutions = ReadArray(envelope, "substitutions");

        // The section is drawn whenever either array has an entry, even when no entry is
        // an object — the same condition the terminal renderer uses for its
        // "provenance:" line.
        step.HasProvenance = captured.Length != 0 || substitutions.Length != 0;

        foreach (var capture in captured)
        {
            if (capture.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = GetStrFromObject(capture, "name") ?? "(unknown)";
            var path = GetStrFromObject(capture, "path") ?? "(unknown)";
            var matched = GetBoolFromObject(capture, "matched");
            step.Captures.Add(new CaptureRow(name, path, matched));
        }

        foreach (var substitution in substitutions)
        {
            if (substitution.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var placeholder = GetStrFromObject(substitution, "placeholder") ?? "(unknown)";
            var secretDerived = GetBoolFromObject(substitution, "secretDerived");
            var originStepId = GetStrFromObject(substitution, "originStepId");
            step.Substitutions.Add(new SubstitutionRow(placeholder, secretDerived, originStepId));
        }
    }

    /// <summary>
    /// Reads a <c>reproducibility-envelope</c> line's <c>secretReferences</c>,
    /// <c>fixtures</c>, <c>providers</c> and <c>images</c> arrays and its
    /// <c>engineVersion</c> into <paramref name="row"/>.  Non-object entries are
    /// skipped; each entry is appended as soon as it has been read, so a read that throws
    /// leaves the entries before it in place and the line is counted by
    /// <see cref="BuildModel"/>'s per-line catch.
    /// </summary>
    private static void ReadEnvelopeEntries(EventEnvelope envelope, EnvelopeRow row)
    {
        foreach (var reference in ReadArray(envelope, "secretReferences"))
        {
            if (reference.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var source = GetStrFromObject(reference, "source") ?? "(unknown)";
            var hash = GetStrFromObject(reference, "referenceHash") ?? "(unknown)";
            row.SecretReferences.Add(new SecretReferenceRow(source, hash));
        }

        foreach (var fixture in ReadArray(envelope, "fixtures"))
        {
            if (fixture.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var reference = GetStrFromObject(fixture, "reference") ?? "(unknown)";

            // CAUSE-NEUTRAL BY CONSTRUCTION (issue #484). The token names what the
            // envelope KNOWS — that this row carries no hash — and deliberately not
            // why, because the wire record does not carry a why. FixtureDigest has
            // two fields, and a null ContentHash is the whole of what the producer
            // recorded; any word here about the file's state would be this renderer
            // inventing a cause from an absence.
            //
            // The token this replaced, "(absent)", named one: it read as a claim
            // about the FILE. Five causes reach this branch since #466 widened
            // ScenarioRunner.HashFixtureOrNull's catch to the IO family, and "(absent)"
            // was FALSE for three — a locked file, a permission denial, and a path the
            // filesystem rejects. It stayed true for the other two: a file that was never
            // there, and one deleted between the existence check and the read, which IS
            // absent by the time the read fails. Right about two cases in five is still a
            // token that lies to a reader.
            //
            // Do not "improve" this by rendering a cause; the envelope carries none. The
            // alternative — a Reason field on FixtureDigest — is deliberately NOT taken
            // yet, and the reasoning lives at HashFixtureOrNull. Two things it does not
            // rest on, because both are wrong: the §14 freeze (which permits an additive
            // field), and "no consumer exists" (this event's charter is diffing by
            // out-of-process consumers). It is simply cheap to reverse later.
            var contentHash = GetStrFromObject(fixture, "contentHash") ?? "(no hash recorded)";
            row.Fixtures.Add(new FixtureRow(reference, contentHash));
        }

        // Optional fields: an older engine wrote none of them. A null list means the line has no
        // such array, and the panel then omits the heading.
        row.EngineVersion = GetStr(envelope, "engineVersion");

        if (HasArray(envelope, "providers"))
        {
            row.Providers = new List<ProviderRow>();
            foreach (var provider in ReadArray(envelope, "providers"))
            {
                if (provider.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var kind = GetStrFromObject(provider, "kind") ?? "(unknown)";
                var version = GetStrFromObject(provider, "version") ?? "(unknown)";
                row.Providers.Add(new ProviderRow(kind, version));
            }
        }

        if (HasArray(envelope, "images"))
        {
            row.Images = new List<ImageRow>();
            foreach (var image in ReadArray(envelope, "images"))
            {
                if (image.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                // Cause-neutral, like the fixture token above: the stream does not say why an
                // image has no digest.
                var reference = GetStrFromObject(image, "reference") ?? "(unknown)";
                var digest = GetStrFromObject(image, "digest") ?? "(no digest recorded)";
                row.Images.Add(new ImageRow(reference, digest));
            }
        }
    }

    // -------------------------------------------------------------------------
    // Document writing — head (inline style) + body (sections + summary).
    // -------------------------------------------------------------------------

    private static void WriteDocument(TextWriter output, ReportModel model)
    {
        output.WriteLine("<!DOCTYPE html>");
        output.WriteLine("<html lang=\"en\">");
        output.WriteLine("<head>");
        output.WriteLine("<meta charset=\"utf-8\">");
        // Viewport meta (WCAG 1.4.10 reflow): declare the layout viewport so the report
        // reflows to the device width instead of rendering at a fixed desktop width on a
        // narrow screen.  It is self-contained — a single inline <meta> with no fetch —
        // so it preserves the no-external-reference invariant.
        output.WriteLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        output.WriteLine("<title>vouchfx report</title>");
        WriteStyle(output);
        output.WriteLine("</head>");
        output.WriteLine("<body>");

        output.WriteLine("<h1>vouchfx report</h1>");

        // <main> landmark (WCAG 1.3.1 info-and-relationships): one programmatically-
        // determinable main-content region a screen reader can jump to.  The single <h1>
        // sits just before it (a conventional, equally valid placement); the report body
        // — run summary, scenario sections, environment errors and the reproducibility
        // envelope — is the main content.
        output.WriteLine("<main>");

        WriteRunSummary(output, model);

        foreach (var scenario in model.Scenarios)
        {
            WriteScenario(output, scenario);
        }

        WriteSecurityConfirmations(output, model.SecurityConfirmations);
        WriteEnvironmentErrors(output, model);
        WriteReproducibilityEnvelopes(output, model);

        output.WriteLine("</main>");

        output.WriteLine("</body>");
        output.WriteLine("</html>");
    }

    private static void WriteSecurityConfirmations(TextWriter output, List<SecurityConfirmationEvent> confirmations)
    {
        if (confirmations.Count == 0)
            return;
        output.WriteLine("<section><h2>Security confirmations</h2>");
        output.WriteLine("<p>Build-time probe evidence. A replay is not a fresh probe. Client identity resolved alone does not establish peer acceptance; TLS profiles do not assert client authentication.</p>");
        output.WriteLine("<table><thead><tr><th>Target</th><th>Kind</th><th>Declared profile</th><th>Declared endpoint</th><th>Observed address</th><th>Observed protocol</th><th>Client identity resolved</th><th>Level</th><th>Evidence</th><th>Run</th></tr></thead><tbody>");
        foreach (var confirmation in confirmations)
        {
            var values = new[] { confirmation.TargetName, confirmation.TargetKind,
                confirmation.DeclaredProfile, confirmation.DeclaredEndpoint, confirmation.ObservedAddress,
                confirmation.ObservedProtocol, confirmation.ClientIdentityResolved ? "yes" : "no", confirmation.Level,
                confirmation.Replayed ? "Replayed build-time probe" : "Build-time probe", confirmation.RunId };
            output.WriteLine("<tr>" + string.Concat(values.Select(value => "<td>" + HtmlEscape(value) + "</td>")) + "</tr>");
        }
        output.WriteLine("</tbody></table>");
        output.WriteLine("</section>");
    }

    /// <summary>
    /// Writes the inline stylesheet.  Each verdict gets its OWN class carrying a
    /// non-colour cue (a left border, a weight, AND a colour) so the four verdicts are
    /// distinguishable without relying on colour alone (WCAG AA).  The CSS contains no
    /// remote URL — no <c>@import</c>, no web-font fetch — keeping the document
    /// self-contained.
    /// </summary>
    private static void WriteStyle(TextWriter output)
    {
        // No external URLs anywhere in this block: a colon-slash-slash scheme or an
        // off-document resource reference would break the self-contained guarantee.
        output.WriteLine("<style>");
        output.WriteLine("body { font-family: sans-serif; margin: 1.5rem; color: #1a1a1a; background: #ffffff; }");
        output.WriteLine("h1 { font-size: 1.5rem; }");
        output.WriteLine("h2 { font-size: 1.2rem; margin-top: 1.5rem; }");
        output.WriteLine(".scenario { border: 1px solid #cccccc; border-radius: 6px; padding: 0.75rem 1rem; margin: 1rem 0; }");
        output.WriteLine(".step { padding: 0.4rem 0.6rem; margin: 0.4rem 0; border-left: 6px solid #888888; }");
        // Base .verdict rule.  The per-verdict `.verdict-X .verdict` descendant rules below
        // override colour/background; this fallback (#1a1a1a on #f0f0f0 ≈ 16:1, AA-safe)
        // is defence-in-depth so an ORPHAN .verdict span — one outside any verdict-X
        // ancestor — never renders as default-on-default and loses contrast (WCAG 1.4.3).
        output.WriteLine(".verdict { font-weight: 700; font-family: monospace; padding: 0.05rem 0.4rem; border-radius: 3px; color: #1a1a1a; background: #f0f0f0; }");
        // #372: the scenario-level cause. Monospace and wrapping, because it is engine diagnostic
        // text that can be long and can carry a YAML path; pre-wrap keeps its own line breaks.
        output.WriteLine(".scenario-message { font-family: monospace; font-size: 0.9rem; white-space: pre-wrap; overflow-wrap: anywhere; background: #f7f7f7; border-left: 3px solid #cccccc; padding: 0.4rem 0.6rem; margin: 0.5rem 0; }");
        // verdict-pass: solid left rule + check symbol via ::before, dark-on-light text.
        output.WriteLine(".verdict-pass { border-left-color: #1b7f3b; }");
        output.WriteLine(".verdict-pass .verdict { color: #0f5d29; background: #e6f4ea; }");
        output.WriteLine(".verdict-pass .verdict::before { content: \"\\2714  \"; }");
        // verdict-fail: heavy left rule + cross symbol.
        output.WriteLine(".verdict-fail { border-left-color: #b00020; }");
        output.WriteLine(".verdict-fail .verdict { color: #8a0017; background: #fce8e6; }");
        output.WriteLine(".verdict-fail .verdict::before { content: \"\\2716  \"; }");
        // verdict-env-error: dashed left rule + warning symbol (distinct shape cue).
        output.WriteLine(".verdict-env-error { border-left-style: dashed; border-left-color: #8a5a00; }");
        output.WriteLine(".verdict-env-error .verdict { color: #6b4600; background: #fff4e5; }");
        output.WriteLine(".verdict-env-error .verdict::before { content: \"\\26A0  \"; }");
        // verdict-inconclusive: dotted left rule + question symbol.
        output.WriteLine(".verdict-inconclusive { border-left-style: dotted; border-left-color: #4a4a8a; }");
        output.WriteLine(".verdict-inconclusive .verdict { color: #333366; background: #ececf7; }");
        output.WriteLine(".verdict-inconclusive .verdict::before { content: \"\\003F  \"; }");
        // verdict-unknown: an absent / unrecognised verdict (a partial buffer with no
        // step-completed, or a future verdict token).  Neutral grey — "unknown" is NOT
        // one of the four §12.1 verdicts — with its OWN non-colour cues: a double left
        // rule (a shape distinct from the solid/dashed/dotted styles above) and an
        // em-dash glyph (distinct from the check/cross/warning/question symbols).
        output.WriteLine(".verdict-unknown { border-left-style: double; border-left-color: #888888; }");
        output.WriteLine(".verdict-unknown .verdict { color: #4a4a4a; background: #eeeeee; }");
        output.WriteLine(".verdict-unknown .verdict::before { content: \"\\2014  \"; }");
        // Run-summary table.  The grid lines are now INFORMATIVE structure (they delimit
        // the verdict→count cells), so the border uses #767676 — ≥3:1 against white per
        // WCAG 1.4.11 non-text contrast — NOT the decorative #cccccc used elsewhere.
        output.WriteLine("table.summary { border-collapse: collapse; }");
        output.WriteLine("table.summary th, table.summary td { text-align: left; padding: 0.2rem 0.6rem; border: 1px solid #767676; }");
        // Visible keyboard-focus indicator (WCAG 2.4.7).  No interactive element exists in
        // the report today; this is a forward obligation so that any future <a>/<button>/
        // <summary> ships a clear focus ring.  It is purely additive — crucially there is
        // NO `outline: none` anywhere, which would suppress the default indicator.
        output.WriteLine("a:focus-visible, button:focus-visible, summary:focus-visible { outline: 3px solid #1b4fd6; outline-offset: 2px; }");
        output.WriteLine(".timeline { font-family: monospace; font-size: 0.9rem; margin: 0.3rem 0 0.3rem 1rem; }");
        output.WriteLine(".reason { margin: 0.3rem 0 0.3rem 1rem; font-size: 0.9rem; overflow-wrap: anywhere; }");
        output.WriteLine(".provenance { margin: 0.3rem 0 0.3rem 1rem; font-size: 0.9rem; }");
        output.WriteLine(".redacted { font-style: italic; color: #6b4600; }");
        output.WriteLine(".diff { font-family: monospace; white-space: pre-wrap; background: #f5f5f5; padding: 0.4rem 0.6rem; margin: 0.3rem 0 0.3rem 1rem; border-radius: 3px; }");
        output.WriteLine(".envelope { border: 1px solid #cccccc; border-radius: 6px; padding: 0.75rem 1rem; margin: 1rem 0; }");
        output.WriteLine(".mono { font-family: monospace; }");
        output.WriteLine("</style>");
    }

    private static void WriteRunSummary(TextWriter output, ReportModel model)
    {
        // Aggregate the per-scenario verdict counts into a single run-level tally so the
        // reader sees the whole-run shape at a glance, kept separate by verdict (§12.1).
        var pass = 0;
        var fail = 0;
        var envError = 0;
        var inconclusive = 0;
        foreach (var scenario in model.Scenarios)
        {
            pass += scenario.Counts.Pass;
            fail += scenario.Counts.Fail;
            envError += scenario.Counts.EnvError;
            inconclusive += scenario.Counts.Inconclusive;
        }

        // Render the run summary as a REAL data table (WCAG 1.3.1): a verdict→count grid
        // whose row/column relationships are programmatically determinable.  A <caption>
        // names the table, <th scope="col"> heads the columns, and each row's leading
        // <th scope="row"> associates the count cell with its verdict — relationships a
        // screen reader can announce that a flat <div> of spans could not convey.
        output.WriteLine("<section class=\"summary-block\">");
        output.WriteLine("<h2>Run summary</h2>");
        output.WriteLine("<table class=\"summary\">");
        output.WriteLine("<caption>Run summary by verdict</caption>");
        output.WriteLine("<thead><tr><th scope=\"col\">Verdict</th><th scope=\"col\">Count</th></tr></thead>");
        output.WriteLine("<tbody>");
        output.WriteLine(FormatCountRow("verdict-pass", "PASS", pass));
        output.WriteLine(FormatCountRow("verdict-fail", "FAIL", fail));
        output.WriteLine(FormatCountRow("verdict-env-error", "ENV_ERROR", envError));
        output.WriteLine(FormatCountRow("verdict-inconclusive", "INCONCLUSIVE", inconclusive));
        output.WriteLine("</tbody>");
        output.WriteLine("</table>");

        // Issue #588: surfaced ONLY when at least one event-stream line could not be
        // read, directly after the summary table — so a clean stream's report is
        // byte-identical to before.  The count is the only dynamic content, and it is
        // an int — it carries no content of its own, only how many bad lines the
        // stream contained; a hostile stream controls the NUMBER (it sets how many
        // lines it poisons) but not any string that reaches the document.  Routed
        // through InvariantCulture for consistency with the rest of this renderer.
        if (model.SkippedEventLines > 0)
        {
            output.WriteLine(FormatSkippedEventLinesParagraph(model.SkippedEventLines));
        }

        output.WriteLine("</section>");
    }

    /// <summary>
    /// Formats the run-summary paragraph that reports how many event-stream lines
    /// this renderer could not read (issue #588), singular/plural, InvariantCulture.
    /// </summary>
    /// <remarks>
    /// A skipped line may have been PARTLY rendered before the exception that skipped
    /// it fired — the note therefore says the REPORT may be incomplete, rather than
    /// implying the whole line was cleanly omitted (see
    /// <c>TerminalRenderer.FormatSkippedEventLinesNote</c> for the measured example).
    /// </remarks>
    private static string FormatSkippedEventLinesParagraph(int skippedEventLines) => skippedEventLines == 1
        ? "<p class=\"skipped-lines\">1 event-stream line could not be read, so this report may be incomplete.</p>"
        : string.Format(
            CultureInfo.InvariantCulture,
            "<p class=\"skipped-lines\">{0} event-stream lines could not be read, so this report may be incomplete.</p>",
            skippedEventLines);

    // The verdict label is a fixed, internal token (PASS/FAIL/ENV_ERROR/INCONCLUSIVE) and
    // the count is an int, so neither is attacker-controlled; both are nonetheless routed
    // through the same invariant-culture write discipline as every other emitted value so
    // the run-summary path stays uniform with the rest of the renderer.
    private static string FormatCountRow(string verdictClass, string label, int count)
        => string.Format(
            CultureInfo.InvariantCulture,
            "<tr class=\"{0}\"><th scope=\"row\"><span class=\"verdict\">{1}</span></th><td>{2}</td></tr>",
            verdictClass,
            label,
            count);

    private static void WriteScenario(TextWriter output, ScenarioModel scenario)
    {
        var verdictClass = VerdictClass(scenario.Verdict);
        output.WriteLine(string.Format(
            CultureInfo.InvariantCulture,
            "<section class=\"scenario {0}\">",
            verdictClass));

        var durationSuffix = scenario.DurationMs.HasValue
            ? string.Format(CultureInfo.InvariantCulture, " ({0} ms)", scenario.DurationMs.Value)
            : string.Empty;

        output.WriteLine(string.Format(
            CultureInfo.InvariantCulture,
            "<h2>Scenario: {0} <span class=\"verdict\">{1}</span>{2}</h2>",
            HtmlEscape(scenario.ScenarioId),
            HtmlEscape(scenario.Verdict ?? "(unknown)"),
            HtmlEscape(durationSuffix)));

        // #372: the engine's own cause, rendered beside the verdict. A scenario refused before
        // the topology has NO steps, so without this the section was a heading and nothing else —
        // the HTML report existing precisely so a maintainer need not read console logs.
        //
        // HtmlEscape, not DisplaySanitiser: the text may echo author-controlled YAML, and escaping
        // is what makes it inert in THIS format. It is already scrubbed of secrets by the producer
        // before it was stamped onto the record.
        if (!string.IsNullOrEmpty(scenario.Message))
        {
            output.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "<p class=\"scenario-message\">{0}</p>",
                HtmlEscape(scenario.Message)));
        }

        foreach (var step in scenario.Steps)
        {
            WriteStep(output, step);
        }

        output.WriteLine("</section>");
    }

    private static void WriteStep(TextWriter output, StepModel step)
    {
        var verdict = step.Verdict ?? "(unknown)";
        var verdictClass = VerdictClass(step.Verdict);

        var durationSuffix = step.DurationMs.HasValue
            ? string.Format(CultureInfo.InvariantCulture, " ({0} ms)", step.DurationMs.Value)
            : string.Empty;

        output.WriteLine(string.Format(
            CultureInfo.InvariantCulture,
            "<div class=\"step {0}\">",
            verdictClass));

        output.WriteLine(string.Format(
            CultureInfo.InvariantCulture,
            "<span class=\"mono\">{0}</span>: <span class=\"verdict\">{1}</span>{2}",
            HtmlEscape(step.StepId),
            HtmlEscape(verdict),
            HtmlEscape(durationSuffix)));

        // Why the step is Inconclusive, in words.  The text may hold a step id from the
        // stream, so it is escaped like every other dynamic string.
        if (step.Reason is not null)
        {
            output.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "<div class=\"reason\"><strong>reason:</strong> {0}</div>",
                HtmlEscape(step.Reason)));
        }

        WriteAttemptTimeline(output, step);
        WriteStepDiff(output, step);
        WriteProvenanceThread(output, step);

        output.WriteLine("</div>");
    }

    /// <summary>
    /// Writes the per-attempt polling timeline for a step from its
    /// <c>step-attempt</c> events (the timeline the terminal renderer draws, in HTML).
    /// The optional observation summary is shape / value-kind only (§17).
    /// </summary>
    private static void WriteAttemptTimeline(TextWriter output, StepModel step)
    {
        if (step.Attempts.Count == 0)
        {
            return;
        }

        output.WriteLine("<div class=\"timeline\"><strong>timeline:</strong><ul>");
        foreach (var attempt in step.Attempts)
        {
            var elapsed = attempt.TMs.HasValue
                ? string.Format(CultureInfo.InvariantCulture, "{0:0.0}s", attempt.TMs.Value / 1000.0)
                : "?s";
            var outcome = attempt.Outcome ?? "(pending)";

            output.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "<li>t={0} attempt {1} <span class=\"verdict\">{2}</span>{3}</li>",
                HtmlEscape(elapsed),
                attempt.Attempt,
                HtmlEscape(outcome),
                HtmlEscape(attempt.ObservationSummary)));
        }

        output.WriteLine("</ul></div>");
    }

    /// <summary>
    /// Writes the provider-specific expected-vs-observed diff that
    /// <see cref="ComputeStepDiff"/> recorded for the step, if any.  A no-op when there
    /// is none.
    /// </summary>
    private static void WriteStepDiff(TextWriter output, StepModel step)
    {
        if (string.IsNullOrEmpty(step.Diff))
        {
            return;
        }

        // The provider's diff text is dynamic and HTML-escaped before it is placed into
        // the document — markup-injection is neutralised and no value can slip through.
        output.WriteLine(string.Format(
            CultureInfo.InvariantCulture,
            "<div class=\"diff\">{0}</div>",
            HtmlEscape(step.Diff)));
    }

    /// <summary>
    /// Writes the captured-variable provenance thread for a step — the values it
    /// captured and the <c>{placeholder}</c> / <c>${secret:…}</c> references
    /// substituted into it — exactly as the terminal renderer does, in HTML, from the
    /// rows <see cref="ReadProvenance"/> recorded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>§17 secret-safety.</strong>  A substitution whose <c>secretDerived</c>
    /// flag is <see langword="true"/> renders the non-sensitive reference label plus a
    /// <c>(redacted)</c> marker — never a value (the value is never in the stream).
    /// Captured variable names and JSONPaths are metadata (safe to show); captured
    /// values are not in the stream and are never invented.  Every dynamic field is
    /// HTML-escaped.
    /// </para>
    /// </remarks>
    private static void WriteProvenanceThread(TextWriter output, StepModel step)
    {
        if (!step.HasProvenance)
        {
            return;
        }

        output.WriteLine("<div class=\"provenance\"><strong>provenance:</strong><ul>");

        foreach (var capture in step.Captures)
        {
            var matchSuffix = capture.Matched ? string.Empty : " (no match)";

            output.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "<li>captured <span class=\"mono\">{0}</span> &lt;- step <span class=\"mono\">{1}</span> ({2}){3}</li>",
                HtmlEscape(capture.Name),
                HtmlEscape(step.StepId),
                HtmlEscape(capture.Path),
                HtmlEscape(matchSuffix)));
        }

        foreach (var substitution in step.Substitutions)
        {
            if (substitution.SecretDerived)
            {
                // §17: the placeholder field carries the non-sensitive secret REFERENCE
                // label; render it with a redaction marker and never a value.  The
                // marker makes the secret-derived provenance visible WITHOUT it.
                output.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "<li>substituted <span class=\"mono\">${{secret:{0}}}</span> <span class=\"redacted\">(redacted)</span> -&gt; step <span class=\"mono\">{1}</span></li>",
                    HtmlEscape(substitution.Placeholder),
                    HtmlEscape(step.StepId)));
            }
            else
            {
                var origin = string.IsNullOrEmpty(substitution.OriginStepId)
                    ? "(variables/untraced)"
                    : string.Format(CultureInfo.InvariantCulture, "step '{0}'", substitution.OriginStepId);

                output.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "<li>substituted <span class=\"mono\">{{{0}}}</span> (from {1}) -&gt; step <span class=\"mono\">{2}</span></li>",
                    HtmlEscape(substitution.Placeholder),
                    HtmlEscape(origin),
                    HtmlEscape(step.StepId)));
            }
        }

        output.WriteLine("</ul></div>");
    }

    private static void WriteEnvironmentErrors(TextWriter output, ReportModel model)
    {
        if (model.EnvironmentErrors.Count == 0)
        {
            return;
        }

        output.WriteLine("<section class=\"scenario verdict-env-error\">");
        output.WriteLine("<h2>Environment errors</h2><ul>");
        foreach (var error in model.EnvironmentErrors)
        {
            output.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "<li><span class=\"verdict\">ENV_ERROR</span> on <span class=\"mono\">{0}</span> [{1}] registry={2}: {3}</li>",
                HtmlEscape(error.ResourceName),
                HtmlEscape(error.ErrorKind),
                HtmlEscape(error.RegistryHost ?? "(none)"),
                HtmlEscape(error.Detail ?? "(no detail)")));
        }

        output.WriteLine("</ul></section>");
    }

    /// <summary>
    /// Writes the reproducibility-envelope panel — the engine version, the provider
    /// versions, the container images, the secret REFERENCE digests and the
    /// seed-fixture digests (§17, docs/02 §3.2.2).  This is the panel the terminal
    /// renderer does not draw.  Secret reference text, content hashes and versions cannot
    /// hold a resolved secret.  An image reference can, so the runner redacts resolved
    /// values from it before it builds the envelope.  Every value is HTML-escaped on the
    /// way out.
    /// </summary>
    private static void WriteReproducibilityEnvelopes(TextWriter output, ReportModel model)
    {
        if (model.Envelopes.Count == 0)
        {
            return;
        }

        output.WriteLine("<section class=\"envelope\">");
        output.WriteLine("<h2>Reproducibility envelope</h2>");

        foreach (var envelope in model.Envelopes)
        {
            output.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "<h3>Scenario: {0} <span class=\"mono\">(schema {1})</span></h3>",
                HtmlEscape(envelope.ScenarioId),
                HtmlEscape(envelope.EnvSchemaVersion ?? "(unknown)")));

            if (envelope.EngineVersion is not null)
            {
                output.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "<h4>Engine version</h4><p class=\"mono\">{0}</p>",
                    HtmlEscape(envelope.EngineVersion)));
            }

            if (envelope.Providers is not null)
            {
                output.WriteLine("<h4>Providers</h4><ul>");
                foreach (var provider in envelope.Providers)
                {
                    output.WriteLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "<li><span class=\"mono\">{0}</span> version <span class=\"mono\">{1}</span></li>",
                        HtmlEscape(provider.Kind),
                        HtmlEscape(provider.Version)));
                }

                output.WriteLine("</ul>");
            }

            if (envelope.Images is not null)
            {
                output.WriteLine("<h4>Container images</h4><ul>");
                foreach (var image in envelope.Images)
                {
                    output.WriteLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "<li><span class=\"mono\">{0}</span> digest <span class=\"mono\">{1}</span></li>",
                        HtmlEscape(image.Reference),
                        HtmlEscape(image.Digest)));
                }

                output.WriteLine("</ul>");
            }

            output.WriteLine("<h4>Secret references</h4><ul>");
            foreach (var reference in envelope.SecretReferences)
            {
                // The source id and the reference HASH are surfaced — never a value.
                output.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "<li>source <span class=\"mono\">{0}</span> reference-hash <span class=\"mono\">{1}</span></li>",
                    HtmlEscape(reference.Source),
                    HtmlEscape(reference.ReferenceHash)));
            }

            output.WriteLine("</ul>");

            output.WriteLine("<h4>Fixtures</h4><ul>");
            foreach (var fixture in envelope.Fixtures)
            {
                output.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "<li><span class=\"mono\">{0}</span> content-hash <span class=\"mono\">{1}</span></li>",
                    HtmlEscape(fixture.Reference),
                    HtmlEscape(fixture.ContentHash)));
            }

            output.WriteLine("</ul>");
        }

        output.WriteLine("</section>");
    }

    // -------------------------------------------------------------------------
    // Secret-safe observation summarisation — ported verbatim from the terminal
    // renderer.  Scalars summarise to a value-KIND hint; objects/arrays to a SHAPE
    // hint.  Never the literal value (§17).
    // -------------------------------------------------------------------------

    private static string SummariseObservation(EventEnvelope envelope)
    {
        if (envelope.Extra is null
            || !envelope.Extra.TryGetValue("observation", out var observation)
            || observation.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return string.Empty;
        }

        var summary = observation.ValueKind switch
        {
            JsonValueKind.String => "<string>",
            JsonValueKind.Number => "<number>",
            JsonValueKind.True or JsonValueKind.False => "<bool>",
            JsonValueKind.Object => DescribeObject(observation),
            JsonValueKind.Array => string.Format(
                CultureInfo.InvariantCulture,
                "[{0} item(s)]",
                observation.GetArrayLength()),
            _ => string.Empty,
        };

        return string.IsNullOrEmpty(summary)
            ? string.Empty
            : "   " + summary;
    }

    /// <summary>
    /// Derives a scenario's duration from the wall-clock gap between its recorded
    /// scenario-started timestamp and the supplied scenario-completed timestamp,
    /// used as the fallback when the wire event carries no explicit
    /// <c>durationMs</c> (see the call site's WHY comment). Returns
    /// <see langword="null"/> when no scenario-started timestamp was recorded — a
    /// partial buffer with no scenario-started, or one whose Timestamp was default —
    /// so the caller falls through to the existing "no ` ms)` suffix" rendering
    /// exactly as before this change. A negative delta (clock skew, or a
    /// scenario-completed timestamp that precedes its scenario-started sibling) is
    /// clamped to zero — it must never render as a negative duration.
    /// </summary>
    /// <remarks>
    /// Byte-for-byte the same logic as <c>JunitXmlRenderer.DeriveScenarioDurationMs</c>
    /// and <c>TerminalRenderer.DeriveScenarioDurationMs</c>. Not shared through a common
    /// helper because these renderers are deliberately independent (mirroring
    /// <see cref="IsForbiddenReportCharacter"/> below) — but they must not diverge, which
    /// two parity theories pin across all THREE renderers at once, each feeding ONE
    /// stream to all three:
    /// <c>RendererParityTests.AllRenderers_DeriveSameScenarioDuration_FromTimestampDelta</c>
    /// pins the ROUNDING MODE and the derived millisecond value across a sub-millisecond
    /// delta that rounds to zero, an exact midpoint (2.5ms), a non-midpoint fraction
    /// (1234.6ms), an ordinary multi-second delta, and completed-precedes-started
    /// clamping to zero; <c>RendererParityTests.AllRenderers_AgreeOnAbsentScenarioDuration</c>
    /// pins the ABSENT branch — no scenario-started recorded, or a scenario-completed
    /// whose own Timestamp is left default. On the JUnit side "0.000" is indistinguishable
    /// from a derived zero (both print via <c>FormatSeconds(scenario.DurationMs ?? 0)</c>),
    /// so it is the HTML and TERMINAL halves of that theory that actually pin the absent
    /// branch as their OWN case, distinct from a derived-zero duration: HTML and the
    /// terminal each omit their " (N ms)" / " total=N ms" suffix entirely for an absent
    /// duration, where a derived zero prints "(0 ms)" / " total=0 ms" respectively.
    /// Neither theory pins anything beyond those three helpers agreeing with each other.
    /// </remarks>
    private static long? DeriveScenarioDurationMs(DateTimeOffset? startedAt, DateTimeOffset completedAt)
    {
        if (startedAt is null || completedAt == default)
        {
            return null;
        }

        var deltaMs = (completedAt - startedAt.Value).TotalMilliseconds;
        return deltaMs <= 0
            ? 0L
            : (long)Math.Round(deltaMs, MidpointRounding.AwayFromZero);
    }

    private static string DescribeObject(JsonElement observation)
    {
        var keys = observation
            .EnumerateObject()
            .Select(static p => p.Name);

        return "{" + string.Join(", ", keys) + "}";
    }

    // -------------------------------------------------------------------------
    // HTML escaping — the load-bearing safety helper.  Every dynamic string the
    // renderer emits passes through here, both to neutralise HTML/script injection
    // and so no value can sneak through the markup (§17).
    // -------------------------------------------------------------------------

    /// <summary>
    /// HTML-escapes the five markup-significant characters in <paramref name="value"/>:
    /// <c>&amp;</c>, <c>&lt;</c>, <c>&gt;</c>, <c>"</c>, and <c>'</c>.  The ampersand is
    /// replaced FIRST so that the entity replacements introduced for the other
    /// characters are not themselves re-escaped.
    /// </summary>
    /// <param name="value">The dynamic string to escape; <see langword="null"/> yields the empty string.</param>
    /// <returns>The HTML-safe form of <paramref name="value"/>.</returns>
    private static string HtmlEscape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length + 16);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '&':
                    builder.Append("&amp;");
                    break;
                case '<':
                    builder.Append("&lt;");
                    break;
                case '>':
                    builder.Append("&gt;");
                    break;
                case '"':
                    builder.Append("&quot;");
                    break;
                case '\'':
                    builder.Append("&#39;");
                    break;
                default:
                    // Drop the C0 control characters (#371), mirroring what the JUnit renderer's
                    // XmlEscape has always done — the two now treat the same input the same way.
                    //
                    // MEASURED: `ESC[31m` in an author-controlled `metadata.name` reached the
                    // written report as a RAW 0x1b byte. Entity-escaping the five markup
                    // characters is not enough on its own, because a control byte is not markup:
                    // it passes through untouched and is re-interpreted downstream. A report
                    // `cat`-ed in a terminal replays the ANSI sequence, which can recolour or
                    // rewrite surrounding text and misrepresent a verdict, and the raw bytes sit
                    // in an artefact a CI job archives and other tools read.
                    //
                    // TAB/LF/CR are KEPT — they are legitimate layout in a diagnostic, and the
                    // `.scenario-message` rule renders them with `white-space: pre-wrap`.
                    //
                    // The two BMP non-characters are dropped here as well. They are not an HTML
                    // hazard the way they are an XML-1.0 violation, but one rule stated once
                    // beats two rules that agree today and drift later.
                    if (IsForbiddenReportCharacter(ch))
                    {
                        break;
                    }

                    builder.Append(ch);
                    break;
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// The characters no written report carries through verbatim (#371): the C0 controls below
    /// <c>U+0020</c> except TAB/LF/CR, and the two BMP non-characters.
    /// </summary>
    /// <remarks>
    /// Byte-for-byte the predicate <c>JunitXmlRenderer.IsForbiddenXmlCharacter</c> applies. They
    /// are not shared through a common helper because these renderers are deliberately
    /// independent — but they must not diverge, which is asserted rather than trusted.
    /// </remarks>
    private static bool IsForbiddenReportCharacter(char ch)
        => (ch < ' ' && ch is not ('\t' or '\n' or '\r'))
           || ch is (char)0xFFFE or (char)0xFFFF;

    // -------------------------------------------------------------------------
    // Verdict → CSS class.
    // -------------------------------------------------------------------------

    /// <summary>
    /// Maps a wire verdict token (<c>PASS</c>/<c>FAIL</c>/<c>ENV_ERROR</c>/
    /// <c>INCONCLUSIVE</c>) to its non-colour-cue CSS class.  An unknown / absent
    /// verdict falls back to <c>verdict-unknown</c> so the markup is always well-formed.
    /// </summary>
    private static string VerdictClass(string? verdict)
        => verdict switch
        {
            "PASS" => "verdict-pass",
            "FAIL" => "verdict-fail",
            "ENV_ERROR" => "verdict-env-error",
            "INCONCLUSIVE" => "verdict-inconclusive",
            _ => "verdict-unknown",
        };

    // -------------------------------------------------------------------------
    // Extra-field accessors.  An absent or wrong-kind field returns the accessor's
    // default (null, 0, false or an empty array).  A value that cannot be decoded — a
    // lone-surrogate escape in a string GetStr / GetStrFromObject reads, or in a
    // property name TryGetProperty scans — throws, by design: every call runs inside
    // BuildModel's per-line try, which counts the line (issue #588).  Ported from the
    // terminal renderer so both renderers read the flat wire shape identically.
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns the string value of <paramref name="key"/> from
    /// <see cref="EventEnvelope.Extra"/>, or <see langword="null"/> when the key is
    /// absent or not a JSON string.
    /// </summary>
    /// <remarks>
    /// Deliberately does NOT catch a read failure itself (issue #588
    /// correction): a string VALUE carrying a lone / unpaired UTF-16 surrogate parses
    /// fine but throws <see cref="InvalidOperationException"/> at <c>GetString()</c>.
    /// Every call site of this method sits inside <c>BuildModel</c>'s per-line
    /// try/catch, so letting that exception propagate stops reading the line and counts
    /// it there — exactly like <c>TerminalRenderer</c>/<c>JunitXmlRenderer</c>'s own
    /// <c>GetStr</c>. Catching the exception here and returning <see langword="null"/>
    /// instead would silently degrade the offending field to a missing value (e.g. a
    /// poisoned <c>stepId</c> would make a step vanish from its scenario with no line
    /// rejected and no count raised) — the exact silent drop issue #588 exists to end.
    /// <see cref="GetStrFromObject"/> and
    /// <see cref="GetBoolFromObject"/> follow the same rule.
    /// </remarks>
    private static string? GetStr(EventEnvelope envelope, string key)
    {
        if (envelope.Extra is not null
            && envelope.Extra.TryGetValue(key, out var element)
            && element.ValueKind == JsonValueKind.String)
        {
            return element.GetString();
        }

        return null;
    }

    private static int GetInt(EventEnvelope envelope, string key)
    {
        if (envelope.Extra is not null
            && envelope.Extra.TryGetValue(key, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out var value))
        {
            return value;
        }

        return 0;
    }

    private static long? GetLong(EventEnvelope envelope, string key)
    {
        if (envelope.Extra is not null
            && envelope.Extra.TryGetValue(key, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt64(out var value))
        {
            return value;
        }

        return null;
    }

    private static (int Pass, int Fail, int EnvError, int Inconclusive) ReadCounts(EventEnvelope envelope)
    {
        if (envelope.Extra is null
            || !envelope.Extra.TryGetValue("counts", out var countsEl)
            || countsEl.ValueKind != JsonValueKind.Object)
        {
            return (0, 0, 0, 0);
        }

        return (
            Pass: GetIntFromObject(countsEl, "pass"),
            Fail: GetIntFromObject(countsEl, "fail"),
            EnvError: GetIntFromObject(countsEl, "envError"),
            Inconclusive: GetIntFromObject(countsEl, "inconclusive"));
    }

    private static int GetIntFromObject(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt32(out var value))
        {
            return value;
        }

        return 0;
    }

    private static bool HasArray(EventEnvelope envelope, string key)
        => envelope.Extra is not null
            && envelope.Extra.TryGetValue(key, out var element)
            && element.ValueKind == JsonValueKind.Array;

    private static JsonElement[] ReadArray(EventEnvelope envelope, string key)
    {
        if (envelope.Extra is not null
            && envelope.Extra.TryGetValue(key, out var element)
            && element.ValueKind == JsonValueKind.Array)
        {
            return element.EnumerateArray().ToArray();
        }

        return Array.Empty<JsonElement>();
    }

    /// <summary>
    /// Reads a string sub-property from a <see cref="JsonElement"/> of kind
    /// <see cref="JsonValueKind.Object"/>.  Returns <see langword="null"/> if the
    /// property is absent or not a JSON string.
    /// </summary>
    /// <remarks>
    /// Deliberately does NOT catch a read failure, for the reason <see cref="GetStr"/>
    /// gives (issue #588): every call runs inside <c>BuildModel</c>'s per-line try, via
    /// <see cref="ReadProvenance"/> and <see cref="ReadEnvelopeEntries"/>, so a failure
    /// counts the line.  Two failure shapes reach here, both from a lone / unpaired UTF-16
    /// surrogate (the JSON escape <c>"\uD800"</c> with no low-surrogate partner): (1) a
    /// poisoned property VALUE parses fine but throws
    /// <see cref="InvalidOperationException"/> at <c>GetString()</c>; (2) a poisoned
    /// property NAME elsewhere in the SAME object CAN make <c>obj.TryGetProperty</c>
    /// throw the same exception, even when <paramref name="propertyName"/> is present and
    /// clean — it does when the lookup reaches that key before it finds a match and the
    /// key is shaped to be unescaped for comparison (see
    /// <c>HtmlRendererTests.PoisonedKey_IsReachedOnlyByTheLookupItTargets</c>).
    /// Catching either here and returning <see langword="null"/> would render the entry
    /// with that field's absent-value default (<c>(unknown)</c>,
    /// <c>(no hash recorded)</c> or <c>(variables/untraced)</c>) in place of a value the
    /// stream carried, and count nothing.
    /// </remarks>
    private static string? GetStrFromObject(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    /// <summary>
    /// Reads a boolean sub-property from a <see cref="JsonElement"/> of kind
    /// <see cref="JsonValueKind.Object"/>.  Returns <see langword="false"/> if the
    /// property is absent or not a JSON boolean (so an omitted <c>secretDerived</c> /
    /// <c>matched</c> defaults to <see langword="false"/>, as in the terminal renderer).
    /// </summary>
    /// <remarks>
    /// Deliberately does NOT catch a read failure, for the reason <see cref="GetStr"/>
    /// gives (issue #588): <c>obj.TryGetProperty</c> can throw
    /// <see cref="InvalidOperationException"/> when its lookup reaches a poisoned property
    /// NAME elsewhere in the same object, and every call runs inside
    /// <c>BuildModel</c>'s per-line try, which counts the line.  Catching that here and
    /// returning <see langword="false"/> would render a capture that matched as
    /// <c>(no match)</c> and a secret-derived substitution in its plain, non-redacted
    /// form.
    /// </remarks>
    private static bool GetBoolFromObject(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return prop.GetBoolean();
        }

        return false;
    }

    // -------------------------------------------------------------------------
    // In-memory report model — a light fold of the stream used to lay the HTML out
    // top-down.  All collections preserve first-seen order so the report reads in
    // event order.
    // -------------------------------------------------------------------------

    private sealed class ReportModel
    {
        private readonly Dictionary<(string RunId, string ScenarioId), ScenarioModel> _scenarioIndex = new();
        private readonly Dictionary<(string RunId, string StepId), StepModel> _stepIndex = new();

        // The most-recently-INSERTED scenario per run, kept O(1) so attaching a
        // newly-seen step does not re-scan the whole Scenarios list.  Updated ONLY
        // when a brand-new scenario is added (never when an existing scenario is
        // returned), which preserves the "last by insertion order, not last-touched"
        // semantics the step-attachment logic relies on.
        private readonly Dictionary<string, ScenarioModel> _lastScenarioByRun = new();

        public List<ScenarioModel> Scenarios { get; } = new();

        public List<SecurityConfirmationEvent> SecurityConfirmations { get; } = new();

        public List<EnvironmentErrorRow> EnvironmentErrors { get; } = new();

        public List<EnvelopeRow> Envelopes { get; } = new();

        /// <summary>
        /// The number of event-stream lines <see cref="BuildModel"/>'s per-line
        /// tolerance catch fired for (issue #588) — a malformed-JSON parse failure, a
        /// <c>FromLine</c> refusal (e.g. a null runId/type, #571), or a read of the line
        /// that threw: a value that cannot be decoded (e.g. a lone surrogate) in any field
        /// this renderer reads, provenance and reproducibility entries included, or an
        /// <see cref="InvalidOperationException"/> / <see cref="JsonException"/> from the
        /// diff lookup.  Counted once per line.  Surfaced by
        /// <see cref="WriteRunSummary"/> only when greater than zero.
        /// </summary>
        public int SkippedEventLines { get; set; }

        public ScenarioModel GetOrAddScenario(string runId, string scenarioId)
        {
            var key = (runId, scenarioId);
            if (!_scenarioIndex.TryGetValue(key, out var scenario))
            {
                scenario = new ScenarioModel(runId, scenarioId);
                _scenarioIndex[key] = scenario;
                Scenarios.Add(scenario);

                // Only a freshly-inserted scenario advances the per-run "last seen"
                // pointer — returning an already-indexed scenario must NOT, or the
                // pointer would track last-touched rather than last-inserted.
                _lastScenarioByRun[runId] = scenario;
            }

            return scenario;
        }

        public StepModel GetOrAddStep(string runId, string stepId)
        {
            var key = (runId, stepId);
            if (!_stepIndex.TryGetValue(key, out var step))
            {
                step = new StepModel(stepId);
                _stepIndex[key] = step;

                // Attach the step to the scenario currently open for this run.  When no
                // scenario-started has been seen for the run (e.g. a step-only test
                // stream), synthesise an implicit scenario so no step is dropped.
                var scenario = LastScenarioForRun(runId)
                    ?? GetOrAddScenario(runId, "(scenario)");
                scenario.Steps.Add(step);
            }

            return step;
        }

        private ScenarioModel? LastScenarioForRun(string runId)
            => _lastScenarioByRun.TryGetValue(runId, out var scenario) ? scenario : null;
    }

    private sealed class ScenarioModel
    {
        public ScenarioModel(string runId, string scenarioId)
        {
            RunId = runId;
            ScenarioId = scenarioId;
        }

        public string RunId { get; }

        public string ScenarioId { get; }

        public string? Verdict { get; set; }

        /// <summary>
        /// The scenario-started timestamp, recorded so scenario-completed can derive
        /// a duration when the wire event carries no explicit <c>durationMs</c>.
        /// <see langword="null"/> when no scenario-started was seen for this scenario,
        /// or its Timestamp was left at the default (unset) value.
        /// </summary>
        public DateTimeOffset? StartedAt { get; set; }

        public long? DurationMs { get; set; }

        public (int Pass, int Fail, int EnvError, int Inconclusive) Counts { get; set; }

        /// <summary>The scenario-level cause, when the stream carried one (#372).</summary>
        public string? Message { get; set; }

        public List<StepModel> Steps { get; } = new();
    }

    private sealed class StepModel
    {
        public StepModel(string stepId) => StepId = stepId;

        public string StepId { get; }

        public string? Verdict { get; set; }

        public long? DurationMs { get; set; }

        public List<AttemptRow> Attempts { get; } = new();

        /// <summary>Why the step is Inconclusive, if known (see <see cref="InconclusiveReason"/>).</summary>
        public string? Reason { get; set; }

        /// <summary>The provider diff for this step, if any (see <see cref="ComputeStepDiff"/>).</summary>
        public string? Diff { get; set; }

        /// <summary>
        /// Whether the step-completed line the provenance rows were read from carried a
        /// non-empty <c>captured</c> or <c>substitutions</c> array — the condition for
        /// drawing the provenance section.
        /// </summary>
        public bool HasProvenance { get; set; }

        public List<CaptureRow> Captures { get; } = new();

        public List<SubstitutionRow> Substitutions { get; } = new();
    }

    private sealed record AttemptRow(int Attempt, long? TMs, string? Outcome, string ObservationSummary);

    private sealed record CaptureRow(string Name, string Path, bool Matched);

    private sealed record SubstitutionRow(string Placeholder, bool SecretDerived, string? OriginStepId);

    private sealed record EnvironmentErrorRow(string ResourceName, string ErrorKind, string? RegistryHost, string? Detail);

    private sealed class EnvelopeRow
    {
        public EnvelopeRow(string scenarioId, string? envSchemaVersion)
        {
            ScenarioId = scenarioId;
            EnvSchemaVersion = envSchemaVersion;
        }

        public string ScenarioId { get; }

        public string? EnvSchemaVersion { get; }

        public List<SecretReferenceRow> SecretReferences { get; } = new();

        public List<FixtureRow> Fixtures { get; } = new();

        public string? EngineVersion { get; set; }

        /// <summary><see langword="null"/> when the line has no <c>providers</c> array.</summary>
        public List<ProviderRow>? Providers { get; set; }

        /// <summary><see langword="null"/> when the line has no <c>images</c> array.</summary>
        public List<ImageRow>? Images { get; set; }
    }

    private sealed record SecretReferenceRow(string Source, string ReferenceHash);

    private sealed record FixtureRow(string Reference, string ContentHash);

    private sealed record ProviderRow(string Kind, string Version);

    private sealed record ImageRow(string Reference, string Digest);
}
