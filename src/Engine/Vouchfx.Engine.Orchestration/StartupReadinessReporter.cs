// What a run shows about start-up readiness.
//
// While the engine waits for its health gates, Aspire's pollers log every failed attempt at Error
// level. Those entries describe a dependency that is still booting, so they are held back and
// replaced by two things: one line when a dependency becomes ready, and the last health-check
// error inside the environment error when one never does. Once start-up has completed the same
// entries describe a real event, and they pass at their original level.
//
// That needs a caller that says when start-up has completed. A direct HeadlessTopology.StartAsync
// has none, so there nothing is held back and the entries pass from the beginning.
//
// The last error travels in Exception.Data, not in the message, for the reason DcpCapture.cs
// records for the capture summary: OrchestrationErrorClassifier classifies on Exception.Message,
// and words such as "denied" or "not found" in a health-check error must not turn a readiness
// failure into an image-pull failure.

using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Vouchfx.Engine.Orchestration;

/// <summary>
/// Decides what one topology start writes about readiness. One instance per start, owned by its
/// <see cref="HeadlessTopology"/>.
/// </summary>
/// <remarks>
/// Holds no resource of its own. The logger is borrowed from the Aspire host, so nothing may be
/// reported through an instance after that host is disposed.
/// </remarks>
internal sealed class StartupReadinessReporter
{
    /// <summary>The category prefix Aspire's health-check pollers log under.</summary>
    internal const string HealthCheckCategory = "Microsoft.Extensions.Diagnostics.HealthChecks";

    /// <summary>The engine-owned category of the ready lines.</summary>
    internal const string LogCategory = "Vouchfx.Engine.Orchestration.StartupReadiness";

    /// <summary>What introduces the last error in an environment-error detail.</summary>
    internal const string LastErrorPrefix = "last health-check error: ";

    /// <summary>
    /// The most characters the last error may add to a detail, <see cref="LastErrorPrefix"/> and
    /// truncation marker included, separator excluded.
    /// </summary>
    internal const int MaxLastErrorLength = 256;

    /// <summary>The <see cref="Exception.Data"/> key the last error travels under.</summary>
    internal const string DataKey = "vouchfx.last-health-check-error";

    private const string TruncationMarker = "...";

    private static readonly Action<ILogger, string, Exception?> s_dependencyReady =
        LoggerMessage.Define<string>(
            LogLevel.Information,
            new EventId(1, "DependencyReady"),
            "Dependency '{Dependency}' is ready.");

    private readonly object _gate = new();
    private readonly HashSet<string> _passedGates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reportedDependencies = new(StringComparer.Ordinal);

    private ILogger? _logger;

    // Read by the filter from the pollers' threads. True from the beginning when nothing is held
    // back; otherwise written once, by the starting thread.
    private volatile bool _startupCompleted;

    /// <summary>Creates the reporter of one topology start.</summary>
    /// <param name="holdBackUntilCompleted">
    /// <see langword="true"/> when the caller awaits the health gates and will call
    /// <see cref="MarkStartupCompleted"/> after the last one. <see langword="false"/> when nobody
    /// will, so that health-check entries are not hidden for the topology's whole life.
    /// </param>
    internal StartupReadinessReporter(bool holdBackUntilCompleted = true) =>
        _startupCompleted = !holdBackUntilCompleted;

    /// <summary>
    /// Registers the health-check rule: <see cref="LogLevel.Warning"/> and above pass unchanged,
    /// but not before <see cref="MarkStartupCompleted"/> when this instance holds entries back.
    /// </summary>
    /// <remarks>
    /// A predicate rather than a level, because the logging infrastructure evaluates a predicate
    /// for every entry, including those of loggers created before start-up completed.
    /// </remarks>
    internal void Register(ILoggingBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.AddFilter(
            HealthCheckCategory, level => _startupCompleted && level >= LogLevel.Warning);
    }

    /// <summary>Supplies the host's logger factory, which exists only once the host is built.</summary>
    internal void BindLogger(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);

