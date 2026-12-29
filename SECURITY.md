# Security Policy

vouchfx compiles declarative `.e2e.yaml` integration tests into C#, runs them
through Roslyn, and orchestrates container topologies (.NET Aspire)
to test distributed .NET systems end-to-end. Because it executes
generated code in privileged CI and handles references to secrets, we take
security reports seriously and aim to respond quickly and transparently.

This document describes how to report a vulnerability, what is in and out of
scope, and our coordinated-disclosure expectations.

## Reporting a vulnerability

**Please do not open a public GitHub issue, pull request, or discussion for a
suspected security vulnerability.** Public disclosure before a fix is available
puts every user at risk.

Report privately by **either** of these routes:

1. **GitHub private security advisory (preferred).** Go to the repository's
   **Security → Advisories → Report a vulnerability** page
   (`https://github.com/tomas-rampas/vouchfx/security/advisories/new`). This
   opens a private channel visible only to you and the maintainers, with a
   built-in workflow for coordinating the fix and publishing a CVE.

2. **Email.** Write to **`security@vouchfx.invalid`**.
   > ⚠️ **Placeholder address.** `security@vouchfx.invalid` is a deliberate
   > placeholder — no mailbox is provisioned yet. Until a real security contact and monitored inbox exist, **use the
   > GitHub private-advisory route above**, which works today. Replacing this
   > placeholder with a real, monitored address is a tracked governance item.

If you cannot use either route, open a *minimal*, non-revealing public issue that
says only "I have a security report, please provide a private contact" — never
include details, reproduction steps, or proof-of-concept in the public channel.

### What to include

A good report lets us reproduce and triage fast. Please include, where possible:

- A clear description of the issue and the **impact** (what an attacker can do).
- The **affected component** and version/commit (engine, a specific Core
  provider, the Provider SDK, or a CI template).
- **Reproduction steps** — ideally a minimal `.e2e.yaml` and/or environment that
  triggers the issue.
- Any **proof-of-concept**, logs, or stack traces (redact your own secrets
  first — see the secrets note below).
- The **configuration** in play: OS, .NET SDK version, Aspire/Docker versions,
  and whether you ran locally or in CI.
- Your assessment of **severity** and any known mitigations or workarounds.

> 🔐 **Redact secrets before sending.** vouchfx references secrets by reference
> only (`${secret:source/path}`) and resolves them at run time, never at compile
> time, so well-formed suites should never *contain* secret values (see "Secrets posture"
> below). If your reproduction nonetheless surfaces a credential in a log or
> dump, redact it before sending us the report.

## Our commitment (coordinated disclosure)

When you report privately, we will:

| Stage | Target |
| --- | --- |
| **Acknowledge** receipt of your report | within **3 business days** |
| **Initial assessment** (validity, severity, scope) | within **7 business days** |
| **Status updates** while we work a confirmed issue | at least every **7 business days** |
| **Fix or mitigation** for confirmed High/Critical issues | targeted within **90 days** of confirmation |

We follow a **coordinated-disclosure** model:

- We will work with you on a disclosure timeline and a mutually agreed
  publication date. Our default embargo is up to **90 days**, sooner if a fix
  ships earlier, and we may extend it for complex fixes — always in
  communication with you.
- We will publish a **GitHub Security Advisory** (and request a CVE where
  warranted) when the fix is released.
- We will **credit** you in the advisory and release notes for the report unless
  you ask to remain anonymous. We do not currently operate a paid bug-bounty
  programme.
- We ask that you give us reasonable time to remediate before any public
  disclosure, and that your testing does not harm users, degrade services, or
  access data that is not yours.

## Supported versions

vouchfx follows the **v1.x engine series**. The v1 public contracts — the
Provider SDK interfaces, the `.e2e.yaml` JSON Schema, and the JSON Lines
event-wire records — are frozen for v1.x and evolve additively only, enforced by
golden-file CI gates. Security fixes land on the latest v1.x release.

| Version | Supported          | Notes |
| ------- | ------------------ | ----- |
| 1.x     | :white_check_mark: | Active development; security fixes land here. |
| < 1.0   | :x:                | Alpha and release-candidate builds of 1.0.0 — upgrade to the latest 1.x. |

## Published 1.2.1 tool and GHSA-473q-m89c-ghf8

