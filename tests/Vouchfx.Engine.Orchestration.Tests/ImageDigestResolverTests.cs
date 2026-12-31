using System.Text.Json;
using Vouchfx.Engine.Abstractions.Reproducibility;
using Vouchfx.Engine.Orchestration.Environments;
using Xunit;

namespace Vouchfx.Engine.Orchestration.Tests;

/// <summary>Image digest lookup rules against a fake container CLI; no Docker executable is invoked.</summary>
public sealed class ImageDigestResolverTests
{
    private static readonly string s_containerA = new('a', 64);
    private static readonly string s_containerB = new('b', 64);
    private static readonly string s_imageOne = "sha256:" + new string('1', 64);
    private static readonly string s_imageTwo = "sha256:" + new string('2', 64);
    private static readonly string s_digest = "sha256:" + new string('d', 64);
    private static readonly string s_otherDigest = "sha256:" + new string('e', 64);

    [Theory]
    [InlineData("postgres:16", "postgres")]
    [InlineData("docker.io/library/postgres:16", "postgres")]
    [InlineData("postgres:16", "docker.io/library/postgres")]
    [InlineData("library/postgres:16", "postgres")]
    [InlineData("docker.io/traefik/whoami:v1.11.0", "traefik/whoami")]
    [InlineData("nexus.corp.local:5000/platform/mongo:8.0", "nexus.corp.local:5000/platform/mongo")]
    [InlineData("nexus.corp.local:5000/platform/mongo", "nexus.corp.local:5000/platform/mongo")]
    public async Task MatchingRepository_GivesItsDigest(string reference, string repository)
    {
        var process = new FakeCli().WithContainer(s_containerA, reference, s_imageOne)
            .WithImage(s_imageOne, $"{repository}@{s_digest}");

        var image = Assert.Single(await ResolveAsync(process, new ImageDigestSource(s_containerA)));

        Assert.Equal(new ContainerImageDigest(reference, s_digest), image);
    }

    [Fact]
    public async Task SeveralRepositories_OnlyTheMatchingOneIsUsed()
    {
        var process = new FakeCli().WithContainer(s_containerA, "mirror.example/postgres:16", s_imageOne)
            .WithImage(s_imageOne, $"postgres@{s_otherDigest}", $"mirror.example/postgres@{s_digest}");

        Assert.Equal(
            new ContainerImageDigest("mirror.example/postgres:16", s_digest),
            Assert.Single(await ResolveAsync(process, new ImageDigestSource(s_containerA))));
    }

    [Fact]
    public async Task SeveralMatchingDigests_TheFirstInOrdinalOrderIsUsed()
    {
        var process = new FakeCli().WithContainer(s_containerA, "redis:7", s_imageOne)
            .WithImage(s_imageOne, $"redis@{s_otherDigest}", $"redis@{s_digest}");

        Assert.Equal(
            new ContainerImageDigest("redis:7", s_digest),
            Assert.Single(await ResolveAsync(process, new ImageDigestSource(s_containerA))));
    }

    [Theory]
    [InlineData("other/postgres@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd")]
    [InlineData("postgres@sha256:dddd")]
    [InlineData("postgres@sha512:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd")]
    [InlineData("postgres@sha256:DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD")]
    [InlineData("not a reference@")]
    [InlineData(null)]
    public async Task NoUsableRepositoryDigest_RecordsTheReferenceAlone(string? repositoryDigest)
    {
        var process = new FakeCli().WithContainer(s_containerA, "postgres:16", s_imageOne)
            .WithImage(s_imageOne, repositoryDigest is null ? null : new[] { repositoryDigest });

        Assert.Equal(
            new ContainerImageDigest("postgres:16", null),
            Assert.Single(await ResolveAsync(process, new ImageDigestSource(s_containerA))));
        Assert.Equal(2, process.Calls.Count);
    }

    [Fact]
    public async Task DigestPinnedReference_UsesItsOwnDigestWithoutAnImageInspection()
    {
        var pinned = "postgres:16@" + s_digest;
        var process = new FakeCli().WithContainer(s_containerA, pinned, s_imageOne);

        Assert.Equal(
            new ContainerImageDigest(pinned, s_digest),
            Assert.Single(await ResolveAsync(process, new ImageDigestSource(s_containerA))));
        Assert.DoesNotContain(process.Calls, call => call[0] == "image");
    }

