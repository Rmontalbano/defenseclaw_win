using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.Audit;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Audit;

namespace DefenseClaw.App.Tests.Logs;

/// <summary>
/// 1.0.11's inventory rows in the Logs panel's Events view (rows shaped like the gateway's, see <see cref="InventoryRowWriter"/>): the diagnostics stay out of the read
/// (so they never use up its row limit) until the switch is on, the inventory rows are titled and noted, and data with no inventory rows reads as it did.
/// </summary>
public sealed class LogsInventoryRowsTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private AppServices? _services;

    public void Dispose()
    {
        _services?.Dispose();
        SqlitePools.Release(_temp.Path);
        _temp.Dispose();
    }

    private async Task<LogsPanelViewModel> PanelAsync(int scans, bool diagnostics, bool inventory)
    {
        var path = _temp.File($"logs-inventory-{Guid.NewGuid():n}.db");
        InventoryRowWriter.Create(path, new ManualClock().GetUtcNow(), scans, diagnostics, inventory);
        _services = InventoryRuntime.Services(_temp, InventoryRuntime.WithRecords);
        var panel = new LogsPanelViewModel(_services) { StreamReader = new EventStreamReader(path) };
        panel.SetActive(true);
        panel.ActiveSource = "Events";
        await panel.LoadStructuredAsync();
        panel.ActionableOnly = false;
        return panel;
    }

    private static string? Field(LogEntry entry, string name) => entry.Fields.FirstOrDefault(f => f.Name == name)?.Value;

    private static string Id(LogEntry entry) => Field(entry, "ID")!;

    private static string[] Ids(LogsPanelViewModel panel) => panel.DisplayedLines.Select(Id).Order(StringComparer.Ordinal).ToArray();

    private static LogEntry Row(LogsPanelViewModel panel, string id) => panel.DisplayedLines.Single(l => Id(l) == id);

    [Fact]
    public async Task The_switch_starts_from_the_one_constant_and_is_labelled()
    {
        var panel = await PanelAsync(1, diagnostics: false, inventory: false);

        Assert.Equal(InventoryAuditRow.ShowDiagnosticsByDefault, panel.ShowInventoryDiagnostics);
        Assert.Equal("Inventory diagnostics", panel.InventoryDiagnosticsLabel);
    }

    [Fact]
    public async Task By_default_the_diagnostics_do_not_use_up_the_read_and_the_other_rows_are_those_of_the_same_data_without_them()
    {
        // 30 x 79 diagnostics, all newer than the one HIGH row, and the reader keeps 1,000 rows: left in, they would push it out.
        var withDiagnostics = await PanelAsync(30, diagnostics: true, inventory: true);
        var ids = Ids(withDiagnostics);
        Assert.Contains("high-1", ids);
        Assert.DoesNotContain(withDiagnostics.DisplayedLines, l => Id(l).StartsWith("diag-", StringComparison.Ordinal));
        _services!.Dispose();
        _services = null;
        SqlitePools.Release(_temp.Path);

        var without = await PanelAsync(30, diagnostics: false, inventory: true);
        Assert.Equal(Ids(without), ids);
    }

    [Fact]
    public async Task Turning_the_switch_on_reads_the_diagnostics_and_off_leaves_them_out_again()
    {
        var panel = await PanelAsync(3, diagnostics: true, inventory: false);
        Assert.DoesNotContain(panel.DisplayedLines, l => Id(l).StartsWith("diag-", StringComparison.Ordinal));

        panel.ShowInventoryDiagnostics = true;
        await panel.LoadStructuredAsync();
        Assert.Contains(panel.DisplayedLines, l => Id(l) == "diag-sum-0");
        // The component rows repeat one message, which the list folds into one line: any of them is shown.
        Assert.Contains(panel.DisplayedLines, l => Id(l).StartsWith("diag-0-", StringComparison.Ordinal));

        panel.ShowInventoryDiagnostics = false;
        await panel.LoadStructuredAsync();
        Assert.DoesNotContain(panel.DisplayedLines, l => Id(l).StartsWith("diag-", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("action:local_inventory_diagnostic")]
    [InlineData("local_inventory_diagnostic")]
    public async Task With_the_switch_off_a_filter_that_names_the_diagnostic_action_reads_and_shows_them(string filter)
    {
        var panel = await PanelAsync(3, diagnostics: true, inventory: true);
        Assert.False(panel.ShowInventoryDiagnostics);

        panel.FilterText = filter;
        await panel.LoadStructuredAsync();

        Assert.NotEmpty(panel.DisplayedLines);
        Assert.All(panel.DisplayedLines, l => Assert.StartsWith("diag-", Id(l), StringComparison.Ordinal));
        Assert.Contains(panel.DisplayedLines, l => Id(l) == "diag-sum-0");

        // Clearing the filter hides them again.
        panel.FilterText = string.Empty;
        await panel.LoadStructuredAsync();
        Assert.DoesNotContain(panel.DisplayedLines, l => Id(l).StartsWith("diag-", StringComparison.Ordinal));
        Assert.False(panel.ShowInventoryDiagnostics);
    }

    [Fact]
    public async Task A_MEDIUM_diagnostic_is_never_actionable()
    {
        var panel = await PanelAsync(3, diagnostics: true, inventory: false);
        panel.ShowInventoryDiagnostics = true;
        await panel.LoadStructuredAsync();

        var summary = Row(panel, "diag-sum-0");
        Assert.False(summary.IsActionable);
        Assert.All(panel.DisplayedLines.Where(l => Id(l).StartsWith("diag-", StringComparison.Ordinal)), l => Assert.False(l.IsActionable));

        panel.ActionableOnly = true;
        await panel.LoadStructuredAsync();
        Assert.DoesNotContain(panel.DisplayedLines, l => Id(l).StartsWith("diag-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Inventory_rows_are_titled_and_noted_and_a_scan_row_is_not()
    {
        var panel = await PanelAsync(2, diagnostics: true, inventory: true);
        panel.ShowInventoryDiagnostics = true;
        await panel.LoadStructuredAsync();

        var connector = Row(panel, "conn-0");
        Assert.StartsWith("Connector inventory: ", connector.Message, StringComparison.Ordinal);
        Assert.Equal("Connector inventory", Field(connector, InventoryAuditRow.NoteLabel));
        Assert.Equal(InventoryAuditRow.RecordNote, Field(connector, "Meaning"));

        var diagnostic = Row(panel, "diag-sum-0");
        Assert.StartsWith("Inventory diagnostic: ", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(InventoryAuditRow.DiagnosticNote, Field(diagnostic, "Meaning"));

        var scan = Row(panel, "scan-0");
        Assert.DoesNotContain("inventory", scan.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(Field(scan, InventoryAuditRow.NoteLabel));
    }

    [Fact]
    public async Task A_1_0_10_shaped_data_set_reads_the_same_whether_the_switch_is_on_or_off()
    {
        var panel = await PanelAsync(5, diagnostics: false, inventory: false);
        var off = panel.DisplayedLines.Select(l => (Id(l), l.Message, l.IsActionable)).Order().ToArray();

        panel.ShowInventoryDiagnostics = true;
        await panel.LoadStructuredAsync();
        var on = panel.DisplayedLines.Select(l => (Id(l), l.Message, l.IsActionable)).Order().ToArray();

        Assert.Equal(off, on);
        Assert.Contains(on, r => r.Item1 == "high-1");
        Assert.Contains(on, r => r.Item1.StartsWith("scan-", StringComparison.Ordinal));
    }
}
