# Vouchfx.Engine.Compilation

The [vouchfx](https://github.com/tomas-rampas/vouchfx) **compile-once pipeline**: the
JSON Schema `DocumentValidator` (JsonSchema.Net, composed from every registered provider's
schema fragment), `CsxAssembler` (splices provider `CsxFragment`s into one script), and
`RoslynScriptCompiler` — emit once to a `MemoryStream`, load into a collectible
`AssemblyLoadContext`, run N times, unload. Never `CSharpScript.EvaluateAsync()`.

## You probably don't want this package directly

This package is published **only** so that
[`Vouchfx.Sdk.Testing`](https://www.nuget.org/packages/Vouchfx.Sdk.Testing)'s dependency
graph resolves from NuGet. It is **versioned, not frozen** — it evolves at the engine's
release cadence, unlike the provider contract.

- Writing a step provider? Reference
  **[`Vouchfx.Sdk`](https://www.nuget.org/packages/Vouchfx.Sdk)** — the frozen v1 contract.
- Testing a step provider? Reference
  **[`Vouchfx.Sdk.Testing`](https://www.nuget.org/packages/Vouchfx.Sdk.Testing)**.

## Calling `CsxAssembler.Assemble` directly

When you pass several steps and one ends as Fail, the later steps still run. Both overloads
behave this way.

YAML suites differ: there, a failed step stops its scenario unless it sets
`continueOnFailure: true`. The engine's YAML pipeline applies that rule. `Assemble` has no
public switch for it.

## Schema and catalogue export

In-process hosts (MCP, custom runners, documentation pipelines) should treat the **running
engine** as the source of truth for step types and schema:

| Entry point | Purpose |
| --- | --- |
| `Schema.EngineExport.ComposeSchemaJson(registry)` | Composed v1 JSON Schema (root + every registered provider fragment) |
| `Schema.EngineExport.BuildCatalogue(registry, engineVersion?)` | Shape-level catalogue (required/optional fields, capture, family intent, supported verify modes) |
| `Schema.EngineExport.BuildCatalogue(registry, engineVersion, coreProviderAssemblies)` | The same, plus each entry's `tier`, a language-reference `docsUrl` for each Core entry, and a validated `example` suite for each Core entry whose step target can be derived (`null` otherwise) |
| `Schema.EngineExport.SerializeCatalogue(document)` | Same wire shape as `vouchfx list --json` |

Both exports cover **all registered** providers in the supplied registry (not Core-only);
the Core assembly set labels entries, it never filters them. Incomplete metadata fails closed
via `CatalogueExportException`. CLI equivalents: `vouchfx schema` and `vouchfx list --json`.

## Learn more

- Documentation: <https://vouchfx.io/>
- Community provider hub: <https://github.com/tomas-rampas/vouchfx-providers>

Apache-2.0.