    [Theory]
    [InlineData("redis@sha512:dddd")]
    [InlineData("redis@sha256:dddd")]
    public async Task PinnedDigestThatIsNotAccepted_RecordsTheReferenceAloneWithoutAnImageInspection(string pinned)
    {
        var process = new FakeCli().WithContainer(s_containerA, pinned, s_imageOne);

        Assert.Equal(
            new ContainerImageDigest(pinned, null),
            Assert.Single(await ResolveAsync(process, new ImageDigestSource(s_containerA))));
        Assert.DoesNotContain(process.Calls, call => call[0] == "image");
    }

    [Fact]
    public async Task DeclaredReference_IsRecordedInsteadOfTheConfiguredOne()
    {
        var process = new FakeCli().WithContainer(s_containerA, "docker.io/library/redis:7", s_imageOne)
            .WithImage(s_imageOne, $"redis@{s_digest}");

        Assert.Equal(
            new ContainerImageDigest("redis:7", s_digest),
            Assert.Single(await ResolveAsync(process, new ImageDigestSource(s_containerA, "redis:7"))));
    }

    [Fact]
    public async Task Duplicates_AreRemoved_AndTheRestIsOrderedByReference()
    {
        var third = new string('c', 64);
        var process = new FakeCli()
            .WithContainer(s_containerA, "redis:7", s_imageOne)
            .WithContainer(s_containerB, "postgres:16", s_imageTwo)
            .WithContainer(third, "redis:7", s_imageOne)
            .WithImage(s_imageOne, $"redis@{s_digest}")
            .WithImage(s_imageTwo, $"postgres@{s_otherDigest}");

        var images = await ResolveAsync(process,
            new ImageDigestSource(s_containerA), new ImageDigestSource(s_containerB), new ImageDigestSource(third));

        Assert.Equal(
            new[] { new ContainerImageDigest("postgres:16", s_otherDigest), new ContainerImageDigest("redis:7", s_digest) },
            images);
        Assert.Equal(2, process.Calls.Count);
        Assert.Equal(2, process.Calls[1].Count(argument => argument.StartsWith("sha256:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task SameReferenceWithTwoDigests_IsOrderedByDigest()
    {
        var process = new FakeCli()
            .WithContainer(s_containerA, "redis:7", s_imageOne)
            .WithContainer(s_containerB, "redis:7", s_imageTwo)
            .WithImage(s_imageOne, $"redis@{s_otherDigest}")
            .WithImage(s_imageTwo, $"redis@{s_digest}");

        Assert.Equal(
            new[] { new ContainerImageDigest("redis:7", s_digest), new ContainerImageDigest("redis:7", s_otherDigest) },
            await ResolveAsync(process,
                new ImageDigestSource(s_containerA, "redis:7"), new ImageDigestSource(s_containerB, "redis:7")));
    }

    [Fact]
    public void DefaultBudget_IsTenSeconds()
        => Assert.Equal(TimeSpan.FromSeconds(10), ImageDigestResolver.DefaultBudget);

    [Fact]
    public async Task NoContainers_StartsNoProcess()
    {
        var process = new FakeCli();

        Assert.Empty(await ResolveAsync(process));
        Assert.Empty(process.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("--help")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task UnusableContainerId_NeverReachesTheCommandLine(string containerId)
    {
        var process = new FakeCli();

        Assert.Equal(
            new ContainerImageDigest("redis:7", null),
            Assert.Single(await ResolveAsync(process, new ImageDigestSource(containerId, "redis:7"))));
        Assert.Empty(process.Calls);
    }

    [Theory]
    [InlineData("container", "missing-cli")]
    [InlineData("container", "exit")]
    [InlineData("container", "malformed")]
    [InlineData("container", "too-few-lines")]
    [InlineData("container", "timeout")]
    [InlineData("image", "missing-cli")]
    [InlineData("image", "exit")]
    [InlineData("image", "malformed")]
    [InlineData("image", "timeout")]
    public async Task FailedLookup_KeepsTheKnownReferenceWithoutADigest(string command, string failure)
    {
        var process = new FakeCli
        {
            OnCall = async (call, token) =>
            {
                if (call[0] != command) return null;
                switch (failure)
                {
                    case "missing-cli": throw ComposeProcess.Failure("Docker CLI could not start.");
                    case "exit": return new ComposeProcessResult(1, "");
                    case "malformed": return new ComposeProcessResult(0, "vouchfx-project");
                    case "too-few-lines": return new ComposeProcessResult(0, "");
                    default:
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                        throw new InvalidOperationException("unreachable");
                }
            },
        }.WithContainer(s_containerA, "redis:7", s_imageOne).WithImage(s_imageOne, $"redis@{s_digest}");
        var resolver = new ImageDigestResolver(process, "unused", new Dictionary<string, string>(),
            failure == "timeout" ? TimeSpan.FromMilliseconds(50) : null);

        Assert.Equal(
            new ContainerImageDigest("redis:7", null),
            Assert.Single(await resolver.ResolveAsync(
                    new[] { new ImageDigestSource(s_containerA, "redis:7") }, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(30))));
        Assert.Equal(command, process.Calls[^1][0]);
    }

    [Fact]
    public async Task FailedImageInspection_KeepsTheReferenceTheContainerGave()
    {
        var process = new FakeCli
        {
            OnCall = (call, _) => Task.FromResult(call[0] == "image" ? new ComposeProcessResult(1, "") : null),
        }.WithContainer(s_containerA, "redis:7", s_imageOne);

        Assert.Equal(
            new ContainerImageDigest("redis:7", null),
            Assert.Single(await ResolveAsync(process, new ImageDigestSource(s_containerA))));
        Assert.Equal("image", process.Calls[^1][0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellation_Propagates(bool maskedByCleanupFailure)
    {
        using var cancellation = new CancellationTokenSource();
        var process = new FakeCli
        {
            OnCall = (_, token) =>
            {
                cancellation.Cancel();
                // The CLI adapter can replace the cancellation when it fails to reap its child.
                if (maskedByCleanupFailure) throw ComposeProcess.Failure("child did not terminate");
                token.ThrowIfCancellationRequested();
                return Task.FromResult<ComposeProcessResult?>(null);
            },
        };
        var resolver = new ImageDigestResolver(process, "unused", new Dictionary<string, string>());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolver.ResolveAsync(
            new[] { new ImageDigestSource(s_containerA, "redis:7") }, cancellation.Token));
    }

    [Fact]
    public async Task Commands_SelectFieldsWithATemplate_AndNeverAskForTheEnvironment()
    {
        var process = new FakeCli().WithContainer(s_containerA, "redis:7", s_imageOne)
            .WithImage(s_imageOne, $"redis@{s_digest}");

        await ResolveAsync(process, new ImageDigestSource(s_containerA));

        Assert.Equal("container,image", string.Join(',', process.Calls.Select(call => call[0])));
        Assert.All(process.Calls, call =>
        {
            Assert.Equal("inspect", call[1]);
            Assert.Equal("--format", call[2]);
            Assert.Equal(
                call[0] == "container"
                    ? "[{{json .Config.Image}},{{json .Image}}]"
                    : "[{{json .Id}},{{json .RepoDigests}}]",
                call[3]);
            Assert.DoesNotContain(call, argument => argument.Contains("Env", StringComparison.OrdinalIgnoreCase));
            // Neither a whole document nor the whole configuration section.
            Assert.DoesNotContain(call, argument => argument.Contains("{{json .}}", StringComparison.Ordinal)
                || argument.Contains("{{json .Config}}", StringComparison.Ordinal));
        });
    }

    private static Task<IReadOnlyList<ContainerImageDigest>> ResolveAsync(
        FakeCli process, params ImageDigestSource[] containers)
        => new ImageDigestResolver(process, "unused", new Dictionary<string, string>())
            .ResolveAsync(containers, CancellationToken.None);

    /// <summary>Answers as the Docker CLI does: one line per inspected object, in argument order.</summary>
    private sealed class FakeCli : IComposeProcess
    {
        private readonly Dictionary<string, string> _lines = new(StringComparer.Ordinal);

        internal List<IReadOnlyList<string>> Calls { get; } = new();

        internal Func<IReadOnlyList<string>, CancellationToken, Task<ComposeProcessResult?>>? OnCall { get; init; }

        internal FakeCli WithContainer(string id, string reference, string imageId)
        {
            _lines[id] = JsonSerializer.Serialize(new[] { reference, imageId });
            return this;
        }

        internal FakeCli WithImage(string id, params string[]? repositoryDigests)
        {
            _lines[id] = JsonSerializer.Serialize(new object?[] { id, repositoryDigests });
            return this;
        }

        public async Task<ComposeProcessResult> RunAsync(IReadOnlyList<string> arguments, string directory,
            IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken, string? standardInput = null)
        {
            Calls.Add(arguments);
            if (OnCall is not null && await OnCall(arguments, cancellationToken) is { } result) return result;
            return new ComposeProcessResult(0, string.Concat(arguments.Skip(4).Select(id => _lines[id] + "\n")));
        }
    }
}
