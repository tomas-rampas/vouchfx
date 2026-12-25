using Xunit;
using static Vouchfx.Cli.Tests.EnvironmentTopologyDurabilityDockerTests;

namespace Vouchfx.Cli.Tests;

/// <summary>The rule a durability baseline wait converges by, checked on synthetic inventories without Docker or processes.</summary>
public sealed class DurabilityBaselineConvergenceTests
{
    private const string ForeignDcp = "100:1";
    private const string OtherDcp = "200:2";
    private const string NewDcp = "300:3";
    private static readonly string[] s_noneOwned = Array.Empty<string>();

    [Fact]
    public void UnchangedInventory_Converges()
    {
        var result = CompareWithBaseline(Baseline(), Baseline(), s_noneOwned);

        Assert.True(result.Converged);
        Assert.Empty(result.DcpProcessesStillPresent);
        Assert.Empty(result.BlockingMissing);
    }

    [Fact]
    public void BaselineDcpProcessNotOwnedByTheFixture_ThatExited_DoesNotBlockConvergence()
    {
        var after = Baseline() with { DcpProcesses = new[] { OtherDcp } };

        // Another process is owned, so the exited one is tolerated because of its own identity.
        var result = CompareWithBaseline(Baseline(), after, new[] { OtherDcp });

        Assert.True(result.Converged);
        Assert.Empty(result.DcpProcessesStillPresent);
        Assert.Empty(result.BlockingMissing);
    }

    [Fact]
    public void NewDcpProcess_StillBlocksConvergence()
    {
        // A baseline process has gone too, so the two lists have the same length.
        var after = Baseline() with { DcpProcesses = new[] { OtherDcp, NewDcp } };

        var result = CompareWithBaseline(Baseline(), after, s_noneOwned);

        Assert.False(result.Converged);
        Assert.Equal(new[] { NewDcp }, result.DcpProcessesStillPresent);
        Assert.Empty(result.BlockingMissing);
    }

    [Theory]
    [InlineData("container")]
    [InlineData("network")]
    [InlineData("volume")]
    public void MissingBaselineContainerNetworkOrVolume_StillBlocksConvergence(string kind)
    {
        var after = kind switch
        {
            "container" => Baseline() with { Containers = Array.Empty<string>() },
            "network" => Baseline() with { Networks = Array.Empty<string>() },
            "volume" => Baseline() with { Volumes = Array.Empty<string>() },
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        var result = CompareWithBaseline(Baseline(), after, s_noneOwned);

        Assert.False(result.Converged);
        Assert.Equal(new[] { kind + ":foreign-" + kind }, result.BlockingMissing);
    }

    [Fact]
    public void MissingBaselineJournal_StillBlocksConvergence()
    {
        var after = Baseline() with { Journals = Array.Empty<string>() };

        var result = CompareWithBaseline(Baseline(), after, s_noneOwned);

        Assert.False(result.Converged);
        Assert.Equal(new[] { "journal:foreign-journal" }, result.BlockingMissing);
    }

    [Fact]
    public void MissingBaselineDcpProcessOwnedByTheFixture_StillBlocksConvergence()
    {
        var after = Baseline() with { DcpProcesses = Array.Empty<string>() };

        // Both processes have gone; only the owned one blocks.
        var result = CompareWithBaseline(Baseline(), after, new[] { OtherDcp });

        Assert.False(result.Converged);
        Assert.Empty(result.DcpProcessesStillPresent);
        Assert.Equal(new[] { "dcp:" + OtherDcp }, result.BlockingMissing);
    }

    private static ResourceInventory Baseline() => new(
        new[] { "foreign-container" }, new[] { "foreign-network" }, new[] { "foreign-volume" },
        new Dictionary<string, string>
        {
            ["container:foreign-container"] = "birth",
            ["network:foreign-network"] = "birth",
            ["volume:foreign-volume"] = "birth"
        },
        new[] { ForeignDcp, OtherDcp }, new[] { "foreign-journal" });
}
