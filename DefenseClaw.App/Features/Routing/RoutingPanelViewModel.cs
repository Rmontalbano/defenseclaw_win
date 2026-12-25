using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DefenseClaw.App.Services;
using DefenseClaw.Core.Cli;
using DefenseClaw.Core.Config;
using DefenseClaw.Core.Gateway;
using DefenseClaw.Core.Gateway.Models;
using DefenseClaw.Core.Routing;
using DefenseClaw.Core.Runtime;
using DefenseClaw.Core.Time;

namespace DefenseClaw.App.ViewModels;

/// <summary>What one run of a read-only CLI command gave back: the exit code (null when it did not finish) and its two streams.</summary>
internal readonly record struct RoutingCliOutput(int? ExitCode, string Stdout, string Stderr);

/// <summary>
/// The Routing panel (DefenseClaw 1.0.10 and later, <see cref="RuntimeCapability.RoutingCli"/>): what model routing is doing, read-only, on three tabs
/// like the Mac's (Routing, Usage, Prices; <c>RuntimeFeaturesView.swift</c>@v1.1.40).
/// <para>
/// <b>Reads.</b> Two CLI reads through <see cref="DiscoverCli.RunReadOnlyAsync"/> (<c>routing status --json</c>, <c>routing pricing show --json</c>), then,
/// only when the runtime has <see cref="RuntimeCapability.Tokenomics"/> and config.yaml turns on both <c>observability.tokenomics.enabled</c> and
/// <c>observability.tokenomics.local_store.enabled</c>, one bounded GET of the gateway's <c>/usage</c> for the chosen period and grouping
/// (<see cref="ModelUsageQuery"/>). Never a POST, never an argument built from runtime text, and nothing here changes state: the two commands shown as
/// text (<see cref="SetupCommand"/>, <see cref="TokenomicsCommand"/>) are constants the operator can copy.
/// </para>
/// <para>
/// <b>When.</b> On activation when the last read is older than <see cref="StaleAfter"/> or there is none, and on Refresh. One read at a time; a read
/// is cancelled when the panel leaves the screen. No timers. Nothing throws to the UI: a failed read is a neutral sentence.
/// </para>
/// </summary>
public sealed partial class RoutingPanelViewModel : PanelViewModelBase
{
    /// <summary>What the runtime itself runs to set routing up with the rule classifier; shown as copy-only text.</summary>
    public const string SetupCommand = "defenseclaw routing setup --classifier rules";

    /// <summary>What the runtime itself runs to turn tokenomics on; shown as copy-only text.</summary>
    public const string TokenomicsCommand = "defenseclaw setup tokenomics --enable";

    /// <summary>The status line before the first read ends.</summary>
    public const string ReadingText = "Reading routing status.";

    /// <summary>The status line when the status could not be read.</summary>
    public const string UnreadableText = "Routing status could not be read.";

    /// <summary>The status line while the gateway is known to be stopped: <c>routing status</c> is not run then.</summary>
    public const string GatewayStoppedText = "The gateway is not running.";

    /// <summary>The detail under <see cref="GatewayStoppedText"/>.</summary>
    public const string GatewayStoppedDetail = "Start it to read routing status.";

    /// <summary>The status line while routing is off.</summary>
    public const string OffText = "Routing is off.";

    /// <summary>The usage line while tokenomics is off in config.yaml.</summary>
    public const string UsageOffText = "Usage is not recorded. Tokenomics is off.";

    /// <summary>The usage line while the local usage store is off in config.yaml.</summary>
    public const string UsageStoreConfigOffText = "Usage is not recorded. The local usage store is off.";

    /// <summary>The usage line when the gateway reports its usage store off.</summary>
    public const string UsageGatewayOffText = "The gateway reports the usage store off.";

    /// <summary>The usage line when the usage read failed.</summary>
    public const string UsageUnreadableText = "Usage could not be read.";

    /// <summary>The usage line before the usage read ends.</summary>
    public const string UsageReadingText = "Reading usage.";

    /// <summary>The panel reads again when it comes back after this long.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);

    private const int DetailLimit = 200;

    private static readonly IReadOnlyList<string> StatusArgv = RoutingStatusReader.Argv;
    private static readonly IReadOnlyList<string> PricingArgv = RoutingPricingReader.Argv;

    private MonotonicStamp _readStamp = MonotonicStamp.Never;
    private CancellationTokenSource? _activeCts;
    private int _reading;
    private bool _hasStatus;

