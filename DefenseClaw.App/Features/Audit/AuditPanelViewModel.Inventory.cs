using CommunityToolkit.Mvvm.ComponentModel;
using DefenseClaw.Core.Audit;
using DefenseClaw.Core.Runtime;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// The Audit panel's "Inventory diagnostics" switch (runtime 1.0.11): the gateway keeps one row per component of every incomplete inventory snapshot in local
/// audit, which on a busy machine is most of the table. They are left out of the query (not out of a page already read) unless the switch is on, so they
/// never use up a page or the actionable scan's budget. The default is <see cref="InventoryAuditRow.ShowDiagnosticsByDefault"/>.
/// </summary>
public sealed partial class AuditPanelViewModel
{
    /// <summary>The operator's choice: list the inventory diagnostic rows too.</summary>
    [ObservableProperty]
    private bool _showInventoryDiagnostics = InventoryAuditRow.ShowDiagnosticsByDefault;

    /// <summary>Whether this runtime writes inventory records at all (1.0.11 and later). An earlier one has none, so its queries stay as they were.</summary>
    internal bool HasInventoryRecords => Services.Runtime.Capabilities.Has(RuntimeCapability.DiscoveryInventoryRecords);

    /// <summary>The switch is shown only where there is something for it to hide.</summary>
    public bool ShowsInventoryDiagnosticsSwitch => HasInventoryRecords;

    /// <summary>The switch's text.</summary>
    public string InventoryDiagnosticsLabel => InventoryAuditRow.DiagnosticsToggleLabel;

    partial void OnShowInventoryDiagnosticsChanged(bool value)
    {
        if (_loadRequested)
        {
            Reload();
        }
    }
}
