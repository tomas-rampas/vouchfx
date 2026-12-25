// Regression test for the container-teardown leak defect (fix/aspire-teardown-leak).
//
// Root cause (§4.5 teardown discipline): vouchfx teardown called only
// DistributedApplication.DisposeAsync(), which in Aspire 13.4.2 does NOT call StopAsync and
// does NOT wait for DCP to delete containers (DcpPublisher:WaitForResourceCleanup defaults to
// false → DCP's stop fires a "Stopping" PATCH and returns immediately). The process then exits
// before the detached DCP apiserver finishes deletion → orphaned containers + the
// aspire-session-network-* network. The fix mirrors Aspire's own DistributedApplicationFactory:
// set WaitForResourceCleanup=true AND await a bounded app.StopAsync() before DisposeAsync.
//
// Scoping (security/safety): every container/network DCP creates is stamped with
// com.microsoft.developer.usvc-dev.creatorProcessId=<DCP apiserver PID>. That PID is the
// detached DCP apiserver this run spawned — NOT Environment.ProcessId (the test host), which DCP
// records separately as its --monitor target. The test therefore DISCOVERS the actual
// creatorProcessId from the probe container it just created (correlated by a per-run unique
// name), then scopes its assertion and its self-cleanup strictly to that discovered value. This
// makes the query and the rm operations impossible to point at any resource this run did not
// create: unrelated containers (e.g. ollapoc-*) carry no usvc-dev labels at all.
//
// DCP PROCESSES: this class also checks that the dcp and dcpctrl processes a topology started exit
// on their own. Teardown does not wait for them: HeadlessTopology.DisposeAsync can return while one
// is still finishing. Two tests therefore allow a fixed time after teardown, one for a normal
// dispose and one for a start that fails its readiness check, and only observe the processes.
//
// That check covers the whole machine, so it needs no other topology to start on the same machine
// meanwhile: a DCP process started by another program during the test would be counted as ours. This
// is a deliberate exception to the rule in AssemblyInfo.cs against assuming exclusive use of a
// machine-wide resource. Filtering by parent process could miss the detached API server, which is
// the process most likely to linger, and a false failure is safer than a missed survivor. Tests in
// this assembly are serial. For a local run, run this class alone or pass -m:1 to dotnet test.
//
// Run with:  dotnet test --filter "requires=docker&FullyQualifiedName~TopologyTeardownLeak"
// Excluded from non-Docker CI:  dotnet test --filter "requires!=docker"
using System.Diagnostics;
using System.Globalization;
using Vouchfx.Engine.Authoring.Model;
using Vouchfx.Engine.Orchestration;
using Vouchfx.TestSupport;
using Xunit;
using Xunit.Abstractions;

namespace Vouchfx.Engine.Orchestration.Tests;

/// <summary>
/// Docker-gated regression tests proving <see cref="HeadlessTopology.DisposeAsync"/> leaves no
/// orphaned containers or networks behind for the current run, and that every DCP process a
/// topology started exits within <see cref="DcpExitBound"/> of its teardown.
/// </summary>
/// <remarks>
/// <para>
/// All container and network assertions and the self-cleanup safety net are scoped to the DCP
/// <c>com.microsoft.developer.usvc-dev.creatorProcessId</c> value discovered at runtime from the
/// probe container, so the tests can never remove a resource they did not create.
/// </para>
/// <para>
/// The process checks are machine-wide and read-only: they count every DCP process that appears
/// while the topology runs, and never stop one. The file header says what that requires of the host.
/// </para>
/// </remarks>
public sealed class TopologyTeardownLeakTests
{
    /// <summary>Short name of this test assembly (carries DCP metadata via Aspire.AppHost.Sdk).</summary>
    private const string AppHostAssemblyName = "Vouchfx.Engine.Orchestration.Tests";

    /// <summary>The DCP label key stamped with the creating (DCP apiserver) process id.</summary>
    private const string CreatorProcessIdLabel = "com.microsoft.developer.usvc-dev.creatorProcessId";

    /// <summary>The DCP label key carrying the logical resource name (our base name + DCP suffix).</summary>
    private const string DcpNameLabel = "com.microsoft.developer.usvc-dev.name";

    /// <summary>Line separators for splitting docker CLI stdout (hoisted per CA1861).</summary>
    private static readonly char[] s_lineSeparators = { '\r', '\n' };

    /// <summary>Bound for a single docker CLI call so a wedged process can never hang CI.</summary>
    private const int DockerTimeoutMs = 30_000;

    /// <summary>The executable every production call in this class runs.</summary>
    private const string DockerExecutable = "docker";

    /// <summary>
    /// What the docker CLI says when the thing it was asked to inspect is no longer there.
    /// </summary>
    /// <remarks>
    /// The ONE message token <see cref="TryReadLabel"/> is allowed to treat as "not ours" instead of
    /// as a failure. Kept as a named constant so widening it is a visible edit rather than a
    /// looser-looking string literal, and <c>internal</c> so <c>DockerCliFailurePolicyTests</c> can
    /// pin the JOINT between this filter and <see cref="DescribeCliFailure"/> — see that row for
    /// what it does and does not prove.
    /// </remarks>
    internal const string VanishedContainerMarker = "No such object";

    /// <summary>How much of a failing child's stderr a failure message carries.</summary>
    /// <remarks>
    /// Enough for the line that matters ("Cannot connect to the Docker daemon at ...", "No such
    /// object: ...") and bounded so a child that dumps a help screen cannot bury the exit code
    /// under it. Not free to shrink: <see cref="VanishedContainerMarker"/> has to survive the cut,
    /// which is what <c>VanishedContainerFailure_IsStillRecognisableFromTheAssembledMessage</c>
    /// holds it to.
    /// </remarks>
    private const int StderrBudget = 2_000;

