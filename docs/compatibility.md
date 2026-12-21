# Version compatibility

This page records, for each stable Core release, the runtime it targets, the `Vouchfx.Mcp` release that pins it, how the samples validated it and the `Vouchfx.Sdk` version published with it.

| Core release | Runtime target | `Vouchfx.Mcp` release that pins it | Samples validation | `Vouchfx.Sdk` version | Notes |
|---|---|---|---|---|---|
| 1.2.0 | .NET 8 | 1.1.0 | Source adoption at the 1.2.0 commit, recorded in the samples repository's validation records | 1.2.0 | The version the community providers hub currently builds against (`VouchfxSdkVersion` 1.2.0). |
| 1.2.1 | .NET 8 | none | Not validated by the current samples | 1.2.1 | Bundles MySqlConnector 2.4.0; see [below](#mysqlconnector-in-121). |
| 1.4.0 | .NET 10 | 1.4.0 | `ENGINE_PIN` source build, and published-tool validation with CLI 1.4.0 | 1.4.0 | |

## MCP releases pin one Core version

Currently, each `Vouchfx.Mcp` release pins exactly one Core version and the handshake is an exact match. A newer Core release is refused until an MCP release pins it. The `ENGINE_PIN` file in each MCP release records the pinned Core version, and the [MCP install guide](https://vouchfx-mcp.vouchfx.io/docs/install.html) names the Core version for each release it covers. A Core release with "none" in the MCP column has no MCP release that accepts it.

## MySqlConnector in 1.2.1

Published `vouchfx` 1.2.1 bundles MySqlConnector 2.4.0, which is inside a published advisory range. See [Installing vouchfx](getting-started.md#installing-vouchfx) for the affected connection settings and the recommended action.

## Registry minimum engine version

Community provider registry entries currently declare `minEngineVersion` `1.0.0`. This page reports that value and does not change it.

## .NET runtime requirements

For the runtimes needed to run the CLI, build from source or test an application, see [.NET compatibility](getting-started.md#net-compatibility).

## Pre-releases and new rows

Pre-release 1.5.0-rc.1 exists on GitHub and NuGet (`Vouchfx.Sdk` 1.5.0-rc.1), but pre-releases are not rows in the table. A row is added only once the stable release is tagged, as a step of the release checklist in `RELEASING.md`.
