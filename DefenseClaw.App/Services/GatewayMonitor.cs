using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using DefenseClaw.App.Services.Settings;
using DefenseClaw.Core.ClaudeCode;
using DefenseClaw.Core.Gateway;
using DefenseClaw.Core.Gateway.Durability;
using DefenseClaw.Core.Gateway.Models;
using DefenseClaw.Core.Install;
using DefenseClaw.Core.Net;
using DefenseClaw.Core.Time;

namespace DefenseClaw.App.Services;

/// <summary>
/// The shell's single notion of "how is DefenseClaw doing right now".
/// <para>
/// Deliberately coarser than <see cref="InstallState"/>: the UI cares about which banner
/// and which tray colour to show, not about the detection mechanics.
/// </para>
/// </summary>
public enum AppGatewayState
{
    /// <summary>Before the first poll completes.</summary>
    Unknown = 0,

    /// <summary>Native sidecar answering <c>/health</c> cleanly.</summary>
    Running,

    /// <summary>Initialized, but nothing is listening on the API port.</summary>
    GatewayStopped,

    /// <summary>
    /// Something answered but not cleanly — a 5xx, a malformed body, or an unauthorized
    /// <c>/health</c>. Reads fall back to SQLite and the log tail.
    /// </summary>
    Degraded,

    /// <summary>The API port is owned by <c>wslrelay.exe</c>: a WSL gateway, not the native one.</summary>
    WslGatewayDetected,

    /// <summary>No <c>defenseclaw.exe</c> on PATH or in the installer's bin directory.</summary>
    NotInstalled,

    /// <summary>Binaries present, <c>~/.defenseclaw/config.yaml</c> absent.</summary>
    NotInitialized,
}

/// <summary>
/// Everything the UI is allowed to know about the current gateway state, captured at one
/// instant. Immutable: hand it across threads freely.
/// </summary>
public sealed record GatewaySnapshot
{
    /// <summary>The command the not-initialized banner offers. The app never runs it.</summary>
    public const string InitCommand = "defenseclaw init";

    /// <summary>The command the gateway-stopped banner offers. The app never runs it.</summary>
    public const string StartGatewayCommand = "defenseclaw-gateway start";

    /// <summary>What <see cref="StateLabel"/> (the strip, the tray tooltip, the flyout) says while monitoring is paused.</summary>
    public const string PausedLabel = "Monitoring paused";

    public static readonly GatewaySnapshot Initial = new()
    {
        Detail = "Waiting for the first gateway poll…",
    };

    public AppGatewayState State { get; init; } = AppGatewayState.Unknown;

    /// <summary>Human-readable explanation, straight from <see cref="InstallStatus.Detail"/>.</summary>
    public string Detail { get; init; } = string.Empty;

    public InstallState? Install { get; init; }

    public bool WslGatewayDetected { get; init; }

    public PortOwner? PortOwner { get; init; }

    /// <summary>
    /// The full <c>/health</c> payload. <b>Deliberately not part of
    /// <see cref="RendersSameAs"/></b>: it carries uptime and the per-connector request
    /// counters, which change on nearly every poll of a box with a busy agent, and nothing
    /// that subscribes to <see cref="GatewayMonitor.StateChanged"/> renders them. The one
    /// consumer that does (the Overview panel) reads it from
    /// <see cref="GatewayMonitor.PollCompleted"/> while it is on screen.
    /// </summary>
    public GatewayHealth? Health { get; init; }

    /// <summary>Raw outcome of the last <c>/health</c> call.</summary>
    public GatewayStatus? HealthStatus { get; init; }

    /// <summary>
    /// True when the last <c>/health</c> was unreachable <i>because the port refused the connection</i> (nothing listening), not because
    /// it timed out or failed some other way. The one signal the opt-in gateway auto-start (<see cref="GatewayAutoStart"/>) trusts.
    /// </summary>
    public bool PortRefused { get; init; }

    /// <summary>e.g. <c>0.8.7</c>, from <c>/health</c> provenance.</summary>
    public string? BinaryVersion { get; init; }

    /// <summary>
    /// True when the port owner did not verify as the gateway (<see cref="InstallStatus.OwnerTrust"/> is not
    /// <see cref="PortOwnerTrust.Gateway"/>). Then <see cref="BinaryVersion"/> and <see cref="Health"/> came from a process that
    /// only answers on the port, so every surface that shows them says so, and <see cref="TrustedBinaryVersion"/> is withheld.
    /// Part of <see cref="RendersSameAs"/>.
    /// </summary>
    public bool PeerUnverified { get; init; }

    /// <summary>
    /// The version the update check may use: <see cref="BinaryVersion"/>, unless the peer is unverified. A process on the port
    /// can claim any version, so an unverified claim must never suppress or trigger an update prompt; callers fall back to the CLI.
    /// </summary>
    public string? TrustedBinaryVersion => PeerUnverified ? null : BinaryVersion;

    public int ApiPort { get; init; }

    public string? CliPath { get; init; }

    /// <summary>Most recent alerts, refreshed on the slower alert cadence.</summary>
    public IReadOnlyList<GatewayAlert> RecentAlerts { get; init; } = Array.Empty<GatewayAlert>();

    public int AlertCount { get; init; }

    public int CriticalAlertCount { get; init; }

    /// <summary>
    /// Why the alert count is missing, when it is. <c>NotConnected</c> and
    /// <c>Unauthorized</c> are informational states, never errors.
    /// </summary>
    public string? AlertsUnavailable { get; init; }

    /// <summary>The raw outcome of the last <c>/alerts</c> call; null when none was made (nothing trusted to send a token to, or not polled yet).</summary>
    public GatewayStatus? AlertsStatus { get; init; }

    /// <summary>
    /// True while the gateway answers 401 to the bearer token the app sent: the token in config.yaml / the environment was probably rotated
    /// (the Mac's token-rejected banner). Part of <see cref="RendersSameAs"/>: the shell banner follows it.
    /// </summary>
    public bool IsTokenRejected => HealthStatus == GatewayStatus.Unauthorized || AlertsStatus == GatewayStatus.Unauthorized;

    /// <summary>
    /// When the last <i>successful</i> <c>/alerts</c> fetch completed; null if there has never
    /// been one (or the monitored port changed since). This is not <see cref="PolledAt"/>:
    /// <c>/alerts</c> rides its own 30 s cadence (<see cref="GatewayMonitor.AlertInterval"/>)
    /// and only <see cref="GatewayMonitor.RefreshAlertsNowAsync"/> bypasses it, so
    /// <see cref="PolledAt"/> ticks every five seconds while the list it sits next to may be
    /// nearly half a minute old. A surface that says how fresh the alert list is must use this.
    /// <para>
    /// It survives a later failed fetch — the list itself does not (it is emptied and
    /// <see cref="AlertsUnavailable"/> says why) — so a consumer can still say how old the last
    /// good data is. <b>Deliberately not part of <see cref="RendersSameAs"/></b>, for the same
    /// reason as <see cref="PolledAt"/>: it moves on every alert fetch, an idle box would raise
    /// <see cref="GatewayMonitor.StateChanged"/> every 30 s for it, and no always-alive
    /// subscriber (tray, shell, flyout) renders it. Whatever prints it subscribes to
    /// <see cref="GatewayMonitor.PollCompleted"/>, or uses the snapshot returned by
    /// <see cref="GatewayMonitor.RefreshAlertsNowAsync"/>.
    /// </para>
    /// </summary>
    public DateTimeOffset? AlertsFetchedAt { get; init; }

    /// <summary>Connectors named by config.yaml, unioned with the ones <c>/health</c> reports.</summary>
    public IReadOnlyList<string> ActiveConnectors { get; init; } = Array.Empty<string>();

    /// <summary>
    /// When this snapshot was taken. Changes on every poll, so it is excluded from
    /// <see cref="RendersSameAs"/>; a surface that prints it subscribes to
    /// <see cref="GatewayMonitor.PollCompleted"/>.
    /// </summary>
    public DateTimeOffset PolledAt { get; init; } = DateTimeOffset.MinValue;

    /// <summary>Consecutive unreachable polls; drives the poll backoff. Not rendered anywhere.</summary>
    public int ConsecutiveFailures { get; init; }

    /// <summary>
    /// True while the operator has paused monitoring (<see cref="GatewayMonitor.IsPaused"/>): nothing is polling, so everything else
    /// here is as of <see cref="PolledAt"/> and <see cref="StateLabel"/> says so. The last known <see cref="State"/> is kept, and comes
    /// back untouched when monitoring resumes. Part of <see cref="RendersSameAs"/>: the tray tooltip and the status strip must follow it.
    /// </summary>
    public bool IsPaused { get; init; }

