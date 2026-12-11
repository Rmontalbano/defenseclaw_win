using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using DefenseClaw.Core.Gateway;
using DefenseClaw.Core.Routing;
using DefenseClaw.Core.Runtime;
using DefenseClaw.Core.Time;

namespace DefenseClaw.App.ViewModels;

/// <summary>What the Usage tab shows. Each state has its own sentence; only <see cref="Shown"/> and <see cref="Stale"/> have rows.</summary>
public enum RoutingUsageState
{
    /// <summary>The runtime records no usage (before 1.0.10): the tab says so and reads nothing.</summary>
    NotOffered,

    /// <summary><c>observability.tokenomics.enabled</c> is off in config.yaml.</summary>
    TokenomicsOff,

    /// <summary><c>observability.tokenomics.local_store.enabled</c> is off in config.yaml.</summary>
    StoreOff,

    /// <summary>The gateway answered <c>enabled: false</c>.</summary>
    GatewayOff,

    /// <summary>A read for the chosen period and grouping is running.</summary>
    Loading,

    /// <summary>The gateway refused this grouping for this account (HTTP 403).</summary>
    NotPermitted,

    /// <summary>The gateway does not know this grouping (HTTP 400).</summary>
    NotSupported,

    /// <summary>The read failed and there is nothing earlier for this choice to show.</summary>
    Unavailable,

    /// <summary>The gateway has no calls in the window.</summary>
    Empty,

    /// <summary>Rows for the chosen period and grouping.</summary>
    Shown,

    /// <summary>A read again of the same choice failed: the rows of the last good read stay, marked with their time.</summary>
    Stale,
}

/// <summary>
/// The Routing page's tabs and its Usage tab: the period and grouping choices and the read behind them.
/// <para>
/// <b>Choices.</b> Day / Week / Month and Model / Connector / Route / User / Group / Profile, the Mac's (<c>RuntimeFeaturesView.swift</c>@v1.1.40, Week
/// first). They are enum values; the URL is one of <see cref="ModelUsageQuery.AllRoutes"/>.
/// </para>
/// <para>
/// <b>No late result.</b> Every usage read takes a generation number and cancels the read before it. A result whose generation is no longer the latest
/// is dropped, so a slow answer for an earlier choice never replaces a newer one.
/// </para>
/// </summary>
public sealed partial class RoutingPanelViewModel
{
    /// <summary>The Routing tab's key.</summary>
    public const string RoutingTab = "Routing";

    /// <summary>The Usage tab's key.</summary>
    public const string UsageTab = "Usage";

    /// <summary>The Prices tab's key.</summary>
    public const string PricesTab = "Prices";

    /// <summary>
    /// The usage line when the gateway refused the read (HTTP 403). Neutral on purpose: the gateway refuses User and Group to a non-administrator, and
    /// every grouping to a caller it cannot identify (upstream <c>internal/modelusage/store.go</c> at 1.0.11).
    /// </summary>
    public const string UsageNotPermittedText = "The gateway did not permit this read.";

    /// <summary>The usage line when the gateway does not know the grouping.</summary>
    public const string UsageNotSupportedText = "This runtime does not offer this grouping.";

    /// <summary>The usage line on a runtime that records no usage.</summary>
    public const string UsageNotOfferedText = "Usage needs DefenseClaw 1.0.10 or later.";

    /// <summary>The first line of the Prices tab: the unit.</summary>
    public const string PricesUnitText = "Prices are USD per 1M tokens.";

    /// <summary>The second line of the Prices tab.</summary>
    public const string PricesUnverifiedText = "Configured prices are not verified provider prices. Check them against your provider.";

    /// <summary>The Prices line when the price table could not be read.</summary>
    public const string PricesUnreadableText = "Prices could not be read.";

    /// <summary>The Prices line when config.yaml has no price table.</summary>
    public const string PricesEmptyText = "No price table in config.yaml.";

    private static readonly string[] Tabs = [RoutingTab, UsageTab, PricesTab];

    private bool _revertingChoice;
    private int _usageGeneration;
    private CancellationTokenSource? _usageCts;
    private (ModelUsagePeriod Period, ModelUsageGrouping Grouping)? _shownChoice;
    private DateTimeOffset _shownAt;

