// Vouchfx.Cli.Tests — `vouchfx run` records the suite file and its hash. No Docker: every suite
// here parses, builds an AST and is then refused at the runner's schema door, before any topology.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Vouchfx.Cli.Selection;
using Vouchfx.Engine.Abstractions.Events;
using Xunit;

namespace Vouchfx.Cli.Tests;

public sealed class ScenarioStartedSourceCliTests : IDisposable
{
    // An unknown key on a service, which the schema refuses.
    private const string RefusedSuite = """
        environment:
          services:
            api:
              image: myorg/api:1.0
              bogus: nope
        steps:
          - id: get-noop
            type: http.rest
            target: api
            method: GET
            path: /
            expect:
              status: 200
        """;

    private readonly string _root = Directory.CreateTempSubdirectory("vouchfx-started-source-cli-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort temp cleanup; a locked file must not fail the test.
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public async Task ExecuteAsync_RecordsTheRelativePathAndTheHashOfTheBytes(int? parallel)
    {
        // The byte order mark is what tells a hash of the bytes from a hash of the decoded text.
        var marked = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(RefusedSuite)).ToArray();
        var plain = Encoding.UTF8.GetBytes(RefusedSuite);
        var nested = Write(marked, "payments", "refunds", "orders.e2e.yaml");
        Write(plain, "zebra.e2e.yaml");

        var overDirectory = await RunAsync(_root, parallel);
        var overFile = await RunAsync(nested, parallel);

        Assert.Equal(
            new (string?, string?)[]
            {
                ("payments/refunds/orders.e2e.yaml", HashOf(marked)),
                ("zebra.e2e.yaml", HashOf(plain)),
            },
            overDirectory.Started);
        Assert.Equal(("orders.e2e.yaml", HashOf(marked)), Assert.Single(overFile.Started));
        Assert.NotEqual(HashOf(plain), HashOf(marked));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public async Task ExecuteAsync_JunitClassname_IsTheRelativePath(int? parallel)
    {
        Write(Encoding.UTF8.GetBytes(RefusedSuite), "payments", "orders.e2e.yaml");

        var run = await RunAsync(_root, parallel);

        var testcase = Assert.Single(run.Junit.Descendants("testcase"));
        Assert.Equal("payments/orders.e2e.yaml", (string?)testcase.Attribute("classname"));
    }

    /// <summary>
    /// Discovery decodes the bytes itself so that the hash covers the text that runs; the text must
    /// stay what <see cref="File.ReadAllText(string)"/> gives for every encoding it detects.
    /// </summary>
    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    [InlineData("utf-32")]
    public void ParseFile_TextEqualsReadAllText(string encodingName)
    {
        var encoding = Encoding.GetEncoding(encodingName);
        var path = Write(
            encoding.GetPreamble().Concat(encoding.GetBytes("# caf\u00e9\n" + RefusedSuite)).ToArray(),
            "encoded.e2e.yaml");

        var discovered = ScenarioDiscovery.ParseFile(path, ProviderRegistryFactory.BuildCoreRegistry());

        Assert.False(discovered.Failed, "The encoded suite did not parse.");
        Assert.StartsWith("# caf\u00e9", discovered.YamlText, StringComparison.Ordinal);
        Assert.Equal(File.ReadAllText(path), discovered.YamlText);
    }

    private string Write(byte[] content, params string[] segments)
    {
        var path = Path.Combine(segments.Prepend(_root).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static string HashOf(byte[] content) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(content));

    private async Task<((string? File, string? ContentHash)[] Started, XDocument Junit)> RunAsync(
        string path, int? parallel)
    {
        var eventsPath = Path.Combine(_root, Guid.NewGuid().ToString("n") + ".jsonl");
        var junitPath = Path.Combine(_root, Guid.NewGuid().ToString("n") + ".xml");

        var exitCode = await RunCommand.ExecuteAsync(
            path: path,
            criteria: SelectionCriteria.None,
            parallel: parallel,
            watch: false,
            failOnEnvironmentError: false,
            failOnInconclusive: false,
            htmlReportPath: null,
            junitReportPath: junitPath,
            eventsReportPath: eventsPath,
            eventsStreamPath: null,
            decorate: false,
            output: new StringWriter(),
            telemetryHook: null,
            cancellationToken: default);

        Assert.Equal(ExitCodes.Inconclusive, exitCode);

        var started = new List<(string? File, string? ContentHash)>();
        foreach (var line in File.ReadAllLines(eventsPath))
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.GetProperty("type").GetString() == EventTypes.ScenarioStarted)
            {
                started.Add((
                    root.TryGetProperty("file", out var file) ? file.GetString() : null,
                    root.TryGetProperty("contentHash", out var hash) ? hash.GetString() : null));
            }
        }

        return (started.ToArray(), XDocument.Load(junitPath));
    }
}
