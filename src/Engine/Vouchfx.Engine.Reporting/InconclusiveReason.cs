// The sentence a report prints for an Inconclusive step whose observation carries a reason code
// the engine writes. Shared by the three renderers so that their wording cannot drift apart.
//
// SECRET SAFETY (§17): an observation may hold captured data, so nothing in it is printed unless
// this file names it. The output is fixed text, one of the five codes below, and the single step
// id or integer that code carries. Every other observation gives null and stays unprinted.

using System.Globalization;
using System.Text.Json;
using Vouchfx.Engine.Abstractions.Events;

namespace Vouchfx.Engine.Reporting;

/// <summary>
/// Turns the observation of an Inconclusive step into a fixed sentence for a report.
/// </summary>
internal static class InconclusiveReason
{
    /// <summary>
    /// Returns the sentence for a <c>step-completed</c> line, or <see langword="null"/> when the
    /// verdict is not <c>INCONCLUSIVE</c> or the observation carries no known reason code.
    /// </summary>
    /// <remarks>
    /// The text is not escaped: a step id comes from the stream, so each renderer applies its
    /// own escaping. A value that cannot be decoded throws, by design: every call runs inside a
    /// renderer's per-line try, which counts the line (issue #588).
    /// </remarks>
    public static string? Describe(string? verdict, EventEnvelope envelope)
    {
        if (!string.Equals(verdict, "INCONCLUSIVE", StringComparison.Ordinal)
            || envelope.Extra is null
            || !envelope.Extra.TryGetValue("observation", out var observation)
            || observation.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return GetString(observation, "reason") switch
        {
            "step-timeout" => GetInteger(observation, "timeoutMs") is { } timeoutMs
                ? $"the step did not finish within its {timeoutMs} ms timeout [step-timeout]"
                : "the step did not finish within its timeout [step-timeout]",
            "retry-timeout" =>
                $"the retry window ended before the step passed{Attempts(observation)} [retry-timeout]",
            "retry-exhausted" =>
                $"the retry limit was reached before the step passed{Attempts(observation)} [retry-exhausted]",
            "upstream-capture-unmet" =>
                $"depends on a value that {Step(observation, "originStepId")} did not capture [upstream-capture-unmet]",
            "upstream-step-failed" =>
                $"not run because {Step(observation, "failedStepId")} failed [upstream-step-failed]",
            _ => null,
        };
    }

    private static string Attempts(JsonElement observation)
        => GetInteger(observation, "attempts") is { } attempts ? $" (attempts: {attempts})" : string.Empty;

    private static string Step(JsonElement observation, string propertyName)
        => GetString(observation, propertyName) is { Length: > 0 } stepId ? $"step '{stepId}'" : "an earlier step";

    private static string? GetString(JsonElement observation, string propertyName)
        => observation.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>The property as invariant-culture text, or null when it is not an integer.</summary>
    private static string? GetInteger(JsonElement observation, string propertyName)
        => observation.TryGetProperty(propertyName, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var number)
                ? number.ToString(CultureInfo.InvariantCulture)
                : null;
}