    /// <summary>The image every probe in the process checks runs. It listens on port 80 only.</summary>
    private const string ProbeImage = "traefik/whoami@sha256:c4717a8d1f0134a7444e24f881160e033991f23027c6c5a9a3f8fd22e70d1d44";

    /// <summary>
    /// How long a DCP process may outlive the teardown of the topology that started it. Matches
    /// <c>ClosureWaitBound</c> in
    /// <c>tests/Vouchfx.Cli.Tests/EnvironmentTopologyDurabilityDockerTests.cs</c>. Do not raise it:
    /// a process that outlives it is a teardown defect.
    /// </summary>
    private static readonly TimeSpan DcpExitBound = TimeSpan.FromSeconds(30);

    /// <summary>Interval between two reads of the DCP process list.</summary>
    private static readonly TimeSpan DcpPollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>How often one read of the DCP process list is tried before its error fails the test.</summary>
    private const int DcpReadAttempts = 3;

    private readonly ITestOutputHelper _output;

    public TopologyTeardownLeakTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// Starts a one-container topology with a per-run-unique probe name, confirms DCP created the
    /// container, discovers the run's DCP <c>creatorProcessId</c>, disposes the topology, and
    /// asserts that no container or network carrying that creatorProcessId survives. On the
    /// unfixed code the probe container and the <c>aspire-session-network-*</c> network outlive
    /// disposal, so the bounded poll never reaches empty and the test fails, naming the leftovers.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Topology_Dispose_LeavesNoOrphanedContainersOrNetworks_ForThisRun()
    {
        // A per-run-unique base name so the DCP resource name is unmistakably ours. DCP appends
        // its own suffix (e.g. "leakprobeNNNNNNNN-cevshvfy"), so the name label STARTS WITH this.
        // Lower-case alphanumeric only — DCP/Docker resource names reject most punctuation.
        var runToken = "leakprobe" + Guid.NewGuid().ToString("N")[..8];
        _output.WriteLine($"Run token (probe base name): {runToken}");

        HeadlessTopology? topology = null;
        string? creatorPid = null;
        try
        {
            // Start a lightweight real topology.
            topology = await HeadlessTopology.StartAsync(
                appHostAssemblyName: AppHostAssemblyName,
                configureResources: b => b.AddContainer(runToken, "traefik/whoami@sha256:c4717a8d1f0134a7444e24f881160e033991f23027c6c5a9a3f8fd22e70d1d44"));

            // PROVE DCP actually created the container before we dispose — otherwise the test is
            // vacuous and would pass even on buggy code. Poll up to 60s for a DCP-labelled
            // container whose name label starts with our run token, then read its creatorProcessId.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            do
            {
                creatorPid = TryDiscoverCreatorPidForProbe(runToken);
                if (creatorPid is not null)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500));
            }
            while (DateTime.UtcNow < deadline);

            if (creatorPid is null)
            {
                Assert.Fail(
                    $"PRECONDITION/ENVIRONMENT: DCP did not create a container named '{runToken}*' " +
                    $"carrying a '{CreatorProcessIdLabel}' label within 60s. The test cannot prove " +
                    "teardown behaviour because nothing was created. Check that Docker is creating " +
                    "containers and that the DCP label keys are correct for this Aspire version.");
            }

            var labelSelector = $"label={CreatorProcessIdLabel}={creatorPid}";
            _output.WriteLine($"Discovered DCP creatorProcessId: {creatorPid}");
            _output.WriteLine($"Label selector: {labelSelector}");

            var beforeContainers = RunDocker("ps", "-a", "--filter", labelSelector, "--format", "{{.Names}}");
            var beforeNetworks = RunDocker("network", "ls", "--filter", labelSelector, "--format", "{{.Name}}");
            _output.WriteLine(
                $"Before dispose — containers: [{string.Join(", ", beforeContainers)}], " +
                $"networks: [{string.Join(", ", beforeNetworks)}]");

            // Dispose the topology explicitly and await it. This is the code under test.
            await topology.DisposeAsync();
            topology = null;

            // Assert NO residue for THIS run. Poll both up to ~20s; on the fixed code the bounded
            // StopAsync + WaitForResourceCleanup=true means deletion has already completed (or
            // completes within the post-dispose settle), so both reach empty. On the buggy code
            // they never empty → assertion fails naming the leftovers.
            var remainingContainers = beforeContainers;
            var remainingNetworks = beforeNetworks;

            var settleBudget = TimeSpan.FromSeconds(20);
            var settleInterval = TimeSpan.FromMilliseconds(500);
            var settleDeadline = DateTime.UtcNow + settleBudget;
            do
            {
                remainingContainers = RunDocker("ps", "-a", "--filter", labelSelector, "--format", "{{.Names}}");
                remainingNetworks = RunDocker("network", "ls", "--filter", labelSelector, "--format", "{{.Name}}");
                if (remainingContainers.Count == 0 && remainingNetworks.Count == 0)
                {
                    break;
                }

                await Task.Delay(settleInterval);
            }
            while (DateTime.UtcNow < settleDeadline);

            _output.WriteLine(
                $"After dispose (+settle) — containers: [{string.Join(", ", remainingContainers)}], " +
                $"networks: [{string.Join(", ", remainingNetworks)}]");

