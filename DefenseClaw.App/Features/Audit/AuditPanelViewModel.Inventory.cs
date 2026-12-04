using CommunityToolkit.Mvvm.ComponentModel;
using DefenseClaw.Core.Audit;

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
