using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DefenseClaw.App.Services;
using DefenseClaw.Core.Cli;
using DefenseClaw.Core.Config;
using DefenseClaw.Core.EmergencyStops;
using DefenseClaw.Core.Runtime;

namespace DefenseClaw.App.ViewModels;

/// <summary>A choice of the form: what it is called, and the value the command takes (null: the option is left out).</summary>
public sealed record EmergencyStopChoice(string? Value, string Label, string Note = "")
{
    public override string ToString() => Label;
}

/// <summary>One agent the stop can be limited to.</summary>
public sealed partial class EmergencyStopAgent(string name) : ObservableObject
{
    public string Name { get; } = name;

    [ObservableProperty]
    private bool _isChosen;
}

/// <summary>One active stop, as the dialog lists it.</summary>
public sealed class EmergencyStopRowView
{
    internal EmergencyStopRowView(EmergencyStopEntry entry)
    {
        Id = entry.Id;
        Title = $"Covers {entry.Scope}";
        Detail = string.Join(" ", new[]
        {
            OverviewPanelViewModel.EmergencyStopModeSentence(entry.Mode),
            entry.ExpiresAt is { } ends ? $"Ends {ends.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}." : "Lasts until it is released.",
            entry.Reason.Length > 0 ? $"Reason: {entry.Reason}" : string.Empty,
        }.Where(static s => s.Length > 0));
    }

    public string Id { get; }

    public string Title { get; }

    public string Detail { get; }

    public string ReleaseName => $"Release the stop that {char.ToLowerInvariant(Title[0])}{Title[1..]}";

    public override string ToString() => $"{Title}. {Detail}";
}

/// <summary>
/// The Emergency Stop dialog (runtime 1.0.14, Preview, CUST-541): which stops are active, a form that starts one, and the buttons that release them.
/// <para>
/// <b>Everything goes through DefenseClaw's own command</b> (<see cref="EmergencyStopCommands"/>), reviewed with the exact command line in the shared
/// <see cref="DiscoverActionReview"/>. Starting one is always a destructive review; the two modes that touch agent programs also need a tick. After any run
/// the state is read again and shown as the runtime tells it, whatever the command said.
/// </para>
/// <para>
/// <b>Fast when it matters.</b> Unlike the Setup dialogs, nothing here waits for a help screen or is switched off because config.yaml changed: the form can be
/// used as soon as the dialog opens, even if the state could not be read. A read-only installation is still refused, here and by the runner.
/// </para>
/// </summary>
public sealed partial class EmergencyStopViewModel : ObservableObject
{
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(2);

    private readonly AppServices _services;
    private bool _subscribed;

    public EmergencyStopViewModel(AppServices services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        Review = new DiscoverActionReview(services);
        _mode = Modes[0];
        _duration = Durations[0];
    }

    /// <summary>The confirm-and-run overlay every change here goes through.</summary>
    public DiscoverActionReview Review { get; }

    public IReadOnlyList<EmergencyStopChoice> Modes { get; } =
    [
        new("deny", "Block (deny)", "Blocks tool calls and model requests. Agent programs keep running."),
        new("halt", "Block and end turns (halt)", "Also ends the agent's current turn, where the agent supports it, and refuses new sandboxes."),
        new("contain", "Freeze agent programs (contain)", "Also freezes running agent programs until the stop is released, and stops sandboxes."),
        new("terminate", "End agent programs (terminate)", "Also ends running agent programs. Unsaved work in them can be lost."),
    ];

    public IReadOnlyList<EmergencyStopChoice> Durations { get; } =
    [
        new(null, "Until I release it"), new("15m", "15 minutes"), new("1h", "1 hour"), new("8h", "8 hours"), new("24h", "1 day"), new("168h", "7 days"),
    ];

    // ------------------------------------------------------------------ open and close

    [ObservableProperty]
    private bool _isOpen;

    /// <summary>Opens the dialog with a fresh form and reads the state. Does nothing while it is open.</summary>
    [RelayCommand]
    public void Open()
    {
        if (IsOpen)
        {
            return;
        }

        Mode = Modes[0];
        Duration = Durations[0];
        Reason = string.Empty;
        CoversEveryAgent = true;
        FormProblem = string.Empty;
        Agents.Clear();
        foreach (var name in _services.Monitor.Current.ActiveConnectors
                     .Concat(_services.Config.Config.Guardrail.Connectors.Keys)
                     .Select(static n => n.Trim().ToLowerInvariant())
                     .Where(EmergencyStopCommands.IsConnector)
                     .Distinct(StringComparer.Ordinal)
                     .Order(StringComparer.Ordinal))
        {
            var agent = new EmergencyStopAgent(name);
            agent.PropertyChanged += (_, _) => NotifyForm();
            Agents.Add(agent);
        }

        OnPropertyChanged(nameof(HasAgents));
        if (!_subscribed)
        {
            _subscribed = true;
            _services.Installation.Changed += OnInstallationChanged;
        }

        IsOpen = true;
        NotifyForm();
        _ = RefreshAsync();
    }

