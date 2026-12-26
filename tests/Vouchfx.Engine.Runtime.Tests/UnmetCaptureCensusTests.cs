using System.Text.RegularExpressions;
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Authoring.Ast;
using Vouchfx.Engine.Compilation;
using Vouchfx.Sdk;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Vouchfx.Engine.Runtime.Tests;

/// <summary>
/// Which steps are skipped when an earlier step's capture is unmet: the fields that count,
/// checked against the resolver calls each provider really emits, and the dependency rules.
/// </summary>
public sealed class UnmetCaptureCensusTests
{
    /// <summary>
    /// For every discovered provider, the fields the skip reads are exactly those its emitted
    /// code resolves. A provider that starts to substitute a field missing from
    /// <see cref="StepTemplateCensus.CollectSubstituted"/> fails here.
    /// </summary>
    [Theory]
    [MemberData(nameof(SecretTemplateEmissionCensusTests.Providers), MemberType = typeof(SecretTemplateEmissionCensusTests))]
    public void EveryCoreProviderThatSubstitutes_IsCoveredByTheSkip(string kind)
    {
        Assert.True(SecretTemplateEmissionCensusTests.Discover().TryGet(kind, out var provider));

        // The second variant is Kafka's Avro mode, and http.rest's scalar body.
        var variants = kind is "mq-publish.kafka" or "mq-expect.kafka" or "http.rest"
            ? new[] { false, true }
            : new[] { false };
        foreach (var second in variants)
        {
            var fixture = kind == "http.rest"
                ? SecretTemplateEmissionCensusTests.CreateFixture(kind, scalarBody: second)
                : SecretTemplateEmissionCensusTests.CreateFixture(kind, avro: second);
            var (_, fragment) = SecretTemplateEmissionCensusTests.BindAndEmit(provider!.Instance, fixture.Node);
            var emitted = SecretTemplateEmissionCensusTests.ResolverMarkers(fragment);
            var resolved = emitted.Secret.Union(emitted.Placeholder, StringComparer.Ordinal)
                .Order(StringComparer.Ordinal);

            var covered = StepTemplateCensus.CollectSubstituted(fixture.Node).Fields
                .SelectMany(field => Regex.Matches(field.Text, @"CENSUS_\d+"))
                .Select(match => match.Value)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal);

            Assert.Equal(resolved, covered);
            if (kind == "script.csharp")
            {
                Assert.Empty(covered);
            }
            else
            {
                Assert.NotEmpty(covered);
            }
        }
    }

    [Fact]
    public void EarlierCapture_IsADependency_AndTheFirstDeclaringStepIsItsOrigin()
    {
        var steps = new[]
        {
            Step("create", "/orders", "orderId"),
            Step("refresh", "/orders", "orderId", "status"),
            Step("fetch", "/orders/{status}/{orderId}/{status}"),
        };

        Assert.Equal(
            new[]
            {
                new StepCaptureDependency("status", "refresh"),
                new StepCaptureDependency("orderId", "create"),
            },
            ProviderPipeline.CaptureDependenciesOf(steps, 2));
    }

    [Fact]
    public void OwnLaterAndUncapturedNames_AreNotDependencies()
    {
        var steps = new[]
        {
            Step("create", "/orders", "orderId"),
            Step("fetch", "/{own}/{later}/{neverCaptured}/{OrderId}", "own"),
            Step("last", "/orders", "later"),
        };

        Assert.Empty(ProviderPipeline.CaptureDependenciesOf(steps, 1));
    }

    [Fact]
    public void FirstStep_HasNoDependency()
    {
        var steps = new[] { Step("create", "/{orderId}", "orderId") };

        Assert.Empty(ProviderPipeline.CaptureDependenciesOf(steps, 0));
    }

    /// <summary>A placeholder in a field the provider sends literally is not a dependency.</summary>
    [Fact]
    public void PlaceholderInALiteralField_IsNotADependency()
    {
        var steps = new[]
        {
            Step("create", "/orders", "orderId"),
            new StepNode(
                "script",
                new StepKindId("script", "csharp"),
                "script.csharp",
                new YamlMappingNode { { "code", "var text = \"{orderId}\";" } },
                new Dictionary<string, CaptureExpr>(),
                VerifyMode.Immediate,
                Timeout: null,
                ContinueOnFailure: false),
        };

        Assert.Empty(ProviderPipeline.CaptureDependenciesOf(steps, 1));
    }

    /// <summary>
    /// A field read only by a placeholder resolver, which the secret census leaves out, still
    /// makes the step depend on the capture.
    /// </summary>
    [Theory]
    [InlineData("db-assert.mysql", "query")]
    [InlineData("db-assert.mysql", "parameters.id")]
    [InlineData("db-assert.mysql", "expect.row.id")]
    [InlineData("db-assert.sqlserver", "query")]
    [InlineData("db-assert.sqlserver", "parameters.id")]
    [InlineData("db-assert.sqlserver", "expect.row.id")]
    [InlineData("db-assert.mongodb", "filter")]
    [InlineData("db-assert.mongodb", "expect.document.id")]
    [InlineData("db-assert.dynamodb", "table")]
    [InlineData("db-assert.dynamodb", "key")]
    [InlineData("db-assert.dynamodb", "expect.item.id")]
    [InlineData("cache-assert.redis", "key")]
    [InlineData("cache-assert.redis", "field")]
    [InlineData("cache-assert.redis", "expect.value")]
    [InlineData("cache-assert.elasticsearch", "query")]
    [InlineData("mq-publish.azureservicebus", "queue")]
    [InlineData("mq-publish.azureservicebus", "topic")]
    [InlineData("mq-expect.azureservicebus", "queue")]
    [InlineData("mq-expect.azureservicebus", "topic")]
    [InlineData("mq-expect.azureservicebus", "subscription")]
    public void PlaceholderOnlyField_IsADependency(string type, string path)
    {
        YamlNode node = new YamlScalarNode("{orderId}");
        foreach (var segment in path.Split('.').Reverse())
        {
            node = new YamlMappingNode { { segment, node } };
        }

        var steps = new[]
        {
            Step("create", "/orders", "orderId"),
            Dependent(type, (YamlMappingNode)node),
        };

        Assert.Equal(
            new[] { new StepCaptureDependency("orderId", "create") },
            ProviderPipeline.CaptureDependenciesOf(steps, 1));
    }

    /// <summary>The Elasticsearch provider's own <c>query</c> resolver accepts a hyphen in a name.</summary>
    [Fact]
    public void HyphenatedName_InAnElasticsearchQuery_IsADependency()
    {
        var steps = new[]
        {
            Step("create", "/orders", "order-id"),
            Dependent(
                "cache-assert.elasticsearch",
                new YamlMappingNode { { "query", """{"term":{"id":"{order-id}"}}""" } }),
        };

        Assert.Equal(
            new[] { new StepCaptureDependency("order-id", "create") },
            ProviderPipeline.CaptureDependenciesOf(steps, 1));
    }

    /// <summary>The shared resolver does not accept a hyphen, so the text is not a placeholder.</summary>
    [Fact]
    public void HyphenatedName_InAnHttpPath_IsNotADependency()
    {
        var steps = new[]
        {
            Step("create", "/orders", "order-id"),
            Step("fetch", "/orders/{order-id}"),
        };

        Assert.Empty(ProviderPipeline.CaptureDependenciesOf(steps, 1));
    }

    /// <summary>Only <c>query</c> has its own resolver; the expected values use the shared one.</summary>
    [Fact]
    public void HyphenatedName_InAnElasticsearchExpectedValue_IsNotADependency()
    {
        var steps = new[]
        {
            Step("create", "/orders", "order-id"),
            Dependent(
                "cache-assert.elasticsearch",
                new YamlMappingNode
                {
                    { "query", """{"match_all":{}}""" },
                    {
                        "expect",
                        new YamlMappingNode
                        {
                            {
                                "fields",
                                new YamlSequenceNode(
                                    new YamlMappingNode { { "path", "$.id" }, { "value", "{order-id}" } })
                            },
                        }
                    },
                }),
        };

        Assert.Empty(ProviderPipeline.CaptureDependenciesOf(steps, 1));
    }

    private static StepNode Dependent(string type, YamlMappingNode raw)
    {
        var kind = type.Split('.');
        return new StepNode(
            "use",
            new StepKindId(kind[0], kind[1]),
            type,
            raw,
            new Dictionary<string, CaptureExpr>(),
            VerifyMode.Immediate,
            Timeout: null,
            ContinueOnFailure: false);
    }

    private static StepNode Step(string id, string path, params string[] captures) => new(
        id,
        new StepKindId("http", "rest"),
        "http.rest",
        new YamlMappingNode { { "path", path } },
        captures.ToDictionary(
            name => name, _ => new CaptureExpr(CaptureFormat.JsonPath, "$.x"), StringComparer.Ordinal),
        VerifyMode.Immediate,
        Timeout: null,
        ContinueOnFailure: false);
}
