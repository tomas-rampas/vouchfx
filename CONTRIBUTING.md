# Contributing to vouchfx

Thank you for your interest in vouchfx. This guide explains how to build and submit a provider — a step type that vouchfx can execute — and the governance model for different tiers of provider maturity.

## Writing a vouchfx Provider

vouchfx providers emit source fragments that the engine compiles into the suite. Implement a provider to add support for a new database, message broker, protocol or assertion. The registry discovers providers at startup; since Core 1.2.0, the CLI can also load external provider assemblies from configured directories. See [external-provider loading](docs/external-providers.md) for installation and discovery. Providers run as trusted code in the engine process, with no sandbox.

### Getting Started

**Install the Provider SDK.** Reference the [`Vouchfx.Sdk`](https://www.nuget.org/packages/Vouchfx.Sdk) NuGet package in a class library that targets `net10.0`, the contract target framework from 1.5.0 (`vouchfx providers install` selects `net10.0` assets and falls back to `net8.0` ones). A `net8.0` target does not by itself stop a provider loading in the .NET 10 CLI, but a provider built against `Vouchfx.Sdk` 1.4.0 or earlier references YamlDotNet 16 and is refused by engine 1.5.0; rebuild it against `Vouchfx.Sdk` 1.5.0. This package is the frozen v1 contract — all interfaces and types you need to implement. Stable SDK packages are published on NuGet.org; the snippets below use the `1.0.0` provider-contract baseline. A provider built against `Vouchfx.Sdk` 1.0.0 loads on engines 1.2.0 to 1.4.0 that support its target framework; engine 1.5.0 needs a provider built against `Vouchfx.Sdk` 1.5.0.

```xml
<PackageReference Include="Vouchfx.Sdk" Version="1.0.0" />
```

**Kafka security emission.** The current source exposes `KafkaSecurityV2Helper.Source` for
custom providers to share Core's versioned helper. Follow the
[SDK opt-in example](src/Sdk/Vouchfx.Sdk/README.md#versioned-kafka-security-helper): update the
helper and emitted call together, contribute Confluent.Kafka compile references, and rebuild only
the provider opting in. Existing providers remain compatible without a rebuild; unchanged
`KafkaSecurityHelper.Source` consumers keep the legacy diagnostics. Never edit a shipped helper
generation's source or reuse its identity for different bytes.

**Use the worked example as a template.** The repository contains [`examples/Example.Steps.Echo`](examples/Example.Steps.Echo) — a complete worked example that walks you through implementing a provider end-to-end, with a friction log and authoring journey documented in its README. [`Example.Steps.Hello`](examples/Example.Steps.Hello) is an even more minimal template: a non-Docker provider that emits a message and asserts it equals a constant, explicitly designed as a copyable skeleton. Start with Echo to see the full journey; copy Hello if you want to build from an ultra-minimal scaffold.

### The Step Type Model

Every step you author has a **step type** of the form `<family>.<provider>`:

- **Family** is the intent or capability — what the step *does* (`http`, `db-assert`, `mq-publish`, `webhook-listen`, `script`).
- **Provider** is the technology — which specific implementation (`rest`, `postgres`, `kafka`, `http`, `csharp`).

Example step types shipped in vouchfx Core: `http.rest`, `db-assert.postgres`, `script.csharp`, `mq-publish.kafka`, `mq-expect.kafka`, `webhook-listen.http`.

If you are building a new assertion on Postgres, your step type is `db-assert.postgres` (already exists — you would contribute to the existing provider). If you are building a new family entirely — say, a load-generation step — your type might be `load-gen.k6` (hypothetical).

### The Provider Contract

A provider is a single class marked with the `[StepProvider]` attribute and implementing four mandatory interfaces from `Vouchfx.Sdk`:

| Interface | Purpose |
|-----------|---------|
| `IStepProvider` | Your provider's identity: the `Kind` (family + provider) and `Metadata` (version, min engine version, licence, authors). |
| `IStepBinder<TModel>` | Deserialise a step's YAML into a strongly-typed model record + supply its JSON Schema fragment. |
| `IStepValidator<TModel>` | Validate a bound model with author-friendly diagnostic messages. |
| `IStepCompiler<TModel>` | Emit the `CsxFragment` — the C# code — that runs inside the compiled delegate. |

Three optional interfaces exist for providers that manage infrastructure:

| Interface | Purpose |
|-----------|---------|
| `IResourceContributor<TModel>` | Declare Aspire resources (databases, message brokers, services) your step requires. |
| `IHostResourceContributor<TModel>` | Declare host-level resources (e.g. a listening port) your step provides to other steps. |
| `IStepDiffRenderer` | Optional: contribute to the rendered output by implementing `CanRender(JsonElement observation)` and `RenderDiff(JsonElement observation)` to render the step's structured observation as a human-readable diff. Throws from either member are contained at the render seam and do not affect the verdict or exit code (issue #485). |

**Your model is a strongly-typed record**, never a `Dictionary<string,object>`. This is what gives the binder, validator, and compiler a compile-time-checked surface to work against. See [`examples/Example.Steps.Hello/HelloConsoleModel.cs`](examples/Example.Steps.Hello/HelloConsoleModel.cs) for the pattern.

```csharp
public sealed record HelloConsoleModel(string Message, string Expected) : IStepModel;
```

The model record must implement `IStepModel`, which is a marker interface from `Vouchfx.Sdk`.

The reflective `StepKindRegistry` discovers your provider at suite startup by scanning the assembly for classes marked `[StepProvider]`. You do not register it by hand; the registry finds it automatically.

### The Hard Rules: CsxFragment Composition (§13.3.1 of the Blueprint)

When your `IStepCompiler<TModel>` emits a `CsxFragment`, five strict rules prevent collisions between providers and keep the memory model sound:

**1. Three fields only.**

- **`RequiredUsings`** — a `IReadOnlyList<string>` of bare namespace strings (e.g., `"System"`, `"System.Text.Json"`). Never inline `using` lines. The engine collects all `RequiredUsings` across all providers, de-duplicates them, and emits them once at the top of the compiled script.
- **`RequiredHelpers`** — a `IReadOnlyList<string>` of nested `static class` definitions. Each class **must be prefixed with your provider id** to avoid collisions — e.g., `DbAssertPostgres_Helpers`, `HelloConsole_Helpers`. Every instance of a given helper must emit byte-identical source (helpers are de-duplicated by name); all per-step data must be passed as arguments, never captured.
- **`StatementBlock`** — exactly one brace-enclosed C# block (e.g., `{ var x = 1; return x; }`). This is where your step's logic lives.

**2. No `using var` in the Roslyn script body.**

The `using var` statement is illegal in a Roslyn script — it causes a parse error regardless of language version. If you need to dispose of a resource, use plain `var` + explicit `.Dispose()` in a `finally`:

```csharp
var resource = AcquireResource();
try
{
    // use resource
}
finally
{
    resource.Dispose();
}
```

**3. Emit bodies as C# 11 double-dollar raw strings (`$$"""…"""`).**

With the double-dollar form, a single `{` or `}` is a **literal brace** (the CSX block's own braces pass through verbatim), and `{{hole}}` is an interpolation hole the engine fills:

```csharp
var block = $$"""
{
    var message = {{messageLiteral}};
    // The above braces are literal; {{messageLiteral}} is a hole.
}
""";
```

Do **not** use the single-dollar form (`$"""…"""`), where `{id}` interpolates and `{{` is the literal brace — it fails as soon as your body contains a CSX code block (any `{` or `}`).

**4. Sanitise step ids before splicing.**

Step ids in YAML can contain hyphens, which are illegal in C# identifiers. Call `CsxFragment.SanitiseId(stepId)` before using the id in emitted variable names:

```csharp
var safeId = CsxFragment.SanitiseId(ctx.StepId); // "my-step-id" → "my_step_id"
var variableName = $"__value_{safeId}";
```

**5. Cross-step state passes only through `Vars`.**

The emitted CSX runs in a collectible `AssemblyLoadContext` and touches the host environment **only** through the engine-injected `Vars` global (a `ScriptGlobalVariables` dictionary). Your step must:

- **Read** earlier steps' captured state from `Vars` using keys defined by those steps.
- **Write** your step's outcome and any captured values into `Vars` under keys the engine provides (e.g., `VarKeys.Outcome(safeId)`).

Never assume variables declared by another provider will be in scope. Never use static handles to reach back to the host engine.

### Reserved Namespaces (§5.6 of the Blueprint)

Two namespace prefixes are **reserved** and will be **refused at suite startup** if a customer DLL declares them:

| Prefix | Owner |
|--------|-------|
| `Vouchfx.Engine.*` | The vouchfx engine (compilation, orchestration, verdict taxonomy, reporting). |
| `Vouchfx.Steps.*` | Core providers delivered by the vouchfx team. |

**Your provider must use its own namespace.** The worked example uses `Example.Steps.Hello`. A real provider you contribute might use `MyOrg.Steps.Kafka` or `Vouchfx.Community.Snowflake` — anything that is not `Vouchfx.Engine.*` or `Vouchfx.Steps.*`.

### Testing Your Provider

You have two complementary paths for testing:

#### (a) Unit-test the provider's contract pipeline

Reference the `Vouchfx.Sdk` NuGet package plus `Vouchfx.Sdk.Testing` in your test project:

```xml
<PackageReference Include="Vouchfx.Sdk" Version="1.0.0" />
<PackageReference Include="Vouchfx.Sdk.Testing" Version="1.0.0" />
```

A provider built against `Vouchfx.Sdk` 1.0.0 loads on engines 1.2.0 to 1.4.0 that support its target framework; engine 1.5.0 needs a provider built against `Vouchfx.Sdk` 1.5.0.

You can then exercise your provider's `Bind`, `Validate`, and `Emit` stages directly using the public `Vouchfx.Sdk.Testing.Contexts` implementations:

```csharp
using Vouchfx.Sdk;
using Vouchfx.Sdk.Testing.Contexts;

// Test just the Emit stage with a TestCompileContext
var ctx = new TestCompileContext(
    stepId: "my-step",
    suiteNamespace: "MyProviderTests",
    captureExprs: null); // Omit to use an empty capture map

var fragment = myProvider.Emit(model, ctx);

// Assert on the fragment's required usings, helpers, and code generation
Assert.Contains("System.Text.Json", fragment.RequiredUsings);
```

The `TestCompileContext` constructor takes:
- `stepId` (string, required)
- `suiteNamespace` (string, optional, defaults to `"VouchfxGenerated"`)
- `captureExprs` (`IReadOnlyDictionary<string, CaptureExpr>?`, optional, defaults to empty)

#### (b) Run end-to-end without Docker using `ProviderTestHarness`

For providers with no infrastructure dependency, use the `ProviderTestHarness` to run a complete single-step scenario — schema validation, binding, validation, emission, compilation, and execution — all in one call:

```csharp
using Vouchfx.Sdk.Testing;

const string yaml = """
    steps:
      - id: my-step
        type: myprovider.kind
        field1: value1
    """;

var result = await ProviderTestHarness.RunSingleStepAsync(
    yaml,
    typeof(MyProvider).Assembly,
    stepId: "my-step");

Assert.True(result.IsPass);
Assert.Empty(result.SchemaErrors);
Assert.Empty(result.ValidationErrors);
```

Expected failures (schema or model validation) return `Verdict == null` with the error list populated; a genuine Roslyn compile error throws. This end-to-end path is dependency-free — no Docker needed.

**For Docker integration tests:** If your provider manages infrastructure (databases, message brokers), the worked example ([`examples/Example.Steps.Hello.Tests/HelloConsoleFixtureTests.cs`](examples/Example.Steps.Hello.Tests/HelloConsoleFixtureTests.cs)) shows the pattern you would use within the vouchfx repository for full orchestration testing. That fixture runs the engine's own compile-and-run pipeline end-to-end with a live Aspire topology. The `Vouchfx.Sdk.Testing.ProviderTestHarness` is the published, out-of-repo equivalent for dependency-free steps; a provider with infrastructure still needs a Docker integration test against the real engine to validate orchestration.

**Run your dependency-free tests locally:**

```bash
dotnet test YourProvider.Tests -c Release --filter "requires!=docker"
```

**Include Docker integration tests** if your provider uses infrastructure. You would author those tests against the engine's topology in the repository's own test suite, or ship your provider as a separate repository with its own Docker-based integration fixture.

Pull requests to this repository do not run the Docker suites automatically. If your change touches a provider or the topology, run them before you ask for merge. If you work from a fork, run the `requires=docker` tests locally, or run the `CI` workflow from your own fork's Actions tab once Actions is enabled there (select **Run workflow** and pick your branch). Maintainers with write access can dispatch it on a branch of this repository.

### Governance Tiers

All vouchfx providers are governed in two tiers, all Apache-2.0. This is how the community grows the platform without the platform team implementing every database or broker.

**Core** — twenty-five providers shipped by the vouchfx team as part of the engine release, organised across eleven families:
- HTTP: `http.rest`, `http.soap`
- Database assertion: `db-assert.postgres`, `db-assert.sqlserver`, `db-assert.mysql`, `db-assert.mongodb`, `db-assert.dynamodb`
- Cache and search assertion: `cache-assert.redis`, `cache-assert.elasticsearch`
- Message publishing: `mq-publish.kafka`, `mq-publish.rabbitmq`, `mq-publish.nats`, `mq-publish.azureservicebus`, `mq-publish.redis`
- Message expectation: `mq-expect.kafka`, `mq-expect.rabbitmq`, `mq-expect.nats`, `mq-expect.azureservicebus`, `mq-expect.redis`
- Webhook listening: `webhook-listen.http`
- Email assertion: `mail-expect.smtp`
- Metrics assertion: `metrics-assert.prometheus`
- Storage assertion: `storage-assert.s3`
- Distributed tracing assertion: `trace-expect.otlp`
- Scripting: `script.csharp`

Core providers are bundled with the engine, versioned together, and fully supported by the platform team. The authoritative list is always the composed JSON Schema generated by the engine (see `docs/02 §8.2`).

**Community** — providers listed in the [`vouchfx-providers` repository hub](https://github.com/tomas-rampas/vouchfx-providers), either in external repositories or as hub-hosted source. Community providers are **not** bundled with the engine but are discoverable in the registry. The optional **Vouched badge** recognises providers that have passed a published rubric and were reviewed by a maintainer:

- The provider's integration-test fixture passes on the official matrix (the engine's main branch plus the two preceding minor versions).
- The provider's README contains worked examples covering at least three realistic use cases and a known-limitations section.
- Security sign-off completed: credential handling reviewed for correctness, transitive dependency vulnerabilities scanned (zero high-severity at review), TLS defaults inspected, no telemetry phoning home, package signature verified.
- The licence is Apache-2.0 (or compatible).
- The provider declares a `MinEngineVersion` compatible with the engine's current major version.
- At least one platform-team maintainer has read the emitted CSX for the provider's representative steps and confirmed it follows the CsxFragment composition contract in the architecture blueprint's section 13.3.1.

Hub-hosted Community providers are published as individual NuGet packages from the hub's packaging pipeline (pack gate + tag-driven publish workflow); the SDK is restorable from NuGet.org and the first community package (`Vouchfx.Community.JsonRpc`) is published, with the rest following as maintainers cut release tags. Authors whose provider does not yet meet the rubric remain listed but unbadged, and the rubric itself is the actionable feedback for earning the Vouched badge.

### Submitting Your Provider

1. **Develop** against the `Vouchfx.Sdk` NuGet package and the worked example.
2. **Write tests** following the fixture pattern; ensure they pass locally.
3. **Document** the provider with a README that covers use cases, known limitations, and any configuration.
4. **Publish** your provider as a NuGet package under Apache-2.0 (or submit as hub-hosted source).
5. **Announce** — open an issue on the [`vouchfx-providers` repository](https://github.com/tomas-rampas/vouchfx-providers) describing the provider; the maintainers will add it to the registry index and test compatibility.
6. **(Optional) Request the Vouched badge** — once listed, open a vouched-request issue on the [`vouchfx-providers` repository](https://github.com/tomas-rampas/vouchfx-providers) with your integration tests and security sign-off evidence. The maintainers will review and award the badge if the rubric is met.

### Questions?

Refer to:

- **Worked examples:** [`examples/Example.Steps.Echo`](examples/Example.Steps.Echo) — a complete, fully-documented provider with its authoring journey; [`Example.Steps.Hello`](examples/Example.Steps.Hello) is an even more minimal copyable template. The hub's first Community-tier provider, [`community/Vouchfx.Community.JsonRpc`](https://github.com/tomas-rampas/vouchfx-providers/tree/main/community/Vouchfx.Community.JsonRpc), is the canonical real-world reference, demonstrating a complete protocol provider with substitution, capture, negative testing and the four-verdict mapping; the hub's [implementation guide](https://providers.vouchfx.io/docs/implementing-a-provider.html) walks the end-to-end provider workflow.
- **The architecture blueprint:** [`docs/01_Technical_Architecture_and_Engineering_Blueprint.md`](docs/01_Technical_Architecture_and_Engineering_Blueprint.md) — section 13 covers provider architecture in detail, section 13.3.1 the CsxFragment composition rules, section 5.6 the reserved-namespace hygiene rule.
- **Governance:** [`GOVERNANCE.md`](GOVERNANCE.md) — who decides what enters Core, the Vouched badge rubric, commit rights, and dispute resolution.
- **This repository's rules:** [`CLAUDE.md`](CLAUDE.md) — the hard invariants every contributor must honour, including the provider contract and memory-model rules.

## Contributing to the Platform

If you want to contribute to the vouchfx engine itself (rather than writing a provider), start with the [public roadmap](docs/roadmap.md) for where the project is heading, and the architecture and specification documents in [`docs/`](docs/) for how the system is built. [`GOVERNANCE.md`](GOVERNANCE.md) describes how decisions are made.

The Docker integration suites no longer run on pull requests or pushes; they run daily on `main` and on manual dispatch, and the release workflow runs them as a gate on every release run. If your change touches orchestration, topology or the engine, run them on your branch before merging. [This repository's own CI layout](docs/ci-integration.md#this-repositorys-own-ci-layout) explains how.

A pull request that changes only documentation skips the blocking .NET build, test, memory-leak and TLS jobs, the .NET compatibility lanes and the dependency vulnerability scan; the documentation gate, the workflow contract, the site tools tests and the advisory VS Code extension and forward analyser builds still run. A few documentation files, `CHANGELOG.md` and `mkdocs.yml` among them, still trigger a full run because .NET tests read them. The [same section](docs/ci-integration.md#this-repositorys-own-ci-layout) lists what counts as documentation.

All contributions must honour the hard invariants in [`CLAUDE.md`](CLAUDE.md). Documentation prose is British English.

### The emitted-code baseline

`EmittedCodeBaselineTests` (in `tests/Vouchfx.Engine.Runtime.Tests`) pins what each step binds to and the C# the engine emits for every `.e2e.yaml` file in the repository: `examples/`, the test fixtures and corpora, the editor-extension samples, and the gate's own binder-coverage corpus. It runs the front end up to emitted text, so it starts no topology, container or network and never compiles or runs the script. Each suite has a golden under `tests/Vouchfx.Engine.Runtime.Tests/Golden/EmittedCode/`, mirroring its repository-relative path with a `.txt` suffix.

A golden is split into named sections, each starting with a line that begins `@@@@ `, and no two sections share a name:

- The preamble, before the first marker, holds the format version, the suite, the outcome, then the refusal stage or the namespace, and the step count.
- A refusal has one section per diagnostic, numbered `diagnostic 1 of 2`, `diagnostic 2 of 2` and so on.
- Every suite that builds an AST has, for each step, a header section `step N of M` (id, type, provider, model type, retry, timeout), then `step N model`, the bound model as indented JSON, and `step N host-resources`, its host-resource requirements. This holds even when the pipeline refuses the suite later, for example at the security preflight, because the gate binds the steps itself. A step whose `Bind` fails has a `step N bind-failure` section instead, and no later step is bound.
- A suite that emits also has `step N usings`, `step N helpers` (helper class names with SHA-256) and `step N statement-block` for each step, and ends with `assembled-script`, the whole script with helper bodies reduced to name and hash.

A model is written with `System.Text.Json` alone: properties in declaration order, `null` written, enums as names, maps in the order the binder built them. A model member of a type with no library-independent rendering (a YAML node, a delegate, a `Regex`, a `TimeSpan`) fails the gate until `EmittedCodeBaselineModels` gives it one. A failure names the suite, the section, and for a step section the step id and provider.

`tests/Vouchfx.Engine.Runtime.Tests/EmittedCodeCorpus/` holds suites that exist only for this gate. Between them they set the step fields of the 25 Core providers that no other suite binds, and the YAML forms a change to the binder input type has to reproduce: plain and quoted numbers, booleans and null words, `~` and empty values, leading zeros, literal and folded block scalars, flow collections, anchors, quoted and plain scalars reached through aliases, explicit tags and `<<` merge keys. The gate records a step's bound model for every suite that builds an AST, including a suite the pipeline later refuses, so a corpus suite must pass schema validation and build an AST but need not reach emitted code; `otlp-peer-certificate.e2e.yaml` is refused at the security preflight by design and still pins its step's model. Measured by a script that checks each schema field of the 25 Core step types against the steps that have a recorded model, every one of the 195 fields is set by at least one such step (0 never bound); that check looks at the field's presence in the YAML, not at whether each value form is covered, so the forms listed above are what the corpus pins. Their goldens record today's behaviour, not intended behaviour. No other test or tool reads that directory. Add to it when a provider gains a step field.

The gate fails when a bound model or emitted code changes, when a discovered suite has no golden, and when a golden outlives its suite. A new suite therefore needs its golden in the same change. Discovery searches the whole checkout, `.github/` included. It skips build output (`bin`, `obj`, `node_modules`, `TestResults`), named tool and editor state folders, nested checkouts and symbolic links.

Regenerating is legitimate when the change to a bound model or to emitted code is the intended product of your work: a provider's model or generated statements, a helper body, the assembler, or a suite you added or edited. It is not legitimate to regenerate in order to make a refactor pass. A change that is meant to leave binding and emitted code alone, such as changing how a provider reads its YAML, must leave every golden byte-identical, and a diff there is a defect to fix. To regenerate deliberately, run

```bash
VOUCHFX_REGEN_EMITTED_CODE=1 dotnet test tests/Vouchfx.Engine.Runtime.Tests \
  --filter "FullyQualifiedName~EmittedCodeBaselineTests"
```

then review the golden diff and commit it with the change that caused it. Regeneration is refused when `CI` or `GITHUB_ACTIONS` is set, like the other golden gates. The gate runs a suite's `<name>.setup.(sh|ps1)` script first when it has one, as `ExamplesCompileTests` does, so the files that suite declares exist.

Fixed diagnostic formatting, Core provider diff separators and public schema descriptions use ASCII. Diff tables use `|`, `-` and `+`; a literal pipe in a cell is shown as `\u007c`. Preserve Unicode in authored or observed values. Generated CSX comments and frozen SDK `Source` constants retain their existing bytes.

## Handling a security advisory and stale pull requests

A new advisory for a pinned package makes NuGet audit fail the restore on `main` and on every open pull request at once. For maintainers:

1. **Fix `main` first.** When NuGet audit fails the restore on `main`, merge the package update there before you work on any other pull request. No other branch can pass until it contains that fix.
2. **Then update every open pull request**, in this order: security fixes first, then pull requests whose only problem is being behind `main`, then the rest; oldest first within each group. Rebase a branch, do not merge `main` into it. For a Dependabot pull request, comment `@dependabot rebase` and do not push to its branch. Once anyone else has pushed to a Dependabot branch, Dependabot refuses to rebase it. Then either comment `@dependabot recreate`, which discards those edits, or rebase the branch by hand.
3. **Replace a partial security update of a lockstep package.** Some packages are pinned together at one version, such as the `Aspire.*` packages. A Dependabot security update that moves only some of them is superseded by a manual update of the full set. Do not merge it or patch it in place; close it with a link to the full update.
4. **Read the stale pull request alert.** `stale-pr-alert.yml` keeps one open issue, labelled `stale-pr-alert`. It lists each open, non-draft pull request that targets `main` and has been stuck for more than 3 days. Pull requests with another base are not listed. `failing: <check names>` means that those required checks need a fix. The age of such an entry counts from the newest result on the current head, so a re-run or a rebase restarts it. `behind` means that the branch needs a rebase, often because the automatic one met a conflict. A `behind` entry can also be one whose required check failed less than 3 days ago, so look at its checks. The issue closes when the list is empty. If a pull request could not be read, the issue says that the list is incomplete and names it, and the issue is not closed.

   After each push to `main`, `pr-auto-update.yml` rebases up to 10 pull requests that are behind, have a required check result and no failing one. It asks Dependabot to rebase its own. It does not touch drafts, forks or pull requests that target another branch. It does not resolve conflicts and never merges a pull request. GitHub refuses a rebase that would rewrite a workflow file, because the token has no `workflows` permission. Rebase such a pull request by hand and do not add that permission. A rebased pull request with auto-merge enabled then merges by itself once its checks pass. The rebase is a force-push, so a contributor's next local `git push` is rejected until they fetch. Mark a pull request as a draft to opt it out. Each merge restarts CI on every pull request that the run updates.

Before the first scheduled run of the alert, create its label with `gh label create stale-pr-alert`. Creating an issue with a missing label can fail.

The auto-update workflow reads a fine-grained personal access token from `PR_AUTOUPDATE_TOKEN`, a secret of the `pr-auto-update` environment; without it the workflow does nothing and succeeds. A maintainer creates that environment with a deployment branch policy that allows only `main` and with no required reviewers. Store the token as a secret of that environment, never as a repository secret, which any branch of this repository could read. If the environment does not exist yet, GitHub creates an unprotected one on the first run. The secret is absent there, so the workflow does nothing and succeeds. Set the branch policy first, even if the environment already exists, and store the token only after that. Check it before you store the token: `gh api repos/tomas-rampas/vouchfx/environments/pr-auto-update --jq .deployment_branch_policy.custom_branch_policies` must print `true`, and `gh api repos/tomas-rampas/vouchfx/environments/pr-auto-update/deployment-branch-policies --jq '[.branch_policies[].name]'` must print `["main"]`. An environment without a policy prints an empty line for the first command.

The workflow does all its reading with its own token, which has read permissions only. The personal token is used only to write: to rebase a branch and to comment `@dependabot rebase`. Limit the personal token to this repository only, with the repository permissions `contents: write` and `pull-requests: write` and nothing else (GitHub adds read access to metadata itself), and give it an expiry date. The token acts as its owner, including any ruleset bypass the owner has. After you create it, start the workflow by hand while a pull request that is not a draft and not Dependabot's is behind with passing checks, and look for the line `PR #<number>: rebased` in the log. If GitHub refuses a read or a write because of a token or a rate limit, the run stops and fails. A refused read concerns the workflow's own token or a rate limit, not the personal token. To rotate it, create a new token with the same scope before the old one expires, replace the environment secret, start the workflow by hand to check it, then revoke the old token. The check counts only if the log shows `PR #<number>: rebased`. The line `PR #<number>: asked Dependabot to rebase` proves only that the token can comment, and a run that updates nothing does not test it. Revoke and replace it at once if it may have leaked.

## Licence

All contributions are made under the Apache-2.0 licence and must be compatible with it. See [`LICENSE`](LICENSE).

## Building the documentation site locally

The documentation site is built with **Material for MkDocs**, live at https://vouchfx.io/. Run all of the following from the repository root (the config's snippet paths resolve against the working directory):

```bash
# Install dependencies
py -3.12 -m pip install -r requirements-docs.txt

# Build the static site
mkdocs build --strict

# Serve locally with live reload
mkdocs serve
```

Pass `VOUCHFX_SITE_FACTS=offline` to skip live fact resolution when authoring offline (uses the fallback cache). Version numbers and registry counts are resolved at build time via `{{fact:...}}` tokens — the same tokens as before, now applied by MkDocs hooks rather than a standalone script. When writing documentation prose, do not hard-code version numbers — use a fact token or reference the mechanism ("the current release") so pages cannot silently rot.

`site-publication-inputs.json` lists the reviewed public inputs under `docs/`,
`site/` and `overrides/`, plus the three root snippet sources. Before adding or
renaming a page, image, raw text file, stylesheet or template, review its intended
public content and add its exact repository-relative path to this manifest in
the same PR. Do not generate entries from a directory scan or use wildcards.
Unregistered tracked and untracked files, missing entries, path aliases and
symlink/reparse inputs refuse the build before rendering; the deployment gate
checks the manifest again. The two established private docs paths remain excluded
and cannot be registered. This controls which files may publish; reviewers must
still check edits to approved files for confidential content.

Snippet includes may target only `README.md`, `CHANGELOG.md` or `GOVERNANCE.md`.
The early hook and deployment gate both enforce this, including nested includes.
Ranges and named sections are supported only when the target has no snippet
marker tokens, apart from standalone, unescaped section boundaries such as
`--8<-- [start:example]` and `--8<-- [end:example]`. Partial targets containing
nested includes or literal snippet-marker examples are refused because selection
can change their parsing context. Use a whole-file include for those targets.
Page metadata must not contain snippet-marker tokens: MkDocs removes metadata
before rendering, which could change the block context of later includes. Put
include syntax and literal marker examples in the page body instead.

The publication gate runs `python scripts/check_site.py _site` (on Windows, `py -3.12` works in place of `python`) to enforce the confidentiality boundary, reject internal planning identifiers in static rendered text (including literal HTML text and embedded `iframe srcdoc` documents), visible control labels, published JSON keys and values, and all five public schema description sources (actual HTML source comments/script/style bodies and recognised schema string annotations remain permitted), detect unresolved facts, validate redirects, and require robots.txt and sitemap.xml. Text files are limited to 8 Mi characters; each decoded embedded document to 1 Mi characters, nesting to eight levels, and shared parsing work per file to 32 Mi characters and 16,384 documents. External frame URLs are not fetched, and CSS/JavaScript is not executed. Published JSON retains every member, including repeated names; keys and values are analysed independently, subject to the recognised schema annotation exception. Conflicting schema declarations cannot grant that exception. XML CDATA contributes literal character data, contiguous with surrounding XML text; script/style element names have no HTML source exemption in XML. In JSON DATA, CDATA, IGNORE, INCLUDE, RCDATA and TEMP wrappers require valid headers and preserve adjacency between their bodies and surrounding text. The if, else and endif markers form boundaries; their condition text remains DATA and receives inline projection. Valid unfinished bodies are still scanned at end of input; unsupported headers and unfinished DATA tag syntax are refused safely. These DATA wrappers have no source exemption. Declaration, bogus-comment and processing-instruction openers form boundaries in JSON DATA; their bodies receive inline projection, including unfinished input. Malformed closing tags in DATA are refused safely, and each fragment is decoded only once. It also blocks any built-output reference to the retired GitHub Pages default host, and validates the landing page's og:image/twitter:image social-share card end to end (`check_og_image_asset` — see GitHub issues #297/#298 for the incident it closes): tag presence and domain-absolute URLs, the referenced asset's existence, a decoded PNG reporting exactly 1200×630 at ≤300 KB with opaque pixels for the background, violet and cyan hex tokens in site/styles.css, and that `og:image:width`/`og:image:height`/`og:image:alt`/`twitter:card` are all present and agree with the real asset. `scripts/og-card/` is the committed source (a parameterised HTML template plus a render script) for regenerating that card — see its README before hand-editing `site/og-image.png`. It also confirms the AI Companion design doc's mermaid diagram actually rendered client-side, and that Material's mermaid CDN reference was rewritten to the pinned URL and nothing else slipped through (`check_mermaid_diagram_rendered`, `check_no_unpkg_mermaid_reference`, `check_pinned_mermaid_url_present`). This gate is required in CI (`.github/workflows/pages.yml` and the `docs-build` job in `.github/workflows/build.yml`) and should be run before submitting documentation changes. Run `python -m pytest scripts/site-tools/tests -q` for its regression tests; the `site-tools-tests` job in `.github/workflows/build.yml` runs that suite for every pull request.

The static-text scanner is shared with the satellite sites. To run it on its own,
install the local helper with `python -m pip install -e scripts/site-tools`, then
run `python -m vouchfx_site_tools.check_private_identifiers _site`. This checks
rendered prose only; continue running the complete engine publication gate
above. See [the helper's guide](scripts/site-tools/README.md#private-identifier-validation)
for the callable API, JSON Schema exceptions and limits. Its command and scanner
use the standard library; the Markdown/Pygments imports are deferred until the
site generator renders or builds.

Diagrams use a fenced code block tagged with the `mermaid` language (see `docs/04_AI_Companion_Feasibility_and_Design.md` section 3.3 for a worked example). `mkdocs.yml`'s `pymdownx.superfences` `custom_fences` maps that fence to a `<pre class="mermaid">` container, which Material's theme bundle renders client-side — lazily, only on a page that actually has one. That bundle's built-in loader is hard-coded to fetch mermaid from an unpinned `unpkg.com` major-version URL, so `scripts/site_hooks/pin_mermaid.py` — the final build hook listed in `mkdocs.yml`'s `hooks:` — rewrites that one URL post-build to a pinned jsdelivr version (currently mermaid 11.16.0), without disturbing the lazy, per-page fetch itself. The three publication-gate checks named above exist because none of this is visible to `mkdocs build --strict`: mermaid is parsed entirely client-side, so a broken fence, an unpinned CDN reference, or a mis-pinned replacement URL would otherwise all build clean and only fail silently in a visitor's browser.

Sibling repositories trigger a rebuild here through the `repository_dispatch` trigger in `.github/workflows/pages.yml` (the workflow's `notify` job is the outbound half — it tells the siblings when this repo's own docs change). `scripts/check_docs_drift.py` (run weekly and on demand by `.github/workflows/docs-drift.yml`) crawls all five project sites for broken links, leaked internal-planning terminology, and facts that have drifted out of sync with their live source; findings are filed to a single tracking issue labelled `docs-drift`.