The published NuGet tool `vouchfx` 1.2.1 (repository commit
`204267fdfef8eb139a4cd88e08ea917e97bf7668`) bundles
`tools/net8.0/any/MySqlConnector.dll` with FileVersion 2.4.0 and ProductVersion
`2.4.0+76f8c519f746d65b1847a5bf5f168a2744589958`. The nuspec has no
`<dependencies>` because the package type is `DotnetTool`; the bundled DLL is
the shipped library. FileVersion 2.4.0 is inside
[GHSA-473q-m89c-ghf8](https://github.com/advisories/GHSA-473q-m89c-ghf8)
(NuGet `MySqlConnector`, vulnerable range `< 2.6.1`, first patched version
2.6.1, severity medium).

The advisory states that with `SslMode` set to `VerifyCA` or `VerifyFull` and
no configured CA certificate, an unvalidated TLS connection is treated as
secure and a clear-text password can be sent before the certificate is
checked. Its impact is a man-in-the-middle proxy that presents any
self-signed certificate and captures the password of a client whose
connection string uses `VerifyCA` or `VerifyFull`, omits `SslCa`, and uses a
non-empty password. A configured `SslCa`, CA-validated TLS, local connections
(Unix socket or loopback) and empty passwords are not affected. `SslMode`
`Preferred` or `Required` is out of scope. Users are affected only when their
connection strings meet those preconditions. No `SslMode` or `VerifyFull`
setting was found under `Vouchfx.Steps.DbAssert.Mysql`; connection strings may
come from the suite or the system under test.

On 1.2.1, avoid `VerifyCA` or `VerifyFull` without a configured CA (set
`SslCa`), or upgrade to 1.4.0 or later (those releases include
MySqlConnector >= 2.6.1).

This notice records the library version inside that published package and the
advisory's own conditions. Report newly discovered issues through the private
channels above.

## Published v1.x tools before 1.5.0 and GHSA-r5w3-c3gf-w53h

[GHSA-r5w3-c3gf-w53h](https://github.com/advisories/GHSA-r5w3-c3gf-w53h)
(CVE-2026-142212, severity high, CVSS 3.1 score 7.5) affects the NuGet
`YamlDotNet` package below 18.1.2, and 18.1.2 is the first patched version.
The impact is
availability only. A self-aliasing anchored sequence used as a mapping key
makes `YamlStream.Load` overflow the stack, which ends the process. The 16.x
line has no fix.

Every release from v1.0.0 up to and including v1.4.0 bundles `YamlDotNet`
16.3.0 (assembly version 16.0.0.0), and so does the `v1.5.0-rc.1` pre-release.
Engine 1.5.0 ships `YamlDotNet` 18.1.2 (assembly version 18.0.0.0). The
library packages that reference it, `Vouchfx.Sdk` and `Vouchfx.Engine.Authoring`
among them, up to 1.4.0 and in 1.5.0-rc.1,
depend on `YamlDotNet` 16.3.0, so a project that references them inherits it
and may see NU1903 when it restores. The remedy is the 1.5.0 packages.

The engine's own mitigation is a key-alias guard, which refuses this input
before the library loads the stream. It runs before every YAML stream load in
the engine and exists from `v1.5.0-rc.1`. v1.4.0 and earlier have neither the
guard nor the patched library, so there is no fix for them other than moving
to 1.5.0. The guard stays in 1.5.0 as a required control. An external provider
that calls `YamlStream.Load` on its own input was never covered by the guard,
and upgrading does not make untrusted input safe for such a provider.

What to do:

- Move to 1.5.0 when it is released.
- Until you move, do not validate, plan or run suites, or use Compose inputs,
  from a source you do not trust.
- Scanners will flag the bundled `YamlDotNet` 16.3.0 in v1.4.0 and earlier,
  and in the `v1.5.0-rc.1` pre-release. That finding is accurate for those
  releases, and the fix is 1.5.0. In `v1.5.0-rc.1` the key-alias guard covers
  the engine's own YAML loads, but the bundled library is still 16.3.0.

This notice records the library version inside the published packages and the
advisory's own conditions. Report newly discovered issues through the private
channels above.

## Published v1.x tools and GHSA-f7vh-h5g3-7jrh

Every `vouchfx` tool published up to and including v1.4.0, and the
`v1.5.0-rc.1` pre-release, bundles the `Aspire.Hosting` and
`Aspire.Hosting.AppHost` DLLs at a 13.4.x release, and every 13.4.x release is
inside the advisory's range. Releases up to and including v1.2.1 bundle 13.4.2;
the published packages for v1.0.4, v1.1.0, v1.2.0 and v1.2.1 were inspected.
v1.4.0, the first release that includes the Aspire 13.4.6 update recorded in
`CHANGELOG.md`, bundles 13.4.6, a patch update that does not fix this advisory,
and so does `v1.5.0-rc.1`. The tool bundles no Aspire dashboard binaries. The
versions bundled by v1.4.0 and earlier, and by `v1.5.0-rc.1`, are inside the
advisory's range (NuGet `Aspire.Hosting` and `Aspire.Hosting.AppHost`,
vulnerable range `< 13.6.5`, first and only patched version 13.6.5, severity
high). Current source has moved to 13.6.5 and removed the NuGet audit
suppression for
[GHSA-f7vh-h5g3-7jrh](https://github.com/advisories/GHSA-f7vh-h5g3-7jrh).
The advisory describes a macOS Aspire dashboard cookie leak via a YARP link.

Current source pins Aspire 13.6.5, the patched release.
`Aspire.Hosting.Elasticsearch` stays at 13.3.0, because NuGet has no later
release of it. No published release contains the fix yet; the first release
cut from current source will bundle 13.6.5. v1.x was held
on the 13.4.x patch line from 11 November 2026, and the owner lifted that hold
on 23 December 2026.

In the releases listed above, the affected path is judged unreachable. This is
an inference from the code, not a tested result. The reasons:

- The only production construction site of the Aspire host
  (`HeadlessTopology`) sets `DisableDashboard = true`. That flag can only be
  set in code: no configuration key or environment variable maps to it, and
  the host passes empty arguments.
- The tool ships no dashboard binaries. The CLI project sets
  `SkipAddAspireDefaultReferences=true`, and its build targets set a
  placeholder dashboard path rather than shipping the dashboard.
- vouchfx adds no YARP resource of its own. A suite can declare a YARP image
  under `services:`, but vouchfx still starts no dashboard alongside it.

Scanners that read the tool's `deps.json` or inspect the bundled DLLs will
flag the bundled `Aspire.Hosting` or `Aspire.Hosting.AppHost` 13.4.x against
this advisory. That finding is expected for v1.4.0 and earlier, and for
`v1.5.0-rc.1`; it does not mean the dashboard is running.

The repository's own build has no NuGet audit suppression and no audit-level
override, so it fails on an advisory. A guard test fails CI if either is added
to the build files or workflows, with one exemption: the
[GitHub workflow and the GitLab template](https://vouchfx.io/ci-integration/#installation-model)
that build the engine at the ref you pin report NU1901 to NU1904 as warnings.
The audit stays on in both. See
[A CI recipe build reports NU1903](https://vouchfx.io/troubleshooting/#a-ci-recipe-build-reports-nu1903).
Dependabot holds Aspire and YamlDotNet major updates.

What to do:

- If you run your own Aspire dashboard (your own AppHost or the Aspire CLI),
  upgrade it to 13.6.5 or later; vouchfx does not constrain its version.
- vouchfx passes no Aspire dependency to consumers of its library packages.
- Treat a scanner finding for the bundled `Aspire.Hosting` or
  `Aspire.Hosting.AppHost` 13.4.x in v1.4.0 and earlier, or in
  `v1.5.0-rc.1`, as known, with the basis above.

This notice records the library version inside the published packages and the
basis for the judgement. Report newly discovered issues through the private
channels above.

## Published tools and GHSA-4g86-54fm-h9h8

[GHSA-4g86-54fm-h9h8](https://github.com/advisories/GHSA-4g86-54fm-h9h8)
(severity critical) affects the NuGet `Aspire.Dashboard.Sdk` packages for
every platform below 13.6.5. NuGet's vulnerability data lists no other
package for it.

Stable `vouchfx` tools, v1.0.0 to v1.2.1, do not reference
`Aspire.Dashboard.Sdk` and contain no dashboard binaries. The CLI project
skips Aspire's default references at every stable release tag, and the
published v1.0.0 and v1.2.1 packages were inspected.

The 1.0.0 pre-releases (alpha and release-candidate builds) list
`Aspire.Dashboard.Sdk.linux-x64` 13.4.2 in the tool's `deps.json`, so
scanners will report this advisory against them. Those packages contain no
dashboard files (the alpha.1 and rc.6 packages were inspected), and the
engine starts Aspire with the dashboard disabled. Pre-releases are
unsupported: upgrade to the latest 1.x release, which removes the finding.

The repository builds without restoring the dashboard package and adds no
audit suppression for this advisory.

## Scope

### In scope

Security issues in the parts of this repository the project maintains:

- **The engine** (`Vouchfx.Engine.*`): compilation (parser → AST → CSX →
  Roslyn), orchestration (Aspire AppHost), execution (the
  collectible `AssemblyLoadContext` host, Polly resilience), and reporting.
- **The Core providers**: all twenty-five (`Vouchfx.Steps.*` under
  `src/Providers/Core`).
- **The Provider SDK** (`src/Sdk`) — the frozen v1 interface contract.
- **The CI templates and release workflow** we publish for consumers
  (`.github/workflows/`, `ci/`) — a software-supply-chain surface reviewed as
  such. Examples: template injection via untrusted input, secret/
  token exfiltration, or tampering with signed-release provenance.
- The **secrets-handling posture** and the **verdict taxonomy** insofar as a
  defect could leak a secret value or misclassify a security-relevant outcome.

Representative concerns we want to hear about: code-injection through the
YAML→CSX compilation path, escaping the collectible `AssemblyLoadContext`
(it is not a sandbox) or the assembly-graph hygiene rules, a customer DLL bridging the
`ScriptGlobalVariables` boundary, secret-value leakage into logs/the
reproducibility envelope, container-teardown flaws that orphan resources or
networks, and supply-chain weaknesses in the CI/release templates.

### Out of scope

- **Third-party providers** (any provider not shipped with the engine,
  whether or not it carries the Vouched badge). These are the responsibility of their respective
  authors; please report to them. We will help coordinate if a shared SDK issue
  is implicated.
- **Vulnerabilities in upstream dependencies** themselves (Aspire, Roslyn,
  Npgsql, Confluent.Kafka, etc.) — report those to the upstream project. If
  vouchfx's *use* of a dependency is what creates the exposure, that is in scope.
- The **system under test**: vouchfx executes your services and your `.e2e.yaml`
  suites; vulnerabilities in *your* application or test fixtures are yours.
- Issues requiring a **malicious maintainer**, physical access to a developer
  machine, or an already-compromised CI runner outside vouchfx's control.
- Reports generated solely by automated scanners with no demonstrated impact,
  best-practice/"hardening" suggestions with no concrete exploit, and social
  engineering of maintainers.

## Secrets posture (context for reporters)

By design, vouchfx never embeds secret *values* in suites or compiled output:

- Suites reference secrets only as `${secret:source/path}` — **never literals**.
- Secrets resolve **at run time, never at compile time**, so values are
  never baked into the emitted IL or the reproducibility envelope (which hashes
  the *reference*, never the value). The exact run-time moment belongs to the
  field: a step's own field resolves as that step executes, while
  `security.clientKeyPassword` resolves at first use of the certificate material
  it unlocks — after the topology is up and before any step runs. *Never at
  compile time* is the property in scope for a report; *at step execution* is
  true of a step's fields only and is not the guarantee being claimed here.
- Resolution returns a typed `SecretString` with no value-returning
  `ToString()`/`IFormattable`, so accidental interpolation redacts at the source.

If you find a path that violates any of these properties — a secret value
reaching a log, a report, the event stream, or the reproducibility envelope —
that is an in-scope, high-priority report.

## Governance note

The maintainers and review bar for the surfaces above are defined in
[`.github/CODEOWNERS`](.github/CODEOWNERS). The frozen v1 contracts and the
CI/release templates are owned and require review precisely because they are the
highest-impact (every-consumer) and supply-chain surfaces.

---

_This policy is a living document. The security contact address, the team
handles in CODEOWNERS, and the disclosure SLAs will be confirmed as the project
matures within the stable v1 series._
