# vouchfx Troubleshooting

This guide covers real failure modes, what they mean, and how to fix them.

**Quick index:**
- [Docker is not running or not reachable](#docker-is-not-running-or-not-reachable)
- [Transient image pull corruption: "short read" or "unexpected EOF"](#transient-image-pull-corruption-short-read-or-unexpected-eof)
- [The Aspire orchestration component is not installed / could not be located](#the-aspire-orchestration-component-is-not-installed-could-not-be-located)
- [EnvironmentError: HealthGate timeout of 00:00:20](#environmenterror-healthgate-timeout-of-000020)
- [Every port-publishing container fails at startup ("should have valid address at this point")](#every-port-publishing-container-fails-at-startup-should-have-valid-address-at-this-point)
- [Private registry and air-gapped operation](#private-registry-and-air-gapped-operation)
- [Discovery root does not exist (dotnet run path resolution gotcha)](#discovery-root-does-not-exist-dotnet-run-path-resolution-gotcha)
- [Script body, document, and YAML expansion limits](#script-body-document-and-yaml-expansion-limits)
- [Isolated script compilation (`--isolate-compile`)](#isolated-script-compilation-isolate-compile)
- [GitHub Actions rejects the requested .NET SDK](#github-actions-rejects-the-requested-net-sdk)
- [A CI recipe build reports NU1903](#a-ci-recipe-build-reports-nu1903)
- [Understanding the four verdicts](#understanding-the-four-verdicts)
- [Secret leakage in exception messages](#secret-leakage-in-exception-messages)
- [Build fails with warnings-as-errors](#build-fails-with-warnings-as-errors)
- [Aspire topology timeouts or hangs](#aspire-topology-timeouts-or-hangs)
- [Steps run but assertions fail](#steps-run-but-assertions-fail)
- [Capture fails or placeholder is empty](#capture-fails-or-placeholder-is-empty)
- [Step is Inconclusive because an earlier step failed](#step-is-inconclusive-because-an-earlier-step-failed)
- [Kafka messages not consumed (ordering or timing)](#kafka-messages-not-consumed-ordering-or-timing)
- [RabbitMQ: message not in queue (ownership, durability, publish-after-declare)](#rabbitmq-message-not-in-queue-ownership-durability-publish-after-declare)
- [NATS: Inconclusive verdict on mq-expect.nats (stream created after publish — lost message)](#nats-inconclusive-verdict-on-mq-expectnats-stream-created-after-publish-lost-message)
- [Azure Service Bus: entity not declared in dependency config → EnvironmentError](#azure-service-bus-entity-not-declared-in-dependency-config-environmenterror)
- [Redis: AuthenticationError from the SUT (missing password credential)](#redis-authenticationerror-from-the-sut-missing-password-credential)
- [SQL Server: slow cold start; EnvironmentError on first pull](#sql-server-slow-cold-start-environmenterror-on-first-pull)
- [SMTP/Mailpit: mail not found (wrong target key — HTTP API vs. SMTP endpoint)](#smtpmailpit-mail-not-found-wrong-target-key-http-api-vs-smtp-endpoint)
- [Cross-scenario state bleed on non-reset stores (DynamoDB, MinIO, S3)](#cross-scenario-state-bleed-on-non-reset-stores-dynamodb-minio-s3)
- [State reset failed (environment error naming a dependency)](#state-reset-failed-environment-error-naming-a-dependency)
- [Validation errors at authoring time](#validation-errors-at-authoring-time)
- [Git selection diagnostics](#git-selection-diagnostics)
- [Provider requires a newer engine](#provider-requires-a-newer-engine)

---

## Docker is not running or not reachable

**Symptom:**
```
RunSuiteAsync: topology failed to start - Cannot connect to the Docker daemon at unix:///var/run/docker.sock
```

or

```
Cannot connect to the Docker daemon at unix:///var/run/docker.sock
```

**What it means:**
vouchfx orchestrates containers via Docker (Aspire). If the Docker daemon is not running or not reachable, the topology cannot start.

**Fix:**

1. **Check Docker is running:**
   ```bash
   docker info
   ```
   You should see version and runtime information. If it fails, start Docker.

2. **On Windows / macOS:** Start Docker Desktop.

3. **On Linux:** Ensure the `dockerd` daemon is running:
   ```bash
   sudo systemctl start docker
   ```

4. **If Docker is running but still unreachable:** Check permissions. On Linux, the current user must be in the `docker` group:
   ```bash
   sudo usermod -aG docker $USER
   # Then log out and back in for the group change to take effect
   newgrp docker
   ```

5. **Verify the socket exists:**
   ```bash
   # Linux/macOS
   ls -la /var/run/docker.sock

   # Windows (Docker Desktop with WSL2)
   # The socket is exposed via npipe; Docker Desktop exposes it at the standard locations
   ```

**In CI:** Ensure the CI runner has Docker available. GitHub Actions' `ubuntu-latest` includes Docker by default. For GitLab, use `docker:dind` service or a socket-bind mount (see `README.md` § CI integration with GitLab CI).

---

## Transient image pull corruption: "short read" or "unexpected EOF"

**Symptom:**
```
ERROR: failed to build: failed to solve: failed to compute cache key:
short read: expected 12108405 bytes but got 11522155: unexpected EOF
```
or a `docker pull` / topology start failing with `unexpected EOF` or `failed to register layer`.

**What it means:**
A layer download was corrupted mid-transfer — a registry or network hiccup, not a vouchfx or
Dockerfile defect. When it happens during topology start (DCP's cold pull of a dependency
image), vouchfx reports it as an **EnvironmentError** — per the
[verdict taxonomy](#understanding-the-four-verdicts), infrastructure breakage, never a test
failure. When it happens while building your own application image, the build fails before
vouchfx runs at all.

**Fix:**

1. **Retry the pull or build** — a plain retry almost always succeeds; the corrupted partial
   layer is discarded and re-fetched.
2. **If it persists**, pull the base image explicitly to isolate the failing layer:
   ```bash
   docker pull <image>
   ```
   then check free disk space, and clear a corrupt build-cache entry with:
   ```bash
   docker builder prune
   ```
3. **In CI**, re-run the job. To reduce exposure on cold runners, pre-warm the images the
   suite needs (the reusable workflow's `prewarm-images` input does this; each pull is
   best-effort and non-fatal).

---

## The Aspire orchestration component is not installed / could not be located

**Symptom** (sample messages from legacy rc.6 and older builds; the version in a path or message is the one that build pinned):
```
System.IO.FileNotFoundException: The Aspire orchestration component is not installed
at "/home/runner/.nuget/packages/aspire.hosting.orchestration.linux-x64/13.4.2/tools/dcp".
```
or, from legacy cache-based builds and unbundled source/custom AppHosts:
```
EnvironmentError: The Aspire DCP orchestration component could not be located. …
no 'aspire.hosting.orchestration.<rid>' version '13.4.2' package was found at '…'.
```

**What it means:** the inline Aspire environment could not locate a matching native DCP tool.
Published `1.0.0` and later distributions bundle the pinned Aspire DCP tools under `dcp/<aspire-version>/<rid>/tools/`, beside the CLI (13.4.2 up to v1.2.1, 13.4.6 in v1.4.0; a release bundles the Aspire version pinned at its tag).
Current source pins `Aspire.Hosting`, `Aspire.Hosting.AppHost`, `Aspire.AppHost.Sdk` and
`VouchfxDcpVersion` together at 13.6.5, and `AspireVersionLockstepGuardTests` fails when they
diverge. `Aspire.Hosting.Elasticsearch` stays at 13.3.0 and is not the DCP package.
Supported process platforms are `win-x64`, glibc `linux-x64`, `osx-x64` and `osx-arm64`.

**Fix for published 1.0.0 distributions:** reinstall the complete matching package/archive. Keep the `dcp/`
tree with the CLI; copying only the executable is insufficient. An incomplete declared bundle
fails explicitly, even when another DCP happens to exist in a local NuGet cache. On Unix, archives
and installers must preserve executable permissions on `dcp` and `dcptun_c`; global-tool startup
repairs those bits in its selected bundle. A read-only installation with missing permissions needs
repair by its owner. Unsupported RIDs require a supported distribution or an explicit matching
DCP override.

**Legacy published rc.6 and older cache-based builds:** the native tools are not bundled. A fresh-cache
`1.0.0-rc.6` installation was measured on 2026-10-10 to fail before Docker starts; an earlier cache
fallback did not eliminate this prerequisite. Supply the exact platform's Aspire tools (13.4.2 for rc.6; for a source build, the version in
`Directory.Packages.props`) and set `ASPIRE_DCP_PATH` to their **directory**, or upgrade to the latest stable CLI.
Do not infer the installed version from its error path: even newer legacy packages can display a
packaging runner's stale path. Restoring an AppHost at the exact version populates tools for source
builds, but is not a prerequisite for installed `1.0.0` distributions. The retired Aspire workload does not
provide these NuGet tools.

```powershell
$env:ASPIRE_DCP_PATH = "$env:USERPROFILE/.nuget/packages/aspire.hosting.orchestration.win-x64/<aspire-version>/tools"
```

**Source builds and custom AppHosts from current source:** the version named in the error is the one to
restore. `DcpPathResolver.ResolveVersion` takes the informational version of the loaded `Aspire.Hosting`
assembly, truncated at `+`, and falls back to the version segment of the stale `DcpCliPath` metadata.
`dotnet restore` of this repository populates `aspire.hosting.orchestration.<rid>` **13.6.5**, so a 13.4.2
cache entry does not satisfy the probe. When the path baked into AppHost metadata is absent on this
machine, the fallback probes
`<nuget-packages>/aspire.hosting.orchestration.<rid>/13.6.5/tools/dcp` (`dcp.exe` on Windows).
When you must override, point `ASPIRE_DCP_PATH` at that tools **directory**:

```powershell
$env:ASPIRE_DCP_PATH = "$env:USERPROFILE/.nuget/packages/aspire.hosting.orchestration.win-x64/13.6.5/tools"
```

The explicit override remains authoritative; unset it to use the installed bundle. DCP provisioning
failures remain **EnvironmentError**. CI should pass `--fail-on-env-error --fail-on-inconclusive` and
check that scenarios actually executed. See [the portability incident](kb/dcp-orchestrator-portability.md).

---

## EnvironmentError: HealthGate timeout of 00:00:20

**Symptom:**
```
RunSuiteAsync: topology failed to start - HealthGate timeout of 00:00:20 on resource 'postgres'
```

**What it means:**
This timeout is **not the vouchfx 120-second outer gate** — it is an **Aspire/DCP internal per-resource watchdog** (approximately 20 seconds per resource). When a resource takes longer than 20 seconds to become healthy (e.g., a large image pull on a cold cache, or a slow container startup), DCP's watchdog expires.

This is **NOT a vouchfx configuration knob** (there is no `--health-check-timeout` flag). The 20-second window is built into Aspire/DCP and cannot be extended at runtime.

**Fix:**

1. **Pre-warm Docker images locally before running the suite** (most common fix):
   ```bash
   # On your machine or in CI, before vouchfx runs:
   docker pull postgres:16
   docker pull myco/order-service:latest
   ```
   Once an image is in the local Docker cache, DCP skips the pull and starts the container much faster.

2. **In CI, use the `prewarm-images` workflow input** (GitHub Actions):
   ```yaml
   vouchfx-e2e:
     uses: tomas-rampas/vouchfx/.github/workflows/vouchfx-run.yml@<commit-sha>
     with:
       vouchfx-ref: <engine-tag-or-sha>
       scenario-path: ./tests/e2e
       prewarm-images: |
         postgres:16
         myco/order-service:latest
   ```

   Or for GitLab CI, set `VOUCHFX_PREWARM_IMAGES`:
   ```yaml
   vouchfx-run:
     variables:
       VOUCHFX_PREWARM_IMAGES: |
         postgres:16
         myco/order-service:latest
   ```

3. **Check container startup performance locally.** If a container is consistently slow to start, it may have an expensive initialization step (e.g., schema migration, data load). Consider:
   - Running the initialization ahead of time (in the container image build, not at startup).
   - Using a healthcheck endpoint that returns quickly (not one that validates database connectivity, which adds latency).
   - Profiling the container with `docker logs` to see where time is spent.

4. **Serialize topology startup** if you are running tests in parallel locally. The `[assembly: CollectionBehavior(DisableTestParallelization=true)]` attribute (on xUnit test projects that use Aspire) serialises test startup, preventing concurrent DCP resource startup from overwhelming the machine and triggering timeouts. This is already applied in the vouchfx test projects (see `Vouchfx.Engine.Runtime.Tests` for the example).

5. **In CI, increase runner capacity or use a faster image pull network.** If your CI runner has constrained network or disk bandwidth, image pulls take longer. Use a faster runner if available, or pre-cache the image in the runner's local Docker registry.

**Why this happens:** Aspire's Distributed Cloud Provisioning (DCP) watches each resource and gives it ~20 seconds to become healthy. This is a safety net to prevent tests from hanging indefinitely. If multiple resources start concurrently, they compete for I/O (disk, network), and a large image pull can exceed 20 seconds. Pre-warming the cache is the most reliable fix.

---

## Every port-publishing container fails at startup ("should have valid address at this point")

**Symptom:** the topology never comes up, and the logs carry one or both of these lines:

```
warn: Unable to allocate a network port for service 'my-broker-https'; service may be unreachable
      and its clients may not work properly.
fail: System.IO.InvalidDataException: Service my-broker-https should have valid address at this point
      at Aspire.Hosting.Dcp.DcpModelUtilities.TryAddLocalhostAllocatedEndpoint(...)
```

Every service or dependency that publishes a container port fails; a suite that publishes none still runs, and a plain `docker run -p 0:80 nginx:alpine` still publishes a port perfectly well.

**What it means — and the message points at the wrong layer.** Nothing is wrong with ports. DCP's **controller host fails to start**: it refuses its state-store directory because that directory's owner does not match the current user or token owner, and exits with code 1 about 130 ms in. With the controller dead nothing allocates ports, so Aspire waits for a port allocation that will never arrive and gives up on a fixed 60-second timeout — twice, which is the constant ~2 minutes you wait before the throw. `Unable to allocate a network port` is Aspire's *downstream* wording for "the allocation never came", not a description of the fault. It is **not a defect in your suite**, **not port exhaustion**, and **not transient**: re-running will fail identically. Full evidence in [issue #420](https://github.com/tomas-rampas/vouchfx/issues/420).

**The fix (Windows):**

1. Look in your `~/.dcp` folder. It holds one state-store directory per privilege level: `state` for ordinary runs and **`state.elevated` for elevated ones**.
2. Check the owner of each (`Get-Acl ~\.dcp\state.elevated | Select-Object Owner`). The fault is one of them being owned by somebody other than you — `BUILTIN\Administrators` rather than your account, in the case that was diagnosed.
3. Rename or delete the offending directory, **then run from a non-elevated shell**. Verified: renaming it aside took the previously-failing suite from a 2-minute failure to green in 23 seconds on the same host.

**Deleting it is not enough on its own if you keep running elevated.** Measured on the same host afterwards: an elevated run recreated `state.elevated` and Windows gave the new directory to `BUILTIN\Administrators` rather than to the running account, so DCP's own ownership check refused it again and the fault returned immediately. If you must run elevated, take ownership of `state.elevated` after DCP creates it rather than expecting a delete to stick:

```powershell
takeown /f "$env:USERPROFILE\.dcp\state.elevated" /r /d Y
```

Use `$env:USERPROFILE`, not `%USERPROFILE%`: PowerShell does not expand cmd-style `%VAR%` in the arguments it passes to a native executable, so `takeown` would receive the eleven literal characters and fail. `/r` recurses; `/d Y` pre-answers the per-directory prompt that recursion raises. From `cmd.exe` the `%USERPROFILE%` form is correct and the quotes are unnecessary.

**Epistemic note, since this page labels the rest:** the *diagnosis* is measured — the ownership refusal, DCP's exit code, the 60-second waits, and the fact that an elevated re-run recreates the directory under `BUILTIN\Administrators`. The `takeown` *remedy* is **inferred** from that mechanism, not executed: what was verified end to end is renaming the directory aside and running non-elevated, which took the failing suite to green in 23 seconds. If you run the `takeown` form, please say on [issue #420](https://github.com/tomas-rampas/vouchfx/issues/420) whether it held.

**Why it looked intermittent.** The two state stores are per-privilege-level, so an elevated shell and an ordinary one use different directories — only one of which may be broken. A fault that follows *how you happened to launch the terminal* looks like it comes and goes on its own. The mechanism is measured (the directory selection and the ownership of the recreated directory were both observed directly); attributing the *earlier* sessions' apparent intermittency to it is **inferred**, because nobody recorded whether those shells were elevated.

`winnat` and Docker Desktop restarts were the previously-suggested remedies. They are not required and do not address this cause; skip them.

**The engine captures the diagnostics for you** — and that is how this was diagnosed. Raising DCP's log level after the fault appears had failed twice, because the fault stopped reproducing before the instrumented run started. So the capture is always armed instead. Whenever a topology **fails to become ready**, vouchfx writes the DCP log traffic it buffered during that start — including the `Debug`-level line quoted above, which never reaches the console — to a per-user file:

| Platform | Capture file |
| --- | --- |
| Windows | `%LOCALAPPDATA%\vouchfx\dcp-capture-<utc-timestamp>.log` |
| Linux, macOS | `~/.local/share/vouchfx/dcp-capture-<utc-timestamp>.log` |

On **Linux** the root follows `XDG_DATA_HOME` when you have set it, exactly as every other application using that convention does; `~/.local/share` is the fallback, and is where the file lands on an unconfigured desktop or CI runner. Whether macOS honours `XDG_DATA_HOME` here is **unverified** — the engine asks .NET for the per-user local application data directory and does not implement the rule itself, and no macOS host was available to measure. `~/.local/share` is the expected location there either way; if you have `XDG_DATA_HOME` set on macOS and find the capture somewhere else, that is worth reporting.

The twelve most recent captures are kept; older ones are pruned automatically. Twelve rather than a handful because #420's last occurrence was eight consecutive failures in one session, and retention below that would delete the very captures the session produced.

The `1.0.0` CLI also writes a separate private `application-model context` header. The engine snapshots registered resource names before DCP starts, retaining at most 64 resources and 128 characters per name, and records omitted-resource and truncated-name counts. This header has its own 16 KiB bound. It helps identify the host's resource even when upstream initial-creation logs omit names. It reads no environment or annotation values, remains separate from actual native DCP entries, and never enters console warning tails.

The capture is written whenever a topology **fails to become ready** — the start itself, the health gates that follow it, service discovery, the secured-endpoint probe and the seed — because this fault can surface at any of them. On a platform with no per-user directory nothing is written and the Environment error says so rather than falling back to a shared temporary directory.

**The reported Environment error names the capture file on most of those paths, but not on all of them, and it is worth knowing which.** When the failure is one the engine classifies itself — the topology start, a health gate, or service discovery — the error names the file as a platform token and quotes the last few warning lines inline, so the evidence survives in a CI log even when the runner's filesystem does not. A failure in the **secured-endpoint probe** or the **seed** reports its own message instead: those two build their error where they raise it, before the capture is written, so the file exists but nothing in the error points at it. If a run fails at either and you want the DCP traffic, look in the directory above — the newest capture is that run's.

**On CI, retain and upload captures before the runner disappears.** A build agent's filesystem is discarded when the job ends. For your own suites, set `VOUCHFX_DCP_CAPTURE_DIR` to a directory inside the workspace, **and add an upload step for it** — the reusable `vouchfx-run.yml` workflow uploads `results.xml` and `report.html` only, so captures are not carried out unless you upload them yourself:

```yaml
env:
  VOUCHFX_DCP_CAPTURE_DIR: ${{ github.workspace }}/vouchfx-captures

# ... and, after the run:
- uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9 # v7.0.2
  if: always()
  with:
    name: vouchfx-dcp-captures
    path: vouchfx-captures/
    if-no-files-found: ignore
    retention-days: 7
```

This repository's Docker/Aspire CI keeps the default per-user root so its READY-path guard remains meaningful. It snapshots before the test, then collects new matching captures even after a failed test and uploads them as `integration-dcp-captures`, kept for 30 days if the job has already failed or been cancelled when the upload runs and for 7 days otherwise. Existing files are excluded; a zero-capture run uploads only its count manifest. Collection refuses unsafe paths, links and excessive payload, and upload requires successful collection. This does not recover captures the engine has already pruned.

**A CI artefact is as public as an issue comment.** Actions does not mask secrets inside uploaded artefact *contents*, and on a public repository anyone can download them. Read the section below on what a capture can contain before uploading one from a job whose suite routes any credential in via `${env:NAME}`.

The path is used exactly as given (no `vouchfx` subdirectory is appended) and must be **absolute** — a relative value is refused rather than resolved against the working directory, and the Environment error says so rather than quietly writing to the per-user directory instead. Note that a directory you choose keeps the permissions it already has — vouchfx narrows permissions only on a directory it creates itself, and never on one you already had. The owner-only default applies to the per-user location.

When the capture shows this specific refusal, the reported **Environment error** also carries the one-line cause and remedy inline, so you do not have to open the file to know what to do. If it does not — a different DCP failure, or a reworded one — the file is where the answer will be.

**If you meet a variant of this, please attach the capture to [issue #420](https://github.com/tomas-rampas/vouchfx/issues/420) — with a skim first.** A capture is a verbatim record of what Aspire logged while the topology was coming up, which includes container specifications and therefore container environment variables. Concretely, it can hold Aspire's **generated per-run passwords** for managed dependencies (throwaway, valid only for that run's container and destroyed with it), the **fixed local test credentials** your suite declares, any **host environment value you routed in** with `${env:NAME}`, and **absolute paths on your machine**. It cannot hold a `${secret:...}` value: the engine refuses that reference outright in both `services[].env` and `dependencies[].env`, so no resolved secret ever reaches a container specification for this layer to log.

Everything in that list is already visible to `docker inspect` for the same containers on the same machine, so the file adds no local exposure you did not already have — but attaching it to a public issue publishes it, which is why it is worth a skim rather than a warning to keep it to yourself.

The warning lines quoted inline in the Environment error are a separate question. They are part of that error's detail and pass through the engine's ordinary secret-redaction path, but they arrive there truncated and with any non-ASCII character replaced, and that redaction matches values exactly — so treat the inline tail as **best-effort** redacted rather than guaranteed. The capture file is not redacted at all.

A **successful** start writes nothing at all: the buffer is discarded the moment the topology is up, so a healthy run leaves no file and produces no extra output. If you need to switch the recorder off entirely, set `VOUCHFX_DCP_CAPTURE=0` (that exact value; anything else leaves it armed).

---

## Private registry and air-gapped operation

**Symptom:**
Your organisation uses a private or internal container registry, and you need to run vouchfx tests without pulling images from Docker Hub or public registries. Alternatively, you work in an air-gapped environment where containers are pre-warmed locally and must not attempt external pulls.

**What it means:**
By default, vouchfx pulls container images from public registries (Docker Hub for unqualified names, or directly from the specified registry host). Teams on a private registry (Nexus, Artifactory, ECR, ACR) or in regulated/air-gapped environments need to redirect those pulls or enforce local-cache-only operation. The platform provides two complementary mechanisms: environment-level registry redirection (`imageRegistry`) for un-qualified images, and per-dependency image override (`image:` field) for explicit control.

**Fix:**

### 1. Redirect public images to an internal mirror (imageRegistry)

If your organisation mirrors public images on an internal registry, use the `imageRegistry` environment-level override to redirect un-qualified references:

```yaml
environment:
  imageRegistry: nexus.corp.local/docker-mirror

  services:
    my-api:
      image: myco/myapi:latest           # Will be redirected to nexus.corp.local/docker-mirror/myco/myapi:latest

  dependencies:
    db:
      type: postgres
      # Will use nexus.corp.local/docker-mirror/library/postgres:18.3 (Docker's library namespace; Aspire pins PostgreSQL 18.3)
```

The `imageRegistry` override applies to every un-qualified reference in both services and dependencies. Already-qualified references (those carrying a registry hostname) are never rewritten — they are pulled from their specified host as-is. When you specify any `image:` field on a dependency, the engine also clears any built-in registry default the provider might carry, preventing unintended double-prefixing. The guarantee is: an `image:` is used exactly as written (with the provider's registry default cleared), and `imageRegistry` is applied on top only when the image carries no registry hostname of its own.

### 2. Override dependency images with per-dependency `image:` field

For finer-grained control — when you need a specific version or a non-standard image for one dependency — use the `image:` field on individual dependencies:

```yaml
environment:
  dependencies:
    orders-db:
      type: postgres
      image: nexus.corp.local:5000/platform/postgres:16-custom    # Explicit override

    events:
      type: kafka
      image: artifactory.mycompany.com/confluent/kafka:7.5.0       # Pulls from Artifactory

    cache:
      type: redis
      version: "7"                                                  # Uses Aspire's default: redis:7
```

The per-dependency `image:` field bypasses Aspire's provisioned default entirely. An `image:` carrying no tag or digest **must** be paired with a `version:` field; `version:` supplies the tag. If **both** `image:` (with a tag) **and** `version:` are set, that is rejected as ambiguous. A tagless `image:` without a sibling `version:` is rejected with a clear error: it would silently float on `:latest`, defeating the determinism invariant.

### 3. Enforce local-cache-only operation

For fully air-gapped or pre-warmed environments, use `imagePullPolicy: Never` to prevent unexpected outbound pulls:

```yaml
environment:
  imagePullPolicy: Never    # All images must be pre-warmed locally; no external pulls allowed

  services:
    my-api:
      image: myco/myapi:v1.2.3

  dependencies:
    db:
      type: postgres
      version: "16"
```

If an image is not present locally, the topology will fail to start. Ensure all required images are pre-warmed on the host:

```bash
# Before running tests, pre-warm all images
docker pull myco/myapi:v1.2.3
docker pull postgres:16
docker pull redis:7
```

### 4. Built-in images and registry redirect scope

Some managed resources carry built-in container images. The scope of `imageRegistry` and per-dependency `image:` overrides varies by resource type:

**`kafka` with `schemaRegistry: true`** — vouchfx provisions a Confluent Schema Registry sidecar (pinned to `confluentinc/cp-schema-registry:7.6.1`). The sidecar image carries no embedded registry hostname, so `imageRegistry` **does** apply to it. If you set `imageRegistry: artifactory.mycompany.com/docker-mirror`, the sidecar will be pulled from `artifactory.mycompany.com/docker-mirror/confluentinc/cp-schema-registry:7.6.1`. There is no per-dependency `image:` override for this sidecar; authors must rely on `imageRegistry` redirection.

**`azureservicebus`** — vouchfx provisions two containers. The main emulator container (`mcr.microsoft.com/azure-messaging/servicebus-emulator:1.1.2`) and the SQL Server 2022 sidecar (`mcr.microsoft.com/mssql/server@sha256:cf8f0ab2ebe61feec2eed2629061a07d247f791c2a8ddda74a4ac9f06a291718` (SQL Server 2022 CU27 GDR1)) both embed `mcr.microsoft.com`. Because their images are fully qualified, `imageRegistry` does **not** apply to either — the rule "already-qualified references are never rewritten" protects them both. The main emulator **can** be redirected per-dependency with an `image:` field naming your own registry (for example `image: artifactory.mycompany.com/azure-messaging/servicebus-emulator:1.1.2`); `version:` will not help here, because it only replaces the tag on the provider's built-in repository and cannot change the registry. The SQL sidecar cannot be overridden by any author-controlled means.

**`minio`** — vouchfx provisions a single container pinned to `bitnamilegacy/minio:2025.7.23-debian-12-r5`, a Bitnami build of MinIO 2025-07-23 on Docker Hub. That reference carries no registry hostname, so `imageRegistry` **does** apply to it, as it does to every other Docker Hub dependency. The built-in pin moved away from upstream MinIO's own image because upstream withdrew its images from Docker Hub and quay.io entirely; the Bitnami repository is a frozen archive ("Legacy Bitnami images (no longer updated)", last push 2025-08-19), so the build is older than the previous pin and receives no security fixes, and the maintained S3-compatible kind is `s3` (#581), described below. A suite that must hold a specific digest can pin one per dependency with `image: bitnamilegacy/minio@sha256:6dabb4a2088c9a79908de3bc05f4586c23ad2182c8908e7e3acbf61c1467fb20`, which the engine uses as written, prefixed by `imageRegistry` when one is set, like any other unqualified `image:`.

If this dependency fails to pull, check which registry the run reached. With `imageRegistry` set, the pull goes to `<imageRegistry>/bitnamilegacy/minio:2025.7.23-debian-12-r5`, so a mirror that proxies only an allow-list of Docker Hub repositories must have `bitnamilegacy/minio` added to it. Without `imageRegistry`, the pull goes to Docker Hub directly and needs egress to it. Behind #533's exemption the same dependency used to reach quay.io and bypass the mirror; that no longer happens. To pull the build from a registry or repository of your own, override it per-dependency with `image: artifactory.mycompany.com/bitnamilegacy/minio:2025.7.23-debian-12-r5`. As above, `version:` will not help, because it only replaces the tag and cannot change the registry or repository. An `image:` swaps only the image, not the contract, so an override for `minio` must be a MinIO build that honours it (`server /tmp/minio-data`, `MINIO_ROOT_USER`/`MINIO_ROOT_PASSWORD`, readiness at `/minio/health/cluster`).

**`s3`** — vouchfx provisions a single RustFS container (Apache-2.0). Its default is pinned by digest, `rustfs/rustfs@sha256:8cc98017…` on Docker Hub (the digest of RustFS 1.0.0), not by tag, because Aspire's image annotation holds a tag or a digest and never both. The repository name carries no registry hostname, so `imageRegistry` **does** apply to it: with it set, the pull goes to `<imageRegistry>/rustfs/rustfs@sha256:8cc98017…`, so a mirror that proxies only an allow-list of Docker Hub repositories must have `rustfs/rustfs` added to it. Without `imageRegistry`, the pull goes to Docker Hub directly. The mirror must serve the multi-arch index under the digest `sha256:8cc98017…`: a pull-through cache does this, and a manual copy should use `docker buildx imagetools create`, `crane copy` or `skopeo copy --all`, not `pull`/`tag`/`push`, which re-push one platform under a different digest, so the pinned reference then fails to pull and the run reports an environment error. A per-dependency `version:` replaces the digest with your tag, trading the content pin for a mutable tag (`image: rustfs/rustfs@sha256:<digest>` keeps a pin), and `image:` replaces the whole reference. An `image:` swaps only the image, not the contract, so an override for `s3` must be a RustFS build that honours it (`RUSTFS_ACCESS_KEY`/`RUSTFS_SECRET_KEY`, port 9000, data directory `/data`, readiness at `/health/ready`).

**Principle:** An `image:` field overrides the main container only (never a sidecar); a registry-qualified value is used exactly as written, and an un-qualified value is prefixed by `imageRegistry` when one is set. `imageRegistry` reaches every un-qualified image (including the Kafka schema-registry sidecar) but not images with a registry hostname of their own. `imagePullPolicy` applies to all containers.

### Container image pin maintenance

The hidden Azure Service Bus SQL sidecar, Vault and whoami Docker test fixtures, and the existing RustFS default use reviewed content digests. The release tags and full digests are recorded in [`scripts/ci/image-pins.json`](https://github.com/tomas-rampas/vouchfx/blob/main/scripts/ci/image-pins.json). Vault, whoami and RustFS use upstream multi-arch indexes covering Linux amd64 and arm64. SQL Server is an explicit exception: Microsoft publishes the selected image only for Linux amd64 and [supports SQL Server containers on x86-64 Linux hosts](https://learn.microsoft.com/en-us/sql/linux/quickstart-install-connect-docker?pivots=cs1-bash&tabs=cli). Pinning does not add ARM support.

An `azureservicebus` dependency's `version:` and `image:` select its main emulator; the internal SQL sidecar keeps its own pin. The existing `s3` rule remains unchanged: an authored `version:` replaces its default digest with that tag; an authored `image:` replaces the whole reference. Other built-in dependency tags remain author-overridable.

Run `python -B scripts/ci/check_image_pins.py` from the repository root to compare each reviewed release tag with its pinned manifest and verify platform coverage. The **Container image pin freshness** workflow runs this read-only check weekly and on manual dispatch, with a 120-second acceptance deadline and socket-operation timeouts of at most 15 seconds. Responses arriving at or after the deadline are refused, but a blocked socket read is not guaranteed to stop at that exact moment; the hosted job has a separate five-minute limit. A mismatch or registry failure fails the audit; it never pulls containers or edits pins. A match means the selected release tag still identifies the pinned bytes; it does not prove that the release is the newest available or free of vulnerabilities.

Review upstream release and security notes at each engine release and when the audit fails. Submit deliberate pin updates in a PR: verify the upstream manifest digest and platform list, update the inventory, mapper or fixture references, expected identities and CI pre-pull list together, then run the source-contract tests and the affected Docker integration tests. Do not replace a multi-arch index with one platform's manifest or automatically accept a repointed tag. Digest identity is not signature or attestation verification.

### Best practices for private registry operation

1. **Use `imageRegistry` for wholesale redirects** when you have a private mirror of all public images. This keeps scenarios concise.

2. **Use per-dependency `image:`** when you need per-resource control, or when not all images are mirrored (only some dependencies go to the internal registry).

3. **Combine both:** `imageRegistry` as a safety default, and per-dependency `image:` for exceptions:
   ```yaml
   environment:
     imageRegistry: mirror.internal.corp    # Fallback for any un-qualified reference
     dependencies:
       orders-db:
         type: postgres                     # Will use mirror.internal.corp/library/postgres:18.3
       events:
         type: kafka
         image: kafka.example.com/cp-kafka:7.5  # Override: this one comes from a different host
   ```

4. **Prefer digest pinning** (`@sha256:…`) over tags in air-gapped environments; digests are byte-stable and prevent accidental pulls of newer versions if a tag is reused.

5. **Document your registry strategy** in your test suite README so teammates understand which images are sourced from where.

---

## Discovery root does not exist (dotnet run path resolution gotcha)

**Symptom:**
```
Discovery root './tests/e2e' does not exist
```

when running:
```bash
dotnet run --project src/Cli/Vouchfx.Cli/Vouchfx.Cli.csproj -- run ./tests/e2e
```

**What it means:**
This gotcha is specific to running the CLI from source via `dotnet run --project`. When you use `dotnet run`, it changes the working directory to the **project directory** (`src/Cli/Vouchfx.Cli/`), not your current directory. So a relative path like `./tests/e2e` resolves relative to that project directory, not your repository root, and fails.

If you are using the packaged `vouchfx` CLI (installed via `dotnet tool install`), you will not encounter this issue — the tool runs from your current working directory, so relative paths work as expected.

**Fix:**

Use one of these approaches:

1. **Use the packaged vouchfx CLI (recommended):**
   ```bash
   # Install the latest stable CLI
   dotnet tool install --global vouchfx

   # Already installed? Upgrade instead
   dotnet tool update --global vouchfx

   # Then run from your current directory
   vouchfx run ./tests/e2e
   ```

   The packaged tool runs from your current directory, so relative paths behave as expected and this gotcha never applies.

2. **If you are contributing to vouchfx from source,** build the CLI once and run the binary directly:
   ```bash
   # Build once
   dotnet build src/Cli/Vouchfx.Cli/Vouchfx.Cli.csproj -c Release

   # Run the built binary
   src/Cli/Vouchfx.Cli/bin/Release/net10.0/vouchfx run ./tests/e2e
   ```
   (On Windows: `src\Cli\Vouchfx.Cli\bin\Release\net10.0\vouchfx.exe run .\tests\e2e`)

   The binary runs from your current directory, so relative paths work as expected.

3. **Pass an absolute path to `dotnet run`:**
   ```bash
   dotnet run --project src/Cli/Vouchfx.Cli/Vouchfx.Cli.csproj -- run $(pwd)/tests/e2e
   ```
   (On Windows: `dotnet run --project src/Cli/Vouchfx.Cli/Vouchfx.Cli.csproj -- run $((Get-Location).Path)/tests/e2e`)

**Best practice:** For running container-backed vouchfx test suites, use the packaged CLI, Docker running Linux containers and its [version-specific DCP prerequisites](getting-started.md#installing-vouchfx). A global tool built from current source runs on .NET 10, or on a newer major runtime when .NET 10 is absent, but never on .NET 8 or 9; an older published tool keeps that release's runtime requirement. Self-contained installers bundle their own runtime. Published `1.0.0` bundles matching DCP tools without a source checkout, Aspire workload or warmed NuGet cache. Legacy rc.6 requires externally provisioned matching tools. The packaged CLI runs from your current directory without path-resolution workarounds. If you are working on vouchfx itself from source, build the CLI once and run the binary directly — it is faster (skips compilation) and avoids `dotnet run` quirks altogether.

---

## Script body, document, and YAML expansion limits

**Symptom:**

```
script.csharp: 'code' size 72000 characters exceeds the 65536-character limit (a plain resource bound, not a security control — see this file's header comment); reduce its size or split the script.
```

or

```
File size 1200000 bytes exceeds the 1048576-byte (1 MiB) limit for a single *.e2e.yaml document (a guard against pathological input); split the suite into smaller files.
```

or

```
Failed to parse YAML: The YAML document expands to more than 16,777,216 characters (16 Mi) of JSON during schema conversion…
```

or

```
YAML parse error at line 2, column 67: this collection is nested more than 64 levels deep; the limit is 64 nested collections (sequences and mappings, block or flow, counted in each document). Flatten the structure.
```

**What it means:**

The engine enforces three resource-limit bounds before compilation: a maximum of 64 KiB per `script.csharp` step body (inline `code` or referenced `file:`), 1 MiB per `.e2e.yaml` document, and 16 Mi characters (16,777,216) of JSON output when the YAML is converted during validation. These are sanity bounds to prevent accidentally passing pathologically large files to the compiler, not a defence against deliberate crash or hang attempts — which can occur well under these sizes (e.g. a ~100-character nested string interpolation can hang the parse). The third bound is triggered by YAML anchors and aliases that expand to many copies of repeated content.

A separate structural bound applies when the YAML is read, before it is loaded or converted: a document that nests more than 64 collections (sequences and mappings, block or flow, counted in each document) is refused with a YAML parse error that names the line and column of the first collection past the limit. Schema validation of a suite is stricter: it refuses a suite in which any value, a collection or a scalar, sits inside 50 or more nested collections, with the message `Too much recursion when traversing the object graph`, which gives no location and does not state the limit. In both cases flatten the structure; no setting raises either limit.

When a limit is exceeded, the scenario is marked **Inconclusive** on `run` and **invalid** on `validate`, exiting 4 on both — with or without `--fail-on-inconclusive`. The document cap is a parse failure (#425) and the script-body cap refuses before any topology is built (#369), so neither can report the run as clean. Validation completes normally and names the specific limit — it is not a crash.

**Fix:**

1. **Script body too large?** Split a large `script.csharp` body across multiple steps:
   ```yaml
   - id: validate-part-1
     type: script.csharp
     code: |
       // First portion of logic

   - id: validate-part-2
     type: script.csharp
     code: |
       // Next portion of logic
   ```

2. **Document too large?** Split into separate `.e2e.yaml` files:
   ```bash
   # Before: one large scenario file (1.5 MiB)
   # After: split by concern
   create-tests.e2e.yaml       # Creation tests (~200 KiB)
   fulfillment-tests.e2e.yaml  # Fulfillment tests (~300 KiB)
   audit-tests.e2e.yaml        # Audit trail tests (~250 KiB)
   ```

3. **YAML expands too large during validation?** Reduce YAML aliases and anchors, or split the suite. Anchors and aliases (the `&` and `*` syntax) expand to repeat their target content, and deeply nested or frequently reused anchors can make the expanded JSON exceed 16 Mi characters during validation.

4. **Nested too deep?** Flatten the structure the message points at. A suite never needs nesting near the limit; a refusal usually means a generated or damaged file, for example one with a long run of unclosed `[` or `{`.

---

## Isolated script compilation (`--isolate-compile`)

**Symptom:**

```
Script compilation failed in the isolated worker.
```

or, on `run`:

```
Compile/run error (Inconclusive): CompileWorkerException: Compile worker was cancelled or exceeded its compile budget.
```

The same `CompileWorkerException` prefix appears for `Compile worker terminated without a valid result.`, `Compile worker returned an invalid result.`, `Compile worker could not produce a valid result.`, `Compile worker request exceeds the size limit.`, `Compile worker exceeded its response size limit.`, `Compile worker requires an absolute .NET host path.` and `Compile worker exit could not be confirmed.`

**What it means:**

`vouchfx validate <path> --isolate-compile` and `vouchfx run <path> --isolate-compile` compile each scenario in a one-shot child process. The flag is off by default. The child receives the assembled script and reference paths on standard input, emits an image or a fixed diagnostic, and does not execute the script. The parent discards the child's standard error and does not return Roslyn's own text, so a secret or other authored value in the script is not printed back. A script that does not compile becomes the fixed diagnostic `Script compilation failed in the isolated worker.`

The parent allows 30 seconds for the worker, then kills the process tree and waits up to 5 seconds for the exit to be confirmed. The request JSON and the response text are each capped at 32 Mi characters (33,554,432). The `vouchfx` executable and a `dotnet` host start the worker directly. Otherwise `ResolveDotnetHost()` uses `DOTNET_HOST_PATH` when it is an absolute path of an existing binary; if that variable is unset or unusable, it derives a `dotnet` / `dotnet.exe` path from the current runtime directory. The host-path error is reported only when neither resolution succeeds.

`validate` records either failure as a Roslyn-stage diagnostic and exits 4. `run` records a script that did not compile as an authoring refusal: the scenario is Inconclusive, and a suite that would otherwise exit 0 exits 4. A worker crash, invalid result or budget expiry is an ordinary Inconclusive outcome and, when a step has already started, fails the process only when `--fail-on-inconclusive` is set. Under `--parallel`, if no step starts, `ParallelSuiteRunner` reports `ExecutedAnyScenario=false` and `RunCommand` still exits 4 without that flag. Passing scenarios do not hide an authoring refusal; a product Fail still exits 1.

Isolation covers Roslyn compilation only. YAML parsing, provider loading and script execution stay in the parent. It is not a sandbox for an untrusted suite.

**Fix:**

1. Reproduce without the flag when you need the Roslyn diagnostic, and only on a suite whose contents you trust. The in-process compiler prints the compilation failure; the worker deliberately does not.
2. For a budget or crash message, shorten or split the `script.csharp` body. A nested interpolation or a very deep generic can spend the whole 30 seconds, or crash the compiler, while staying under the 64 KiB script-body limit.
3. For the size-limit messages, the assembled script plus its reference list, or the emitted image, exceeded 32 Mi characters of JSON. Split the scenario.
4. For the host-path message, run `vouchfx` or `dotnet run`, set `DOTNET_HOST_PATH` to the absolute path of an existing `dotnet` / `dotnet.exe`, or run from a layout where the host can be derived from the current runtime directory. The error means both resolution paths failed.
5. Leave the flag off for ordinary local authoring. Turn it on when a compile must not be able to take down the parent process. Run untrusted suites in an environment that has no secrets.

---

## GitHub Actions rejects the requested .NET SDK

**Symptom:**

The `Set up .NET SDK` step can fail first, with an `actions/setup-dotnet` error.

If that step succeeds, the selector can emit:

```
The isolated workflow supports .NET 8, 9 and 10 SDKs.
```

or stop with `The selected .NET 9.0 SDK and both shared frameworks must be installed before isolation.` (the major in the message is the one you requested), `Unexpected shared-framework directory in the isolated SDK tree.`, or a refusal to touch an install outside `RUNNER_TEMP`.

A later check can also fail because `dotnet` on `PATH` is not the copy under `$RUNNER_TEMP/vouchfx-suite-dotnet`, or because `dotnet --list-runtimes` still shows another major.

**What it means:**

`.github/workflows/vouchfx-run.yml` installs `dotnet-version` into its own directory and then deletes every SDK and shared-framework line other than the requested major. `actions/setup-dotnet` v6 first installs the latest LTS runtime (`--channel LTS`); that major can change without a workflow update, and the selector removes it when it is not the selected major. Leaving that extra runtime in place would let the CLI start on it even when the job asked for a different major. The selector runs under PowerShell 7. Accepted values begin with `8.0`, `9.0` or `10.0` and then either end or continue with a version suffix (`8.0.x`, `10.0.401`). `actions/setup-dotnet` runs before that selector and can fail first, with its own error. If the selector is reached, a value outside the accepted form is refused with `The isolated workflow supports .NET 8, 9 and 10 SDKs.` before anything is deleted.

The following `dotnet --version` check runs inside the vouchfx checkout, so the caller's `global.json` is not what selects the SDK. See [Isolated SDK on GitHub Actions](ci-integration.md#isolated-sdk-on-github-actions).

**Fix:**

1. Pass `10.0.x` (or an explicit `10.0` patch), the default, which current source needs. `8.0.x` and `9.0.x` are accepted only for an older `vouchfx-ref` built for .NET 8.
2. Use a runner that provides `pwsh` (PowerShell 7). GitHub-hosted runners do.
3. Do not point `DOTNET_INSTALL_DIR` at a shared or pre-warmed SDK for this workflow. The selector only accepts a physical directory directly under `RUNNER_TEMP` named `vouchfx-suite-dotnet`.
4. If the selected shared frameworks are missing, the requested SDK channel did not install both `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App`. Retry with a complete `8.0.x`, `9.0.x` or `10.0.x` channel.
5. On GitLab, choose the SDK with `VOUCHFX_DOTNET_IMAGE` instead. That template does not run this selector. It builds vouchfx from source, so the image must contain a .NET 10 SDK; `global.json` refuses an image that has only a newer-major SDK. Roll-forward applies only to running the built CLI.

---

## A CI recipe build reports NU1903

**Symptom:**

The step that builds vouchfx from source prints a line such as this one, as a warning or as an error:

```text
<project>.csproj : warning NU1903: Package 'YamlDotNet' 16.3.0 has a known high severity vulnerability, https://github.com/advisories/GHSA-r5w3-c3gf-w53h
```

As an error, it reads `error NU1903: Warning As Error: Package ...` and the build stops before any scenario runs. NU1901, NU1902 and NU1904 are the same finding at low, moderate and critical severity.

**What it means:**

NuGet audit found a published advisory for a package that the engine uses. An advisory can appear after a release ships, so a pinned engine that built yesterday can report one today. The engine's own build treats every warning as an error. The [GitHub workflow and the GitLab template](ci-integration.md#installation-model) report these four codes as warnings instead, because they build a release that you pinned and cannot change.

**Fix:**

- **NU1903 is a warning:** the build continues and your suite runs. The finding is still real, so read the linked advisory and plan to move `vouchfx-ref` or `VOUCHFX_REF` to a release with the fixed package, once one is published.
- **NU1903 is an error in a recipe build:** your copy of the recipe predates this behaviour. Update the ref in the workflow's `uses:` line, or the `include:` ref or copied file of the GitLab template, to a version that has it.
- **NU1903 is an error when you build the engine repository yourself:** this is intended, and the package has to be updated. See [Handling a security advisory and stale pull requests](https://github.com/tomas-rampas/vouchfx/blob/main/CONTRIBUTING.md#handling-a-security-advisory-and-stale-pull-requests).

---

## Understanding the four verdicts

vouchfx distinguishes four outcomes (see blueprint [§12.1](01_Technical_Architecture_and_Engineering_Blueprint.md#121-the-verdict-taxonomy) for the full taxonomy):

| Verdict | Meaning | Example | Default CI exit code |
|---------|---------|---------|----------------------|
| **Pass** | All assertions passed. | A test runs end-to-end and all steps succeed. | 0 (success) |
| **Fail** | An assertion failed — a genuine product defect. | `expect: { status: 200 }` but the API returned 500. | 1 (always breaks CI) |
| **EnvironmentError** | Infrastructure problem, not a product defect. | Docker daemon unreachable, image pull fails, seed SQL fails. | 0 by default; 3 with `--fail-on-env-error`; a security refusal follows the [exit-code policy](01_Technical_Architecture_and_Engineering_Blueprint.md#164-exit-codes) |
| **Inconclusive** | The engine could not decide; the assertion may pass if retried. | A RETRY step's polling window expires; a capture expression fails to match. | 0 by default; 4 with `--fail-on-inconclusive`; refusals follow the [exit-code policy](01_Technical_Architecture_and_Engineering_Blueprint.md#164-exit-codes) |

**Why the distinction?**

In microservices, infrastructure is often brittle. A test might fail not because the code is wrong, but because Docker is slow or a database is down. The vouchfx verdict taxonomy lets your CI system handle each case independently:

- **Fail (1)** — Your code broke. Fix it.
- **EnvironmentError (0 or 3)** — The infrastructure is in trouble. Page on-call or escalate to DevOps.
- **Inconclusive (0 or 4)** — The engine could not decide; maybe timing was just off. Investigate or re-run.

An aggregate **Fail** exits 1. Ordinary unrelated or unattributed infrastructure errors retain opt-in gating. A typed readiness, discovery or server-material access failure of the declared secured target itself prevents confirmation and exits non-zero without either flag. `EnvironmentError` ranks above `Fail`: a failed assertion beside that secured-target failure therefore aggregates to `EnvironmentError` and exits 3. See [CI integration](ci-integration.md) for authoring and provider-refusal rules.

**Refusals can break CI without the gating flags.** A security declaration raises the default exit when it is refused for its contents, fails confirmation, or its own named readiness, discovery or server-material access fails before confirmation. An unrelated or unattributed topology failure remains opt-in; the presence of a security block does not make every infrastructure failure unconditional. The run prints a security notice on stdout when this rule applies.

Parse, authoring, no-execution and provider/engine refusal rules are listed in the [exit-code policy](01_Technical_Architecture_and_Engineering_Blueprint.md#164-exit-codes). Provider guards cover `Bind`, `Validate`, `Resources`, `HostResources`, `Emit`, `CompileReferenceAssemblies` and fragment assembly. Read the diagnostic before assigning a provider bug: a guard can also expose an engine dispatch or host filesystem failure.

An aggregate `Fail` exits 1. The existing aggregate ranking places `EnvironmentError` above `Fail`, so a completed assertion failure beside an unconfirmed secured target's own readiness failure aggregates to `EnvironmentError` and exits 3. A topology failure with no attributable security failure or other refusal still exits 0 by default, or 3 with `--fail-on-env-error`. See [CI integration](ci-integration.md) for mixed-result precedence.

**Why is a step Inconclusive?** When the engine recorded one of these reasons, the terminal and HTML reports show it on a `reason:` line under the step, with the code in square brackets:

| Code | Meaning |
|------|---------|
| `step-timeout` | The step did not finish within its `timeout`. |
| `retry-timeout` | The polling window of a `verifyMode: RETRY` step ended before the step passed. |
| `retry-exhausted` | A `verifyMode: RETRY` step reached its retry limit before it passed. |
| `upstream-capture-unmet` | The step was not run: it uses a value that an earlier step did not capture. See [Capture fails or placeholder is empty](#capture-fails-or-placeholder-is-empty). |
| `upstream-step-failed` | The step was not run: an earlier step failed. See [Step is Inconclusive because an earlier step failed](#step-is-inconclusive-because-an-earlier-step-failed). |

Not every Inconclusive step has a `reason:` line. A `verifyMode: IMMEDIATE` step whose own capture did not match has none; its `provenance:` section shows `(no match)`. For any other step without the line, read its observation in the event stream (`--events`); the reports do not print it, because it may hold captured data.

**Opt into stricter gating with flags:**
```bash
# Fail breaks CI; environment errors do not (default)
vouchfx run ./tests

# Also break CI on environment errors
vouchfx run ./tests --fail-on-env-error

# Also break CI on inconclusive results
vouchfx run ./tests --fail-on-inconclusive

# Both
vouchfx run ./tests --fail-on-env-error --fail-on-inconclusive
```

---

## Secret leakage in exception messages

**Symptom:**
A `script.csharp` step throws an exception with a secret value in the message. The exception message is recorded as an observation in the `--events` JSON Lines output, where it becomes visible.

**Example:**
```csharp
- id: validate-token
  type: script.csharp
  code: |
    var token = Secrets.Resolve("vault/secrets/api-keys#api-token").Reveal();
    if (!token.StartsWith("sk_test_"))
      throw new Exception($"Invalid token: {token}");  // DANGER: reveals the token
```

**What it means:**
The `--events` JSON Lines stream passes through the same scrubbing as the terminal output and HTML report (both redact secret values and substitute declared paths). If a script throws an exception with a revealed secret in its message, that message is redacted before reaching the event stream, just as it is on the terminal.

**Fix:**

1. **Never embed resolved secret values in exception messages.** Use the reference path or a generic error message instead:
   ```csharp
   // Good: mentions the reference, not the resolved value
   throw new Exception("Token validation failed (source: vault/api-token)");

   // Also good: no secret mention at all
   if (!IsValidToken(token))
     throw new Exception("Invalid token format");
   ```

2. **The only deliberate escape hatch is `SecretString.Reveal()`.** Call it only at the moment you inject the value into a sink (e.g. an HTTP Authorization header), never write the revealed value back into `Vars` or any logged/serialised structure:
   ```csharp
   var token = Secrets.Resolve("vault/secrets/api-keys#api-token").Reveal();
   // Use token here at the injection point only; never store or log the revealed value
   if (!IsValidToken(token))
     throw new Exception("Token validation failed");  // No secret in the message
   ```

3. **Understand the three tiers of secret protection** (see blueprint [§17](01_Technical_Architecture_and_Engineering_Blueprint.md#17-secrets-and-configuration-management)):
   - **Tier 1: No bake into IL** — The secret value is never compiled into the C# source or IL (verified by SecretResolutionPipelineTests).
   - **Tier 2: Redaction in output** — Terminal output, HTML report, JUnit XML, and `--events` JSON Lines all redact secret values and substitute declared paths (values appear as `***REDACTED***`; resolved paths appear as the author's original declared text).
   - **Tier 3: Author discipline** — Beyond the engine's automated redaction, authors must still avoid embedding secrets in exception messages because the scrub cannot catch deliberately transformed values (base64, HMAC, substrings).

**Best practice:** Treat exception messages as user-visible; never embed secrets in them. Don't rely on the reproducibility envelope to show which secret a script used: it records no hash for a reference that appears only in `script.csharp` code (see blueprint [§14.7](01_Technical_Architecture_and_Engineering_Blueprint.md#147-the-reproducibility-envelope)).

---

## Build fails with warnings-as-errors

**Symptom:**
```
build.csproj : error : Treating warnings as errors.
CSC5001: warning CS8360: [details...] cannot have...
```

**What it means:**
The vouchfx codebase is compiled with `/WarnAsError` enabled (zero-warning policy). Any compiler warning (including `#nullable`, unused variable, etc.) is treated as a build error.

**Fix:**

1. **Address the root cause:** Read the warning message and fix it. Common examples:
   - Unused `using` statement → remove it.
   - Null-reference warning → add a null check or `!` operator.
   - Unused variable → remove it or prefix with `_`.

2. **If the warning is spurious or unavoidable:** Suppress it locally with `#pragma`:
   ```csharp
   #pragma warning disable CS8360
   // Your code here
   #pragma warning restore CS8360
   ```

3. **Run the format gate locally before pushing:**
   ```bash
   dotnet format --verify-no-changes
   ```
   This catches formatting issues (and indirectly, some warnings) early.

**Why the strict policy?** Zero-warning builds improve code quality and make intentional (narrowly-scoped) suppressions stand out in code review.

---

## Aspire topology timeouts or hangs

**Symptom:**
Tests hang or timeout waiting for the topology to start. The Aspire dashboard (if enabled) shows resources stuck in a transitional state.

**What it means:**
A service or dependency failed to start or became unhealthy. Common causes:

1. **A service depends on another service that is not declared.** Aspire cannot auto-discover undeclared dependencies.
2. **A healthcheck endpoint is broken.** vouchfx health-gates ports; if the port is open but the healthcheck fails, Aspire retries indefinitely.
3. **A container image does not exist or cannot be pulled.** `docker pull` fails silently in some Aspire configurations.

**Read the last health-check error first.** vouchfx does not print failed health-check attempts while the topology is starting, because most of them only mean that a container is still booting. If a resource never becomes ready, the environment error names it (for a database dependency `pg`, the resource is `pgdb`) and includes the most recent health-check error once:

```
... | last health-check error: <text from the health check>
```

This part, including its `last health-check error:` label, is one line of at most 256 characters; a longer one is cut and ends in `...`. If this part is missing, usually no health check had reported an error for that resource, so check whether its container started at all.

A dependency that did become ready has its own line in the output, `Dependency '<name>' is ready.`, so a declared dependency without one is where start-up stopped, or comes after that point. Services do not get a ready line.

**A health-check error printed after start-up is a real event.** Once every dependency and service has become ready, health-check warnings and errors are printed at their original level. One that appears while steps are running means a resource that was ready has since failed a health check: it has stopped responding, or it answers with an error. Check that container's logs before you look at the failing step.

**A quiet console doesn't prove that a dependency is still up.** Aspire checks a healthy resource about every 30 seconds and stops checking a container that has exited. Run `docker ps -a` while the suite is still running to see the container's state.

**Fix:**

1. **Find the failed resource in the event stream:**
   ```bash
   vouchfx run ./tests --events ./events.jsonl
   ```
   Read `message` in the failed scenario's `scenario-completed` record. When a resource never became ready, `message` names that resource and includes the last health-check error if there is one. That scenario has no `step-attempt` records, because no step runs when start-up fails. With `--parallel`, the same file can hold `step-attempt` records from other scenarios whose topologies did start.

2. **Verify all dependencies are declared in `environment.services` and `environment.dependencies`.** If a service tries to connect to a database not in the environment, the topology cannot satisfy it.

3. **Verify the healthcheck endpoint is fast and works.** Test it manually:
   ```bash
   docker run -d -p 8080:8080 myco/myservice:latest
   curl http://localhost:8080/health
   ```
   If the healthcheck endpoint hangs or fails, the container will be marked unhealthy.

4. **Check image availability:**
   ```bash
   docker pull myco/myservice:latest
   ```
   If the pull fails, the topology cannot start.

---

## Steps run but assertions fail

**Symptom:**
A step runs (e.g., an HTTP request succeeds with status 200) but the assertion fails:
```
Assertion failed: expected status 201, got 200
```

**What it means:**
The step executed successfully, but the response did not match the expected conditions. This is a **Fail** verdict — a genuine product defect, not an infrastructure problem.

**Fix:**

1. **Review the assertion.** Is it correct for the current test? `http.rest` asserts the
   status code and, through `expect.json` and `expect.bodyContains`, the response body. A
   failing body assertion's observation names the first one that did not hold — its
   JSONPath, a reason such as `mismatch`, `missing` or `notJson`, and your expected value,
   each cut to 256 characters with a trailing `…` if longer — with the JSON kind of what was
   found, never the response's own text. Remember that `expect.json` compares text: `2` does
   not match `2.0`, and an equality path must select exactly one node.
   ```yaml
   expect:
     status: 201  # Should this be 200?
     json:
       "$.status": PENDING  # Or has the service already moved it on?
   ```

2. **Examine the actual response.** Run the step in isolation (if possible) and log the full response:
   ```yaml
   - id: debug-response
     type: http.rest
     target: api
     method: GET
     path: /data
     # No expect block — just capture the response
     capture:
       response_body: "$"

   - id: log-it
     type: script.csharp
     code: |
       var resp = (string)Vars["response_body"];
       System.Console.WriteLine("Response: " + resp);
   ```

3. **Check the captured value.** A JSONPath capture can match the wrong field, or an empty string. The later step still runs with that value and can fail. If the capture matched nothing and nothing else sets the variable, a later Core step that uses it in a `{placeholder}` is skipped as Inconclusive instead: see [Capture fails or placeholder is empty](#capture-fails-or-placeholder-is-empty). If `variables` or another earlier step set the same name, the later step runs with that value. Steps from external providers aren't skipped.
   ```yaml
   - id: create
     type: http.rest
     target: api
     method: POST
     path: /resources
     capture:
       resource_id: "$.id"  # Is this the field you meant?

   - id: fetch
     type: http.rest
     target: api
     method: GET
     path: "/resources/{resource_id}"  # Does {resource_id} hold the right value?
   ```

4. **Re-run the scenario with `--events` to capture raw observations:**
   ```bash
   vouchfx run ./tests --events ./events.jsonl
   ```
   The JSON Lines file contains every step observation; examine it for the actual response.

---

## Capture fails or placeholder is empty

**Symptom:**
```
Capture failed: JSONPath '$.missing_field' did not match the response
```

or a later step is **Inconclusive** without having run, and the terminal and HTML reports show this line under it:

```
reason: depends on a value that step 'create' did not capture [upstream-capture-unmet]
```

The step's observation in the event stream (`--events`) also names the variable:

```json
{"captureUnmet":"resource_id","reason":"upstream-capture-unmet","originStepId":"create"}
```

or a placeholder resolves to an empty string or stays as literal text.

or `vouchfx validate` refuses the scenario:

```
FAIL  orders.e2e.yaml
    [Pipeline] step 'fetch': the placeholder '{order-id}' cannot be substituted in this field and would not be replaced by its value. Rename the capture 'order-id': use only letters, digits and underscores, and do not start with a digit (field 'path')
0 valid, 1 invalid (of 1 discovered).
```

**What it means:**

- **The capturing step is Inconclusive.** Its capture expression (JSONPath or XPath) did not match the step result.
- **A later step was skipped.** It uses `{resource_id}`, which the earlier step `create` should have captured but did not. The engine does not execute such a step, because an empty value could make it fail and blame the wrong component. Under `verifyMode: RETRY` it does not poll. Steps that depend on the skipped step's own captures are skipped as well.
- **A placeholder is empty or stays as written.** No earlier step declares the name under `capture`, and nothing else sets it. This is usually a misspelt name. The step still runs. In most fields the value is an empty string; in the `filter` of `db-assert.mongodb`, the `key` of `db-assert.dynamodb` and the `query` of `cache-assert.elasticsearch` the text `{name}` stays as written. `http.rest` body assertions make the step Inconclusive (`placeholderUnmet`) instead.
- **A scenario is refused because a placeholder cannot be substituted.** The scenario declares the name, but the field cannot substitute it, usually because the name contains a hyphen or a dot. `vouchfx validate` and `vouchfx run` refuse the scenario before it starts any container, and the message names the step, the field and the placeholder. The exit code is 4, unless another result in the same run already selected a nonzero code. Other valid scenarios in the run still execute. `run --watch` reports the refusal and keeps watching; no verdict changes its exit code. Rename the variable, capture, listener or receiver with letters, digits and underscores (`order-id` becomes `order_id`), and change its placeholders to match. Earlier releases did not substitute it and gave no warning.

For a skipped step, fix the step that the reason names (`originStepId` in the event stream); the skipped step itself needs no change. If that step passed, check its type: of the Core step types, only `http.rest`, `http.soap`, `metrics-assert.prometheus`, `storage-assert.s3` and `trace-expect.otlp` write captured values. For an external provider, check that provider's documentation. A run whose only problem is Inconclusive steps exits 0 unless you pass `--fail-on-inconclusive`.

**Fix:**

1. **Verify the JSONPath is correct.** Use a JSONPath tester (e.g., [jsonpath.com](https://jsonpath.com)) to test the expression against your response:
   ```json
   // Response
   { "user": { "id": 123, "name": "Alice" } }

   // Correct path
   $.user.id  // → 123

   // Incorrect path
   $.id       // → null (user is nested)
   ```

2. **Check the response structure.** The actual response may differ from what you expected:
   ```yaml
   capture:
     id: "$.id"  # Response has { "userId": 123 }, not { "id": 123 }
   ```

3. **Guard optional data explicitly before capturing it.** A missing JSONPath result is Inconclusive; captures have no implicit default:
   ```yaml
   # A missing value does not silently receive a default.
   # Check optional response fields in your assertion/script logic first:
   capture:
     error_code: "$.error.code"  # If 'error' is missing, the capture fails
     # Instead, check the response structure first in a script:
   ```

4. **Keep the capture verdict distinct from continuation.** `continueOnFailure` does not turn a missing capture into Pass:
   ```yaml
   - id: get-optional-data
     type: http.rest
     target: api
     method: GET
     path: /data
     expect:
       status: 200
     capture:
       optional_field: "$.optional"
     continueOnFailure: true  # A capture miss still reports Inconclusive
   ```

5. **Verify variable names match.** Placeholders are case-sensitive:
   ```yaml
   capture:
     UserId: "$.id"  # Captured as "UserId"

   # Later step
   path: "/users/{userid}"  # ERROR: {userid} ≠ {UserId}
   ```

---

## Step is Inconclusive because an earlier step failed

**Symptom:**
A step is **Inconclusive** with a duration of 0 ms, and the terminal and HTML reports show this line under it:

```
reason: not run because step 'create-order' failed [upstream-step-failed]
```

The event stream (`--events`) holds the same reason as the step's observation:

```json
{"reason":"upstream-step-failed","failedStepId":"create-order"}
```

**What it means:**
The step did not run. The earlier step `create-order` ended as Fail and does not set `continueOnFailure: true`, so it stopped the scenario. Every later step of that scenario names the same failed step. The scenario verdict is Fail, unless a step before the failed one ended as EnvironmentError, which outranks Fail.

**Fix:**

1. **Fix the step that the reason names** (`failedStepId` in the event stream). The step that did not run needs no change.
2. **If the later steps must run after that failure**, for example to clean up or to collect diagnostics, set `continueOnFailure: true` on the step that may fail. Do this for each earlier step that may fail. The flag on the clean-up step itself does not make it run:
   ```yaml
   - id: create-order
     type: http.rest
     target: api
     method: POST
     path: /orders
     expect:
       status: 201
     continueOnFailure: true  # The next step runs even if this one fails

   - id: clean-up
     type: http.rest
     target: api
     method: DELETE
     path: /orders/test-data
     expect:
       status: 204
   ```
   The scenario verdict is still Fail. If a later step then ends as EnvironmentError, that verdict outranks the Fail.

See [`continueOnFailure`](common-patterns.md#continueonfailure) for the full rule.

---

## Kafka messages not consumed (ordering or timing)

For a managed broker with `security:`, start with the [tested PEM TLS/mTLS
recipe](managed-kafka-security.md). An invalid broker PEM can pass metadata-only
validation and then fail readiness; check the declared server artefacts and matching
PEM type/location settings. Do not override the managed listener mechanics or replace
Aspire's allocated host address with a guessed port. The selected listener is secured;
Schema Registry and container connection references use the other plaintext listener.

The `1.0.0` assertion consumer manually assigns every actual topic partition at its earliest
retained offset. It does not wait for a consumer-group rebalance. Metadata discovery and the
record drain share a one-second attempt window; an empty partition does not stop the others.
Use `verifyMode: RETRY` when the matching record may arrive later. The step timeout controls
the overall retry budget, not a wider individual drain.

Your application's own subscribing consumer may need group-startup tuning. That is separate
from this assertion drain; `KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS: "0"` is not a prerequisite
for the vouchfx assertion. See [Compose broker bindings](compose-environments.md#bind-logical-targets)
for host-reachable advertised listeners and native readiness.

**Symptom:**
An `mq-expect.kafka` step fails to find a message that was published earlier, even with `verifyMode: RETRY`.

**What it means:**
Common causes:

1. **Message expired or was evicted before the step ran.** Each assertion attempt explicitly assigns the topic's actual partitions at their earliest retained offsets, so a record published before the step starts remains eligible. A record already removed by retention cannot be recovered; check topic retention against the publish-to-expect interval.
2. **Topic does not exist.** The message was published to a different topic.
3. **Key or match criteria are too strict.** The message exists but does not match the filter.
4. **Timing issue.** The system under test has not yet published the matching record. Suite steps run in order; use `verifyMode: RETRY` for asynchronous application work.

**Fix:**

1. **Ensure the order: publish → expect.** In your steps, publish first, then expect:
   ```yaml
   - id: publish-order-event
     type: mq-publish.kafka
     target: kafka
     topic: orders.created
     payload: |
       { "orderId": "123", "status": "new" }
     key: "123"

   # Later step (runs after publish completes)
   - id: expect-order-event
     type: mq-expect.kafka
     target: kafka
     topic: orders.created
     match:
       key: "123"
     verifyMode: RETRY
     timeout: 10s
   ```

2. **Use a consistent topic name.** Verify the publish and expect steps reference the same topic:
   ```yaml
   - id: publish
     type: mq-publish.kafka
     topic: order.created  # All lowercase

   - id: expect
     type: mq-expect.kafka
     topic: order.created  # Must match exactly
   ```

3. **Relax the match criteria temporarily to debug.** Remove the `key` or other filters to see if the message exists:
   ```yaml
   match:
     # Removed strict key filter for debugging
     payloadContains: "orderId"
   ```

4. **Use `verifyMode: RETRY`** with a reasonable `timeout` (e.g., 10–30 seconds):
   ```yaml
   - id: expect-with-polling
     type: mq-expect.kafka
     target: kafka
     topic: orders.created
     match:
       key: "123"
     verifyMode: RETRY
     timeout: 10s  # Wait up to 10 seconds, polling with backoff
   ```

5. **Check Kafka broker health.** If the broker is slow or unhealthy, messages may be delayed:
   ```bash
   docker logs <kafka-container-id>
   ```

6. **Understand Kafka's offset management.** Each attempt explicitly assigns every topic partition at its earliest retained offset. Discovery and consumption share the bounded attempt window; EOF on one partition does not end the others. Ensure the broker's advertised listener is reachable from the CLI host, the declared security material matches, and the publish step precedes the expect step. Retained data remains eligible, but a bounded attempt may need another RETRY attempt to find a match.

---

## RabbitMQ: message not in queue (ownership, durability, publish-after-declare)

**Symptom:**
An `mq-expect.rabbitmq` step asserts on a queue but the message is not found, even though the publish step ran first.

**What it means:**
Common causes:

1. **Queue does not exist.** RabbitMQ routing requires the queue to exist before a message can be routed to it.
2. **Durability mismatch.** The queue was declared as transient (auto-delete) in a previous test and was deleted when emptied.
3. **Wrong routing key.** The routing key used in the publish step does not match the queue name or binding.
4. **Message was already consumed.** Another consumer drained the queue before the assertion ran.

**Fix:**

1. **Declare the queue explicitly in the environment.** If your SUT declares the queue at startup, ensure the HTTP trigger step runs before the assertion:
   ```yaml
   steps:
     # Step 1: Trigger SUT to declare the queue
     - id: initialize-service
       type: http.rest
       target: rabbitmq-service
       method: POST
       path: /init
       expect:
         status: 200

     # Step 2: Now the queue exists; publish a message
     - id: publish-message
       type: mq-publish.rabbitmq
       target: events-rmq
       routingKey: orders-notifications
       payload: '{"orderId":"123"}'

     # Step 3: Assert the message is in the queue
     - id: assert-message
       type: mq-expect.rabbitmq
       target: events-rmq
       queue: orders-notifications
       match:
         payloadContains: "123"
       verifyMode: RETRY
       timeout: 10s
   ```

2. **Use durable queues.** In your SUT or topology setup, declare queues with the durable flag set to `true`:
   ```csharp
   // Example: declaring a durable queue in RabbitMQ client
   channel.QueueDeclare(
       queue: "orders-notifications",
       durable: true,
       exclusive: false,
       autoDelete: false
   );
   ```

3. **Match the routing key to the queue name.** When using the default exchange, the routing key must match the queue name exactly:
   ```yaml
   - id: publish
     type: mq-publish.rabbitmq
     routingKey: orders-notifications  # Routes to this queue name

   - id: assert
     type: mq-expect.rabbitmq
     queue: orders-notifications  # Same as routing key
   ```

4. **Use `verifyMode: RETRY`** to wait for eventual consistency:
   ```yaml
   - id: assert-with-retry
     type: mq-expect.rabbitmq
     target: events-rmq
     queue: orders-notifications
     match:
       payloadContains: "123"
     verifyMode: RETRY
     timeout: 15s
   ```

---

## NATS: Inconclusive verdict on mq-expect.nats (stream created after publish — lost message)

**Symptom:**
An `mq-expect.nats` step times out with an `Inconclusive` verdict, but the message was published in a preceding step.

**What it means:**
NATS JetStream messages are **only retained if the stream exists before they are published.** If you publish to a subject before the stream is created, the message is lost and cannot be recovered. The step then polls indefinitely and times out.

**External-producer scenario:** the system under test publishes before a matching JetStream stream
exists, then a later expect step creates the stream after that message has already been lost.
Configure the stream and its subjects before triggering the system under test.

The built-in `mq-publish.nats` provider creates the requested stream before publishing. A normal
built-in publish → expect sequence does not require a deliberately failing warm-up assertion.

**Fix:**

1. **Create the stream before an external producer sends messages.** Declare it in the application or broker setup, with subjects matching the publication. When using the built-in publisher, use the same explicit stream and subject in the publish and expect steps:
   ```yaml
   steps:
     - id: publish-order-event
       type: mq-publish.nats
       target: nats-broker
       subject: orders.created
       stream: ORDERS_CREATED
       payload: '{"orderId":"123"}'

     - id: assert-order-event
       type: mq-expect.nats
       target: nats-broker
       subject: orders.created
       stream: ORDERS_CREATED
       match:
         payloadContains: "123"
       verifyMode: RETRY
       timeout: 10s
   ```

2. **Use explicit stream names to avoid derivation ambiguity.** When two subjects might derive to the same stream name, use explicit names:
   ```yaml
   - id: publish
     type: mq-publish.nats
     target: nats-broker
     subject: orders.created
     stream: ORDERS_CREATED  # Explicit name prevents collisions

   - id: assert
     type: mq-expect.nats
     target: nats-broker
     subject: orders.created
     stream: ORDERS_CREATED  # Must match the publish step
   ```

3. **Understand stream name derivation.** Subject names are converted to stream names by uppercasing and replacing non-alphanumeric characters (except `-`) with underscores. For example:
   - `orders.created` → `ORDERS_CREATED`
   - `orders_created` → `ORDERS_CREATED` (collision!)
   - `orders-created` → `ORDERS-CREATED` (different from `orders.created`)

   When in doubt, use explicit `stream` names in both publish and expect steps.

4. **Use separate NATS dependencies per scenario.** If you have multiple scenarios asserting on the same subject, give each scenario its own `nats` dependency to avoid cross-scenario message bleed:
   ```yaml
   # Scenario 1
   environment:
     dependencies:
       nats-scenario-1:  # Separate instance
         type: nats

   # Scenario 2
   environment:
     dependencies:
       nats-scenario-2:  # Separate instance
         type: nats
   ```

---

## Azure Service Bus: entity not declared in dependency config → EnvironmentError

**Symptom:**
```
RunSuiteAsync: topology failed to start - queue 'my-queue' not found on service-bus dependency
```

**What it means:**
Azure Service Bus Emulator (and real Azure Service Bus) requires queue and topic declarations to be made explicit in the test's `environment.dependencies` section. Queues and topics that are not declared will not be created, and messages sent to them will fail with an EnvironmentError.

**Fix:**

1. **Declare all queues and topics in the environment.** List them explicitly under the `azureservicebus` dependency:
   ```yaml
   environment:
     dependencies:
       service-bus:
         type: azureservicebus
         queues:
           - order-commands
           - order-notifications
         topics:
           - name: order-events
             subscriptions:
               - fulfillment-sub
               - billing-sub
           - name: shipment-events
             subscriptions:
               - tracking-sub
   ```

2. **Match queue and topic names exactly.** Ensure the `mq-publish` and `mq-expect` steps reference the declared names:
   ```yaml
   steps:
     - id: publish
       type: mq-publish.azureservicebus
       target: service-bus
       queue: order-commands  # Must be declared above

     - id: assert
       type: mq-expect.azureservicebus
       target: service-bus
       queue: order-commands  # Same name
   ```

3. **For topic subscriptions, declare both the topic and subscription.** A subscription cannot be created without its parent topic:
   ```yaml
   environment:
     dependencies:
       service-bus:
         type: azureservicebus
         topics:
           - name: order-events
             subscriptions:
               - fulfillment-sub  # This subscription must have a parent topic
   ```

4. **Understand the entity declaration syntax.**
   - **Queues** are simple strings: `queues: [queue1, queue2, ...]`
   - **Topics** are objects with a `name` and optional `subscriptions` array: `topics: [{name: topic1, subscriptions: [sub1, sub2]}]`

---

## Redis: AuthenticationError from the SUT (missing password credential)

**Symptom:**
Your system under test fails with an authentication error when connecting to Redis:
```
AuthenticationError: WRONGPASS invalid username-password pair
```

or

```
ERR invalid password
```

**What it means:**
The managed Redis dependency (provided by Aspire) has authentication enabled, and your SUT is either:
1. Not providing the password at all.
2. Using the wrong password or username.

**Fix:**

1. **Inject the Redis password via environment variable.** The engine stages the Redis connection string (including password) as `conn::<target>`. Inject it into your SUT:
   ```yaml
   environment:
     services:
       my-service:
         image: myco/my-service:latest
         env:
           REDIS_CONNECTION_STRING: ${conn:cache}
   ```

   Your SUT should then parse this connection string and use it to connect.

2. **If your SUT requires host, port, and password separately,** extract them:
   ```yaml
   environment:
     services:
       my-service:
         image: myco/my-service:latest
         env:
           REDIS_HOST: ${conn:cache.host}
           REDIS_PORT: ${conn:cache.port}
           REDIS_PASSWORD: ${conn:cache.password}
   ```

3. **For .NET applications using StackExchange.Redis,** construct the connection options from the credentials:
   ```csharp
   string connString = Environment.GetEnvironmentVariable("REDIS_CONNECTION_STRING");
   var options = ConfigurationOptions.Parse(connString);
   var redis = ConnectionMultiplexer.Connect(options);
   ```

4. **If the error persists,** verify the Redis container is healthy:
   ```bash
   docker logs <redis-container-id>
   redis-cli -h localhost -p 6379 -a <password> ping
   ```

---

## SQL Server: slow cold start; EnvironmentError on first pull

**Symptom:**
```
RunSuiteAsync: topology failed to start - HealthGate timeout of 00:00:20 on resource 'sqlserver'
```

The SQL Server container takes a long time to start for the first time.

**What it means:**
SQL Server is a large image (multiple gigabytes) and has a lengthy initialisation sequence. On the first run, Docker must pull the image from the registry, which can exceed the Aspire/DCP 20-second health check window.

**Fix:**

1. **Pre-warm the SQL Server image locally before running the suite** (most effective):
   ```bash
   # Managed sqlserver dependency: Aspire default (unless version is overridden).
   docker pull mcr.microsoft.com/mssql/server:2022-latest
   # Azure Service Bus SQL sidecar: engine digest pin (2022-CU27-GDR1-ubuntu-22.04).
   docker pull mcr.microsoft.com/mssql/server@sha256:cf8f0ab2ebe61feec2eed2629061a07d247f791c2a8ddda74a4ac9f06a291718
   ```
   Pull the reference your topology uses: the managed `sqlserver` dependency uses Aspire's default
   tag above unless you set `version:`; the hidden Azure Service Bus SQL sidecar uses the exact
   digest from `scripts/ci/image-pins.json`. Pulling only the default tag does not warm the
   pinned sidecar. Once the matching image is cached, subsequent startups avoid the cold pull.

2. **In CI, use the `prewarm-images` workflow input** (GitHub Actions):
   ```yaml
   vouchfx-e2e:
     uses: tomas-rampas/vouchfx/.github/workflows/vouchfx-run.yml@<commit-sha>
     with:
       vouchfx-ref: <engine-tag-or-sha>
       scenario-path: ./tests/e2e
       prewarm-images: |
         mcr.microsoft.com/mssql/server:2022-latest
         mcr.microsoft.com/mssql/server@sha256:cf8f0ab2ebe61feec2eed2629061a07d247f791c2a8ddda74a4ac9f06a291718
   ```

3. **Ensure sufficient disk space and memory.** SQL Server requires at least 2 GB RAM and adequate disk space. If your Docker daemon is resource-constrained, increase limits.

4. **Understand the startup sequence.** SQL Server's health check waits for the database engine to be ready, which involves filesystem initialisation. This is non-configurable; the 20-second Aspire window is a hard limit.

---

## SMTP/Mailpit: mail not found (wrong target key — HTTP API vs. SMTP endpoint)

**Symptom:**
Your system sends an email via SMTP, but the `mail-expect.smtp` step finds no messages.

**What it means:**
Common causes:

1. **Your SUT is not connecting to Mailpit.** The SMTP endpoint is not injected or the SUT is ignoring it.
2. **Wrong environment variable names.** The SUT expects different variable names than what the test provides.
3. **Mailpit HTTP API is not reachable.** The step is querying the wrong endpoint.

**Fix:**

1. **Inject both the SMTP host and port separately.** Mailpit exposes two endpoints:
   - HTTP API for querying: `conn::mailpit` (e.g., `http://localhost:8025`)
   - SMTP server for sending: `svc::mailpit-smtp` with separate host and port

   Ensure your SUT gets both:
   ```yaml
   environment:
     services:
       my-app:
         image: myco/my-app:latest
         env:
           SMTP_HOST: ${conn:mail.host}
           SMTP_PORT: ${conn:mail.port}
   ```

2. **Verify the SUT is sending email.** Add a debug HTTP step before the mail assertion to confirm the SUT is processing the request:
   ```yaml
   - id: send-email-request
     type: http.rest
     target: my-app
     method: POST
     path: /send-welcome
     body:
       to: alice@example.com
       subject: "Welcome"
     expect:
       status: 202
   ```

3. **Use `verifyMode: RETRY`** to wait for SMTP delivery:
   ```yaml
   - id: assert-email
     type: mail-expect.smtp
     target: mail
     expect:
       count: 1
       match:
         to: alice@example.com
         subject-contains: "Welcome"
     verifyMode: RETRY
     timeout: 30s
   ```

4. **Check Mailpit is running.** Verify the container is healthy:
   ```bash
   curl http://localhost:8025/api/v1/messages  # Should return JSON
   ```

5. **Understand match semantics.** All criteria (to, subject-contains, body-contains) are AND-conjunctive:
   ```yaml
   match:
     to: alice@example.com
     subject-contains: "Welcome"
     body-contains: "Thank you"
   # Message must match ALL three criteria
   ```

   If you are not finding a message, relax the criteria one by one to isolate the mismatch:
   ```yaml
   # First, check if ANY email exists to this address
   match:
     to: alice@example.com

   # Then add subject filtering
   match:
     to: alice@example.com
     subject-contains: "Welcome"

   # Finally, add body filtering
   match:
     to: alice@example.com
     subject-contains: "Welcome"
     body-contains: "Thank you"
   ```

---

## Cross-scenario state bleed on non-reset stores (DynamoDB, MinIO, S3)

**Symptom:**
When you run multiple scenarios sequentially on the same topology, data from one scenario is visible in the next scenario. This happens with datastores that are not automatically reset (DynamoDB, MinIO and S3).

**What it means:**
DynamoDB, MinIO and S3 (`s3`) are not cleared between sequential scenarios — any writes one scenario makes persist into the next. This is a deliberate limitation (out of scope). Other datastores (PostgreSQL, SQL Server, MySQL, MongoDB, Redis, Elasticsearch) are automatically reset between scenarios.

**Solutions:**

1. **Run scenarios in parallel (preferred).** Parallel execution isolates each scenario in its own topology, avoiding any cross-scenario state:
   ```bash
   # Run all scenarios in parallel (each gets its own containers); N must be >= 1
   vouchfx run tests/e2e --parallel 4
   ```

2. **Add explicit cleanup steps.** As the first step of each scenario, explicitly clean the datastore:
   ```yaml
   steps:
     # Scenario 2: start fresh
     - id: cleanup-dynamodb
       type: script.csharp
       description: Clear DynamoDB tables for this scenario.
       code: |
         var config = new Amazon.DynamoDBv2.AmazonDynamoDBConfig { ServiceURL = (string)Vars["conn::dynamo"] };
         var client = new Amazon.DynamoDBv2.AmazonDynamoDBClient(config);
         try
         {
             // Delete items you wrote in the prior scenario (application-specific logic)
         }
         finally { client.Dispose(); }
   ```

   > **Note:** `script.csharp` contributes no compile references of its own — the AWS SDK types
   > above compile only because a step from a provider that contributes them (such as
   > `db-assert.dynamodb`) appears somewhere in the same scenario. A scenario whose only DynamoDB
   > interaction is this cleanup script will fail to compile; include at least one
   > `db-assert.dynamodb` step, or perform the cleanup through your SUT's own API instead.

3. **Use scenario-scoped keys.** Prefix your test data with a scenario identifier, then delete by prefix pattern rather than table-wide flush.

---

## State reset failed (environment error naming a dependency)

**Symptom:**
A scenario fails during the reset phase (between scenarios in a sequential suite) with an environment error message like:
```
state reset (postgres) reset failed for dependency 'orders-db': …
```

**What it means:**
The engine attempted to clear a dependency's state between scenarios (the reset runs after each scenario completes in a sequential multi-scenario suite), but the reset operation failed. This is an **environment error** — a failure of the test infrastructure, not a failure of the system under test. Possible causes:

1. **Store became unhealthy mid-suite** — a container crashed, lost network connectivity, or hit a resource limit. Check Docker logs: `docker logs <container-id>`.
2. **SQL Server with exotic schemas** — temporal (system-versioned) tables are handled, but Respawn may fail on other unusual patterns (cross-database foreign keys, graph tables); consult Respawn's documented limitations.
3. **MongoDB capped or time-series collections** — these collections reject the document deletion the reset performs; remove them from the seeded data or use standard collections.
4. **Elasticsearch reporting per-document failures** — a delete-by-query partially failed; check Elasticsearch logs and ensure the cluster has sufficient resources.
5. **Connection/authentication lost** — the test infrastructure's credentials or network path to the store changed between scenarios.

**Solutions:**

1. **Check the event stream** for the full reset error message — it names the dependency and the specific failure stage (`init`, `create`, or `reset`):
   ```bash
   vouchfx run tests/my-scenario.e2e.yaml --events my-events.jsonl
   # Read the failure details from the environment-error event
   ```

2. **Inspect container health** — if a Docker container reset failed:
   ```bash
   docker ps | grep <dependency-name>
   docker logs <container-id>
   ```

3. **For MongoDB**, remove capped and time-series collections from the test data or switch to standard collections.

4. **For SQL Server**, temporal tables are handled automatically; if the reset still fails, look for other exotic schema patterns (cross-database foreign keys, graph tables) and consult Respawn's documented limitations.

5. **For Elasticsearch**, ensure the cluster is healthy and has sufficient resources; check the cluster health status:
   ```bash
   curl http://localhost:9200/_cluster/health
   ```

---

## Validation errors at authoring time

**Unknown step type (vouchfx validate or pre-compilation)**

**Symptom:**
```
FAIL  my-test.e2e.yaml
    [Schema] (line 45) unknown step type 'db-assert.oracle' - not a registered provider (expected <family>.<provider>, e.g. 'db-assert.postgres').
```

**What it means:**
A step's `type` field is well-formed (matches the `<family>.<provider>` pattern) but does not match any registered provider. This is caught early by `vouchfx validate` (compile-level validation without Docker) with a precise line number and stage, so you can fix the provider name before attempting to run the suite. Note: malformed types like a bare `postgres` or `db_assert.postgres` (with underscore) are rejected by the schema's pattern check instead, reported as separate [Schema] errors — the "unknown step type" message specifically catches well-formed-but-unregistered types.

**Fix:**

1. **Check the step type against the registered providers.** Consult the [Language Reference](language-reference.md) or run `vouchfx list` to see all available step types:
   ```bash
   vouchfx list
   ```

2. **Correct the `type` field to a registered provider.** Ensure it follows the `<family>.<provider>` naming convention and matches one of the Core providers:
   ```yaml
   # Schema error: malformed (missing family)
   - id: my-step
     type: postgres
   
   # Schema error: malformed (wrong separator)
   - id: my-step
     type: db_assert.postgres
   
   # Unknown-type error (well-formed but not a Core provider)
   - id: my-step
     type: db-assert.oracle
   
   # Correct (matches a registered Core provider)
   - id: my-step
     type: db-assert.postgres
   ```

3. **Use `vouchfx validate` before running.** It catches both malformed types (schema pattern errors) and well-formed-but-unregistered types (unknown-step-type errors), plus missing required fields, without needing Docker:
   ```bash
   vouchfx validate ./tests/e2e
   ```

**A name contains a line break**

**Symptom:**
```
FAIL  break-at-end.e2e.yaml
    [Parse] Parse / AST error: step '(variables)': variables key 'order_id\u000a' may not contain a line break
FAIL  break-inside.e2e.yaml
    [Schema] (line 2) Property name 'order\u000aid' may not contain a line break.
0 valid, 2 invalid (of 2 discovered).
```

**What it means:**
A variable or capture name contains a line break (the line feed character). Which message you see depends on where the line break is:

- Inside the name, the schema refuses it: `[Schema]`, with the line number.
- At the end of the name, the engine refuses it when it reads the scenario: `[Parse]`. For a capture or a step the message gives the line of the step; for a variable it gives only the name. A step `id` that ends in a line break is refused in the same way.

`\u000a` in the message stands for the line break. In these messages, vouchfx shows a control character in an authored name as `\u` and four hexadecimal digits, so search your file for the name without that part.

`validate` exits 4. `run` reports the scenario as Inconclusive and exits 4, unless another result in the same run already selected a nonzero code. Earlier releases accepted a line break at the end of these names.

**Fix:**

Remove the line break from the name. It can come from `\n` in a double-quoted name, or from a block scalar (`|` or `>`) used as the name; a step `id` is a value, and a variable or capture name is a key. For a variable name:

```yaml
# Refused: the quoted key ends in a line break
variables:
  "order_id\n": "o-1"

# Refused: a block scalar (| or >) keeps the line break after its last line
variables:
  ? |
    order_id
  : "o-1"

# Correct
variables:
  order_id: "o-1"
```

---

## Git selection diagnostics

When using `--changed-since`, the CLI invokes git to determine which scenarios have changed. Three distinct error messages indicate different failure modes:

**Symptom 1:**
```
Could not run git for <operation>. Is git installed and on PATH?
```

**What it means:**
The bounded CLI search found no eligible file called `git` (or `git.exe` on Windows). Either git is not installed, or its installation directory is not in the `PATH` environment variable.

**Fix:**

1. **Verify git is installed:**
   ```bash
   git --version
   ```
   If this command fails, install git for your platform.

2. **Add git to `PATH`:**
   - **Windows:** Git for Windows installer typically adds `git.exe` to `PATH` automatically. If you installed git manually or to a custom location, add its `bin` directory to your `PATH`. **Note:** The selection looks only for `git.exe`, not `.cmd` or `.bat` shims. If your `PATH` contains only a git shim (e.g. from Chocolatey or another package manager), you must install the full Git for Windows package (which includes `git.exe`) or locate a real `git.exe` and add that directory to `PATH` *before* the shim directory.
   - **macOS:** If you installed git via Homebrew or Xcode, it is already on `PATH`. If installed manually, verify the installation directory is in `PATH`:
     ```bash
     which git
     ```
   - **Linux:** Install via your package manager (e.g. `sudo apt-get install git`), which adds it to `PATH`.

3. **Verify `PATH` from vouchfx:**
   The selection searches `PATH` in the order it appears in your environment. Print your current `PATH`:
   ```bash
   # Windows (PowerShell)
   $env:PATH
   
   # POSIX
   echo $PATH
   ```
   and confirm that the directory containing your git executable appears in this list.

---

**Symptom 2:**
```
Could not start git for <operation>. A git executable was found on PATH, but the operating system refused to start it. Is the selected git on PATH a valid executable this user may run?
```

**What it means:**
A selected candidate could not start for an error outside the supported load-recovery cases, or the pinned executable failed during diff or status. No alternative is used after a binary has started. Verify that the discovery directory exists and that your git installation is accessible and complete. A `.cmd` or `.bat` shim is never a candidate.

**Symptom 3:**
```
Could not start git for the change-set computation. The bounded PATH search found candidates, but the operating system refused to load them. Install a valid git executable this user may run and place its directory earlier on PATH.
```

**What it means:**
Every attempted candidate failed before execution with a supported OS load error. Selection examines at most 220 complete `PATH` entries and 32,768 UTF-16 code units, and attempts at most 32 distinct candidates. It skips empty and relative entries without resolving them against the current directory. It does not launch a shell to interpret a text file.

**Fix:**

1. Install a complete git distribution for your platform. On Windows, use a real `git.exe`; on POSIX, check execute permission and any required interpreter or loader.
2. Remove invalid placeholders or place the real installation directory earlier on `PATH`, within the search limits. A successful shell `git --version` alone does not prove that vouchfx resolves the same binary: shells can use aliases, functions and shims that this selection refuses.
3. Retry selection from an existing repository. A real git that starts and rejects the repository or reference keeps its own failure; vouchfx never retries that result with another binary.

All three selection refusals retain exit 2. A timeout or failed capture also refuses selection without using partial output; caller cancellation follows the cancellation path instead.

---

## Provider requires a newer engine

**Symptom:**

```text
Provider registration refused: Provider 'rpc.json-rpc' requires engine 1.2.0; the running engine is 1.0.7.
```

`run`, `validate`, `list`, `schema` (`schema` only without `--environment-driver`), `scaffold` and `plan` print this while discovering providers and exit 3. No scenario runs. Further lines name each loaded assembly and its path. An invalid declaration uses the same wrapper with `declares an invalid MinEngineVersion`.

**What it means:**

The CLI compares `MinEngineVersion` with `VouchfxEngineVersion` metadata on `Vouchfx.Engine.Runtime` before the provider contributes a schema. Comparison is strict SemVer 2. A prerelease sorts before the matching stable version, and build metadata is ignored.

`Directory.Build.props` copies `-p:Version` into that stamp when release packaging sets it. A plain source build, including the main CI build, omits `-p:Version` and uses the checked-in fallback. A stale fallback refuses providers the source can host; see the 1.4.0 entry in the [changelog](changelog.md). Adding a newer changelog heading without raising the fallback, or raising the fallback past the newest heading, fails `HostProviderAdmissionTests.SourceCapabilityStamp_MatchesTheNewestChangelogVersion` in the unit-test run, not in the build.

`vouchfx --version` and JSON `engineVersion` report the informational version. A build or pack without `-p:Version` reports `1.0.0-0.local` plus a `+<commit>` suffix. That string is not the capability stamp.

**Fix:**

1. Read the version after `the running engine is`. When it is older than the newest version heading in `CHANGELOG.md` for the commit you built, raise the `VouchfxEngineVersion` fallback in `Directory.Build.props` to that heading and rebuild. Leave the package identity at `1.0.0-0.local`.
2. When the stamp already matches the release you are running and is still below the provider's minimum, install or build an engine at least that new. Loading a provider directory does not raise the host version.
3. The public `StepKindRegistry.BuildAndFreeze` overloads do not compare a host version. `ScenarioRunner.RunAsync`, `ScenarioRunner.RunSuiteAsync` and `ParallelSuiteRunner` apply the check when they rebuild the catalogue for a run. For example, the [ledger sample's runner](https://github.com/tomas-rampas/vouchfx-samples/tree/main/samples/ledger-jsonrpc) lists step kinds with the public assembly overload, which skips admission, and then calls `RunSuiteAsync`, which applies it.

---

## See also

- **[Recipes](recipes.md)** — Task-oriented examples for common scenarios.
- **[vouchfx-samples](https://github.com/tomas-rampas/vouchfx-samples)** — Real-world sample applications and test suites demonstrating patterns.
- **[Common Patterns](common-patterns.md)** — Authoring patterns and step structure.
- **[Language Reference](language-reference.md)** — Complete field reference for every step type.
- **[Technical Architecture Blueprint](01_Technical_Architecture_and_Engineering_Blueprint.md)** — How the system works (Aspire, Roslyn, memory model, verdict taxonomy, secrets).
- **[Project README](project-readme.md)** — Building and running vouchfx, CLI reference, exit codes.