            Assert.True(
                remainingContainers.Count == 0,
                "Leaked container(s) carrying this run's creatorProcessId survived DisposeAsync: " +
                $"[{string.Join(", ", remainingContainers)}]");
            Assert.True(
                remainingNetworks.Count == 0,
                "Leaked network(s) carrying this run's creatorProcessId survived DisposeAsync: " +
                $"[{string.Join(", ", remainingNetworks)}]");
        }
        finally
        {
            // Best-effort dispose if an assertion threw before we disposed.
            if (topology is not null)
            {
                try
                {
                    await topology.DisposeAsync();
                }
                catch
                {
                    // Swallow — the self-cleanup below is the authoritative safety net.
                }
            }

            // Self-cleanup safety net, STRICTLY scoped to the discovered creatorProcessId: force-
            // remove anything still carrying THIS run's label so a red test never leaves leftovers
            // and never touches unrelated containers (ollapoc-* carry no usvc-dev labels at all).
            if (creatorPid is not null)
            {
                ForceCleanupForThisRun($"label={CreatorProcessIdLabel}={creatorPid}");
            }
        }
    }

    /// <summary>
    /// Disposes a healthy one-container topology and asserts that every DCP process it started has
    /// exited within <see cref="DcpExitBound"/> of <see cref="HeadlessTopology.DisposeAsync"/>
    /// returning.
    /// </summary>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Topology_Dispose_EveryDcpProcessItStartedExitsWithinBound()
    {
        var runToken = "exitprobe" + Guid.NewGuid().ToString("N")[..8];
        var sampler = DcpProcessSampler.Start();
        HeadlessTopology? topology = null;
        string? creatorPid = null;
        try
        {
            topology = await HeadlessTopology.StartAsync(
                appHostAssemblyName: AppHostAssemblyName,
                configureResources: b => b.AddContainer(runToken, ProbeImage));

            var creationClock = Stopwatch.StartNew();
            while ((creatorPid = TryDiscoverCreatorPidForProbe(runToken)) is null
                && creationClock.Elapsed < TimeSpan.FromSeconds(60))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500));
            }

            Assert.True(
                creatorPid is not null,
                $"PRECONDITION/ENVIRONMENT: DCP did not create a container named '{runToken}*' within 60s.");

            // Without a live process here, the wait below would pass without having checked anything.
            Assert.True(
                sampler.ReadStartedAndAlive().Count > 0,
                "PRECONDITION: no dcp or dcpctrl process started by this topology was observed alive "
                + "just before DisposeAsync, so the test cannot say anything about their exit.");

            await topology.DisposeAsync();
            var sinceTeardown = Stopwatch.StartNew();
            topology = null;

            var started = await sampler.StopAsync();
            await AssertDcpProcessesExitWithinBoundAsync(started, sinceTeardown);
        }
        finally
        {
            await sampler.DisposeAsync();
            await DisposeQuietlyAsync(topology);
            if (creatorPid is not null)
            {
                ForceCleanupForThisRun($"label={CreatorProcessIdLabel}={creatorPid}");
            }
        }
    }

    /// <summary>
    /// Starts a topology whose readiness check can never pass and asserts that every DCP process it
    /// started has exited within <see cref="DcpExitBound"/> of the failed start returning.
    /// </summary>
    /// <remarks>
    /// The service declares port 8080 while its container listens on port 80 only. DCP can allocate
    /// the endpoint, so the start succeeds and the health gate then times out.
    /// <see cref="SuiteTopology"/> disposes the topology before it rethrows.
    /// </remarks>
    [Fact]
    [Trait("requires", "docker")]
    public async Task Topology_ReadinessFailure_EveryDcpProcessItStartedExitsWithinBound()
    {
        var runToken = "unready" + Guid.NewGuid().ToString("N")[..8];
        var environment = new EnvironmentSpec(
            Services: new Dictionary<string, ServiceSpec>
            {
                [runToken] = new ServiceSpec(
                    Image: ProbeImage,
                    Project: null,
                    ImagePullPolicy: null,
                    HttpPort: 8080,
                    Env: null),
            },
            Dependencies: null,
            Seed: null,
            ImageRegistry: null,
            ImagePullPolicy: null);

        // A failed start writes a diagnostic capture. Keep it out of the user's real directory.
        var scratch = Path.Combine(
            Path.GetTempPath(), "vouchfx-dcp-exit-" + Guid.NewGuid().ToString("N"));
        var originalOverride = Environment.GetEnvironmentVariable(DcpCapture.DirectoryOverrideVariable);

        var sampler = DcpProcessSampler.Start();
        SuiteTopology? topology = null;
        try
        {
            Environment.SetEnvironmentVariable(DcpCapture.DirectoryOverrideVariable, scratch);

            OrchestrationException? failure = null;
            try
            {
                topology = await SuiteTopology.StartAsync(
                    environment,
                    AppHostAssemblyName,
                    startupTimeout: TimeSpan.FromSeconds(8));
            }
            catch (OrchestrationException ex)
            {
                failure = ex;
            }

            var sinceTeardown = Stopwatch.StartNew();
            var observedBeforeReturn = sampler.StartedCount;
            var started = await sampler.StopAsync();

            Assert.True(failure is not null, "PRECONDITION: the start was expected to fail its readiness check.");

            // The kind alone is not enough: the classifier also gives it to timeouts during the start.
            Assert.Equal(OrchestrationErrorKind.HealthGate, failure.Info.Kind);
            Assert.Equal(ResourceAcquisitionStage.Readiness, failure.AcquisitionStage);

            Assert.True(
                observedBeforeReturn > 0,
                "PRECONDITION: no dcp or dcpctrl process started by this topology was observed before "
                + "the failed start returned, so the test cannot say anything about their exit.");

            await AssertDcpProcessesExitWithinBoundAsync(started, sinceTeardown);
        }
        finally
        {
            await sampler.DisposeAsync();
            await DisposeQuietlyAsync(topology);
            Environment.SetEnvironmentVariable(DcpCapture.DirectoryOverrideVariable, originalOverride);
            DeleteScratchQuietly(scratch);
            CleanUpContainersOfFailedStart(runToken);
        }
    }

    // ── DCP process helpers ────────────────────────────────────────────────────

    /// <summary>One DCP process. The id alone is not an identity, because the system reuses ids.</summary>
    private sealed record DcpProcess(int Pid, DateTime StartedUtc, string Name)
    {
        public override string ToString() =>
            string.Create(CultureInfo.InvariantCulture, $"{Name} (id {Pid}, started {StartedUtc:O})");
    }

    /// <summary>
    /// Waits until none of <paramref name="started"/> is alive, or fails naming the survivors once a
    /// read made at or after <see cref="DcpExitBound"/> still finds one.
    /// </summary>
    /// <param name="started">The processes the topology started.</param>
    /// <param name="sinceTeardown">Running since the teardown returned to the test.</param>
    private async Task AssertDcpProcessesExitWithinBoundAsync(
        IReadOnlyCollection<DcpProcess> started, Stopwatch sinceTeardown)
    {
        _output.WriteLine($"DCP processes started by the topology: {string.Join(", ", started)}");

        while (true)
        {
            // Taken before the read, so that a failure is only ever decided by a read made at or
            // after the limit.
            var readAt = sinceTeardown.Elapsed;
            var survivors = ReadDcpProcesses();
            survivors.IntersectWith(started);

            if (survivors.Count == 0)
            {
                _output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"The last one was seen to have exited {sinceTeardown.Elapsed.TotalMilliseconds:F0} ms after teardown returned."));
                return;
            }

            if (readAt >= DcpExitBound)
            {
                Assert.Fail(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{survivors.Count} DCP process(es) were still alive {readAt.TotalSeconds:F1} s after teardown returned (limit {DcpExitBound.TotalSeconds:F0} s): {string.Join(", ", survivors)}"));
            }

            await Task.Delay(DcpPollInterval);
        }
    }

    /// <summary>Reads every <c>dcp</c> and <c>dcpctrl</c> process on the machine.</summary>
    /// <remarks>
    /// A process that exits between the listing and the read raises
    /// <see cref="InvalidOperationException"/> and counts as gone. A
    /// <see cref="System.ComponentModel.Win32Exception"/> does not say that, so the whole read is
    /// repeated and the last attempt's error propagates: a failed read must never look like an exit.
    /// </remarks>
    private static HashSet<DcpProcess> ReadDcpProcesses()
    {
        for (var attempt = 1; ; attempt++)
        {
            var processes = Array.Empty<Process>();
            try
            {
                processes = Process.GetProcesses();
                var found = new HashSet<DcpProcess>();
                foreach (var process in processes)
                {
                    try
                    {
                        if (process.ProcessName is "dcp" or "dcpctrl")
                        {
                            found.Add(new DcpProcess(
                                process.Id, process.StartTime.ToUniversalTime(), process.ProcessName));
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // Exited since the listing.
                    }
                }

                return found;
            }
            catch (System.ComponentModel.Win32Exception) when (attempt < DcpReadAttempts)
            {
                // Read the whole list again.
            }
            finally
            {
                foreach (var process in processes)
                {
                    process.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Records every DCP process that appears after <see cref="Start"/>, by reading the process list
    /// in the background until <see cref="StopAsync"/>.
    /// </summary>
    /// <remarks>
    /// A process that lives for less than one interval can be missed. It has then already exited, so
    /// it cannot break the limit.
    /// </remarks>
    private sealed class DcpProcessSampler : IAsyncDisposable
    {
        private readonly HashSet<DcpProcess> _before = ReadDcpProcesses();
        private readonly HashSet<DcpProcess> _started = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        private DcpProcessSampler() => _loop = Task.Run(SampleUntilStoppedAsync);

        /// <summary>Takes the snapshot of processes that are never counted, then starts sampling.</summary>
        internal static DcpProcessSampler Start() => new();

        /// <summary>How many processes have been counted so far.</summary>
        internal int StartedCount
        {
            get
            {
                lock (_started)
                {
                    return _started.Count;
                }
            }
        }

        /// <summary>Reads the list now, counts what is new, and returns the counted processes alive in it.</summary>
        internal HashSet<DcpProcess> ReadStartedAndAlive()
        {
            var alive = ReadDcpProcesses();
            alive.ExceptWith(_before);
            lock (_started)
            {
                _started.UnionWith(alive);
            }

            return alive;
        }

        /// <summary>
        /// Stops the background reads, takes one more, and returns every process counted. Rethrows
        /// an error of the background reads.
        /// </summary>
        internal async Task<IReadOnlyCollection<DcpProcess>> StopAsync()
        {
            await _stop.CancelAsync();
            await _loop;
            ReadStartedAndAlive();
            lock (_started)
            {
                return _started.ToArray();
            }
        }

        /// <summary>
        /// Ends the background reads on a path that did not reach <see cref="StopAsync"/>. Such a
        /// path is already failing, so an error of the reads must not replace that failure.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _stop.Dispose();
        }

        private async Task SampleUntilStoppedAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                ReadStartedAndAlive();
                await Task.Delay(DcpPollInterval, _stop.Token)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    /// <summary>Disposes a topology that a failing test left running, without replacing its failure.</summary>
    private async Task DisposeQuietlyAsync(IAsyncDisposable? topology)
    {
        if (topology is null)
        {
            return;
        }

        try
        {
            await topology.DisposeAsync();
        }
        catch (Exception ex)
        {
            _output.WriteLine($"Clean-up: disposing the topology failed with {ex.GetType().Name}.");
        }
    }

    /// <summary>Deletes the redirected capture directory. A leftover must not decide the test.</summary>
    private static void DeleteScratchQuietly(string scratch)
    {
        try
        {
            if (Directory.Exists(scratch))
            {
                Directory.Delete(scratch, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover in the temporary directory is harmless.
        }
    }

    /// <summary>
    /// Removes what a failed start left in Docker. There is no topology object to ask, so the creator
    /// id is looked up by the run token. When no such container remains there is no label to use.
    /// </summary>
    private void CleanUpContainersOfFailedStart(string runToken)
    {
        string? creatorPid;
        try
        {
            creatorPid = TryDiscoverCreatorPidForProbe(runToken);
        }
        catch (Exception ex)
        {
            // Runs from a finally: a docker error here must not replace the test's own result.
            _output.WriteLine($"Clean-up: looking up the probe container failed with {ex.GetType().Name}.");
            return;
        }

        if (creatorPid is not null)
        {
            ForceCleanupForThisRun($"label={CreatorProcessIdLabel}={creatorPid}");
        }
    }

    // ── Helpers (self-contained to this test file) ─────────────────────────────

    /// <summary>
    /// Looks for a DCP-managed container whose <see cref="DcpNameLabel"/> begins with
    /// <paramref name="runToken"/> and, if found, returns its <see cref="CreatorProcessIdLabel"/>
    /// value (the run's DCP apiserver PID). Returns <see langword="null"/> if not yet present.
    /// </summary>
    private static string? TryDiscoverCreatorPidForProbe(string runToken)
    {
        // Enumerate only DCP-labelled containers (label-key-only filter); ollapoc-* never match.
        var candidates = RunDocker(
            "ps", "-a",
            "--filter", $"label={DcpNameLabel}",
            "--format", "{{.ID}}");

        foreach (var id in candidates)
        {
            var name = TryReadLabel(id, DcpNameLabel);
            if (name is null || !name.StartsWith(runToken, StringComparison.Ordinal))
            {
                continue;
            }

            var pid = TryReadLabel(id, CreatorProcessIdLabel);
            if (!string.IsNullOrWhiteSpace(pid))
            {
                return pid;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads one label off one container, treating a container that has vanished as "not ours"
    /// rather than as a failure.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Why one named exception rather than a best-effort runner.</strong> The candidate
    /// list comes from a <c>docker ps</c> that enumerates EVERY DCP-labelled container on the host,
    /// including other runs'. Any of those can be removed between the enumerate and the inspect, and
    /// <c>docker inspect</c> then exits non-zero with <c>No such object</c>. Under the strict
    /// policy that throw escapes <see cref="TryDiscoverCreatorPidForProbe"/> into the test's outer
    /// <c>try</c> with <c>creatorPid</c> still null — so the <c>finally</c>'s guard is false,
    /// <see cref="ForceCleanupForThisRun"/> never runs, and THIS run's probe container and its
    /// <c>aspire-session-network-*</c> are left to <c>DisposeAsync</c> alone, which is the code
    /// under test and therefore the thing that may be broken. Leaking residue when the code under
    /// test is suspect is the wrong failure mode; the standing rule is that a run sweeps up after
    /// itself.
    /// </para>
    /// <para>
    /// The catch is deliberately narrow in three ways, because a wider one would put the hazard
    /// back: ONE exception type, ONE message token, and it sits in this caller rather than in the
    /// runner, so it cannot reach the assertion queries or the settle poll. Everything else — a
    /// daemon that is down, a timeout, any other non-zero exit — still throws, and still names the
    /// exit code and stderr. Matching on message text is a known-brittle mechanism: the docker CLI
    /// is free to reword it, and if it does this degrades to the pre-fix behaviour of failing loud
    /// with the real reason, which is the safe direction.
    /// </para>
    /// </remarks>
    private static string? TryReadLabel(string containerId, string labelKey)
    {
        try
        {
            return RunDockerSingle("inspect", "--format", $"{{{{index .Config.Labels \"{labelKey}\"}}}}", containerId);
        }
        catch (InvalidOperationException ex)
            when (ex.Message.Contains(VanishedContainerMarker, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
    }

    /// <summary>
    /// Force-removes every container and network carrying the supplied label selector. Strictly
    /// scoped — it only ever names resources DCP stamped with this run's creatorProcessId.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>This is the ONE member allowed to run docker under
    /// <see cref="CliFailurePolicy.Tolerate"/>, and the reason is the consequence of being wrong,
    /// not convenience.</strong> Everywhere else in this class a docker call that fails and reports
    /// an empty list is read as "no residue survives" — a false PASS on the very leak the class
    /// exists to catch. Here the polarity inverts: this member runs from the test's
    /// <c>finally</c>, so a throw out of it REPLACES the real verdict with a teardown failure,
    /// which is the misattribution issue #378 is about, and it would do so over failures that are
    /// not defects at all. <c>docker rm -f</c> legitimately exits non-zero when the container is
    /// already gone — a race this method is guaranteed to run into, because DCP's own teardown is
    /// removing the same resources concurrently.
    /// </para>
    /// <para>
    /// Nothing here is asserted on, which is what makes tolerating safe: the return of every call
    /// below either drives a removal or is discarded. The outer <c>catch</c> remains as the
    /// backstop for anything the policy does not cover (an <c>_output</c> write after the test
    /// completes, say).
    /// </para>
    /// </remarks>
    private void ForceCleanupForThisRun(string labelSelector)
    {
        try
        {
            var leftoverContainers = RunDockerBestEffort("ps", "-a", "--filter", labelSelector, "--format", "{{.Names}}");
            foreach (var name in leftoverContainers)
            {
                _output.WriteLine($"Self-cleanup: docker rm -f {name}");
                RunDockerBestEffort("rm", "-f", name);
            }

            var leftoverNetworks = RunDockerBestEffort("network", "ls", "--filter", labelSelector, "--format", "{{.Name}}");
            foreach (var name in leftoverNetworks)
            {
                _output.WriteLine($"Self-cleanup: docker network rm {name}");
                RunDockerBestEffort("network", "rm", name);
            }
        }
        catch
        {
            // Cleanup is best-effort; never let it mask the real test outcome.
        }
    }

    /// <summary>
    /// How a child that RAN but did not succeed is reported back to the caller.
    /// </summary>
    /// <remarks>
    /// <para>
    /// There is no correct blanket answer, because the two ways of being wrong have opposite
    /// costs. Every caller of this helper asks docker WHICH containers and networks survive
    /// teardown, and an empty list is the answer meaning "none". So a failure reported as an empty
    /// list is a false PASS on the one defect this class exists to catch — a broken or slow docker
    /// daemon silently turns the leak assertion green. That is why <see cref="Fail"/> is the
    /// default and the one a caller gets by reaching for the obviously-named
    /// <c>RunDocker</c>.
    /// </para>
    /// <para>
    /// <see cref="Tolerate"/> exists for the self-cleanup safety net alone (see
    /// <see cref="ForceCleanupForThisRun"/>), where the polarity inverts: that code runs from a
    /// <c>finally</c>, so a throw REPLACES the real verdict with a teardown failure — issue #378's
    /// misattribution — over failures that are not defects (<c>docker rm -f</c> racing DCP's own
    /// teardown for a container that has already gone).
    /// </para>
    /// <para>
    /// <strong>Two mechanisms keep it out of reach, and they cover different ground.</strong> This
    /// type is <c>private</c>, so nothing outside <see cref="TopologyTeardownLeakTests"/> can NAME
    /// <see cref="Tolerate"/> at all — the whole cross-file surface is the two
    /// <c>RunCli…</c> seams below, neither of which takes a policy, so tolerance costs an author
    /// the word <c>BestEffort</c> and the compiler enforces it. Inside this class the compiler has
    /// nothing to say, so <c>DockerCliFailurePolicyTests</c> takes over: it pins that every
    /// reference to <see cref="Tolerate"/> sits in a member whose name ends <c>BestEffort</c>, and
    /// that no member of this class other than <see cref="ForceCleanupForThisRun"/> invokes one.
    /// The first version of that gate policed only the second spelling, which left
    /// <c>RunCli(…, Tolerate, …)</c> — then <c>internal</c> — reachable from any file in the
    /// assembly while the gate stayed green; the visibility change is what closed that, and the
    /// census is what keeps the remaining, in-class half honest.
    /// </para>
    /// </remarks>
    private enum CliFailurePolicy
    {
        /// <summary>Throw, naming the command, the exit code and stderr. The default.</summary>
        Fail = 0,

        /// <summary>
        /// Return an empty list.
        /// </summary>
        /// <remarks>
        /// Empty, NOT the failing child's stdout — a partially-successful enumerate is discarded
        /// rather than half-trusted. That is deliberate ("do not act on the output of a command
        /// that failed") and it is a real, if tiny, behaviour change from the pre-fix helper, which
        /// returned whatever a non-zero-exiting <c>docker ps</c> had printed: the one caller,
        /// <see cref="ForceCleanupForThisRun"/>, would now leave those containers unremoved.
        /// <c>docker ps</c> is all-or-nothing in practice, so the exposure is a partial write to a
        /// pipe before a failure — but it is a cost, not an absence of one. Legitimate only where
        /// nothing is asserted on the result.
        /// </remarks>
        Tolerate = 1,
    }

    /// <summary>
    /// Runs the <c>docker</c> CLI with the supplied arguments and returns the non-empty trimmed
    /// stdout lines. Any failure — a failure to start, a non-zero exit, or the bounded wait
    /// expiring — throws.
    /// </summary>
    private static List<string> RunDocker(params string[] args) =>
        RunCliStrict(DockerExecutable, args);

    /// <summary>
    /// As <see cref="RunDocker(string[])"/>, but a child that fails yields an empty list instead
    /// of throwing. Legitimate ONLY in <see cref="ForceCleanupForThisRun(string)"/> — see the
    /// remarks on <see cref="CliFailurePolicy"/> for why, and why nothing else may use it.
    /// </summary>
    private static List<string> RunDockerBestEffort(params string[] args) =>
        RunCliBestEffort(DockerExecutable, args);

    /// <summary>
    /// The strict runner over an arbitrary executable — the whole of this helper's behaviour except
    /// the hard-coded <see cref="DockerExecutable"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>This pair, not <c>RunCli</c>, is the assembly-visible surface.</strong> The
    /// executable is a parameter so <c>DockerCliFailurePolicyTests</c> can drive the real code path
    /// with a child whose exit code and stderr it chooses, in the blocking non-Docker lane and on
    /// every platform — a test that could only run where a docker daemon does would leave this
    /// helper's whole point, that it never reports a failure as "nothing survives", pinned by
    /// nothing. The POLICY is deliberately not a parameter here: exposing it was what let a caller
    /// in any file select tolerance without typing <c>BestEffort</c>.
    /// </para>
    /// </remarks>
    internal static List<string> RunCliStrict(string fileName, params string[] args) =>
        RunCli(fileName, CliFailurePolicy.Fail, args);

    /// <summary>
    /// The tolerant runner over an arbitrary executable. See <see cref="RunCliStrict"/> for why the
    /// executable is a parameter, and <see cref="CliFailurePolicy"/> for what tolerance costs.
    /// </summary>
    /// <remarks>
    /// Named for the choice it makes, like <see cref="RunDockerBestEffort(string[])"/>, so the
    /// single <c>BestEffort</c> suffix rule covers both and the census has one predicate rather
    /// than a list of blessed members.
    /// </remarks>
    internal static List<string> RunCliBestEffort(string fileName, params string[] args) =>
        RunCli(fileName, CliFailurePolicy.Tolerate, args);

    /// <summary>
    /// Runs <paramref name="fileName"/> with the supplied arguments via <see cref="Process"/> using
    /// an argument list (NEVER a concatenated shell command line), captures both pipes, and returns
    /// the non-empty trimmed stdout lines of a child that exited 0.
    /// </summary>
    /// <param name="fileName">The executable. Every production call passes
    /// <see cref="DockerExecutable"/>.</param>
    /// <param name="policy">See <see cref="CliFailurePolicy"/>. Not defaulted, and not reachable
    /// from outside this class: the four entry points above are how a caller chooses, and they are
    /// named for the choice.</param>
    /// <param name="args">Arguments, passed as a list rather than a command line.</param>
    /// <returns>
    /// Under <see cref="CliFailurePolicy.Tolerate"/>, an empty list for every failure. Under
    /// <see cref="CliFailurePolicy.Fail"/> an empty list means one thing only — the child exited 0
    /// and printed nothing — because every other outcome throws.
    /// </returns>
    /// <remarks>
    /// <para>
    /// <strong>An empty list is never a failure signal under <see cref="CliFailurePolicy.Fail"/>,
    /// and that is the whole point.</strong> The callers ask which containers and networks survive
    /// teardown; "none" is what an empty list means to them. Converting "docker could not be run",
    /// "docker exited 1" or "docker never came back" into that answer would turn a broken
    /// environment into a silently passing leak assertion — the exact vacuous green this class
    /// exists to detect. So all three propagate: a failure to START the child as whatever
    /// <see cref="Process.Start(ProcessStartInfo)"/> raises (a
    /// <see cref="System.ComponentModel.Win32Exception"/> when the executable is absent from PATH),
    /// and the other two as an <see cref="InvalidOperationException"/> naming the command, the exit
    /// code and stderr — because "docker ps exited 1: Cannot connect to the Docker daemon" is
    /// diagnosable and "assertion failed" is not.
    /// </para>
    /// <para>
    /// Issue #475 widened the kill here from the timeout path to EVERY path. The bounded
    /// <c>WaitForExit(int)</c> was already guarded; nothing else was. BEFORE it sit the two
    /// <c>ReadToEndAsync()</c> calls that open the drains; AFTER it sit the parameterless
    /// <c>WaitForExit()</c> and the two <c>GetResult()</c> calls that materialise those reads. A
    /// throw from any of them left the child running, because disposing a <see cref="Process"/>
    /// releases a handle and stops nothing.
    /// </para>
    /// <para>
    /// The SHAPE is the house one — <c>using (proc)</c> around a <c>try/finally</c> that only kills,
    /// so the compiler emits the <c>Dispose</c> in a <c>finally</c> enclosing the explicit one. The
    /// kill inside the timeout branch is the SEMANTIC one; the <c>finally</c> is the backstop.
    /// </para>
    /// </remarks>
    private static List<string> RunCli(string fileName, CliFailurePolicy policy, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Exception ex) when (policy == CliFailurePolicy.Tolerate
                                       && ex is System.ComponentModel.Win32Exception
                                           or InvalidOperationException
                                           or PlatformNotSupportedException
                                           or ObjectDisposedException
                                           or System.IO.FileNotFoundException)
        {
            // Tolerant path ONLY. Under Fail this propagates untouched — see the remarks. Here
            // there is nothing to clean up if docker cannot be run at all, and a throw from the
            // test's finally would cost the real verdict. The filter is the set
            // Process.Start(ProcessStartInfo) documents, read off the .NET 8 reference XML rather
            // than assumed, for the same reason ChildProcess.KillTreeQuietly's is.
            return new List<string>();
        }

        if (proc is null)
        {
            return OnCliFailure(policy, fileName, args, exitCode: null, stderr: null, "started no process");
        }

        using (proc)
        {
            try
            {
                // Drain BOTH redirected pipes concurrently, started BEFORE the wait. Reading stdout to
                // completion and only then reading stderr can deadlock: if docker fills the stderr pipe
                // buffer while the parent is still blocked draining stdout, the child blocks on the full
                // stderr pipe and the parent blocks on stdout (the deadlock the Copilot review flagged).
                // Kicking off both reads up front lets either pipe drain freely. The wait is BOUNDED with
                // kill-on-timeout: these are quick `docker ps/inspect/network/rm` calls, so exceeding the
                // budget means something is wrong — we kill the tree rather than hang CI.
                var outTask = proc.StandardOutput.ReadToEndAsync();
                var errTask = proc.StandardError.ReadToEndAsync();

                if (!proc.WaitForExit(DockerTimeoutMs))
                {
                    // Kill HERE rather than leaving it to the finally, so the abandoned-read observation
                    // below runs against a child that is already going down. The finally is the
                    // backstop, not the primary; a second call on an exited process is a no-op.
                    //
                    // ONE DELIBERATE NARROWING, recorded because it is a narrowing: this line replaced a
                    // bare `catch { }` around the kill, so an exception outside the four types
                    // Process.Kill(bool) documents would now propagate rather than be swallowed.
                    // Accepted - the filter is read off the .NET 8 reference XML, and a
                    // swallow-everything copy is exactly the drift the shared helper exists to prevent.
                    ChildProcess.KillTreeQuietly(proc);

                    // Observe the abandoned reads.
                    //
                    // MEASURED: these two reads take NO cancellation token, so killing the child
                    // simply drives them to EOF - both tasks end RanToCompletion, not Faulted. There is
                    // no unobserved fault here to suppress. Kept for the same reason as its sibling in
                    // SutEnvConfigDockerTests.InitializeAsync (whose reads DO take a token, and end
                    // Canceled - also not Faulted): it costs nothing, and it is the guard that would
                    // matter if either read ever did fault.
                    _ = Task.WhenAll(outTask, errTask).ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);

                    // Reporting comes AFTER the kill and after that observation, deliberately: the
                    // ordering above was settled over four review rounds and is unchanged. The only
                    // thing that moved is the verdict this branch returns — killing was always
                    // right, reporting an empty list was the hazard, because a wedged docker then
                    // reads as "no residue survives".
                    return OnCliFailure(
                        policy, fileName, args, exitCode: null, stderr: null,
                        $"did not exit within {DockerTimeoutMs} ms (its process tree was killed)");
                }

                // The bounded wait returned true (process exited). The read tasks below are the real
                // synchronisation point — GetResult() blocks until each fully-drained stream is materialised;
                // the parameterless WaitForExit() additionally flushes any remaining async output handlers.
                proc.WaitForExit();
                var stdout = outTask.GetAwaiter().GetResult();
                var stderr = errTask.GetAwaiter().GetResult();

                if (proc.ExitCode != 0)
                {
                    return OnCliFailure(policy, fileName, args, proc.ExitCode, stderr, "exited non-zero");
                }

                return stdout
                    .Split(s_lineSeparators, StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line.Trim())
                    .Where(line => line.Length > 0)
                    .ToList();
            }
            finally
            {
                ChildProcess.KillTreeQuietly(proc);
            }
        }
    }

    /// <summary>
    /// Applies <paramref name="policy"/> to a child that ran and did not succeed: an empty list
    /// under <see cref="CliFailurePolicy.Tolerate"/>, otherwise a throw carrying enough to
    /// diagnose it.
    /// </summary>
    /// <returns>An empty list, under <see cref="CliFailurePolicy.Tolerate"/> only.</returns>
    /// <exception cref="InvalidOperationException">Under <see cref="CliFailurePolicy.Fail"/>.</exception>
    private static List<string> OnCliFailure(
        CliFailurePolicy policy, string fileName, string[] args, int? exitCode, string? stderr, string what)
    {
        if (policy == CliFailurePolicy.Tolerate)
        {
            return new List<string>();
        }

        throw new InvalidOperationException(DescribeCliFailure(fileName, args, exitCode, stderr, what));
    }

    /// <summary>
    /// The failure text: the command as it was run, what went wrong, the exit code, and stderr.
    /// </summary>
    /// <remarks>
    /// Separated from <see cref="OnCliFailure"/> so it can be asserted on directly. A leak test that
    /// dies saying <c>docker ps exited non-zero (exit code 1): Cannot connect to the Docker daemon</c>
    /// is diagnosable; one that dies saying "assertion failed" is not, and the difference is the
    /// whole reason this path throws rather than returning empty.
    /// </remarks>
    internal static string DescribeCliFailure(
        string fileName, string[] args, int? exitCode, string? stderr, string what)
    {
        var command = string.Join(" ", new[] { fileName }.Concat(args));
        var code = exitCode is null ? "no exit code" : $"exit code {exitCode.Value}";

        var trimmed = stderr?.Trim();
        var detail = string.IsNullOrEmpty(trimmed)
            ? "(no stderr)"
            : trimmed.Length <= StderrBudget ? trimmed : TruncateWithoutSplittingASurrogatePair(trimmed);

        return $"`{command}` {what} ({code}): {detail}"
            + " — reported rather than swallowed because this helper's callers ask which containers"
            + " and networks survive teardown, and an empty list is the answer meaning 'none'."
            + " Returning empty for a failed docker call would turn a broken environment into a"
            + " silently passing leak assertion.";
    }

    /// <summary>
    /// Cuts <paramref name="text"/> to <see cref="StderrBudget"/> without leaving an unpaired
    /// surrogate at the seam.
    /// </summary>
    /// <remarks>
    /// A fixed index can land between the halves of a surrogate pair, and this string is UNTRUSTED
    /// — it is whatever the child wrote to stderr. The message it lands in is written into TRX,
    /// which is XML, and a lone surrogate is the recorded XML-safety defect class in this
    /// repository (it throws at <c>Encoding.GetString</c> rather than degrading). Probability here
    /// is negligible; the fix is backing off one character, so there is no reason to carry the
    /// exposure.
    /// </remarks>
    private static string TruncateWithoutSplittingASurrogatePair(string text)
    {
        var cut = StderrBudget;
        if (char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return text[..cut] + " …(stderr truncated)";
    }

    /// <summary>
    /// Convenience for docker commands expected to emit a single value: returns the first
    /// non-empty trimmed stdout line, or <see langword="null"/> if there is none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Strict, because it inherits <see cref="RunDocker(string[])"/>. There is deliberately no
    /// best-effort sibling.
    /// </para>
    /// <para>
    /// <strong>The "loud beats silent" argument does NOT reach here, and an earlier draft of this
    /// comment wrongly claimed it did.</strong> Everywhere else in this class a false empty is a
    /// false PASS, and that asymmetry is the whole justification for strictness. At this call site
    /// there is no such asymmetry: the only caller is the probe-discovery poll, a null return there
    /// means "not ours" and the loop simply moves on, and the worst outcome of enough nulls is the
    /// LOUD 60 s PRECONDITION failure. Both options are loud, so loudness does not discriminate
    /// between them, and asserting that one is the commoner cause without measuring it would be
    /// guesswork dressed as a reason.
    /// </para>
    /// <para>
    /// It is strict for two other reasons. First, consistency: one runner with one default, so a
    /// future caller does not have to work out which spelling this site earned. Second — and this
    /// is the one with teeth — the consequence of the vanished-container race is not a noisy
    /// message but SKIPPED CLEANUP, because the throw escapes with <c>creatorPid</c> still null and
    /// the <c>finally</c>'s guard never fires. That is handled where it arises, by
    /// <see cref="TryReadLabel"/>'s one named exception, rather than by loosening this runner.
    /// </para>
    /// </remarks>
    private static string? RunDockerSingle(params string[] args)
    {
        var lines = RunDocker(args);
        return lines.Count > 0 ? lines[0] : null;
    }
}
