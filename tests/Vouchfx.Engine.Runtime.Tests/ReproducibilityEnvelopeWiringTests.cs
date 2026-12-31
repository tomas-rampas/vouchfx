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
            Assert.Equal(HostProviderRegistry.EngineVersion, envelope.EngineVersion);
            Assert.Equal(
                s_registry.All
                    .Select(p => new ProviderVersionRecord($"{p.Kind.Family}.{p.Kind.Provider}", p.Metadata.Version))
                    .OrderBy(p => p.Kind, StringComparer.Ordinal),
                envelope.Providers);
            Assert.Equal(images, envelope.Images);
        }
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

    private static async Task<ReproducibilityEnvelopeEvent[]> RunAsync(
        IReadOnlyList<ContainerImageDigest> images, string? secretReference = null)
    {
        const string yaml = """
            environment:
              source: { driver: envelope-wiring, config: unused.fixture }
            steps:
              - id: touch
                type: script.csharp
                code: |
                  Vars["touched"] = true;
            """;

        var directory = Directory.CreateTempSubdirectory("vouchfx-envelope-wiring-").FullName;
        try
        {
            var events = Path.Combine(directory, "events.jsonl");
            var live = Path.Combine(directory, "live.jsonl");
            var output = new StringWriter();
            var result = await ScenarioRunner.RunSuiteAsync(
                new[] { AstBuilder.Build(YamlDocumentParser.Parse(yaml), s_registry) },
                s_scenarioNames, new[] { yaml }, s_providers, "unused-host", output, seedBaseDirectory: directory,
                eventsReportPath: events, eventsStreamPath: live,
                environmentDrivers: new EnvironmentDriverRegistry(new[] { new ImageDriver(images, secretReference) }));
            Assert.True(result.Verdict == Verdict.Pass, output.ToString());

            return new[] { await ReadEnvelopeAsync(events), await ReadEnvelopeAsync(live) };
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<ReproducibilityEnvelopeEvent> ReadEnvelopeAsync(string path) =>
        EventStreamJson.FromLine<ReproducibilityEnvelopeEvent>(Assert.Single(
            await File.ReadAllLinesAsync(path),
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