    /// <summary>Test seam: the clock for the time of the last good usage read.</summary>
    internal Func<DateTimeOffset> Clock { get; set; } = static () => DateTimeOffset.Now;

    /// <summary>The usage read a choice started; tests await it.</summary>
    internal Task LastUsageRead { get; private set; } = Task.CompletedTask;

    /// <summary>Which tab is on screen: <see cref="RoutingTab"/>, <see cref="UsageTab"/> or <see cref="PricesTab"/>. Anything else is refused.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRoutingTab), nameof(IsUsageTab), nameof(IsPricesTab))]
    private string _activeTab = RoutingTab;

    /// <summary>The usage window. Week first, as on the Mac.</summary>
    [ObservableProperty]
    private ModelUsagePeriod _selectedPeriod = ModelUsagePeriod.Week;

    /// <summary>The usage rollup.</summary>
    [ObservableProperty]
    private ModelUsageGrouping _selectedGrouping = ModelUsageGrouping.Model;

    [ObservableProperty]
    private string _usageText;

    [ObservableProperty]
    private RoutingUsageState _usageState;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSpinner))]
    private bool _isUsageReading;

    /// <summary>The Prices tab's status line: unreadable, empty, or the table's version. Empty for none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPricesText))]
    private string _pricesText = string.Empty;

    public bool IsRoutingTab => ActiveTab == RoutingTab;

    public bool IsUsageTab => ActiveTab == UsageTab;

    public bool IsPricesTab => ActiveTab == PricesTab;

    public bool HasPricesText => PricesText.Length > 0;

    /// <summary>The choices are offered only while a usage read can be made: a runtime with tokenomics and both switches on in config.yaml.</summary>
    public bool CanChooseUsage => UsageWanted();

    /// <summary>The periods, in the order shown.</summary>
    public IReadOnlyList<ModelUsagePeriod> Periods => ModelUsageQuery.Periods;

    /// <summary>The groupings, in the order shown.</summary>
    public IReadOnlyList<ModelUsageGrouping> Groupings => ModelUsageQuery.Groupings;

    partial void OnActiveTabChanged(string value)
    {
        if (Array.IndexOf(Tabs, value) < 0)
        {
            ActiveTab = RoutingTab;
        }
    }

    partial void OnSelectedPeriodChanged(ModelUsagePeriod oldValue, ModelUsagePeriod newValue)
    {
        if (_revertingChoice)
        {
            return;
        }

        if (!Enum.IsDefined(newValue))
        {
            // Not one of the three: back to the one held, and no read.
            _revertingChoice = true;
            SelectedPeriod = Enum.IsDefined(oldValue) ? oldValue : ModelUsagePeriod.Week;
            _revertingChoice = false;
            return;
        }

        StartUsageRead();
    }

    partial void OnSelectedGroupingChanged(ModelUsageGrouping oldValue, ModelUsageGrouping newValue)
    {
        if (_revertingChoice)
        {
            return;
        }

        if (!Enum.IsDefined(newValue))
        {
            _revertingChoice = true;
            SelectedGrouping = Enum.IsDefined(oldValue) ? oldValue : ModelUsageGrouping.Model;
            _revertingChoice = false;
            return;
        }

        StartUsageRead();
    }

    /// <summary>A new choice: read the usage again for it, alone. Nothing when usage cannot be read.</summary>
    private void StartUsageRead()
    {
        if (!UsageWanted())
        {
            return;
        }

        LastUsageRead = ReadUsageOnlySafelyAsync(_activeCts?.Token ?? CancellationToken.None);
    }

    private async Task ReadUsageOnlySafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            var read = await FetchUsageAsync(cancellationToken).ConfigureAwait(true);
            ShowUsage(read);
            NotifyUsage();
        }
        catch (OperationCanceledException)
        {
            // The panel left the screen while this read ran: the next activation reads everything again.
            _readStamp = MonotonicStamp.Never;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Left as it was; Refresh asks again.
        }
    }

    /// <summary>True when the runtime records usage and config.yaml has both tokenomics switches on.</summary>
    private bool UsageWanted()
    {
        var (enabled, localStore) = TokenomicsConfig();
        return Services.Runtime.Capabilities.Has(RuntimeCapability.Tokenomics) && enabled && localStore;
    }

    /// <summary>One usage read: what it got, whether one was wanted, and whether it is still the latest. Built on the panel's thread.</summary>
    private readonly record struct UsageRead(ModelUsageReport? Report, bool Wanted, bool Current, ModelUsagePeriod Period, ModelUsageGrouping Grouping)
    {
        /// <summary>
        /// No usage read was made (the page's read stopped before it). Not current, so the usage on screen - rows, their time, or a choice read still
        /// loading - is left as it is: nothing failed there.
        /// </summary>
        public static UsageRead NotRead(RoutingPanelViewModel panel) => new(null, panel.UsageWanted(), false, panel.SelectedPeriod, panel.SelectedGrouping);
    }

    /// <summary>
    /// The gateway is stopped, so <c>GET /usage</c> is not asked. Where usage is wanted it reads as unreadable: rows of the same choice stay with their
    /// time, as after any failed read.
    /// </summary>
    private UsageRead UsageWhileGatewayStopped() => UsageWanted()
        ? new UsageRead(ModelUsageReport.Unreadable, true, true, SelectedPeriod, SelectedGrouping)
        : new UsageRead(null, false, true, SelectedPeriod, SelectedGrouping);

    /// <summary>After a page read that failed before its usage read: a usage line still saying "Reading usage." with no read running says it could not be read.</summary>
    private void SettleUsageAfterFailedRead()
    {
        if (!IsUsageReading && UsageState == RoutingUsageState.Loading)
        {
            SetUsage(RoutingUsageState.Unavailable, UsageUnreadableText);
            NotifyUsage();
        }
    }

    /// <summary>
    /// Reads <c>GET /usage</c> for the current choice, when usage can be read. Cancels the read before it; a result that a newer read has overtaken comes
    /// back with <see cref="UsageRead.Current"/> false. The panel's own cancellation is thrown; any other failure is an unreadable report.
    /// </summary>
    private async Task<UsageRead> FetchUsageAsync(CancellationToken cancellationToken)
    {
        var period = SelectedPeriod;
        var grouping = SelectedGrouping;
        if (!UsageWanted())
        {
            return new UsageRead(null, false, true, period, grouping);
        }

        var generation = Interlocked.Increment(ref _usageGeneration);
        var mine = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancelQuietly(Interlocked.Exchange(ref _usageCts, mine));
        ShowUsageLoading(period, grouping);
        try
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(mine.Token);
            bounded.CancelAfter(ReadTimeout);
            var route = ModelUsageQuery.Route(period, grouping);
            var fetch = UsageFetch ?? ((path, max, ct) => Services.Gateway.GetBoundedJsonAsync(path, max, true, ct));
            var result = await fetch(route, ModelUsageReader.MaxBytes, bounded.Token).WaitAsync(bounded.Token).ConfigureAwait(true);
            try
            {
                return new UsageRead(ModelUsageReader.ReportFromGateway(result), true, IsLatest(generation), period, grouping);
            }
            finally
            {
                result.Value?.Dispose();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (mine.IsCancellationRequested)
        {
            // A newer choice cancelled this read: its result belongs to nobody.
            return new UsageRead(null, true, false, period, grouping);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An HTTP timeout, this read's own bound or any other failure: only the usage is unreadable.
            return new UsageRead(ModelUsageReport.Unreadable, true, IsLatest(generation), period, grouping);
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref _usageCts, null, mine);
            mine.Dispose();
            if (IsLatest(generation))
            {
                IsUsageReading = false;
            }
        }
    }

    private bool IsLatest(int generation) => Volatile.Read(ref _usageGeneration) == generation;

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // That read already ended.
        }
        catch (AggregateException)
        {
            // A callback that threw while cancelling is of no interest here.
        }
    }

    /// <summary>A read for <paramref name="period"/> and <paramref name="grouping"/> starts: rows of another choice leave the screen at once.</summary>
    private void ShowUsageLoading(ModelUsagePeriod period, ModelUsageGrouping grouping)
    {
        IsUsageReading = true;
        if (_shownChoice != (period, grouping))
        {
            _shownChoice = null;
            Replace(UsageRows, []);
            UsageState = RoutingUsageState.Loading;
            UsageText = UsageReadingText;
            NotifyUsage();
        }
    }

    private void ShowUsage(UsageRead read)
    {
        if (!read.Current)
        {
            // A newer read owns the tab.
            return;
        }

        UsageHint = null;
        if (!ShowUsageLine)
        {
            SetUsage(RoutingUsageState.NotOffered, UsageNotOfferedText);
            return;
        }

        var (enabled, localStore) = TokenomicsConfig();
        if (!enabled)
        {
            SetUsage(RoutingUsageState.TokenomicsOff, UsageOffText);
            UsageHint = new RoutingHint("Turn on with:", TokenomicsCommand);
            return;
        }

        if (!localStore)
        {
            SetUsage(RoutingUsageState.StoreOff, UsageStoreConfigOffText);
            return;
        }

        var usage = read.Wanted ? read.Report : null;
        switch (usage?.Status)
        {
            case ModelUsageStatus.StoreOff:
                SetUsage(RoutingUsageState.GatewayOff, UsageGatewayOffText);
                break;
            case ModelUsageStatus.NotPermitted:
                SetUsage(RoutingUsageState.NotPermitted, UsageNotPermittedText);
                break;
            case ModelUsageStatus.NotSupported:
                SetUsage(RoutingUsageState.NotSupported, UsageNotSupportedText);
                break;
            case ModelUsageStatus.Recorded:
                Replace(UsageRows, RoutingRowBuilder.Usage(usage!));
                _shownChoice = (read.Period, read.Grouping);
                _shownAt = Clock();
                UsageState = UsageRows.Count == 0 ? RoutingUsageState.Empty : RoutingUsageState.Shown;
                UsageText = UsageRows.Count == 0 ? EmptyText(read.Period) : ShownText(read.Period, read.Grouping, usage!);
                break;
            default:
                if (_shownChoice == (read.Period, read.Grouping) && UsageRows.Count > 0)
                {
                    // The same choice read again and failed: the last good rows stay, with their time.
                    UsageState = RoutingUsageState.Stale;
                    UsageText = string.Create(CultureInfo.InvariantCulture, $"Usage could not be read. Showing the read from {_shownAt:HH:mm}.");
                }
                else
                {
                    SetUsage(RoutingUsageState.Unavailable, UsageUnreadableText);
                }

                break;
        }
    }

    /// <summary>A state with no rows.</summary>
    private void SetUsage(RoutingUsageState state, string text)
    {
        _shownChoice = null;
        Replace(UsageRows, []);
        UsageState = state;
        UsageText = text;
    }

    /// <summary><c>No model calls in the last 7 days.</c></summary>
    internal static string EmptyText(ModelUsagePeriod period) => "No model calls in the " + ModelUsageQuery.Window(period) + ".";

    /// <summary><c>Last 7 days by connector · your account</c>, and <c>· first 100 rows</c> when the gateway may hold more.</summary>
    internal static string ShownText(ModelUsagePeriod period, ModelUsageGrouping grouping, ModelUsageReport usage)
    {
        var window = ModelUsageQuery.Window(period);
        var parts = new List<string> { char.ToUpperInvariant(window[0]) + window[1..] + " by " + ModelUsageQuery.By(grouping) };
        var scope = usage.Scope switch
        {
            "all" => "everyone",
            "own" => "your account",
            _ => string.Empty,
        };
        if (scope.Length > 0)
        {
            parts.Add(scope);
        }

        if (usage.MaybeMore)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"first {ModelUsageReader.RowLimit} rows"));
        }

        return string.Join(" · ", parts);
    }

    private (RoutingUsageState State, string Text) UsageLineBeforeRead()
    {
        if (!ShowUsageLine)
        {
            return (RoutingUsageState.NotOffered, UsageNotOfferedText);
        }

        var (enabled, localStore) = TokenomicsConfig();
        return !enabled ? (RoutingUsageState.TokenomicsOff, UsageOffText)
            : !localStore ? (RoutingUsageState.StoreOff, UsageStoreConfigOffText)
            : (RoutingUsageState.Loading, UsageReadingText);
    }

    private void ShowPricing(RoutingPricing? pricing)
    {
        PricesText = pricing is null
            ? PricesUnreadableText
            : pricing.IsEmpty
                ? PricesEmptyText
                : pricing.Version.Length > 0 ? "Price table version " + pricing.Version : string.Empty;
    }

    private void NotifyUsage()
    {
        OnPropertyChanged(nameof(HasUsageRows));
        OnPropertyChanged(nameof(CanChooseUsage));
    }
}
