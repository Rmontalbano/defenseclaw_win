using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DefenseClaw.App.Services;
using DefenseClaw.Core.Audit;
using DefenseClaw.Core.Gateway.Models;
using DefenseClaw.Core.Time;
using Wpf.Ui.Controls;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// The left-click flyout, after the Mac app's menu-bar popover (<c>MenuBarPopover.swift</c>), top to bottom: the gateway header (shield, name,
/// "Gateway up · 43m up · 2 connectors", state pill); one line per connector (dot, name, mode, "N calls · N blocks"); three metric rows —
/// Hook Calls, Blocks, Findings — each a thin bar and a button that opens the dashboard on the panel that explains the number; the newest
/// unacknowledged findings; and the footer (Open Dashboard, Settings, Pause / Resume, Exit) with the version / endpoint / last-polled facts as one
/// caption line.
/// <para>
/// <b>It never changes anything on its own.</b> Where the Mac has "Ack All", this has "Review acknowledge…", which opens Alerts, where the
/// reviewed acknowledge flow already lives. The only state it touches is the app's own: Pause / Resume monitoring
/// (<see cref="GatewayMonitor.SetPaused"/>), which is local to this app and leaves the gateway alone.
/// </para>
/// <para>
/// <b>Three subscriptions, three lifetimes.</b> <see cref="GatewayMonitor.StateChanged"/> — everything that can change materially — is held for
/// the life of the process, so the flyout is right the instant it opens. Everything that costs something is held <b>only while the flyout is on
/// screen and monitoring is not paused</b> (<see cref="SetVisible"/>, driven by the window): <see cref="GatewayMonitor.PollCompleted"/> (one
/// dispatcher hop per poll; it carries the uptime and the per-connector counters), <see cref="AlertCountsService.Changed"/> (which keeps the
/// Findings row and the recent list fresh and, as the only subscriber, is what starts that service), and the read-only audit query behind Hook Calls and
/// Blocks (<see cref="ConnectorHookTotalsReader"/>: the same all-time totals, and the same one instance, as the Overview, <see cref="AppServices.HookTotals"/>;
/// the first read after launch is what starts its block catch-up, so a tray-only launch never does; cancelled the moment the flyout hides).
/// While monitoring is paused none of them runs: the flyout shows the last known numbers and says when they are from.
/// </para>
/// </summary>
public sealed partial class TrayFlyoutViewModel : ObservableObject, IDisposable
{
    /// <summary>How many of the newest unacknowledged findings the flyout lists (the Mac's <c>prefix(5)</c>).</summary>
    public const int RecentFindingLimit = 5;

    /// <summary>The audit counts are re-read at most this often while the flyout stays open; it is read once when it opens.</summary>
    private static readonly TimeSpan MetricsRefreshInterval = TimeSpan.FromSeconds(15);

    /// <summary>While the block catch-up is still running the counts are re-read at the Overview's pace (every poll), not every 15 s.</summary>
    private static readonly TimeSpan MetricsCatchUpInterval = TimeSpan.FromSeconds(2);

    /// <summary>A read that takes longer than this is abandoned: the hook totals are one covering-index count plus a bounded scan slice (5 s; see <see cref="AppServices.ReaderTimeouts"/>).</summary>
    private TimeSpan MetricsTimeout => _services.ReaderTimeouts.HookTotals;

    private readonly AppServices _services;
    private readonly Action _openDashboard;
    private readonly Action _exit;
    private readonly ConnectorHookTotalsReader _metricsReader;
    private readonly TimeProvider _time;

    private bool _visible;
    private bool _disposed;

    /// <summary>What the flyout is fed now; changed only by <see cref="SyncFeed"/>, from <see cref="_visible"/>, the pause flag and <see cref="_disposed"/>.</summary>
    private FlyoutFeed _feed;

    /// <summary>Cancelled when the flyout hides or monitoring is paused; non-null exactly while <see cref="_feed"/> is <see cref="FlyoutFeed.Live"/>.</summary>
    private CancellationTokenSource? _live;
    private Task _lastRefresh = Task.CompletedTask;

    /// <summary>The last good totals and whether the newest read failed; set only by <see cref="RefreshMetricsAsync"/>.</summary>
    private MetricsRead _metricsRead = MetricsRead.Never;
    private bool _metricsInFlight;

