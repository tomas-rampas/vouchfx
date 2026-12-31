using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Vouchfx.Engine.Abstractions.Secrets;
using Vouchfx.Engine.Authoring.Ast;

namespace Vouchfx.Engine.Runtime;

/// <summary>
/// Finds each placeholder that names something the suite declares, in a field whose resolver
/// cannot match that name. The resolver would not replace such text with the declared value, and
/// would give no warning.
/// </summary>
/// <remarks>
/// The walk compares with the declared names and does not look for particular characters: the
/// schema accepts almost any name, and brace text that names nothing declared is ordinary text.
/// </remarks>
internal static class UnsubstitutablePlaceholders
{
    /// <summary>
    /// One message for each distinct combination of step, field and name, in step order, then
    /// field order, then declaration order.
    /// </summary>
    /// <param name="ast">The parsed scenario.</param>
    /// <param name="hostResources">
    /// The pipeline's host resources, which give the listener and receiver names; empty when the
    /// pipeline refused the scenario.
    /// </param>
    internal static IReadOnlyList<string> Collect(
        ScenarioAst ast, IReadOnlyList<HostResourcePlanEntry> hostResources)
    {
        var declared = DeclaredNames(ast, hostResources);
        if (declared.Count == 0) return Array.Empty<string>();

        var messages = new List<string>();
        foreach (var node in ast.Steps)
        {
            var reported = new HashSet<(string Location, string Name)>();
            foreach (var field in StepTemplateCensus.CollectSubstituted(node).Fields)
            {
                var pattern = ProviderPipeline.PlaceholderPatternFor(node, field.Location);
                var segments = OutsideSecretReferences(field.Text);
                foreach (var (name, remedy) in declared)
                {
                    var placeholder = "{" + name + "}";
                    if (!segments.Any(segment => segment.Contains(placeholder, StringComparison.Ordinal))
                        || MatchesWhole(pattern, placeholder)
                        || !reported.Add((field.Location, name)))
                    {
                        continue;
                    }

                    messages.Add(
                        $"step '{Printable(node.Id)}': the placeholder '{{{Printable(name)}}}' cannot be substituted in "
                        + $"this field and would not be replaced by its value. {remedy}: use only letters, "
                        + $"digits and underscores, and do not start with a digit (field '{field.Location}')");
                }
            }
        }

        return messages;
    }

    /// <summary>Every declared name, whatever the step order, with what the author must rename.</summary>
    private static List<KeyValuePair<string, string>> DeclaredNames(
        ScenarioAst ast, IReadOnlyList<HostResourcePlanEntry> hostResources)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var names = new List<KeyValuePair<string, string>>();
        void Declare(string name, string remedy)
        {
            // An empty name is valid in the schema, and '{}' is ordinary JSON.
            if (name.Length > 0 && seen.Add(name)) names.Add(new(name, remedy));
        }

        foreach (var name in ast.Variables.Keys)
            Declare(name, $"Rename the variable '{Printable(name)}'");
        foreach (var name in ast.Steps.SelectMany(step => step.Capture.Keys))
            Declare(name, $"Rename the capture '{Printable(name)}'");
        foreach (var requirement in hostResources.Select(entry => entry.Requirement))
        {
            if (requirement.Kind is not (ScenarioRunner.WebhookListenerKind or ScenarioRunner.OtlpReceiverKind))
                continue;
            var remedy = $"Rename the listener or receiver '{Printable(requirement.VarName)}'";
            Declare(requirement.VarName, remedy);
            Declare(requirement.VarName + ScenarioRunner.ContainerVarSuffix, remedy);
        }

        return names;
    }

    /// <summary>
    /// The parts of <paramref name="text"/> outside its complete secret references. Brace text
    /// inside a reference belongs to the secret's path.
    /// </summary>
    private static string[] OutsideSecretReferences(string text)
    {
        var references = SecretReference.FindAll(text);
        return references.Count == 0
            ? new[] { text }
            : text.Split(references.Select(reference => reference.Raw).ToArray(), StringSplitOptions.None);
    }

    /// <summary>
    /// The text with each control, line-separator, paragraph-separator and format character shown
    /// as an escape, so that authored text cannot break or reorder a line of output.
    /// </summary>
    private static string Printable(string text)
    {
        var printable = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var length = char.IsSurrogatePair(text, index) ? 2 : 1;
            if (NeedsEscape(text, index))
            {
                foreach (var unit in text.AsSpan(index, length))
                    printable.Append("\\u").Append(((int)unit).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                printable.Append(text, index, length);
            }

            index += length - 1;
        }

        return printable.ToString();
    }

    /// <summary>Classifies the whole code point at <paramref name="index"/>, not one half of a pair.</summary>
    private static bool NeedsEscape(string text, int index) =>
        char.IsControl(text, index)
        || CharUnicodeInfo.GetUnicodeCategory(text, index)
            is UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator
            or UnicodeCategory.Format;

    private static bool MatchesWhole(Regex pattern, string placeholder)
    {
        var match = pattern.Match(placeholder);
        return match.Success && match.Index == 0 && match.Length == placeholder.Length;
    }
}
