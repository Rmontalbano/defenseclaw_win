using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using DefenseClaw.Core.Runtime;
using Wpf.Ui.Controls;

namespace DefenseClaw.App.ViewModels;

/// <summary>One heading of the Setup grid (Mac 1.1.40, <c>SetupView.groupOrder</c>): its title, caption and the area ids under it, in order.</summary>
/// <param name="Title">The Mac's heading.</param>
/// <param name="Caption">The Mac's caption under it.</param>
/// <param name="Ids">The <see cref="SetupAreaSpec.Id"/>s it holds, in the Mac's order.</param>
public sealed record SetupAreaGroupSpec(string Title, string Caption, IReadOnlyList<string> Ids);

/// <summary>One heading of the Setup grid and its tiles. The search hides the heading when it hides every tile under it.</summary>
public sealed partial class SetupAreaGroupViewModel : ObservableObject
{
    /// <summary>Whether any tile under the heading is left by the search.</summary>
    [ObservableProperty]
    private bool _isShown = true;

    public SetupAreaGroupViewModel(string title, string caption, IReadOnlyList<SetupAreaViewModel> areas)
    {
        Title = title ?? throw new ArgumentNullException(nameof(title));
        Caption = caption ?? string.Empty;
        Areas = areas ?? throw new ArgumentNullException(nameof(areas));
    }

    public string Title { get; }

    public string Caption { get; }

    public bool HasCaption => Caption.Length > 0;

    /// <summary>The tiles under the heading: the same objects as <c>SetupPanelViewModel.Areas</c>, so a tile is one tile wherever it is drawn.</summary>
    public IReadOnlyList<SetupAreaViewModel> Areas { get; }

    /// <summary>The name of the tile list for a screen reader.</summary>
    public string ListAutomationName => Title + " setup areas";

    /// <summary>
    /// The Mac's groups over <paramref name="areas"/>: each group takes its ids in its order, and whatever no group names follows under
    /// <see cref="SetupAreas.MoreGroupTitle"/> (the Mac's "More"), so a tile is never dropped. A group with no tile is left out.
    /// </summary>
    internal static IReadOnlyList<SetupAreaGroupViewModel> Build(IEnumerable<SetupAreaViewModel> areas, IReadOnlyList<SetupAreaGroupSpec> groups)
    {
        var remaining = areas.ToList();
        var built = new List<SetupAreaGroupViewModel>();
        foreach (var group in groups)
        {
            var members = group.Ids
                .Select(id => remaining.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal)))
                .OfType<SetupAreaViewModel>()
                .ToList();
            remaining.RemoveAll(members.Contains);
            if (members.Count > 0)
            {
                built.Add(new SetupAreaGroupViewModel(group.Title, group.Caption, members));
            }
        }

        if (remaining.Count > 0)
        {
            built.Add(new SetupAreaGroupViewModel(SetupAreas.MoreGroupTitle, string.Empty, remaining));
        }

        return built;
    }
}

/// <summary>Where a Policy and Runtime entry goes.</summary>
public enum SetupPolicyRoute
{
    /// <summary>Another page (<see cref="SetupPolicyEntrySpec.PanelId"/>), by navigation only: nothing runs and nothing changes.</summary>
    Panel,

    /// <summary>The redaction policy window (CUST-295), which previews every change before it runs.</summary>
    Redaction,
}

/// <summary>One entry of the Setup page's Policy and Runtime section (Mac 1.1.40, <c>SetupView.swift</c>).</summary>
/// <param name="Id">A stable id for tests and automation.</param>
/// <param name="Title">The Mac's button label.</param>
/// <param name="Blurb">What the entry shows beside its button when it can be opened.</param>
/// <param name="Route">Where it goes.</param>
/// <param name="PanelId">For <see cref="SetupPolicyRoute.Panel"/>: the navigation id.</param>
/// <param name="Capability">The runtime capability it needs.</param>
/// <param name="RequiresText">What it says on a runtime without <paramref name="Capability"/>.</param>
/// <param name="ToolTip">Its tooltip when it can be opened.</param>
/// <param name="Icon">Its glyph.</param>
public sealed record SetupPolicyEntrySpec(
    string Id,
    string Title,
    string Blurb,
    SetupPolicyRoute Route,
    string? PanelId,
    RuntimeCapability Capability,
    string RequiresText,
    string ToolTip,
    SymbolRegular Icon);

