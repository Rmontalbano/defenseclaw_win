using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DefenseClaw.App.Services;
using DefenseClaw.Core.Audit;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// The Activity panel's Mutations tab: who changed configuration or policy, read from <c>audit.db</c> (the <c>activity_events</c>
/// journal plus the canonical <c>compliance.activity</c> / <c>enforcement.action</c> audit rows - see <see cref="MutationReader"/>),
/// so a change made from the CLI or the TUI shows up here too, unlike the Commands tab, which is only what this app ran.
/// <para>
/// <b>Loading.</b> Nothing is read until the tab is shown (<see cref="LoadAsync"/>), and a newer load abandons the one running:
/// its token ends the SQLite statement, not only the wait. The window is the newest <see cref="MutationReader.DefaultLimit"/>
/// changes; the connector filter and the search box narrow what was loaded, in memory. A failed read keeps the rows already
/// shown and says why in <see cref="StatusNote"/>.
/// </para>
/// <para>
/// <b>Empty is the expected state</b>, not a failure: the live <c>activity_events</c> table is empty on a fresh install, and the
/// empty state says where changes will appear. Selecting a row opens the shared inspector with a before / after diff.
/// </para>
/// <para>
/// <b>A refresh that finds nothing new changes nothing on screen.</b> The reader remembers its last answer under the shared change probe
/// (<see cref="MutationReader"/>), and a read that returns the changes already listed (the reader's remembered list, or a new read of the
/// same ids in the same order - audit rows do not change) leaves the rows, the connector list, the selection and the scroll position alone:
/// only the note is brought up to date. <b>A change with a value too large to load is listed, not dropped</b>: its before / after / diff
/// says why it is missing (<see cref="MutationItem.Oversized"/>), and the note says how many there are.
/// </para>
/// </summary>
public sealed partial class ActivityMutationsViewModel : ObservableObject
{
    /// <summary>The first entry of <see cref="Connectors"/>: no connector filter.</summary>
    public const string AllConnectors = "All connectors";

    /// <summary>
    /// Where the tab's reads stand. <see cref="IsLoading"/> and <see cref="HasLoaded"/> are derived from it, set only in
    /// <see cref="EnterPhase"/>. A read that is cancelled goes back to where it started from: a first read to
    /// <see cref="NeverLoaded"/> (so the next look reads again), a refresh to <see cref="Loaded"/>.
    /// </summary>
    internal enum LoadPhase
    {
        /// <summary>No read has finished.</summary>
        NeverLoaded,

        /// <summary>The first read is running.</summary>
        FirstLoading,

        /// <summary>A read finished (ok or not).</summary>
        Loaded,

        /// <summary>A read finished before, and another one is running.</summary>
        Refreshing,
    }

    private readonly Func<int, TimeSpan?, CancellationToken, Task<MutationResult>> _read;
    private readonly TimeSpan? _timeout;
    private CancellationTokenSource _generation = new();
    private LoadPhase _phase;
    private IReadOnlyList<MutationRow> _loaded = Array.Empty<MutationRow>();

    /// <summary>The read <see cref="_loaded"/> was built from; a read of the same changes leaves the list alone.</summary>
    private MutationResult? _loadedResult;

    private bool _applyingConnectors;
    private readonly ConnectorScope? _scope;

    [ObservableProperty]
    private MutationRow? _selectedRow;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _selectedConnector = AllConnectors;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isEmpty = true;

    [ObservableProperty]
    private string _emptyTitle = "No mutations";

    [ObservableProperty]
    private string _emptyDetail = DefaultEmptyDetail;

    [ObservableProperty]
    private string _summary = string.Empty;

    /// <summary>Why the last read failed, or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusNote))]
    private string _statusNote = string.Empty;

    /// <summary>True once a read has finished (ok or not), so the first look is not mistaken for "nothing recorded".</summary>
    [ObservableProperty]
    private bool _hasLoaded;

    /// <param name="scope">
    /// The shared connector scope: a change that names another connector (or none) is not listed while it is narrowed. The tab's own
    /// <see cref="SelectedConnector"/> narrows further and is no longer in the toolbar (the scope chip is); it stays as this view-model's
    /// own filter. Null (tests without a shell) means no shared scope.
    /// </param>
    internal ActivityMutationsViewModel(MutationReader reader, TimeSpan? timeout = null, ConnectorScope? scope = null)
        : this((reader ?? throw new ArgumentNullException(nameof(reader))).ReadAsync, timeout, scope)
    {
    }