    /// <summary>
    /// Set when the <c>env</c> block of Claude Code's settings.json overrides the hook fail
    /// mode the gateway believes it is running. Null when the two agree, or when there was
    /// nothing to compare. The hook obeys the env var, so a non-null value here is the
    /// effective behavior regardless of what config.yaml or <c>/status</c> claim.
    /// </summary>
    public FailModeDrift? FailModeDrift { get; init; }

    /// <summary>
    /// Why the gateway's latest start attempt ended, read from gateway.log - set only while <see cref="State"/> is <see cref="AppGatewayState.GatewayStopped"/>
    /// and the log names a cause (CUST-352). Null when the gateway is up, when the latest start reached "listening" and nothing failed after it, or when
    /// the log says nothing. Part of <see cref="RendersSameAs"/>: the tray flyout and the Overview row say it.
    /// </summary>
    public GatewayExitReason? LastFailure { get; init; }

    /// <summary>
    /// What the disk says about the gateway's next start and what a failure would cost the agent: the pinned Codex executable, CAS writes that never
    /// finished, the hook fail modes, files moved aside (CUST-352). Null before the first read. Part of <see cref="RendersSameAs"/>.
    /// </summary>
    public DurabilityFacts? Durability { get; init; }

    /// <summary>
    /// True when a connector's hooks fail closed (<c>.hookcfg</c>) and the gateway is not running: the agent is blocked on every action until the
    /// gateway is back or the fail mode is changed. Codex's hooks are the case seen live (CUST-352).
    /// </summary>
    public bool IsAgentBlocked => State == AppGatewayState.GatewayStopped && Durability is { FailClosedConnectors.Count: > 0 };

    /// <summary>True while the gateway cannot serve reads and panels must fall back.</summary>
    public bool IsDegraded =>
        State is AppGatewayState.GatewayStopped or AppGatewayState.Degraded or AppGatewayState.NotInstalled;

    public bool IsRunning => State == AppGatewayState.Running;

    /// <summary>True when the last alert poll saw a CRITICAL severity.</summary>
    public bool HasCriticalAlert => CriticalAlertCount > 0;

    /// <summary>
    /// What the status strip's Watchdog, Guardrail and Policy chips draw, as one string: the two subsystems' states and last errors from
    /// <c>/health</c>, and the guardrail's policy mode and enforcement flag. <see cref="Health"/> as a whole is not compared (it moves on
    /// nearly every poll), so without this a guardrail that turned from running to error would leave an always-alive strip showing the
    /// old reading until something else changed. Part of <see cref="RendersSameAs"/>.
    /// </summary>
    internal string SubsystemReading
    {
        get
        {
            var watcher = Health?.Watcher;
            var guardrail = Health?.Guardrail;
            return string.Join(
                '|',
                watcher?.State,
                watcher?.LastError,
                guardrail?.State,
                guardrail?.LastError,
                guardrail?.DetailString("policy_mode"),
                guardrail?.DetailBool("enforcement_enabled")?.ToString());
        }
    }

    public string ConnectorSummary =>
        ActiveConnectors.Count == 0 ? "none" : string.Join(", ", ActiveConnectors);

    /// <summary>"Monitoring paused" when the operator paused it (see <see cref="IsPaused"/>), else the gateway's state in words.</summary>
    public string StateLabel => IsPaused ? PausedLabel : State switch
    {
        AppGatewayState.Running => "Running",
        AppGatewayState.GatewayStopped => "Gateway stopped",
        AppGatewayState.Degraded => "Degraded",
        AppGatewayState.WslGatewayDetected => "WSL gateway detected",
        AppGatewayState.NotInstalled => "Not installed",
        AppGatewayState.NotInitialized => "Not initialized",
        _ => "Checking…",
    };

    /// <summary>
    /// The gate behind <see cref="GatewayMonitor.StateChanged"/>: true when
    /// <paramref name="other"/> would make every StateChanged subscriber render exactly what
    /// it already shows.
    /// <para>
    /// <b>Compared</b> — everything the tray, the shell, the flyout, the Alerts panel and the
    /// Setup panel read: <see cref="State"/>, <see cref="IsPaused"/>, <see cref="Detail"/>, <see cref="Install"/>,
    /// <see cref="HealthStatus"/>, <see cref="WslGatewayDetected"/>, <see cref="PortOwner"/>,
    /// <see cref="ApiPort"/>, <see cref="CliPath"/>, <see cref="BinaryVersion"/>,
    /// <see cref="AlertCount"/>, <see cref="CriticalAlertCount"/>,
    /// <see cref="AlertsUnavailable"/>, <see cref="FailModeDrift"/>, <see cref="LastFailure"/>, <see cref="Durability"/>, the ordered
    /// <see cref="ActiveConnectors"/>, the <see cref="SubsystemReading"/> (the strip's
    /// Watchdog, Guardrail and Policy chips) and the alert list itself (see
    /// <see cref="AlertsEquivalent"/>). The tray's toasts key off <see cref="State"/> and the
    /// ids of the CRITICAL alerts in <see cref="RecentAlerts"/> (it announces each id once, so
    /// a new CRITICAL that merely displaces an old one from the window still counts), and it
    /// treats <see cref="AlertsUnavailable"/> as "no list to read"; all three are in this list,
    /// so no toast-worthy transition can be swallowed.
    /// </para>
    /// <para>
    /// <b>Not compared</b> — <see cref="PolledAt"/>, <see cref="AlertsFetchedAt"/> and
    /// <see cref="ConsecutiveFailures"/> (change every poll or every alert fetch, and the
    /// failure count only steers the backoff), and
    /// <see cref="Health"/> (uptime, connector counters and last-activity stamps change on
    /// nearly every poll of a busy box, and only the Overview panel renders them). Anything
    /// that does render one of those must subscribe to
    /// <see cref="GatewayMonitor.PollCompleted"/> instead. The direction of the risk is
    /// deliberate: a field added here later that is forgotten in this method yields a
    /// stale-until-something-else-changes surface, so a new snapshot field that any
    /// StateChanged subscriber reads must be added below.
    /// </para>
    /// </summary>
    public bool RendersSameAs(GatewaySnapshot? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return State == other.State &&
               IsPaused == other.IsPaused &&
               Install == other.Install &&
               HealthStatus == other.HealthStatus &&
               PortRefused == other.PortRefused &&
               AlertsStatus == other.AlertsStatus &&
               WslGatewayDetected == other.WslGatewayDetected &&
               ApiPort == other.ApiPort &&
               AlertCount == other.AlertCount &&
               CriticalAlertCount == other.CriticalAlertCount &&
               string.Equals(Detail, other.Detail, StringComparison.Ordinal) &&
               string.Equals(BinaryVersion, other.BinaryVersion, StringComparison.Ordinal) &&
               PeerUnverified == other.PeerUnverified &&
               string.Equals(CliPath, other.CliPath, StringComparison.Ordinal) &&
               string.Equals(AlertsUnavailable, other.AlertsUnavailable, StringComparison.Ordinal) &&
               string.Equals(SubsystemReading, other.SubsystemReading, StringComparison.Ordinal) &&
               EqualityComparer<PortOwner?>.Default.Equals(PortOwner, other.PortOwner) &&
               EqualityComparer<FailModeDrift?>.Default.Equals(FailModeDrift, other.FailModeDrift) &&
               EqualityComparer<GatewayExitReason?>.Default.Equals(LastFailure, other.LastFailure) &&
               EqualityComparer<DurabilityFacts?>.Default.Equals(Durability, other.Durability) &&
               ActiveConnectors.SequenceEqual(other.ActiveConnectors, StringComparer.Ordinal) &&
               AlertsEquivalent(RecentAlerts, other.RecentAlerts);
    }