/// <summary>
/// The Setup page's Policy and Runtime section (Mac 1.1.40, <c>SetupView.swift</c>): Model Routing, Budgets &amp; Usage; Guardrail Cascade &amp; Runtime
/// Controls; Agent Substrate (the Mac's three, which it offers on runtime 1.0.10 or later); and Redaction Policy (offered while <c>setup --help</c> lists
/// <c>redaction</c>). The first three only open a page this app already has; none offers <c>routing enable</c> / <c>disable</c> or <c>setup routing --enable</c>.
/// </summary>
public static class SetupPolicyAndRuntime
{
    /// <summary>The Mac's heading.</summary>
    public const string Title = "Policy and Runtime";

    /// <summary>What the Mac's three 1.0.10 entries say on an older runtime: the version a person can check (the same words as the Agent Substrate page).</summary>
    public const string RequiresRuntime1010 = SubstratePage.RequiresText;

    /// <summary>What the Redaction Policy entry says while <c>setup --help</c> does not list <c>redaction</c>.</summary>
    public const string RedactionMissing = "The installed DefenseClaw has no 'defenseclaw setup redaction' command.";

    /// <summary>The entries, in the Mac's order.</summary>
    public static IReadOnlyList<SetupPolicyEntrySpec> All { get; } = new[]
    {
        new SetupPolicyEntrySpec(
            "routing",
            "Model Routing, Budgets & Usage",
            "Routes, usage and prices. Read only.",
            SetupPolicyRoute.Panel,
            "routing",
            RuntimeCapability.RoutingCli,
            RequiresRuntime1010,
            "Opens Model Routing: the Routing, Usage and Prices tabs. Read only; nothing changes from here.",
            SymbolRegular.ArrowSplit24),
        new SetupPolicyEntrySpec(
            "runtime-controls",
            "Guardrail Cascade & Runtime Controls",
            "The guardrail cascade, on Policies.",
            SetupPolicyRoute.Panel,
            "policies",
            RuntimeCapability.GuardrailCascade,
            RequiresRuntime1010,
            "Opens Policies. Its Posture view shows the guardrail cascade; Explain runs only when pressed.",
            SymbolRegular.Gavel24),
        new SetupPolicyEntrySpec(
            "substrate",
            SubstratePage.Title,
            "Copy-only commands for an existing cluster.",
            SetupPolicyRoute.Panel,
            SubstratePage.PanelId,
            SubstratePage.Requires,
            SubstratePage.RequiresText,
            "Opens Agent Substrate. It contacts no cluster and runs nothing.",
            SymbolRegular.Server24),
        new SetupPolicyEntrySpec(
            "redaction",
            "Redaction Policy",
            "Profiles, buckets, destinations and routes.",
            SetupPolicyRoute.Redaction,
            null,
            RuntimeCapability.RedactionAdvanced,
            RedactionMissing,
            "Opens the redaction policy. Every change is previewed first.",
            SymbolRegular.EyeOff24),
    };
}

/// <summary>One Policy and Runtime entry on screen: its button and the line beside it (what it opens, or why it cannot).</summary>
public sealed class SetupPolicyEntryViewModel : ObservableObject
{
    private bool _canOpen;
    private string? _reason;

    public SetupPolicyEntryViewModel(SetupPolicyEntrySpec spec)
    {
        Spec = spec ?? throw new ArgumentNullException(nameof(spec));
    }

    public SetupPolicyEntrySpec Spec { get; }

    public string Id => Spec.Id;

    public string Title => Spec.Title;

    public SymbolRegular Icon => Spec.Icon;

    public bool CanOpen => _canOpen;

    /// <summary>Why the entry cannot be pressed, or null.</summary>
    public string? Reason => _reason;

    /// <summary>The line beside the button: the blurb, or why it cannot be opened (shown, never hover-only).</summary>
    public string Detail => !CanOpen && _reason is { Length: > 0 } reason ? reason : Spec.Blurb;

    public string ToolTip => !CanOpen && _reason is { Length: > 0 } reason ? reason : Spec.ToolTip;

    /// <summary>The button's name.</summary>
    public string LaunchAutomationName => "Open " + Title;

    /// <summary>What a screen reader announces for the entry.</summary>
    public string AutomationName => CanOpen ? Title + ". " + Spec.ToolTip : Title + ", not available. " + (_reason ?? string.Empty);

    /// <summary>Takes in whether it can be opened and why not. Returns true when anything changed.</summary>
    internal bool Apply(bool canOpen, string? reason)
    {
        if (_canOpen == canOpen && string.Equals(_reason, reason, StringComparison.Ordinal))
        {
            return false;
        }

        _canOpen = canOpen;
        _reason = reason;
        OnPropertyChanged(string.Empty);
        return true;
    }

    public override string ToString() => AutomationName;
}
