using CommunityToolkit.Mvvm.ComponentModel;
using DefenseClaw.Core.Audit;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// The Logs panel's "Inventory diagnostics" switch (runtime 1.0.11), Events only: the incomplete inventory snapshots the gateway keeps in local audit are left
/// out of the Events read unless it is on, so they never use up the rows the stream reads. The default is <see cref="InventoryAuditRow.ShowDiagnosticsByDefault"/>.
/// </summary>
public sealed partial class LogsPanelViewModel
{
    /// <summary>The operator's choice: read the inventory diagnostic rows too.</summary>
    [ObservableProperty]
    private bool _showInventoryDiagnostics = InventoryAuditRow.ShowDiagnosticsByDefault;

    /// <summary>The switch's text.</summary>
    public string InventoryDiagnosticsLabel => InventoryAuditRow.DiagnosticsToggleLabel;

    /// <summary>The switch changes what is read, not only what is shown: the Events read is redone, as for the telemetry switch.</summary>
    partial void OnShowInventoryDiagnosticsChanged(bool value)
    {
        _events.Reset();
        AfterSourceOrFilterChanged(sourceChanged: ActiveSource == EventsSource);
    }
}