        _logger = loggerFactory.CreateLogger(LogCategory);
    }

    /// <summary>
    /// Records that <paramref name="gateName"/> passed, and writes the ready line of the
    /// dependency it belongs to when that was the dependency's last outstanding gate.
    /// </summary>
    /// <param name="gateName">The health-gated resource name.</param>
    /// <param name="dependencyNamesByGate">
    /// Every dependency gate and the declared name of its dependency. A gate that is absent, such
    /// as a service under test, gets no line.
    /// </param>
    internal void ReportGatePassed(
        string gateName, IReadOnlyDictionary<string, string> dependencyNamesByGate)
    {
        ArgumentNullException.ThrowIfNull(gateName);
        ArgumentNullException.ThrowIfNull(dependencyNamesByGate);

        if (!dependencyNamesByGate.TryGetValue(gateName, out var dependency))
        {
            return;
        }

        lock (_gate)
        {
            _passedGates.Add(gateName);

            var outstanding = dependencyNamesByGate.Any(pair =>
                string.Equals(pair.Value, dependency, StringComparison.Ordinal)
                && !_passedGates.Contains(pair.Key));

            if (outstanding || !_reportedDependencies.Add(dependency))
            {
                return;
            }
        }

        if (_logger is not null)
        {
            s_dependencyReady(_logger, dependency, null);
        }
    }

    /// <summary>
    /// Ends the start-up phase: every gate has passed, so a failed health check is now a real
    /// event. One-way and idempotent. Not called when a health gate fails or the wait is cancelled,
    /// which keeps that teardown quiet. A start that fails later, in discovery, the security probe
    /// or the seed, has already called it.
    /// </summary>
    internal void MarkStartupCompleted() => _startupCompleted = true;

    /// <summary>
    /// Attaches the text of the most recent unhealthy result that has text in
    /// <paramref name="reports"/> to <paramref name="exception"/>. Does nothing when no result is
    /// unhealthy or no unhealthy one has text.
    /// </summary>
    internal static void AttachLastError(
        Exception exception, IEnumerable<HealthReportSnapshot> reports)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(reports);

        // ExceptionText is a whole Exception.ToString(); only its first line is taken, to leave
        // the stack trace out.
        var text = reports
            .Where(r => r.Status is not null and not HealthStatus.Healthy)
            .OrderByDescending(r => r.LastRunAt ?? DateTime.MinValue)
            .Select(r => FirstLine(r.Description) ?? FirstLine(r.ExceptionText))
            .FirstOrDefault(t => t is not null);

        if (text is not null)
        {
            exception.Data[DataKey] = text;
        }
    }

    /// <summary>
    /// Appends the error attached to <paramref name="exception"/> to <paramref name="detail"/>,
    /// unless there is none or the detail already contains it.
    /// </summary>
    internal static string AppendLastError(string detail, Exception exception)
    {
        if (exception.Data[DataKey] is not string text
            || detail.Contains(text, StringComparison.Ordinal))
        {
            return detail;
        }

        var appended = LastErrorPrefix + text;
        if (appended.Length > MaxLastErrorLength)
        {
            appended = string.Concat(
                appended.AsSpan(0, MaxLastErrorLength - TruncationMarker.Length), TruncationMarker);
        }

        return detail + " | " + appended;
    }

    /// <summary>
    /// The first non-blank line of <paramref name="text"/> in printable ASCII, or
    /// <see langword="null"/> when there is none.
    /// </summary>
    private static string? FirstLine(string? text)
    {
        var line = text?
            .Split('\r', '\n')
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0);

        return line is null
            ? null
            : string.Create(line.Length, line, static (span, source) =>
            {
                for (var i = 0; i < span.Length; i++)
                {
                    span[i] = source[i] switch
                    {
                        '\t' => ' ',
                        >= ' ' and <= '~' => source[i],
                        _ => '?',
                    };
                }
            });
    }
}