    public RoutingPanelViewModel(AppServices services)
        : base(services)
    {
        (_usageState, _usageText) = UsageLineBeforeRead();
    }

    public override string Title => "Model Routing";

    public override string Description => "Model routing as the runtime reports it. Read only.";

    /// <summary>
    /// How long each of the page's reads may take before it is given up as unreadable: the 30 s the app gives its other background CLI reads (Agent360
    /// availability, the ACP Guard check). Settable for tests.
    /// </summary>
    internal TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Test seam: runs a read-only CLI command (the argv is one of the two this page reads) and returns what it printed; null runs the real CLI.</summary>
    internal Func<IReadOnlyList<string>, CancellationToken, Task<RoutingCliOutput>>? CliRead { get; set; }

    /// <summary>Test seam: the read of <c>GET /usage</c>; null reads the real gateway.</summary>
    internal Func<string, int, CancellationToken, Task<GatewayResult<JsonDocument>>>? UsageFetch { get; set; }

    /// <summary>Test seam: the latest <c>/health</c> answer; null reads the monitor.</summary>
    internal Func<GatewayHealth?>? HealthSource { get; set; }

    /// <summary>Test seam: the shell's gateway state; null reads the monitor.</summary>
    internal Func<AppGatewayState>? GatewayStateSource { get; set; }

    /// <summary>Test seam: puts text on the clipboard and says whether it worked; null uses the real clipboard.</summary>
    internal Func<string, bool>? ClipboardWriter { get; set; }

    // ---- What is on screen ------------------------------------------------------------------------------------------------

    /// <summary>The runtime's warnings, one row each.</summary>
    public ObservableCollection<ModelRoutingRow> Warnings { get; } = new();

    public ObservableCollection<ModelRoutingRow> RouteOnlyRows { get; } = new();

    public ObservableCollection<ModelRoutingRow> ModelRows { get; } = new();

    public ObservableCollection<ModelRoutingRow> RuleRows { get; } = new();

    public ObservableCollection<ModelRoutingRow> BudgetRows { get; } = new();

    public ObservableCollection<ModelRoutingRow> DecisionRows { get; } = new();

    public ObservableCollection<ModelRoutingRow> UsageRows { get; } = new();

    public ObservableCollection<ModelRoutingRow> PriceRows { get; } = new();

    [ObservableProperty]
    private string _statusText = ReadingText;

    /// <summary>A second line under the status: the CLI's first error line, or the runtime's last error. Empty for none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusDetail))]
    private string _statusDetail = string.Empty;

    /// <summary><c>Neutral</c>, or <c>Warn</c> only when the runtime reports a problem.</summary>
    [ObservableProperty]
    private string _statusTone = "Neutral";

    /// <summary>The setup command, while routing is off; null otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSetupHint))]
    private RoutingHint? _setupHint;

    /// <summary>The tokenomics command, while tokenomics is off in config.yaml; null otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUsageHint))]
    private RoutingHint? _usageHint;

    /// <summary>The setup command is shown; with none, its box is not drawn.</summary>
    public bool HasSetupHint => SetupHint is not null;