    /// <summary>Closes the dialog, or the review in front of it. Does nothing while a command is running.</summary>
    [RelayCommand]
    private void Close()
    {
        if (Review.IsOpen)
        {
            _ = Review.HandleEscape();
            return;
        }

        IsOpen = false;
        _services.Installation.Changed -= OnInstallationChanged;
        _subscribed = false;
    }

    /// <summary>Esc: the review first, then the dialog. True when the key was used.</summary>
    public bool HandleEscape()
    {
        if (!IsOpen)
        {
            return false;
        }

        Close();
        return true;
    }

    private void OnInstallationChanged(object? sender, EventArgs e) => NotifyForm();

    // ------------------------------------------------------------------ the state

    public ObservableCollection<EmergencyStopRowView> Stops { get; } = [];

    [ObservableProperty]
    private bool _isReading;

    [ObservableProperty]
    private string _stateText = string.Empty;

    /// <summary>Ok / Bad / Warn / Neutral.</summary>
    [ObservableProperty]
    private string _stateKey = "Neutral";

    [ObservableProperty]
    private string _stateDetail = string.Empty;

    /// <summary>A stop is active, so there is something to release.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReleaseAllCommand))]
    private bool _isEngaged;

    /// <summary>The saved state is damaged; only a reset ends the block.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ResetCommand))]
    private bool _isDamaged;

    /// <summary>Reads the state again and shows what the runtime says.</summary>
    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (!IsSupported)
        {
            return;
        }

        IsReading = true;
        if (StateText.Length == 0)
        {
            (StateText, StateKey, StateDetail) = ("Checking…", "Neutral", string.Empty);
        }

