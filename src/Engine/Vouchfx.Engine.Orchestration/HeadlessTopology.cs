using System.Reflection;
using System.Runtime.InteropServices;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Vouchfx.Engine.Orchestration;

/// <summary>
/// Constructs and manages a headless, programmatic Aspire <see cref="DistributedApplication"/>
/// for use inside the vouchfx engine (i.e. without the <c>aspire run</c> CLI or the Aspire Dashboard).
/// </summary>
/// <remarks>
/// <para>
/// The wrapper enforces the hard invariants from §4 of the engineering blueprint:
/// <list type="bullet">
///   <item>The application is built with <c>DisableDashboard = true</c>; the dashboard requires
///   environment variables that are only injected by <c>aspire run</c>.</item>
///   <item>When the caller awaits the health gates (<see cref="SuiteTopology"/>,
///   <see cref="StubTopology"/>), <c>Microsoft.Extensions.Diagnostics.HealthChecks</c> log
///   entries are suppressed entirely until start-up completes, because a failed attempt then
///   only means that a dependency is still booting. Afterwards, and from the beginning in a
///   direct <see cref="StartAsync"/>, <see cref="LogLevel.Warning"/> and above pass.</item>
///   <item>Resources are added via <c>AddContainer(name, image)</c> /
///   <c>AddProject(name, csprojPath)</c> string overloads only.
///   The generic <c>AddProject&lt;T&gt;()</c> variant is forbidden (compile-time coupling that
///   breaks the YAML-first premise).</item>
/// </list>
/// </para>
/// <para>
/// R-1 finding (S01-A-01): a plain <c>Aspire.Hosting</c> library reference is insufficient.
/// The DCP binary path (<c>dcpclipath</c> assembly metadata) must be resolvable at host-start
/// time. The recommended approach is to set <see cref="DistributedApplicationOptions.AssemblyName"/>
/// to the name of an assembly that carries the DCP metadata attributes — typically the calling
/// test-or-AppHost assembly that references <c>Aspire.Hosting.AppHost</c> directly with
/// <c>&lt;IsAspireHost&gt;true&lt;/IsAspireHost&gt;</c> and the <c>Aspire.AppHost.Sdk</c>.
/// </para>
/// <para>
/// Installed CLI distributions select the version-matched native bundle beside the
/// resolved host assembly. This takes precedence over machine-specific build metadata
/// and a warmed NuGet cache. Source/custom AppHosts retain metadata/cache resolution.
/// An explicit <c>ASPIRE_DCP_PATH</c> remains authoritative. Resolution and Unix execute
/// permission repair occur only here, when inline Aspire orchestration starts.
/// See <see cref="DcpPathResolver"/> for the pure decision policy.
/// </para>
/// <para>
/// This type is intentionally minimal for S01-A-01. The full Postgres / Kafka / service topology
/// is wired in subsequent tasks (S01-A-02 onwards). Extend by supplying a
/// <c>configureResources</c> callback to <see cref="StartAsync"/>.
/// </para>
/// </remarks>
public sealed class HeadlessTopology : IAsyncDisposable
{
    private readonly DistributedApplication _app;
    private readonly DcpFlightRecorder? _recorder;
    private readonly StartupReadinessReporter _readiness;

    // #438: the ledger of host-filesystem directories a configureResources callback creates as
    // bind-mount sources for a container this instance started (today: EnvironmentMapper's
    // azureservicebus Config.json directory) — generic here deliberately, so HeadlessTopology
    // stays unaware of what a directory holds or which dependency type created it. Closed in
    // DisposeAsync, AFTER StopAsync returns, so deletion never races a container that still holds
    // the mount, and so a start hook that still fires after that close refuses rather than
    // creating a directory nothing will ever remove (TempDirectoryLedger's own remarks explain
    // the race this closes). The constructor takes it from the app's own services, where
    // EnvironmentMapper's Configure registers it, so it is attached whoever called StartAsync and
    // no public input ever names a directory to delete. Defaults to a fresh, open, empty ledger
    // rather than null, so a topology that tracks nothing (every non-azureservicebus topology)
    // still has something harmless for DisposeAsync to close.
    private TempDirectoryLedger _tempDirectoriesToClean = new();

    private TempDirectoryLedger? _aspireStoreDirectories;

    private bool _disposed;

    private HeadlessTopology(
        DistributedApplication app, DcpFlightRecorder? recorder, StartupReadinessReporter readiness)
    {
        _app = app;
        _recorder = recorder;
        _readiness = readiness;
        _readiness.BindLogger(app.Services.GetRequiredService<ILoggerFactory>());

        // #438: a mapped topology registers its temp-directory ledger in the builder's services
        // (EnvironmentMapper's Configure), so the topology that owns the app attaches it here,
        // whoever called StartAsync. Absent for any other configureResources callback.
        if (app.Services.GetService<TempDirectoryLedger>() is { } ledger)
        {
            _tempDirectoriesToClean = ledger;
        }
    }

