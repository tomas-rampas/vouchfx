using System.Xml.Linq;
using Vouchfx.TestSupport;
using Xunit;
using Xunit.Abstractions;

namespace Vouchfx.Engine.Compilation.Tests;

/// <summary>
/// Fails when the provider contract libraries or the two example provider templates stop
/// following the single contract framework property, or when that property or the
/// repository-wide default moves off <c>net10.0</c>.
/// </summary>
/// <remarks>
/// <para>
/// From 1.5.0 the repository baseline is .NET 10, and the five published contract libraries
/// (<c>Vouchfx.Sdk</c>, <c>Vouchfx.Sdk.Testing</c>, <c>Vouchfx.Engine.Abstractions</c>,
/// <c>.Authoring</c> and <c>.Compilation</c>) and the two provider templates
/// (<c>Example.Steps.Echo</c> and <c>Example.Steps.Hello</c>) target <c>net10.0</c>. They all take
/// <c>VouchfxProviderContractTargetFramework</c> from the root <c>Directory.Build.props</c>, so the
/// decision lives in one place. A <c>net8.0</c> target does not itself stop a provider loading in
/// the .NET 10 host, but the contract is a separate matter: a provider with a binder built against
/// <c>Vouchfx.Sdk</c> 1.4.0 or earlier (or 1.5.0-rc.1) references YamlDotNet 16, is refused by
/// engine 1.5.0 and must be rebuilt against <c>Vouchfx.Sdk</c> 1.5.0. This guard pins the property
/// and the projects that use it, so a project cannot drift to another framework unnoticed.
/// </para>
/// <para>
/// This is a bounded text check over MSBuild XML. It reads the root <c>Directory.Build.props</c>,
/// the <c>Directory.Build.props</c> files under <c>src</c>, <c>tests</c> and <c>examples</c> that
/// exist, and the seven named project files. It does not evaluate MSBuild properties or imports,
/// so a project must spell its framework as <c>$(VouchfxProviderContractTargetFramework)</c> or
/// literally as <c>net10.0</c>, must not redefine the contract property, and must not put a
/// <c>Condition</c> on its <c>TargetFramework</c> element or the enclosing property group.
/// Overrides made elsewhere, such as in other imported files, command-line properties or
/// environment variables, are not detected. Missing project files and a missing property fail the
/// test, so a moved project cannot make the guard pass without checking anything.
/// </para>
/// </remarks>
public sealed class ProviderContractTargetFrameworkGuardTests
{
    private const string BuildPropsName = "Directory.Build.props";

    private const string ContractPropertyName = "VouchfxProviderContractTargetFramework";

    private const string ContractFramework = "net10.0";

    private const string DefaultFramework = "net10.0";

    private const string ContractPropertyReference = "$(" + ContractPropertyName + ")";

    private const string WhyHint =
        "From 1.5.0 the provider contract libraries and the example provider templates follow the "
        + "repository baseline (net10.0) through one property in the root Directory.Build.props.";

    private static readonly string[] ContractProjects =
    {
        "src/Sdk/Vouchfx.Sdk/Vouchfx.Sdk.csproj",
        "src/Sdk/Vouchfx.Sdk.Testing/Vouchfx.Sdk.Testing.csproj",
        "src/Engine/Vouchfx.Engine.Abstractions/Vouchfx.Engine.Abstractions.csproj",
        "src/Engine/Vouchfx.Engine.Authoring/Vouchfx.Engine.Authoring.csproj",
        "src/Engine/Vouchfx.Engine.Compilation/Vouchfx.Engine.Compilation.csproj",
        "examples/Example.Steps.Echo/Example.Steps.Echo.csproj",
        "examples/Example.Steps.Hello/Example.Steps.Hello.csproj",
    };

    private static readonly string[] IntermediateBuildProps =
    {
        "src/Directory.Build.props",
        "tests/Directory.Build.props",
        "examples/Directory.Build.props",
    };

    private readonly ITestOutputHelper _output;

    public ProviderContractTargetFrameworkGuardTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void GivenRootBuildProps_WhenTheContractPropertyIsRead_ThenItIsExactlyNet10()
    {
        var values = PropertyValues(LoadBuildProps(), ContractPropertyName);
        _output.WriteLine($"{ContractPropertyName}: [{string.Join(", ", values)}]");

        Assert.True(
            values.Count == 1,
            $"{BuildPropsName} must define {ContractPropertyName} exactly once, found {values.Count}. {WhyHint}");
        Assert.True(
            string.Equals(values[0], ContractFramework, StringComparison.Ordinal),
            $"{BuildPropsName} sets {ContractPropertyName} to '{values[0]}', but it must be '{ContractFramework}'. "
            + $"{WhyHint} Restore '{ContractFramework}'.");
    }