        try
        {
            Show(await _services.EmergencyStops.ReadAsync().ConfigureAwait(true));
        }
        finally
        {
            IsReading = false;
        }
    }

    private void Show(EmergencyStopReading reading)
    {
        Stops.Clear();
        foreach (var entry in reading.Status?.Stops ?? [])
        {
            Stops.Add(new EmergencyStopRowView(entry));
        }

        IsDamaged = reading.Status is { Invalid: true };
        IsEngaged = reading.Status is { Engaged: true, Invalid: false };
        (StateText, StateKey, StateDetail) = reading.Status switch
        {
            null => ("Could not check", "Warn", $"The state could not be read: {reading.Problem}. A stop may be active. You can still start or release one."),
            { Invalid: true } bad => ("Saved state is damaged", "Bad", "Every agent is blocked until you reset it." + (bad.InvalidReason.Length > 0 ? $" DefenseClaw reports: {bad.InvalidReason}." : string.Empty)),
            { Engaged: true } on => (on.ActiveCount > 1 ? $"{on.ActiveCount} stops are active" : "A stop is active", "Bad",
                on.GatewayReachable ? "The agents below are blocked now." : "The gateway is not running. The agents stay blocked, and starting the gateway does not release them."),
            _ => ("No stop is active", "Ok", "Agents work normally, under the guardrail rules."),
        };

        // With an unreadable state the way out stays open: releasing when nothing is active changes nothing.
        CanReleaseUnseen = reading.Status is null;
        NotifyForm();
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReleaseAllCommand))]
    private bool _canReleaseUnseen;

    // ------------------------------------------------------------------ the form

    public ObservableCollection<EmergencyStopAgent> Agents { get; } = [];

    public bool HasAgents => Agents.Count > 0;

    [ObservableProperty]
    private EmergencyStopChoice _mode;

    [ObservableProperty]
    private EmergencyStopChoice _duration;

    [ObservableProperty]
    private string _reason = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CoversChosenAgents))]
    private bool _coversEveryAgent = true;

    public bool CoversChosenAgents
    {
        get => !CoversEveryAgent;
        set => CoversEveryAgent = !value;
    }

    /// <summary>Why the last press of Start opened no review; empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFormProblem))]
    private string _formProblem = string.Empty;

    public bool HasFormProblem => FormProblem.Length > 0;

    partial void OnModeChanged(EmergencyStopChoice value) => NotifyForm();

    partial void OnReasonChanged(string value) => NotifyForm();

    partial void OnCoversEveryAgentChanged(bool value) => NotifyForm();

    // ------------------------------------------------------------------ what is off, and why

    public bool IsSupported => _services.Runtime.Capabilities.Has(RuntimeCapability.EmergencyStop);

    /// <summary>Why nothing here can change anything: an older runtime, or a read-only installation. Null when it can.</summary>
    public string? BlockedReason =>
        !IsSupported ? "Emergency Stop needs DefenseClaw 1.0.14 or later. " + RuntimeCapabilityCatalog.UnsupportedMessage + "." : _services.Installation.BlockedReason;

    public bool IsBlocked => BlockedReason is not null;

    /// <summary>Why a stop cannot be started now, or null. Releasing one does not depend on it.</summary>
    public string? StartBlockedReason =>
        BlockedReason
        ?? (ConfigYamlReader.From(_services.Config).Bool("emergency_stop", "enabled") == false
            ? "Starting a stop is turned off in config.yaml (emergency_stop.enabled: false). Releasing one still works."
            : null)
        ?? (CoversChosenAgents && !Agents.Any(static a => a.IsChosen) ? "Choose at least one agent." : null)
        ?? EmergencyStopCommands.ReasonProblem(Reason);

    public string StartTip => StartBlockedReason ?? "Shows the exact command. Nothing stops until you confirm.";

    private bool CanStart() => StartBlockedReason is null;

    private bool CanRelease() => !IsBlocked;

    private bool CanReleaseAll() => !IsBlocked && (IsEngaged || CanReleaseUnseen);

    private bool CanReset() => !IsBlocked && IsDamaged;

    private void NotifyForm()
    {
        FormProblem = string.Empty;
        OnPropertyChanged(nameof(IsSupported));
        OnPropertyChanged(nameof(BlockedReason));
        OnPropertyChanged(nameof(IsBlocked));
        OnPropertyChanged(nameof(StartBlockedReason));
        OnPropertyChanged(nameof(StartTip));
        StartCommand.NotifyCanExecuteChanged();
        ReleaseCommand.NotifyCanExecuteChanged();
        ReleaseAllCommand.NotifyCanExecuteChanged();
        ResetCommand.NotifyCanExecuteChanged();
    }

    // ------------------------------------------------------------------ changes

    /// <summary>Opens the review of <c>emergency-stop engage</c> with the form's choices.</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private void Start()
    {
        var chosen = CoversEveryAgent ? null : Agents.Where(static a => a.IsChosen).Select(static a => a.Name).ToList();
        var argv = EmergencyStopCommands.Engage(Mode.Value!, chosen, Duration.Value, Reason);

        // The CLI expands %NAME%, $NAME and wildcards in its arguments: a reason it would rewrite is not the one shown here.
        if (ArgvHazards.FindChanges(argv, CliWorkingDirectory.DefaultPath).Count > 0)
        {
            FormProblem = "Windows would change part of the reason, such as %NAME% or a file pattern. Reword it.";
            return;
        }

        var who = chosen is null ? "every agent on this computer, including any you are using now" : string.Join(", ", chosen);
        var lasts = Duration.Value is null ? "It lasts until it is released" : $"It ends by itself after {Duration.Label}, or when it is released";
        Review.Open(
            "Start an Emergency Stop?",
            $"This covers {who}. {Mode.Note} {lasts}. Restarting the gateway does not clear it.",
            new[] { new DiscoverStep(argv, "Start the stop.", CommandTier.Destructive, RunTimeout) },
            onFinished: AfterChangeAsync,
            primaryText: "Start stop",
            acknowledgement: Mode.Value switch
            {
                "contain" => "I understand that this freezes running agent programs",
                "terminate" => "I understand that this ends running agent programs and can lose unsaved work",
                _ => null,
            });
    }

    /// <summary>Opens the review that releases one stop.</summary>
    [RelayCommand(CanExecute = nameof(CanRelease))]
    private void Release(EmergencyStopRowView? stop)
    {
        if (stop is null || !EmergencyStopCommands.IsId(stop.Id))
        {
            return;
        }

        Review.Open(
            "Release this stop?",
            $"{stop.Title}. Those agents can work again, unless another stop also covers them. The guardrail rules stay on.",
            new[] { new DiscoverStep(EmergencyStopCommands.Release(stop.Id), "Release the stop.", CommandTier.StateChanging, RunTimeout) },
            onFinished: AfterChangeAsync,
            primaryText: "Release");
    }

    /// <summary>Opens the review that releases every stop.</summary>
    [RelayCommand(CanExecute = nameof(CanReleaseAll))]
    private void ReleaseAll() =>
        Review.Open(
            "Release every stop?",
            "Every agent can work again. The guardrail rules stay on.",
            new[] { new DiscoverStep(EmergencyStopCommands.ReleaseAll(), "Release every stop.", CommandTier.StateChanging, RunTimeout) },
            onFinished: AfterChangeAsync,
            primaryText: "Release all");

    /// <summary>Opens the review that resets a damaged saved state, which is what ends the block it causes.</summary>
    [RelayCommand(CanExecute = nameof(CanReset))]
    private void Reset() =>
        Review.Open(
            "Reset the damaged Emergency Stop?",
            "Moves the damaged files to a quarantine folder and releases every stop, so agents can work again. The guardrail rules stay on.",
            new[] { new DiscoverStep(EmergencyStopCommands.ReleaseAll(resetStore: true), "Reset the saved state and release every stop.", CommandTier.Destructive, RunTimeout) },
            onFinished: AfterChangeAsync,
            warning: "If someone started a stop on purpose, this ends it too.",
            primaryText: "Reset");

    /// <summary>Whatever the command said, the state is read again and the gateway is polled, so the dialog and the Overview show what is true now.</summary>
    private async Task AfterChangeAsync(DiscoverReviewResult result)
    {
        await RefreshAsync().ConfigureAwait(true);
        _ = await _services.Monitor.RefreshAsync().ConfigureAwait(true);
    }
}
