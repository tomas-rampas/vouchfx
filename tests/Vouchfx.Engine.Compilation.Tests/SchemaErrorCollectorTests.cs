// Issue #259 — direct unit tests for SchemaErrorCollector.IsIfDiscriminatorNoise,
// plus an end-to-end nested if/then proof that the noise filter is depth-independent
// (§8.2, §13.6).
//
// SchemaErrorCollectionAtScaleTests exercises the filter through the real
// 25-Core-provider composed schema, but only ever at the TOP level of the
// discriminator allOf (one level of nesting). This file complements it with:
//   • direct, white-box Theory coverage of IsIfDiscriminatorNoise's own
//     path-matching logic (the Compilation project's InternalsVisibleTo already
//     exposes it to this test assembly) — including shapes that never arise in
//     the real 25-provider schema (a SECOND level of nesting, and the boundary
//     "no i+2 segment available" cases) — so the matching rule itself is pinned
//     down independent of any particular schema's shape; and
//   • a black-box, end-to-end proof, via a tiny test-only [StepProvider] whose
//     own SchemaFragment nests an 'allOf' of if/then pairs INSIDE its 'then'
//     branch, that the filter is depth-independent through the REAL
//     SchemaComposer.Validate evaluation pipeline — not merely by construction
//     of a path string.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Json.Schema;
using Vouchfx.Engine.Compilation.Schema;
using Vouchfx.Sdk;
using Vouchfx.Steps.CacheAssert.Redis;
using Vouchfx.Steps.HttpRest;
using Vouchfx.Steps.Script.Csharp;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Vouchfx.Engine.Compilation.Tests;

/// <summary>
/// Issue #259: direct and end-to-end coverage of
/// <see cref="SchemaErrorCollector.IsIfDiscriminatorNoise"/>. Also covers the
/// combined composite-branch-noise (<c>oneOf</c>/<c>anyOf</c>) and
/// <c>[enum]</c>-enrichment corrections from #337
/// — see SchemaErrorCollector's own
/// class remarks.
/// </summary>
public sealed class SchemaErrorCollectorTests
{
    // ── Composite-branch noise: COUNTING (not flagging) branch satisfaction ────
    //
    // The original fix marked
    // a oneOf/anyOf group "satisfied" the moment ANY branch was individually
    // valid. Correct for anyOf (>= 1 match IS satisfaction), but wrong for
    // oneOf, whose OWN semantics require EXACTLY one match — two or more
    // matching branches make the oneOf itself invalid, yet the old code
    // still flagged the group satisfied and suppressed a genuinely-failing
    // third branch, with NOTHING replacing it (JsonSchema.Net attaches no
    // message to a failing oneOf node itself — see the probes behind the
    // original fix). These drive SchemaErrorCollector.CollectErrors directly
    // against a synthetic schema — no provider fragment needed, and none of
    // today's two real composites (a 2-branch anyOf, a 2-branch oneOf) can
    // exercise a 3-way oneOf's "too many matches" case at all.

    private static readonly EvaluationOptions s_listOptions = new() { OutputFormat = OutputFormat.List };

    private static EvaluationResults Evaluate(string schemaJson, string instanceJson)
    {
        var schema = JsonSchema.FromText(schemaJson);
        using var doc = JsonDocument.Parse(instanceJson);
        // Clone the root element: 'doc' is disposed at the end of this method,
        // but EvaluationResults retains references into the underlying
        // JsonDocument buffer for InstanceLocation resolution in some
        // JsonSchema.Net code paths — cloning avoids a use-after-dispose.
        return schema.Evaluate(doc.RootElement.Clone(), s_listOptions);
    }

    /// <summary>
    /// Parses the same schema text <see cref="Evaluate"/> compiled, as the
    /// <c>JsonElement</c> form <see cref="SchemaErrorCollector.CollectErrors"/>'s
    /// <c>schema</c> parameter expects — required by any test that exercises
    /// <c>SchemaErrorCollector.FormatTooManyOneOfMatchesError</c>'s
    /// name resolution (<c>TryReadRequiredFieldNames</c> reads a matching
    /// branch's own <c>required</c> member from THIS tree, via the failing
    /// node's <c>SchemaLocation</c> pointer) since that resolution is a no-op
    /// whenever <c>schema</c> is <see langword="null"/> — exactly how
    /// production actually calls it (<c>SchemaComposer</c>/
    /// <c>YamlSchemaValidator</c> both thread the composed schema through).
    /// Cloned for the same use-after-dispose reason as <see cref="Evaluate"/>.
    /// </summary>
    private static JsonElement ParseSchemaElement(string schemaJson)
    {
        using var doc = JsonDocument.Parse(schemaJson);
        return doc.RootElement.Clone();
    }

