using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Vouchfx.Cli;
using Vouchfx.Sdk;
using Vouchfx.TestSupport;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Vouchfx.Cli.Tests;

/// <summary>
/// External providers must be built against the YamlDotNet major the CLI ships: its types are part of the
/// provider contract.
/// </summary>
public sealed class YamlDotNetContractProviderTests
{
    private const string RebuildAdvice = "Rebuild the provider against Vouchfx.Sdk 1.5.0 or later.";

    private static readonly Assembly s_hostYaml = typeof(YamlNode).Assembly;

    private static int HostMajor => s_hostYaml.GetName().Version!.Major;

    [Theory]
    [InlineData(false)] // only references YamlDotNet 16
    [InlineData(true)]  // also ships its own YamlDotNet 16
    public void Provider_built_against_an_older_yamldotnet_major_is_refused_at_load(bool shipsOwnCopy)
    {
        var directory = ProviderDirectoryTests.Temp();
        var provider = CompileForgedProvider(directory, new Version(16, 0, 0, 0), shipsOwnCopy);

        var failure = Assert.Throws<ProviderLoadException>(() => ProviderDirectoryScanner.Load(new[] { directory }));

        AssertRebuildRefusal(failure.Message, shipsOwnCopy);
        Assert.False(ProviderDirectoryScanner.CreateHostCompatibilityCheck()(directory));
        Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(), assembly => !assembly.IsDynamic && assembly.Location == provider);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cli_refuses_an_older_yamldotnet_provider_as_an_environment_error(bool shipsOwnCopy)
    {
        var directory = ProviderDirectoryTests.Temp();
        CompileForgedProvider(directory, new Version(16, 0, 0, 0), shipsOwnCopy);

        var (exit, error) = await RunCli("list", "--providers", directory, "--no-default-providers");

        Assert.Equal(ExitCodes.EnvironmentError, exit);
        Assert.Equal(3, exit);
        AssertRebuildRefusal(error, shipsOwnCopy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Install_preparation_refuses_an_older_yamldotnet_provider(bool shipsOwnCopy)
    {
        var directory = ProviderDirectoryTests.Temp();
        CompileForgedProvider(directory, new Version(16, 0, 0, 0), shipsOwnCopy);

        var failure = Assert.Throws<ProviderLoadException>(() =>
            ProviderDirectoryScanner.PrepareInstallation(directory, Array.Empty<string>()));

        AssertRebuildRefusal(failure.Message, shipsOwnCopy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Provider_built_against_a_newer_yamldotnet_major_is_refused_without_the_rebuild_advice(bool shipsOwnCopy)
    {
        var directory = ProviderDirectoryTests.Temp();
        var newer = new Version(HostMajor + 1, 0, 0, 0);
        CompileForgedProvider(directory, newer, shipsOwnCopy);

        var failure = Assert.Throws<ProviderLoadException>(() => ProviderDirectoryScanner.Load(new[] { directory }));

        Assert.Contains("YamlDotNet", failure.Message);
        Assert.Contains(newer.ToString(), failure.Message);
        Assert.Contains(s_hostYaml.GetName().Version!.ToString(), failure.Message);
        Assert.Contains($"This engine ships YamlDotNet major {HostMajor}; build the provider against the Vouchfx.Sdk release", failure.Message);
        Assert.DoesNotContain("1.5.0 or later", failure.Message);
        Assert.False(ProviderDirectoryScanner.CreateHostCompatibilityCheck()(directory));
    }

    // A self-contained build classifies every bundled assembly as shared-framework, which admits lower versions.
    // The static classification cannot be faked in one test host, so both values are passed in.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Yamldotnet_rule_does_not_depend_on_the_shared_framework_classification(bool hostIsSharedFramework)
    {
        var host = s_hostYaml.GetName();
        AssemblyName At(int major, string? name = null)
        {
            var requested = new AssemblyName { Name = name ?? host.Name, Version = new Version(major, 0, 0, 0) };
            requested.SetPublicKeyToken(host.GetPublicKeyToken());
            return requested;
        }

        Assert.False(ProviderDirectoryScanner.CompatibleHost(At(16), host, hostIsSharedFramework));
        Assert.False(ProviderDirectoryScanner.CompatibleHost(At(16, "yamldotnet"), host, hostIsSharedFramework));
        Assert.False(ProviderDirectoryScanner.CompatibleHost(At(HostMajor + 1), host, hostIsSharedFramework));
        Assert.True(ProviderDirectoryScanner.CompatibleHost(At(HostMajor), host, hostIsSharedFramework));
        var unsigned = new AssemblyName { Name = host.Name, Version = host.Version };
        Assert.False(ProviderDirectoryScanner.CompatibleHost(unsigned, host, hostIsSharedFramework));

        // Any other assembly still gets same-or-lower when classified as shared-framework.
        var other = At(HostMajor, "Other.Library");
        Assert.Equal(hostIsSharedFramework, ProviderDirectoryScanner.CompatibleHost(At(HostMajor - 1, "Other.Library"), other, hostIsSharedFramework));
    }

    // Only the major counts: a request above the host's version on the same major is admitted, which neither the
    // exact-identity rule nor the shared-framework rule would do.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Same_yamldotnet_major_with_a_later_version_than_the_host_is_admitted(bool hostIsSharedFramework)
    {
        var identity = s_hostYaml.GetName();
        AssemblyName At(Version version)
        {
            var name = new AssemblyName { Name = identity.Name, Version = version };
            name.SetPublicKeyToken(identity.GetPublicKeyToken());
            return name;
        }

        Assert.True(ProviderDirectoryScanner.CompatibleHost(
            At(new Version(18, 1, 0, 0)), At(new Version(18, 0, 0, 0)), hostIsSharedFramework));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unsigned_yamldotnet_on_the_hosts_major_is_refused_without_added_advice(bool shipsOwnCopy)
    {
        var directory = ProviderDirectoryTests.Temp();
        CompileForgedProvider(directory, new Version(HostMajor, 0, 0, 0), shipsOwnCopy, signed: false);

        var failure = Assert.Throws<ProviderLoadException>(() => ProviderDirectoryScanner.Load(new[] { directory }));

        Assert.Contains(shipsOwnCopy ? "Provider assembly conflict" : "conflicting with host", failure.Message);
        Assert.Contains("YamlDotNet", failure.Message);
        Assert.Contains("PublicKeyToken=null", failure.Message);
        Assert.DoesNotContain(RebuildAdvice, failure.Message);
        Assert.DoesNotContain("This engine ships YamlDotNet major", failure.Message);
        Assert.False(ProviderDirectoryScanner.CreateHostCompatibilityCheck()(directory));
    }

    [Fact]
    public void Provider_built_against_the_hosts_yamldotnet_is_admitted()
    {
        var directory = ProviderDirectoryTests.Temp();
        var name = "Provider" + Guid.NewGuid().ToString("N");
        Emit(Path.Combine(directory, name + ".dll"), name, $$"""
            using Vouchfx.Sdk;
            using YamlDotNet.RepresentationModel;
            namespace Community.{{name}};
            public sealed record Model(string NodeType) : IStepModel;
            [StepProvider]
            public sealed class Probe : IStepProvider, IStepBinder<Model> {
                public StepKindId Kind => new("probe", "{{name}}");
                public ProviderMetadata Metadata => new("1.0.0", "1.0.0", "Apache-2.0", new[] { "test" });
                public JsonSchemaFragment SchemaFragment => new("{}");
                public Model Bind(YamlNode node, IBindingContext ctx) => new(node.NodeType.ToString());
            }
            """, PlatformReferences().Append(PlatformMetadataReferences.Get(s_hostYaml.Location))
                .Append(PlatformMetadataReferences.Get(typeof(IStepProvider).Assembly.Location)));

        Assert.True(ProviderDirectoryScanner.CreateHostCompatibilityCheck()(directory));
        var assembly = Assert.Single(ProviderDirectoryScanner.Load(new[] { directory }));

        Assert.Contains(assembly.GetReferencedAssemblies(), reference => reference.Name == "YamlDotNet" && reference.Version!.Major == HostMajor);
        var probe = assembly.GetType($"Community.{name}.Probe", throwOnError: true)!;
        var model = probe.GetMethod("Bind")!.Invoke(Activator.CreateInstance(probe), new object?[] { new YamlMappingNode(), null });
        Assert.Contains("Mapping", model!.ToString());
    }

    private static void AssertRebuildRefusal(string message, bool shipsOwnCopy)
    {
        Assert.Contains(shipsOwnCopy ? "Provider assembly conflict" : "conflicting with host", message);
        Assert.Contains("YamlDotNet", message);
        Assert.Contains("16.0.0.0", message);
        Assert.Contains("18.0.0.0", message);
        Assert.Contains(RebuildAdvice, message);
    }

    // A [StepProvider] compiled against a stand-in YamlDotNet of the given version that carries the real public key,
    // so only the version differs from the host's, or no key at all when unsigned. The stand-in is optionally left
    // beside the provider.
    private static string CompileForgedProvider(string directory, Version version, bool shipsOwnCopy, bool signed = true)
    {
        var identity = s_hostYaml.GetName();
        var standInDirectory = shipsOwnCopy ? directory : ProviderDirectoryTests.Temp();
        var standIn = Path.Combine(standInDirectory, identity.Name + ".dll");
        Emit(standIn, identity.Name!,
            $"[assembly: System.Reflection.AssemblyVersion(\"{version}\")] namespace YamlDotNet.RepresentationModel {{ public class YamlNode {{ }} }}",
            PlatformReferences(),
            signed
                ? new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                    .WithCryptoPublicKey(identity.GetPublicKey()!.ToImmutableArray()).WithDelaySign(true)
                : null);
        var name = "Provider" + Guid.NewGuid().ToString("N");
        var provider = Path.Combine(directory, name + ".dll");
        Emit(provider, name, $$"""
            using Vouchfx.Sdk;
            namespace Community.{{name}};
            [StepProvider]
            public sealed class Probe : IStepProvider {
                public StepKindId Kind => new("probe", "{{name}}");
                public ProviderMetadata Metadata => new("1.0.0", "1.0.0", "Apache-2.0", new[] { "test" });
                public YamlDotNet.RepresentationModel.YamlNode? Node { get; set; }
            }
            """, PlatformReferences().Append(MetadataReference.CreateFromFile(standIn))
                .Append(PlatformMetadataReferences.Get(typeof(IStepProvider).Assembly.Location)));
        return provider;
    }

    // The platform list without the two assemblies each fixture chooses for itself.
    private static IEnumerable<MetadataReference> PlatformReferences() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => Path.GetFileNameWithoutExtension(path) is not ("YamlDotNet" or "Vouchfx.Sdk"))
            .Select(PlatformMetadataReferences.Get);

    private static void Emit(string path, string name, string source, IEnumerable<MetadataReference> references,
        CSharpCompilationOptions? options = null)
    {
        var compilation = CSharpCompilation.Create(name, new[] { CSharpSyntaxTree.ParseText(source) }, references,
            options ?? new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var result = compilation.Emit(path);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }

    private static async Task<(int Exit, string Error)> RunCli(params string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(typeof(ProvidersCommand).Assembly.Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment.Remove("VOUCHFX_PROVIDERS");
        using var process = System.Diagnostics.Process.Start(start)!;
        using var capture = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(capture.Token);
            var error = process.StandardError.ReadToEndAsync(capture.Token);
            await process.WaitForExitAsync(capture.Token);
            await output;
            return (process.ExitCode, await error);
        }
        finally
        {
            ChildProcess.KillTreeQuietly(process);
        }
    }
}
