using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DefenseClaw.App.Services;

namespace DefenseClaw.App.ViewModels;

/// <summary>One requirement line: what is needed, and whether this page can tell it is there.</summary>
/// <param name="Text">The requirement.</param>
/// <param name="Mark">"Met", "Not met", or "Not checked" for what only a terminal can see.</param>
/// <param name="MarkTone">The badge tone: <c>Ok</c>, <c>Neutral</c>.</param>
public sealed record SubstrateRequirement(string Text, string Mark, string MarkTone)
{
    public string AutomationName => $"{Text}: {Mark}";
}

/// <summary>
/// View-model for the Agent Substrate page (CUST-477), the Mac's System ▸ Agent Substrate (<c>RuntimeFeaturesView</c>, area <c>substrate</c>, v1.1.40)
/// reshaped for Windows: guidance and copy-only terminal commands for an organization's existing cluster.
/// <para>
/// <b>Nothing here runs or reads.</b> Opening the page contacts no cluster, starts no terminal and reads no credential or file: unlike the Mac, it does
/// not run <c>substrate list --json</c> on open. It reads only what the runtime probe already knows (the version), while it is on screen. The Copy
/// buttons put one of <see cref="SubstrateCommands.All"/> on the clipboard; any other text is refused. The page raises no warning, badge or alert.
/// </para>
/// </summary>
public sealed partial class SubstratePanelViewModel : PanelViewModelBase
{
    public SubstratePanelViewModel(AppServices services)
        : base(services)
    {
        Describe();
    }

    public override string Title => SubstratePage.Title;

    public override string Description =>
        "Runs coding agents in your organization's existing Kubernetes cluster. Not the local Sandboxes feature.";

    /// <summary>Test seam: puts text on the clipboard and says whether it worked; null uses the real clipboard.</summary>
    internal Func<string, bool>? ClipboardWriter { get; set; }

    /// <summary>The commands, by group (constants).</summary>
    public IReadOnlyList<SubstrateCommandGroup> CommandGroups => SubstrateCommands.Groups;

    /// <summary>What the placeholders in the commands mean.</summary>
    public string PlaceholderText =>
        $"Run these in a terminal. Replace {SubstrateCommands.AdminUrlPlaceholder} and {SubstrateCommands.AgentNamePlaceholder} first.";

    /// <summary>What the page is, and what it is not.</summary>
    public string IntroText =>
        "Agent Substrate runs coding agents in a cluster your organization already runs. It is not the local Sandboxes feature.";

    /// <summary>Who sets the cluster up.</summary>
    public string ClusterText => "Your administrator sets up the cluster. This app does not deploy or change it.";

    [ObservableProperty]
    private string _stateTitle = string.Empty;

    [ObservableProperty]
    private string _stateDetail = string.Empty;

    /// <summary>True when the connected runtime has the <c>substrate</c> commands: the command cards show.</summary>
    [ObservableProperty]
    private bool _isAvailable;

    [ObservableProperty]
    private IReadOnlyList<SubstrateRequirement> _requirements = Array.Empty<SubstrateRequirement>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCopyNote))]
    private string _copyNote = string.Empty;

    public bool HasCopyNote => CopyNote.Length > 0;

    /// <summary>Puts one of the page's commands on the clipboard. Any other text is refused.</summary>
    [RelayCommand]
    private void CopyCommand(string? text)
    {
        if (text is null || !SubstrateCommands.All.Contains(text))
        {
            return;
        }

        var copied = ClipboardWriter is { } write ? write(text) : Views.Controls.DcClipboard.TrySetText(text);
        CopyNote = copied ? "Copied. Run it in a terminal." : Views.Controls.DcClipboard.FailureText;
    }

    /// <summary>Shows the Sandboxes page, which explains the local feature. A navigation: nothing runs.</summary>
    [RelayCommand]
    private void OpenSandboxes() => RequestNavigation("sandboxes");

    protected override void OnActivated()
    {
        Services.Runtime.Changed += OnRuntimeChanged;
        Describe();
    }

    protected override void OnDeactivated() => Services.Runtime.Changed -= OnRuntimeChanged;

    /// <summary>The probe answered again (raised on its own thread): re-read it on the UI thread.</summary>
    private void OnRuntimeChanged(object? sender, EventArgs e)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            Describe();
        }
        else
        {
            _ = dispatcher.BeginInvoke(Describe);
        }
    }

    /// <summary>The state and requirements for the runtime the probe knows now. Reads nothing else.</summary>
    private void Describe()
    {
        var snapshot = Services.Runtime.Current;
        var known = snapshot.IsKnown;
        var available = known && snapshot.Capabilities.Has(SubstratePage.Requires);
        IsAvailable = available;

        (StateTitle, StateDetail) = (known, available) switch
        {
            (false, _) => ("Runtime not identified yet", SubstratePage.RequiresText),
            (true, false) => ("Not available with this runtime", $"{SubstratePage.RequiresText} The connected runtime is {snapshot.Identity!.Display}."),
            _ => ("Sign-in and cluster state are not read here", "Check them from a terminal with the commands below."),
        };

        Requirements = new[]
        {
            new SubstrateRequirement(
                $"DefenseClaw runtime {SubstratePage.MinimumRuntime} or later",
                !known ? "Not known yet" : available ? "Met" : "Not met",
                available ? "Ok" : "Neutral"),
            new SubstrateRequirement("A Kubernetes cluster running Agent Substrate, set up by your organization", "Not checked", "Neutral"),
            new SubstrateRequirement("The cluster's admin address, from your administrator", "Not checked", "Neutral"),
            new SubstrateRequirement("A terminal for sign-in and agent sessions", "Not checked", "Neutral"),
        };
    }
}