    [Theory]
    [InlineData("""{"properties":{"a":{"type":"integer"}}}""", """{"a":"bad"}""", "/a")]
    [InlineData("""{"items":{"type":"integer"}}""", """["bad"]""", "/0")]
    [InlineData("""{"allOf":[{"properties":{"a":{"type":"integer"}}}]}""", """{"a":"bad"}""", "/a")]
    [InlineData("""{"if":{"required":["a"]},"then":{"properties":{"a":{"type":"integer"}}}}""", """{"a":"bad"}""", "/a")]
    public void ApplicatorRollups_KeepOnlyTheConcreteTypeError(string schema, string instance, string location)
    {
        var evaluation = Evaluate(schema, instance);
        Assert.False(evaluation.IsValid);
        var error = Assert.Single(SchemaErrorCollector.CollectErrors(evaluation));
        Assert.Equal(location, error.InstanceLocation);
        Assert.Contains("[type]", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplicatorRollups_PreserveIndependentSiblingDefects()
    {
        const string schema = """{"properties":{"a":{"required":["x"]},"ab":{"properties":{"x":{"type":"integer"}}}}}""";
        const string instance = """{"a":{},"ab":{"x":"bad"}}""";
        var errors = SchemaErrorCollector.CollectErrors(Evaluate(schema, instance));
        Assert.Equal(2, errors.Count);
        Assert.Contains(errors, error => error.InstanceLocation == "/a" && error.Message.Contains("[required]", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.InstanceLocation == "/ab/x" && error.Message.Contains("[type]", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("maxContains", 1, """[1,2,"x"]""")]
    [InlineData("minContains", 2, """[1,"x"]""")]
    public void ApplicatorRollups_PreserveContainsCardinalityFailure(string keyword, int count, string instance)
    {
        var schema = $$"""{"contains":{"type":"integer"},"{{keyword}}":{{count}}}""";
        var evaluation = Evaluate(schema, instance);
        Assert.False(evaluation.IsValid);

        var errors = SchemaErrorCollector.CollectErrors(evaluation);

        Assert.Contains(errors, error => error.InstanceLocation.Length == 0 &&
            error.Message.Contains("[contains]", StringComparison.Ordinal));
    }

    // Issue #457: each author-controlled name keeps the same display bound as an
    // offending scalar. Locations still carry the full, pointer-escaped name.
    public static IEnumerable<object[]> NameDisplayCases()
    {
        yield return new object[] { "key/~", "key/~" };
        yield return new object[] { new string('x', 200), new string('x', 200) };
        yield return new object[] { new string('x', 201), new string('x', 200) + "... (201 chars total)" };
        yield return new object[] { new string('x', 5000), new string('x', 200) + "... (5000 chars total)" };
        yield return new object[] { new string('x', 199) + "😀tail", new string('x', 199) + "... (205 chars total)" };
    }

    private static string EscapeNamePointer(string name) =>
        name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    [Theory]
    [MemberData(nameof(NameDisplayCases))]
    public void NameDisplay_UnevaluatedStep_BoundsPropertyAndType_WithAndWithoutInstance(string name, string display)
    {
        const string schema = """
            {"properties":{"steps":{"items":{"properties":{"type":true},"unevaluatedProperties":false}}}}
            """;
        var instanceJson = $$"""{"steps":[{"type":{{JsonSerializer.Serialize(name)}},{{JsonSerializer.Serialize(name)}}:true}]}""";
        var evaluation = Evaluate(schema, instanceJson);
        Assert.False(evaluation.IsValid);

        var withInstance = Assert.Single(SchemaErrorCollector.CollectErrors(
            evaluation, instance: ParseSchemaElement(instanceJson)));
        Assert.Equal("/steps/0/" + EscapeNamePointer(name), withInstance.InstanceLocation);
        Assert.Equal($"[unevaluatedProperties] Unknown property '{display}' on step type '{display}'", withInstance.Message);

        var withoutInstance = Assert.Single(SchemaErrorCollector.CollectErrors(evaluation));
        Assert.Equal(withInstance.InstanceLocation, withoutInstance.InstanceLocation);
        Assert.Equal($"[unevaluatedProperties] Unknown property '{display}'", withoutInstance.Message);
    }

    [Theory]
    [MemberData(nameof(NameDisplayCases))]
    public void NameDisplay_UnevaluatedEnvironment_BoundsEveryNamedPart(string name, string display)
    {
        const string nestedPrefix = "security.serverArtifacts[0].";
        var quotedName = JsonSerializer.Serialize(name);
        var scopes = new[]
        {
            (Schema: """{"unevaluatedProperties":false}""", Instance: $$"""{ {{quotedName}}:true }""", Path: "/", Nested: false),
            (Schema: """{"properties":{"security":{"unevaluatedProperties":false}}}""",
                Instance: $$"""{"security":{ {{quotedName}}:true } }""", Path: "/security/", Nested: false),
            (Schema: """{"properties":{"security":{"properties":{"serverArtifacts":{"items":{"unevaluatedProperties":false}}}}}}""",
                Instance: $$"""{"security":{"serverArtifacts":[{ {{quotedName}}:true }] } }""", Path: "/security/serverArtifacts/0/", Nested: true),
        };

        foreach (var (containerKind, map) in new[] { ("dependency", "dependencies"), ("service", "services") })
        {
            foreach (var scope in scopes)
            {
                var schema = $$"""{"properties":{"environment":{"properties":{"{{map}}":{"additionalProperties":{{scope.Schema}} } } } } }""";
                var instanceJson = $$"""{"environment":{"{{map}}":{ {{quotedName}}:{{scope.Instance}} } } }""";
                var evaluation = Evaluate(schema, instanceJson);
                Assert.False(evaluation.IsValid);

                var error = Assert.Single(SchemaErrorCollector.CollectErrors(evaluation));
                Assert.Equal($"/environment/{map}/{EscapeNamePointer(name)}{scope.Path}{EscapeNamePointer(name)}", error.InstanceLocation);
                var attribution = scope.Nested ? "in" : "on";
                var subPath = nestedPrefix + name;
                // The long fixtures are x-prefixed, so this cut falls before their astral character.
                var displaySubPath = subPath.Length <= 200 ? subPath :
                    nestedPrefix + new string('x', 200 - nestedPrefix.Length) + $"... ({subPath.Length} chars total)";
                var suffix = scope.Nested ? $" (at {displaySubPath})" : string.Empty;
                Assert.Equal($"[unevaluatedProperties] Unknown property '{display}' {attribution} {containerKind} '{display}'{suffix}", error.Message);
            }
        }
    }

    [Theory]
    [MemberData(nameof(NameDisplayCases))]
    public void NameDisplay_RequiredEnvironment_BoundsContainerAndPreservesMissingField(string name, string display)
    {
        foreach (var (kind, map) in new[] { ("dependency", "dependencies"), ("service", "services") })
        {
            var declaration = kind == "dependency" ? "type: kafka" : "image: myorg/app:1.0";
            var yaml = $$"""
                environment:
                  {{map}}:
                    ? {{JsonSerializer.Serialize(name)}}
                    : {{declaration}}
                      security:
                        profile: tls
                steps:
                  - id: noop
                    type: noop.echo
                """;
            var result = YamlSchemaValidator.Validate(yaml);
            Assert.False(result.IsValid);
            var error = Assert.Single(result.Errors);
            Assert.Equal($"/environment/{map}/{EscapeNamePointer(name)}/security", error.InstanceLocation);
            Assert.Equal($"Required properties [\"endpoint\"] are not present on {kind} '{display}'", error.Message);
        }
    }

    [Theory]
    [MemberData(nameof(NameDisplayCases))]
    public void NameDisplay_RequiredHealthCheck_BoundsServiceAndPreservesAttribution(string name, string display)
    {
        var yaml = $$"""
            environment:
              services:
                ? {{JsonSerializer.Serialize(name)}}
                : image: myorg/app:1.0
                  ports: [9093]
                  healthCheck: { port: 9093 }
            steps:
              - id: noop
                type: noop.echo
            """;
        var result = YamlSchemaValidator.Validate(yaml);
        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.Equal($"/environment/services/{EscapeNamePointer(name)}/healthCheck", error.InstanceLocation);
        Assert.Equal($"Required properties [\"type\"] are not present in service '{display}' (at healthCheck)", error.Message);
    }

    [Theory]
    [MemberData(nameof(NameDisplayCases))]
    public void NameDisplay_Enum_BoundsPropertyAndPreservesSchemaValuesAndSuggestion(string name, string display)
    {
        var quotedName = JsonSerializer.Serialize(name);
        var schema = $$"""{"properties":{ {{quotedName}}:{"enum":["good","better"]} } }""";
        var instanceJson = $$"""{ {{quotedName}}:"GOOD" }""";
        var evaluation = Evaluate(schema, instanceJson);
        Assert.False(evaluation.IsValid);
        var error = Assert.Single(SchemaErrorCollector.CollectErrors(
            evaluation, instance: ParseSchemaElement(instanceJson), schema: ParseSchemaElement(schema)));
        Assert.Equal("/" + EscapeNamePointer(name), error.InstanceLocation);
        Assert.Equal($"[enum] Value 'GOOD' is not one of the accepted values for '{display}': good, better - write 'good'", error.Message);
        Assert.True(Evaluate(schema, $$"""{ {{quotedName}}:"good" }""").IsValid);
    }

    [Theory]
    [MemberData(nameof(NameDisplayCases))]
    public void NameDisplay_EmptyCapture_BoundsVariableAndPreservesSchemaChoices(string name, string display)
    {
        var yaml = $$"""
            steps:
              - id: noop
                type: noop.echo
                capture:
                  ? {{JsonSerializer.Serialize(name)}}
                  : {}
            """;
        var result = YamlSchemaValidator.Validate(yaml);
        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.Equal("/steps/0/capture/" + EscapeNamePointer(name), error.InstanceLocation);
        Assert.Equal($"Capture entry '{display}' must set at least one of 'jsonpath', 'xpath' - none is present (DSL section 6.1).", error.Message);
        Assert.True(YamlSchemaValidator.Validate(yaml.Replace(": {}", ": { jsonpath: '$.id' }", StringComparison.Ordinal)).IsValid);
    }

    [Theory]
    [MemberData(nameof(NameDisplayCases))]
    public void NameDisplay_ReservedCapture_BoundsPropertyAndPreservesReason(string name, string display)
    {
        // Replace the first five characters to retain each boundary and surrogate position.
        var reservedName = "svc::" + name[5..];
        var reservedDisplay = "svc::" + display[5..];
        var yaml = $$"""
            steps:
              - id: noop
                type: noop.echo
                capture:
                  ? {{JsonSerializer.Serialize(reservedName)}}
                  : { jsonpath: '$.id' }
            """;
        var result = YamlSchemaValidator.Validate(yaml);
        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.Equal("/steps/0/capture/" + EscapeNamePointer(reservedName), error.InstanceLocation);
        Assert.Equal($"Property name '{reservedDisplay}' begins with an engine-reserved bookkeeping prefix - see this field's own description for the reserved prefix list.", error.Message);
    }

    [Theory]
    [MemberData(nameof(NameDisplayCases))]
    public void NameDisplay_HealthCheckConst_BoundsServiceAndPreservesAdvice(string name, string display)
    {
        var yaml = $$"""
            environment:
              services:
                ? {{JsonSerializer.Serialize(name)}}
                : image: myorg/app:1.0
                  ports: [9093]
                  healthCheck: { type: http }
            steps:
              - id: noop
                type: noop.echo
            """;
        var result = YamlSchemaValidator.Validate(yaml);
        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.Equal($"/environment/services/{EscapeNamePointer(name)}/healthCheck/type", error.InstanceLocation);
        Assert.Equal($"Service '{display}' declares 'healthCheck: {{ type: http }}', but its 'ports' declaration has no sibling 'httpPort' - no HTTP endpoint exists there for anything but a 'tcp' probe to target. Add 'httpPort:' to expose one, or write 'healthCheck: {{ type: tcp }}'.", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NameDisplay_NestedSecuritySubPath_BacksOffAtSurrogateBoundary(bool required)
    {
        const string prefix = "security.serverArtifacts[0].";
        var name = new string('x', 199 - prefix.Length) + "😀tail";
        var quotedName = JsonSerializer.Serialize(name);
        var itemSchema = required ? $$"""{"properties":{ {{quotedName}}:{"required":["missing"]} } }""" :
            """{"unevaluatedProperties":false}""";
        var schema = $$"""{"properties":{"environment":{"properties":{"dependencies":{"additionalProperties":{"properties":{"security":{"properties":{"serverArtifacts":{"items":{{itemSchema}} } } } } } } } } } }""";
        var instanceJson = $$"""{"environment":{"dependencies":{"events":{"security":{"serverArtifacts":[{ {{quotedName}}:{} }] } } } } }""";
        var evaluation = Evaluate(schema, instanceJson);
        Assert.False(evaluation.IsValid);
        var error = Assert.Single(SchemaErrorCollector.CollectErrors(evaluation));
        Assert.Equal("/environment/dependencies/events/security/serverArtifacts/0/" + EscapeNamePointer(name), error.InstanceLocation);
        Assert.StartsWith(required ? "[required]" : "[unevaluatedProperties]", error.Message, StringComparison.Ordinal);
        Assert.Contains($"in dependency 'events' (at {prefix}{new string('x', 199 - prefix.Length)}... (205 chars total))", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("😀", error.Message[(error.Message.IndexOf("(at ", StringComparison.Ordinal))..], StringComparison.Ordinal);
        // JSON output must preserve the rendered message, without replacement characters.
        Assert.Equal(error.Message, JsonSerializer.Deserialize<string>(JsonSerializer.Serialize(error.Message)));
        Assert.DoesNotContain("\uFFFD", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/variables/order\nid")]
    [InlineData("/steps/0/capture/order\nid")]
    public void ReservedPrefixMessage_LineBreakInName_GivesTheRealCause(string location)
    {
        var yaml = location.StartsWith("/variables/", StringComparison.Ordinal)
            ? """
              variables:
                "order\nid": o-1
              steps:
                - id: noop
                  type: noop.echo
              """
            : """
              steps:
                - id: noop
                  type: noop.echo
                  capture:
                    "order\nid": $.id
              """;

        var error = Assert.Single(YamlSchemaValidator.Validate(yaml).Errors);

        // The location keeps the raw name: other code compares it.
        Assert.Equal(location, error.InstanceLocation);
        Assert.Contains("line break", error.Message, StringComparison.Ordinal);
        Assert.Contains(@"order\u000aid", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("reserved", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\n", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReservedPrefixMessage_JsonPathKeyWithoutRoot_DoesNotBlameAReservedPrefix()
    {
        var registry = StepKindRegistry.BuildAndFreeze(new[] { typeof(HttpRestProvider).Assembly });

        foreach (var (key, display) in new[] { ("id", "id"), (@"order\nid", @"order\u000aid") })
        {
            var yaml = $$"""
                steps:
                  - id: get-order
                    type: http.rest
                    target: orders-api
                    method: GET
                    path: /orders/1
                    expect:
                      json:
                        "{{key}}": { exists: true }
                """;

            var error = Assert.Single(DocumentValidator.Validate(yaml, registry).Errors);

            Assert.StartsWith("/steps/0/expect/json/", error.InstanceLocation, StringComparison.Ordinal);
            Assert.Contains(
                $"Property name '{display}' does not match the name pattern required here",
                error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("reserved", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("line break", error.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Uses JSON instances, so that each message kind is tested with a minimal schema of its own.
    /// </summary>
    [Theory]
    [InlineData("\n", @"\u000a")]
    [InlineData("\t", @"\u0009")]
    [InlineData("\r", @"\u000d")]
    [InlineData("\u001b", @"\u001b")]
    public void NameDisplay_ControlCharacters_AreEscaped(string control, string escape)
    {
        static string Quote(string text) => JsonSerializer.Serialize(text);

        var cases = new[]
        {
            (Schema: """{"unevaluatedProperties":false}""",
                Instance: $$"""{ {{Quote($"a{control}b")}}:1 }""",
                Expected: $"[unevaluatedProperties] Unknown property 'a{escape}b'"),
            (Schema: """{"properties":{"mode":{"enum":["good"]} } }""",
                Instance: $$"""{"mode":{{Quote($"a{control}b")}} }""",
                Expected: $"[enum] Value 'a{escape}b' is not one of the accepted values for 'mode': good"),
            (Schema: """{"properties":{"variables":{"propertyNames":{"pattern":"^(?!svc::).*$"} } } }""",
                Instance: $$"""{"variables":{ {{Quote($"svc::a{control}b")}}:1 } }""",
                Expected: $"[pattern] Property name 'svc::a{escape}b' begins with an engine-reserved bookkeeping "
                    + "prefix - see this field's own description for the reserved prefix list."),
        };

        foreach (var (schema, instance, expected) in cases)
        {
            var error = Assert.Single(SchemaErrorCollector.CollectErrors(
                Evaluate(schema, instance),
                instance: ParseSchemaElement(instance),
                schema: ParseSchemaElement(schema)));

            Assert.Equal(expected, error.Message);
            Assert.DoesNotContain(error.Message, char.IsControl);
        }
    }

    [Fact]
    public void NameDisplay_ControlCharacterInLongName_IsCutBeforeItIsEscaped()
    {
        var name = "\n" + new string('a', 200);

        var error = Assert.Single(SchemaErrorCollector.CollectErrors(Evaluate(
            """{"unevaluatedProperties":false}""",
            $$"""{ {{JsonSerializer.Serialize(name)}}:1 }""")));

        Assert.Equal(
            @"[unevaluatedProperties] Unknown property '\u000a" + new string('a', 199) + "... (201 chars total)'",
            error.Message);
    }

    private const string ThreeBranchOneOfSchema = """
        {
          "type": "object",
          "oneOf": [
            { "required": ["a"] },
            { "required": ["b"] },
            { "required": ["c"] }
          ]
        }
        """;

    /// <summary>
    /// Two branches match ('a' and 'b' both present) — the oneOf's "exactly
    /// one" invariant is violated, so the composite is NOT satisfied. The
    /// third, genuinely-failing branch ('c' required, absent) must survive:
    /// with the pre-fix code, both matching branches independently flagged
    /// the group "satisfied", so the third branch's error was dropped and
    /// NOTHING replaced it (reproduced: the document would report zero
    /// errors despite being genuinely invalid).
    /// </summary>
    [Fact]
    public void ThreeBranchOneOf_TwoBranchesMatch_ThirdBranchErrorSurvives()
    {
        var results = Evaluate(ThreeBranchOneOfSchema, """{"a": "x", "b": "y"}""");

        Assert.False(results.IsValid, "Two matching branches violate oneOf's 'exactly one' rule.");

        var errors = SchemaErrorCollector.CollectErrors(results);

        Assert.Contains(errors, e => e.Message.Contains("\"c\"", StringComparison.Ordinal));
        // Must be a GENUINE, located error — not the synthetic root-level
        // fallback CollectErrors emits when every real error was suppressed.
        Assert.DoesNotContain(errors, e =>
            e.Message.Contains("no detailed error messages", StringComparison.Ordinal));
    }

    /// <summary>
    /// When the synthesised <c>[oneOf]</c> "too many matches" error
    /// coexists with an unrelated GENUINE error (here, branch 'c's own
    /// missing-required failure — same fixture as
    /// <see cref="ThreeBranchOneOf_TwoBranchesMatch_ThirdBranchErrorSurvives"/>,
    /// this time with the schema threaded through so the named synthesis
    /// fires), the synthesised message — naming the actual defect directly —
    /// must be FIRST, not merely present somewhere in the list. Pins
    /// <c>CollectErrors</c>' <c>InsertRange(0, …)</c> against a regression
    /// back to appending.
    /// </summary>
    [Fact]
    public void ThreeBranchOneOf_TwoBranchesMatchWithSurvivingThirdError_SynthesisedMessageIsFirst()
    {
        using var schemaDoc = JsonDocument.Parse(ThreeBranchOneOfSchema);
        var results = Evaluate(ThreeBranchOneOfSchema, """{"a": "x", "b": "y"}""");

        Assert.False(results.IsValid, "Two matching branches violate oneOf's 'exactly one' rule.");

        var errors = SchemaErrorCollector.CollectErrors(results, schema: schemaDoc.RootElement.Clone());

        Assert.Equal(2, errors.Count);
        Assert.Contains("[oneOf]", errors[0].Message, StringComparison.Ordinal);
        Assert.Contains("\"c\"", errors[1].Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Exactly one branch matches — the oneOf IS satisfied, so the other two
    /// (genuinely non-matching) branches' errors are noise and must be
    /// dropped, exactly as the original fix intended for the 2-branch case.
    /// </summary>
    /// <remarks>
    /// The oneOf sits under a wrapper object carrying an UNRELATED, always-
    /// missing required field ('other'), so the overall document is invalid
    /// (matching how <see cref="SchemaErrorCollector.CollectErrors"/> is
    /// ACTUALLY invoked in production — both real call sites,
    /// SchemaComposer.Validate and YamlSchemaValidator.Validate, check
    /// <c>results.IsValid</c> and never call this method at all when it is
    /// true). Calling it directly on an ACTUALLY-valid result, as an earlier
    /// draft of this test did, is unrepresentative: <c>CollectErrorsRecursive</c>
    /// early-returns at the (valid) root without ever registering the oneOf's
    /// own branch satisfaction, and the resulting empty collection then hits
    /// <c>CollectErrors</c>'s "no detailed error messages" synthetic
    /// fallback — a real but SEPARATE, dead-in-production code path this
    /// test must not conflate with the composite-branch-noise fix.
    /// </remarks>
    [Fact]
    public void ThreeBranchOneOf_ExactlyOneBranchMatches_OtherTwoAreSuppressed()
    {
        const string wrapped = """
            {
              "type": "object",
              "required": ["other"],
              "properties": {
                "service": {
                  "oneOf": [
                    { "required": ["a"] },
                    { "required": ["b"] },
                    { "required": ["c"] }
                  ]
                }
              }
            }
            """;

        var results = Evaluate(wrapped, """{"service": {"a": "x"}}""");

        Assert.False(results.IsValid, "'other' is required at the root and absent.");

        var errors = SchemaErrorCollector.CollectErrors(results);

        Assert.Contains(errors, e => e.Message.Contains("\"other\"", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.Message.Contains("\"b\"", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.Message.Contains("\"c\"", StringComparison.Ordinal));
    }

    /// <summary>
    /// Zero branches match — oneOf genuinely fails (not merely "too many"),
    /// so every branch's error is genuine and all three must survive.
    /// </summary>
    [Fact]
    public void ThreeBranchOneOf_NoBranchMatches_AllThreeErrorsSurvive()
    {
        var results = Evaluate(ThreeBranchOneOfSchema, "{}");

        Assert.False(results.IsValid);

        var errors = SchemaErrorCollector.CollectErrors(results);

        Assert.Contains(errors, e => e.Message.Contains("\"a\"", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Message.Contains("\"b\"", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Message.Contains("\"c\"", StringComparison.Ordinal));
    }

    // ── Composite-branch noise: DEPTH-INDEPENDENCE ────────────────────
    //
    // The original fix only recognised a branch's error as suppressible when
    // the FAILING node's own EvaluationPath terminated EXACTLY at
    // '.../anyOf/<N>' — a losing branch with its OWN nested sub-schema (e.g.
    // "type":"object" + "properties") fails at a DEEPER path instead (e.g.
    // '.../anyOf/1/properties/b'), which the original check never matched,
    // so it always survived regardless of whether the composite validated.
    // Safe direction (extra noise, never a hidden genuine defect) but breaks
    // the CHANGELOG's general "no composite-branch noise" guarantee. Mirrors
    // IsIfDiscriminatorNoise's OWN deliberate depth-independence (see that
    // method's remarks) — this is the same principle applied to oneOf/anyOf.

    private const string NestedAnyOfSchema = """
        {
          "type": "object",
          "anyOf": [
            { "required": ["a"] },
            {
              "type": "object",
              "properties": { "b": { "type": "string" } },
              "required": ["b"]
            }
          ]
        }
        """;

    /// <summary>
    /// (a) 'a' is present (branch 0 valid -> anyOf satisfied); 'b' is ALSO
    /// present but the wrong type, so branch 1 fails DEEPLY, at
    /// '.../anyOf/1/properties/b', not at '.../anyOf/1' itself. Since the
    /// composite is satisfied, this deep failure is exploration noise and
    /// must be dropped, exactly like a shallow losing branch would be.
    /// </summary>
    /// <remarks>
    /// As with <see cref="ThreeBranchOneOf_ExactlyOneBranchMatches_OtherTwoAreSuppressed"/>:
    /// a satisfied anyOf does not, by itself, make the wrapping document
    /// invalid (branch 0 already satisfies "at least one"), so the anyOf is
    /// wrapped in a container with an unrelated always-missing required
    /// field to reach <see cref="SchemaErrorCollector.CollectErrors"/> the
    /// way production actually does — called only once the OVERALL result is
    /// already invalid.
    /// </remarks>
    [Fact]
    public void NestedAnyOf_SatisfiedComposite_DeepLosingBranchFailure_IsDropped()
    {
        const string wrapped = """
            {
              "type": "object",
              "required": ["other"],
              "properties": {
                "service": {
                  "type": "object",
                  "anyOf": [
                    { "required": ["a"] },
                    {
                      "type": "object",
                      "properties": { "b": { "type": "string" } },
                      "required": ["b"]
                    }
                  ]
                }
              }
            }
            """;

        var results = Evaluate(wrapped, """{"service": {"a": "x", "b": 123}}""");

        Assert.False(results.IsValid, "'other' is required at the root and absent.");

        var errors = SchemaErrorCollector.CollectErrors(results);

        Assert.Contains(errors, e => e.Message.Contains("\"other\"", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.InstanceLocation.StartsWith("/service", StringComparison.Ordinal));
    }

    /// <summary>
    /// (b) The converse: 'a' is ABSENT (branch 0 fails) and 'b' is present
    /// but wrong-typed (branch 1 ALSO fails, deeply). Neither branch
    /// matches, so the anyOf composite is genuinely UNSATISFIED — the deep
    /// failure under branch 1 is now a genuine, independently-reportable
    /// defect and must survive, alongside branch 0's shallow failure.
    /// </summary>
    [Fact]
    public void NestedAnyOf_UnsatisfiedComposite_DeepBranchFailure_Survives()
    {
        var results = Evaluate(NestedAnyOfSchema, """{"b": 123}""");

        Assert.False(results.IsValid);

        var errors = SchemaErrorCollector.CollectErrors(results);

        Assert.Contains(errors, e => e.Message.Contains("\"a\"", StringComparison.Ordinal));
        Assert.Contains(errors, e =>
            e.InstanceLocation == "/b" && e.Message.Contains("[type]", StringComparison.Ordinal));
    }

    /// <summary>
    /// (c) The reviewer's two-STEPS analogue of the existing two-services
    /// laundering test: two <c>script.csharp</c> steps share a BYTE-IDENTICAL
    /// EvaluationPath through the SAME provider discriminator clause (both
    /// steps are the same type), so only InstanceLocation (<c>/steps/0</c> vs
    /// <c>/steps/1</c>) tells them apart. Step 0 is fully valid; step 1 is
    /// genuinely broken (neither 'code' nor 'file'). Verified to
    /// already behave correctly; pinned here so the match-count /
    /// depth-independent suppression rewrite cannot silently regress it.
    /// </summary>
    [Fact]
    public void TwoStepsSameType_OneValidOneGenuinelyBroken_EachJudgedIndependently()
    {
        var registry = StepKindRegistry.BuildAndFreeze(new[] { typeof(ScriptCsharpProvider).Assembly });

        const string yaml = """
            steps:
              - id: good
                type: script.csharp
                code: "// noop"
              - id: bad
                type: script.csharp
            """;

        var result = DocumentValidator.Validate(yaml, registry);

        Assert.False(result.IsValid, "Step 'bad' sets neither 'code' nor 'file' and must be rejected.");

        // Step 0 ('good') contributes nothing at all.
        Assert.DoesNotContain(result.Errors, e => e.InstanceLocation.StartsWith("/steps/0", StringComparison.Ordinal));

        // Step 1's genuine defect survives in full: BOTH branches of its own
        // unsatisfied oneOf are genuine, independently-reportable errors.
        Assert.Contains(result.Errors, e =>
            e.InstanceLocation == "/steps/1" && e.Message.Contains("\"code\"", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e =>
            e.InstanceLocation == "/steps/1" && e.Message.Contains("\"file\"", StringComparison.Ordinal));
    }

    // ── Composite-branch noise: the frozen script.csharp provider fragment ─────
    //
    // script.csharp's oneOf (code XOR file — see ScriptCsharpProvider.SchemaFragment,
    // a frozen provider fragment this change must NOT edit) is the worked
    // example the combined findings named directly: a valid 'code:' plus a
    // typo'd 'taget:' used to report ONLY the phantom "[required] file"
    // branch noise, actively misleading (adding 'file:' produces a DIFFERENT
    // error) and hiding the genuine unevaluatedProperties/'taget' message
    // behind the cascade suppression (SuppressUnevaluatedPropertiesCascade
    // saw a false "other error" on the step). This is the exact acceptance
    // case named in the objective; SchemaStepSurfaceClosureTests' 25-provider
    // Theory (SingleTypo_YieldsExactlyOneError_NotOnePerProvider) proves the
    // same fix generalises to every Core provider, script.csharp included.

    [Fact]
    public void ScriptCsharp_ValidCodePlusTypo_ReportsOnlyTheTypo_NotThePhantomFileRequiredBranch()
    {
        var registry = StepKindRegistry.BuildAndFreeze(new[] { typeof(ScriptCsharpProvider).Assembly });

        const string yaml = """
            steps:
              - id: s1
                type: script.csharp
                code: "// noop"
                taget: oops
            """;

        var result = DocumentValidator.Validate(yaml, registry);

        Assert.False(result.IsValid);

        var onlyError = Assert.Single(result.Errors);
        Assert.Equal("/steps/0/taget", onlyError.InstanceLocation);
        Assert.Contains("taget", onlyError.Message, StringComparison.Ordinal);
        Assert.Contains("script.csharp", onlyError.Message, StringComparison.Ordinal);

        // The phantom branch message must never appear at all, under ANY
        // location — not merely "not as the only error".
        Assert.DoesNotContain(result.Errors, e =>
            e.Message.Contains("\"file\"", StringComparison.Ordinal));
    }

    /// <summary>
    /// The genuine converse: neither 'code' nor 'file' set means the oneOf
    /// composite ITSELF never validates (no branch matched), so both
    /// branches' "required" errors are genuine, independently-reportable
    /// defects and must survive untouched — the composite-branch filter must
    /// never suppress a TRULY failed composite, only a satisfied one's
    /// exploratory noise.
    /// </summary>
    [Fact]
    public void ScriptCsharp_NeitherCodeNorFile_BothRequiredErrorsSurvive()
    {
        var registry = StepKindRegistry.BuildAndFreeze(new[] { typeof(ScriptCsharpProvider).Assembly });

        const string yaml = """
            steps:
              - id: s1
                type: script.csharp
            """;

        var result = DocumentValidator.Validate(yaml, registry);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Message.Contains("\"code\"", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Message.Contains("\"file\"", StringComparison.Ordinal));
    }

    /// <summary>
    /// BOTH 'code' and 'file' set
    /// means the oneOf's "exactly one" invariant is violated by TWO matches,
    /// not zero — a THIRD, genuinely distinct failure mode from the
    /// "neither" case above. Before this fix: since JsonSchema.Net attaches
    /// no message to a 'oneOf' failing via "too many matches" (verified
    /// empirically — neither branch carries an error, both are individually
    /// valid), and the match-count fix correctly leaves the group
    /// UNSATISFIED (count == 2, not 1), the fragment's own 'properties'
    /// annotation never propagates to unevaluatedProperties either — so the
    /// ONLY symptom was two actively-wrong "Unknown property 'code'"/"'file'"
    /// messages for the two canonical, correctly-spelled fields. This
    /// synthesises the genuine defect directly ("[oneOf] Exactly one of
    /// 'code', 'file' may be set - both are present."), reading the
    /// branches' own 'required' members from the schema. Also proves the
    /// interplay with the EXISTING unevaluatedProperties cascade
    /// suppression: once this genuine error is present, the two misleading
    /// "unknown property" entries must be dropped automatically, not merely
    /// coexist alongside the real one.
    /// </summary>
    /// <remarks>
    /// script.csharp's oneOf happens to be the shape the match-count guard was written
    /// to keep working: two branches, each a single-field <c>required</c>,
    /// so <c>ValidBranchFieldNames.Count == ValidBranchCount</c> holds and
    /// the named message fires. It does NOT generalise to every provider's
    /// oneOf unconditionally — see TypeShapedOneOf_*,
    /// MixedRequiredAndTypeOnlyOneOf_*, and MultiRequiredPairOneOf_* below
    /// for the shapes where naming individual fields would be wrong, and
    /// SchemaErrorCollector's own "Required-field synthesis correction" remarks
    /// for why.
    /// </remarks>
    [Fact]
    public void ScriptCsharp_BothCodeAndFile_SynthesisesGenuineOneOfError_AndSuppressesMisleadingUnknownPropertyNoise()
    {
        var registry = StepKindRegistry.BuildAndFreeze(new[] { typeof(ScriptCsharpProvider).Assembly });

        const string yaml = """
            steps:
              - id: s1
                type: script.csharp
                code: "// noop"
                file: helper.csx
            """;

        var result = DocumentValidator.Validate(yaml, registry);

        Assert.False(result.IsValid, "'code' and 'file' are mutually exclusive — the oneOf's 'exactly one' rule is violated by two matches.");

        var onlyError = Assert.Single(result.Errors);
        Assert.Equal("/steps/0", onlyError.InstanceLocation);
        Assert.Contains("Exactly one", onlyError.Message, StringComparison.Ordinal);
        Assert.Contains("'code'", onlyError.Message, StringComparison.Ordinal);
        Assert.Contains("'file'", onlyError.Message, StringComparison.Ordinal);

        // The misleading "unknown property" noise (both fields are
        // correctly spelled and genuinely declared by the fragment) must
        // never appear alongside — or instead of — the genuine defect.
        Assert.DoesNotContain(result.Errors, e => e.Message.Contains("Unknown property", StringComparison.Ordinal));
    }

    // ── Composite-branch noise: the too-many-matches NAMING guard ──────────
    //
    // The too-many-matches synthesis above assumed
    // every matching oneOf branch contributes exactly one name to
    // ValidBranchFieldNames — true for script.csharp's code/file (each a
    // single-field 'required') but not in general. These three Facts
    // reproduce the reviewer's three measured failure shapes directly
    // against SchemaErrorCollector.CollectErrors, mirroring the
    // ThreeBranchOneOf_* trio's no-wrapper-needed pattern above (a oneOf's
    // own "too many matches" failure makes the whole schema invalid on its
    // own, so there is no need to nest it under an unrelated always-missing
    // required field just to reach CollectErrors the way production does).

    private const string TypeShapedOneOfSchema = """
        {
          "type": "string",
          "oneOf": [
            { "minLength": 1 },
            { "maxLength": 100 }
          ]
        }
        """;

    /// <summary>
    /// Neither branch declares a 'required' member — both are bare scalar
    /// constraints on the string itself — so a value satisfying both (any
    /// short, non-empty string) leaves ValidBranchFieldNames null: zero
    /// names for two matches. Pre-fix, the unconditional
    /// <c>fieldNames is { Count: &gt; 0 }</c> check was simply never true, so
    /// the synthesis silently produced NOTHING — reproducing the exact
    /// missing-diagnostic symptom (a genuine "too many matches" failure with no
    /// message at all, falling through to the synthetic "no detailed error
    /// messages" root fallback) for a shape the match-count fix never
    /// covered.
    /// </summary>
    [Fact]
    public void TypeShapedOneOf_TwoBranchesMatch_FallsBackToHonestCountMessage_NeverSilent()
    {
        var results = Evaluate(TypeShapedOneOfSchema, "\"hi\"");

        Assert.False(results.IsValid, "\"hi\" satisfies both minLength:1 and maxLength:100 — oneOf's 'exactly one' rule is violated.");

        var errors = SchemaErrorCollector.CollectErrors(results, schema: ParseSchemaElement(TypeShapedOneOfSchema));

        Assert.Contains(errors, e => e.Message.Contains("[oneOf]", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e =>
            e.Message.Contains("no detailed error messages", StringComparison.Ordinal));
    }

    private const string MixedRequiredAndTypeOnlyOneOfSchema = """
        {
          "type": "object",
          "oneOf": [
            { "required": ["a"] },
            { "type": "object" },
            { "required": ["zzz"] }
          ]
        }
        """;

    /// <summary>
    /// Branch 0 ('a' required) and branch 1 (bare 'type: object', no
    /// 'required' at all) both match {"a": "x"} — two matches, but only ONE
    /// of them contributes a name ('a'). Pre-fix, the unconditional call
    /// treated that partial, coincidental single-name list as if it were
    /// complete, fabricating "[oneOf] Exactly one of 'a' may be set — 1 are
    /// present." — wrong on two counts: 'a' is not what makes branch 1
    /// match (branch 1 doesn't mention it at all), and "1 are present" is
    /// ungrammatical on top of being misleading. Branch 2 ('zzz' required,
    /// absent) is the group's genuinely losing branch (the group is NOT
    /// satisfied — two matches, oneOf needs exactly one) and must still
    /// survive untouched.
    /// </summary>
    [Fact]
    public void MixedRequiredAndTypeOnlyOneOf_TwoBranchesMatch_DoesNotFabricateASingleFieldName()
    {
        var results = Evaluate(MixedRequiredAndTypeOnlyOneOfSchema, """{"a": "x"}""");

        Assert.False(results.IsValid, "Branch 0 ('a') and branch 1 (bare type:object) both match — oneOf's 'exactly one' rule is violated.");

        var errors = SchemaErrorCollector.CollectErrors(
            results, schema: ParseSchemaElement(MixedRequiredAndTypeOnlyOneOfSchema));

        Assert.DoesNotContain(errors, e =>
            e.Message.Contains("Exactly one of 'a' may be set", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Message.Contains("\"zzz\"", StringComparison.Ordinal));
    }

    private const string MultiRequiredPairOneOfSchema = """
        {
          "type": "object",
          "oneOf": [
            { "required": ["a", "b"] },
            { "required": ["c", "d"] }
          ]
        }
        """;

    /// <summary>
    /// Each branch requires a PAIR, not a single discriminator field. When
    /// all four fields are present, both pairs match — two matches — but
    /// each branch contributes TWO names, so the flat list ('a','b','c','d')
    /// coincidentally still has as many entries as there are matches only
    /// by chance of arithmetic (2 branches x 2 names = 4 = 2 x 2), while the
    /// actual correspondence (each branch names TWO fields, not one) is
    /// broken. Pre-fix, this produced "[oneOf] Exactly one of 'a', 'b', 'c',
    /// 'd' may be set — 4 are present." — advice to remove individual
    /// fields, when the real choice is between the two PAIRS as a whole.
    /// </summary>
    [Fact]
    public void MultiRequiredPairOneOf_BothPairsPresent_DoesNotAdviseRemovingIndividualFields()
    {
        var results = Evaluate(MultiRequiredPairOneOfSchema, """{"a": 1, "b": 2, "c": 3, "d": 4}""");

        Assert.False(results.IsValid, "Both two-field pairs are present, violating oneOf's 'exactly one' rule.");

        var errors = SchemaErrorCollector.CollectErrors(
            results, schema: ParseSchemaElement(MultiRequiredPairOneOfSchema));

        Assert.DoesNotContain(errors, e =>
            e.Message.Contains("Exactly one of 'a', 'b', 'c', 'd' may be set", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Message.Contains("[oneOf]", StringComparison.Ordinal));
    }

    private const string ThreeMixedShapesOneOfSchema = """
        {
          "type": "object",
          "oneOf": [
            { "required": ["a"] },
            { "required": ["b", "c"] },
            { "type": "object" }
          ]
        }
        """;

    /// <summary>
    /// Count-equality ALONE
    /// (the match-count guard) is necessary but not sufficient. Here branch 0
    /// contributes ONE name ('a'), branch 1 contributes TWO ('b','c' — a
    /// pair, one match), and branch 2 (a bare 'type: object') contributes
    /// ZERO — but 1 + 2 + 0 = 3 happens to equal the branch count (3
    /// matches), so the flat <c>ValidBranchFieldNames.Count ==
    /// ValidBranchCount</c> check alone was satisfied by coincidence of
    /// arithmetic. Before the per-branch attribution guard this fired "Exactly one of 'a', 'b', 'c' may be
    /// set" — advice that can NEVER be satisfied, because branch 2 matches
    /// every object unconditionally regardless of a/b/c: even with only
    /// 'a' set (removing 'b'/'c'), branch 2 still matches alongside branch
    /// 0, still "too many". <see cref="SchemaErrorCollector"/>'s
    /// <c>HasUnattributableBranch</c> tracks each branch's own contribution
    /// in isolation, not merely the running total, and closes this gap.
    /// </summary>
    [Fact]
    public void ThreeMixedShapesOneOf_CoincidentalCountMatch_FallsBackToHonestCountMessage_NeverUnachievableAdvice()
    {
        var results = Evaluate(ThreeMixedShapesOneOfSchema, """{"a": 1, "b": 2, "c": 3}""");

        Assert.False(results.IsValid, "All three branches match (a; b+c; the bare type:object) — oneOf's 'exactly one' rule is violated.");

        var errors = SchemaErrorCollector.CollectErrors(
            results, schema: ParseSchemaElement(ThreeMixedShapesOneOfSchema));

        Assert.DoesNotContain(errors, e =>
            e.Message.Contains("Exactly one of 'a', 'b', 'c' may be set", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Message.Contains("[oneOf]", StringComparison.Ordinal));
    }

    // ── [enum] enrichment through a PROVIDER fragment (Part C) ──────────────────
    //
    // Proves the SAME generic SchemaErrorCollector mechanism that enriches
    // root-schema enums (dependency 'type', 'imagePullPolicy', 'verifyMode' —
    // see EnvironmentSchemaTests / RootSchemaTests) also reaches an enum
    // declared INSIDE a provider's own spliced JsonSchemaFragment, reached
    // via the composer's dynamically-injected allOf/if/then — not merely a
    // $ref/$defs indirection in the static root schema.

    [Fact]
    public void CacheAssertRedis_OperationWrongCase_IsRejectedWithActionableMessage()
    {
        var registry = StepKindRegistry.BuildAndFreeze(new[] { typeof(CacheAssertRedisProvider).Assembly });

        const string yaml = """
            steps:
              - id: s1
                type: cache-assert.redis
                target: cache
                key: orders:1
                operation: GET
                expect:
                  value: "1"
            """;

        var result = DocumentValidator.Validate(yaml, registry);

        Assert.False(result.IsValid, "Redis 'operation' values are case-sensitive; 'GET' must be rejected.");
        Assert.Contains(result.Errors, e =>
            e.InstanceLocation == "/steps/0/operation" &&
            e.Message.Contains("accepted values", StringComparison.Ordinal) &&
            e.Message.Contains("'GET'", StringComparison.Ordinal) &&
            e.Message.Contains("get", StringComparison.Ordinal) &&
            e.Message.Contains("write 'get'", StringComparison.Ordinal));
    }

    // ── [enum] enrichment: bounded offending-value echo (SECURITY finding) ─────
    //
    // FormatAllowedValuesList already caps the ACCEPTED-values side at
    // MaxListedEnumValues, but FormatEnumError spliced the OFFENDING scalar
    // itself unbounded — an author (or an attacker crafting a suite fed to a
    // shared CI runner) supplying an arbitrarily large string in an enum
    // position inflates the resulting SchemaValidationError.Message without
    // limit, and that message is serialised verbatim into `vouchfx validate
    // --json`'s golden-pinned ValidateJsonDiagnostic(Stage, Message) document
    // (and written to stdout). Bounded to mirror the in-file discipline
    // FormatAllowedValuesList already applies.

    [Fact]
    public void FormatEnumError_MultiKilobyteOffendingValue_IsTruncatedInTheMessage()
    {
        var registry = StepKindRegistry.BuildAndFreeze(new[] { typeof(CacheAssertRedisProvider).Assembly });

        var hugeValue = new string('x', 5000);
        var yaml = $$"""
            steps:
              - id: s1
                type: cache-assert.redis
                target: cache
                key: orders:1
                operation: "{{hugeValue}}"
                expect:
                  value: "1"
            """;

        var result = DocumentValidator.Validate(yaml, registry);

        Assert.False(result.IsValid);
        var onlyError = Assert.Single(result.Errors, e => e.InstanceLocation == "/steps/0/operation");

        // The message must never contain the full 5000-character value...
        Assert.DoesNotContain(hugeValue, onlyError.Message, StringComparison.Ordinal);
        // ...but must still name a truncated PREFIX of it and the true total length,
        // so the message stays actionable rather than merely silent about the value.
        Assert.Contains(new string('x', 50), onlyError.Message, StringComparison.Ordinal);
        Assert.Contains("5000 chars total", onlyError.Message, StringComparison.Ordinal);
        // The message as a whole stays a small, bounded size — not O(scalar).
        Assert.True(onlyError.Message.Length < 1000,
            $"Expected a bounded message, got {onlyError.Message.Length} characters.");
    }

    /// <summary>
    /// The bound above is a CHAR index, so an offending
    /// value whose astral-plane character straddles it must back off rather than cut between a
    /// high surrogate and its low-surrogate partner. Measured before the fix:
    /// <c>ESC + 198×'a' + U+1F600</c> (length 201) landed the cut exactly between the two halves
    /// and <c>System.Text.Json</c> wrote U+FFFD.
    /// </summary>
    /// <remarks>
    /// This pins <c>SchemaErrorCollector</c>'s OWN copy of the helper. The sibling copy in
    /// <c>SecurityProfileRegistry</c> — deliberately mirrored rather than shared, because this
    /// class's is private to a class that one must not depend on — is pinned by
    /// <c>SecurityProfileRegistryTests.UnknownProfileMessage_WhereTheBoundWouldSplitASurrogatePair_BacksOffToKeepThePairIntact</c>.
    /// Both are tested, because the defect was pre-existing HERE and faithfully copied THERE, and
    /// a known bug duplicated across two files with a test on only one of them is how the
    /// untested copy becomes permanent.
    /// </remarks>
    [Fact]
    public void FormatEnumError_WhereTheBoundWouldSplitASurrogatePair_BacksOffToKeepThePairIntact()
    {
        const int bound = 200; // SchemaErrorCollector.MaxOffendingValueChars (private).
        const string astral = "😀"; // U+1F600 — one high + one low surrogate.

        var registry = StepKindRegistry.BuildAndFreeze(new[] { typeof(CacheAssertRedisProvider).Assembly });

        // The high surrogate lands at index bound-1 (last INCLUDED char of a naive slice) and its
        // low half at index bound (first EXCLUDED) — the exact straddle.
        var offending = new string('x', bound - 1) + astral + "trailing-content-past-the-pair";
        Assert.True(char.IsHighSurrogate(offending[bound - 1]) && char.IsLowSurrogate(offending[bound]),
            "Fixture precondition: the surrogate pair must straddle the truncation bound.");

        var yaml = $$"""
            steps:
              - id: s1
                type: cache-assert.redis
                target: cache
                key: orders:1
                operation: "{{offending}}"
                expect:
                  value: "1"
            """;

        var result = DocumentValidator.Validate(yaml, registry);

        Assert.False(result.IsValid);
        var onlyError = Assert.Single(result.Errors, e => e.InstanceLocation == "/steps/0/operation");

        Assert.Contains($"{new string('x', bound - 1)}... ({offending.Length} chars total)",
            onlyError.Message, StringComparison.Ordinal);

        for (var i = 0; i < onlyError.Message.Length; i++)
        {
            if (char.IsHighSurrogate(onlyError.Message[i]))
            {
                Assert.True(i + 1 < onlyError.Message.Length && char.IsLowSurrogate(onlyError.Message[i + 1]),
                    $"Unpaired high surrogate at index {i} — the message is invalid UTF-16.");
                i++;
                continue;
            }

            Assert.False(char.IsLowSurrogate(onlyError.Message[i]),
                $"Unpaired low surrogate at index {i} — the message is invalid UTF-16.");
        }

        // `vouchfx validate --json` is the serialised surface this text reaches (its
        // ValidateJsonDiagnostic(Stage, Message) record is golden-pinned) — NOT the §14 JSON
        // Lines event stream, which no schema-validation message ever enters (
        // as traced in the collector remarks). Either way the property under test is System.Text.Json's: a lone surrogate is
        // where it substitutes U+FFFD instead of round-tripping.
        Assert.Equal(onlyError.Message,
            JsonSerializer.Deserialize<string>(JsonSerializer.Serialize(onlyError.Message)));
    }

    // ── Suppression-pass ORDERING: forbidden-container subsumption vs the cascade ──
    //
    // SuppressErrorsInsideForbiddenContainer
    // runs BEFORE SuppressUnevaluatedPropertiesCascade, and the cascade's decision
    // depends on whether a step still carries some OTHER error — so a pass that
    // removes errors ahead of it could in principle flip it. The review's own
    // premise for why it cannot ("forbidden containers are /environment/…-rooted
    // and the cascade is /steps/…-scoped, so they cannot interact") is FALSE:
    // measured, $defs/captureEntry's own 'jsonpath' present => '"xpath": false'
    // clause plants a forbidden container at /steps/<N>/capture/<var>/xpath, right
    // inside the cascade's scope, and provider fragments plant more.
    //
    // The non-interaction is nonetheless STRUCTURAL, for a different reason — see
    // CollectErrors' own comment at the call site for the four-step argument. This
    // pair pins the half of it that a future edit could break: the subsuming
    // forbidden-shape error survives the pass and stays in the same step scope, so
    // the cascade still sees the step as carrying an "other error".

    [Fact]
    public void StepScopedForbiddenContainer_StillSuppressesTheCascade()
    {
        const string yaml = """
            steps:
              - id: one
                type: noop.echo
                bogusField: true
                capture:
                  v:
                    jsonpath: "$.a"
                    xpath: "//a"
            """;

        var result = YamlSchemaValidator.Validate(yaml);

        Assert.False(result.IsValid);

        var dump = string.Join("; ", result.Errors.Select(e => $"{e.InstanceLocation}: {e.Message}"));
        var only = Assert.Single(result.Errors);

        Assert.Equal("/steps/0/capture/v/xpath", only.InstanceLocation);
        Assert.DoesNotContain(result.Errors, e => e.InstanceLocation == "/steps/0/bogusField");
        Assert.True(result.Errors.Count == 1,
            "The step's unevaluatedProperties entry must stay suppressed: the forbidden-shape " +
            "error at /steps/0/capture/v/xpath survives SuppressErrorsInsideForbiddenContainer " +
            "and is itself a non-unevaluatedProperties error in the SAME step scope, so the " +
            $"cascade still counts the step as carrying another error. Errors: {dump}");
    }

    [Fact]
    public void StepScopedUnevaluatedProperty_AloneIsStillReported()
    {
        // The other direction, so the test above cannot pass by the cascade simply
        // dropping every unevaluatedProperties entry it ever sees: with no other
        // error on the step, the unknown-property error is the reported one.
        const string yaml = """
            steps:
              - id: one
                type: noop.echo
                bogusField: true
                capture:
                  v:
                    jsonpath: "$.a"
            """;

        var result = YamlSchemaValidator.Validate(yaml);

        Assert.False(result.IsValid);
        var only = Assert.Single(result.Errors);
        Assert.Equal("/steps/0/bogusField", only.InstanceLocation);
        Assert.Contains("Unknown property", only.Message, StringComparison.Ordinal);
    }

    // ── [enum] enrichment: case-hint requires a UNIQUE match ──────────
    //
    // FormatEnumError's own XML doc promises a suggestion only "when the
    // offending value is a case-insensitive match for EXACTLY ONE accepted
    // value" — the original implementation used FirstOrDefault, which
    // silently picks an arbitrary winner when TWO OR MORE accepted values
    // case-insensitively match (never arises in today's real enums, all of
    // which are case-fold-unique, but the code must actually implement what
    // its own doc comment claims). Driven directly against
    // SchemaErrorCollector.CollectErrors with a synthetic ambiguous enum —
    // no real provider needed, since none of the shipped vocabularies can
    // exercise this.

    private const string AmbiguousEnumSchema = """
        {
          "type": "object",
          "properties": {
            "kind": { "type": "string", "enum": ["Foo", "FOO", "bar"] }
          }
        }
        """;

    [Fact]
    public void FormatEnumError_TwoCaseInsensitiveMatches_NoSuggestionIsFabricated()
    {
        var results = Evaluate(AmbiguousEnumSchema, """{"kind": "foo"}""");

        Assert.False(results.IsValid, "'foo' matches neither 'Foo' nor 'FOO' by ordinal comparison.");

        using var doc = JsonDocument.Parse("""{"kind": "foo"}""");
        using var schemaDoc = JsonDocument.Parse(AmbiguousEnumSchema);
        var errors = SchemaErrorCollector.CollectErrors(results, doc.RootElement, schemaDoc.RootElement);

        var onlyError = Assert.Single(errors);
        Assert.Contains("[enum]", onlyError.Message, StringComparison.Ordinal);
        Assert.Contains("'foo'", onlyError.Message, StringComparison.Ordinal);
        // 'Foo' and 'FOO' both match case-insensitively — ambiguous, so NEITHER
        // may be fabricated as "the" suggestion.
        Assert.DoesNotContain("write '", onlyError.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The converse, over the SAME ambiguous enum: a value matching only ONE
    /// member case-insensitively (not both) still gets the suggestion — the
    /// uniqueness check must not become so conservative it suppresses the
    /// genuinely unambiguous case.
    /// </summary>
    [Fact]
    public void FormatEnumError_OneCaseInsensitiveMatchAmongMany_SuggestionSurvives()
    {
        var results = Evaluate(AmbiguousEnumSchema, """{"kind": "BAR"}""");

        Assert.False(results.IsValid);

        using var doc = JsonDocument.Parse("""{"kind": "BAR"}""");
        using var schemaDoc = JsonDocument.Parse(AmbiguousEnumSchema);
        var errors = SchemaErrorCollector.CollectErrors(results, doc.RootElement, schemaDoc.RootElement);

        var onlyError = Assert.Single(errors);
        Assert.Contains("write 'bar'", onlyError.Message, StringComparison.Ordinal);
    }


    // ── Direct, white-box path-matching coverage ───────────────────────────────

    [Theory]
    // Top-level shape, as produced by the real composed schema (§13.6): a
    // non-matching provider clause's own 'if' sub-evaluation is noise.
    [InlineData("/allOf/3/if/properties/type", true)]
    // A clause's genuine 'then'-branch failure is never noise.
    [InlineData("/allOf/3/then/required", false)]
    // Depth-independence: the SAME shape, nested one level
    // deeper inside another clause's 'then' branch, is still noise — an 'if'
    // keyword's own failure is never diagnostic at any nesting depth (see the
    // extended remarks on IsIfDiscriminatorNoise).
    [InlineData("/allOf/1/then/allOf/0/if/properties/mode", true)]
    // ...and the corresponding nested GENUINE failure (a real 'then' branch,
    // just one level deeper) is still kept.
    [InlineData("/allOf/1/then/allOf/0/then/required", false)]
    // Root / empty paths never match — there is nothing to filter at the
    // document root, and the loop must not misbehave on a degenerate input.
    [InlineData("", false)]
    [InlineData("/", false)]
    // Boundary: 'allOf' as the final segment, or with only one segment after
    // it, leaves no room for an 'i + 2' index at all. The loop condition
    // (i + 2 < segments.Length) must never be satisfied here, so these must
    // never be treated as noise (and must never index out of bounds).
    [InlineData("/allOf", false)]
    [InlineData("/allOf/3", false)]
    public void IsIfDiscriminatorNoise_MatchesExpectedShape(string evaluationPath, bool expectedNoise)
    {
        Assert.Equal(expectedNoise, SchemaErrorCollector.IsIfDiscriminatorNoise(evaluationPath));
    }

    // ── End-to-end: nested if/then inside a provider's OWN fragment ────────────

    /// <summary>
    /// A provider whose <see cref="JsonSchemaFragment"/> nests its OWN
    /// <c>allOf</c> of if/then pairs inside its <c>then</c> branch must, when
    /// evaluated through the real <see cref="SchemaComposer.Validate"/>
    /// pipeline, have its nested "if"-discriminator noise filtered exactly as
    /// the top-level (provider-vs-provider) discriminator noise is — proving
    /// <see cref="SchemaErrorCollector.IsIfDiscriminatorNoise"/>'s
    /// depth-independence end-to-end, not merely by construction of a path
    /// string (the Theory above).
    /// </summary>
    /// <remarks>
    /// The step declares <c>mode: special</c>: this matches the fragment's
    /// nested first if/then pair (which then genuinely fails — the required
    /// <c>specialField</c> is absent) and mismatches its second nested if/then
    /// pair (whose <c>if</c> fails, contributing nested noise if unfiltered).
    /// Only the genuine nested failure may survive: the outer fragment's own
    /// <c>properties: {"mode": ...}</c> annotation would, in isolation, never
    /// propagate to $defs/step's <c>unevaluatedProperties</c> either (its
    /// nested <c>allOf</c> genuinely fails, so the whole fragment counts as
    /// failed — see <c>SchemaErrorCollector</c>'s class remarks), which would
    /// otherwise ALSO report <c>mode</c> as a spurious unevaluated property
    /// alongside the genuine <c>specialField</c> violation.
    /// <see cref="SchemaErrorCollector"/>'s cascade suppression is what keeps
    /// that spurious second error out: this step already has a genuine,
    /// non-unevaluatedProperties defect (the nested "required" violation), so
    /// its unevaluatedProperties entries are dropped — proving the
    /// suppression end-to-end through the real evaluation pipeline, not
    /// merely at the flat top-level discriminator shape
    /// <c>SchemaErrorCollectionAtScaleTests</c> exercises.
    /// </remarks>
    [Fact]
    public void NestedConditionalFragment_AtEndToEndScale_YieldsOnlyTheGenuineNestedError()
    {
        var registry = StepKindRegistry.BuildAndFreeze(
            new[] { typeof(NestedConditionalTestProvider).Assembly });

        const string yaml = """
            steps:
              - id: nested-step
                type: test-nested.conditional
                mode: special
            """;

        var result = SchemaComposer.Validate(registry, yaml);

        Assert.False(result.IsValid, "Expected invalid: the nested 'specialField' required violation must fire.");

        // The mismatched nested clause's discriminator value ("other") must
        // never leak into the collected errors — that would be nested noise.
        Assert.All(result.Errors, e =>
            Assert.DoesNotContain("other", e.Message, StringComparison.Ordinal));

        Assert.True(result.Errors.Count == 1,
            $"Expected exactly 1 genuine (nested) error but got {result.Errors.Count}:{Environment.NewLine}" +
            string.Join(Environment.NewLine, result.Errors.Select(e => $"  loc='{e.InstanceLocation}' msg='{e.Message}'")));

        var genuine = result.Errors[0];
        Assert.Contains("required", genuine.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("specialField", genuine.Message, StringComparison.Ordinal);
    }

    // ── Test-only provider: nests its own conditional allOf inside 'then' ──────

    /// <summary>
    /// Test-only step model for <see cref="NestedConditionalTestProvider"/>.
    /// Carries no fields: this provider exists purely to exercise schema
    /// composition/validation, never binding, compilation, or execution.
    /// </summary>
    private sealed record NestedConditionalTestModel : IStepModel { }

    /// <summary>
    /// Test-only provider (issue #259) whose <see cref="SchemaFragment"/>
    /// nests its own <c>allOf</c> of two if/then pairs INSIDE its <c>then</c>
    /// branch — i.e. a SECOND level of if/then/allOf nesting below the outer
    /// discriminator clause <see cref="SchemaComposer"/> injects for every
    /// registered provider. Used only by
    /// <see cref="NestedConditionalFragment_AtEndToEndScale_YieldsOnlyTheGenuineNestedError"/>
    /// to prove the noise filter is depth-independent through the real
    /// evaluation pipeline. Never shipped, never registered outside this test
    /// assembly.
    /// </summary>
    [StepProvider]
    private sealed class NestedConditionalTestProvider
        : IStepProvider, IStepBinder<NestedConditionalTestModel>
    {
        // Activator.CreateInstance (StepKindRegistry's discovery path)
        // requires a PUBLIC parameterless constructor even though the class
        // itself is a private nested type — see StepKindRegistry.InstantiateProvider.
        public NestedConditionalTestProvider() { }

        /// <inheritdoc />
        public StepKindId Kind { get; } = new StepKindId("test-nested", "conditional");

        /// <inheritdoc />
        public ProviderMetadata Metadata { get; } = new ProviderMetadata(
            Version: "0.0.0-test",
            MinEngineVersion: "1.0.0",
            License: "Apache-2.0",
            Authors: new[] { "test-only" });

        /// <inheritdoc />
        /// <remarks>
        /// The nested <c>allOf</c> mirrors exactly the shape
        /// <c>SchemaComposer.BuildIfThenClauses</c> generates one level
        /// up — two unconditional if/then pairs keyed on a discriminator field
        /// (<c>mode</c>) — so evaluating a step against this fragment exercises
        /// the identical "one clause's if matches, the other's doesn't" shape
        /// as the top-level provider discriminator, purely one level deeper.
        /// </remarks>
        public JsonSchemaFragment SchemaFragment { get; } = new JsonSchemaFragment(
            """
            {
              "type": "object",
              "properties": {
                "mode": { "type": "string" }
              },
              "allOf": [
                {
                  "if": { "properties": { "mode": { "const": "special" } }, "required": ["mode"] },
                  "then": { "required": ["specialField"] }
                },
                {
                  "if": { "properties": { "mode": { "const": "other" } }, "required": ["mode"] },
                  "then": { "required": ["otherField"] }
                }
              ]
            }
            """);

        /// <inheritdoc />
        /// <remarks>
        /// Never exercised by this file's test (which only validates schema,
        /// never compiles or binds) — implemented only to satisfy the frozen
        /// <see cref="IStepBinder{TModel}"/> contract.
        /// </remarks>
        public NestedConditionalTestModel Bind(YamlNode node, IBindingContext ctx) => new();
    }

    // ── captureEntry pair-message parity with the service standard ────────
    //
    // Capture's 'both set' and 'empty
    // mapping' rejections read as generic, un-actionable "[properties]
    // Property 'xpath' is not valid here" / raw library minProperties text
    // — unlike $defs/service's own image/project mutual exclusion, which
    // names both fields and the rule. FormatForbiddenPropertyError and a
    // new FormatMinPropertiesError now bring captureEntry up to the same
    // standard, reading the sibling field name(s) from the LIVE schema
    // (TryReadSiblingPropertyNames) rather than hardcoding 'jsonpath'/'xpath'.

    /// <summary>
    /// Both 'jsonpath' and 'xpath' set — the message now names the rule
    /// (mutual exclusion) and BOTH fields, not merely the one JsonSchema.Net
    /// happened to evaluate against the per-field 'false' subschema.
    /// </summary>
    [Fact]
    public void Capture_BothJsonPathAndXPath_MessageNamesBothFieldsAndTheRule()
    {
        const string yaml = """
            steps:
              - id: noop
                type: noop.echo
                capture:
                  ambiguous: { jsonpath: "$.id", xpath: "//id" }
            """;

        var result = YamlSchemaValidator.Validate(yaml);

        Assert.False(result.IsValid,
            "A capture entry declaring both 'jsonpath' and 'xpath' must be rejected — the format is ambiguous.");
        var onlyError = Assert.Single(result.Errors);
        Assert.Equal("/steps/0/capture/ambiguous/xpath", onlyError.InstanceLocation);
        Assert.Contains("Property", onlyError.Message, StringComparison.Ordinal);
        Assert.Contains("'xpath'", onlyError.Message, StringComparison.Ordinal);
        Assert.Contains("'jsonpath'", onlyError.Message, StringComparison.Ordinal);
        Assert.Contains("cannot be combined with", onlyError.Message, StringComparison.Ordinal);
        Assert.Contains("'ambiguous'", onlyError.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("is not valid here", onlyError.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Neither 'jsonpath' nor 'xpath' set — the message now names both
    /// accepted choices, not merely the raw library minProperties count
    /// text.
    /// </summary>
    [Fact]
    public void Capture_EmptyMapping_MessageNamesBothChoices()
    {
        const string yaml = """
            steps:
              - id: noop
                type: noop.echo
                capture:
                  neither: {}
            """;

        var result = YamlSchemaValidator.Validate(yaml);

        Assert.False(result.IsValid,
            "A capture entry declaring neither 'jsonpath' nor 'xpath' must be rejected.");
        var onlyError = Assert.Single(result.Errors, e => e.InstanceLocation == "/steps/0/capture/neither");
        Assert.Contains("must set at least one", onlyError.Message, StringComparison.Ordinal);
        Assert.Contains("'jsonpath'", onlyError.Message, StringComparison.Ordinal);
        Assert.Contains("'xpath'", onlyError.Message, StringComparison.Ordinal);
        Assert.Contains("'neither'", onlyError.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("at least 1 properties", onlyError.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The third captureEntry
    /// failure shape — an unrecognised key, e.g. 'badkey' typo'd for
    /// 'jsonpath' — is an <c>additionalProperties: false</c> rejection, not
    /// a forbidden-property or minProperties one, so it went through
    /// <see cref="SchemaErrorCollector"/>'s OTHER blank-keyword formatter
    /// (<c>FormatAdditionalPropertiesError</c>) — previously bare ("Unknown
    /// property 'badkey'" with no container at all), even though
    /// <c>TryResolveCaptureEntryContainer</c> already existed for the sibling
    /// capture formatters. Now named exactly like a service/dependency container
    /// already is.
    /// </summary>
    [Fact]
    public void Capture_UnknownKey_MessageNamesTheCaptureEntry()
    {
        const string yaml = """
            steps:
              - id: noop
                type: noop.echo
                capture:
                  orderId: { badkey: "y" }
            """;

        var result = YamlSchemaValidator.Validate(yaml);

        Assert.False(result.IsValid, "A capture entry with an unrecognised key must be rejected.");
        var onlyError = Assert.Single(result.Errors, e => e.InstanceLocation == "/steps/0/capture/orderId/badkey");
        Assert.Contains("Unknown property", onlyError.Message, StringComparison.Ordinal);
        Assert.Contains("'badkey'", onlyError.Message, StringComparison.Ordinal);
        Assert.Contains("capture entry 'orderId'", onlyError.Message, StringComparison.Ordinal);
    }

    // ── TryReadSingleConstCondition: the 'required' half is load-bearing ─────
    //
    // The method's doc contract is the EXACT shape
    // {"required":["field"],"properties":{"field":{"const":...}}} but the
    // implementation never checked 'required'. Without it, the if-clause ALSO
    // matches when the field is ABSENT ('properties' is a no-op on a missing
    // key), so "not valid when 'field' is X" would be a fabricated half-truth
    // for an optional-const if-clause. Unreachable through the 25 shipped
    // fragments (every shipped shape carries the pair); pinned here so a
    // Community fragment with an optional-const if-clause degrades to the
    // generic message instead of inheriting a conditional it does not have.

    private const string OptionalConstIfClauseSchema = """
        {
          "type": "object",
          "properties": {
            "block": {
              "type": "object",
              "allOf": [
                {
                  "if": { "properties": { "mode": { "const": "strict" } } },
                  "then": { "properties": { "extra": false } }
                }
              ]
            }
          }
        }
        """;

    private const string RequiredConstIfClauseSchema = """
        {
          "type": "object",
          "properties": {
            "block": {
              "type": "object",
              "allOf": [
                {
                  "if": { "required": ["mode"], "properties": { "mode": { "const": "strict" } } },
                  "then": { "properties": { "extra": false } }
                }
              ]
            }
          }
        }
        """;

    /// <summary>
    /// An if-clause whose const-bearing property is NOT required must degrade
    /// to the generic forbidden-property message — the conditional form would
    /// be false for the field-absent case the same clause also matches.
    /// </summary>
    [Fact]
    public void ForbiddenProperty_OptionalConstIfClause_DegradesToGenericMessage()
    {
        var results = Evaluate(OptionalConstIfClauseSchema, """{"block": {"mode": "strict", "extra": 1}}""");
        Assert.False(results.IsValid);

        var errors = SchemaErrorCollector.CollectErrors(
            results, schema: ParseSchemaElement(OptionalConstIfClauseSchema));

        var forbidden = Assert.Single(errors, e => e.Message.Contains("'extra'", StringComparison.Ordinal));
        Assert.Contains("is not valid here", forbidden.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("when 'mode'", forbidden.Message, StringComparison.Ordinal);
    }

    private const string ExtraKeywordConstIfClauseSchema = """
        {
          "type": "object",
          "properties": {
            "block": {
              "type": "object",
              "allOf": [
                {
                  "if": {
                    "title": "extra keyword outside the contract shape",
                    "required": ["mode"],
                    "properties": { "mode": { "const": "strict" } }
                  },
                  "then": { "properties": { "extra": false } }
                }
              ]
            }
          }
        }
        """;

    /// <summary>
    /// An if-clause carrying ANY member beyond the exact
    /// <c>required</c>+<c>properties</c> pair degrades to the generic message
    /// — the strict-shape doctrine the guard's remarks invoke is enforced,
    /// not aspirational (the first version tolerated extra
    /// keywords while claiming the doctrine, surviving only because the
    /// named-container branches intercept the shipped extra-keyword clauses
    /// first — an ordering accident, not a guarantee).
    /// </summary>
    [Fact]
    public void ForbiddenProperty_ExtraKeywordOnIfClause_DegradesToGenericMessage()
    {
        var results = Evaluate(ExtraKeywordConstIfClauseSchema, """{"block": {"mode": "strict", "extra": 1}}""");
        Assert.False(results.IsValid);

        var errors = SchemaErrorCollector.CollectErrors(
            results, schema: ParseSchemaElement(ExtraKeywordConstIfClauseSchema));

        var forbidden = Assert.Single(errors, e => e.Message.Contains("'extra'", StringComparison.Ordinal));
        Assert.Contains("is not valid here", forbidden.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("when 'mode'", forbidden.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The positive control: with the required pair present — the exact shape
    /// the shipped dynamodb/s3 clauses use — the conditional form still fires.
    /// </summary>
    [Fact]
    public void ForbiddenProperty_RequiredConstIfClause_KeepsConditionalMessage()
    {
        var results = Evaluate(RequiredConstIfClauseSchema, """{"block": {"mode": "strict", "extra": 1}}""");
        Assert.False(results.IsValid);

        var errors = SchemaErrorCollector.CollectErrors(
            results, schema: ParseSchemaElement(RequiredConstIfClauseSchema));

        var forbidden = Assert.Single(errors, e => e.Message.Contains("'extra'", StringComparison.Ordinal));
        Assert.Contains("is not valid when 'mode' is 'strict'", forbidden.Message, StringComparison.Ordinal);
    }

    // ── PR #349 follow-up: const/enum dedup + context-aware const ──

    /// <summary>
    /// A wrong-case <c>healthCheck.type</c> (e.g. <c>type: TCP</c>) on a ports-only
    /// service previously produced TWO errors at the identical instance location — the good
    /// <c>[enum] … — write 'tcp'</c> message, plus a redundant
    /// <c>[const] 'TCP' does not match the value required here: 'tcp'.</c> that named
    /// neither the service, the field, nor the reason. Measured, pre-fix, against
    /// <c>Corpus/Rejected/service-healthcheck-type-wrong-case.e2e.yaml</c>. Now exactly one
    /// error survives at that location.
    /// </summary>
    [Fact]
    public void HealthCheckType_WrongCase_ReportsOnlyEnumError_NoRedundantConst()
    {
        var registry = StepKindRegistry.BuildAndFreeze(new[] { typeof(ScriptCsharpProvider).Assembly });
        var yaml = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "Corpus", "Rejected", "service-healthcheck-type-wrong-case.e2e.yaml"));

        var result = DocumentValidator.Validate(yaml, registry);
        Assert.False(result.IsValid);

        const string location = "/environment/services/kafka-broker/healthCheck/type";
        var atLocation = result.Errors.Where(e =>
            string.Equals(e.InstanceLocation, location, StringComparison.Ordinal)).ToList();

        var only = Assert.Single(atLocation);
        Assert.Contains("accepted values", only.Message, StringComparison.Ordinal);
        Assert.Contains("write 'tcp'", only.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("[const]", only.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The surviving <c>const</c> case (a VALID enum member, <c>type: http</c>,
    /// still failing the narrower ports-only-service conditional, so it has no enum sibling
    /// to be suppressed against): the message now names the service, the field, and the
    /// reason, matching the standard <c>SchemaErrorCollector.FormatForbiddenPropertyError</c>
    /// already set for context-aware messages elsewhere in this class. Before this fix the
    /// message was the bare library-shaped
    /// <c>[const] 'http' does not match the value required here: 'tcp'.</c>
    /// </summary>
    [Fact]
    public void HealthCheckType_PortsOnlyConditional_ConstMessageNamesServiceFieldAndReason()
    {
        var registry = StepKindRegistry.BuildAndFreeze(new[] { typeof(ScriptCsharpProvider).Assembly });
        var yaml = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "Corpus", "Rejected", "service-healthcheck-http-without-http-endpoint.e2e.yaml"));

        var result = DocumentValidator.Validate(yaml, registry);
        Assert.False(result.IsValid);

        const string location = "/environment/services/kafka-broker/healthCheck/type";
        var error = Assert.Single(result.Errors, e =>
            string.Equals(e.InstanceLocation, location, StringComparison.Ordinal));

        Assert.Contains("healthCheck", error.Message, StringComparison.Ordinal);
        Assert.Contains("kafka-broker", error.Message, StringComparison.Ordinal);
        Assert.Contains("httpPort", error.Message, StringComparison.Ordinal);
        Assert.Contains("ports", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>SchemaErrorCollector.FormatConstError</c>'s
    /// remarks assert that every <c>const</c> reaching it is one of TWO named shapes
    /// (<c>metadata.schemaVersion</c>, and <c>$defs/service</c>'s ports-only
    /// <c>healthCheck.type</c> pin), because every OTHER <c>const</c> in the composed schema sits
    /// in an <c>if</c> clause that <see cref="SchemaErrorCollector.IsIfDiscriminatorNoise"/>
    /// drops before the formatter runs. That claim was FALSE while REQ-021's own narrowing pinned
    /// <c>security.profile</c> to <c>const: "tls"</c> inside a <c>then</c> — an <c>if</c> filter
    /// never sees a <c>then</c> — which is exactly why the formatter carried a third,
    /// <c>security.profile</c>-specific branch to compensate. The schema tightening deleted that clause; this test
    /// stops the claim from silently rotting again by WALKING the live composed schema for any
    /// <c>const</c> reachable inside a <c>then</c>, and naming what it found.
    /// </summary>
    /// <remarks>
    /// Deliberately structural (a schema walk) rather than behavioural (a document that trips
    /// each shape): a behavioural test can only cover shapes someone thought to write a fixture
    /// for, and the defect being guarded here is precisely "a new one was added and nobody
    /// noticed". A <c>const</c> inside an <c>if</c>, or inside a <c>oneOf</c>/<c>anyOf</c> branch,
    /// is out of scope — neither reaches <c>FormatConstError</c> with a diagnosable message the
    /// remark is about.
    /// </remarks>
    [Fact]
    public void ComposedSchema_DeclaresNoThenClauseConst_OutsideTheTwoNamedShapes()
    {
        var registry = StepKindRegistry.BuildAndFreeze(new[] { typeof(ScriptCsharpProvider).Assembly });
        using var schemaDocument = JsonDocument.Parse(SchemaComposer.ComposeSchemaJson(registry));

        var found = new List<string>();
        CollectThenClauseConstPaths(schemaDocument.RootElement, "#", inThen: false, found);

        Assert.True(found.Count == 0,
            "FormatConstError's remarks claim every 'const' outside its two NAMED shapes is " +
            "'if'-discriminator noise that never reaches it. A 'then'-clause 'const' is NOT " +
            "filtered (IsIfDiscriminatorNoise matches 'if', not 'then'), so each path below " +
            "reaches FormatConstError and renders its GENERIC message. Either give it a named " +
            "branch or update that remark — do not leave the two disagreeing:" +
            Environment.NewLine + string.Join(Environment.NewLine, found));
    }

    /// <summary>
    /// Walks <paramref name="element"/> recursively, recording the JSON path of every
    /// <c>const</c> keyword found at or below a <c>then</c> subschema, EXCLUDING the two shapes
    /// <c>SchemaErrorCollector.FormatConstError</c> names explicitly. Descending into an
    /// <c>if</c> resets the flag: a <c>const</c> nested inside a <c>then</c>'s own <c>if</c> is
    /// discriminator noise like any other.
    /// </summary>
    private static void CollectThenClauseConstPaths(
        JsonElement element, string path, bool inThen, List<string> found)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var childPath = $"{path}/{property.Name}";

                    if (property.Name == "const" && inThen && !IsNamedConstShape(childPath))
                    {
                        found.Add(childPath);
                        continue;
                    }

                    var childInThen = property.Name switch
                    {
                        "then" => true,
                        "if" => false,
                        _ => inThen,
                    };

                    CollectThenClauseConstPaths(property.Value, childPath, childInThen, found);
                }

                break;

            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    CollectThenClauseConstPaths(item, $"{path}/{index++}", inThen, found);
                }

                break;
        }
    }

    /// <summary>
    /// The two <c>const</c> shapes <c>SchemaErrorCollector.FormatConstError</c> handles by
    /// name. <c>metadata.schemaVersion</c>'s is unconditional (never inside a <c>then</c> at all,
    /// so it never reaches this filter); <c>$defs/service</c>'s <c>healthCheck.type</c> pin is
    /// the one genuine <c>then</c>-clause exception, and is exempted here explicitly rather than
    /// by a wildcard, so a DIFFERENT <c>then</c>-clause const added under <c>$defs/service</c>
    /// is still reported.
    /// </summary>
    private static bool IsNamedConstShape(string constPath) =>
        constPath.EndsWith("/then/properties/healthCheck/properties/type/const", StringComparison.Ordinal) ||
        constPath.EndsWith("/then/properties/schemaVersion/const", StringComparison.Ordinal);

    /// <summary>
    /// The depth FLOOR
    /// <c>SchemaErrorCollector.SuppressErrorsInsideForbiddenContainer</c> silently relies
    /// on. That rule drops every error at or below any location a boolean-<c>false</c> property
    /// subschema rejected, and it has no floor on how shallow such a location may be. Today none
    /// exists shallower than a dependency/service/step SUB-property, so it cannot collapse a
    /// document — but nothing in the rule enforces that. A future conditional
    /// <c>properties: { steps: false }</c> or <c>{ environment: false }</c> would sit at instance
    /// depth 1 and reduce every error in the document to that single one, which is the same
    /// "correct today, nothing catches it breaking" shape identified for the containment check
    /// itself.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Structural, because the defect being guarded is "a shallow one was added and nobody
    /// noticed" — a behavioural fixture can only cover shapes somebody thought to write. The
    /// floor is 3 instance segments (so <c>/environment/dependencies/&lt;name&gt;</c> is the
    /// shallowest tolerated container); measured minimum across the composed schema is 4, i.e.
    /// one segment of headroom, so this is a floor rather than a golden that churns whenever a
    /// clause moves.
    /// </para>
    /// <para>
    /// Measured against the committed GOLDEN rather than a locally composed schema, for two
    /// reasons: the golden is the full 25-provider composition (a locally composed one would need
    /// this file to carry its own copy of the Core assembly list, and a one-provider composition
    /// would leave every provider fragment's own forbidden properties unmeasured), and it is the
    /// artefact a reviewer actually inspects when <c>VOUCHFX_REGEN_SCHEMA=1</c> rewrites it. The
    /// two are pinned byte-identical by <c>SchemaFreezeTests.ComposedV1Schema_MatchesGolden_ByteForByte</c>,
    /// so this measures the live schema by proxy and fails in the same commit that would
    /// introduce a shallow declaration.
    /// </para>
    /// <para>
    /// Only <c>properties/&lt;name&gt;: false</c> counts — the exact shape
    /// <c>SchemaErrorCollector.IsForbiddenPropertyShape</c> recognises and this rule keys
    /// on. An <c>additionalProperties: false</c> / <c>unevaluatedProperties: false</c> closure is
    /// a DIFFERENT shape that never seeds a forbidden container, so it is walked through but
    /// never recorded.
    /// </para>
    /// </remarks>
    [Fact]
    public void ComposedSchema_DeclaresNoForbiddenPropertyShallowerThanTheSuppressionFloor()
    {
        const int floorSegments = 3;

        var goldenPath = Path.Combine(AppContext.BaseDirectory, "Golden", "composed-schema.v1.json");
        using var schemaDocument = JsonDocument.Parse(File.ReadAllText(goldenPath));

        var found = new List<(string Pointer, int Depth)>();
        CollectForbiddenPropertyDepths(
            schemaDocument.RootElement, schemaDocument.RootElement, "#", 0,
            new HashSet<string>(StringComparer.Ordinal), found);

        // Vacuity guard: a walk that silently stopped matching would make the floor assertion
        // below pass over an empty list. Anchored on the declaration THIS series added (REQ-021's
        // 'security' block on a non-kafka dependency), which is stable under provider churn in a
        // way a raw count is not.
        Assert.Contains(found, f =>
            f.Pointer.EndsWith("/then/properties/security", StringComparison.Ordinal) && f.Depth == 4);

        var tooShallow = found
            .Where(f => f.Depth < floorSegments)
            .Select(f => $"{f.Pointer} (instance depth {f.Depth})")
            .ToList();

        Assert.True(tooShallow.Count == 0,
            $"A boolean-'false' property declaration at instance depth < {floorSegments} lets " +
            "SuppressErrorsInsideForbiddenContainer collapse an entire document's errors to one. " +
            "Either give the rule an explicit depth floor or move the declaration deeper:" +
            Environment.NewLine + string.Join(Environment.NewLine, tooShallow));
    }

    /// <summary>
    /// Walks <paramref name="node"/> recursively, recording every <c>properties/&lt;name&gt;: false</c>
    /// declaration together with the INSTANCE depth at which it rejects — i.e. the number of JSON
    /// Pointer segments in the shortest instance location it can produce.
    /// </summary>
    /// <remarks>
    /// Depth advances only through applicators that move the instance cursor
    /// (<c>properties</c>, <c>patternProperties</c>, <c>additionalProperties</c>,
    /// <c>unevaluatedProperties</c>, <c>items</c>, <c>prefixItems</c>, <c>contains</c>); the
    /// in-place applicators (<c>allOf</c>/<c>anyOf</c>/<c>oneOf</c>/<c>if</c>/<c>then</c>/
    /// <c>else</c>/<c>not</c>/<c>dependentSchemas</c>/<c>$ref</c>) carry it through unchanged.
    /// Non-schema keywords are not descended into at all, so a <c>false</c> sitting in (say) an
    /// <c>enum</c> array or a <c>default</c> value can never be miscounted as a subschema.
    /// <c>$ref</c> resolution is guarded by a visited set keyed on (target, depth): the composed
    /// schema's ten <c>$defs</c> form a DAG today, and the guard means a future cycle terminates
    /// rather than hanging the suite.
    /// </remarks>
    private static void CollectForbiddenPropertyDepths(
        JsonElement node,
        JsonElement root,
        string pointer,
        int instanceDepth,
        HashSet<string> visitedRefs,
        List<(string Pointer, int Depth)> found)
    {
        if (node.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var member in node.EnumerateObject())
        {
            var childPointer = $"{pointer}/{member.Name}";

            switch (member.Name)
            {
                case "$ref":
                    if (member.Value.ValueKind == JsonValueKind.String &&
                        member.Value.GetString() is { } reference &&
                        reference.StartsWith("#/$defs/", StringComparison.Ordinal) &&
                        visitedRefs.Add($"{reference}@{instanceDepth}") &&
                        root.TryGetProperty("$defs", out var defs) &&
                        defs.TryGetProperty(reference["#/$defs/".Length..], out var target))
                    {
                        CollectForbiddenPropertyDepths(
                            target, root, reference, instanceDepth, visitedRefs, found);
                    }

                    break;

                // Object-valued maps of subschemas, each advancing the instance cursor by one
                // segment. This is the ONLY place a forbidden-property declaration is recorded.
                case "properties":
                case "patternProperties":
                    foreach (var property in member.Value.EnumerateObject())
                    {
                        var propertyPointer = $"{childPointer}/{property.Name}";

                        if (property.Value.ValueKind == JsonValueKind.False)
                        {
                            found.Add((propertyPointer, instanceDepth + 1));
                            continue;
                        }

                        CollectForbiddenPropertyDepths(
                            property.Value, root, propertyPointer, instanceDepth + 1, visitedRefs, found);
                    }

                    break;

                // Single subschemas that advance the instance cursor. A bare 'false' here is the
                // additionalProperties/unevaluatedProperties CLOSURE shape, not the
                // forbidden-property one, so it is deliberately not recorded.
                case "additionalProperties":
                case "unevaluatedProperties":
                case "items":
                case "unevaluatedItems":
                case "contains":
                case "propertyNames":
                    CollectForbiddenPropertyDepths(
                        member.Value, root, childPointer, instanceDepth + 1, visitedRefs, found);
                    break;

                case "prefixItems":
                    var prefixIndex = 0;
                    foreach (var item in member.Value.EnumerateArray())
                    {
                        CollectForbiddenPropertyDepths(
                            item, root, $"{childPointer}/{prefixIndex++}", instanceDepth + 1, visitedRefs, found);
                    }

                    break;

                // In-place applicators: same instance location, so the depth carries through.
                case "allOf":
                case "anyOf":
                case "oneOf":
                    var branchIndex = 0;
                    foreach (var branch in member.Value.EnumerateArray())
                    {
                        CollectForbiddenPropertyDepths(
                            branch, root, $"{childPointer}/{branchIndex++}", instanceDepth, visitedRefs, found);
                    }

                    break;

                case "if":
                case "then":
                case "else":
                case "not":
                    CollectForbiddenPropertyDepths(
                        member.Value, root, childPointer, instanceDepth, visitedRefs, found);
                    break;

                case "dependentSchemas":
                    foreach (var dependent in member.Value.EnumerateObject())
                    {
                        CollectForbiddenPropertyDepths(
                            dependent.Value, root, $"{childPointer}/{dependent.Name}",
                            instanceDepth, visitedRefs, found);
                    }

                    break;

                // Everything else (description, type, enum, required, default, $comment, …) is
                // not a subschema and is deliberately not descended into.
                default:
                    break;
            }
        }
    }
}
