// S05-B-03 — reproducibility envelope assembled by the runner (non-docker).
//
// Proves the runner builds the envelope the way the brief specifies: the hash of
// every distinct secret REFERENCE across the steps' substitutable fields, plus the
// content hash of every applied seed fixture — with provably no resolved secret
// value (§17, docs/02 §3.2.2).
//
// Why these tests do NOT stand up a topology (mirrors SecretRedactionTests):
//   The runner emits the reproducibility-envelope line only AFTER the isolated
//   Roslyn delegate has run against a live topology, which needs Docker.  Per the
//   non-docker pattern already used for provenance/redaction, we exercise the exact
//   internal the runner uses — ScenarioRunner.BuildReproducibilityEnvelope — fed by
//   real StepNodes built from YAML via the live parser + AstBuilder, and a real seed
//   SQL fixture written to a temp directory.  We then build the line with
//   StepEventBuilder.ReproducibilityLine, as the runner does, and assert on it.
//   ReproducibilityEnvelopeWiringTests covers the emission through RunSuiteAsync; the
//   full live end-to-end emission is the Docker M2 scenario.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vouchfx.Engine.Abstractions.Events;
using Vouchfx.Engine.Abstractions.Reproducibility;
using Vouchfx.Engine.Authoring;
using Vouchfx.Engine.Authoring.Ast;
using Vouchfx.Engine.Compilation;
using Vouchfx.Sdk;
using Vouchfx.Steps.HttpRest;
using Vouchfx.Steps.Script.Csharp;
using Xunit;

namespace Vouchfx.Engine.Runtime.Tests;

/// <summary>
/// Non-docker tests for the S05-B-03 reproducibility envelope assembly performed by
/// <see cref="ScenarioRunner.BuildReproducibilityEnvelope"/>.
/// </summary>
public sealed class ReproducibilityEnvelopeRunnerTests
{
    private const string SecretValue = "topsecret-runner-value-9c2e";
    private const string FixtureSqlBody =
        "INSERT INTO orders (id, status) VALUES (1, 'PENDING');\n";

    private static readonly System.Reflection.Assembly[] s_providerAssemblies =
    {
        typeof(HttpRestProvider).Assembly,
    };

    private static readonly StepKindRegistry s_registry =
        StepKindRegistry.BuildAndFreeze(s_providerAssemblies);

    private static ScenarioAst BuildAst(string yaml) =>
        AstBuilder.Build(YamlDocumentParser.Parse(yaml), s_registry);

    private static string Sha256Hex(byte[] bytes)
    {
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLower(CultureInfo.InvariantCulture);
    }