    /// <summary>Tests: reads through <paramref name="read"/> (limit, timeout, token) instead of a database.</summary>
    internal ActivityMutationsViewModel(Func<int, TimeSpan?, CancellationToken, Task<MutationResult>> read, TimeSpan? timeout = null, ConnectorScope? scope = null)
    {
        _read = read ?? throw new ArgumentNullException(nameof(read));
        _timeout = timeout;
        _scope = scope;
        Connectors.Add(AllConnectors);
    }

    /// <summary>Where the reads stand (see <see cref="LoadPhase"/>).</summary>
    internal LoadPhase Phase => _phase;

    /// <summary>The one place the read state changes; the two flags the view binds follow it.</summary>
    private void EnterPhase(LoadPhase phase)
    {
        _phase = phase;
        IsLoading = phase is LoadPhase.FirstLoading or LoadPhase.Refreshing;
        HasLoaded = phase is LoadPhase.Loaded or LoadPhase.Refreshing;
    }

    /// <summary>How long a read of the Mutations tab may run; null is the reader's own default.</summary>
    internal TimeSpan? ReadTimeout => _timeout;

    /// <summary>The empty state's sentence (after the title).</summary>
    public const string DefaultEmptyDetail =
        "Gateway configuration mutations and policy changes appear here from the audit database.";

    public ObservableCollection<MutationRow> Rows { get; } = new();

    /// <summary>"All connectors", then every connector a loaded change names.</summary>
    public ObservableCollection<string> Connectors { get; } = new();

    public bool HasSelection => SelectedRow is not null;

    public bool HasStatusNote => StatusNote.Length > 0;

    /// <summary>True when a loaded change names a connector, which is when the filter has something to choose (the Mac shows its chip from two connectors on).</summary>
    public bool CanFilterConnectors => Connectors.Count > 1;

    /// <summary>How many loaded changes there are, before the filters.</summary>
    public int LoadedCount => _loaded.Count;

    partial void OnSelectedRowChanged(MutationRow? value) => OnPropertyChanged(nameof(HasSelection));

    partial void OnSearchTextChanged(string value) => ApplyFilters();

    partial void OnSelectedConnectorChanged(string value)
    {
        if (!_applyingConnectors)
        {
            ApplyFilters();
        }
    }

    [RelayCommand]
    private void ClearSelection() => SelectedRow = null;

    [RelayCommand]
    private Task Refresh() => LoadAsync();

    /// <summary>Reads the history now, abandoning a read that is still running.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource previous;
        var next = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        previous = Interlocked.Exchange(ref _generation, next);
        await previous.CancelAsync().ConfigureAwait(true);
        previous.Dispose();

        // A Cancel (or a newer read) landed during that await: this read is no longer current, must not show a spinner nobody will clear, and
        // its source may already be disposed.
        if (!ReferenceEquals(_generation, next))
        {
            return;
        }