    /// <summary>The name prefix of every temp directory the engine creates for itself (#438).</summary>
    internal const string EngineTempDirectoryPrefix = "vouchfx-";

    /// <summary>
    /// Whether <paramref name="path"/> is a directory the engine could have created for itself: a
    /// direct child of the system temp directory whose name starts with
    /// <see cref="EngineTempDirectoryPrefix"/>. <see cref="DisposeAsync"/> deletes nothing else,
    /// whatever its temp-directory ledger holds (#438).
    /// </summary>
    internal static bool IsEngineOwnedTempDirectory(string path)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));

            return string.Equals(Path.GetDirectoryName(full), tempRoot, comparison)
                && Path.GetFileName(full).StartsWith(EngineTempDirectoryPrefix, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A path that cannot even be normalised is certainly not one the engine created.
            return false;
        }
    }

    /// <summary>
    /// Closes <paramref name="ledger"/> and removes every directory its closing snapshot names
    /// that <see cref="IsEngineOwnedTempDirectory"/> accepts, best-effort and one directory at a
    /// time (#438).
    /// </summary>
    /// <param name="ledger">
    /// The ledger a start hook stages into — today, EnvironmentMapper's
    /// <c>MappedTopology.AsbTempDirectoriesCreated</c>. <see cref="TempDirectoryLedger.Close"/>
    /// takes the snapshot and permanently refuses every later
    /// <see cref="TempDirectoryLedger.Stage"/> call, both under the ledger's own lock.
    /// </param>
    /// <remarks>
    /// <para>
    /// Two callers, one for each way a run can end once a start hook may have run.
    /// <see cref="DisposeAsync"/> calls it after <c>StopAsync</c> has returned, so deletion never
    /// races a container that still holds the mount. <see cref="StartAsync"/>'s own failure
    /// catch calls it when the start throws, after disposing the app: no topology will ever own
    /// the ledger then, so without this call a directory the hook created before the failure
    /// would outlive the run. Both take the ledger from the app's services, where
    /// <c>EnvironmentMapper</c>'s Configure registers it, so a caller that starts a mapped
    /// topology through <see cref="StartAsync"/> directly gets both.
    /// </para>
    /// <para>
    /// <b>The true guarantee, not the one this comment used to claim.</b> This used to snapshot a
    /// plain list under a lock a start hook also took, and claimed that lock made "no hook is
    /// still running once this returns" "a guarantee rather than an assumption about Aspire's
    /// event ordering". That overclaimed: the lock made the snapshot itself atomic, but nothing
    /// stopped a hook from running, and creating a directory, AFTER the snapshot had already been
    /// taken and deleted from — per Aspire 13.4.2's own source, a cancelled <c>StartAsync</c> can
    /// return while DCP is still creating containers in the background, and that background work
    /// can still fire the hook. The guarantee this call actually has is narrower and is now true:
    /// closing and snapshotting <paramref name="ledger"/> happen under the SAME lock
    /// <see cref="TempDirectoryLedger.Stage"/> holds for its own create-record-populate sequence
    /// (see that type's remarks), so every <c>Stage</c> call either finishes completely before
    /// this close (its directory IS in the snapshot below) or starts completely after it (it
    /// throws <see cref="InvalidOperationException"/> and creates nothing) — never a directory
    /// that exists on disk but appears in no snapshot this method ever took.
    /// </para>
    /// <para>
    /// Only the IO-family exceptions a still-held mount realistically produces are swallowed:
    /// the directory already gone, or still locked because a bounded <c>StopAsync</c> was cut
    /// short. Every entry the engine stages comes from a controlled
    /// <c>Path.Combine(Path.GetTempPath(), "vouchfx-asb-&lt;guid&gt;")</c> construction, so no
    /// other exception type is expected from <c>Directory.Delete</c> on it, and an entry that is
    /// not engine-owned is never deleted at all.
    /// </para>
    /// </remarks>
    internal static void DeleteEngineOwnedTempDirectories(TempDirectoryLedger ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);

        // Close() takes the snapshot and permanently refuses every later Stage() call, both
        // under the ledger's own lock — see the remarks above and TempDirectoryLedger's own
        // header for why that is what makes "no hook creates something after this snapshot" a
        // guarantee rather than an assumption about Aspire's event ordering.
        var snapshot = ledger.Close();

        foreach (var dir in snapshot)
        {
            // Defence in depth: the ledger is engine-internal and today holds only
            // EnvironmentMapper's vouchfx-asb-<guid> directories, but a recursive delete is not
            // something a future entry should be able to aim anywhere else.
            if (!IsEngineOwnedTempDirectory(dir))
            {
                continue;
            }

            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // Still mounted, or already removed (DirectoryNotFoundException derives from
                // IOException) — either way, not this teardown's fault to report.
            }
            catch (UnauthorizedAccessException)
            {
                // A still-running container (StopAsync timed out) can hold the mount in a way
                // that denies the delete rather than raising IOException.
            }
        }
    }

    /// <summary>
    /// Test seam (#438): wraps an already-<c>Build()</c>-built but never-<c>StartAsync()</c>-ed
    /// <see cref="DistributedApplication"/> in a <see cref="HeadlessTopology"/>, bypassing
    /// <see cref="StartAsync"/>'s DCP path resolution, logging setup and — critically —
    /// <c>StartAsync</c> itself. Lets <c>DisposeAsync</c>'s <c>tempDirectoriesToClean</c> cleanup
    /// loop be pinned in isolation, without Docker, DCP, or a real container: an un-started host's
    /// own <c>StopAsync</c>/<c>DisposeAsync</c> are reached exactly as a started one's are (both
    /// calls are unconditionally guarded already), so the only thing this seam changes is skipping
    /// the DCP orchestration <see cref="StartAsync"/> would otherwise require.
    /// </summary>
    /// <remarks>
    /// <c>internal</c>, not <c>private</c> — same reasoning as <see cref="ApplyDcpPathSelfHeal"/>:
    /// the Orchestration test project sees it via this project's assembly-level
    /// <c>InternalsVisibleTo</c>. No production caller exists; <see cref="StartAsync"/> is
    /// otherwise unchanged.
    /// </remarks>
    internal static HeadlessTopology ForTestingDisposal(
        DistributedApplication app,
        TempDirectoryLedger? tempDirectoriesToClean = null,
        TempDirectoryLedger? aspireStoreDirectories = null)
    {
        var topology = new HeadlessTopology(app, recorder: null, new StartupReadinessReporter())
        {
            _aspireStoreDirectories = aspireStoreDirectories,
        };
        if (tempDirectoriesToClean is not null)
        {
            topology._tempDirectoriesToClean = tempDirectoriesToClean;
        }

        return topology;
    }

    /// <summary>
    /// Gets the underlying <see cref="DistributedApplication"/> instance.
    /// Exposed for test assertions; do not cache across topology lifetimes.
    /// </summary>
    public DistributedApplication Application => _app;

    /// <summary>
    /// Builds and returns a <see cref="HeadlessTopology"/> whose Aspire host is already started.
    /// </summary>
    /// <param name="appHostAssemblyName">
    /// The short name of the assembly that carries the <c>dcpclipath</c> / <c>dcpextensionpaths</c>
    /// <see cref="System.Reflection.AssemblyMetadataAttribute"/> attributes embedded by
    /// <c>Aspire.Hosting.AppHost</c> build targets.  When <see langword="null"/>,
    /// <see cref="System.Reflection.Assembly.GetEntryAssembly()"/> is used, which is correct in a
    /// genuine AppHost executable but will typically be the xUnit runner DLL in a test process.
    /// Pass <c>typeof(YourTestClass).Assembly.GetName().Name</c> from the test project that
    /// holds the <c>&lt;IsAspireHost&gt;true&lt;/IsAspireHost&gt;</c> property.
    /// </param>
    /// <param name="configureResources">
    /// Optional callback invoked after the builder is created and logging is configured
    /// but before <see cref="DistributedApplication.StartAsync"/> is called.
    /// Use this to add containers, projects and dependencies.
    /// </param>
    /// <param name="cancellationToken">Propagated to <see cref="DistributedApplication.StartAsync"/>.</param>
    /// <returns>A started <see cref="HeadlessTopology"/> that must be disposed when the test ends.</returns>
    /// <remarks>
    /// Health-check log entries at <see cref="LogLevel.Warning"/> and above pass from the
    /// beginning, so a resource that is still booting may log failed attempts.
    /// <see cref="SuiteTopology"/> and <see cref="StubTopology"/> hide those attempts until their
    /// last health gate has passed. This method returns before any gate has been awaited and its
    /// caller has no public way to report the last one, so it does not hold them back.
    /// </remarks>
    public static Task<HeadlessTopology> StartAsync(
        string? appHostAssemblyName = null,
        Action<IDistributedApplicationBuilder>? configureResources = null,
        CancellationToken cancellationToken = default) =>
        StartCoreAsync(
            appHostAssemblyName, configureResources, holdBackHealthChecks: false, cancellationToken);

    /// <summary>
    /// <see cref="StartAsync"/> for a caller that awaits the health gates itself: health-check log
    /// entries are held back until that caller reports the end of start-up.
    /// </summary>
    /// <param name="appHostAssemblyName">As for <see cref="StartAsync"/>.</param>
    /// <param name="configureResources">As for <see cref="StartAsync"/>.</param>
    /// <param name="cancellationToken">As for <see cref="StartAsync"/>.</param>
    /// <returns>A started <see cref="HeadlessTopology"/> that the caller must dispose.</returns>
    /// <remarks>
    /// The caller must call <see cref="StartupReadinessReporter.MarkStartupCompleted"/> on
    /// <see cref="StartupReadiness"/> after its last gate. Until then no health-check entry is
    /// logged, whatever its level.
    /// </remarks>
    internal static Task<HeadlessTopology> StartForHealthGatedCallerAsync(
        string? appHostAssemblyName = null,
        Action<IDistributedApplicationBuilder>? configureResources = null,
        CancellationToken cancellationToken = default) =>
        StartCoreAsync(
            appHostAssemblyName, configureResources, holdBackHealthChecks: true, cancellationToken);

    /// <summary>The one start both entry points delegate to.</summary>
    private static async Task<HeadlessTopology> StartCoreAsync(
        string? appHostAssemblyName,
        Action<IDistributedApplicationBuilder>? configureResources,
        bool holdBackHealthChecks,
        CancellationToken cancellationToken)
    {
        var options = new DistributedApplicationOptions
        {
            DisableDashboard = true,
            // Prevent Aspire from forwarding the xUnit/test-host process argv (e.g. "--filter",
            // "--list-tests") to the DCP process, which does not understand those arguments.
            Args = Array.Empty<string>(),
            // Provide the name of the assembly carrying the dcpclipath/dcpextensionpaths
            // metadata attributes so Aspire can locate the DCP binary.
            // Null falls back to Assembly.GetEntryAssembly() — correct for a real AppHost executable.
            AssemblyName = appHostAssemblyName,
        };

        ApplyInstalledAppHostDirectory(options);
        var builder = DistributedApplication.CreateBuilder(options);

        // Packaged-tool DCP path self-heal (see the class remarks and DcpPathResolver for
        // the full rationale). Must run before builder.Build() so the DcpPublisher:CliPath
        // override (when applied) is visible to Aspire's own DcpOptions configuration pass.
        ApplyDcpPathSelfHeal(builder, options.AssemblyName);

        // Make DCP's stop synchronous so it deletes containers/networks before the host exits
        // (§4.5 teardown discipline). The default is false: DCP fires a "Stopping" PATCH and
        // returns immediately, so the detached DCP apiserver finishes deletion AFTER the process
        // exits → orphaned containers + the aspire-session-network-* network. Setting this to true
        // mirrors Aspire 13.4.2's own Aspire.Hosting.Testing.DistributedApplicationFactory, which
        // is the only teardown path in the box that does not leak.
        builder.Configuration["DcpPublisher:WaitForResourceCleanup"] = "true";

        // The #420 flight recorder, armed for the duration of THIS start and nothing else. Null
        // only when VOUCHFX_DCP_CAPTURE=0 turned it off, in which case no provider and no filter
        // rule are registered at all. See DcpFlightRecorder for why it is armed by default: the
        // fault it captures clears before anyone can switch a diagnostic on.
        var recorder = DcpFlightRecorder.CreateUnlessDisabled();

        // Hold back HealthChecks entries until start-up completes when the caller will report that
        // it has, and only those below Warning when it will not (§4 hard invariant; the rule lives
        // in StartupReadinessReporter.Register). Suppress Aspire's own BELOW-WARNING lifecycle
        // banners on the Aspire.Hosting.DistributedApplication category as well.
        //
        // Stated as a property, not as a roster, and the roster this comment used to carry is
        // exactly why: it enumerated the category's contents as "only the version banner,
        // starting/started, and Application host directory", and THIS change disproved it — the
        // "Unable to allocate a network port" line #420 turns on is a WARNING on that same
        // category, measured off a live capture. An enumeration nothing checks is a claim of
        // completeness, and this one was already false when it was written.
        //
        // The property the banner filter actually relies on: everything that category emits BELOW
        // Warning is lifecycle chatter with no diagnostic value here, and one item of it is
        // lifecycle chatter — "Application host directory is: <path>" now names the
        // relocated installation for a packaged host; source/custom hosts keep Aspire's
        // defaults. Scenario-relative paths still resolve against the suite's own directory.
        // Warning and above still passes, which is what keeps
        // the port-allocation warning visible.
        // Aspire.Hosting.Dcp.DcpHost is deliberately NOT filtered: its "Starting DCP with
        // arguments" line shows THIS machine's resolved DCP path — primary diagnostic
        // evidence for the DCP-path support flow (docs/kb/dcp-orchestrator-portability.md).
        //
        // BESIDE those two suppressions, and deliberately not instead of them, sits the #420
        // flight recorder. The two do opposite jobs and must not be confused: the filters above
        // decide what a HUMAN sees on the console and are unchanged by anything below, while the
        // recorder is a private, in-memory, bounded sink that no console reads. Its own rules are
        // PROVIDER-SCOPED, so the console keeps exactly today's levels — DcpFlightRecorder.Register
        // holds those three rules and why each one is there.
        var readiness = new StartupReadinessReporter(holdBackHealthChecks);
        builder.Services.AddLogging(lb =>
        {
            readiness.Register(lb);
            lb.AddFilter(
                "Aspire.Hosting.DistributedApplication",
                LogLevel.Warning);

            if (recorder is not null)
            {
                DcpFlightRecorder.Register(lb, recorder);
            }
        });

        DistributedApplication app;
        TempDirectoryLedger? aspireStoreDirectories = null;
        try
        {
            aspireStoreDirectories = ApplyInstalledAspireStorePath(builder);
            configureResources?.Invoke(builder);
            app = builder.Build();
        }
        catch
        {
            // Drop the recorder rather than flush it, and the distinction is not fussiness: DCP
            // is not launched until StartAsync, so a failure here — an authoring fault raised
            // from inside the configure closure, a malformed resource — cannot be the fault this
            // recorder exists to capture, and there is nothing DCP-related in the buffer to
            // write. The exception leaves unchanged and untyped-over, which is what lets
            // SuiteTopology's own TopologyAuthoringException catch still see it.
            recorder?.Dispose();
            if (aspireStoreDirectories is not null)
            {
                DeleteEngineOwnedTempDirectories(aspireStoreDirectories);
            }
            throw;
        }

        try
        {
            // Bind actual registered resources before DCP starts. Native logs may not echo
            // names during initial creation; ownership context belongs in private metadata.
            recorder?.BindApplicationModel(app.Services.GetRequiredService<DistributedApplicationModel>());
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Flush the #420 flight recorder BEFORE anything else on this path. Disposing the
            // application logs further entries and can itself fail, and the exception being
            // carried is the one the classifier will read: the capture must be written and
            // annotated onto THIS instance while it is still the failure in hand.
            //
            // FlushOnFailureAsync never throws and always drops the recorder, so this line cannot
            // change which exception leaves this method, only what evidence travels with it.
            //
            // NOT on a cancellation the CALLER asked for. A run stopped by Ctrl-C or by a
            // caller's token is not a fault worth a capture file, and writing one would spend a
            // retention slot that a real occurrence of #420 may need. A health-gate timeout is
            // also an OperationCanceledException, but its token is the gate's own — hence the
            // test on the caller's token specifically, not on the exception type.
            //
            // KNOWN LIMIT, stated because the sentence above overclaims on its own: the test is
            // on WHATEVER TOKEN THIS METHOD WAS HANDED, which is only the same thing as "the
            // caller asked to stop" when that token carries no deadline of its own. It does not
            // for the production path — SuiteTopology forwards the runner's token untouched, so
            // the only way it trips there is a real user cancellation. It DOES for StubTopology,
            // which hands over a linked token with CancelAfter(startupTimeout): a start that
            // times out there suppresses the capture, and a start timeout is the #420 shape.
            //
            // Left as a documented limit rather than fixed, deliberately. Fixing it for StubTopology
            // means a SECOND CancellationToken parameter on StartForHealthGatedCallerAsync and on
            // this method — one for "deadline", one for "the user asked to stop" — which is CA1068
            // ordering churn for a gap that, among the engine's own callers, reaches only the
            // in-repo stub fixture. A direct caller with a deadline-bearing token has the same gap,
            // and closing it there would change the public StartAsync, which is API surface. If a
            // production caller ever passes a deadline-bearing token here, this becomes a real
            // defect and the parameter is the fix; that is the trigger to watch for.
            if (recorder is not null && !cancellationToken.IsCancellationRequested)
            {
                await DcpCapture
                    .FlushOnFailureAsync(recorder, ex, DateTimeOffset.UtcNow)
                    .ConfigureAwait(false);
            }
            else
            {
                recorder?.Dispose();
            }

            // StartAsync can fail with an Environment error (image-pull failure, DCP crash, partial
            // start).  The DistributedApplication is IAsyncDisposable and already holds resources
            // that must be released; dispose it before re-throwing so containers do not leak.
            // #438: a start hook may already have staged a temp directory into the mapped
            // topology's ledger, and no HeadlessTopology will ever own it, so this failure path
            // closes the ledger itself. Resolved before the dispose, which disposes the service
            // provider; cleaned after it, so deletion follows DCP's own stop, and in a finally,
            // so a dispose that throws cannot skip it.
            var tempDirectoryLedger = app.Services.GetService<TempDirectoryLedger>();
            try
            {
                await app.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (tempDirectoryLedger is not null)
                {
                    DeleteEngineOwnedTempDirectories(tempDirectoryLedger);
                }
                if (aspireStoreDirectories is not null)
                {
                    DeleteEngineOwnedTempDirectories(aspireStoreDirectories);
                }
            }

            throw;
        }

        // StartAsync returned. The recorder is deliberately STILL ARMED and is handed to the
        // returned topology — see the class remarks and DcpFlightRecorder's header for why the
        // window has to outlive this method: the #420 transcript's `fail:` line is a console
        // level token, so Aspire may be catching that throw internally and letting StartAsync
        // return, leaving the fault to surface at a health gate. Dropping here would buffer the
        // golden evidence and then discard it on exactly the fault this exists to capture.
        // SuiteTopology and StubTopology own the far end of the window; a caller that uses
        // HeadlessTopology directly drops it at DisposeAsync.
        return new HeadlessTopology(app, recorder, readiness)
        {
            _aspireStoreDirectories = aspireStoreDirectories,
        };
    }

    /// <summary>
    /// Uses the installed host directory instead of build-machine AppHost metadata.
    /// Source/custom AppHosts without a distribution manifest retain Aspire's defaults.
    /// </summary>
    internal static void ApplyInstalledAppHostDirectory(DistributedApplicationOptions options)
    {
        var directory = InstalledAppHostDirectory(ResolveHostAssembly(options.AssemblyName));
        if (directory is not null) options.ProjectDirectory = directory;
    }

    /// <summary>
    /// Gives installed distributions a writable, isolated store before Aspire resolves
    /// services. Aspire 13.4.2 otherwise prefers the embedded intermediate-output path,
    /// even when ProjectDirectory was relocated. The caller owns every cleanup path.
    /// </summary>
    internal static TempDirectoryLedger? ApplyInstalledAspireStorePath(IDistributedApplicationBuilder builder)
    {
        if (InstalledAppHostDirectory(builder.AppHostAssembly) is null) return null;

        var directories = new TempDirectoryLedger();
        var directory = Path.Combine(Path.GetTempPath(), EngineTempDirectoryPrefix + "aspire-" + Guid.NewGuid().ToString("N"));
        directories.Stage(directory, _ => { });
        builder.Configuration["Aspire:Store:Path"] = directory;
        return directories;
    }

    private static string? InstalledAppHostDirectory(Assembly? hostAssembly)
    {
        if (hostAssembly is null || string.IsNullOrEmpty(hostAssembly.Location)) return null;
        var directory = Path.GetDirectoryName(hostAssembly.Location);
        return directory is not null && File.Exists(Path.Combine(directory, "dcp", "supported-rids.txt"))
            ? directory : null;
    }

    private static Assembly? ResolveHostAssembly(string? appHostAssemblyName)
    {
        try
        {
            return appHostAssemblyName is null
                ? Assembly.GetEntryAssembly()
                : Assembly.Load(new AssemblyName(appHostAssemblyName));
        }
        catch
        {
            // Preserve Aspire's own diagnosis for a missing or unloadable host assembly.
            return null;
        }
    }

    /// <summary>
    /// Applies the packaged-tool DCP path self-heal (see the class remarks and
    /// <see cref="DcpPathResolver"/>). Resolves the same host assembly Aspire itself will
    /// resolve from <paramref name="appHostAssemblyName"/>, reads its <c>DcpCliPath</c>
    /// metadata and location, then selects an installed native bundle or legacy cache
    /// fallback. Overrides <c>DcpPublisher:CliPath</c> or throws a classified
    /// <see cref="OrchestrationException"/> for an unsupported or missing prerequisite.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Any failure to resolve the host assembly itself (bad name, load failure, no entry
    /// assembly) is deliberately swallowed: it preserves today's behaviour and lets
    /// Aspire's own <c>OptionsValidationException</c> surface exactly as it did before
    /// this self-heal existed, rather than risking a NEW failure mode in a path this
    /// method cannot itself diagnose.
    /// </para>
    /// <para>
    /// <c>internal</c> (not <c>private</c>) so the Orchestration test project
    /// (<c>HeadlessTopologySelfHealTests</c>, granted access via the assembly-level
    /// <c>InternalsVisibleTo</c> in this project's .csproj) can pin the GLUE between
    /// <see cref="DcpPathResolver"/>'s pure decision core and this method's real
    /// assembly-metadata / environment-variable reads and its <c>builder.Configuration</c>
    /// write — without starting Docker, DCP, or an Aspire host. No production caller outside
    /// <see cref="StartAsync"/> exists; the signature and behaviour are otherwise unchanged.
    /// </para>
    /// </remarks>
    internal static void ApplyDcpPathSelfHeal(IDistributedApplicationBuilder builder, string? appHostAssemblyName)
    {
        var hostAssembly = ResolveHostAssembly(appHostAssemblyName);

        if (hostAssembly is null)
        {
            return;
        }

        var metadataDcpCliPath = hostAssembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(m => string.Equals(m.Key, "DcpCliPath", StringComparison.OrdinalIgnoreCase))
            ?.Value;

        var aspireHostingVersion = typeof(DistributedApplication).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        static string ResolvePortableRid()
        {
            // Select the process architecture: an x64 tool running under emulation on
            // ARM64 must use its x64 native bundle, including RID-specific archives.
            var arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "x64",
                Architecture.X86 => "x86",
                Architecture.Arm64 => "arm64",
                _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
            };

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return $"win-{arch}";
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return $"osx-{arch}";
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return $"linux-{arch}";
            return RuntimeInformation.RuntimeIdentifier;
        }

        var resolution = DcpPathResolver.Resolve(
            metadataDcpCliPath: metadataDcpCliPath,
            fileExists: File.Exists,
            nugetPackagesEnvironmentVariable: Environment.GetEnvironmentVariable("NUGET_PACKAGES"),
            userProfileDirectory: Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            runtimeIdentifier: ResolvePortableRid(),
            aspireHostingInformationalVersion: aspireHostingVersion,
            // Read BEFORE any of the above are consulted (DcpPathResolver checks it first):
            // ASPIRE_DCP_PATH is the user's own escape hatch, honoured by Aspire itself at
            // priority 2 — this self-heal must never pre-empt it with an Unresolvable throw
            // nor outrank it with a DcpPublisher:CliPath override. See DcpPathResolver's
            // precedence remarks.
            aspireDcpPathEnvironmentVariable: Environment.GetEnvironmentVariable("ASPIRE_DCP_PATH"),
            hostAssemblyDirectory: string.IsNullOrEmpty(hostAssembly.Location)
                ? null : Path.GetDirectoryName(hostAssembly.Location));

        switch (resolution.Kind)
        {
            case DcpPathResolutionKind.Override:
                if (resolution.IsBundled)
                {
                    EnsureBundledDcpExecutableModes(resolution.OverridePath!);
                }
                // ExtensionsPath is auto-derived by Aspire's own ConfigureDefaultDcpOptions
                // from CliPath's directory once this key is set — no need to set it here.
                builder.Configuration["DcpPublisher:CliPath"] = resolution.OverridePath;
                break;

            case DcpPathResolutionKind.Unresolvable:
                // A structurally-known failure (no message-heuristic guesswork needed): the
                // embedded path is dead and no local fallback exists. Kind=Provision — this
                // is neither an image pull, a health gate, nor a discovery failure; it is an
                // infrastructure-provisioning problem with the orchestrator itself. Always an
                // Environment error (§12.1), never a test Fail.
                throw new OrchestrationException(new OrchestrationErrorInfo(
                    Kind: OrchestrationErrorKind.Provision,
                    ResourceName: "dcp",
                    RegistryHost: null,
                    AuthStatus: null,
                    Detail: resolution.UnresolvableDetail!));

            case DcpPathResolutionKind.UseEmbedded:
            default:
                break;
        }
    }

    /// <summary>
    /// NuGet tool extraction does not guarantee Unix execute bits on native content.
    /// Restore them only on the selected installed bundle, never on user overrides/cache.
    /// Archives/installers carry these permissions already, including read-only installs.
    /// </summary>
    internal static void EnsureBundledDcpExecutableModes(string dcpPath)
    {
        if (OperatingSystem.IsWindows()) return;

        foreach (var path in new[] { dcpPath, Path.Combine(Path.GetDirectoryName(dcpPath)!, "dcptun_c") })
        {
            try
            {
                var mode = File.GetUnixFileMode(path);
                var executableMode = mode | UnixFileMode.UserExecute;
                if ((mode & UnixFileMode.GroupRead) != 0) executableMode |= UnixFileMode.GroupExecute;
                if ((mode & UnixFileMode.OtherRead) != 0) executableMode |= UnixFileMode.OtherExecute;
                if (mode != executableMode) File.SetUnixFileMode(path, executableMode);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new OrchestrationException(new OrchestrationErrorInfo(
                    Kind: OrchestrationErrorKind.Provision,
                    ResourceName: "dcp",
                    RegistryHost: null,
                    AuthStatus: null,
                    Detail: $"Cannot enable execution of bundled DCP file '{path}': {ex.Message} "
                        + "Reinstall with executable permissions or set ASPIRE_DCP_PATH to matching tools."));
            }
        }
    }

    /// <summary>
    /// Writes the #420 diagnostic capture for <paramref name="failure"/> and ends this
    /// topology's arming window. Safe to call more than once; the second call is a no-op.
    /// </summary>
    /// <param name="failure">
    /// The exception about to be classified. The capture summary is attached to THIS instance,
    /// so the call has to happen before <c>OrchestrationErrorClassifier.Classify</c> reads it if
    /// the evidence is to reach the Environment-error detail. Calling it later still writes the
    /// file, which is why the outer catch calls it too as a net.
    /// </param>
    /// <remarks>
    /// Never throws, and never changes which exception the caller goes on to rethrow.
    /// </remarks>
    internal Task FlushDiagnosticsAsync(Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        return _recorder is null
            ? Task.CompletedTask
            : DcpCapture.FlushOnFailureAsync(_recorder, failure, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Ends the arming window without writing anything: the topology is up and ready, so the
    /// buffered DCP traffic describes a start that worked and is of no use to anyone.
    /// </summary>
    /// <remarks>
    /// The caller that knows the topology is READY owns this call, which is not the same moment
    /// as StartAsync returning — see the comment at the end of StartCoreAsync. Idempotent.
    /// </remarks>
    internal void DropDiagnostics() => _recorder?.Dispose();

    /// <summary>
    /// What this start reports about readiness. The caller that awaits the health gates reports
    /// each one that passes, and the end of start-up, through it.
    /// </summary>
    internal StartupReadinessReporter StartupReadiness => _readiness;

    /// <summary>
    /// Attaches the last health-check error of <paramref name="resourceName"/> to
    /// <paramref name="failure"/>, so that <c>OrchestrationErrorClassifier.Classify</c> can add it
    /// to the environment-error detail.
    /// </summary>
    /// <remarks>
    /// Best effort and never throws: a snapshot that cannot be read must not replace the gate
    /// failure the caller is already carrying.
    /// </remarks>
    internal void AttachLastHealthCheckError(Exception failure, string resourceName)
    {
        try
        {
            if (_app.ResourceNotifications.TryGetCurrentState(resourceName, out var current))
            {
                StartupReadinessReporter.AttachLastError(failure, current.Snapshot.HealthReports);
            }
        }
        catch (Exception)
        {
            // See the remarks: the gate failure is the one worth reporting.
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => DisposeCoreAsync(TimeSpan.FromSeconds(15));

    /// <summary>
    /// Stops an already-started owned app after caller cancellation, independently of the cancelled token.
    /// Startup can still be completing when cancellation arrives; <c>StopAsync</c> gets a separate
    /// 30-second budget, followed by the existing awaited disposal. An outer process force-exit
    /// deadline can interrupt this route; it is not a bound on the total disposal duration.
    /// </summary>
    internal ValueTask DisposeAfterCallerCancellationAsync() => DisposeCoreAsync(TimeSpan.FromSeconds(30));

    private async ValueTask DisposeCoreAsync(TimeSpan stopTimeout)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Last line of defence for the arming window. A caller that never reported the topology
        // ready and never reported a failure — a direct HeadlessTopology user, or a path that
        // threw somewhere neither catch covers — still ends the window here, DROPPING rather
        // than writing: teardown is not evidence of a fault, and a capture written from here
        // would carry no failure to attach itself to.
        DropDiagnostics();

        // This is the single teardown chokepoint for the engine: SuiteTopology and StubTopology
        // both delegate their DisposeAsync to this HeadlessTopology, so the fix below covers every
        // production teardown path. Stop the application (graceful, bounded) BEFORE disposing so
        // DCP — with WaitForResourceCleanup=true set in StartAsync — synchronously deletes the
        // containers and the session network instead of racing process exit (§4.5 teardown
        // discipline). This mirrors Aspire's own DistributedApplicationFactory, which calls
        // StopAsync before DisposeAsync; DisposeAsync alone does NOT call StopAsync in Aspire 13.4.2.
        // The default 15s bound sits above DCP's own internal ~10s dispose/cleanup timeout, so under normal
        // operation StopAsync returns well before the CTS fires and the CTS only trips on a wedged
        // stop — do not trim it below DCP's timeout or teardown would race DCP again.
        // Caller cancellation during resource startup has a separate 30s budget: queued startup,
        // Docker's termination grace period and exact resource deletion can outlast the default.
        using var stopCts = new CancellationTokenSource(stopTimeout);
        try
        {
            await _app.StopAsync(stopCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Deliberate, documented discard: teardown must never throw into the verdict path
            // (§12.1). A stuck StopAsync is bounded by stopCts, and DisposeAsync still runs below as
            // the final release, so swallowing here can never leave the app un-disposed. We do NOT
            // log: the headless engine host wires no Debug sink, and an ad-hoc ILogger call trips
            // this repo's CA1848 (LoggerMessage-delegate) gate — not worth the ceremony for a
            // best-effort teardown stop. A regression of the leak is caught by the Docker-gated
            // TopologyTeardownLeakTests, not by a runtime log.
        }

        // #438: remove every host-filesystem directory a resource created as a bind-mount
        // source once its container actually started (today: EnvironmentMapper's
        // azureservicebus Config.json directory) — AFTER StopAsync above has returned, so
        // deletion never races a container that still holds the mount. Best-effort and
        // per-directory, so one failure cannot stop the others or skip the final _app release
        // below; see DeleteEngineOwnedTempDirectories for what is swallowed and why.
        DeleteEngineOwnedTempDirectories(_tempDirectoriesToClean);
        if (_aspireStoreDirectories is not null)
        {
            DeleteEngineOwnedTempDirectories(_aspireStoreDirectories);
        }

        // Guarded for the reason the StopAsync catch above already states as a RULE — "teardown
        // must never throw into the verdict path (§12.1)" — which this line contradicted by being
        // the one teardown call left bare (issue #466). It is the final release, so nothing follows it
        // that a swallow can skip, and it runs from `finally`/`await using` frames on every run
        // path: an exception raised here does not merely add a fault, it REPLACES whatever
        // verdict or exception was already in flight, and under `--parallel` lands in the slot
        // catch-all as an EnvironmentError that exits 0. Aspire's own DisposeAsync is not
        // documented to be throw-free, and a DCP host wedged past its cleanup timeout is exactly
        // when it would not be. `_disposed` is already true above, so this is also the last
        // attempt by construction — there is nothing to retry and nothing left to release.
        try
        {
            await _app.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Deliberate, documented discard — same rule, same no-logging reasoning (CA1848) as
            // the StopAsync catch above. A container the dispose failed to remove is caught by
            // the Docker-gated TopologyTeardownLeakTests, which observes the DOCKER state rather
            // than this method's return.
        }
    }
}