    /// <summary>The token of the newest audit read. A read that was cancelled (the flyout hid, monitoring paused) finishes some time later and must not clear the in-flight flag of the one that replaced it.</summary>
    private CancellationToken _metricsToken;
    private MonotonicStamp _lastMetricsRead = MonotonicStamp.Never;

    /// <summary>What the last alert-count result said, kept to word the empty list: whether there is data, and why there is none.</summary>
    private bool _alertsHaveData;
    private string? _alertsUnavailable;

    /// <summary>When a live read last completed (wall clock, for "Updated 12s ago"); null until one has.</summary>
    private DateTimeOffset? _updatedAt;

    [ObservableProperty]
    private string _stateLabel = "Checking…";

    /// <summary>The state in a sentence, for the pill's tooltip.</summary>
    [ObservableProperty]
    private string _stateDetail = string.Empty;

    /// <summary>
    /// Design-system tone key for the state pill (<c>Ok / Warn / Bad / Neutral</c>). A key rather than a brush so the dot and the pill follow a live
    /// light/dark or style switch.
    /// </summary>
    [ObservableProperty]
    private string _stateTone = "Neutral";

    /// <summary>The line under "DefenseClaw": "Gateway up · 43m up · 2 connectors", "Gateway offline", "Monitoring paused".</summary>
    [ObservableProperty]
    private string _headerCaption = string.Empty;

    /// <summary>"v0.8.10 · 127.0.0.1:18970 · polled 21:04:12": version, endpoint and last poll as the one caption line they are.</summary>
    [ObservableProperty]
    private string _factsLine = string.Empty;

    [ObservableProperty]
    private string _lastPolled = "never";

    /// <summary>
    /// The one line about fail-mode drift the operator sees before opening the dashboard. Deliberately a single sentence: the full explanation and
    /// the copyable remediation live in the Overview panel's attention list.
    /// </summary>
    [ObservableProperty]
    private string _failModeNote = string.Empty;

    [ObservableProperty]
    private bool _hasFailModeNote;

    /// <summary>"Updated just now" / "Updating…" / "Monitoring paused · counts as of 3m ago".</summary>
    [ObservableProperty]
    private string _updatedText = string.Empty;

    /// <summary>What the list says when there is nothing to list: "No unacknowledged findings", or why the count is not known.</summary>
    [ObservableProperty]
    private string _findingsEmptyText = "Reading findings…";

    [ObservableProperty]
    private bool _hasConnectors;

    /// <summary>True when the gateway has been asked and names no connector; not before the first poll, when nothing is known yet.</summary>
    [ObservableProperty]
    private bool _showNoConnectors;

    [ObservableProperty]
    private bool _hasFindings;

    /// <summary>True while monitoring is paused (the app's <c>monitoring.paused</c> setting). The Pause / Resume button and the header follow it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseText))]
    [NotifyPropertyChangedFor(nameof(PauseSymbol))]
    [NotifyPropertyChangedFor(nameof(PauseAutomationName))]
    private bool _isPaused;

    /// <summary>True while the gateway is down and a start is offered: stopped, degraded or not yet known (never for a WSL relay or a missing install).</summary>
    [ObservableProperty]
    private bool _showStartGateway;

    /// <summary>The Start gateway button's tooltip and help text: what it does, or why it is off (the installation's sentence first).</summary>
    [ObservableProperty]
    private string _startGatewayTip = string.Empty;

    private bool _startGatewayAllowed;

    public TrayFlyoutViewModel(AppServices services, Action openDashboard, Action exit)
        : this(services, openDashboard, exit, metricsReader: null, timeProvider: null)
    {
    }

    /// <param name="services">The composition the flyout reads.</param>
    /// <param name="openDashboard">Shows the dashboard (Open Dashboard).</param>
    /// <param name="exit">Quits the app for real.</param>
    /// <param name="metricsReader">The audit-count reader; the app's one shared instance (<see cref="AppServices.HookTotals"/>) when null. A test hands in one over a scratch database.</param>
    /// <param name="timeProvider">The clock for the refresh gate and "Updated …"; the system one when null.</param>
    internal TrayFlyoutViewModel(
        AppServices services,
        Action openDashboard,
        Action exit,
        ConnectorHookTotalsReader? metricsReader,
        TimeProvider? timeProvider)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _openDashboard = openDashboard ?? throw new ArgumentNullException(nameof(openDashboard));
        _exit = exit ?? throw new ArgumentNullException(nameof(exit));
        _metricsReader = metricsReader ?? services.HookTotals;
        _time = timeProvider ?? TimeProvider.System;

