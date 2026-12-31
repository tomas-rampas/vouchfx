using Vouchfx.Engine.Authoring.Model;
using Xunit;

namespace Vouchfx.Engine.Orchestration.Tests;

/// <summary>
/// The image digest lookup against real containers: the container id and image name Aspire reports,
/// and the output of the real container CLI.
/// </summary>
public sealed class ImageDigestResolutionDockerTests
{
    [Fact]
    [Trait("requires", "docker")]
    public async Task TagOnlyImage_IsRecordedWithItsRegistryDigest()
    {
        // Aspire's own Redis image: tag only, and already used by the Docker tests.
        var environment = new EnvironmentSpec(
            Services: null,
            Dependencies: new Dictionary<string, DependencySpec>
            {
                ["cache"] = new DependencySpec(Type: "redis", Version: null, Extra: null),
            },
            Seed: null,
            ImageRegistry: null,
            ImagePullPolicy: null);

        await using var suite = await SuiteTopology.StartAsync(
            environment,
            appHostAssemblyName: "Vouchfx.Engine.Orchestration.Tests",
            startupTimeout: TimeSpan.FromSeconds(120));

        var image = Assert.Single(suite.ImageDigests);
        Assert.Matches("^docker\\.io/library/redis:[^@]+$", image.Reference);
        Assert.Matches("^sha256:[a-f0-9]{64}$", image.Digest);
    }
}
