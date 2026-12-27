# Getting Started with vouchfx

**Welcome to vouchfx** — a declarative testing platform for distributed systems.

This 60-minute guide walks you through your first end-to-end integration test: from checking that your environment is ready, through installing the `vouchfx` CLI, authoring a minimal `.e2e.yaml` test file, running it, and interpreting the verdict. By the end, you will have a PASS and a working understanding of how the platform works.

## What is vouchfx?

vouchfx tests **distributed systems end-to-end** by letting you author tests in declarative YAML. A test describes a system under test (REST services, databases, message brokers in Docker containers), then orchestrates their topology, runs ordered steps (HTTP calls, database assertions, scripts) against discovered endpoints, and reports a clear verdict: **Pass**, **Fail**, **Environment error** (infrastructure breakage), or **Inconclusive** (timeout / unmet condition).

The pipeline is: `.e2e.yaml` → validate vs JSON Schema → compile YAML→AST→C#→Roslyn (once) → orchestrate containers via Aspire → execute steps → collect verdict → unload & reset.

This guide focuses on the essentials. For architecture, the provider model, secrets, and advanced features, see the [Technical Architecture Blueprint](01_Technical_Architecture_and_Engineering_Blueprint.md).

## Prerequisites

**What you need on your machine.**

### .NET 10 SDK

Current source targets **.NET 10** (`net10.0`). The global tool needs a .NET 10 or later
runtime, and building from source needs a .NET 10 SDK. Check the SDKs and runtimes installed
on your machine:

```bash
dotnet --list-sdks
dotnet --list-runtimes
```

`global.json` selects SDK 10.0.100 or a later 10.0 feature band. Executables built from this
source use runtime `RollForward=Major`, so they also run on a newer major runtime when .NET 10
is absent, but never on .NET 8 or 9. From 1.5.0 the provider SDK packages (`Vouchfx.Sdk`,
`Vouchfx.Sdk.Testing` and the engine libraries they depend on) target `net10.0` only, so a
provider that references them targets `net10.0`. A `net8.0` target does not by itself stop a provider built against earlier packages loading in the .NET 10 CLI, but one built against `Vouchfx.Sdk` 1.4.0 or earlier references YamlDotNet 16 and is refused by engine 1.5.0 until it is rebuilt against `Vouchfx.Sdk` 1.5.0. Older published tools retain
their original runtime requirements: releases up to v1.2.1 target .NET 8, and the .NET 10 requirement
applies to v1.4.0 and later and to builds of current source.

