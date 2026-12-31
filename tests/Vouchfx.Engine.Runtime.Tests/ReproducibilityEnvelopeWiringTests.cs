using System.Reflection;
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Abstractions.Events;
using Vouchfx.Engine.Abstractions.Reproducibility;
using Vouchfx.Engine.Abstractions.Secrets;
using Vouchfx.Engine.Authoring;
using Vouchfx.Engine.Authoring.Model;
using Vouchfx.Engine.Orchestration;
using Vouchfx.Engine.Orchestration.Environments;
using Vouchfx.Sdk;
using Vouchfx.Steps.HttpRest;
using Vouchfx.Steps.Script.Csharp;
using Xunit;

namespace Vouchfx.Engine.Runtime.Tests;

/// <summary>
/// The engine version, provider list and image digests from a started topology to the archived and
/// live envelope lines, without Docker. The fake lease reaches the runner inside the engine's own
/// <c>PlannedTopologyLease</c>, so an unforwarded <see cref="IKeptTopology.ImageDigests"/> fails here.
/// </summary>
public sealed class ReproducibilityEnvelopeWiringTests
{
    private const string Yaml = """
        environment:
          source: { driver: envelope-wiring, config: unused.fixture }
        steps:
          - id: touch
            type: script.csharp
            code: |
              Vars["touched"] = true;
        """;

    private static readonly string[] s_scenarioNames = { "envelope-wiring" };
    private static readonly Assembly[] s_providers =
    {
        typeof(ScriptCsharpProvider).Assembly, typeof(HttpRestProvider).Assembly,
    };
    private static readonly StepKindRegistry s_registry = StepKindRegistry.BuildAndFreeze(s_providers);
    private static readonly string s_digest = "sha256:" + new string('c', 64);

    [Fact]
    public async Task RunSuite_ArchiveAndLiveEnvelope_CarryEngineVersionProvidersAndTheLeasesImages()
    {
        var images = new[] { new ContainerImageDigest("postgres:16", s_digest) };

        foreach (var envelope in await RunAsync(images))
        {
            AssertCarriesVersionsAndImages(images, envelope);
        }
    }

    /// <summary>The path a parallel run takes: each scenario starts and owns its topology.</summary>
    [Fact]
    public async Task RunScenarioOwningTopology_Envelope_CarriesEngineVersionProvidersAndTheLeasesImages()
    {
        var images = new[] { new ContainerImageDigest("postgres:16", s_digest) };

        var result = await ScenarioRunner.RunScenarioOwningTopologyAsync(
            s_registry, Yaml, "envelope-wiring", Array.Empty<SecurityDeclarationIdentity>(), "unused-host",
            new StringWriter(), null, null, CancellationToken.None,
            new EnvironmentDriverRegistry(new[] { new ImageDriver(images, null) }));

        Assert.Equal(Verdict.Pass, result.Verdict);
        AssertCarriesVersionsAndImages(images, SingleEnvelope(result.Buffer));
    }

    /// <summary>
    /// A Compose file can build an image reference from a value the engine resolved as a secret.
    /// The envelope must not carry that value.
    /// </summary>
    [Fact]
    public async Task RunSuite_ImageReferenceHoldingAResolvedSecret_IsRedacted()
    {
        const string secret = "envelope-secret-canary-91d4";
        var name = "VOUCHFX_ENVELOPE_IMAGE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, secret);
        try
        {
            var images = new[] { new ContainerImageDigest("registry.example/app:" + secret, s_digest) };

            foreach (var envelope in await RunAsync(images, "${secret:env/" + name + "}"))
            {
                var image = Assert.Single(envelope.Images!);
                Assert.Equal("registry.example/app:" + SecretString.RedactedMarker, image.Reference);
                Assert.Equal(s_digest, image.Digest);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    private static void AssertCarriesVersionsAndImages(
        IReadOnlyList<ContainerImageDigest> images, ReproducibilityEnvelopeEvent envelope)
    {
        Assert.Equal(HostProviderRegistry.EngineVersion, envelope.EngineVersion);
        Assert.Equal(
            s_registry.All
                .Select(p => new ProviderVersionRecord($"{p.Kind.Family}.{p.Kind.Provider}", p.Metadata.Version))
                .OrderBy(p => p.Kind, StringComparer.Ordinal),
            envelope.Providers);
        Assert.Equal(images, envelope.Images);
    }

    private static async Task<ReproducibilityEnvelopeEvent[]> RunAsync(
        IReadOnlyList<ContainerImageDigest> images, string? secretReference = null)
    {
        var directory = Directory.CreateTempSubdirectory("vouchfx-envelope-wiring-").FullName;
        try
        {
            var events = Path.Combine(directory, "events.jsonl");
            var live = Path.Combine(directory, "live.jsonl");
            var result = await ScenarioRunner.RunSuiteAsync(
                new[] { AstBuilder.Build(YamlDocumentParser.Parse(Yaml), s_registry) },
                s_scenarioNames, new[] { Yaml }, s_providers, "unused-host", new StringWriter(), seedBaseDirectory: directory,
                eventsReportPath: events, eventsStreamPath: live,
                environmentDrivers: new EnvironmentDriverRegistry(new[] { new ImageDriver(images, secretReference) }));
            Assert.Equal(Verdict.Pass, result.Verdict);

            return new[] { await ReadEnvelopeAsync(events), await ReadEnvelopeAsync(live) };
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<ReproducibilityEnvelopeEvent> ReadEnvelopeAsync(string path) =>
        SingleEnvelope(await File.ReadAllLinesAsync(path));

    private static ReproducibilityEnvelopeEvent SingleEnvelope(IEnumerable<string> lines) =>
        EventStreamJson.FromLine<ReproducibilityEnvelopeEvent>(Assert.Single(
            lines,
            line => EventStreamJson.FromLine(line).Type == EventTypes.ReproducibilityEnvelope));

    private sealed class ImageDriver : IEnvironmentDriver
    {
        private readonly IReadOnlyList<ContainerImageDigest> _images;
        private readonly string? _secretReference;

        internal ImageDriver(IReadOnlyList<ContainerImageDigest> images, string? secretReference)
        {
            _images = images;
            _secretReference = secretReference;
        }

        public string Id => "envelope-wiring";

        public EnvironmentPlan Bind(EnvironmentSourceSpec source, string suiteDirectory) => new(
            new EnvironmentDeclarations(new Dictionary<string, DeclaredServiceInfo>(), new Dictionary<string, string>()),
            "envelope-wiring", EnvironmentStatePolicy.Inline, (context, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (_secretReference is not null)
                {
                    _ = context.Secrets.Resolve(_secretReference);
                }

                return Task.FromResult<IKeptTopology>(new ImageTopology(_images));
            });
    }

    private sealed class ImageTopology : IKeptTopology
    {
        internal ImageTopology(IReadOnlyList<ContainerImageDigest> images) => ImageDigests = images;

        public IReadOnlyList<ContainerImageDigest> ImageDigests { get; }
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