    [Fact]
    public void GivenRootBuildProps_WhenTheDefaultTargetFrameworkIsRead_ThenItIsNet10()
    {
        var values = PropertyValues(LoadBuildProps(), "TargetFramework");
        _output.WriteLine($"TargetFramework: [{string.Join(", ", values)}]");

        Assert.True(
            values.Count == 1,
            $"{BuildPropsName} must define the repository-wide default TargetFramework exactly once, found {values.Count}.");
        Assert.True(
            string.Equals(values[0], DefaultFramework, StringComparison.Ordinal),
            $"{BuildPropsName} sets the repository-wide default TargetFramework to '{values[0]}', but the engine, "
            + $"providers, CLI and tests target '{DefaultFramework}'. The projects using {ContractPropertyName} "
            + $"follow the same baseline.");
    }

    [Fact]
    public void GivenIntermediateBuildProps_WhenTheyAreRead_ThenNoneRedefinesTheContractProperty()
    {
        var root = RepoRoot.Resolve();
        var failures = new List<string>();

        foreach (var relative in IntermediateBuildProps)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                _output.WriteLine($"{relative}: not present");
                continue;
            }

            var values = PropertyValues(XDocument.Load(path), ContractPropertyName);
            _output.WriteLine($"{relative}: {ContractPropertyName}=[{string.Join(", ", values)}]");
            if (values.Count != 0)
            {
                failures.Add($"{relative}: defines {ContractPropertyName} as '{string.Join(", ", values)}', which can override "
                    + $"the root value. Remove it; {BuildPropsName} at the repository root is the only place that sets it.");
            }
        }

        Assert.True(
            failures.Count == 0,
            $"{ContractPropertyName} must be set only in the root {BuildPropsName}. {WhyHint} Found: [{string.Join("; ", failures)}].");
    }

    [Fact]
    public void GivenContractProjects_WhenTheirTargetFrameworkIsRead_ThenEachUsesTheNet10ContractFramework()
    {
        var root = RepoRoot.Resolve();
        var failures = new List<string>();
        var checkedProjects = 0;

        foreach (var relative in ContractProjects)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                failures.Add($"{relative}: not found. Update {nameof(ProviderContractTargetFrameworkGuardTests)} "
                    + "if the project moved; do not drop it from the list.");
                continue;
            }

            var document = XDocument.Load(path);
            var single = PropertyValues(document, "TargetFramework");
            var multiple = PropertyValues(document, "TargetFrameworks");
            var redefined = PropertyValues(document, ContractPropertyName);
            _output.WriteLine($"{relative}: TargetFramework=[{string.Join(", ", single)}] TargetFrameworks=[{string.Join(", ", multiple)}]");

            if (multiple.Count != 0)
            {
                failures.Add($"{relative}: sets TargetFrameworks, which overrides the single net10.0 target. Remove it.");
            }

            if (redefined.Count != 0)
            {
                failures.Add($"{relative}: defines {ContractPropertyName} as '{string.Join(", ", redefined)}', which can override "
                    + $"the root value. Remove it; only {BuildPropsName} at the repository root may set it.");
            }

            foreach (var element in PropertyElements(document, "TargetFramework").Where(HasCondition))
            {
                failures.Add($"{relative}: the TargetFramework element '{element.Value.Trim()}' or its PropertyGroup has a Condition, "
                    + $"so the net10.0 target may not apply. Remove the Condition and keep <TargetFramework>{ContractPropertyReference}</TargetFramework> unconditional.");
            }

            if (single.Count == 0)
            {
                failures.Add($"{relative}: sets no TargetFramework, so it inherits {DefaultFramework} from {BuildPropsName}. "
                    + $"Set <TargetFramework>{ContractPropertyReference}</TargetFramework>.");
            }

            foreach (var value in single.Where(v => v is not ContractPropertyReference and not ContractFramework))
            {
                failures.Add($"{relative}: TargetFramework is '{value}'. "
                    + $"Set <TargetFramework>{ContractPropertyReference}</TargetFramework>.");
            }

            checkedProjects++;
        }

        Assert.True(
            failures.Count == 0,
            $"Provider contract projects must target {ContractFramework}. {WhyHint} Found: [{string.Join("; ", failures)}].");
        Assert.Equal(ContractProjects.Length, checkedProjects);
    }

    private static XDocument LoadBuildProps() =>
        XDocument.Load(Path.Combine(RepoRoot.Resolve(), BuildPropsName));

    private static List<string> PropertyValues(XDocument document, string localName) =>
        PropertyElements(document, localName).Select(e => e.Value.Trim()).ToList();

    private static List<XElement> PropertyElements(XDocument document, string localName) =>
        document
            .Descendants()
            .Where(e => string.Equals(e.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase))
            .Where(e => e.Parent is { } parent && string.Equals(parent.Name.LocalName, "PropertyGroup", StringComparison.OrdinalIgnoreCase))
            .ToList();

    private static bool HasCondition(XElement element) =>
        element.Attributes().Any(a => string.Equals(a.Name.LocalName, "Condition", StringComparison.OrdinalIgnoreCase))
        || (element.Parent?.Attributes().Any(a => string.Equals(a.Name.LocalName, "Condition", StringComparison.OrdinalIgnoreCase)) ?? false);
}