Run `dotnet --version` from the repository to check the selected SDK. See Microsoft's
[SDK selection rules](https://learn.microsoft.com/en-us/dotnet/core/tools/global-json#rollforward).

### .NET compatibility

The runtime used by vouchfx and the runtime used by your application are separate:

| Use case | Requirement |
|----------|-------------|
| Run a global tool built from current source | A .NET 10 runtime, or a newer major runtime when .NET 10 is absent. A machine with only .NET 8 or 9 cannot run it. Older published packages retain their original runtime policy. |
| Run a self-contained archive or native installer | Uses its bundled runtime; no machine-wide .NET installation is required for the CLI. |
| Build vouchfx from source | SDK 10.0.100 or a later 10.0 feature band, as `global.json` selects. |
| Build an external provider | Reference `Vouchfx.Sdk` 1.5.0 or later and target `net10.0`, the contract target framework from 1.5.0. `vouchfx providers install` selects `net10.0` assets and falls back to `net8.0` ones, so a provider package built for either installs, and a `net8.0` target does not by itself stop a provider loading in the .NET 10 CLI, but a provider built against `Vouchfx.Sdk` 1.4.0 or earlier is refused by engine 1.5.0 and must be rebuilt against `Vouchfx.Sdk` 1.5.0. |
| Test an application packaged as a container image | The image supplies the application's runtime, independently of vouchfx's runtime. |
| Test an application through `environment.services[].project` | Install the SDK/runtime required by that application and ensure the application's SDK selection allows its target framework. |

For applications targeting any .NET version, container images keep the application's build and runtime requirements inside its image. This is the same protocol-based testing model used for applications written in other languages. A `project:` service instead runs through Aspire's project hosting and needs the application's toolchain on the host; the CLI's bundled runtime does not provide that toolchain.

Compatibility workflows test the .NET 10 SDK and runtime in isolation; the separate analyser
job, which builds with the next major SDK, remains advisory. Microsoft's
[runtime selection rules](https://learn.microsoft.com/en-us/dotnet/core/versions/selection)
describe the explicit major roll-forward policy used by executables built from current source.

For the runtime, MCP release, samples validation and `Vouchfx.Sdk` version of the listed Core releases from 1.2.0 onward, see [Version compatibility](compatibility.md).

Microsoft lists .NET 8 and .NET 9 support ending on 10 November 2026, and .NET 10 support ending on 14 November 2028. These are Microsoft's runtime lifecycle dates; see the [official support policy](https://dotnet.microsoft.com/en-us/platform/support/policy) when choosing your application's runtime.

### Docker daemon

vouchfx orchestrates containerised topologies using Docker. The engine starts containers, health-gates them, and cleans them up. Verify Docker is running:

```bash
docker info
```

You should see version and runtime information. On Windows, this typically means [Docker Desktop](https://www.docker.com/products/docker-desktop/) with the Linux engine running; on macOS, Docker Desktop likewise; on Linux, a running `dockerd`.

## Installing vouchfx

Stable Core releases are published on NuGet.org as the `vouchfx` global tool. Install or upgrade
to the latest stable release:

```bash
# Install the latest stable CLI
dotnet tool install --global vouchfx

# Already installed? Upgrade to the latest stable release
dotnet tool update --global vouchfx

vouchfx --version
```

These commands omit `--version` to select the latest stable release. Use `--prerelease` only when
intentionally testing a pre-release. Self-contained platform archives and installers are available on
[the latest stable GitHub release](https://github.com/tomas-rampas/vouchfx/releases/latest).

The global-tool installer places the `vouchfx` command in `~/.dotnet/tools` (`%USERPROFILE%\.dotnet\tools` on Windows). If your shell cannot find `vouchfx` afterwards, add that directory to your `PATH` or open a fresh shell.

**Published `vouchfx` 1.2.1 bundles MySqlConnector 2.4.0.** Its
`tools/net8.0/any/MySqlConnector.dll` has FileVersion 2.4.0, which is inside
[GHSA-473q-m89c-ghf8](https://github.com/advisories/GHSA-473q-m89c-ghf8)
(vulnerable range `< 2.6.1`, severity medium). Only remote (non-loopback, non-Unix-socket)
connections whose connection string uses `VerifyCA` or `VerifyFull`, omits `SslCa`, and
carries a non-empty password are affected; the
[security policy](https://github.com/tomas-rampas/vouchfx/blob/main/SECURITY.md#published-121-tool-and-ghsa-473q-m89c-ghf8)
lists every exclusion. On 1.2.1, set `SslCa`, or use 1.4.0 or later.

**Using vouchfx-mcp?** Keep its CLI at the version required by the installed MCP package. Each MCP release pins exactly one Core version and accepts no other, because its engine pin is an exact match; a newer Core release is not accepted until an MCP release pins it. The [install guide](https://vouchfx-mcp.vouchfx.io/docs/install.html) names the Core version for each MCP release it covers, the [version compatibility](compatibility.md) page lists them against Core releases, and the `ENGINE_PIN` file in each MCP release records it exactly. If you also need another Core version, install the MCP-compatible CLI in a separate tool directory and put that directory first on `PATH` for the MCP server process.

### Native installers

The GitHub release also provides a Windows x64 MSI, a Linux x64 Debian package and a macOS
Apple Silicon package. These contain the .NET runtime; they do not require the .NET SDK.
Download the installer for your platform, then use the corresponding command:

| Platform | Installation | Installed files | Removal |
|----------|--------------|-----------------|---------|
| Windows x64 | `msiexec /i vouchfx-VERSION-win-x64.msi` | `%ProgramFiles%\vouchfx`; system PATH entry | Windows **Installed apps**, or `msiexec /x vouchfx-VERSION-win-x64.msi` |
| Linux x64 | `sudo dpkg --install vouchfx-VERSION-linux-x64.deb` | `/usr/lib/vouchfx`; link at `/usr/local/bin/vouchfx` | `sudo dpkg --purge vouchfx` |
| macOS arm64 | `sudo installer -pkg vouchfx-VERSION-osx-arm64.pkg -target /` | `/usr/local/lib/vouchfx`; link at `/usr/local/bin/vouchfx` | Remove the package-owned files and receipt as described below. |

Replace `VERSION` with the downloaded release version. Open a fresh shell after Windows installation,
then run `vouchfx --version`. Intel macOS users can use the global tool or the `osx-x64` archive.

A macOS package has no built-in uninstall action. Check `pkgutil --files com.vouchfx.cli` first:
its CLI files must be confined to `usr/local/lib/vouchfx` and `usr/local/bin/vouchfx`. Remove those
installed files, then forget the receipt:

```bash
sudo rm /usr/local/bin/vouchfx
sudo rm -r /usr/local/lib/vouchfx
sudo pkgutil --forget com.vouchfx.cli
```

Forgetting the receipt alone leaves the executable installed. After removal, open a fresh shell and
confirm that `vouchfx` is unavailable.

The release workflow gates each native installer upload on a hosted install, discovery through PATH,
the exact candidate CLI version, and removal of its files and registration. Extraction and four-RID
archive/tool launch checks remain separate. The helper is restricted to fresh GitHub-hosted runners;
a configured gate is not evidence that an untested release candidate has passed.

**DCP distribution and supported platforms.** Core `1.0.0` introduced matching Aspire DCP tools
bundled with the CLI: `win-x64`, `linux-x64` (glibc), `osx-x64` and `osx-arm64`. The global tool
contains all four native trees; an archive or installer contains its own platform's tree. Installed
distributions need no source checkout, Aspire workload or warmed NuGet cache. The engine selects the
bundle beside its host assembly, so changing directories does not change the executable it uses.

**Legacy rc.6 and source/custom AppHosts:** `1.0.0-rc.6` lacks this bundled payload; on a clean machine
its container topology fails before Docker starts. Upgrade the global tool to the latest stable release.
If you must retain the legacy package or use an unbundled custom AppHost, supply the exact Aspire tools that build pins
(13.4.2 for rc.6; for a source build, the Aspire version in `Directory.Packages.props`)
through `ASPIRE_DCP_PATH`. Set it to the directory containing `dcp`/`dcp.exe`, not the executable:

```powershell
$env:ASPIRE_DCP_PATH = "$env:USERPROFILE/.nuget/packages/aspire.hosting.orchestration.win-x64/<aspire-version>/tools"
```

This override requires those matching tools to exist; setting a path does not install them. Older
AppHost-based source/custom runners retain their metadata and NuGet-cache fallback. The retired
`dotnet workload install aspire` command is not a remedy. See [DCP troubleshooting](troubleshooting.md#the-aspire-orchestration-component-is-not-installed-could-not-be-located).

## Building vouchfx from source

If you want the latest unreleased engine — or you are contributing — build from source. Clone the repository if you haven't already:

```bash
git clone https://github.com/tomas-rampas/vouchfx.git
cd vouchfx
```

Build the entire solution:

```bash
dotnet build vouchfx.sln
```

This compiles the engine, providers, and the CLI runner. The build takes a minute or two and should produce zero warnings.
Restore also fetches the native DCP tools at `VouchfxDcpVersion` (13.6.5 on current source) into the
NuGet cache. A source CLI uses the path embedded by `Aspire.AppHost.Sdk` when that file exists, and
otherwise probes that same version under `aspire.hosting.orchestration.<rid>`; a 13.4.2 cache entry
does not satisfy the probe. See
[DCP troubleshooting](troubleshooting.md#the-aspire-orchestration-component-is-not-installed-could-not-be-located)
when topology start reports the component missing.

Alternatively, if you want only the CLI (faster), build that project:

```bash
dotnet build src/Cli/Vouchfx.Cli/Vouchfx.Cli.csproj -c Release
```

### Engine capability stamp

A source build admits providers against the `VouchfxEngineVersion` fallback in `Directory.Build.props`, which a unit test keeps equal to the newest version heading in `CHANGELOG.md` (possibly a release still being prepared); the build records that fallback as metadata on `Vouchfx.Engine.Runtime`. `vouchfx --version` prints a different value, the local identity `1.0.0-0.local+<commit>`, which admission does not use. If a provider is refused with `Provider registration refused` and exit code 3, see [Provider requires a newer engine](troubleshooting.md#provider-requires-a-newer-engine).

## Authoring your first test

### The structure of a `.e2e.yaml` file

A test file has four top-level sections; only `steps` is mandatory:

- **`metadata`** — name, owner, tags, description. Used for reporting and for selecting scenarios (`--tag`, `--owner`); it does not change how a step runs.
- **`environment`** — inline `services` (containers under test), `dependencies` (managed Aspire resources like databases), optional `seed` (SQL/fixtures applied after topology is healthy); or an exclusive `source` selecting an owned Compose environment.
- **`variables`** — optional constants pre-loaded into the shared context, available to all steps.
- **`steps`** — the ordered list of actions and assertions (HTTP calls, database queries, scripts, listeners).

### The worked example

Here is a minimal, complete, runnable test. Copy this into a new file `hello-world.e2e.yaml` in your project:

```yaml
metadata:
  name: getting-started-hello-world
  owner: vouchfx-newcomers
  tags: [getting-started, hello-world]
  description: >-
    The first vouchfx test — a single http.rest GET against traefik/whoami.
    Asserts the response is HTTP 200 and captures the container hostname
    via JSONPath for demonstration; any later step could use the captured
    value via {hostname} placeholder substitution.

environment:
  services:
    whoami:
      image: traefik/whoami:v1.11.0
      httpPort: 80

steps:
  - id: whoami-GET-api
    type: http.rest
    target: whoami
    method: GET
    path: /api
    expect:
      status: 200
    capture:
      hostname: "$.hostname"
```

**What each part does:**

| Field | Role |
|-------|------|
| `metadata.name` | Human-readable test name for reports. |
| `metadata.owner` | Team or person responsible; useful for filtering large suites. |
| `metadata.tags` | Labels to select subsets of tests (e.g., `--tag smoke`). |
| `environment.services.whoami` | A named service under test. The `image:` must be a valid OCI image (defaults to Docker Hub). |
| `httpPort: 80` | Tells vouchfx the container listens on port 80; the engine health-gates this port before running steps. |
| `steps[0].id` | Unique step identifier. Used in reporting and for referencing this step's captures in later steps. |
| `type: http.rest` | The step family and provider: make an HTTP request. |
| `target: whoami` | Which service to call (matches a name in `environment.services`). |
| `method: GET` | HTTP verb (GET, POST, PUT, DELETE, etc.). |
| `path: /api` | The URL path. Logically the request goes to `http://<target>:<httpPort><path>`; in practice the engine calls the endpoint Aspire discovers for the container, so reports show `localhost` and an ephemeral proxy port. |
| `expect.status: 200` | Assert the response is HTTP 200. If the status code differs, the step fails. |
| `capture.hostname: "$.hostname"` | JSONPath expression. Extracts the `hostname` field from the JSON response body and stores it in `Vars["hostname"]`. Any later step can reference this as `{hostname}`. |

The `traefik/whoami` container is a tiny utility that responds to any HTTP request with a description of itself: on the `/api` path the response is a JSON object, including a `hostname` field (other paths return a plain-text equivalent). This makes it a perfect pedagogical system under test: it is guaranteed to respond, requires no configuration, and the response contains extractable data.

**Where to save your test file:**

You can save it anywhere in your project tree. For example:

- `examples/getting-started/hello-world.e2e.yaml` (in the vouchfx repo itself, as shipped)
- `tests/e2e/hello-world.e2e.yaml` (a typical project layout)
- Any file ending in `.e2e.yaml`; passing a directory discovers matching files recursively.

### Use your application's Dockerfile

For an inline suite, build your application image before running the test:

```sh
docker build -t my-backend:e2e -f ./app/Dockerfile.e2e ./app
```

Replace the example service's `image` with `my-backend:e2e` and set `httpPort` to
the port your application listens on. The image must be available to the Docker
daemon used by vouchfx. The inline runner starts images; it does not build them.

If you already describe your backend in Compose, put `build.context` and optional
`build.dockerfile` in that manifest and select it through
`environment.source.driver: compose` and a separate binding configuration.
Compose builds the application when vouchfx acquires the environment. Follow the
[Dockerfile and Compose guide](compose-environments.md#build-your-backend-from-a-dockerfile)
for the files, logical target bindings and readiness checks. A Dockerfile alone
is not a source configuration.

## Running your test

You now have the packaged `vouchfx` CLI installed on your PATH (from "Installing vouchfx"). From the repository root (scenario paths resolve relative to your current directory), run the example:

**Using the packaged global tool (recommended):**

```bash
vouchfx run examples/getting-started
```

To run a single file instead of a directory, specify it directly:

```bash
vouchfx run examples/getting-started/hello-world.e2e.yaml
```

These commands run the repository's bundled copy of the example; if you authored your own `hello-world.e2e.yaml` elsewhere (as in the previous section), point `vouchfx run` at that file or directory instead.

This command:

1. Discovers all `.e2e.yaml` files in `examples/getting-started/` (or runs the single file if given).
2. Validates each file against the JSON Schema.
3. For each scenario, starts the container topology (the `whoami` service), health-gates it, runs the steps in order, and collects verdicts.
4. Renders a terminal report with per-step verdicts.

### Building from source (contributors)

If you are building vouchfx from source (as a contributor), you can invoke the CLI directly from its build output instead of the global tool.

**Build the CLI once:**

```bash
dotnet build src/Cli/Vouchfx.Cli/Vouchfx.Cli.csproj -c Release
```

**Run the example from the built binary:**

```bash
src/Cli/Vouchfx.Cli/bin/Release/net10.0/vouchfx run examples/getting-started
```

(On Windows the binary is `vouchfx.exe`, so the command is `…\net10.0\vouchfx.exe run examples\getting-started`.)

**Tip:** Add the `src/Cli/Vouchfx.Cli/bin/Release/net10.0` directory to your PATH (or create an alias `vouchfx`) so you can type just `vouchfx run <path>`. Alternatively, if you prefer to use `dotnet run`, you must pass an **absolute** scenario path (because `dotnet run` executes from the project directory):

```bash
dotnet run --project src/Cli/Vouchfx.Cli/Vouchfx.Cli.csproj -- run "$(pwd)/examples/getting-started"
```

**What a successful run looks like:**

You should see output similar to:

```
Scenario 'getting-started-hello-world' started
  step 'whoami-GET-api' started
  step 'whoami-GET-api': PASS (19 ms)
    provenance:
      captured 'hostname' <- step 'whoami-GET-api' ($.hostname)
Scenario 'getting-started-hello-world': PASS  (pass=1 fail=0 envError=0 inconclusive=0 total=1342 ms)
```

The scenario's `total` is its wall-clock time from `scenario-started` to `scenario-completed`, which includes script compilation and the engine's in-scenario staging, so it is far larger than the single step's 19 ms; topology startup falls outside it.

(Before the scenario line, you may see topology start-up messages. A suite that declares managed dependencies logs one entry for each once its health gates have passed, such as `Dependency 'orders-db' is ready.`; this example declares only a service, so it prints none. Failed health-check attempts are not printed while the topology is starting.)

On an interactive terminal, the verdict is colour-coded and prefixed with a shape glyph: `[+]` for PASS, `[x]` for FAIL, `[!]` for ENV_ERROR, or `[?]` for INCONCLUSIVE. When output is piped (as in CI), glyphs and colours are omitted and you see plain text as shown above. Read the numeric process exit code immediately after the command: `$?` in Bash, or `$LASTEXITCODE` in PowerShell. PowerShell's `$?` is a Boolean success flag.

**If something goes wrong:**

- **ENV_ERROR — HealthGate timeout:** the `whoami` container failed to become healthy. When a health check had reported an error, the message includes the most recent one after `last health-check error:`. Check that Docker is running and can pull `traefik/whoami`. Run `docker pull traefik/whoami:v1.11.0` to warm the cache. Note that a cold image pull can trip a shorter internal DCP per-resource startup window (120 seconds is our outer gate, but DCP has internal timeouts — so pre-pulling and warming images helps on first run).
- **FAIL — assertion error:** a step assertion failed (e.g., the HTTP status was 500, not 200). You will see a diff of expected vs. actual beneath the step line. Verify the service is running and the path `/api` is correct.
- **INCONCLUSIVE — timeout or unmet condition:** the step took longer than its timeout, or a capture expression did not match the response. If the step declares a `timeout` and exceeds it, a `reason:` line under the step says so. Unlikely on localhost; more common with slow networks or overloaded machines.

## The four verdicts

vouchfx keeps four outcomes distinct everywhere (reporting, exit codes, CI gating):

| Verdict | Meaning | Breaks CI by default? |
|---------|---------|---|
| **Pass** | The scenario and all steps succeeded. | No |
| **Fail** | A step assertion failed (e.g., status was 500, not 200). This is a product defect. | **Yes** |
| **Environment error** | Infrastructure broke (container unhealthy, image pull failed, seed failed). | No |
| **Inconclusive** | The engine could not decide (timeout, unmet capture, partition outlasted grace period), or the step did not run because an earlier step failed. | No |

By default, only `Fail` breaks the build. Use `--fail-on-env-error` and
`--fail-on-inconclusive` to gate on ordinary runtime infrastructure and inconclusive outcomes. The
[exit-code reference](01_Technical_Architecture_and_Engineering_Blueprint.md#164-exit-codes) lists
the unconditional checks, and [CI integration](ci-integration.md) explains their precedence,
including why a parse failure prevents a successful exit even when another file passes.

## Generating reports

By default, `vouchfx run` prints a plain-text terminal report. You can also emit:

### HTML report

A self-contained, interactive HTML file with per-step details, captured variables, and the reproducibility envelope (no secret values embedded):

```bash
vouchfx run examples/getting-started --html report.html
```

Open `report.html` in your browser to see a detailed timeline of each step, captured values, and any failures.

### JUnit XML

For CI integration (GitHub Actions, GitLab, Jenkins):

```bash
vouchfx run examples/getting-started --junit results.xml
```

The XML file maps vouchfx verdicts to standard JUnit elements (`<failure>` for Fail, `<error>` for EnvironmentError, `<skipped>` for Inconclusive), so your CI system can ingest and visualise results natively. The `<skipped>` text also names each Inconclusive step that has a [known reason](troubleshooting.md#understanding-the-four-verdicts), with that reason; the `<failure>` and `<error>` text does not. Each `<testcase>` `time` is the scenario's wall-clock duration from its `scenario-started` to its `scenario-completed` event, script compilation included and topology startup excluded, and the suite `time` is their sum, so it is not the run's elapsed time.

### Streaming JSON Lines events

For live tailing and downstream processing (CI progress, real-time analysis, or integration with tools like the vouchfx MCP server):

```bash
vouchfx run examples/getting-started --events-stream events.jsonl
```

The `--events-stream` flag writes the same schema-versioned JSON Lines event records as the buffered `--events` archive, but incrementally as the run proceeds to a tailable file. The engine holds the write handle and grants shared read access; external tools can tail it in real time (UTF-8 without BOM) — useful for:

- **Live CI progress tracking** — display test results to the user as they complete, rather than waiting for the full suite to finish.
- **Downstream consumers** — tools like the vouchfx MCP server or a custom dashboard can read from the stream as events arrive.
- **Structured logging** — integrate vouchfx runs into centralised log aggregation systems.

**Important caveats:**

- **Per-step real-time liveness.** Step and step-attempt events are emitted as each step/attempt completes during the run, not batched at scenario end. For a RETRY step, each polling attempt is observable live as it happens, so you can watch the polling timeline unfold in real time without waiting for the scenario to finish.
- **Parallel mode writes in arrival order.** When you run with `--parallel <n>`, step lines from concurrently-running scenarios interleave by their completion order in the stream, not by declaration order. Each event still carries `runId` and `stepId`, which consumers use to disambiguate steps across an aggregated multi-scenario stream. The `--events` archive (if written) still respects declaration order.
- **Tailing requires shared access.** The engine holds the write handle and grants shared read access; a concurrent reader must open the file with shared read/write access (on Windows, `FileShare.ReadWrite`; on Unix, the file is readable immediately).
- **`--events` and `--events-stream` are independent.** You can use both together; they write to separate files and have no interaction. The `--events` archive remains a buffered, declaration-ordered snapshot written once at the end of the run.
- **Best-effort file path.** If the path is unwritable or incorrect, the engine prints a short diagnostic and continues — a bad stream path does not change the run's verdict or exit code.
- **Cancellation and fault handling.** On a cancelled or faulted run, the live stream may contain partial per-step lines (up to and including the step that was executing) that the authoritative `--events` archive does not — the stream shows progress, the archive is the source of truth.

### All three reports together

```bash
vouchfx run examples/getting-started --html report.html --junit results.xml --events-stream events.jsonl
```

## Advanced: Graceful shutdown for programmatic usage

When vouchfx is launched by a parent process that manages its lifecycle (such as the vouchfx MCP server), use the `--shutdown-on-stdin-eof` flag to enable graceful shutdown:

```bash
vouchfx run ./tests --shutdown-on-stdin-eof
```

When enabled, the engine monitors its standard input stream and gracefully initiates shutdown (equivalent to Ctrl+C) when the stream closes **or becomes unreadable** — the watcher treats a read failure exactly as it treats end-of-stream, and the run says so rather than claiming end-of-stream specifically. This allows the engine's own container and topology teardown to run to completion before the process exits, preventing orphaned containers. This flag is **opt-in and off by default** — normal interactive and CI runs are completely unaffected. If graceful shutdown does not complete within the teardown budget (approximately 30 seconds), the engine force-exits itself, making the flag self-safe — a host that closes stdin is guaranteed termination without needing to send a kill signal. A forced exit always yields exit code 4 (Inconclusive), independent of the `--fail-on-inconclusive` flag.

**Caveat:** do not combine `--shutdown-on-stdin-eof` with runs whose stdin is already closed or redirected-from-nothing (e.g., `< /dev/null`), which would cause the run to cancel immediately.

The engine has also improved its handling of Ctrl+C interruption: when you press Ctrl+C during a run, the engine now allocates approximately 30 seconds for clean container and topology teardown, ensuring orphaned containers and Aspire session networks are no longer left behind. For an immediate hard abort, send SIGKILL or close the terminal.

## Validating without running

The `vouchfx validate` command compiles and validates `.e2e.yaml` files to check whether they are acceptable to the engine, **without** starting any containers, orchestrating a topology, or running steps. It performs the full validation pipeline — JSON Schema validation, parsing, AST construction, provider binding, and Roslyn compilation — but stops before execution. This is ideal for the author loop: tight feedback on syntax and step correctness before paying the Docker startup cost.

```bash
# Validate a single file or all files in a directory (recursive)
vouchfx validate examples/getting-started

# Validate with machine-readable JSON output (for tooling)
vouchfx validate examples/getting-started --json
```

Exit codes for `vouchfx validate`:

| Exit code | Meaning |
|---|---|
| **0** | All scenarios are valid. |
| **2** | Usage error — an unrecognised option or flag, the path is missing, or the path is not a readable .e2e.yaml file or directory. |
| **4** | One or more scenarios are invalid (schema, parse, pipeline, or Roslyn errors). |

The `--json` output carries the schema version and a per-scenario diagnostics list (stage: schema, parse, pipeline, or roslyn), suitable for editor plugins, CI gates, or downstream analysis.

`validate` models an unfiltered pre-flight: each scenario's relative `file:` references resolve against that scenario's own directory in both `validate` and `run`, so a passing `validate` predicts path resolution success. Note: in an unfiltered sequential `run`, the shared topology's seed is applied from the first scenario's directory; in `--parallel` runs, each scenario's topology applies its seed from its own directory.

> **Security note:** `validate` compiles your test in-process using the same Roslyn compiler as `run`, with no sandboxing. This is safe for suites you author and trust, but not for actively hostile input — a malicious `script.csharp` body can exhaust resources or crash the validating process. For use cases involving untrusted input (such as the vouchfx MCP server), isolate validation in a separate worker process.

## Listing step types

The `vouchfx list` command displays the step-type catalogue sealed at startup. Without external providers it contains the twenty-five Core `<family>.<provider>` types shipped with this build. Since Core 1.2.0, the normal CLI also includes providers loaded from `--providers`, `VOUCHFX_PROVIDERS` and the default provider directory; see [external providers](external-providers.md). Providers registered through a custom host or library API are likewise included — there is no silent Core-only filter on the export path.

```bash
# List all step types (default)
vouchfx list

# Get machine-readable JSON (for tooling)
vouchfx list --json
```

Exit codes for `vouchfx list`:

| Exit code | Meaning |
|---|---|
| **0** | Success. |
| **2** | Usage error — an unrecognised option or flag. |
| **3** | Catalogue export failed because a registered step type lacks required metadata (fail-closed; no partial document). |

The `--json` output is a versioned catalogue document carrying the engine version and a sorted array of step types. Each entry includes:

- dotted `type` (`family.provider`), plus separate `family` and `provider` fields
- `requiredFields` and `optionalFields` (type-specific field names from the provider schema fragment)
- `exactlyOneOfGroups` and `atLeastOneOfGroups` (arrays of field-name groups, for a type whose schema requires exactly one, or at least one, of a set of fields — e.g. `script.csharp`'s `[["code", "file"]]`). A field name that appears in one of these groups is deliberately excluded from `requiredFields`/`optionalFields`: it is neither unconditionally required nor freely optional, so listing it in either would misstate the constraint.
- `captureSupported` (boolean; capture is a common language field and is supported on every fragment-backed type)
- `familyIntent` (a short one-liner describing the family's purpose)
- `tier` (`"core"` for a bundled provider, `"community"` for a loaded external provider). The CLI reports both tiers when external providers are loaded. It is `null` only when an in-process host builds the catalogue without saying which providers are Core — the engine never guesses a tier from a name.
- `supportedVerifyModes` (the `verifyMode` values the type accepts, as wire tokens: `["IMMEDIATE", "RETRY"]` for every type, since the engine owns the `RETRY` polling loop for all of them)
- `docsUrl` (a link to the type's section of the [language reference](language-reference.md), e.g. `https://vouchfx.io/language-reference/#httprest`; `null` for a type that is not Core, which the reference does not document, and — like `tier` — `null` for every entry when the catalogue is built without a Core set at all)
- `example` (a complete, minimal `.e2e.yaml` suite exercising one step of the type, as a YAML string; `null` for a type that is not Core, and — like `tier` and `docsUrl` — `null` for every entry when the catalogue is built without a Core set at all). It is exactly what `vouchfx scaffold` produces for that step, without the provenance comments, over the smallest environment the step needs: one service named `app` for the `http` and `metrics-assert` families, one dependency named after its kind (`postgres`, `kafka`, `mailpit`, …) for a type that targets a dependency, and none for `script.csharp`, `trace-expect.otlp` or `webhook-listen.http`, which target nothing declared. A Core type can also get `null`, when its step declares a `target` that this environment cannot supply: the engine withholds an example it knows would fail rather than publish it. No shipped Core type hits this today, because each one either has no `target` or targets a dependency the scaffolder can name after its kind; a future type whose family maps to no known dependency kind would. Every example passes `vouchfx validate`. The values are placeholders that validate, not a meaningful test; replace them before trusting the result. Because dependencies are named after their kind and step ids after their type, examples can be merged: those for `mq-publish.kafka` and `mq-expect.kafka` share one `kafka` dependency.

There is deliberately no `vouched` field. The Vouched badge is an endorsement of a specific version of a Community provider, awarded by maintainer review and recorded in the [provider hub](https://github.com/tomas-rampas/vouchfx-providers)'s registry, which the engine does not read; Core providers are not subject to it. A tool that wants to show it combines `tier` with the hub's registry.

This shape is the contract for integration with tooling such as [vouchfx-mcp](https://vouchfx-mcp.vouchfx.io/) and the VS Code extension. Incomplete metadata fails the entire export rather than omitting fields silently. Within `schemaVersion` 1 the document only ever gains fields, so a consumer should ignore members it does not recognise.

## Redirected text and Unicode

The published `1.0.0` CLI reads redirected stdin and writes redirected stdout and stderr as UTF-8.
Output has no byte-order mark (BOM), including help, diagnostics, schema exports and scaffold YAML.
Send UTF-8 JSON with `vouchfx scaffold --intent -`; a label such as `Café — naïve §1` remains
identical whether the intent comes from stdin or a file, and whether YAML goes to stdout or `--output`.
Decode captured streams as UTF-8. File output keeps its existing UTF-8 format.

Interactive terminal handles retain their existing encoding. The CLI replaces only its own
redirected text wrappers; it does not change a shared Windows console's input or output page.
No `chcp` workaround is needed. JSON commands retain their existing non-ASCII escaping and keys.
Hosts must use an MCP release pinned to this engine's UTF-8 contract; an older MCP decoder must
not be paired with this release. Earlier pre-releases may predate this change.

## Exporting the composed JSON Schema

The `vouchfx schema` command emits the **composed** JSON Schema: the selected root language grammar merged with every registered provider fragment. The default language is v1; use `--schema-version v2` to export v2. Default output is stdout (pipe-friendly); use `--output` to write a file.

```bash
# Print the composed schema to stdout
vouchfx schema

# Write to a file (parent directory must already exist)
vouchfx schema --output ./composed-schema.json

# Export the opt-in v2 language schema
vouchfx schema --schema-version v2 --output ./composed-schema.v2.json

# Pipe to a file
vouchfx schema > composed-schema.json
```

Exporting v2 does not change how a suite is interpreted. Select it in the file explicitly:

```yaml
metadata:
  name: api-check-v2
  schemaVersion: v2
  telemetry: false
```

This fragment replaces only the suite's metadata; retain its environment and steps.
The v2 language adds per-file telemetry suppression. If any selected v2 file sets
`telemetry: false`, the CLI suppresses that invocation's aggregate. Omitting the
language version retains v1; `telemetry: true` never grants telemetry consent.
See the [v2 language specification](02_YAML_DSL_Specification_and_VSCode_Extension_Design.md#13-opt-in-language-schema-v2).

Exit codes for `vouchfx schema`:

| Exit code | Meaning |
|---|---|
| **0** | Success. |
| **2** | Usage error — missing parent directory for `--output`, or an unrecognised option. |
| **3** | Composition or incomplete-metadata failure (a registered provider cannot supply a schema fragment). |

The exported document is draft 2020-12 JSON Schema and includes Core types such as `http.rest` and `db-assert.postgres`. Export never resolves or embeds secrets — only structural schema.

### Library API (in-process hosts)

Hosts that embed the engine, such as custom runners, can call the public API in the **`Vouchfx.Engine.Compilation`** package:

- `Vouchfx.Engine.Compilation.Schema.EngineExport.ComposeSchemaJson(StepKindRegistry)` — composed schema JSON
- `Vouchfx.Engine.Compilation.Schema.EngineExport.BuildCatalogue(StepKindRegistry, engineVersion?)` — catalogue document model
- `EngineExport.BuildCatalogue(StepKindRegistry, engineVersion, coreProviderAssemblies)` — the same document with `tier` stated for every entry, `docsUrl` filled for each Core entry, and `example` filled for each Core entry whose step target the canonical environment can derive (`null` for a Core entry it cannot — see "Listing step types" above); a provider is Core when its type is declared in one of the assemblies you pass. The overload without the set leaves those three fields `null`.
- `EngineExport.SerializeCatalogue(...)` — same wire shape as `vouchfx list --json`

Pass the same frozen `StepKindRegistry` the process uses for validation/run so the export always matches live registration. Incomplete metadata throws `CatalogueExportException` naming the offending step type.

The official [vouchfx-mcp server](https://vouchfx-mcp.vouchfx.io/) uses its pinned CLI as a subprocess; it does not embed these engine APIs. Its offline schema resources come from the vendored engine pin.

## Coverage analysis (the Planner)

As your test suite grows, the **Planner** is a read-only analysis tool that answers the question: **what should I test next?** It intersects three sources — your declared suite set (the `.e2e.yaml` files on disk), your run history (the JSON Lines event archive from `--events-stream` or `--events`), and the available step catalogue — and emits a structured gap report.

```bash
# Analyse your declared suites against run history
vouchfx plan ./tests/e2e --events ./run-history.jsonl

# Exit with code 5 if gaps are found (for CI gating)
vouchfx plan ./tests/e2e --events ./run-history.jsonl --fail-on-gap

# Machine-readable JSON report (for tooling)
vouchfx plan ./tests/e2e --events ./run-history.jsonl --json
```

The Planner identifies:

- **Coverage gaps:** suite never run, step never exercised, dependency not asserted, dependency missing an asserting step type, service missing an HTTP call
- **History-health signals:** step stale (last run >30 days ago), flaky (both passes and failures), fragile (infrastructure errors), inconclusive (timeouts or unmet conditions)
- **Identity issues:** suite names colliding or referencing renamed files

Exit codes for `vouchfx plan`:

| Exit code | Meaning |
|---|---|
| **0** | Successful analysis (regardless of gaps found). |
| **2** | Usage error — bad suite path, empty directory, out-of-range threshold, or missing parent directory for `--output`. |
| **3** | Incomplete catalogue metadata (a provider lacks schema). |
| **5** | Gaps found (only with `--fail-on-gap`). |

Every gap carries structured hints — step types to test, dependency names, suggested step ids — that the **Generator** (`vouchfx scaffold`) consumes directly to draft a skeleton step. This closes the loop: **plan → pick a gap → scaffold → validate → run**.

Thresholds are configurable (`--stale-days N`, `--flaky-min-runs N`, `--fragile-min-env-errors N`, `--inconclusive-min N`) with sensible defaults (30 days, 2 runs, 2 errors, 2 outcomes respectively).

See the [Planner documentation](planner.md) for the full reference.

## Generator / suite scaffold

Authoring is often the adoption bottleneck. vouchfx provides a **Generator** path that turns a **structured intent** (chosen step types, environment outline, step ids) into a **schema-valid `.e2e.yaml` skeleton** grounded in the **live step catalogue** — then you (or an MCP host LLM) fill in real semantics, **validate**, and **run**.

Important boundaries:

- **Free text lives in the host LLM** (for example via [vouchfx-mcp](https://vouchfx-mcp.vouchfx.io/)), not in the engine. The scaffold tool never accepts a natural-language goal string.
- **Scaffold args are structured only**: ordered step types (`family.provider`), optional services/dependencies, and per-step ids (plus optional short labels as comments).
- **No LLM inside the engine** — scaffold, validate, and run are deterministic for a given input and registration.
- Humans are **not** expected to maintain a parallel JSON-intent product as primary UX; YAML remains the suite language. The JSON intent is a thin tool argument for automation and MCP parity.

### CLI: `vouchfx scaffold`

```bash
# Intent file → stdout
vouchfx scaffold --intent ./intent.json

# Write a suite file (parent directory must already exist)
vouchfx scaffold --intent ./intent.json --output ./suites/draft.e2e.yaml

# Pipe intent on stdin
cat intent.json | vouchfx scaffold --intent -
```

Example intent JSON:

```json
{
  "steps": [
    { "id": "get-api", "type": "http.rest", "label": "GET api" },
    { "id": "check-db", "type": "db-assert.postgres" }
  ],
  "services": [ { "name": "api", "image": "traefik/whoami:v1.11.0" } ],
  "dependencies": [ { "name": "db", "type": "postgres" } ]
}
```

The emitted YAML:

- Begins with a **provenance comment** marking the suite as machine-drafted by `vouchfx scaffold`, and that a human must **review before trust** (no timestamps — output is stable for identical input).
- Reflects the provided services/dependencies and step ids in input order.
- Fills **required** provider fields with deterministic placeholders (paths, `SELECT 1`, minimal `expect` blocks, and so on) so the document is **schema-valid** without an LLM fill.
- Never plants secret literals; credential-shaped fields use `${secret:env/SCAFFOLD_PLACEHOLDER}` references only.

Typical host workflow (free text stays outside the tool surface):

1. User describes a goal in the MCP host / chat.
2. The host LLM chooses step types and ids from `vouchfx list --json` (catalogue).
3. Host calls **scaffold** with structured args → YAML skeleton.
4. Host LLM (or human) fills real paths, queries, and expectations.
5. **validate** (`vouchfx validate`) then **run** (`vouchfx run`).

Exit codes for `vouchfx scaffold`:

| Exit code | Meaning |
|---|---|
| **0** | Success — YAML written to stdout or `--output`. |
| **2** | Usage error — missing/unreadable intent, malformed JSON, missing parent directory for `--output`, or an unrecognised option. |
| **3** | Scaffold validation failure — unknown step type, unknown dependency kind, duplicate step ids, empty steps list, or incomplete catalogue metadata. |

### Library API

In-process hosts should call `Vouchfx.Engine.Compilation.Scaffold.SuiteScaffolder.Generate(StepKindRegistry, ScaffoldIntent, engineVersion?)` rather than shelling out when already in-process. Unknown types and dependency kinds throw `ScaffoldException` with clear diagnostics. The same Core registry used for `validate` / `run` keeps CLI and library from drifting.

Scaffold alone does **not** guarantee a green multi-tech `run` without further fill — it guarantees a legal skeleton ready for validation and authoring.

## Next steps

Now that you have a passing test, here's where to go:

### Recipes & cookbook

The [Recipes](recipes.md) page collects common testing patterns: capturing and reusing values across steps, waiting for eventual consistency with `verifyMode: RETRY`, seeding databases, calling webhooks, and publishing/consuming Kafka events. Also see [Common patterns](common-patterns.md) for authoring patterns and [Troubleshooting](troubleshooting.md) for failure modes and fixes.

### Full DSL specification

For step types beyond `http.rest` (database assertions, scripts, message queues, webhooks), see the [YAML DSL specification](02_YAML_DSL_Specification_and_VSCode_Extension_Design.md). It covers:

- Every step family across twenty-five Core providers — eleven families: HTTP calls (`http`: REST, SOAP), database assertions (`db-assert`: PostgreSQL, MySQL, SQL Server, MongoDB, DynamoDB), message publishing (`mq-publish`) and message expectations (`mq-expect`) — both over Kafka, RabbitMQ, NATS, Azure Service Bus, and Redis Streams — cache assertions (`cache-assert`: Redis, Elasticsearch), email (`mail-expect`: SMTP), metrics (`metrics-assert`: Prometheus), storage (`storage-assert`: S3), distributed tracing (`trace-expect`: OTLP), webhooks (`webhook-listen`), and scripts (`script`: C#).
- Capture and placeholder syntax: threading state forward.
- Verifymode: `IMMEDIATE` (assert now) vs. `RETRY` (engine-owned polling with backoff).
- Secrets: reference-only syntax (`${secret:env/NAME}` / `${secret:vault/<kvPath>#<field>}`), resolved at run time, never at compile time.
- Seed: SQL fixtures and warm-up logic applied before the first step.

### Real-world sample applications

For worked end-to-end examples with real C#, Python, and Java services, see the [vouchfx-samples](https://github.com/tomas-rampas/vouchfx-samples) repository. It contains sample applications and complete test suites demonstrating common patterns.

### Architecture Blueprint

For deep understanding of how the platform is built, memory safety, orchestration, and the provider model, read the [architecture blueprint](01_Technical_Architecture_and_Engineering_Blueprint.md).

### CI integration

To run vouchfx tests in GitHub Actions or GitLab CI/CD, see the [CI integration reference](ci-integration.md). The reusable workflow and template handle building, running, and publishing reports.

### Writing a custom provider

Once you're comfortable with the built-in steps, you can write your own. See the [provider hub's implementation guide](https://providers.vouchfx.io/docs/implementing-a-provider.html) for the complete journey from contract to conformance. To use someone else's community provider, see the [consuming guide](https://providers.vouchfx.io/docs/consuming-a-provider.html). For platform-engine details and the frozen v1 contract, see [CONTRIBUTING.md](https://github.com/tomas-rampas/vouchfx/blob/main/CONTRIBUTING.md) and the [`examples/Example.Steps.Echo`](https://github.com/tomas-rampas/vouchfx/tree/main/examples/Example.Steps.Echo) worked example — walk through its README, including the contributor friction log it contains, to understand the author's journey.

## Summary

You now have:

1. ✓ Verified a supported .NET SDK and Docker daemon are installed.
2. ✓ Installed the `vouchfx` CLI (or built it from source).
3. ✓ Authored a minimal `.e2e.yaml` test file.
4. ✓ Run the test and seen a **PASS** verdict.
5. ✓ Generated HTML and JUnit reports.
6. ✓ Learned the four verdicts and their CI implications.
7. ✓ Discovered where to find recipes, the full DSL, and architecture docs.

**The next hour?** Pick a real service from your own codebase, author a test against it, and explore the other step types (database assertions, scripts, message queues). Start with `http.rest` and capture as here; as you grow the test, the DSL spec will guide you through the rest.

Welcome to distributed system testing that you can read and reason about. Happy testing.
