using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DefenseClaw.App.Services;
using DefenseClaw.Core.Audit;
using DefenseClaw.Core.Logs;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// The Logs panel: four streams behind one list - <c>gateway.log</c> and <c>watchdog.log</c> (live tails) and the canonical
/// <b>Verdicts</b> and <b>Events</b> streams read from <c>audit.db</c> - with the Mac's presets, severity floor, action and event
/// filters, "N shown · N matching · N total" and adjacent-duplicate collapse.
/// <para>
/// <b>The 0.8.7 sidecar writes bare lines.</b> There is no timestamp and no level on almost every line - just <c>[component] message</c>
/// (plus a box-drawing banner at startup), so <see cref="LogLine.Component"/> is the axis worth filtering on, and a row's severity comes from
/// the words in it (error, warn …), as on the Mac.
/// </para>
/// <para>
/// <b>Lifecycle of the file streams.</b> <see cref="AppServices.GatewayLog"/> and <see cref="AppServices.WatchdogLog"/> are constructed with
/// <c>StartAtEnd: false</c> (skipping synchronous file opens at startup) and deliberately not started - this panel owns them. On first load it seeds each tailer from the
/// tail of its file with <see cref="LogTailer.SeedFromTail"/> (the last 512 KB / 5,000 lines, as the TUI does; if an existing file is momentarily unreadable, the first live read still seeds from its tail rather than byte 0), then starts live watching on both so
/// switching the source is instant. Both <see cref="LogTailer.LinesReceived"/> and <see cref="LogTailer.Truncated"/> fire on a background
/// thread, so every handler marshals through <see cref="Application.Current"/>'s dispatcher. So do <see cref="LogTailer.TailFaulted"/> and
/// <see cref="LogTailer.TailRecovered"/>: a tail that hit an error keeps retrying by itself, and while it does the panel says so in a
/// "Log tail paused" banner rather than looking like a quiet gateway.
/// </para>
/// <para>
/// <b>Buffering never stops; projecting does.</b> The tailers run for the life of the process so no line is ever lost, and every arriving line
/// goes into its source's buffer whether or not the panel is on screen. What is deferred while the panel is inactive (see the activation
/// contract on <see cref="PanelViewModelBase"/>) is the <i>projection</i> - the filtering, collapsing and adding to
/// <see cref="DisplayedLines"/>, which on a chatty gateway is a batch of list inserts several times a second. The panel is marked stale
/// instead, and <see cref="OnActivated"/> re-projects the buffer once, so what is seen on return is exactly what a panel that had been live all
/// along would show. The buffer's own trim (<see cref="MaxBufferedLines"/>) is unchanged and bounds that catch-up.
/// </para>
/// <para>
/// <b>The database streams are read only while the panel is on screen.</b> Verdicts and Events are the newest 1,000 canonical events from
/// <see cref="EventStreamReader"/> (read-only, off the UI thread, interrupted when the operator leaves or switches stream). They are read when
/// the panel is activated on one, when one is switched to, on Reload, and then every <see cref="StructuredPollInterval"/> while it stays on
/// screen; a poll that finds the same rows changes nothing, so the selection and the scroll position survive. Events leave out the
/// <c>telemetry.ingest</c> bucket (most of the table) unless asked. The Windows build has no separate OTel stream: the Events stream is
/// every canonical event, which is what the Mac's OTel stream holds - and, narrowed to the actionable rows by default, what the 0.8.10 TUI's
/// Alerts panel shows of the v8 history (see <c>LogsPanelViewModel.Actionable.cs</c>, CUST-262).
/// </para>
/// <para>
/// <b>Redaction.</b> Every line and event shown or copied is masked by <see cref="DisplayRedaction"/> before it is cut; there is no switch.
/// </para>
/// <para>
/// <b>The presets are the TUI's (CUST-263).</b> No Noise drops the heartbeat lines and then the lines marked quiet (<c>" info "</c>, <c>severity=low</c>, ...) that say
/// nothing actionable, exactly as the 0.8.10 TUI's Logs panel does (<see cref="LogPresets"/>, <see cref="DefenseClaw.Core.Audit.LogSignalRule"/>) - on the Events
/// stream only the heartbeat half, because the quiet rows there belong to the "Actionable only" switch. An event's inspector lists the TUI's labelled
/// fields (<see cref="LogEntry.Fields"/>), and the keys and the pause count are in <c>LogsPanelViewModel.Keys.cs</c>.
/// </para>
/// </summary>
public sealed partial class LogsPanelViewModel : PanelViewModelBase, IAcceptsNavigation
{
    /// <summary>The source names, as the segmented control's values.</summary>
    public const string GatewaySource = "Gateway";

    public const string VerdictsSource = "Verdicts";

    public const string EventsSource = "Events";

    public const string WatchdogSource = "Watchdog";

    /// <summary>How often a database stream is re-read while it is on screen.</summary>
    public static readonly TimeSpan StructuredPollInterval = TimeSpan.FromSeconds(5);

    private const int MaxBufferedLines = 5000;
    private const string NoComponentLabel = "(no component)";

    private readonly SourceState _gateway;
    private readonly SourceState _watchdog;
    private readonly StructuredState _verdicts = new(VerdictsSource, EventStreamKind.Verdicts);
    private readonly StructuredState _events = new(EventsSource, EventStreamKind.Events);
    private List<LogEntry> _selectedEntries = new();
    private EventStreamReader? _reader;
    private CancellationTokenSource? _loadCts;
    private StreamPhase _streamPhase;
    private DispatcherTimer? _pollTimer;
    private int _matching;
    private int _suspend;

    /// <summary>
    /// True once <see cref="InitializeAsync"/> has seeded both buffers and attached the handlers, on the UI thread. Until then the buffers are
    /// still being filled on a background thread, so <see cref="OnActivated"/> (which may run first on the very first visit) must not read them.
    /// </summary>
    private bool _seeded;

    /// <summary>True while the background seed is running: nothing may project the buffers then (see <see cref="Reproject"/>).</summary>
    private bool _seeding;