    /// <summary>The tokenomics command is shown; with none, its box is not drawn.</summary>
    public bool HasUsageHint => UsageHint is not null;


    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCopyNote))]
    private string _copyNote = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSpinner))]
    private bool _isReading;

    public bool ShowSpinner => IsReading || IsUsageReading;

    public bool HasStatusDetail => StatusDetail.Length > 0;

    public bool HasWarnings => Warnings.Count > 0;

    public bool HasRouteOnly => RouteOnlyRows.Count > 0;

    public bool HasModels => ModelRows.Count > 0;

    public bool HasRules => RuleRows.Count > 0;

    public bool HasBudgets => BudgetRows.Count > 0;

    public bool HasDecisions => DecisionRows.Count > 0;

    public bool HasUsageRows => UsageRows.Count > 0;

    public bool HasPrices => PriceRows.Count > 0;

    public bool HasCopyNote => CopyNote.Length > 0;

    /// <summary>False on a runtime without <see cref="RuntimeCapability.Tokenomics"/>: the usage line is left out entirely.</summary>
    public bool ShowUsageLine => Services.Runtime.Capabilities.Has(RuntimeCapability.Tokenomics);

    // ---- Lifecycle ------------------------------------------------------------------------------------------------------

    protected override void OnActivated()
    {
        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        Services.Monitor.StateChanged += OnGatewayStateChanged;
        _gatewayStopped = IsGatewayStopped(CurrentGatewayState());
        if (_reading == 0 && _readStamp.HasElapsed(StaleAfter))
        {
            _ = ReadSafelyAsync(_activeCts.Token);
        }
    }

    protected override void OnDeactivated()
    {
        Services.Monitor.StateChanged -= OnGatewayStateChanged;
        var cts = _activeCts;
        _activeCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (AggregateException)
            {
                // A callback that threw while cancelling is of no interest here.
            }

            cts.Dispose();
        }
    }

    /// <summary>F5, the toolbar's Refresh and the shell's Refresh: read again.</summary>
    [RelayCommand]
    private Task RefreshAsync() => ReadSafelyAsync(_activeCts?.Token ?? CancellationToken.None);

    // ---- The gateway ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>routing status</c> asks the gateway for <c>/health</c> and <c>/api/v1/routing/effective</c> (<c>cmd_routing.py</c> <c>_status_data</c>); with
    /// nothing on the port it did not finish inside <see cref="ReadTimeout"/>. So while the shell knows the gateway is stopped it is not run.
    /// </summary>
    private bool _gatewayStopped;

    private AppGatewayState CurrentGatewayState() => (GatewayStateSource ?? (() => Services.Monitor.Current.State))();

    /// <summary>Only a gateway the monitor has seen stopped: before the first poll, or while it answers badly, the read decides.</summary>
    private static bool IsGatewayStopped(AppGatewayState state) => state == AppGatewayState.GatewayStopped;

    private void OnGatewayStateChanged(object? sender, GatewaySnapshotEventArgs e) => NoteGatewayState(e.Snapshot.State);

    /// <summary>The gateway stopped or came back. Back after a stop: read again. Stopped: the next read shows it without running the CLI.</summary>
    internal void NoteGatewayState(AppGatewayState state)
    {
        var wasStopped = _gatewayStopped;
        _gatewayStopped = IsGatewayStopped(state);
        if (wasStopped && !_gatewayStopped && _activeCts is { IsCancellationRequested: false } active)
        {
            _ = ReadSafelyAsync(active.Token);
        }
    }

    /// <summary>Puts one of the two copy-only commands on the clipboard. Any other text is refused.</summary>
    [RelayCommand]
    private void CopyText(string? text)
    {
        if (text is not (SetupCommand or TokenomicsCommand))
        {
            return;
        }

        var copied = ClipboardWriter is { } write ? write(text) : Views.Controls.DcClipboard.TrySetText(text);
        CopyNote = copied ? "Copied." : Views.Controls.DcClipboard.FailureText;
    }

    // ---- Reading ----------------------------------------------------------------------------------------------------------

    private async Task ReadSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ReadAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Left as it was; the next activation or Refresh asks again.
        }
    }

    /// <summary>Reads the status, the prices and (when it is on) the usage, then shows them. One at a time; never throws except for cancellation handled here.</summary>
    internal async Task ReadAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _reading, 1) == 1)
        {
            return;
        }

        IsReading = true;
        _readStamp = MonotonicStamp.Now();
        var cancelled = false;
        try
        {
            if (IsGatewayStopped(CurrentGatewayState()))
            {
                // Prices come from config.yaml alone (routing pricing show), so they still show; status and usage need the gateway.
                _gatewayStopped = true;
                _readStamp = MonotonicStamp.Never;
                var prices = await ReadPricingAsync(cancellationToken).ConfigureAwait(true);
                Show(null, string.Empty, prices, UsageWhileGatewayStopped(), gatewayStopped: true);
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var usageTask = FetchUsageAsync(cancellationToken);
            var (status, stderr) = await ReadStatusAsync(cancellationToken).ConfigureAwait(true);
            var pricing = status is null ? null : await ReadPricingAsync(cancellationToken).ConfigureAwait(true);
            var usage = await usageTask.ConfigureAwait(true);
            Show(status, stderr, pricing, usage);
        }
        catch (OperationCanceledException)
        {
            // The panel left the screen: the next activation reads again.
            cancelled = true;
            _readStamp = MonotonicStamp.Never;
            if (!_hasStatus)
            {
                Show(null, string.Empty, null, UsageRead.NotRead(this));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _readStamp = MonotonicStamp.Never;
            Show(null, string.Empty, null, UsageRead.NotRead(this));
            SettleUsageAfterFailedRead();
        }
        finally
        {
            IsReading = false;
            _ = Interlocked.Exchange(ref _reading, 0);
        }

        // Left and came back while this read was still unwinding: the activation found a read running and started none. Read now for the new visit.
        if (cancelled && _activeCts is { IsCancellationRequested: false } active)
        {
            _ = ReadSafelyAsync(active.Token);
        }
    }

    private async Task<(RoutingStatus? Status, string Stderr)> ReadStatusAsync(CancellationToken cancellationToken)
    {
        var output = await RunCliAsync(StatusArgv, cancellationToken).ConfigureAwait(true);
        if (output.ExitCode == 0 && RoutingStatusReader.Parse(output.Stdout) is { } status)
        {
            return (status, string.Empty);
        }

        return (null, RoutingRowBuilder.FirstLine(output.Stderr, DetailLimit));
    }

    /// <summary>The detail under "could not be read" when a read gave no answer in <see cref="ReadTimeout"/>.</summary>
    internal string NoAnswerText => string.Create(CultureInfo.InvariantCulture, $"No answer in {ReadTimeout.TotalSeconds:0} s.");

    private async Task<RoutingPricing?> ReadPricingAsync(CancellationToken cancellationToken)
    {
        var output = await RunCliAsync(PricingArgv, cancellationToken).ConfigureAwait(true);
        return output.ExitCode == 0 ? RoutingPricingReader.Parse(output.Stdout) : null;
    }

    /// <summary>Runs one of the page's two reads. Anything else is refused here, whatever called it. A failure to run is an output with no exit code.</summary>
    private async Task<RoutingCliOutput> RunCliAsync(IReadOnlyList<string> argv, CancellationToken cancellationToken)
    {
        if (!ReferenceEquals(argv, StatusArgv) && !ReferenceEquals(argv, PricingArgv))
        {
            throw new InvalidOperationException("The Routing page reads only 'routing status' and 'routing pricing show'.");
        }

        // A hung CLI is given up after ReadTimeout (the runner also stops the process then); only the panel's own token is a cancel.
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(ReadTimeout);
        try
        {
            if (CliRead is { } read)
            {
                return await read(argv, bounded.Token).WaitAsync(bounded.Token).ConfigureAwait(true);
            }

            var invocation = await DiscoverCli.RunReadOnlyAsync(
                Services, argv, bounded.Token, CliRunOptions.BackgroundRead with { Timeout = ReadTimeout }).ConfigureAwait(true);
            if (invocation.ExitCode is null && invocation.FailureReason is { Length: > 0 })
            {
                return new RoutingCliOutput(null, string.Empty, NoAnswerText);
            }

            return new RoutingCliOutput(invocation.ExitCode, DiscoverCli.Stdout(invocation), DiscoverCli.Stderr(invocation));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new RoutingCliOutput(null, string.Empty, NoAnswerText);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            return new RoutingCliOutput(null, string.Empty, string.Empty);
        }
    }

    // ---- Showing ----------------------------------------------------------------------------------------------------------

    private void Show(RoutingStatus? status, string stderr, RoutingPricing? pricing, UsageRead usage, bool gatewayStopped = false)
    {
        Warnings.Clear();
        Replace(RouteOnlyRows, []);
        Replace(ModelRows, []);
        Replace(RuleRows, []);
        Replace(BudgetRows, []);
        Replace(DecisionRows, []);
        Replace(PriceRows, []);
        SetupHint = null;
        CopyNote = string.Empty;

        if (gatewayStopped)
        {
            _hasStatus = false;
            StatusText = GatewayStoppedText;
            StatusDetail = GatewayStoppedDetail;
            StatusTone = "Neutral";
            Replace(PriceRows, pricing is null ? Array.Empty<ModelRoutingRow>() : RoutingRowBuilder.Prices(pricing));
        }
        else if (status is null)
        {
            _hasStatus = false;
            StatusText = UnreadableText;
            StatusDetail = stderr;
            StatusTone = "Neutral";
        }
        else
        {
            _hasStatus = true;
            ShowStatus(status, pricing);
        }

        ShowPricing(status is null && !gatewayStopped ? null : pricing);
        ShowUsage(usage);
        NotifySections();
    }

    private void ShowStatus(RoutingStatus status, RoutingPricing? pricing)
    {
        var health = RoutingHealth.From((HealthSource ?? DefaultHealth)());
        var word = health?.State ?? status.HealthState;
        if (status.Enabled && string.Equals(word, "disabled", StringComparison.OrdinalIgnoreCase))
        {
            word = "applying";
        }

        var problem = status.Enabled &&
            (string.Equals(word, "error", StringComparison.OrdinalIgnoreCase) || string.Equals(word, "stopped", StringComparison.OrdinalIgnoreCase));
        var routeOnly = RoutingRowBuilder.RouteOnly(status, health);
        var budgets = RoutingRowBuilder.Budgets(status);

        Replace(RouteOnlyRows, routeOnly);
        Replace(ModelRows, RoutingRowBuilder.Models(status));
        Replace(RuleRows, RoutingRowBuilder.Rules(status));
        Replace(BudgetRows, budgets);
        Replace(DecisionRows, RoutingRowBuilder.Decisions(status));
        Replace(PriceRows, pricing is null ? Array.Empty<ModelRoutingRow>() : RoutingRowBuilder.Prices(pricing));
        foreach (var warning in status.Warnings)
        {
            Warnings.Add(new ModelRoutingRow(warning, MarkTone: "Warn"));
        }

        var warn = problem || status.Warnings.Count > 0 || status.Budgets.Any(static b => b.Exceeded) || routeOnly.Any(static r => r.MarkTone == "Warn");
        StatusTone = warn ? "Warn" : "Neutral";

        if (!status.Enabled)
        {
            StatusText = OffText;
            StatusDetail = string.Empty;
            // The setup command only on an install with nothing set up: on one that is set up and off, the next step is the operator's.
            SetupHint = status.IsUnconfigured ? new RoutingHint("Set up with:", SetupCommand) : null;
            return;
        }

        var parts = new List<string>();
        if (status.Classifier.Length > 0)
        {
            parts.Add("classifier " + status.Classifier);
        }

        // The default alias is marked in the Models list; the line keeps to three parts.
        if (word.Length > 0)
        {
            parts.Add(word);
        }

        StatusText = parts.Count == 0 ? "Routing is on" : "Routing is on · " + string.Join(" · ", parts);
        StatusDetail = problem ? (health?.LastError is { Length: > 0 } live ? live : status.HealthError) : string.Empty;
    }

    private GatewayHealth? DefaultHealth() => Services.Monitor.Current.Health;

    private static void Replace(ObservableCollection<ModelRoutingRow> target, IReadOnlyList<ModelRoutingRow> rows)
    {
        target.Clear();
        foreach (var row in rows)
        {
            target.Add(row);
        }
    }

    private void NotifySections()
    {
        OnPropertyChanged(nameof(HasWarnings));
        OnPropertyChanged(nameof(HasRouteOnly));
        OnPropertyChanged(nameof(HasModels));
        OnPropertyChanged(nameof(HasRules));
        OnPropertyChanged(nameof(HasBudgets));
        OnPropertyChanged(nameof(HasDecisions));
        OnPropertyChanged(nameof(HasUsageRows));
        OnPropertyChanged(nameof(HasPrices));
        OnPropertyChanged(nameof(ShowUsageLine));
        OnPropertyChanged(nameof(CanChooseUsage));
    }

    // ---- Tokenomics in config.yaml (the same two switches the Overview reads) ------------------------------------------

    private ConfigDocument? _tokenomicsSource;
    private (bool Enabled, bool LocalStore) _tokenomicsConfig;

    /// <summary>The two tokenomics switches of config.yaml, read once per parsed config. Absent, unreadable or oversized text is off, the runtime's default.</summary>
    private (bool Enabled, bool LocalStore) TokenomicsConfig()
    {
        var config = Services.Config;
        if (!ReferenceEquals(config, _tokenomicsSource))
        {
            _tokenomicsConfig = (false, false);
            if (config.RawText is { Length: > 0 } text && text.Length <= OverviewConfigFacts.MaxLength && ConfigYamlFlatten.TryFlatten(text) is { } keys)
            {
                _tokenomicsConfig = (IsOn(keys, "observability.tokenomics.enabled"), IsOn(keys, "observability.tokenomics.local_store.enabled"));
            }

            _tokenomicsSource = config;
        }

        return _tokenomicsConfig;
    }

    /// <summary>A switch the runtime's loader reads as true: the YAML words for it, unquoted.</summary>
    private static bool IsOn(IReadOnlyDictionary<string, string> keys, string key) =>
        keys.TryGetValue(key, out var value) && value.StartsWith("p:", StringComparison.Ordinal) &&
        ConfigYamlFlatten.Display(value).Trim().ToLowerInvariant() is "true" or "yes" or "on";
}
