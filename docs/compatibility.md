# Version compatibility

This page records, for the Core releases listed below (1.2.0, 1.2.1, 1.4.0 and the 1.5.0-rc.1 pre-release), the runtime it targets, the `Vouchfx.Mcp` release that pins it, how the samples validated it and the `Vouchfx.Sdk` version published with it.

| Core release | Runtime target | `Vouchfx.Mcp` release that pins it | Samples validation | `Vouchfx.Sdk` version | Notes |
|---|---|---|---|---|---|
| 1.5.0-rc.1 | .NET 10 (engine and CLI); the provider contract libraries target .NET 8 | none | No samples pin or validation at 1.5.0-rc.1 | 1.5.0-rc.1 | Pre-release, not stable and not the latest stable release. No `Vouchfx.Mcp` release pins it, so MCP refuses it. Ships `YamlDotNet` 16.3.0; see [Stable 1.5.0 and new rows](#stable-150-and-new-rows). |
| 1.4.0 | .NET 10 (engine and CLI); the provider contract libraries target .NET 8 | 1.4.0 | `ENGINE_PIN` source build, and published-tool validation with CLI 1.4.0 | 1.4.0 | Ships `YamlDotNet` 16.3.0, with neither the key-alias guard nor the patched library for [GHSA-r5w3-c3gf-w53h](https://github.com/advisories/GHSA-r5w3-c3gf-w53h). Moving to 1.5.0 is the only fix. |
| 1.2.1 | .NET 8 | none | Not validated by the current samples | 1.2.1 | Bundles MySqlConnector 2.4.0; see [below](#mysqlconnector-in-121). |
| 1.2.0 | .NET 8 | 1.1.0 | Source adoption at the 1.2.0 commit, recorded in the samples repository's validation records | 1.2.0 | The version the community providers hub currently builds against (`VouchfxSdkVersion` 1.2.0). |

## MCP releases pin one Core version

Currently, each `Vouchfx.Mcp` release pins exactly one Core version and the handshake is an exact match. A newer Core release is refused until an MCP release pins it. The `ENGINE_PIN` file in each MCP release records the pinned Core version, and the [MCP install guide](https://vouchfx-mcp.vouchfx.io/docs/install.html) names the Core version for each release it covers. A Core release with "none" in the MCP column has no MCP release that accepts it.

## MySqlConnector in 1.2.1

Published `vouchfx` 1.2.1 bundles MySqlConnector 2.4.0, which is inside a published advisory range. See [Installing vouchfx](getting-started.md#installing-vouchfx) for the affected connection settings and the recommended action.

## Registry minimum engine version

Community provider registry entries currently declare `minEngineVersion` `1.0.0`. This page reports that value and does not change it.

## .NET runtime requirements

For the runtimes needed to run the CLI, build from source or test an application, see [.NET compatibility](getting-started.md#net-compatibility).

## Stable 1.5.0 and new rows

No row exists for stable 1.5.0, because no `v1.5.0` tag exists yet. The row is added at release, once the tag exists, as a step of the release checklist in `RELEASING.md`. The 1.5.0-rc.1 row is a pre-release; what happens to it once 1.5.0 ships is chosen at release time.

Stable 1.5.0 ships `YamlDotNet` 18.1.2 (assembly version 18.0.0.0). Every release from 1.0.0 up to and including 1.4.0 ships `YamlDotNet` 16.3.0 (assembly version 16.0.0.0), and so does the 1.5.0-rc.1 pre-release. The key-alias guard that refuses the input of [GHSA-r5w3-c3gf-w53h](https://github.com/advisories/GHSA-r5w3-c3gf-w53h) exists only from 1.5.0-rc.1, so 1.4.0 and earlier have neither it nor the patched library.

From 1.5.0, `YamlDotNet` follows the same major-version rule as `Vouchfx.Sdk`, in every install shape. A provider that references or ships `YamlDotNet` 16 is refused at provider load, with exit code 3, before any step runs. The fix is to rebuild the provider against `Vouchfx.Sdk` 1.5.0; see [Compatibility and trust](external-providers.md#compatibility-and-trust).