    /// <summary>
    /// True when lines arrived, or a rotation cleared the buffer, while the panel was inactive and <see cref="DisplayedLines"/> therefore no
    /// longer mirrors the buffer. Cleared by the next projection.
    /// </summary>
    private bool _projectionStale;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFileSource))]
    [NotifyPropertyChangedFor(nameof(IsStructuredSource))]
    [NotifyPropertyChangedFor(nameof(IsVerdictsSource))]
    [NotifyPropertyChangedFor(nameof(IsEventsSource))]
    [NotifyPropertyChangedFor(nameof(ShowsInventoryDiagnosticsSwitch))]
    [NotifyCanExecuteChangedFor(nameof(ClearCommand))]
    private string _activeSource = GatewaySource;

    [ObservableProperty]
    private string _filterText = string.Empty;

    [ObservableProperty]
    private bool _autoScroll = true;

    /// <summary>The preset (see <see cref="LogPresets.Names"/>); "no-noise", as on the Mac, until the operator or a navigation request says otherwise.</summary>
    [ObservableProperty]
    private string _selectedPreset = LogPresets.NoNoise;

    [ObservableProperty]
    private string _selectedSeverity = LogPresets.AnySeverity;

    [ObservableProperty]
    private string _selectedAction = "all";

    [ObservableProperty]
    private string _selectedEvent = "all";

    /// <summary>Events only: include the <c>telemetry.ingest</c> bucket, which is hidden by default (it is most of the table).</summary>
    [ObservableProperty]
    private bool _includeTelemetry;

    [ObservableProperty]
    private string _statusPath = string.Empty;

    /// <summary>"N shown · N matching · N total", the Mac's count line.</summary>
    [ObservableProperty]
    private string _statusLineCount = string.Empty;

    [ObservableProperty]
    private string _liveStateText = "live";

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private string _emptyTitle = string.Empty;

    [ObservableProperty]
    private string _emptyDetail = string.Empty;

    [ObservableProperty]
    private bool _showRotationNotice;

    [ObservableProperty]
    private string _rotationNoticeText = string.Empty;

    [ObservableProperty]
    private bool _showTailFault;

    [ObservableProperty]
    private string _tailFaultText = string.Empty;

    /// <summary>True while a database stream is being read and nothing is on screen yet.</summary>
    [ObservableProperty]
    private bool _isLoading;

    /// <summary>True while a database stream could not be read: <see cref="StreamNoticeText"/> says why.</summary>
    [ObservableProperty]
    private bool _showStreamNotice;

    [ObservableProperty]
    private string _streamNoticeText = string.Empty;

    public LogsPanelViewModel(AppServices services)
        : base(services)
    {
        _gateway = new SourceState("Gateway", Services.GatewayLog, Services.Paths.GatewayLogPath);
        _watchdog = new SourceState("Watchdog", Services.WatchdogLog, Services.Paths.WatchdogLogPath);
    }

    public override string Title => "Logs";

    public override string Description => "gateway.log and watchdog.log tails, and the Verdicts and Events streams from audit.db, with presets and filters.";

    /// <summary>The preset menu.</summary>
    public IReadOnlyList<string> Presets => LogPresets.Names;

    public IReadOnlyList<string> SeverityOptions => LogPresets.SeverityOptions;

    public IReadOnlyList<string> ActionOptions => LogPresets.ActionOptions;

    public IReadOnlyList<string> EventOptions => LogPresets.EventOptions;

    /// <summary>True on <c>gateway.log</c> / <c>watchdog.log</c>, which have a component checklist and can be cleared.</summary>
    public bool IsFileSource => !IsStructuredSource;

    /// <summary>True on Verdicts and Events, which are read from the database.</summary>
    public bool IsStructuredSource => ActiveSource is VerdictsSource or EventsSource;

    /// <summary>True on Verdicts, which alone has the "Judge responses" button (the TUI's <c>J</c>).</summary>
    public bool IsVerdictsSource => ActiveSource == VerdictsSource;

    /// <summary>Opens the judge responses window; a test replaces it so no window is made.</summary>
    internal Action? JudgeHistoryOpener { get; set; }

    /// <summary>Opens the redaction policy window (CUST-295); a test replaces it so no window is made.</summary>
    internal Action? RedactionOpener { get; set; }

    /// <summary>The "Redaction policy" button: shown only while the connected runtime has <c>setup redaction</c>, hidden entirely on 0.8.10.</summary>
    public bool HasRedactionEntry => Services.Runtime.Check(DefenseClaw.Core.Runtime.RuntimeCapability.RedactionAdvanced).IsAvailable;

    private void OnRuntimeChanged(object? sender, EventArgs e) => RaiseRedactionEntry();

    private void RaiseRedactionEntry()
    {
        OnPropertyChanged(nameof(HasRedactionEntry));
        OpenRedactionCommand.NotifyCanExecuteChanged();
    }

    /// <summary>True on Events, which alone has the telemetry switch.</summary>
    public bool IsEventsSource => ActiveSource == EventsSource;

    /// <summary>Components observed in the active log file's buffer, plus "(no component)".</summary>
    public ObservableCollection<ComponentFilterOption> ComponentFilters { get; } = new();

    /// <summary>
    /// The filtered view bound to the list - what survives the filters, with adjacent duplicates folded into one row. Bounded to
    /// <see cref="MaxBufferedLines"/>; a batch that overflows it is trimmed in one operation (see
    /// <see cref="BatchObservableCollection{T}.AppendCapped"/>), not one row at a time.
    /// </summary>
    public BatchObservableCollection<LogEntry> DisplayedLines { get; } = new();

    /// <summary>The reader behind Verdicts and Events; made on first use from the audit database path. A test points it at a fixture.</summary>
    internal EventStreamReader StreamReader
    {
        get => _reader ??= new EventStreamReader(Services.Paths.AuditDatabasePath, probe: Services.AuditChanges);
        set => _reader = value;
    }

    public override async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        _seeding = true;
        try
        {
            await Task.Run(() => SeedSource(_gateway), cancellationToken).ConfigureAwait(true);
            await Task.Run(() => SeedSource(_watchdog), cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            _seeding = false;
        }

        AttachHandlers(_gateway);
        AttachHandlers(_watchdog);

        // Both tailers stay live regardless of which source is on screen, so flipping the
        // toggle never has to wait on a fresh watcher to spin up.
        _gateway.Tailer.StartWatching();
        _watchdog.Tailer.StartWatching();

        RebuildComponentFilters();
        ApplyFilters();

        // Last, and on the UI thread with nothing awaited since the handlers were attached:
        // from here on the buffers are only touched from the UI thread, so OnActivated may
        // read them.
        _seeded = true;

        if (IsActive)
        {
            _isPanelActive = true;
            _ = DrainPendingLines(_gateway);
            _ = DrainPendingLines(_watchdog);
            RebuildComponentFilters();
            ApplyFilters();
            BeginStructuredIfShown();
        }
    }

    /// <summary>
    /// The catch-up half of the deferral described on the type: if anything arrived (or the file rotated) while the panel was away, re-project
    /// the buffer once now; and bring a database stream up to date and start polling it. A no-op before <see cref="InitializeAsync"/> has
    /// finished - on the first visit activation can run first, and the initial projection is InitializeAsync's own.
    /// </summary>
    protected override void OnActivated()
    {
        _isPanelActive = true;
        Services.ConnectorScope.Changed += OnConnectorScopeChanged;

        // The runtime may have been probed (or upgraded) while the panel was away; the redaction button follows it.
        Services.Runtime.Changed += OnRuntimeChanged;
        RaiseRedactionEntry();

        if (!_seeded)
        {
            return;
        }

        if (DrainPendingLines(_gateway) && ReferenceEquals(ActiveFileState, _gateway))
        {
            _projectionStale = true;
        }

        if (DrainPendingLines(_watchdog) && ReferenceEquals(ActiveFileState, _watchdog))
        {
            _projectionStale = true;
        }

        if (_projectionStale)
        {
            RebuildComponentFilters();
            ApplyFilters();
        }

        BeginStructuredIfShown();
    }

    /// <summary>Leaving the screen stops reading the database: a read in flight is interrupted and the poll timer stops.</summary>
    protected override void OnDeactivated()
    {
        _isPanelActive = false;
        Services.ConnectorScope.Changed -= OnConnectorScopeChanged;
        Services.Runtime.Changed -= OnRuntimeChanged;
        StopStructured();
    }

    private void OnConnectorScopeChanged(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            Reproject();
        }
        else
        {
            _ = dispatcher.BeginInvoke(Reproject);
        }
    }

    /// <summary>Called by the code-behind after the ListBox's selection changes.</summary>
    public void UpdateSelection(IEnumerable<LogEntry> selected) => _selectedEntries = selected.ToList();

    /// <summary>The row the inspector shows (the list's SelectedItem, so the first of an extended selection); null closes it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private LogEntry? _selectedEntry;

    /// <summary>True while a row is selected: the inspector is open.</summary>
    public bool HasSelection => SelectedEntry is not null;

    /// <summary>The inspector's X and Esc: deselects, which closes the pane.</summary>
    [RelayCommand]
    private void ClearSelection() => SelectedEntry = null;

    /// <summary>
    /// A navigation request (the Overview's Hook Calls tile sends <see cref="LogsPreset"/> "hooks"): a named preset applied from a clean
    /// slate - no search text, any severity, every action and event - on the stream it reads best from. "hooks" opens Events, the stream
    /// that holds the hook calls (the Mac's OTel stream, which it opens there too); the other presets open the gateway log, as on the Mac.
    /// A <see cref="LogsEvents"/> request (Alerts' "Events (all activity)") opens the Events stream itself, from the same clean slate.
    /// </summary>
    public void Accept(object payload)
    {
        if (payload is LogsEvents events)
        {
            AcceptEvents(events);
            return;
        }

        if (payload is not LogsPreset request || LogPresets.Resolve(request.Name) is not { } preset)
        {
            return;
        }

        _suspend++;
        try
        {
            FilterText = string.Empty;
            SelectedSeverity = LogPresets.AnySeverity;
            SelectedAction = "all";
            SelectedEvent = "all";
            IncludeTelemetry = false;
            AutoScroll = true;
            SelectedPreset = preset;
            ActiveSource = preset == LogPresets.Hooks ? EventsSource : GatewaySource;
        }
        finally
        {
            _suspend--;
        }

        AfterSourceOrFilterChanged(sourceChanged: true);
    }

    /// <summary>
    /// The Alerts panel's "Events (all activity)" link (<see cref="LogsEvents"/>): the Events stream from a clean slate - the default preset, no search,
    /// any severity, every action and event, no telemetry - on the actionable view the request asks for.
    /// </summary>
    private void AcceptEvents(LogsEvents request)
    {
        _suspend++;
        try
        {
            FilterText = string.Empty;
            SelectedSeverity = LogPresets.AnySeverity;
            SelectedAction = "all";
            SelectedEvent = "all";
            IncludeTelemetry = false;
            AutoScroll = true;
            SelectedPreset = LogPresets.NoNoise;
            ActionableOnly = request.ActionableOnly;
            ActiveSource = EventsSource;
        }
        finally
        {
            _suspend--;
        }

        AfterSourceOrFilterChanged(sourceChanged: true);
    }

    partial void OnActiveSourceChanged(string value)
    {
        ShowRotationNotice = false;
        ShowStreamNotice = false;
        SelectedEntry = null;
        if (ActiveFileState is { } state)
        {
            ShowFaultOf(state);
        }
        else
        {
            ShowTailFault = false;
        }

        AfterSourceOrFilterChanged(sourceChanged: true);
    }

    partial void OnSelectedPresetChanged(string value) => AfterSourceOrFilterChanged();

    partial void OnSelectedSeverityChanged(string value) => AfterSourceOrFilterChanged();

    partial void OnSelectedActionChanged(string value) => AfterSourceOrFilterChanged();

    partial void OnSelectedEventChanged(string value) => AfterSourceOrFilterChanged();

    /// <summary>The telemetry switch changes what is read, not only what is shown: the Events read is redone.</summary>
    partial void OnIncludeTelemetryChanged(bool value)
    {
        _events.Reset();
        AfterSourceOrFilterChanged(sourceChanged: ActiveSource == EventsSource);
    }

    /// <summary>
    /// The source update itself is debounced - <c>LogsPanel.xaml</c> binds <see cref="FilterText"/> with <c>Delay=400</c>, the same
    /// coalescing AuditPanel uses on its filter boxes - so this fires once per pause in typing, not once per keystroke, before it re-projects
    /// the whole <see cref="MaxBufferedLines"/> buffer.
    /// </summary>
    partial void OnFilterTextChanged(string value) => AfterFilterTextChanged(value);

    partial void OnAutoScrollChanged(bool value)
    {
        LiveStateText = value ? "live" : "paused";
        NotePause(paused: !value);
    }

    /// <summary>One re-projection (and, when the stream changed, one read) however many properties a request or a handler just set.</summary>
    private void AfterSourceOrFilterChanged(bool sourceChanged = false)
    {
        if (_suspend > 0)
        {
            return;
        }

        RaiseActionableState();
        Reproject();
        if (sourceChanged && IsActive && _seeded)
        {
            BeginStructuredIfShown();
        }
    }

    /// <summary>Re-derives the checklist and the list from what is buffered; nothing while the background seed still owns the buffers.</summary>
    private void Reproject()
    {
        if (_suspend > 0 || _seeding)
        {
            return;
        }

        RebuildComponentFilters();
        ApplyFilters();
    }

    [RelayCommand]
    private void SelectSource(string? source)
    {
        if (!string.IsNullOrEmpty(source))
        {
            ActiveSource = source;
        }
    }

    /// <summary>
    /// What F5 invokes. A log file's tailer already keeps its buffer current for the life of the process, so there is no file to re-read:
    /// Refresh re-projects the buffer through the current filters (rebuilding the component checklist from what it holds) and the code-behind
    /// then scrolls to the newest line when live. A database stream is read again. It waits for the seed to finish on the very first visit.
    /// </summary>
    [RelayCommand]
    private void Refresh()
    {
        if (!_seeded)
        {
            return;
        }

        if (IsStructuredSource)
        {
            _ = LoadStructuredAsync();
            return;
        }

        RebuildComponentFilters();
        ApplyFilters();
    }

    /// <summary>
    /// The Mac's "Reload from disk". On Verdicts / Events: a fresh read of the database. On a log file: the buffer is emptied and re-seeded
    /// from the tail of the file (the newest 5,000 lines, within the last 512 KB); a line already in flight when it is pressed can appear twice.
    /// </summary>
    [RelayCommand]
    private void ReloadFromDisk()
    {
        if (!_seeded)
        {
            return;
        }

        if (ActiveFileState is { } state)
        {
            ClearBuffer(state);
            // One bounded tail read on the UI thread (at most 512 KB); live lines read after it are dispatched behind this call.
            SeedSource(state);
            RebuildComponentFilters();
            ApplyFilters();
            return;
        }

        ActiveStructuredState?.Reset();
        _ = LoadStructuredAsync();
    }

    private bool CanClear() => IsFileSource;

    [RelayCommand(CanExecute = nameof(CanClear))]
    private void Clear()
    {
        if (ActiveFileState is not { } state)
        {
            return;
        }

        ClearBuffer(state);
        RebuildComponentFilters();
        ApplyFilters();
    }

    private static void ClearBuffer(SourceState state)
    {
        lock (state.PendingLock)
        {
            state.PendingLines?.Clear();
            state.PendingArrived = 0;
        }

        state.Buffer.Clear();
        state.Components.Clear();
        state.HasComponentless = false;
    }

    /// <summary>The TUI's <c>J</c> on Verdicts: the retained LLM-judge responses, in a window of their own.</summary>
    [RelayCommand]
    private void OpenJudgeHistory()
    {
        if (JudgeHistoryOpener is { } opener)
        {
            opener();
            return;
        }

        Views.JudgeHistory.JudgeHistoryWindow.Open(Services, Application.Current?.MainWindow);
    }

    /// <summary>The Mac's Logs "Redaction Policy" button: what is collected and how it is redacted, in a window of its own. Not on 0.8.10.</summary>
    [RelayCommand(CanExecute = nameof(HasRedactionEntry))]
    private void OpenRedaction()
    {
        if (RedactionOpener is { } opener)
        {
            opener();
            return;
        }

        _ = Views.Redaction.RedactionWindow.Open(Services, Application.Current?.MainWindow);
    }

    [RelayCommand]
    private void CopySelection()
    {
        if (_selectedEntries.Count == 0)
        {
            return;
        }

        // Always the masked text: a file line as it is, an event as its one-line summary (the inspector's Raw box has the JSON).
        var text = string.Join(Environment.NewLine, _selectedEntries.Select(e => e.IsStructured ? $"{e.TimeText} {e.Label} {e.Message}".Trim() : e.Raw));
        _ = Views.Controls.DcClipboard.TrySetText(text);
    }

    /// <summary>The inspector's Copy summary (CUST-329, LG5): the labelled fields it shows, one "Label: value" line each.</summary>
    public static string CopySummaryText(LogEntry entry) =>
        string.Join(Environment.NewLine, entry.Fields.Select(field => $"{field.Name}: {field.Value}"));

    /// <summary>The inspector's Copy JSON (LG5): an event's canonical payload, already display-redacted (<see cref="LogEntry.Raw"/>).</summary>
    public static string CopyJsonText(LogEntry entry) => entry.Raw;

    /// <summary>The row's labelled fields to the clipboard. The row is the inspector's, passed by its button.</summary>
    [RelayCommand]
    private void CopySummary(LogEntry? entry)
    {
        if (entry is not null)
        {
            _ = Views.Controls.DcClipboard.TrySetText(CopySummaryText(entry));
        }
    }

    /// <summary>The event's canonical JSON to the clipboard; a file line has no payload, so its button is not shown.</summary>
    [RelayCommand]
    private void CopyJson(LogEntry? entry)
    {
        if (entry is { IsStructured: true })
        {
            _ = Views.Controls.DcClipboard.TrySetText(CopyJsonText(entry));
        }
    }

    /// <summary>The log file on screen; null on Verdicts and Events.</summary>
    private SourceState? ActiveFileState => ActiveSource switch
    {
        WatchdogSource => _watchdog,
        GatewaySource => _gateway,
        _ => null,
    };

    /// <summary>The database stream on screen; null on a log file.</summary>
    private StructuredState? ActiveStructuredState => ActiveSource switch
    {
        VerdictsSource => _verdicts,
        EventsSource => _events,
        _ => null,
    };

    private SourceState FileStateNamed(string source) =>
        string.Equals(source, WatchdogSource, StringComparison.Ordinal) ? _watchdog : _gateway;

    /// <summary>
    /// Seeds the buffer from the tail of the file (the last 512 KB, at most <see cref="MaxBufferedLines"/> lines, as the TUI does) in one
    /// bounded read and leaves the tailer positioned for the live tail. Runs on a background thread via <see cref="Task.Run(Action)"/> in
    /// <see cref="InitializeAsync"/> - this is the file I/O the panel contract says never belongs in the constructor.
    /// </summary>
    private static void SeedSource(SourceState state)
    {
        foreach (var line in state.Tailer.SeedFromTail(LogTailer.DefaultSeedBytes, MaxBufferedLines))
        {
            Append(state, new LogEntry(line, state.StreamName));
        }
    }

    private void AttachHandlers(SourceState state)
    {
        state.Tailer.LinesReceived += (_, e) => OnLinesReceived(state, e.Lines);
        state.Tailer.Truncated += (_, _) => OnTruncated(state);
        state.Tailer.TailFaulted += (_, e) => OnTailFaulted(state, e);
        state.Tailer.TailRecovered += (_, _) => OnTailRecovered(state);
    }

    /// <summary><see cref="LogTailer.TailFaulted"/> fires on the tailer's background loop.</summary>
    private void OnTailFaulted(SourceState state, LogTailFaultedEventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        dispatcher?.BeginInvoke(() => ApplyTailFault(state, e));
    }

    /// <summary><see cref="LogTailer.TailRecovered"/> fires on the tailer's background loop.</summary>
    private void OnTailRecovered(SourceState state)
    {
        var dispatcher = Application.Current?.Dispatcher;
        dispatcher?.BeginInvoke(() => ApplyTailRecovered(state));
    }

    /// <summary>
    /// The UI-thread half of <see cref="OnTailFaulted"/>: remembers what went wrong for that source and, when it is the one on screen, says so.
    /// Before this the tail simply stopped and the list looked like a quiet gateway.
    /// </summary>
    private void ApplyTailFault(SourceState state, LogTailFaultedEventArgs e)
    {
        var reason = e.Exception.Message.ReplaceLineEndings(" ").Trim();
        state.FaultText =
            $"The tail of {Path.GetFileName(state.FilePath)} hit an error ({e.Exception.GetType().Name}: {reason}). " +
            $"New lines are paused. Retrying in {Math.Max(1, (int)Math.Ceiling(e.RetryIn.TotalSeconds))} s.";
        ShowFaultOf(state);
    }

    private void ApplyTailRecovered(SourceState state)
    {
        state.FaultText = null;
        ShowFaultOf(state);
    }

    /// <summary>Shows the fault banner for <paramref name="state"/> when it is the source on screen; another source's fault is shown when it is switched to.</summary>
    private void ShowFaultOf(SourceState state)
    {
        if (!ReferenceEquals(state, ActiveFileState))
        {
            return;
        }

        TailFaultText = state.FaultText ?? string.Empty;
        ShowTailFault = state.FaultText is not null;
    }

    /// <summary>
    /// Test seam: reports a tailer fault for <paramref name="source"/> ("Gateway" or "Watchdog") as if its loop had just
    /// raised <see cref="LogTailer.TailFaulted"/>, on the calling thread.
    /// </summary>
    internal void AcceptTailFault(string source, LogTailFaultedEventArgs e) =>
        ApplyTailFault(FileStateNamed(source), e);

    /// <summary>Test seam: the matching <see cref="LogTailer.TailRecovered"/>.</summary>
    internal void AcceptTailRecovered(string source) =>
        ApplyTailRecovered(FileStateNamed(source));

    private volatile bool _isPanelActive;

    /// <summary><see cref="LogTailer.LinesReceived"/> fires on a background poll thread.</summary>
    private void OnLinesReceived(SourceState state, IReadOnlyList<LogLine> lines)
    {
        lock (state.PendingLock)
        {
            if (!_isPanelActive)
            {
                var pending = state.PendingLines ??= new Queue<LogLine>();
                var start = lines.Count > MaxBufferedLines ? lines.Count - MaxBufferedLines : 0;
                for (var i = start; i < lines.Count; i++)
                {
                    pending.Enqueue(lines[i]);
                    if (pending.Count > MaxBufferedLines)
                    {
                        _ = pending.Dequeue();
                    }
                }

                state.PendingArrived += lines.Count;
                return;
            }
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        dispatcher.BeginInvoke(() => ApplyLines(state, lines));
    }

    private static bool DrainPendingLines(SourceState state)
    {
        LogLine[]? pending;
        long arrived;
        lock (state.PendingLock)
        {
            arrived = state.PendingArrived;
            state.PendingArrived = 0;
            if (state.PendingLines is null || state.PendingLines.Count == 0)
            {
                state.Arrived += arrived;
                return false;
            }

            pending = state.PendingLines.ToArray();
            state.PendingLines.Clear();
        }

        state.Arrived += arrived;
        foreach (var line in pending)
        {
            Append(state, new LogEntry(line, state.StreamName));
        }

        return true;
    }

    /// <summary>
    /// The UI-thread half of <see cref="OnLinesReceived"/>: files a batch into its source's buffer and, when that source is on screen, into
    /// <see cref="DisplayedLines"/> - folding a line into the row above it when it repeats it. Separate from the dispatcher hop so a test can
    /// drive it without an <see cref="Application"/>.
    /// </summary>
    private void ApplyLines(SourceState state, IReadOnlyList<LogLine> lines)
    {
        // Counted before anything decides whether it is shown: the "+N since pause" is what the source received, as the TUI's is.
        state.Arrived += lines.Count;

        // Nobody is looking: keep the line (the buffer is the record, and OnActivated
        // re-projects from it) but do none of the UI work. IsActive is read here, when the
        // queued call runs, not when the batch was received.
        if (!IsActive)
        {
            foreach (var line in lines)
            {
                Append(state, new LogEntry(line, state.StreamName));
            }

            // Only the source on screen has a projection to fall behind; the other one is
            // rebuilt in full when the operator switches to it.
            if (ReferenceEquals(state, ActiveFileState))
            {
                _projectionStale = true;
            }

            return;
        }

        var isActiveSource = ReferenceEquals(state, ActiveFileState);
        var componentsChanged = false;
        var shown = isActiveSource ? new List<LogEntry>(lines.Count) : null;
        var disabledComponents = shown is not null ? BuildDisabledComponents() : null;
        var last = isActiveSource && DisplayedLines.Count > 0 ? DisplayedLines[^1] : null;

        foreach (var line in lines)
        {
            var before = state.Components.Count;
            var hadComponentless = state.HasComponentless;
            var entry = new LogEntry(line, state.StreamName);
            Append(state, entry);
            componentsChanged |= state.Components.Count != before || state.HasComponentless != hadComponentless;

            if (shown is null || !Passes(entry, disabledComponents))
            {
                continue;
            }

            _matching++;
            if (last is not null && last.Repeats(entry))
            {
                last.Absorb(entry);
                continue;
            }

            last = entry.Fork();
            shown.Add(last);
        }

        if (shown is null)
        {
            return;
        }

        if (componentsChanged)
        {
            RebuildComponentFilters();
        }

        // Append rather than rebuild: a full rebuild would reset the scroll offset and the
        // selection on every poll, which is exactly what a paused tail must not do while the
        // operator is reading back through it. When the batch overflows the cap the collection
        // drops the excess in one operation - a burst of 2,000 lines on a full list used to be
        // 2,000 RemoveAt(0) shifts and notifications inside this one callback.
        DisplayedLines.AppendCapped(shown, MaxBufferedLines);
        _matching = Math.Min(_matching, state.Buffer.Count);
        UpdateStatusText();
    }

    /// <summary>
    /// Test seam: files <paramref name="lines"/> as if <paramref name="source"/>'s tailer had just
    /// delivered them, on the calling thread. "Gateway" or "Watchdog".
    /// </summary>
    internal void AcceptLines(string source, IReadOnlyList<LogLine> lines) =>
        ApplyLines(FileStateNamed(source), lines);

    /// <summary>The active log file's buffered line count, for tests; 0 on a database stream.</summary>
    internal int BufferedCount => ActiveFileState?.Buffer.Count ?? 0;

    /// <summary><see cref="LogTailer.Truncated"/> fires on a background poll thread.</summary>
    private void OnTruncated(SourceState state)
    {
        lock (state.PendingLock)
        {
            state.PendingLines?.Clear();
            state.PendingArrived = 0;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        dispatcher.BeginInvoke(() =>
        {
            ClearBuffer(state);

            if (ReferenceEquals(state, ActiveFileState))
            {
                if (IsActive)
                {
                    RebuildComponentFilters();
                    ApplyFilters();
                }
                else
                {
                    // The displayed list still holds the old file's lines; OnActivated
                    // re-projects the (now empty, then refilling) buffer.
                    _projectionStale = true;
                }

                ShowRotationNotice = true;
                RotationNoticeText = $"{Path.GetFileName(state.FilePath)} rotated or was truncated. The buffer was cleared and is reading the new file from the top.";
            }
        });
    }

    /// <summary>
    /// Files one entry. The buffer is a bounded queue, so once it holds <see cref="MaxBufferedLines"/> the add itself evicts the oldest line
    /// in O(1): there is no trim step, and no array shift per line (eval #24).
    /// </summary>
    private static void Append(SourceState state, LogEntry entry)
    {
        state.Buffer.Enqueue(entry);
        if (state.Buffer.Count > MaxBufferedLines)
        {
            _ = state.Buffer.Dequeue();
        }

        if (entry.HasComponent)
        {
            _ = state.Components.Add(entry.ComponentText);
        }
        else
        {
            state.HasComponentless = true;
        }
    }

    /// <summary>
    /// Keeps the checkbox list in sync with what the active log file's buffer actually contains, adding newly observed components and
    /// dropping ones no longer present (e.g. right after a truncation clears the buffer) while preserving the enabled state of filters that
    /// survive. A database stream has no checklist.
    /// </summary>
    private void RebuildComponentFilters()
    {
        var state = ActiveFileState;
        var names = new List<string>();
        if (state is not null)
        {
            names.AddRange(state.Components.OrderBy(c => c, StringComparer.OrdinalIgnoreCase));
            if (state.HasComponentless)
            {
                names.Add(NoComponentLabel);
            }
        }

        for (var i = ComponentFilters.Count - 1; i >= 0; i--)
        {
            if (!names.Contains(ComponentFilters[i].Name, StringComparer.Ordinal))
            {
                ComponentFilters[i].PropertyChanged -= OnComponentFilterChanged;
                ComponentFilters.RemoveAt(i);
            }
        }

        var existing = new HashSet<string>(ComponentFilters.Select(f => f.Name), StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (existing.Contains(name))
            {
                continue;
            }

            var filter = new ComponentFilterOption(name);
            filter.PropertyChanged += OnComponentFilterChanged;
            ComponentFilters.Add(filter);
        }
    }

    private void OnComponentFilterChanged(object? sender, PropertyChangedEventArgs e) => Reproject();

    private HashSet<string>? BuildDisabledComponents()
    {
        HashSet<string>? disabled = null;
        foreach (var filter in ComponentFilters)
        {
            if (!filter.IsEnabled)
            {
                (disabled ??= new HashSet<string>(StringComparer.Ordinal)).Add(filter.Name);
            }
        }

        return disabled;
    }

    /// <summary>
    /// The one filter predicate, shared by the full rebuild and the append path so a line can never be shown by one and hidden by the other:
    /// the component checklist, the connector scope, the preset, the severity floor, the action and event pickers and the search text.
    /// </summary>
    private bool Passes(LogEntry entry, HashSet<string>? disabledComponents)
    {
        if (disabledComponents is not null)
        {
            var name = entry.HasComponent ? entry.ComponentText : NoComponentLabel;
            if (disabledComponents.Contains(name))
            {
                return false;
            }
        }

        if (!Services.ConnectorScope.Allows(entry.Connector))
        {
            return false;
        }

        // The Mac hides a row with nothing left to read under every preset but "all".
        if (SelectedPreset != LogPresets.All && entry.IsBlank)
        {
            return false;
        }

        // The TUI's whole No Noise rule, except on Events, where the low-signal half is the "Actionable only" switch (see LogPresets.Matches).
        if (!LogPresets.Matches(SelectedPreset, entry, hideLowSignal: !IsEventsSource))
        {
            return false;
        }

        if (LogPresets.FloorOf(SelectedSeverity) is { } floor && entry.Severity < floor)
        {
            return false;
        }

        if (!LogPresets.MatchesAction(SelectedAction, entry) || !LogPresets.MatchesEvent(SelectedEvent, entry))
        {
            return false;
        }

        // The filter box (CUST-261): a connector:name token and the free text, see LogsPanelViewModel.Search.cs.
        return PassesSearch(entry);
    }

    /// <summary>
    /// Rebuilds <see cref="DisplayedLines"/> from the active source's rows, folding each run of identical adjacent rows into one. Every full
    /// projection - a filter change, a source switch, the activation catch-up - leaves the list mirroring the source, so it also clears the
    /// stale mark. One reset notification, not a clear and a row at a time.
    /// </summary>
    private void ApplyFilters()
    {
        _projectionStale = false;

        var source = ActiveFileState is { } file ? (IReadOnlyCollection<LogEntry>)file.Buffer : ActiveStructuredState?.Entries ?? (IReadOnlyCollection<LogEntry>)Array.Empty<LogEntry>();

        // The Events view's actionable rule (CUST-262) is the last filter: a row it leaves out has passed all the others, which is what the
        // chip counts - the rows that switching it off would add.
        var actionable = IsActionableApplied;
        var lowSignal = 0;

        var disabledComponents = BuildDisabledComponents();
        var rows = new List<LogEntry>();
        LogEntry? last = null;
        var matching = 0;
        foreach (var entry in source)
        {
            if (!Passes(entry, disabledComponents))
            {
                continue;
            }

            if (actionable && !entry.IsActionable)
            {
                lowSignal++;
                continue;
            }

            matching++;
            if (last is not null && last.Repeats(entry))
            {
                last.Absorb(entry);
                continue;
            }

            last = entry.Fork();
            rows.Add(last);
        }

        _matching = matching;
        ActionableHidden = lowSignal;
        DisplayedLines.ReplaceAll(rows);
        UpdateStatusText();
    }

    private void UpdateStatusText()
    {
        var file = ActiveFileState;
        var structured = ActiveStructuredState;
        var total = file?.Buffer.Count ?? structured?.Entries.Count ?? 0;
        var shown = DisplayedLines.Count;

        StatusPath = file?.FilePath ?? Services.Paths.AuditDatabasePath;
        StatusLineCount = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{shown:N0} shown · {Math.Min(_matching, total):N0} matching · {total:N0} total{SincePauseSuffix}");
        LiveStateText = AutoScroll ? "live" : "paused";

        IsEmpty = shown == 0;
        if (!IsEmpty)
        {
            EmptyTitle = string.Empty;
            EmptyDetail = string.Empty;
            return;
        }

        if (structured is not null && !IsLoading && structured.Loaded && ActionableHidden > 0)
        {
            // Events, actionable view, and everything the other filters let through was low-signal: say so, and where the switch is.
            EmptyTitle = "No actionable events";
            EmptyDetail = string.Create(
                CultureInfo.CurrentCulture,
                $"{ActionableHidden:N0} low-signal {(ActionableHidden == 1 ? "event is" : "events are")} hidden. Turn off \"Actionable only\" to see {(ActionableHidden == 1 ? "it" : "them")}.");
            return;
        }

        if (structured is not null)
        {
            EmptyTitle = "No log lines";
            EmptyDetail = IsLoading ? "Reading audit.db…"
                : structured.Missing ? "audit.db does not exist yet. It is created the first time the gateway records an event."
                : !structured.Loaded ? "The stream has not been read yet."
                : structured.Entries.Count == 0 ? $"No data in audit.db for the {structured.Name} stream yet."
                : structured.Kind == EventStreamKind.Verdicts && SelectedPreset == LogPresets.NoNoise
                    ? "Nothing matches the filters. The no-noise preset hides quiet INFO, LOW and MEDIUM rows. Select preset \"all\" to see every row."
                    : "Nothing matches the current filters.";
            return;
        }

        var path = file!.FilePath;
        if (file.Buffer.Count > 0)
        {
            EmptyTitle = "No log lines";
            EmptyDetail = "Nothing matches the filters. Select preset \"all\", Any severity and \"all\" for action and event, or clear the search.";
        }
        else if (!File.Exists(path))
        {
            EmptyTitle = $"{Path.GetFileName(path)} does not exist yet";
            EmptyDetail = "Created when the gateway first writes to it. Not an error.";
        }
        else
        {
            EmptyTitle = "No lines yet";
            EmptyDetail = $"{path} exists but is currently empty.";
        }
    }

    // ---- Verdicts / Events: read from audit.db, only while the panel is on screen ----

    /// <summary>
    /// Reads the database stream on screen, if there is one and the panel is active: starts the poll timer and does a first read. Called
    /// when the panel is activated, when a stream is switched to, and when the first seed finishes.
    /// </summary>
    private void BeginStructuredIfShown()
    {
        if (!IsActive || ActiveStructuredState is null)
        {
            StopStructured();
            return;
        }

        StartPolling();
        _ = LoadStructuredAsync();
    }

    private void StartPolling()
    {
        // No dispatcher (a unit test's thread): nothing to tick on; the tests drive LoadStructuredAsync themselves.
        if (_pollTimer is not null || Application.Current?.Dispatcher is not { } dispatcher)
        {
            return;
        }

        _pollTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = StructuredPollInterval };
        _pollTimer.Tick += (_, _) => PollTick();
        _pollTimer.Start();
    }

    /// <summary>
    /// Where the database stream's reads stand. A poll starts a read only from <see cref="StreamPhase.Stopped"/> or <see cref="StreamPhase.Idle"/>:
    /// a read slower than the poll interval is left to finish, never cancelled by the next tick (which would freeze the stream on its last rows).
    /// </summary>
    internal enum StreamPhase
    {
        /// <summary>No read in flight, and none since the panel left (or ever).</summary>
        Stopped,

        /// <summary>The first read of the stream on screen is running (<see cref="IsLoading"/> is true).</summary>
        FirstLoad,

        /// <summary>No read in flight; the stream is polled.</summary>
        Idle,

        /// <summary>A later read is running behind the rows already shown.</summary>
        Refreshing,
    }

    /// <summary>Where the stream's reads stand (see <see cref="StreamPhase"/>).</summary>
    internal StreamPhase StructuredPhase => _streamPhase;

    /// <summary>The poll timer's tick: a read, unless one is already running.</summary>
    internal void PollTick()
    {
        if (IsActive && IsStructuredSource && _streamPhase is not (StreamPhase.FirstLoad or StreamPhase.Refreshing))
        {
            _ = LoadStructuredAsync();
        }
    }

    /// <summary>Stops polling and interrupts a read in flight: nothing reads the database while the panel is away.</summary>
    private void StopStructured()
    {
        _pollTimer?.Stop();
        _pollTimer = null;

        var cts = Interlocked.Exchange(ref _loadCts, null);
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        _streamPhase = StreamPhase.Stopped;
        IsLoading = false;
    }

    /// <summary>Test seam: the stream read (kind, telemetry, hide inventory diagnostics, timeout, token) instead of <see cref="StreamReader"/>.</summary>
    internal Func<EventStreamKind, bool, bool, TimeSpan?, CancellationToken, Task<EventStreamResult>>? ReadStream { get; set; }

    /// <summary>
    /// Reads the database stream on screen and projects it. A read that is already running is cancelled (its statement is interrupted) in
    /// favour of this one; a read that finishes after the operator moved on is dropped. A failure keeps the rows already shown and says
    /// why in the banner. The same rows as last time change nothing, so a poll does not disturb the selection or the scroll position.
    /// </summary>
    internal async Task LoadStructuredAsync()
    {
        var state = ActiveStructuredState;
        if (state is null || !IsActive)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _loadCts, cts);
        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }

        _streamPhase = state.Loaded ? StreamPhase.Refreshing : StreamPhase.FirstLoad;
        try
        {
            await ReadStructuredAsync(state, cts.Token);
        }
        finally
        {
            // Only the newest read ends the phase; one that was superseded or stopped left it to the read (or the stop) that replaced it.
            if (ReferenceEquals(_loadCts, cts))
            {
                _streamPhase = StreamPhase.Idle;
            }
        }
    }

    private async Task ReadStructuredAsync(StructuredState state, CancellationToken token)
    {
        var includeTelemetry = IncludeTelemetry;
        var hideInventoryDiagnostics = HidesInventoryDiagnostics;
        var wasLoaded = state.Loaded;
        IsLoading = !state.Loaded;
        if (IsLoading)
        {
            UpdateStatusText();
        }

        EventStreamResult? result = null;
        string? failure = null;
        try
        {
            result = ReadStream is { } read
                ? await read(state.Kind, includeTelemetry, hideInventoryDiagnostics, Services.ReaderTimeouts.EventStream, token)
                : await StreamReader.ReadAsync(state.Kind, includeTelemetry, hideInventoryDiagnostics, Services.ReaderTimeouts.EventStream, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
#pragma warning disable CA1031 // A stream that cannot be read is a banner, not a crash: every failure lands in the same message.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            failure = $"Could not read the {state.Name} stream from audit.db ({ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ").Trim()}). Showing the last read. Reload to retry.";
        }

        // Moved on while the read ran (another stream, another read, or off the screen): this answer is stale.
        if (token.IsCancellationRequested || !ReferenceEquals(state, ActiveStructuredState) || includeTelemetry != IncludeTelemetry || hideInventoryDiagnostics != HidesInventoryDiagnostics || !IsActive)
        {
            return;
        }

        IsLoading = false;
        if (failure is not null)
        {
            StreamNoticeText = failure;
            ShowStreamNotice = true;
            state.Loaded = true;
            UpdateStatusText();
            return;
        }

        switch (result!.Status)
        {
            case EventStreamStatus.LegacySchema:
                StreamNoticeText = "This audit.db predates the canonical event schema (no bucket or event_name columns). Verdicts and Events are unavailable. The gateway and watchdog logs still work.";
                ShowStreamNotice = true;
                state.Missing = false;
                break;
            case EventStreamStatus.NoDatabase:
                ShowStreamNotice = false;
                state.Missing = true;
                break;
            default:
                ShowStreamNotice = false;
                state.Missing = false;
                break;
        }

        state.Loaded = true;

        // The reader hands back the list it read last while the database has not changed (a quiet five seconds): nothing to compare.
        var gate = HookGate;
        if (gate == state.EntryGate && ReferenceEquals(result.Rows, state.LastRows))
        {
            UpdateStatusText();
            return;
        }

        // Oldest first, like a log; the reader returns newest first.
        var ids = result.Rows.Select(r => r.Id).ToArray();
        state.LastRows = result.Rows;
        if (gate == state.EntryGate && ids.AsSpan().SequenceEqual(state.LastIds))
        {
            UpdateStatusText();
            return;
        }

        // A read that finds rows the one before did not have is what arrived; the first read of a stream is not (it is where the stream starts).
        if (wasLoaded)
        {
            var before = new HashSet<string>(state.LastIds, StringComparer.Ordinal);
            state.Arrived += ids.Count(id => !before.Contains(id));
        }

        state.LastIds = ids;
        var entries = new List<LogEntry>(result.Rows.Count);
        for (var i = result.Rows.Count - 1; i >= 0; i--)
        {
            entries.Add(new LogEntry(result.Rows[i], result.Rows.Count - 1 - i, state.Name.ToLowerInvariant(), gate));
        }

        state.EntryGate = gate;
        state.Entries = entries;
        ApplyFilters();
    }

    /// <summary>Everything the panel owns for one log file: its tailer, path and buffer.</summary>
    private sealed class SourceState
    {
        public SourceState(string name, LogTailer tailer, string filePath)
        {
            Name = name;
            Tailer = tailer;
            FilePath = filePath;
            StreamName = name.ToLowerInvariant();
        }

        public string Name { get; }

        /// <summary>The label of a line with no <c>[component]</c>: "gateway" / "watchdog".</summary>
        public string StreamName { get; }

        public LogTailer Tailer { get; }

        public string FilePath { get; }

        /// <summary>The newest <see cref="MaxBufferedLines"/> lines, oldest first; the oldest drops off the front as a new one arrives.</summary>
        public Queue<LogEntry> Buffer { get; } = new();

        public HashSet<string> Components { get; } = new(StringComparer.Ordinal);

        public bool HasComponentless { get; set; }

        /// <summary>What the banner says while this source's tail is faulted; null when it is healthy.</summary>
        public string? FaultText { get; set; }

        /// <summary>Lines the live tail has delivered over the life of the panel (the seed and a reload are not arrivals); what "+N since pause" is the difference of.</summary>
        public long Arrived { get; set; }

        public object PendingLock { get; } = new();

        public Queue<LogLine>? PendingLines { get; set; }

        public long PendingArrived { get; set; }
    }

    /// <summary>One database stream: what was last read from it.</summary>
    private sealed class StructuredState
    {
        public StructuredState(string name, EventStreamKind kind)
        {
            Name = name;
            Kind = kind;
        }

        public string Name { get; }

        public EventStreamKind Kind { get; }

        /// <summary>The rows of the last read, oldest first.</summary>
        public List<LogEntry> Entries { get; set; } = new();

        /// <summary>The ids of the last read, newest first: what a poll compares with to see whether anything changed.</summary>
        public string[] LastIds { get; set; } = Array.Empty<string>();

        /// <summary>The list the reader returned last: the same object again means the database did not change (see <see cref="EventStreamReader"/>).</summary>
        public IReadOnlyList<StreamEvent>? LastRows { get; set; }

        /// <summary>The hook-row labels the runtime had earned when <see cref="Entries"/> was built; a runtime change that earns others builds them again.</summary>
        public HookRowGate EntryGate { get; set; }

        /// <summary>True once a read has come back (even with no rows).</summary>
        public bool Loaded { get; set; }

        /// <summary>True when the database does not exist yet.</summary>
        public bool Missing { get; set; }

        /// <summary>Rows that were not in the read before one that found them, over the life of the panel (the first read of a stream is its start, not an arrival).</summary>
        public long Arrived { get; set; }

        /// <summary>Forgets the last read, so the next one is shown whatever it holds.</summary>
        public void Reset()
        {
            Entries = new List<LogEntry>();
            LastIds = Array.Empty<string>();
            LastRows = null;
            EntryGate = default;
            Loaded = false;
            Missing = false;
        }
    }
}

/// <summary>One component checkbox above the list.</summary>
public sealed partial class ComponentFilterOption : ObservableObject
{
    [ObservableProperty]
    private bool _isEnabled = true;

    public ComponentFilterOption(string name)
    {
        Name = name;
    }

    public string Name { get; }

    /// <summary>The component name, which is what a screen reader should say for the checklist item.</summary>
    public override string ToString() => Name;
}