        Metrics = new[]
        {
            new FlyoutMetricRow("Hook Calls", "Accent", "Logs", OpenHookCallsCommand),
            new FlyoutMetricRow("Blocks", "Bad", "Audit", OpenBlocksCommand),
            new FlyoutMetricRow("Findings", "Ok", "Alerts", OpenFindingsCommand),
        };

        _services.Monitor.StateChanged += OnStateChanged;
        _services.GatewayLifecycle.OfferChanged += OnGatewayOfferChanged;

        // What is known without asking anyone: the last snapshot and the last alert counts (which may be from the dashboard's own reads).
        ApplyAlerts(_services.AlertCounts.Current, _services.AlertCounts.HasData, _services.AlertCounts.Unavailable);
        RenderMetrics();
        Apply(_services.Monitor.Current);
    }

    /// <summary>
    /// Raised when the flyout should go away because something in it opened the dashboard; the window hides itself. (Open Dashboard and Exit hide it
    /// through the actions they were given, as they always have.)
    /// </summary>
    public event EventHandler? CloseRequested;

    /// <summary>One connector per line: dot, name, mode, and what the gateway says it has done.</summary>
    public ObservableCollection<FlyoutConnectorRow> Connectors { get; } = new();

    /// <summary>Hook Calls, Blocks, Findings: in that order.</summary>
    public IReadOnlyList<FlyoutMetricRow> Metrics { get; }

    /// <summary>The newest unacknowledged findings, at most <see cref="RecentFindingLimit"/>, newest first.</summary>
    public ObservableCollection<FlyoutFindingRow> RecentFindings { get; } = new();

    public string PauseText => IsPaused ? "Resume" : "Pause";

    public string PauseAutomationName => IsPaused ? "Resume monitoring" : "Pause monitoring";

    public SymbolRegular PauseSymbol => IsPaused ? SymbolRegular.Play24 : SymbolRegular.Pause24;

    /// <summary>True while <see cref="GatewayMonitor.PollCompleted"/> is subscribed, i.e. while the flyout is showing.</summary>
    internal bool IsTrackingPolls => _feed != FlyoutFeed.Hidden;

    /// <summary>True while the live feeds (alert counts, audit query) run: the flyout is on screen and monitoring is not paused.</summary>
    internal bool IsLive => _live is not null;

    /// <summary>The audit reader, for a test to count its reads.</summary>
    internal ConnectorHookTotalsReader MetricsReader => _metricsReader;

    /// <summary>Completes when the read the flyout started last (on showing, on a resume) has finished; for tests.</summary>
    internal Task WhenRefreshedAsync() => _lastRefresh;

    /// <summary>
    /// Called by the flyout window (UI thread) when it is shown or hidden. Showing subscribes to <see cref="GatewayMonitor.PollCompleted"/>, re-reads
    /// <see cref="GatewayMonitor.Current"/> — which also catches up with the polls that went by while hidden — and, unless monitoring is paused, starts the
    /// live feeds; hiding drops every one of them (and stops a read in flight) so a flyout nobody is looking at costs nothing.
    /// </summary>
    public void SetVisible(bool visible)
    {
        if (_disposed)
        {
            return;
        }

        _visible = visible;

        // Apply moves the feed itself (after the header is drawn, as before); hiding has nothing to draw.
        if (visible)
        {
            Apply(_services.Monitor.Current);
        }
        else
        {
            SyncFeed();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _visible = false;
        SyncFeed();
        _services.Monitor.StateChanged -= OnStateChanged;
        _services.Monitor.PollCompleted -= OnPollCompleted;
        _services.GatewayLifecycle.OfferChanged -= OnGatewayOfferChanged;
    }

    // ------------------------------------------------------------------ commands

    [RelayCommand]
    private void OpenDashboard() => _openDashboard();

    /// <summary>The gear: the dashboard, on its Settings page.</summary>
    /// <summary>
    /// Start gateway: the shared path (<see cref="GatewayLifecycle"/>: the gate, the review, the run, the poll). The flyout goes away first so the
    /// review is the only thing on screen: it hides on losing focus anyway, and a dialog owned by a hidden window would not be seen.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanStartGateway))]
    private async Task StartGateway()
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
        await _services.GatewayLifecycle.RunAsync(GatewayAction.Start).ConfigureAwait(true);
    }

    private bool CanStartGateway() => _startGatewayAllowed;

    private void OnGatewayOfferChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            ApplyStartOffer(_services.GatewayLifecycle.Snapshot);
        }
    }

    private void ApplyStartOffer(GatewaySnapshot snapshot)
    {
        var offer = GatewayLifecycle.StartOffer(snapshot, _services.Installation);
        var allowed = offer.Enabled && !_services.GatewayLifecycle.IsRunning;
        ShowStartGateway = offer.Visible;
        StartGatewayTip = offer.Tip;
        if (allowed != _startGatewayAllowed)
        {
            _startGatewayAllowed = allowed;
            StartGatewayCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand]
    private void OpenSettings() => Navigate("settings", null);

    [RelayCommand]
    private void Exit() => _exit();

    [RelayCommand]
    private void OpenHookCalls() => Navigate("logs", new LogsPreset("hooks"));

    [RelayCommand]
    private void OpenBlocks() => Navigate("audit", new AuditPreset("blocks"));

    [RelayCommand]
    private void OpenFindings() => Navigate("alerts", new AlertsFilter(Kind: AlertsFilter.KindAll));

    /// <summary>
    /// "Review acknowledge…": the Mac's "Ack All" turned into a review. The flyout never acknowledges anything; Alerts is where the operator sees the
    /// findings, and where the acknowledge goes through the reviewed command flow.
    /// </summary>
    [RelayCommand]
    private void ReviewAcknowledge() => Navigate("alerts", new AlertsFilter());

    /// <summary>
    /// Pauses monitoring, or resumes it: the app-local switch (<see cref="GatewayMonitor.SetPaused"/>), never the gateway. The flyout follows at once
    /// rather than waiting for the snapshot the monitor publishes: pausing stops the live feeds, resuming starts them and the monitor polls immediately.
    /// </summary>
    [RelayCommand]
    private void TogglePause()
    {
        var wasPaused = _services.Monitor.IsPaused;
        var saved = _services.Monitor.SetPaused(!wasPaused);

        Apply(_services.Monitor.Current);

        if (!saved && _services.Monitor.IsPaused == wasPaused)
        {
            UpdatedText = "Could not change monitoring: the settings file is unreadable.";
        }
    }

    private void Navigate(string panelId, object? payload)
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
        _services.Navigation.Request(panelId, payload);
    }

    // ------------------------------------------------------------------ the snapshot

    private void OnStateChanged(object? sender, GatewaySnapshotEventArgs e) => Apply(e.Snapshot);

    /// <summary>
    /// While visible: the poll stream, for what StateChanged does not carry — the uptime, the per-connector counters, "polled at" — and the pace of the
    /// audit re-read.
    /// </summary>
    private void OnPollCompleted(object? sender, GatewaySnapshotEventArgs e)
    {
        Apply(e.Snapshot);

        var catchingUp = _metricsRead.LastGood is { Status: ConnectorHookTotalsStatus.Ok, BlocksComplete: false };
        if (_live is { } live && !_metricsInFlight && _lastMetricsRead.HasElapsed(catchingUp ? MetricsCatchUpInterval : MetricsRefreshInterval, _time))
        {
            _lastRefresh = RefreshMetricsAsync(live.Token);
        }
    }

    private static string FormatPolledAt(DateTimeOffset polledAt) =>
        polledAt == DateTimeOffset.MinValue
            ? "never"
            : polledAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture);

    /// <summary>Shows <paramref name="snapshot"/>: the header, the connectors, the facts line. Internal so a test can hand it a snapshot it built.</summary>
    internal void Apply(GatewaySnapshot snapshot)
    {
        // The pause flag is the setting, which is ahead of the snapshot the monitor publishes for it; what is shown follows the flag.
        var paused = _services.Monitor.IsPaused;
        var view = snapshot.IsPaused == paused ? snapshot : snapshot with { IsPaused = paused };

        StateLabel = paused ? "Paused" : view.StateLabel;
        StateDetail = paused
            ? "Monitoring is paused. Nothing polls the gateway or reads audit. The gateway is not affected."
            : view.Detail + (DurabilityAttention.StoppedSentence(view) is { Length: > 0 } why ? " " + why : string.Empty);
        StateTone = GatewayPresentation.StateTone(view);
        ApplyStartOffer(view);
        HeaderCaption = paused ? GatewaySnapshot.PausedLabel : Caption(view);

        LastPolled = FormatPolledAt(view.PolledAt);
        var version = string.IsNullOrWhiteSpace(view.BinaryVersion)
            ? "version unknown"
            : view.PeerUnverified ? $"v{view.BinaryVersion} (unverified)" : $"v{view.BinaryVersion}";
        var port = view.ApiPort > 0 ? view.ApiPort : _services.ApiPort;
        FactsLine = $"{version} · 127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)} · polled {LastPolled}";

        // An agent whose hooks fail closed while the gateway is down is blocked on every action (CUST-352): the one thing worth a line here.
        var blocked = DurabilityAttention.BlockedNote(view);
        if (view.FailModeDrift is { } drift)
        {
            FailModeNote =
                (blocked.Length > 0 ? $"⚠ {blocked}. " : string.Empty) +
                $"⚠ settings.json forces fail-{drift.EnvFailMode}, {drift.GatewaySource} says " +
                $"{drift.GatewayFailMode}. Open the dashboard.";
            HasFailModeNote = true;
        }
        else if (blocked.Length > 0)
        {
            FailModeNote = $"⚠ {blocked}. Start the gateway or switch to fail open in the dashboard.";
            HasFailModeNote = true;
        }
        else
        {
            FailModeNote = string.Empty;
            HasFailModeNote = false;
        }

        ApplyConnectors(view);

        IsPaused = paused;
        SyncFeed();
        RenderFindingsEmpty();
        RenderUpdated();
    }

    /// <summary>
    /// The Mac's "Gateway up · 4d up · 2 connector(s)" while the gateway answers; "Gateway offline" when it does not; otherwise the sentence the status
    /// strip shows for the state (not installed, WSL relay, waiting for the first poll).
    /// </summary>
    private static string Caption(GatewaySnapshot snapshot)
    {
        if (snapshot.IsRunning)
        {
            var parts = new List<string> { "Gateway up" };
            if (snapshot.Health is { UptimeMs: > 0 } health)
            {
                parts.Add(TrayFlyoutText.Uptime(health.UptimeMs));
            }

            var count = snapshot.ActiveConnectors.Count;
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{count} connector{(count == 1 ? string.Empty : "s")}"));
            return string.Join(" · ", parts);
        }

        if (snapshot.State == AppGatewayState.GatewayStopped)
        {
            return "Gateway offline";
        }

        return string.IsNullOrWhiteSpace(snapshot.Detail) ? snapshot.StateLabel : snapshot.Detail;
    }

    private void ApplyConnectors(GatewaySnapshot snapshot)
    {
        var names = snapshot.ActiveConnectors;

        // The same connectors in the same order (the normal poll): the rows stay and only their numbers move, so nothing under the pointer is rebuilt.
        var same = Connectors.Count == names.Count;
        for (var i = 0; same && i < names.Count; i++)
        {
            same = string.Equals(Connectors[i].Name, names[i], StringComparison.OrdinalIgnoreCase);
        }

        if (!same)
        {
            Connectors.Clear();
            foreach (var name in names)
            {
                Connectors.Add(new FlyoutConnectorRow(name));
            }
        }

        var configured = _services.Config.Config.Guardrail.Connectors;
        for (var i = 0; i < names.Count; i++)
        {
            var row = Connectors[i];
            var live = FindLive(snapshot.Health, row.Name);
            var mode = configured.TryGetValue(row.Name, out var settings) && !string.IsNullOrWhiteSpace(settings.Mode)
                ? settings.Mode.Trim()
                : string.Empty;

            row.Mode = mode;
            if (live is not null)
            {
                row.Tone = TrayFlyoutText.ConnectorTone(live.State);
                row.Counts = string.Create(
                    CultureInfo.CurrentCulture,
                    $"{live.Requests:N0} calls · {live.ToolBlocks + live.SubprocessBlocks:N0} blocks");
            }
            else
            {
                // Say what is missing rather than a zero that would read as "nothing happened".
                row.Tone = "Neutral";
                row.Counts = snapshot.Health is null ? "no live counters" : "not running";
            }

            row.AutomationName = mode.Length > 0 ? $"{row.Name}, {mode}, {row.Counts}" : $"{row.Name}, {row.Counts}";
        }

        HasConnectors = names.Count > 0;
        ShowNoConnectors = names.Count == 0 && snapshot.State != AppGatewayState.Unknown;
    }

    private static ConnectorStatus? FindLive(GatewayHealth? health, string name)
    {
        if (health is null)
        {
            return null;
        }

        foreach (var connector in health.Connectors)
        {
            if (string.Equals(connector.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return connector;
            }
        }

        // A gateway that reports only the singular connector object.
        return health.Connector is { } primary && string.Equals(primary.Name, name, StringComparison.OrdinalIgnoreCase) ? primary : null;
    }

    // ------------------------------------------------------------------ the live feeds

    /// <summary>
    /// The one place the feed moves: <see cref="FlyoutFeed.Hidden"/> holds nothing; <see cref="FlyoutFeed.Paused"/> (on screen, monitoring paused)
    /// holds the poll stream only; <see cref="FlyoutFeed.Live"/> holds the poll stream and the live feeds.
    /// </summary>
    private void SyncFeed()
    {
        var wanted = !_visible || _disposed
            ? FlyoutFeed.Hidden
            : _services.Monitor.IsPaused ? FlyoutFeed.Paused : FlyoutFeed.Live;
        var was = _feed;
        if (wanted == was)
        {
            return;
        }

        _feed = wanted;
        if (was == FlyoutFeed.Hidden)
        {
            _services.Monitor.PollCompleted += OnPollCompleted;
        }
        else if (wanted == FlyoutFeed.Hidden)
        {
            _services.Monitor.PollCompleted -= OnPollCompleted;
        }

        if (was == FlyoutFeed.Live)
        {
            StopLive();
        }
        else if (wanted == FlyoutFeed.Live)
        {
            StartLive();
        }
    }

    private void StartLive()
    {
        var live = new CancellationTokenSource();
        _live = live;

        // Subscribing to the counts starts that service, which reads once at once; if the dashboard already has it running, ask it for a fresh read
        // instead, so the flyout never opens on numbers from half a minute ago.
        var alreadyRunning = _services.AlertCounts.IsRunning;
        _services.AlertCounts.Changed += OnAlertCountsChanged;
        _services.ConnectorScope.Changed += OnScopeChanged;
        RenderMetrics();
        ApplyAlerts(_services.AlertCounts.Current, _services.AlertCounts.HasData, _services.AlertCounts.Unavailable);

        _lastRefresh = RefreshLiveAsync(live.Token, refreshAlerts: alreadyRunning);
    }

    private void StopLive()
    {
        if (_live is not { } live)
        {
            return;
        }

        _live = null;
        _services.AlertCounts.Changed -= OnAlertCountsChanged;
        _services.ConnectorScope.Changed -= OnScopeChanged;

        // The read in flight is abandoned (its result is dropped), so it no longer blocks the next session's read; see _metricsToken.
        _metricsInFlight = false;
        live.Cancel();
        live.Dispose();
    }

    private async Task RefreshLiveAsync(CancellationToken token, bool refreshAlerts)
    {
        var metrics = RefreshMetricsAsync(token);
        var alerts = refreshAlerts ? RefreshAlertsAsync(token) : Task.CompletedTask;
        await Task.WhenAll(metrics, alerts).ConfigureAwait(true);
    }

    private async Task RefreshAlertsAsync(CancellationToken token)
    {
        try
        {
            await _services.AlertCounts.RefreshAsync(token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!token.IsCancellationRequested)
        {
            var hasData = _services.AlertCounts.HasData;
            var unavailable = _services.AlertCounts.Unavailable;
            ApplyAlerts(_services.AlertCounts.Current, hasData, unavailable);
            MarkAlertsUpdated(hasData, unavailable);
        }
    }

    private void OnAlertCountsChanged(object? sender, AlertCountsChangedEventArgs e)
    {
        var hasData = _services.AlertCounts.HasData;
        ApplyAlerts(e.Counts, hasData, e.Unavailable);
        MarkAlertsUpdated(hasData, e.Unavailable);
    }

    /// <summary>
    /// Stamps "Updated" unless the read failed and older counts stay on screen (the row then says "last read"): those are not new. A failure with
    /// nothing kept is stamped as before; its row says "unavailable".
    /// </summary>
    private void MarkAlertsUpdated(bool hasData, string? unavailable)
    {
        if (unavailable is null || !hasData)
        {
            MarkUpdated();
        }
    }

    /// <summary>The shared connector scope moved: the same totals, a different slice of them. No read.</summary>
    private void OnScopeChanged(object? sender, EventArgs e) => RenderMetrics();

    private async Task RefreshMetricsAsync(CancellationToken token)
    {
        if (_metricsInFlight)
        {
            return;
        }

        _metricsInFlight = true;
        _metricsToken = token;
        _lastMetricsRead = MonotonicStamp.Now(_time);

        bool succeeded;
        try
        {
            var result = await _metricsReader.ReadAsync(MetricsTimeout, token).ConfigureAwait(true);
            if (token.IsCancellationRequested)
            {
                return;
            }

            _metricsRead = new MetricsRead(result, Failure: null);
            succeeded = true;
        }
        catch (OperationCanceledException)
        {
            return;
        }
#pragma warning disable CA1031 // A database that cannot be read this time (locked, timed out) is "unavailable" on the flyout, never a crash.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // A read abandoned when the flyout hid or monitoring paused can still fail some other way on its way out; it is not the
            // newer session's answer and must not overwrite it.
            if (token.IsCancellationRequested)
            {
                return;
            }

            _metricsRead = _metricsRead with { Failure = ex.Message };
            succeeded = false;
            Trace.TraceWarning($"tray flyout: the audit counts could not be read: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (_metricsToken == token)
            {
                _metricsInFlight = false;
            }
        }

        RenderMetrics();

        // A failed read that leaves older numbers on screen does not stamp them "Updated just now": the stamp stays at the read they came
        // from, and the rows say "last read". With no numbers to keep, the rows say "unavailable" and the attempt is stamped, as before.
        if (succeeded || _metricsRead.LastGood is not { Status: ConnectorHookTotalsStatus.Ok })
        {
            MarkUpdated();
        }
    }

    private void MarkUpdated()
    {
        _updatedAt = _time.GetUtcNow();
        RenderUpdated();
    }

    // ------------------------------------------------------------------ rendering the numbers

    /// <summary>
    /// Hook Calls and Blocks from the last totals read (or "—" before there is one): the Overview's numbers for the Overview's scope, the whole
    /// fleet unless the shared connector scope narrows it. Blocks carry a "+" and the catch-up percentage until the tally has covered every row.
    /// </summary>
    private void RenderMetrics()
    {
        var hooks = Metrics[0];
        var blocks = Metrics[1];

        if (_metricsRead.LastGood is { Status: ConnectorHookTotalsStatus.Ok } metrics)
        {
            var scope = _services.ConnectorScope.Current;
            var counts = scope is null ? metrics.Fleet : metrics.For(scope);
            var where = (scope is null ? "all time" : $"all time · {scope}") + (_metricsRead.Failure is null ? string.Empty : " (last read)");
            var calls = (int)Math.Min(counts.Calls, int.MaxValue);
            var blocked = (int)Math.Min(counts.Blocks, int.MaxValue);

            hooks.Value = counts.Calls.ToString("N0", CultureInfo.CurrentCulture) + (metrics.CallsComplete ? string.Empty : "+");
            hooks.ValueTone = counts.Calls > 0 ? "Primary" : "Neutral";
            hooks.Detail = where;
            hooks.SetProgress(TrayFlyoutText.ActivityProgress(calls), calls);

            blocks.Value = counts.Blocks.ToString("N0", CultureInfo.CurrentCulture) + (metrics.BlocksComplete ? string.Empty : "+");
            blocks.ValueTone = counts.Blocks > 0 ? "Bad" : "Neutral";
            blocks.Detail = metrics.BlocksComplete
                ? $"{where} · {TrayFlyoutText.BlockRate(blocked, calls)}"
                : $"counting… {(metrics.HookRows <= 0 ? 0 : (int)Math.Min(99, 100 * metrics.BlocksScanned / metrics.HookRows)).ToString(CultureInfo.InvariantCulture)}%";
            blocks.SetProgress(TrayFlyoutText.BlockProgress(blocked, calls), blocked);
        }
        else
        {
            var noDatabase = _metricsRead.LastGood is { Status: ConnectorHookTotalsStatus.NoDatabase };
            var why = _metricsRead.Failure is not null ? "audit database unavailable" : noDatabase ? "no audit database yet" : "all time";
            var value = noDatabase ? "0" : "—";
            hooks.Value = value;
            hooks.ValueTone = "Neutral";
            hooks.Detail = why;
            hooks.SetProgress(0, 0);

            blocks.Value = value;
            blocks.ValueTone = "Neutral";
            blocks.Detail = why;
            blocks.SetProgress(0, 0);
        }

        hooks.Describe();
        blocks.Describe();
    }

    /// <summary>The Findings row and the recent list, from the alert counts (the same definition as the sidebar badge and the tray).</summary>
    private void ApplyAlerts(AlertCounts counts, bool hasData, string? unavailable)
    {
        _alertsHaveData = hasData;
        _alertsUnavailable = unavailable;

        var row = Metrics[2];
        var total = counts.Total;
        if (!hasData)
        {
            row.Value = "—";
            row.ValueTone = "Neutral";
            row.BarTone = "Ok";
            row.Detail = unavailable is null ? "unacknowledged" : "unavailable";
            row.SetProgress(0, 0);
        }
        else
        {
            // A count at the window's cap is "500+", as the badge says it.
            row.Value = counts.HasMore
                ? total.ToString("N0", CultureInfo.CurrentCulture) + "+"
                : total.ToString("N0", CultureInfo.CurrentCulture);
            row.ValueTone = total > 0 ? "Warn" : "Neutral";
            row.BarTone = total > 0 ? "Warn" : "Ok";
            row.Detail = unavailable is null ? "unacknowledged" : "unacknowledged (last read)";
            row.SetProgress(TrayFlyoutText.FindingsProgress(total), total);
        }

        row.Describe();
        RenderFindingsEmpty();
        SyncFindings(counts);
    }

    /// <summary>What the findings list says when it is empty: nothing waiting, not read yet (or not read because monitoring is paused), or unreadable.</summary>
    private void RenderFindingsEmpty() =>
        FindingsEmptyText = _alertsHaveData
            ? "No unacknowledged findings"
            : _alertsUnavailable is not null
                ? "Unacknowledged findings are unavailable"
                : _services.Monitor.IsPaused ? "Monitoring is paused. Findings have not been read." : "Reading findings…";

    /// <summary>Replaces the list only when what it shows changed (an id, or how long ago it reads), so a poll does not rebuild rows under the pointer.</summary>
    private void SyncFindings(AlertCounts counts)
    {
        var now = _time.GetUtcNow();
        var wanted = counts.Newest.Take(RecentFindingLimit).ToList();

        var same = RecentFindings.Count == wanted.Count;
        for (var i = 0; same && i < wanted.Count; i++)
        {
            same = string.Equals(RecentFindings[i].Id, wanted[i].Id, StringComparison.Ordinal) &&
                   string.Equals(RecentFindings[i].When, TrayFlyoutText.Relative(wanted[i].Timestamp, now), StringComparison.Ordinal);
        }

        if (!same)
        {
            RecentFindings.Clear();
            foreach (var item in wanted)
            {
                RecentFindings.Add(new FlyoutFindingRow(
                    item.Id,
                    string.IsNullOrWhiteSpace(item.Action) ? "finding" : item.Action,
                    TrayFlyoutText.SeverityTone(item.Severity),
                    TrayFlyoutText.SeverityWord(item.Severity),
                    TrayFlyoutText.Relative(item.Timestamp, now),
                    item.Target ?? string.Empty,
                    OpenFindingsCommand));
            }
        }

        HasFindings = RecentFindings.Count > 0;
    }

    /// <summary>"Updated 12s ago" while live; while paused, how old the numbers are.</summary>
    private void RenderUpdated()
    {
        var now = _time.GetUtcNow();
        if (IsPaused || _services.Monitor.IsPaused)
        {
            UpdatedText = _updatedAt is { } at
                ? $"{GatewaySnapshot.PausedLabel} · counts as of {TrayFlyoutText.Relative(at, now)}"
                : $"{GatewaySnapshot.PausedLabel} · no counts read";
            return;
        }

        UpdatedText = _updatedAt is { } updated ? $"Updated {TrayFlyoutText.Relative(updated, now)}" : _live is null ? string.Empty : "Updating…";
    }

    /// <summary>What the flyout is fed: nothing (off screen or disposed), the poll stream (on screen, monitoring paused), or everything.</summary>
    private enum FlyoutFeed
    {
        Hidden,
        Paused,
        Live,
    }

    /// <summary>The audit totals as last read: the last good answer (null before one), and why the newest read failed (null when it did not).</summary>
    private sealed record MetricsRead(ConnectorHookTotals? LastGood, string? Failure)
    {
        public static MetricsRead Never { get; } = new(null, null);
    }
}
