using CommunityToolkit.Mvvm.ComponentModel;
using DefenseClaw.Core.Audit;
using DefenseClaw.Core.Runtime;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// The Logs panel's "Inventory diagnostics" switch (runtime 1.0.11), Events only: the incomplete inventory snapshots the gateway keeps in local audit are left
/// out of the Events read unless it is on, so they never use up the rows the stream reads. The default is <see cref="InventoryAuditRow.ShowDiagnosticsByDefault"/>.
/// A filter that names their action (<c>local_inventory_diagnostic</c> or <c>action:local_inventory_diagnostic</c>, see <see cref="InventoryAuditRow.NamesDiagnostic"/>)
/// reads them too while the switch is off: the operator asked for them by name.
/// </summary>
public sealed partial class LogsPanelViewModel
{
    private const string ActionToken = "action:";

    /// <summary>The operator's choice: read the inventory diagnostic rows too.</summary>
    [ObservableProperty]
    private bool _showInventoryDiagnostics = InventoryAuditRow.ShowDiagnosticsByDefault;

    /// <summary>Whether the filter box named the diagnostics when the box last changed (a change of this redoes the Events read).</summary>
    private bool _filterNamesDiagnostics;

    /// <summary>The switch's text.</summary>
    public string InventoryDiagnosticsLabel => InventoryAuditRow.DiagnosticsToggleLabel;

    /// <summary>True when the Events read includes the diagnostics: the switch is on, or the filter box names them.</summary>
    internal bool ReadsInventoryDiagnostics => ShowInventoryDiagnostics || _filterNamesDiagnostics;

    /// <summary>Whether this runtime writes inventory records at all (1.0.11 and later). An earlier one has none, so its Events read stays the plain statement.</summary>
    internal bool HasInventoryRecords => Services.Runtime.Capabilities.Has(RuntimeCapability.DiscoveryInventoryRecords);

    /// <summary>The switch is shown on Events only, and only where the runtime writes records for it to hide.</summary>
    public bool ShowsInventoryDiagnosticsSwitch => IsEventsSource && HasInventoryRecords;

    /// <summary>True when the Events read leaves the diagnostics out: the runtime writes them and neither the switch nor the filter asks for them.</summary>
    internal bool HidesInventoryDiagnostics => HasInventoryRecords && !ReadsInventoryDiagnostics;

    /// <summary>The switch changes what is read, not only what is shown: the Events read is redone, as for the telemetry switch.</summary>
    partial void OnShowInventoryDiagnosticsChanged(bool value) => RereadEvents();

    /// <summary>
    /// The filter box changed: a filter that starts or stops naming the diagnostics changes what is read, so the Events read is redone; any other change only
    /// refilters what was read.
    /// </summary>
    private void AfterFilterTextChanged(string value)
    {
        var names = DiagnosticsNamedIn(SearchQuery.Parse(value, SearchField.Connector).FreeText) is not null;
        if (names == _filterNamesDiagnostics)
        {
            AfterSourceOrFilterChanged();
            return;
        }

        _filterNamesDiagnostics = names;
        if (ShowInventoryDiagnostics)
        {
            AfterSourceOrFilterChanged();
            return;
        }

        RereadEvents();
    }

    private void RereadEvents()
    {
        _events.Reset();
        AfterSourceOrFilterChanged(sourceChanged: ActiveSource == EventsSource);
    }

    /// <summary>
    /// The text to search for when <paramref name="freeText"/> names the diagnostics, with or without the <c>action:</c> token (which a log line does not
    /// say); null otherwise.
    /// </summary>
    private static string? DiagnosticsNamedIn(string freeText)
    {
        var text = freeText.Trim();
        if (text.StartsWith(ActionToken, StringComparison.OrdinalIgnoreCase))
        {
            text = text[ActionToken.Length..].Trim();
        }

        return InventoryAuditRow.NamesDiagnostic(text) ? text : null;
    }
}
