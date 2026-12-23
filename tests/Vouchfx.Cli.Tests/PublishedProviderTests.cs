using Vouchfx.Cli;
using Vouchfx.TestSupport;
using Xunit;

namespace Vouchfx.Cli.Tests;

// The published Vouchfx.Community.JsonRpc 1.0.0 package was built against YamlDotNet 16, and from engine 1.5.0 the CLI
// refuses it. These tests assert that refusal until a package rebuilt against Vouchfx.Sdk 1.5.0 is published, when the
// positive assertions return; until then the method names still describe those positive outcomes.
public sealed class PublishedProviderTests
{
    [Fact]
    public void Published_provider_is_shared_by_catalogue_schema_scaffold_and_planner()
    {
        var providers = CopyPublishedProvider(ProviderDirectoryTests.Temp());

        var failure = Assert.Throws<ProviderLoadException>(() => ProviderDirectoryScanner.Load(new[] { providers }));

        AssertRefusedForOlderYamlDotNet(failure.Message);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, 2)]
    public void Published_jsonrpc_binary_executes_capture_through_run_and_watch(bool isolated, int? parallel)
    {
        var providers = CopyPublishedProvider(ProviderDirectoryTests.Temp());

        var failure = Assert.Throws<ProviderLoadException>(() => ProviderDirectoryScanner.Load(new[] { providers }));

        AssertRefusedForOlderYamlDotNet(failure.Message, $"isolated={isolated}, parallel={parallel}");
    }

    [Fact]
    public async Task Published_provider_real_cli_validation_including_compile_worker_succeeds()
    {
        var directory = ProviderDirectoryTests.Temp(); var providers = CopyPublishedProvider(directory);
        var path = Path.Combine(directory, "rpc.e2e.yaml");
        await File.WriteAllTextAsync(path, "steps:\n  - id: rpc\n    type: rpc.json-rpc\n    url: http://127.0.0.1:1/\n    method: sum\n    capture: { answer: '$.result.sum' }\n");
        var start = new System.Diagnostics.ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[] { typeof(ProviderRegistryFactory).Assembly.Location, "validate", path, "--providers", providers, "--no-default-providers", "--isolate-compile", "--json" }) start.ArgumentList.Add(argument);
        start.Environment.Remove("VOUCHFX_PROVIDERS");
        using var process = System.Diagnostics.Process.Start(start)!;
        using var capture = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Task completion = Task.CompletedTask;
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(capture.Token);
            var stderr = process.StandardError.ReadToEndAsync(capture.Token);
            completion = Task.WhenAll(process.WaitForExitAsync(), stdout, stderr);
            await completion.WaitAsync(capture.Token);
            Assert.True(process.ExitCode == ExitCodes.EnvironmentError, await stdout + await stderr);
            AssertRefusedForOlderYamlDotNet(await stderr);
        }
        finally
        {
            ChildProcess.KillTreeQuietly(process);
            capture.Cancel();
            try { await completion.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException or TimeoutException) { }
            finally
            {
                process.StandardOutput.Dispose();
                process.StandardError.Dispose();
            }
        }
    }

    internal static void AssertRefusedForOlderYamlDotNet(string message, string context = "")
    {
        foreach (var part in new[] { "YamlDotNet", "16.0.0.0", "18.0.0.0", "Rebuild the provider against Vouchfx.Sdk 1.5.0 or later." })
            Assert.True(message.Contains(part, StringComparison.Ordinal), $"Expected '{part}' in the refusal. {context} {message}");
    }

    internal static string CopyPublishedProvider(string root)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "providers", "jsonrpc")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "jsonrpc", "Vouchfx.Community.JsonRpc.dll"), Path.Combine(directory, "Vouchfx.Community.JsonRpc.dll"));
        return Path.GetDirectoryName(directory)!;
    }
}