    /// <summary>
    /// True when two alert lists show the same findings in the same order. Compares the
    /// fields the list, the tiles and the tray render (id, timestamp, severity, action,
    /// target, details, rule id, title) rather than the structured attribute bag: a finding
    /// with a given id is an immutable audit row, so the bag cannot differ when those match.
    /// A reference-equal pair short-circuits, which is the common case because
    /// <see cref="GatewayMonitor"/> keeps the previous list when a fresh <c>/alerts</c>
    /// answer is equivalent to it.
    /// </summary>
    internal static bool AlertsEquivalent(IReadOnlyList<GatewayAlert> left, IReadOnlyList<GatewayAlert> right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (!SameAlert(left[i], right[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameAlert(GatewayAlert a, GatewayAlert b) =>
        ReferenceEquals(a, b) ||
        (a.Timestamp == b.Timestamp &&
         string.Equals(a.Id, b.Id, StringComparison.Ordinal) &&
         string.Equals(a.Severity, b.Severity, StringComparison.Ordinal) &&
         string.Equals(a.Action, b.Action, StringComparison.Ordinal) &&
         string.Equals(a.Target, b.Target, StringComparison.Ordinal) &&
         string.Equals(a.Details, b.Details, StringComparison.Ordinal) &&
         string.Equals(a.RuleId, b.RuleId, StringComparison.Ordinal) &&
         string.Equals(a.Title, b.Title, StringComparison.Ordinal));
}

public sealed class GatewaySnapshotEventArgs : EventArgs
{
    public GatewaySnapshotEventArgs(GatewaySnapshot snapshot)
    {
        Snapshot = snapshot;
    }

    public GatewaySnapshot Snapshot { get; }
}

/// <summary>
/// Polls the sidecar and turns four separate Core probes — install detection, port
/// ownership, <c>/health</c> and <c>/alerts</c> — into one <see cref="GatewaySnapshot"/>
/// and two events: <see cref="StateChanged"/> and <see cref="PollCompleted"/>.
/// <para>
/// <b>Every piece of gateway-derived UI state flows through here.</b> Panels and the tray
/// must subscribe to this rather than calling <c>GetHealthAsync</c> on their own timers:
/// one poller keeps the audit trail (and DefenseClaw's own request counters) honest.
/// </para>
/// <para>
/// Cadence: <see cref="HealthInterval"/> normally (the Settings page's "Health pulse", 5 s unless the operator changed it, and followed
/// live), dropping to <see cref="SlowInterval"/>
/// after <see cref="FailuresBeforeBackoff"/> consecutive unreachable polls — a stopped
/// gateway should not cost a connection attempt every five seconds all day. Alerts are on
/// their own <see cref="AlertInterval"/> because <c>/alerts</c> is far more expensive
/// than <c>/health</c>. The cadence is the same whether or not the dashboard is open: the
/// tray's toasts (a new CRITICAL, the gateway going away) depend on it.
/// </para>
/// <para>
/// <b>Two events, two audiences.</b> <see cref="StateChanged"/> is the low-volume one — it
/// fires only when the new snapshot differs from the last published one in a way
/// <see cref="GatewaySnapshot.RendersSameAs"/> counts, so an idle box produces close to
/// none. It serves the surfaces that are always alive: the tray, the shell, the flyout.
/// <see cref="PollCompleted"/> fires after every poll and exists for the volatile detail
/// (uptime, connector counters, "polled at"); it costs nothing while nothing is subscribed,
/// so a panel subscribes only while it is on screen.
/// </para>
/// <para>
/// <b>One poll at a time.</b> The loop, <see cref="RefreshAsync"/> and
/// <see cref="RefreshAlertsNowAsync"/> all go through <c>_pollGate</c>. <c>PollAsync</c>
/// keeps its bookkeeping (alert and status throttles, cached alerts, cached hook contract) in
/// plain fields, and two interleaved polls could pair one poll's alert list with the other's
/// "unavailable" reason.
/// </para>
/// <para>
/// <b>One endpoint per poll.</b> A poll reads <see cref="AppServices.Endpoint"/> once and uses
/// that port and that client for install detection, <c>/health</c>, <c>/alerts</c> and
/// <c>/status</c> alike. <c>gateway.api_port</c> can change while the app runs; sampling the
/// port and the client separately would inspect one port and probe another. When the port
/// changes between polls, everything cached from the old gateway (alerts, hook contract,
/// throttles) is dropped — it described a different process.
/// </para>
/// <para>
/// <b>One <c>/health</c> GET per poll.</b> The install detector performs the probe and hands
/// the full result back on <see cref="InstallStatus.Health"/>; the monitor only fetches one
/// itself in the states where detection stops before probing (not installed, not
/// initialized), which is when a WSL relay can still be answering.
/// </para>
/// <para>
/// <b>The token goes to the gateway only.</b> <c>/alerts</c> and <c>/status</c> are polled, with
/// the bearer token, only when the port's owner is <c>defenseclaw-gateway</c> from the install
/// directory (<see cref="InstallStatus.OwnerTrust"/>) and <c>/health</c> parsed. A WSL relay or
/// any other listener is read through <c>/health</c> alone, and the alerts note says why. See
/// <see cref="GatewayPeerVerifier"/>.
/// </para>
/// <para>
/// <b>A poll never dies silently.</b> A poll that throws is traced (rate-limited) and counted;
/// after <see cref="PollFaultsBeforeSurface"/> in a row — or at once, for a manual refresh — a
/// snapshot is published whose <see cref="GatewaySnapshot.Detail"/> names the fault, so the
/// dashboard and tray say the monitor is failing instead of freezing on the last good state. A
/// subscriber that throws costs only its own delivery.
/// </para>
/// <para>
/// <b>Pause is the operator's, and app-local.</b> <see cref="SetPaused"/> (the tray flyout's Pause / Resume) persists
/// <c>monitoring.paused</c> in the app's settings; <see cref="IsPaused"/> reads it back, so a restart stays paused and the Settings
/// page and the flyout cannot disagree. While it is set the background loop makes no poll at all — no <c>/health</c>, no <c>/alerts</c>,
/// no <c>/status</c>, no <see cref="AlertCadenceElapsed"/>, so the audit-database reads that ride the alert tick stop with it — and waits
/// for the flag to clear; resuming wakes it and the next poll starts at once, not after the current interval. The gateway itself is not
/// touched. One snapshot is published at each switch (the last known state with <see cref="GatewaySnapshot.IsPaused"/> flipped), so
/// the tray tooltip, the status strip and the flyout say "Monitoring paused" / go back to the live state through <see cref="StateChanged"/>
/// like any other change. An explicit <see cref="RefreshAsync"/> / <see cref="RefreshAlertsNowAsync"/> still polls while paused: it is the
/// operator asking, and it does not restart the loop.
/// </para>
/// <para>
/// <b>Gates run on the monotonic clock</b> (<see cref="MonotonicStamp"/>): a wall-clock step
/// must not stop <c>/alerts</c> — and with it the tray's CRITICAL toasts — for the size of the
/// step. Wall time (<see cref="GatewaySnapshot.PolledAt"/>, <see cref="GatewaySnapshot.AlertsFetchedAt"/>)
/// is for display only.
/// </para>
/// </summary>
public sealed class GatewayMonitor : IDisposable, IGatewaySnapshotSource, IPollFreshness
{
    /// <summary>The default health interval (<see cref="MonitoringSettings.DefaultHealthIntervalSeconds"/>); what a fresh install polls at. The live value is <see cref="HealthInterval"/>.</summary>
    public static readonly TimeSpan FastInterval = TimeSpan.FromSeconds(MonitoringSettings.DefaultHealthIntervalSeconds);
    public static readonly TimeSpan SlowInterval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan AlertInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Cadence for <c>/status</c>. It is authenticated and carries the hook contract rather
    /// than liveness, so it rides the same slow lane as alerts instead of the 5s health tick.
    /// </summary>
    public static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(30);

    /// <summary>Unreachable polls tolerated before backing off to <see cref="SlowInterval"/>.</summary>
    public const int FailuresBeforeBackoff = 3;

    /// <summary>
    /// Polls in a row that may throw before a snapshot saying so is published. One is a blip
    /// (a file locked for a moment); three is a defect the operator should be told about.
    /// </summary>
    public const int PollFaultsBeforeSurface = 3;

    /// <summary>The same fault is traced at most this often; a different one is traced at once.</summary>
    private static readonly TimeSpan FaultTraceInterval = TimeSpan.FromMinutes(1);

    /// <summary>Matches the TUI's alert page size.</summary>
    public const int AlertLimit = 25;

    /// <summary>The connector whose hook Claude Code's settings.json can override.</summary>
    public const string ClaudeCodeConnector = "claudecode";

    private readonly AppServices _services;
    private readonly TimeProvider _time;
    private readonly InstallStateDetector? _detector;
    private readonly GatewayPeerVerifier _peer;
    private readonly CancellationTokenSource _stop = new();

    /// <summary>Guards <see cref="_current"/>, which other threads read through <see cref="Current"/>.</summary>
    private readonly object _gate = new();

    /// <summary>
    /// Serializes <c>PollAsync</c> + <see cref="Publish"/>: the background loop and
    /// <see cref="RefreshAsync"/> take turns. Every poll-bookkeeping field below, and
    /// <see cref="_lastPublished"/>, is only touched while holding it. Deliberately never
    /// disposed — without <c>AvailableWaitHandle</c> a <see cref="SemaphoreSlim"/> owns no
    /// unmanaged resource, and disposing it under a pending waiter would turn a clean
    /// shutdown into an <see cref="ObjectDisposedException"/>.
    /// </summary>
    private readonly SemaphoreSlim _pollGate = new(1, 1);

    private SynchronizationContext? _uiContext;
    private readonly object _raiseGate = new();
    private long _publishStamp;
    private long _lastChangedStamp;
    private long _raisedStamp;
    private long _raisedChangedStamp;
    private Task? _loop;
    private int _consecutiveFailures;

    /// <summary>
    /// Completed (and replaced) whenever the loop should stop waiting and look again: monitoring was paused or resumed. The loop waits on
    /// the current one, with its poll interval as a timeout, or without one while paused. See <see cref="WaitAsync"/>.
    /// </summary>
    private readonly object _wakeGate = new();
    private TaskCompletionSource _wake = NewWake();
    private bool _listeningToSettings;

    /// <summary>When <c>/alerts</c> and <c>/status</c> were last requested; the gates behind their 30 s cadence. Monotonic.</summary>
    private MonotonicStamp _lastAlertPoll = MonotonicStamp.Never;
    private MonotonicStamp _lastStatusPoll = MonotonicStamp.Never;

    /// <summary>When <see cref="AlertCadenceElapsed"/> last became due (its own gate, on the same 30 s), and whether it is due now, to be raised once the poll is published. Only touched while holding <c>_pollGate</c>.</summary>
    private MonotonicStamp _lastAlertCadence = MonotonicStamp.Never;
    private bool _alertCadenceDue;

    /// <summary>Polls in a row that threw before producing a snapshot. Only touched while holding <c>_pollGate</c>.</summary>
    private int _consecutivePollFaults;

    /// <summary>What was last traced and when, so a fault that repeats every five seconds is not logged every five seconds.</summary>
    private readonly object _faultTraceGate = new();
    private string? _lastTracedFault;
    private MonotonicStamp _lastFaultTraceAt = MonotonicStamp.Never;

    /// <summary>Completion time of the last successful <c>/alerts</c> fetch (wall clock, for display); see <see cref="GatewaySnapshot.AlertsFetchedAt"/>.</summary>
    private DateTimeOffset? _lastAlertsFetchedAt;

    /// <summary>Port the previous poll used; 0 before the first. See <c>ResetForNewEndpoint</c>.</summary>
    private int _lastPolledPort;

    /// <summary>Last known claudecode hook contract from <c>/status</c>; sticky across blips.</summary>
    private ConnectorMode? _lastClaudeCodeMode;
    private IReadOnlyList<GatewayAlert> _lastAlerts = Array.Empty<GatewayAlert>();
    private string? _lastAlertsUnavailable = "Alerts have not been polled yet.";
    private GatewayStatus? _lastAlertsStatus;
    private GatewaySnapshot _current = GatewaySnapshot.Initial;

    /// <summary>
    /// When the last poll that finished without a fault finished, on the monotonic clock: what <see cref="SinceLastGoodPoll"/> measures from. A poll
    /// still running, one that threw and one that was cancelled are not stamped. Guarded by <see cref="_gate"/> (a struct is not read atomically).
    /// </summary>
    private MonotonicStamp _lastGoodPoll = MonotonicStamp.Never;

    /// <summary>
    /// The snapshot the last <see cref="StateChanged"/> was raised for; null until the first
    /// poll, which therefore always publishes. Compared against, never handed out.
    /// </summary>
    private GatewaySnapshot? _lastPublished;

    /// <summary>
    /// What the last read of Claude Code's settings.json returned, and the file stamp it was
    /// read at. See <see cref="ReadClaudeSettings"/>.
    /// </summary>
    private ClaudeSettingsSnapshot? _settingsCache;
    private (DateTime WrittenUtc, long Length) _settingsStamp;

    /// <summary>How often the durability files (pinned executable, CAS receipts, .hookcfg) are read again; a manual refresh reads them at once.</summary>
    internal static readonly TimeSpan DurabilityInterval = TimeSpan.FromSeconds(15);

    private MonotonicStamp _lastDurabilityRead = MonotonicStamp.Never;
    private int _durabilityDue = 1;
    private DurabilityFacts? _lastDurability;

    /// <summary>The gateway.log stamp the last classification was made at, and what it said: a stopped gateway's log does not change, so it is read once.</summary>
    private (DateTime WrittenUtc, long Length)? _exitStamp;
    private GatewayExitReason? _lastExit;

    private bool _disposed;

    /// <param name="services">The composition this monitor polls through.</param>
    /// <param name="timeProvider">Clock for the cadence gates and the snapshot stamps; tests pass a manual one.</param>
    /// <param name="detector">Overrides <see cref="AppServices.InstallDetector"/>; tests hand in one over a fake port owner.</param>
    internal GatewayMonitor(AppServices services, TimeProvider? timeProvider = null, InstallStateDetector? detector = null)
    {
        _services = services;
        _time = timeProvider ?? TimeProvider.System;
        _detector = detector;
        // The detector's own verifier, so the words about the port's owner follow the verdict that was reached (CUST-362).
        _peer = (detector ?? services.InstallDetector).PeerVerifier;
    }

    /// <summary>How many handlers are attached to <see cref="PollCompleted"/> right now; what the idle-cost tests read.</summary>
    internal int PollCompletedSubscriberCount => PollCompleted?.GetInvocationList().Length ?? 0;

    /// <summary>
    /// Raised on the UI thread, once per <i>material</i> change: the first poll, and after
    /// that only when <see cref="GatewaySnapshot.RendersSameAs"/> says the new snapshot
    /// differs from the last one published. An idle, healthy box raises it almost never.
    /// <para>
    /// Delivery is queued, and the delegate is read when the queued call runs, so a
    /// subscriber that unsubscribed in the meantime is not called.
    /// </para>
    /// </summary>
    public event EventHandler<GatewaySnapshotEventArgs>? StateChanged;

    /// <summary>
    /// Raised on the UI thread after <i>every</i> completed poll, changed or not, carrying
    /// the freshest snapshot — including the <see cref="GatewaySnapshot.Health"/> detail and
    /// <see cref="GatewaySnapshot.PolledAt"/> that <see cref="StateChanged"/> ignores. When
    /// both fire for one poll, <see cref="StateChanged"/> runs first.
    /// <para>
    /// <b>Subscribe only while something that needs it is on screen.</b> While no handler is
    /// attached nothing is queued to the UI thread at all; every subscriber costs one
    /// dispatcher hop per poll. A subscriber that comes and goes (a panel) reads
    /// <see cref="Current"/> when it attaches, so it never has to wait a poll to be current.
    /// </para>
    /// </summary>
    public event EventHandler<GatewaySnapshotEventArgs>? PollCompleted;

    /// <summary>
    /// Raised once per <see cref="AlertInterval"/> — and right after a <see cref="RefreshAlertsNowAsync"/> — <i>after</i> the poll's
    /// snapshot is published, so <see cref="Current"/> already holds what that poll saw. The tick for things that refresh with the
    /// alert list: <see cref="AlertCountsService"/> reads the audit database on it, and falls back to <see cref="Current"/>'s list.
    /// Unlike the <c>/alerts</c> fetch it does not wait for a healthy gateway: the database is readable with the gateway down.
    /// <para>
    /// Raised on the poll's thread, inside the poll gate: a subscriber starts its work and returns. While nothing is subscribed
    /// the tick is not even scheduled, so it costs nothing; a subscriber that attaches is ticked on the next poll. A subscriber
    /// that throws is traced and skipped.
    /// </para>
    /// </summary>
    public event EventHandler<GatewaySnapshotEventArgs>? AlertCadenceElapsed;

    /// <summary>How many handlers are attached to <see cref="AlertCadenceElapsed"/> right now; what the idle-cost tests read.</summary>
    internal int AlertCadenceSubscriberCount => AlertCadenceElapsed?.GetInvocationList().Length ?? 0;

    /// <summary>The most recent snapshot. Never null.</summary>
    public GatewaySnapshot Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    /// <summary>
    /// True while the operator has paused monitoring: <c>monitoring.paused</c> in the app's settings, read through the store's cache (cheap, any
    /// thread). The background loop makes no poll while this holds; see the type documentation.
    /// </summary>
    public bool IsPaused => _services.Settings.Current.Monitoring.Paused;

    /// <summary>
    /// How long ago the last poll that finished without a fault finished (monotonic clock, <see cref="IPollFreshness"/>); null before the first.
    /// This is not <see cref="GatewaySnapshot.PolledAt"/>: a poll that threw and was surfaced after <see cref="PollFaultsBeforeSurface"/> in a row
    /// publishes a snapshot stamped with its own time, which says the monitor is failing and brought nothing new. A poll that never returns (a
    /// hung probe holding the poll gate) publishes nothing at all, and this is the one reading that keeps growing for it.
    /// </summary>
    public TimeSpan? SinceLastGoodPoll
    {
        get
        {
            lock (_gate)
            {
                return _lastGoodPoll.IsNever ? null : _lastGoodPoll.Elapsed(_time);
            }
        }
    }

    /// <summary>The wait the loop is on between polls right now (<see cref="NextWait"/> for the failures counted so far). What "three intervals" is measured in.</summary>
    public TimeSpan Cadence => NextWait(Volatile.Read(ref _consecutiveFailures));

    /// <summary>
    /// Pauses or resumes monitoring: persists the flag (the settings file is the one source of truth), publishes one snapshot so every surface says
    /// so, and on resume wakes the loop to poll at once. Idempotent. Runs on the caller's thread for the write (a few milliseconds) and returns
    /// before the snapshot is published; the gateway is not touched. Returns false when the flag could not be saved (it is then held in memory
    /// only and the next settings write retries it).
    /// </summary>
    public bool SetPaused(bool paused)
    {
        var saved = _services.Settings.Update(settings =>
            settings.Monitoring.Paused == paused
                ? settings
                : settings with { Monitoring = settings.Monitoring with { Paused = paused } });

        // The settings listener (Start) does the same for a change made elsewhere; both paths are idempotent.
        OnPausedChanged();
        return saved;
    }

    /// <summary>Starts the poll loop, capturing the calling thread as the event thread.</summary>
    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        _uiContext = SynchronizationContext.Current;

        // A pause changed by anything other than SetPaused (the Settings page, a hand edit that Load picked up) takes effect the same way.
        if (!_listeningToSettings)
        {
            _listeningToSettings = true;
            _services.Settings.Changed += OnSettingsChanged;
        }

        // Paused since the last run: say so before the first poll would have, and make none.
        if (IsPaused)
        {
            OnPausedChanged();
        }

        _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    private void OnSettingsChanged(object? sender, AppSettingsChangedEventArgs e)
    {
        if (!e.Affects(AppSettingsSections.Monitoring))
        {
            return;
        }

        if (e.Previous.Monitoring.Paused != e.Current.Monitoring.Paused)
        {
            OnPausedChanged();
        }
        else if (e.Previous.Monitoring.HealthIntervalSeconds != e.Current.Monitoring.HealthIntervalSeconds)
        {
            // The wait the loop is in was sized for the old interval: end it, so the next poll and every wait after it follow the new one
            // (a change made while a poll runs needs nothing: the wait after it reads the setting afresh).
            Wake();
        }
    }

    /// <summary>
    /// Seconds between health polls, as the operator set them (<c>monitoring.healthIntervalSeconds</c>, 2 to 60, default 5: the Settings page's
    /// "Health pulse"). Read before every wait, so a change applies to the wait that follows it, not at the next restart.
    /// </summary>
    internal TimeSpan HealthInterval => _services.Settings.Current.Monitoring.HealthInterval;

    /// <summary>
    /// How long the background loop waits after a poll: <see cref="HealthInterval"/> while the gateway answers, and after
    /// <see cref="FailuresBeforeBackoff"/> unreachable polls in a row <see cref="SlowInterval"/> (or the health interval when that is longer:
    /// a 60 s pulse must not speed up because the gateway went away).
    /// </summary>
    internal TimeSpan NextWait(int consecutiveFailures)
    {
        var healthy = HealthInterval;
        return consecutiveFailures >= FailuresBeforeBackoff && SlowInterval > healthy ? SlowInterval : healthy;
    }

    /// <summary>
    /// The flag changed: wake the loop (it polls at once on resume, and re-checks on pause) and publish the paused / live snapshot, in order
    /// with the polls. Fire and forget: the publication waits for a poll in flight.
    /// </summary>
    private void OnPausedChanged()
    {
        Wake();
        _ = PublishPauseStateAsync();
    }

    /// <summary>
    /// Publishes <see cref="Current"/> with <see cref="GatewaySnapshot.IsPaused"/> brought in line with <see cref="IsPaused"/> — nothing when it
    /// already is. Takes the poll gate, so it lands after a poll that was already running (whose snapshot carries the flag it saw) and never
    /// under one.
    /// </summary>
    private async Task PublishPauseStateAsync()
    {
        try
        {
            await _pollGate.WaitAsync(_stop.Token).ConfigureAwait(false);
            try
            {
                var current = Current;
                var paused = IsPaused;
                if (current.IsPaused != paused)
                {
                    Publish(current with { IsPaused = paused });
                }
            }
            finally
            {
                _ = _pollGate.Release();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Disposed while it waited: there is nobody left to tell.
        }
#pragma warning disable CA1031 // Fire and forget: a failed publication must not become an unobserved task exception.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            TraceFault("pause publication", ex);
        }
    }

    private static TaskCompletionSource NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Ends the wait the loop is in (if any) and arms the next one.</summary>
    private void Wake()
    {
        TaskCompletionSource fired;
        lock (_wakeGate)
        {
            fired = _wake;
            _wake = NewWake();
        }

        _ = fired.TrySetResult();
    }

    /// <summary>
    /// The loop's wait: <paramref name="delay"/> (forever when <see cref="Timeout.InfiniteTimeSpan"/>, which is what a paused loop passes), or
    /// until <see cref="Wake"/>, whichever comes first. Throws <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> does.
    /// </summary>
    private async Task WaitAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        Task wake;
        lock (_wakeGate)
        {
            wake = _wake.Task;
        }

        // The wait for a resume is armed first and the flag read second: a resume that landed between the caller's check and here has
        // already cleared the flag (it is written before Wake is called), and one that lands after completes the task taken above.
        if (delay == Timeout.InfiniteTimeSpan && !IsPaused)
        {
            return;
        }

        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var sleep = Task.Delay(delay, timer.Token);
        _ = await Task.WhenAny(sleep, wake).ConfigureAwait(false);

        // Whichever finished, the other must not keep running: a timer per round would otherwise outlive its round.
        timer.Cancel();
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Polls once, out of band, and publishes the result. Queues behind a poll already in
    /// flight rather than racing it, so the answer is never older than the call — and the
    /// 30 s alert and status throttles hold no matter how often this is clicked. (That means
    /// the alert list in the returned snapshot may be up to <see cref="AlertInterval"/> old;
    /// <see cref="GatewaySnapshot.AlertsFetchedAt"/> says exactly how old, and
    /// <see cref="RefreshAlertsNowAsync"/> is the call that refuses to serve a cached list.)
    /// As a manual action it also forgets the cached executable lookups, so an install that
    /// just finished is noticed now rather than when the lookup cache expires.
    /// </summary>
    public Task<GatewaySnapshot> RefreshAsync(CancellationToken cancellationToken = default) =>
        ManualPollAsync(forceAlerts: false, cancellationToken);

    /// <summary>
    /// Polls once, out of band, with <c>/alerts</c> forced: the 30 s alert throttle is skipped
    /// so the snapshot's list was fetched by this call (when the gateway is reachable at all —
    /// with it down, or not installed, there is nothing to fetch and the snapshot says why via
    /// <see cref="GatewaySnapshot.AlertsUnavailable"/>). Everything else about it is
    /// <see cref="RefreshAsync"/>: it queues behind a poll in flight, publishes the result to
    /// <see cref="Current"/> and both events, and leaves the <c>/status</c> throttle alone.
    /// <para>
    /// The returned <see cref="GatewaySnapshot.AlertsFetchedAt"/> is the completion time of the
    /// fetch this call made — the honest "refreshed at" for an Alerts refresh button. A forced
    /// fetch restarts the 30 s alert cadence, so the background loop does not fetch again
    /// right behind it.
    /// </para>
    /// </summary>
    public Task<GatewaySnapshot> RefreshAlertsNowAsync(CancellationToken cancellationToken = default) =>
        ManualPollAsync(forceAlerts: true, cancellationToken);

    /// <summary>
    /// One background-loop poll: exactly what <see cref="RunAsync"/> does each round, minus the
    /// wait. A fault is counted rather than shown until <see cref="PollFaultsBeforeSurface"/> of
    /// them ran in a row. Internal so a test can drive the loop's cadence without sleeping.
    /// </summary>
    internal Task<GatewaySnapshot> PollOnceAsync(CancellationToken cancellationToken = default) =>
        PollAndPublishAsync(forceAlerts: false, surfaceFaultNow: false, honourPause: true, cancellationToken);

    /// <summary>How many times <c>/alerts</c> was requested; the tests' view of the 30 s cadence gate.</summary>
    internal int AlertsFetchCount => Volatile.Read(ref _alertsFetchCount);

    /// <summary>How many times <c>/status</c> was requested; the tests' view of its cadence gate.</summary>
    internal int StatusFetchCount => Volatile.Read(ref _statusFetchCount);

    private int _alertsFetchCount;
    private int _statusFetchCount;

    private Task<GatewaySnapshot> ManualPollAsync(bool forceAlerts, CancellationToken cancellationToken)
    {
        _services.Paths.InvalidateExecutableCache();
        Volatile.Write(ref _durabilityDue, 1);
        return PollAndPublishAsync(forceAlerts, surfaceFaultNow: true, honourPause: false, cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_listeningToSettings)
        {
            _listeningToSettings = false;
            _services.Settings.Changed -= OnSettingsChanged;
        }

        _stop.Cancel();
        _stop.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            // Paused: no poll, no cadence, no timer - just wait for the flag to clear (Wake).
            if (IsPaused)
            {
                try
                {
                    await WaitAsync(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            try
            {
                _ = await PollOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
#pragma warning disable CA1031 // A poll loop that dies takes the whole UI's state with it.
            catch (Exception ex)
            {
                // PollAndPublishAsync already records a poll's own faults; what reaches here is
                // the gate or the plumbing around it. Still traced, never swallowed silently.
                TraceFault("poll loop", ex);
                Interlocked.Increment(ref _consecutiveFailures);
            }
#pragma warning restore CA1031

            var interval = NextWait(_consecutiveFailures);
            try
            {
                // Cut short by a resume: the loop, not the interval, is what a pause and a resume address.
                await WaitAsync(interval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// The only way a poll starts, from the loop or from a manual refresh. Polling
    /// and publishing are one critical section so snapshots are published in the order they
    /// were taken: released between the two, a slow poll could overwrite a newer one.
    /// <para>
    /// <b>Never throws for a poll's own fault</b> (only for cancellation): a poll that threw is
    /// recorded, and once <see cref="PollFaultsBeforeSurface"/> of them ran in a row — or at once,
    /// for a manual refresh, so the relay command that asked gets an answer instead of an
    /// exception — a snapshot carrying "The gateway poll is failing: …" is published. Below that
    /// the previous snapshot stands and is what this returns.
    /// </para>
    /// </summary>
    private async Task<GatewaySnapshot> PollAndPublishAsync(bool forceAlerts, bool surfaceFaultNow, bool honourPause, CancellationToken cancellationToken)
    {
        await _pollGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The background loop's poll, paused while it queued behind another: no poll. (An explicit refresh is the operator asking, and goes ahead.)
            if (honourPause && IsPaused)
            {
                return Current;
            }

            GatewaySnapshot? snapshot;
            try
            {
                snapshot = await PollAsync(forceAlerts, cancellationToken).ConfigureAwait(false);
                _consecutivePollFaults = 0;
                lock (_gate)
                {
                    _lastGoodPoll = MonotonicStamp.Now(_time);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // A poll that throws must be recorded and shown, not allowed to end the loop or the refresh command.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                snapshot = RecordPollFault(ex, surfaceFaultNow);
            }

            if (snapshot is null)
            {
                return Current;
            }

            try
            {
                Publish(snapshot);
            }
#pragma warning disable CA1031 // Publish stores the snapshot before it raises anything; a fault after that must not look like a failed poll.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                TraceFault("publish", ex);
            }

            // After Publish, so a subscriber reading Current sees this poll. Only when due (see PollAsync), and cleared
            // first: a subscriber cannot make it fire twice.
            if (_alertCadenceDue)
            {
                _alertCadenceDue = false;
                InvokeEach(AlertCadenceElapsed, new GatewaySnapshotEventArgs(snapshot), nameof(AlertCadenceElapsed));
            }

            return snapshot;
        }
        finally
        {
            _ = _pollGate.Release();
        }
    }

    /// <summary>
    /// Counts a poll that threw and traces it (rate-limited). Returns the snapshot to publish —
    /// the last one, with <see cref="GatewaySnapshot.Detail"/> naming the fault — once it is time
    /// to tell the operator, or null while it is still only a blip. Callers must hold <c>_pollGate</c>.
    /// </summary>
    private GatewaySnapshot? RecordPollFault(Exception ex, bool surfaceNow)
    {
        _consecutivePollFaults++;
        TraceFault("poll", ex);
        Interlocked.Increment(ref _consecutiveFailures);

        if (!surfaceNow && _consecutivePollFaults < PollFaultsBeforeSurface)
        {
            return null;
        }

        var current = Current;
        return current with
        {
            // Before the first good poll there is no state to keep; "Checking…" forever is the
            // one thing this must not say.
            State = current.State == AppGatewayState.Unknown ? AppGatewayState.Degraded : current.State,
            Detail = $"The gateway poll is failing: {DescribeFault(ex)}",
            PolledAt = _time.GetUtcNow(),
            ConsecutiveFailures = Volatile.Read(ref _consecutiveFailures),
        };
    }

    /// <summary>
    /// <c>Type: message</c>, on one line, capped, with the gateway token masked should an
    /// exception message ever quote it. The text ends up on the dashboard and in the tray.
    /// </summary>
    private string DescribeFault(Exception ex)
    {
        var text = $"{ex.GetType().Name}: {ex.Message}";
        if (_services.Token.Token is { IsEmpty: false } token)
        {
            text = token.Scrub(text);
        }

        text = text.ReplaceLineEndings(" ");
        return text.Length <= 300 ? text : text[..300] + "…";
    }

    /// <summary>
    /// Writes <paramref name="ex"/> to the trace, but a fault that repeats verbatim every poll
    /// only once a minute; a different fault is written at once.
    /// </summary>
    private void TraceFault(string what, Exception ex)
    {
        var key = $"{what}|{ex.GetType().FullName}|{ex.Message}";
        lock (_faultTraceGate)
        {
            if (key == _lastTracedFault && !_lastFaultTraceAt.HasElapsed(FaultTraceInterval, _time))
            {
                return;
            }

            _lastTracedFault = key;
            _lastFaultTraceAt = MonotonicStamp.Now(_time);
        }

        Trace.TraceError($"gateway monitor: {what} failed: {ex}");
    }

    /// <summary>
    /// Takes one snapshot. Callers must hold <c>_pollGate</c>. <paramref name="forceAlerts"/>
    /// skips the <see cref="AlertInterval"/> throttle for this poll (only meaningful while the
    /// gateway answers; otherwise there is nothing to fetch).
    /// </summary>
    private async Task<GatewaySnapshot> PollAsync(bool forceAlerts, CancellationToken cancellationToken)
    {
        // Read once: the port and the client bound to it must come from the same instant, and
        // stay the same for the whole poll even if a config reload swaps them underneath.
        var endpoint = _services.Endpoint;
        var config = _services.Config.Config;

        ResetForNewEndpoint(endpoint.Port);

        // The alert cadence tick (AlertCadenceElapsed): scheduled only while someone is subscribed, raised after this poll publishes.
        if (AlertCadenceElapsed is not null && (forceAlerts || _lastAlertCadence.HasElapsed(AlertInterval, _time)))
        {
            _lastAlertCadence = MonotonicStamp.Now(_time);
            _alertCadenceDue = true;
        }

        var status = await (_detector ?? _services.InstallDetector)
            .DetectAsync(endpoint.Port, endpoint.Client, cancellationToken)
            .ConfigureAwait(false);

        // Detection already probed /health whenever it got that far. Only the states where it
        // stops early (not installed / not initialized) leave nothing to reuse, and there the
        // probe is still wanted: it drives the backoff counter and reveals a WSL relay.
        var health = status.Health
            ?? await endpoint.Client.GetHealthAsync(cancellationToken).ConfigureAwait(false);

        if (health.Status == GatewayStatus.Unreachable)
        {
            Interlocked.Increment(ref _consecutiveFailures);
        }
        else
        {
            Interlocked.Exchange(ref _consecutiveFailures, 0);
        }

        var state = Classify(status, health.Status);

        // A stopped gateway says nothing itself; its log says why the last start ended, and the disk says what the next one is up against.
        var lastFailure = state == AppGatewayState.GatewayStopped ? ReadExitReason() : null;
        var durability = ReadDurability();

        if (state is AppGatewayState.Running or AppGatewayState.Degraded or AppGatewayState.WslGatewayDetected)
        {
            // The authenticated endpoints are polled only for the gateway itself: its owner
            // checked out AND /health parsed. Anything else that answers on the port — a WSL
            // relay, another server, a gateway from outside the install directory — is read
            // through /health alone, so the bearer token never leaves for it.
            if (status.OwnerTrust == PortOwnerTrust.Gateway && health.IsOk)
            {
                if (forceAlerts || _lastAlertPoll.HasElapsed(AlertInterval, _time))
                {
                    await RefreshAlertsAsync(endpoint.Client, cancellationToken).ConfigureAwait(false);
                }

                if (_lastStatusPoll.HasElapsed(StatusInterval, _time))
                {
                    await RefreshClaudeCodeModeAsync(endpoint.Client, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                _lastAlerts = Array.Empty<GatewayAlert>();
                _lastAlertsUnavailable = DescribeUnverifiedPeer(status, health);
                _lastAlertsStatus = null;
                _lastClaudeCodeMode = null;
            }
        }
        else if (state is AppGatewayState.GatewayStopped or AppGatewayState.NotInstalled or AppGatewayState.NotInitialized)
        {
            _lastAlerts = Array.Empty<GatewayAlert>();
            _lastAlertsUnavailable = "The gateway is not answering. Alerts are unavailable.";
            _lastAlertsStatus = null;

            // Nothing is serving /status, so the runtime hook contract is unknowable and a
            // stale cached one would be a lie. config.yaml takes over as the comparison side.
            _lastClaudeCodeMode = null;
        }

        var alerts = _lastAlerts;

        // Checked every poll rather than trusted: the installer re-plants the env override
        // silently and mid-session, and catching that is the entire point of the check. The
        // check is a file stamp; the read-and-parse only happens when the stamp moved.
        var claudeSettings = ReadClaudeSettings();
        config.Guardrail.Connectors.TryGetValue(ClaudeCodeConnector, out var configuredClaudeCode);
        var drift = FailModeDrift.Evaluate(claudeSettings, _lastClaudeCodeMode, configuredClaudeCode);

        return new GatewaySnapshot
        {
            State = state,
            Detail = status.Detail,
            Install = status.State,
            WslGatewayDetected = status.WslGatewayDetected,
            PortOwner = status.PortOwner,
            Health = health.Value,
            HealthStatus = health.Status,
            PortRefused = health.Status == GatewayStatus.Unreachable &&
                          string.Equals(health.ErrorMessage, GatewayClient.RefusedMessage, StringComparison.Ordinal),
            BinaryVersion = status.BinaryVersion ?? health.Value?.Provenance?.BinaryVersion,
            PeerUnverified = status.OwnerTrust != PortOwnerTrust.Gateway,
            ApiPort = status.Port,
            CliPath = status.CliPath,
            RecentAlerts = alerts,
            AlertCount = alerts.Count,
            CriticalAlertCount = alerts.Count(IsCritical),
            AlertsUnavailable = _lastAlertsUnavailable,
            AlertsStatus = _lastAlertsStatus,
            AlertsFetchedAt = _lastAlertsFetchedAt,
            ActiveConnectors = ResolveConnectors(health.Value),
            FailModeDrift = drift,
            LastFailure = lastFailure,
            Durability = durability,
            PolledAt = _time.GetUtcNow(),
            ConsecutiveFailures = Volatile.Read(ref _consecutiveFailures),
            IsPaused = IsPaused,
        };
    }

    /// <summary>
    /// The classified end of the last start (<see cref="GatewayLogClassifier"/>). Read again only when gateway.log changed; a log that cannot be read
    /// is "no reason", never a fault in the poll.
    /// </summary>
    private GatewayExitReason? ReadExitReason()
    {
        var path = _services.Paths.GatewayLogPath;
        (DateTime WrittenUtc, long Length)? stamp;
        try
        {
            var info = new FileInfo(path);
            stamp = info.Exists ? (info.LastWriteTimeUtc, info.Length) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return _lastExit;
        }

        if (stamp is null)
        {
            _exitStamp = null;
            return _lastExit = null;
        }

        if (_exitStamp == stamp)
        {
            return _lastExit;
        }

        _exitStamp = stamp;
        return _lastExit = GatewayLogClassifier.ClassifyFile(path);
    }

    /// <summary>The durability files, read at most every <see cref="DurabilityInterval"/> (and on a manual refresh); the last answer between reads.</summary>
    private DurabilityFacts ReadDurability()
    {
        var due = Interlocked.Exchange(ref _durabilityDue, 0) != 0;
        if (_lastDurability is not null && !due && !_lastDurabilityRead.HasElapsed(DurabilityInterval, _time))
        {
            return _lastDurability;
        }

        _lastDurabilityRead = MonotonicStamp.Now(_time);
        try
        {
            return _lastDurability = DurabilityReader.Read(
                _services.Paths.DataDirectory,
                _services.Paths.HooksDirectory,
                _services.CasQuarantineRoot,
                _time.GetUtcNow());
        }
#pragma warning disable CA1031 // Evidence for a banner: a file that cannot be read leaves the last answer, it must not fault the poll.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Trace.TraceWarning($"gateway monitor: durability files could not be read: {ex.GetType().Name}: {ex.Message}");
            return _lastDurability ?? DurabilityFacts.Empty;
        }
    }

    /// <summary>
    /// Why <c>/alerts</c> is not being read when something is answering on the port: the answer is
    /// not the gateway, or is not a healthy one. Never blames the token — none was sent.
    /// </summary>
    private string DescribeUnverifiedPeer(InstallStatus status, GatewayResult<GatewayHealth> health)
    {
        if (status.OwnerTrust == PortOwnerTrust.Gateway)
        {
            return $"Alerts are unavailable: the gateway's /health did not answer as expected ({health.Status}). " +
                   "No credentials were sent.";
        }

        return $"Alerts are unavailable: {_peer.DescribeUntrusted(status.PortOwner)}. " +
               "Only /health is read, and no credentials are sent.";
    }

    /// <summary>
    /// Drops everything cached from the previous gateway when the monitored port changed
    /// since the last poll: the alert list, the hook contract and the fetch throttles all
    /// describe a different process, and pairing them with the new port's <c>/health</c>
    /// would be a lie until the 30 s cadence caught up. The very first poll (port 0 →
    /// anything) is not a change. Callers must hold <c>_pollGate</c>.
    /// </summary>
    private void ResetForNewEndpoint(int port)
    {
        var previous = _lastPolledPort;
        _lastPolledPort = port;

        if (previous == 0 || previous == port)
        {
            return;
        }

        _lastAlertPoll = MonotonicStamp.Never;
        _lastStatusPoll = MonotonicStamp.Never;
        _lastAlerts = Array.Empty<GatewayAlert>();
        _lastAlertsUnavailable = "Alerts have not been polled yet.";
        _lastAlertsStatus = null;
        _lastAlertsFetchedAt = null;
        _lastClaudeCodeMode = null;
        Interlocked.Exchange(ref _consecutiveFailures, 0);
    }

    private async Task RefreshAlertsAsync(GatewayClient gateway, CancellationToken cancellationToken)
    {
        _ = Interlocked.Increment(ref _alertsFetchCount);

        GatewayResult<IReadOnlyList<GatewayAlert>> result;
        try
        {
            result = await gateway
                .GetAlertsAsync(AlertLimit, cancellationToken)
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The snapshot must still be published: a throwing fetch is "alerts unavailable", not a frozen dashboard.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            TraceFault("alerts fetch", ex);
            _lastAlertPoll = MonotonicStamp.Now(_time);
            _lastAlerts = Array.Empty<GatewayAlert>();
            _lastAlertsUnavailable = $"Alerts could not be read: {DescribeFault(ex)}";
            _lastAlertsStatus = null;
            return;
        }

        var completedAt = _time.GetUtcNow();
        _lastAlertPoll = MonotonicStamp.Now(_time);
        _lastAlertsStatus = result.Status;

        switch (result.Status)
        {
            case GatewayStatus.Ok:
                // A fresh list that shows the same findings keeps the previous instance, so
                // "did the alerts change" is a reference comparison for every consumer that
                // keys off RecentAlerts (the Alerts panel re-projects only on a new one).
                var fresh = result.Value ?? Array.Empty<GatewayAlert>();
                if (!GatewaySnapshot.AlertsEquivalent(_lastAlerts, fresh))
                {
                    _lastAlerts = fresh;
                }

                _lastAlertsUnavailable = null;
                _lastAlertsFetchedAt = completedAt;
                break;

            // Sidecar alive, subsystem unwired. Normal on this install — informational,
            // never an error.
            case GatewayStatus.NotConnected:
                _lastAlerts = Array.Empty<GatewayAlert>();
                _lastAlertsUnavailable = "The alert subsystem is not connected on this install.";
                break;

            case GatewayStatus.Unauthorized:
                _lastAlerts = Array.Empty<GatewayAlert>();
                _lastAlertsUnavailable =
                    $"/alerts needs a bearer token. None was found via {_services.Token.VariableName}." +
                    (_services.Token.Note is { } note ? $" {note}" : string.Empty);
                break;

            default:
                _lastAlerts = Array.Empty<GatewayAlert>();
                _lastAlertsUnavailable = result.ErrorMessage ?? "Alerts could not be read.";
                break;
        }
    }

    /// <summary>
    /// Reads the claudecode hook contract from <c>/status</c>, the only surface that states
    /// what the running hook will actually do on a gateway failure.
    /// <para>
    /// Deliberately forgiving about which entry counts. <c>connector_modes</c> is preferred
    /// and matched by name; failing that the primary <c>connector_mode</c> is accepted when
    /// it names claudecode, and also when it is the only mode present — on a
    /// single-connector install 0.8.x omits the connector name, and refusing to read it
    /// there would silently disable the check on exactly the boxes it was written for.
    /// </para>
    /// <para>
    /// Any non-Ok result keeps the previous cached value: <c>/status</c> is authenticated,
    /// and a transient 401 or timeout must not flap the drift banner on and off.
    /// </para>
    /// </summary>
    private async Task RefreshClaudeCodeModeAsync(GatewayClient gateway, CancellationToken cancellationToken)
    {
        _ = Interlocked.Increment(ref _statusFetchCount);

        GatewayResult<GatewayStatusResponse> result;
        try
        {
            result = await gateway.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Same as the alerts fetch: the cached contract stands and the poll still publishes.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            TraceFault("status fetch", ex);
            _lastStatusPoll = MonotonicStamp.Now(_time);
            return;
        }

        _lastStatusPoll = MonotonicStamp.Now(_time);

        if (!result.IsOk || result.Value is not { } status)
        {
            return;
        }

        foreach (var mode in status.ConnectorModes)
        {
            if (string.Equals(mode.Connector, ClaudeCodeConnector, StringComparison.OrdinalIgnoreCase))
            {
                _lastClaudeCodeMode = mode;
                return;
            }
        }

        if (status.ConnectorMode is { } primary &&
            (string.Equals(primary.Connector, ClaudeCodeConnector, StringComparison.OrdinalIgnoreCase) ||
             status.ConnectorModes.Count <= 1))
        {
            _lastClaudeCodeMode = primary;
        }
    }

    /// <summary>
    /// Collapses install detection plus the <c>/health</c> outcome into the state the UI
    /// renders. WSL coexistence outranks everything: a healthy-looking answer from a WSL
    /// relay is exactly the case the banner exists to catch.
    /// </summary>
    private static AppGatewayState Classify(InstallStatus status, GatewayStatus healthStatus)
    {
        if (status.WslGatewayDetected)
        {
            return AppGatewayState.WslGatewayDetected;
        }

        return status.State switch
        {
            InstallState.NotInstalled => AppGatewayState.NotInstalled,
            InstallState.InstalledNotInitialized => AppGatewayState.NotInitialized,
            InstallState.GatewayStopped => AppGatewayState.GatewayStopped,
            // A clean /health from a process that is demonstrably not the gateway (or not the
            // installed one) is not "Running": it is something else answering on the port.
            InstallState.Running when healthStatus == GatewayStatus.Ok && status.OwnerTrust != PortOwnerTrust.Other =>
                AppGatewayState.Running,
            InstallState.Running => AppGatewayState.Degraded,
            _ => AppGatewayState.Unknown,
        };
    }

    private static bool IsCritical(GatewayAlert alert) =>
        string.Equals(alert.Severity, "CRITICAL", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Config is the source of truth for "which connector did the operator configure";
    /// <c>/health</c> adds the ones actually running. Both matter, so the flyout shows the
    /// union in config-first order.
    /// </summary>
    private IReadOnlyList<string> ResolveConnectors(GatewayHealth? health)
    {
        var names = new Collection<string>();
        var config = _services.Config.Config;

        Add(config.Claw.Mode);
        Add(config.Guardrail.Connector);
        foreach (var key in config.Guardrail.Connectors.Keys)
        {
            Add(key);
        }

        if (health is not null)
        {
            Add(health.Connector?.Name);
            foreach (var connector in health.Connectors)
            {
                Add(connector.Name);
            }
        }

        return names;

        void Add(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return;
            }

            var trimmed = name.Trim();
            if (!names.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(trimmed);
            }
        }
    }

    /// <summary>
    /// Returns what Claude Code's settings.json says about the fail mode, re-reading and
    /// re-parsing it only when the file's last-write time or length moved since the last
    /// clean read. The file is typically a few KB to a few tens of KB and was being read and
    /// parsed every five seconds to learn that nothing had changed.
    /// <para>
    /// The stamp is taken <i>before</i> the read, so an edit landing between the two is
    /// cached under the older stamp and picked up on the next poll — never missed. Only a
    /// clean read of an existing file is cached: an absent file, a locked or half-written
    /// one (the installer mid-rewrite) and any error path go through
    /// <see cref="ClaudeSettingsReader.Read"/> every time, exactly as before. Callers must
    /// hold <c>_pollGate</c>.
    /// </para>
    /// </summary>
    private ClaudeSettingsSnapshot ReadClaudeSettings()
    {
        var reader = _services.ClaudeSettings;

        (DateTime WrittenUtc, long Length) stamp;
        try
        {
            var info = new FileInfo(reader.SettingsPath);
            if (!info.Exists)
            {
                _settingsCache = null;
                return reader.Read();
            }

            stamp = (info.LastWriteTimeUtc, info.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _settingsCache = null;
            return reader.Read();
        }

        if (_settingsCache is { } cached && _settingsStamp == stamp)
        {
            return cached;
        }

        var fresh = reader.Read();
        if (fresh is { Exists: true, ReadError: null })
        {
            _settingsCache = fresh;
            _settingsStamp = stamp;
        }
        else
        {
            _settingsCache = null;
        }

        return fresh;
    }

    /// <summary>
    /// Stores <paramref name="snapshot"/> as <see cref="Current"/> unconditionally — so
    /// <c>RefreshAsync</c> callers and late subscribers always see the freshest data — and
    /// then raises <see cref="StateChanged"/> only if it differs materially from the last
    /// published one, and <see cref="PollCompleted"/> always. Callers must hold
    /// <c>_pollGate</c>.
    /// </summary>
    private void Publish(GatewaySnapshot snapshot)
    {
        lock (_gate)
        {
            _current = snapshot;
        }

        var changed = _lastPublished is null || !snapshot.RendersSameAs(_lastPublished);
        if (changed)
        {
            _lastPublished = snapshot;
        }

        // Stamped in publication order (callers hold the poll gate). A raise posted to the UI thread can arrive after a later one that was raised
        // inline (a pause published on the UI thread): Raise drops it then, so subscribers never end on an older snapshot (CUST-507).
        var stamp = ++_publishStamp;
        if (changed)
        {
            _lastChangedStamp = stamp;
        }

        var changedUpTo = _lastChangedStamp;

        // Nobody listening for this poll: queue nothing. This is the hidden-in-the-tray case
        // once the panels have unsubscribed, and it is what makes an idle poll cost only the
        // poll itself.
        if ((!changed || StateChanged is null) && PollCompleted is null)
        {
            return;
        }

        var context = _uiContext;
        if (context is null || context == SynchronizationContext.Current)
        {
            Raise(snapshot, stamp, changedUpTo);
            return;
        }

        context.Post(_ => Raise(snapshot, stamp, changedUpTo), null);
    }

    /// <summary>Test seam: the thread events are raised on, as <see cref="Start"/> captures it.</summary>
    internal SynchronizationContext? EventContext
    {
        set => _uiContext = value;
    }

    /// <summary>
    /// Raises one publication unless a later one was already raised. <paramref name="changedUpTo"/> is the stamp of the last material change
    /// published up to this one: when a raise of that change was dropped or is still queued, this one announces it.
    /// </summary>
    private void Raise(GatewaySnapshot snapshot, long stamp, long changedUpTo)
    {
        bool changed;
        lock (_raiseGate)
        {
            if (stamp <= _raisedStamp)
            {
                return;
            }

            _raisedStamp = stamp;
            changed = changedUpTo > _raisedChangedStamp;
            if (changed)
            {
                _raisedChangedStamp = changedUpTo;
            }
        }

        Raise(snapshot, changed);
    }

    /// <summary>
    /// Runs on the UI thread. Reads both delegates here rather than at publish time, so a
    /// panel that deactivated while the call was queued is not called into.
    /// <para>
    /// Each subscriber is called on its own: one that throws is traced and skipped, and neither
    /// the ones after it nor <see cref="PollCompleted"/> are cheated of this poll. (A plain
    /// <c>Invoke</c> stops at the first throw — and since <c>_lastPublished</c> was set before
    /// this ran, the material change it announced would never have been announced again.)
    /// </para>
    /// </summary>
    private void Raise(GatewaySnapshot snapshot, bool changed)
    {
        var args = new GatewaySnapshotEventArgs(snapshot);

        if (changed)
        {
            InvokeEach(StateChanged, args, nameof(StateChanged));
        }

        InvokeEach(PollCompleted, args, nameof(PollCompleted));
    }

    private void InvokeEach(EventHandler<GatewaySnapshotEventArgs>? handlers, GatewaySnapshotEventArgs args, string eventName)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler<GatewaySnapshotEventArgs>)handler)(this, args);
            }
#pragma warning disable CA1031 // A misbehaving subscriber must not silence the others.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                TraceFault($"{eventName} subscriber {handler.Method.DeclaringType?.Name}.{handler.Method.Name}", ex);
            }
        }
    }
}
