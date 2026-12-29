using System.Text.RegularExpressions;
using Vouchfx.TestSupport;
using Xunit;

namespace Vouchfx.Cli.Tests;

/// <summary>
/// The CI recipes build the engine at the ref the caller pins. An advisory published after a pinned
/// release must be reported by the build without stopping it, and the audit itself must stay on.
/// </summary>
public sealed class CiRecipeAuditTests
{
    private static readonly string[] RecipePaths =
    {
        ".github/workflows/vouchfx-run.yml",
        "ci/gitlab/vouchfx-run.gitlab-ci.yml",
    };

    private static readonly string[] AuditFindingCodes = { "NU1901", "NU1902", "NU1903", "NU1904" };

    private static readonly Regex DotnetBuild = new(@"\bdotnet\s+build\b", RegexOptions.CultureInvariant);

    private static readonly Regex WarningsNotAsErrors = new(
        @"(?<!\S)-p:WarningsNotAsErrors=(?<value>\S*)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex AuditTurnedOff = new(
        @"NuGetAudit[""']?\s*[=:]\s*[""']?false",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    [Fact]
    public void Both_recipes_report_audit_findings_as_warnings_for_the_pinned_build()
    {
        foreach (var path in RecipePaths)
        {
            var builds = CliBuildCommands(ReadRecipe(path));
            Assert.True(builds.Count == 1, $"{path} must build the CLI exactly once. Found: [{string.Join(" | ", builds)}].");

            var settings = WarningsNotAsErrors.Matches(builds[0]);
            Assert.True(
                settings.Count == 1,
                $"{path} must pass -p:WarningsNotAsErrors once to its CLI build, so that an advisory in the pinned release "
                + $"does not stop it. Command: {builds[0]}");

            var value = settings[0].Groups["value"].Value;
            Assert.DoesNotContain(";", value, StringComparison.Ordinal);
            Assert.Equal(AuditFindingCodes, Uri.UnescapeDataString(value).Split(';').Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void Neither_recipe_disables_the_audit()
    {
        foreach (var path in RecipePaths)
        {
            Assert.False(TurnsAuditOff(ReadRecipe(path)), $"{path} must not turn the NuGet audit off.");
        }
    }

    [Theory]
    [InlineData("dotnet build -p:NuGetAudit=false", true)]
    [InlineData("dotnet build -p:nugetaudit=FALSE", true)]
    [InlineData("dotnet build -p:NuGet%41udit=%66alse", true)]
    [InlineData("NuGetAudit: false", true)]
    [InlineData("NuGetAudit: \"false\"", true)]
    [InlineData("dotnet build -p:NuGetAudit=true", false)]
    [InlineData("dotnet build -c Release", false)]
    public void Setting_the_audit_to_false_is_recognised_in_each_listed_form(string text, bool expected)
    {
        Assert.Equal(expected, TurnsAuditOff(text));
    }

    [Fact]
    public void Build_commands_are_found_across_continuation_lines_and_not_in_comments()
    {
        const string Text = "# dotnet build a/Vouchfx.Cli.csproj\n"
            + "dotnet build \"$D/Vouchfx.Cli.csproj\" \\\n  -c Release\n"
            + "run: dotnet build Vouchfx.Cli.csproj\n"
            + "dotnet run --project Vouchfx.Cli.csproj --no-build\n";

        Assert.Equal(
            new[] { "dotnet build \"$D/Vouchfx.Cli.csproj\" -c Release", "run: dotnet build Vouchfx.Cli.csproj" },
            CliBuildCommands(Text));
    }

    private static string ReadRecipe(string relativePath) =>
        File.ReadAllText(Path.Combine(RepoRoot.Resolve(), relativePath));

    private static bool TurnsAuditOff(string text) => AuditTurnedOff.IsMatch(Uri.UnescapeDataString(text));

    /// <summary>
    /// The commands that build the CLI project: comment lines are dropped, then lines that end in
    /// <c>\</c> are joined with the line that follows.
    /// </summary>
    private static List<string> CliBuildCommands(string text)
    {
        var code = text.ReplaceLineEndings("\n").Split('\n').Where(line => !line.TrimStart().StartsWith('#'));
        var joined = Regex.Replace(string.Join('\n', code), @"[ \t]*\\\n[ \t]*", " ");

        return joined.Split('\n')
            .Select(line => line.Trim())
            .Where(line => DotnetBuild.IsMatch(line) && line.Contains("Vouchfx.Cli.csproj", StringComparison.Ordinal))
            .ToList();
    }
}