        EnterPhase(_phase is LoadPhase.Loaded or LoadPhase.Refreshing ? LoadPhase.Refreshing : LoadPhase.FirstLoading);
        try
        {
            var result = await _read(MutationReader.DefaultLimit, _timeout, next.Token).ConfigureAwait(true);
            if (next.IsCancellationRequested)
            {
                return;
            }

            // The very changes already listed: nothing to rebuild, and the selection and the scroll position stay.
            if (SameAsLoaded(result))
            {
                StatusNote = NoteOf(result);
                return;
            }

            _loadedResult = null;
            _loaded = result.Items.Select(item => new MutationRow(item)).ToList();
            StatusNote = NoteOf(result);
            RebuildConnectors();
            ApplyFilters();

            // Last, so a pass that failed half-way is not remembered as done: the next read rebuilds.
            _loadedResult = result;
        }
        catch (OperationCanceledException)
        {
            // A newer read (or the panel leaving) abandoned this one; it has nothing to say.
        }
        catch (TimeoutException ex)
        {
            StatusNote = ex.Message;
            ApplyFilters();
        }
#pragma warning disable CA1031 // A locked, corrupt or unreadable database is a note on the tab, not a crash; the rows already shown stay.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            StatusNote = "The audit database could not be read: " + ex.Message;
            ApplyFilters();
        }
        finally
        {
            // Only the current read finishes the phase; a cancelled one was already put back by Cancel or superseded.
            if (ReferenceEquals(_generation, next))
            {
                EnterPhase(LoadPhase.Loaded);
            }
        }
    }

    /// <summary>
    /// True when <paramref name="result"/> lists the changes <see cref="_loaded"/> was built from: the reader's remembered list, or the same
    /// ids from the same sources in the same order with the same flags.
    /// </summary>
    private bool SameAsLoaded(MutationResult result)
    {
        if (_loadedResult is not { } before || before.HasMore != result.HasMore || before.HasActivityTable != result.HasActivityTable)
        {
            return false;
        }

        if (ReferenceEquals(before.Items, result.Items))
        {
            return true;
        }

        if (before.Items.Count != result.Items.Count)
        {
            return false;
        }

        for (var i = 0; i < result.Items.Count; i++)
        {
            var was = before.Items[i];
            var now = result.Items[i];
            if (was.Source != now.Source
                || !string.Equals(was.Id, now.Id, StringComparison.Ordinal)
                || was.Timestamp != now.Timestamp
                || was.Oversized.Count != now.Oversized.Count)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>What the tab says after a successful read: that older changes are in the Audit panel, and how many listed changes are too large to display.</summary>
    private static string NoteOf(MutationResult result)
    {
        var parts = new List<string>(2);
        if (result.HasMore)
        {
            parts.Add(string.Create(CultureInfo.CurrentCulture, $"Showing the newest {MutationReader.DefaultLimit} changes. Older ones are in the Audit panel."));
        }

        var oversized = result.Items.Count(static item => item.IsOversized);
        if (oversized > 0)
        {
            parts.Add(oversized == 1
                ? "1 change too large to display."
                : string.Create(CultureInfo.CurrentCulture, $"{oversized:N0} changes too large to display."));
        }

        return string.Join(' ', parts);
    }

    /// <summary>The shared connector scope changed: the loaded changes are listed again under it (no new read).</summary>
    public void ReapplyScope() => ApplyFilters();

    /// <summary>
    /// Stops a read that is running (the panel left the screen). The stopped read is no longer current, so it cannot mark the tab as
    /// loaded: a first read goes back to never loaded (the next look reads again), a refresh to loaded with the rows it had.
    /// </summary>
    public void Cancel()
    {
        var stopped = Interlocked.Exchange(ref _generation, new CancellationTokenSource());
        stopped.Cancel();
        stopped.Dispose();
        if (_phase == LoadPhase.FirstLoading)
        {
            EnterPhase(LoadPhase.NeverLoaded);
        }
        else if (_phase == LoadPhase.Refreshing)
        {
            EnterPhase(LoadPhase.Loaded);
        }
    }

    private void RebuildConnectors()
    {
        var wanted = _loaded
            .Select(row => row.Item.Connector)
            .Where(name => !string.IsNullOrEmpty(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .Prepend(AllConnectors)
            .ToList();

        _applyingConnectors = true;
        try
        {
            SyncStrings(Connectors, wanted);
            if (!Connectors.Contains(SelectedConnector, StringComparer.OrdinalIgnoreCase))
            {
                SelectedConnector = AllConnectors;
            }
        }
        finally
        {
            _applyingConnectors = false;
        }

        OnPropertyChanged(nameof(CanFilterConnectors));
    }

    private static void SyncStrings(ObservableCollection<string> target, IReadOnlyList<string> desired)
    {
        if (target.SequenceEqual(desired))
        {
            return;
        }

        target.Clear();
        foreach (var name in desired)
        {
            target.Add(name);
        }
    }

    private void ApplyFilters()
    {
        var search = SearchText.Trim();
        var connector = SelectedConnector;
        var scoped = !string.Equals(connector, AllConnectors, StringComparison.Ordinal);

        var visible = _loaded
            .Where(row => !scoped || string.Equals(row.Item.Connector, connector, StringComparison.OrdinalIgnoreCase))
            .Where(row => _scope is null || _scope.Allows(row.Item.Connector))
            .Where(row => row.Matches(search))
            .ToList();

        var selectedId = SelectedRow?.Id;
        Rows.Clear();
        foreach (var row in visible)
        {
            Rows.Add(row);
        }

        // A reload builds new row objects: keep the open inspector on the same change.
        SelectedRow = selectedId is null ? null : visible.FirstOrDefault(row => string.Equals(row.Id, selectedId, StringComparison.Ordinal));

        IsEmpty = Rows.Count == 0;
        if (_loaded.Count == 0)
        {
            EmptyTitle = "No mutations";
            EmptyDetail = DefaultEmptyDetail;
        }
        else
        {
            EmptyTitle = "No mutations match";
            EmptyDetail = "Nothing loaded matches the connector or the search. Clear them to see all " +
                          _loaded.Count.ToString("N0", CultureInfo.CurrentCulture) + " changes.";
        }

        Summary = _loaded.Count == 0
            ? "Configuration and policy changes"
            : Rows.Count == _loaded.Count
                ? string.Create(CultureInfo.CurrentCulture, $"{Rows.Count:N0} {(Rows.Count == 1 ? "change" : "changes")}")
                : string.Create(CultureInfo.CurrentCulture, $"{Rows.Count:N0} of {_loaded.Count:N0} changes");
    }
}