    private static string Sha256Hex(string text) => Sha256Hex(Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// Reproduces the runner's per-scenario envelope emission: build the envelope
    /// via the internal, then its line via <see cref="StepEventBuilder.ReproducibilityLine"/>.
    /// </summary>
    private static string EmitEnvelopeLine(
        ScenarioAst ast,
        string? seedBaseDirectory,
        StepKindRegistry? registry = null,
        IReadOnlyList<ContainerImageDigest>? images = null)
        => StepEventBuilder.ReproducibilityLine(
            "run-repro-runner",
            DateTimeOffset.UtcNow,
            "repro-runner-scenario",
            ScenarioRunner.BuildReproducibilityEnvelope(
                ast, seedBaseDirectory, registry: registry, images: images));

    // -------------------------------------------------------------------------
    // 0. Engine version, provider versions and image digests; no variable values.
    // -------------------------------------------------------------------------

    private const string OneHttpStepYaml = """
        steps:
          - id: call
            type: http.rest
            target: api
            method: GET
            path: /api
            expect:
              status: 200
        """;

    private static readonly string[] s_envelopeKeys =
    {
        "engineVersion", "envSchemaVersion", "fixtures", "images", "providers", "runId",
        "scenarioId", "schemaVersion", "secretReferences", "ts", "type", "v",
    };

    private static readonly string s_imageDigest = "sha256:" + new string('a', 64);

    // Listed out of kind order, so the ordering asserted below is the envelope's own.
    private static readonly StepKindRegistry s_twoProviderRegistry = StepKindRegistry.BuildAndFreeze(
        new[] { typeof(ScriptCsharpProvider).Assembly, typeof(HttpRestProvider).Assembly });

    [Fact]
    public void Envelope_CarriesEngineAndProviderVersions()
    {
        var line = EmitEnvelopeLine(BuildAst(OneHttpStepYaml), null, s_twoProviderRegistry);

        using var document = JsonDocument.Parse(line);
        Assert.Equal(
            HostProviderRegistry.EngineVersion,
            document.RootElement.GetProperty("engineVersion").GetString());

        var recorded = document.RootElement.GetProperty("providers").EnumerateArray()
            .Select(p => (Kind: p.GetProperty("kind").GetString(), Version: p.GetProperty("version").GetString()))
            .ToArray();
        var expected = s_twoProviderRegistry.All
            .Select(p => (Kind: (string?)$"{p.Kind.Family}.{p.Kind.Provider}", Version: (string?)p.Metadata.Version))
            .OrderBy(p => p.Kind, StringComparer.Ordinal)
            .ToArray();
        Assert.True(expected.Length >= 2);
        Assert.Equal(expected, recorded);

        // The scenario has no script step; the registered provider is recorded all the same.
        Assert.Contains(recorded, p => p.Kind == "script.csharp");
    }

    [Fact]
    public void Envelope_CarriesImageDigests()
    {
        var line = EmitEnvelopeLine(BuildAst(OneHttpStepYaml), null, s_twoProviderRegistry, new[]
        {
            new ContainerImageDigest("postgres:16", s_imageDigest),
            new ContainerImageDigest("my-local-build:dev", null),
        });

        using var document = JsonDocument.Parse(line);
        var images = document.RootElement.GetProperty("images").EnumerateArray().ToArray();
        Assert.Equal(2, images.Length);
        Assert.Equal("postgres:16", images[0].GetProperty("reference").GetString());
        Assert.Equal(s_imageDigest, images[0].GetProperty("digest").GetString());
        Assert.Equal("my-local-build:dev", images[1].GetProperty("reference").GetString());
        Assert.False(images[1].TryGetProperty("digest", out _));
    }

    [Fact]
    public void Envelope_NeverCarriesVariableValues()
    {
        const string canary = "variable-value-canary-5b1f";
        var ast = BuildAst($$"""
            variables:
              customer: "{{canary}}"
            steps:
              - id: call
                type: http.rest
                target: api
                method: GET
                path: "/api/{customer}"
                expect:
                  status: 200
            """);
        Assert.Contains(ast.Variables!.Values, value => Equals(value, canary));

        var line = EmitEnvelopeLine(
            ast, null, s_twoProviderRegistry, new[] { new ContainerImageDigest("postgres:16", s_imageDigest) });

        Assert.DoesNotContain(canary, line, StringComparison.Ordinal);

        // The exact key set: a field added later for variables fails here, whatever it is called.
        using var document = JsonDocument.Parse(line);
        Assert.Equal(
            s_envelopeKeys,
            document.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    // -------------------------------------------------------------------------
    // 1. Secret reference hash + fixture content hash present; value absent.
    // -------------------------------------------------------------------------

    /// <summary>
    /// A scenario with a <c>${secret:env/X}</c> header (env set to a known value)
    /// AND a seed SQL fixture on disk must emit a <c>reproducibility-envelope</c>
    /// line that contains the reference hash and the fixture content hash, and NOT
    /// the secret value nor the fixture's raw body (§17, docs/02 §3.2.2).
    /// </summary>
    [Fact]
    public void Envelope_ContainsReferenceHashAndFixtureHash_NotSecretValue()
    {
        var envName = "VOUCHFX_REPRO_RUNNER_" + Guid.NewGuid().ToString("N");
        var rawToken = $"${{secret:env/{envName}}}";

        // A temp seed base directory with a real SQL fixture file.
        var baseDir = Path.Combine(
            Path.GetTempPath(), "vouchfx-repro-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        var fixturesDir = Path.Combine(baseDir, "fixtures");
        Directory.CreateDirectory(fixturesDir);
        var sqlRelative = "fixtures/orders.sql";
        File.WriteAllText(Path.Combine(baseDir, sqlRelative), FixtureSqlBody);

        Environment.SetEnvironmentVariable(envName, SecretValue);
        try
        {
            var yaml =
                $$"""
                environment:
                  services:
                    api:
                      image: traefik/whoami
                  dependencies:
                    orders-db:
                      type: postgres
                  seed:
                    orders-db:
                      sql: [ "fixtures/orders.sql" ]
                steps:
                  - id: call-with-secret
                    type: http.rest
                    target: api
                    method: GET
                    path: /api
                    headers:
                      Authorization: "Bearer ${secret:env/{{envName}}}"
                    expect:
                      status: 200
                """;

            var ast = BuildAst(yaml);
            var line = EmitEnvelopeLine(ast, baseDir);

            var evt = EventStreamJson.FromLine<ReproducibilityEnvelopeEvent>(line);
            Assert.Equal(EventTypes.ReproducibilityEnvelope, evt.Type);
            Assert.Equal("v1", evt.EnvSchemaVersion);

            // ── Secret reference: hash present, value absent. ──────────────────
            var secretDigest = Assert.Single(evt.SecretReferences);
            Assert.Equal("env", secretDigest.Source);
            Assert.Equal(Sha256Hex(rawToken), secretDigest.ReferenceHash);
            Assert.Contains(Sha256Hex(rawToken), line, StringComparison.Ordinal);
            Assert.DoesNotContain(SecretValue, line, StringComparison.Ordinal);

            // ── Fixture: content hash present, raw body absent. ────────────────
            var fixtureDigest = Assert.Single(evt.Fixtures);
            Assert.Equal(sqlRelative, fixtureDigest.Reference);
            Assert.Equal(Sha256Hex(FixtureSqlBody), fixtureDigest.ContentHash);
            Assert.Contains(Sha256Hex(FixtureSqlBody), line, StringComparison.Ordinal);
            // The raw SQL contents (as a value) must never be in the envelope.
            Assert.DoesNotContain("INSERT INTO orders", line, StringComparison.Ordinal);
            Assert.DoesNotContain("PENDING", line, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
            try { Directory.Delete(baseDir, recursive: true); } catch (IOException) { }
        }
    }

    // -------------------------------------------------------------------------
    // 2. Envelope fixture hash matches SHA-256 of raw file bytes via SeedFixtures.
    // -------------------------------------------------------------------------

    /// <summary>
    /// The fixture content hash recorded in the envelope must equal the lower-case
    /// hex SHA-256 of the file's raw bytes — i.e. the same value
    /// <c>SeedFixtures.ComputeContentHash</c> produces (S05-A-02), proving the
    /// envelope reuses the shared routine rather than reimplementing it.
    /// </summary>
    [Fact]
    public void FixtureHash_MatchesRawFileByteHash()
    {
        var baseDir = Path.Combine(
            Path.GetTempPath(), "vouchfx-repro-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        var fixturesDir = Path.Combine(baseDir, "fixtures");
        Directory.CreateDirectory(fixturesDir);
        var sqlRelative = "fixtures/seed.sql";
        var fullPath = Path.Combine(baseDir, sqlRelative);
        File.WriteAllText(fullPath, FixtureSqlBody);

        try
        {
            var yaml = """
                environment:
                  dependencies:
                    orders-db:
                      type: postgres
                  seed:
                    orders-db:
                      sql: [ "fixtures/seed.sql" ]
                steps:
                  - id: noop
                    type: http.rest
                    target: api
                    method: GET
                    path: /api
                    expect:
                      status: 200
                """;

            var ast = BuildAst(yaml);
            var envelope = ScenarioRunner.BuildReproducibilityEnvelope(ast, baseDir);

            var fixture = Assert.Single(envelope.Fixtures);
            var expected = Sha256Hex(File.ReadAllBytes(fullPath));
            Assert.Equal(expected, fixture.ContentHash);
        }
        finally
        {
            try { Directory.Delete(baseDir, recursive: true); } catch (IOException) { }
        }
    }

    // -------------------------------------------------------------------------
    // 3. Missing fixture file → recorded with null hash, no throw.
    // -------------------------------------------------------------------------

    /// <summary>
    /// A seed fixture whose file is absent at envelope-build time must be recorded
    /// with a <see langword="null"/> content hash rather than throwing — the
    /// envelope must never crash a run (the missing file is already an Environment
    /// error in the seed applier, §12.1).
    /// </summary>
    [Fact]
    public void MissingFixtureFile_RecordedWithNullHash_DoesNotThrow()
    {
        var baseDir = Path.Combine(
            Path.GetTempPath(), "vouchfx-repro-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);

        try
        {
            var yaml = """
                environment:
                  dependencies:
                    orders-db:
                      type: postgres
                  seed:
                    orders-db:
                      sql: [ "fixtures/does-not-exist.sql" ]
                steps:
                  - id: noop
                    type: http.rest
                    target: api
                    method: GET
                    path: /api
                    expect:
                      status: 200
                """;

            var ast = BuildAst(yaml);

            // Must not throw.
            var envelope = ScenarioRunner.BuildReproducibilityEnvelope(ast, baseDir);

            var fixture = Assert.Single(envelope.Fixtures);
            Assert.Equal("fixtures/does-not-exist.sql", fixture.Reference);
            Assert.Null(fixture.ContentHash);
        }
        finally
        {
            try { Directory.Delete(baseDir, recursive: true); } catch (IOException) { }
        }
    }

    // -------------------------------------------------------------------------
    // 3b. Unhashable-but-not-absent fixture → same null hash, no throw (issue #466).
    // -------------------------------------------------------------------------

    /// <summary>
    /// A declared seed fixture that cannot be hashed for a reason OTHER than the file being
    /// absent must also be recorded with a <see langword="null"/> content hash — the envelope
    /// must never crash a run, and "absent" was never the only way a fixture fails to hash.
    /// </summary>
    /// <remarks>
    /// <para>
    /// WHAT WAS UNPINNED, AND WHY IT MATTERED (issue #466). <c>ScenarioRunner.
    /// HashFixtureOrNull</c> caught <see cref="FileNotFoundException"/> ALONE.
    /// <c>SeedFixtures.ComputeContentHash</c> has four other routes to the outside world and
    /// none of them raises that type: <c>ArgumentException.ThrowIfNullOrEmpty</c> on an empty
    /// declared path (what this test drives, because it is the one arm reachable
    /// deterministically on every platform), <c>Path.GetFullPath</c> raising
    /// <see cref="ArgumentException"/>/<see cref="PathTooLongException"/>/
    /// <see cref="NotSupportedException"/>, and <c>File.ReadAllBytes</c> raising
    /// <see cref="UnauthorizedAccessException"/> or a plain <see cref="IOException"/> for a
    /// file that is locked, or is deleted in the window between the <c>File.Exists</c> check
    /// and the read. The catch is now the IO family, named, so all of them land here.
    /// </para>
    /// <para>
    /// An escape from here is not merely a bad diagnostic: the envelope is built on the RUN
    /// path, so the throw unwound into <c>ParallelSuiteRunner</c>'s per-slot catch-all and was
    /// classified as <c>Verdict.EnvironmentError</c> — which, on a run that executed nothing,
    /// exits 0 (#390). A one-character YAML typo produced a green CI build.
    /// </para>
    /// <para>
    /// MEASURED RED against the narrow catch: <c>System.ArgumentException : The value cannot be
    /// an empty string. (Parameter 'relativePath')</c> propagating out of
    /// <see cref="ScenarioRunner.BuildReproducibilityEnvelope"/>.
    /// </para>
    /// <para>
    /// THE LOCKED-FILE ARM IS DELIBERATELY NOT DRIVEN HERE. It is the more consequential of the
    /// two in production, but .NET 6 removed <c>FileStream</c>'s advisory locking on Unix, so a
    /// <c>FileShare.None</c> handle blocks a read on Windows and not on Linux — a test built on
    /// it would be a Windows-only pin masquerading as a cross-platform one. Both arms are the
    /// same single <c>when</c> clause, so this test moves if that clause narrows.
    /// </para>
    /// <para>
    /// An empty <c>sql</c> item reaches the envelope rather than being refused upstream:
    /// <c>$defs/seed</c>'s items carry no <c>minLength</c>, and <c>ParseSeedSqlSequence</c>
    /// takes each item's raw scalar text as written. The <c>Assert.Single</c> below is what
    /// proves it arrived — a schema that later rejects it would fail here rather than silently
    /// make this test prove nothing.
    /// </para>
    /// </remarks>
    [Fact]
    public void UnhashableFixturePath_RecordedWithNullHash_DoesNotThrow()
    {
        var baseDir = Path.Combine(
            Path.GetTempPath(), "vouchfx-repro-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);

        try
        {
            var yaml = """
                environment:
                  dependencies:
                    orders-db:
                      type: postgres
                  seed:
                    orders-db:
                      sql: [ "" ]
                steps:
                  - id: noop
                    type: http.rest
                    target: api
                    method: GET
                    path: /api
                    expect:
                      status: 200
                """;

            var ast = BuildAst(yaml);

            // Must not throw.
            var envelope = ScenarioRunner.BuildReproducibilityEnvelope(ast, baseDir);

            var fixture = Assert.Single(envelope.Fixtures);
            Assert.Equal(string.Empty, fixture.Reference);
            Assert.Null(fixture.ContentHash);
        }
        finally
        {
            try { Directory.Delete(baseDir, recursive: true); } catch (IOException) { }
        }
    }

    // -------------------------------------------------------------------------
    // 4. No seed, no secrets → empty arrays, still emits a valid envelope.
    // -------------------------------------------------------------------------

    /// <summary>
    /// A scenario with neither secret references nor a seed block must still produce
    /// a well-formed envelope with empty arrays (the receipt is always emitted).
    /// </summary>
    [Fact]
    public void NoSecretsNoSeed_EmptyArrays()
    {
        const string yaml = """
            environment:
              services:
                api:
                  image: traefik/whoami
            steps:
              - id: plain
                type: http.rest
                target: api
                method: GET
                path: /api
                expect:
                  status: 200
            """;

        var ast = BuildAst(yaml);
        var envelope = ScenarioRunner.BuildReproducibilityEnvelope(ast, seedBaseDirectory: null);

        Assert.Empty(envelope.SecretReferences);
        Assert.Empty(envelope.Fixtures);
        Assert.Equal("v1", envelope.SchemaVersion);

        // The emitted line is valid and round-trips.
        var line = EmitEnvelopeLine(ast, seedBaseDirectory: null);
        var evt = EventStreamJson.FromLine<ReproducibilityEnvelopeEvent>(line);
        Assert.Empty(evt.SecretReferences);
        Assert.Empty(evt.Fixtures);
    }

    // -------------------------------------------------------------------------
    // 5. The same reference in two fields → one digest (dedupe through the runner).
    // -------------------------------------------------------------------------

    /// <summary>
    /// When the same secret reference appears in two substitutable fields (the path
    /// and a header), the envelope records exactly one digest for it (dedupe by the
    /// verbatim token).
    /// </summary>
    [Fact]
    public void SameSecretInTwoFields_OneDigest()
    {
        var envName = "VOUCHFX_REPRO_DEDUPE_" + Guid.NewGuid().ToString("N");
        var rawToken = $"${{secret:env/{envName}}}";

        Environment.SetEnvironmentVariable(envName, SecretValue);
        try
        {
            var yaml =
                $$"""
                environment:
                  services:
                    api:
                      image: traefik/whoami
                steps:
                  - id: call-twice
                    type: http.rest
                    target: api
                    method: GET
                    path: "/api/${secret:env/{{envName}}}"
                    headers:
                      Authorization: "Bearer ${secret:env/{{envName}}}"
                    expect:
                      status: 200
                """;

            var ast = BuildAst(yaml);
            var envelope = ScenarioRunner.BuildReproducibilityEnvelope(ast, seedBaseDirectory: null);

            var digest = Assert.Single(envelope.SecretReferences);
            Assert.Equal(Sha256Hex(rawToken), digest.ReferenceHash);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    // -------------------------------------------------------------------------
    // 5. client-key-password REQ-010 criterion 3 — environment-level security.
    // -------------------------------------------------------------------------

    /// <summary>
    /// REQ-010 criterion 3. A suite declaring <c>environment.…security.clientKeyPassword</c>
    /// must produce an envelope carrying that REFERENCE's hash and not its value.
    /// <para>
    /// This was NOT possible before T5: the envelope's scan iterated <c>ast.Steps</c> only, so
    /// a reference declared in the <c>environment</c> block was invisible to it — a secret the
    /// run genuinely depends on, silently missing from the reproducibility receipt. The scan
    /// now also walks <c>SecuredTargets.Enumerate</c>, the one canonical walk of declared
    /// <c>security</c> blocks.
    /// </para>
    /// <para>
    /// The env var is set to a known value throughout, and the assertion that the value is
    /// absent is therefore meaningful: §17's headline guarantee is that the envelope never
    /// invokes a resolver, so there is no mechanism by which the value could appear.
    /// </para>
    /// </summary>
    [Fact]
    public void Envelope_ContainsTheClientKeyPasswordReferenceHash_NotItsValue()
    {
        var envName = "VOUCHFX_REPRO_CKP_" + Guid.NewGuid().ToString("N");
        var rawToken = $"${{secret:env/{envName}}}";

        Environment.SetEnvironmentVariable(envName, SecretValue);
        try
        {
            // No step carries a secret reference: the ONLY one in the document is the
            // environment-level passphrase, so a green result cannot come from the step scan.
            var yaml =
                $$"""
                environment:
                  services:
                    api:
                      image: traefik/whoami
                      security:
                        profile: mtls
                        endpoint: 8443
                        caCert: certs/ca.pem
                        clientCert: certs/client.pem
                        clientKey: certs/client.key
                        clientKeyPassword: "${secret:env/{{envName}}}"
                steps:
                  - id: call
                    type: http.rest
                    target: api
                    method: GET
                    path: /api
                    expect:
                      status: 200
                """;

            var ast = BuildAst(yaml);

            // Guard the fixture itself: if the authoring layer stopped binding the field, the
            // envelope assertions below would pass vacuously against an absent declaration.
            Assert.Equal(rawToken, ast.Environment!.Services!["api"].Security!.ClientKeyPassword);

            var line = EmitEnvelopeLine(ast, seedBaseDirectory: null);
            var evt = EventStreamJson.FromLine<ReproducibilityEnvelopeEvent>(line);

            var digest = Assert.Single(evt.SecretReferences);
            Assert.Equal("env", digest.Source);
            Assert.Equal(Sha256Hex(rawToken), digest.ReferenceHash);
            Assert.Contains(Sha256Hex(rawToken), line, StringComparison.Ordinal);
            Assert.DoesNotContain(SecretValue, line, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    /// <summary>
    /// The path-valued security fields — <c>caCert</c>, <c>clientCert</c>, <c>clientKey</c> and
    /// <c>serverArtifacts[].source</c> — are deliberately NOT scanned, and the omission is a
    /// rule rather than an oversight: REQ-011 REFUSES a <c>${secret:}</c> in any of them, so a
    /// reference found there names a value the engine is about to reject, and enveloping it
    /// would record a dependency for a run that never happens.
    /// <para>
    /// Asserted rather than merely commented, because a later reader "fixing the gap" by
    /// scanning every security field would silently invert this decision.
    /// </para>
    /// </summary>
    [Fact]
    public void Envelope_DoesNotScanThePathValuedSecurityFields()
    {
        var envName = "VOUCHFX_REPRO_CKP_PATHS_" + Guid.NewGuid().ToString("N");

        // A `${secret:}` in a PATH field — the shape REQ-011 refuses. Whatever the validator
        // does with it, the envelope must not hash it.
        var yaml =
            $$"""
            environment:
              services:
                api:
                  image: traefik/whoami
                  security:
                    profile: mtls
                    endpoint: 8443
                    caCert: "${secret:env/{{envName}}}"
                    clientCert: "${secret:env/{{envName}}}"
                    clientKey: "${secret:env/{{envName}}}"
            steps:
              - id: call
                type: http.rest
                target: api
                method: GET
                path: /api
                expect:
                  status: 200
            """;

        var envelope = ScenarioRunner.BuildReproducibilityEnvelope(
            BuildAst(yaml), seedBaseDirectory: null);

        Assert.Empty(envelope.SecretReferences);
    }
}
