using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Audit;
using DefenseClaw.Core.Runtime;
using Microsoft.Data.Sqlite;

namespace DefenseClaw.App.Tests.Audit;

/// <summary>Services whose runtime answered with a given version, so a test can ask for a 1.0.10 or a 1.0.11 runtime.</summary>
internal static class InventoryRuntime
{
    public const string WithRecords = "1.0.11";

    public const string Before = "1.0.10";

    public static RuntimeProbeRunner Probe(string version) => (args, _) => Task.FromResult(
        args.Contains("--version-json")
            ? RuntimeProbeOutput.Ok("{\"name\":\"defenseclaw-cli\",\"version\":\"" + version + "\",\"schema_version\":1}")
            : RuntimeProbeOutput.Ok("Usage: defenseclaw [OPTIONS] COMMAND [ARGS]...\n\nCommands:\n  setup  Configure.\n"));

    /// <summary>Services over <paramref name="temp"/> whose runtime has been probed once, as <paramref name="version"/>.</summary>
    public static AppServices Services(TempDirectory temp, string version, string? config = null)
    {
        var services = TestServices.Create(temp, config, Probe(version));
        _ = services.Runtime.RefreshAsync(force: true).GetAwaiter().GetResult();
        return services;
    }
}

/// <summary>
/// The 1.0.11 inventory switches and query flags are gated on the runtime writing inventory records: a 1.0.10 runtime's Audit, Logs, Overview and AI
/// Discovery queries are the ones it had before, and its switch is not shown.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class InventoryDiagnosticsGateTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private AppServices? _services;

    public void Dispose()
    {
        _services?.Dispose();
        SqlitePools.Release(_temp.Path);
        _temp.Dispose();
    }

    private string Database(int scans) => WriteDatabase(scans, DateTimeOffset.UtcNow);

    private string WriteDatabase(int scans, DateTimeOffset newest)
    {
        var path = _temp.File("audit.db");
        InventoryRowWriter.Create(path, newest, scans, diagnostics: true, inventory: true);
        return path;
    }

    [Theory]
    [InlineData(InventoryRuntime.Before, false)]
    [InlineData(InventoryRuntime.WithRecords, true)]
    public void The_audit_switch_is_shown_only_on_a_runtime_that_writes_inventory_records(string version, bool shown)
    {
        _ = Database(1);
        _services = InventoryRuntime.Services(_temp, version);
        var panel = new AuditPanelViewModel(_services) { LiveTimerEnabled = false };

        Assert.Equal(shown, panel.ShowsInventoryDiagnosticsSwitch);
        Assert.Equal(shown, panel.HasInventoryRecords);
    }

    [Theory]
    [InlineData(InventoryRuntime.Before, false)]
    [InlineData(InventoryRuntime.WithRecords, true)]
    public void The_logs_switch_is_shown_only_on_events_and_only_on_a_runtime_that_writes_inventory_records(string version, bool shown)
    {
        _ = Database(1);
        _services = InventoryRuntime.Services(_temp, version);
        var panel = new LogsPanelViewModel(_services);

        panel.ActiveSource = "Events";
        Assert.Equal(shown, panel.ShowsInventoryDiagnosticsSwitch);
        Assert.Equal(shown, panel.HidesInventoryDiagnostics);

        panel.ActiveSource = LogsPanelViewModel.GatewaySource;
        Assert.False(panel.ShowsInventoryDiagnosticsSwitch);
    }

    [Fact]
    public async Task On_a_1_0_10_runtime_the_audit_panel_lists_rows_as_it_did_with_no_inventory_filter()
    {
        _ = Database(3);
        _services = InventoryRuntime.Services(_temp, InventoryRuntime.Before);
        var panel = new AuditPanelViewModel(_services) { LiveTimerEnabled = false };
        panel.ActionableOnly = false;
        Assert.False(panel.ShowInventoryDiagnostics);

        await panel.InitializeAsync();

        // The switch is off, but there is no inventory filter on this runtime: the rows are the table's, whatever they are called.
        Assert.Contains(panel.Rows, r => r.Id.StartsWith("diag-", StringComparison.Ordinal));
        Assert.Contains(panel.Rows, r => r.Id == "conn-0");
    }

    [Fact]
    public async Task On_a_1_0_11_runtime_the_same_data_leaves_the_diagnostics_out_until_the_switch_is_on()
    {
        _ = Database(3);
        _services = InventoryRuntime.Services(_temp, InventoryRuntime.WithRecords);
        var panel = new AuditPanelViewModel(_services) { LiveTimerEnabled = false };
        panel.ActionableOnly = false;

        await panel.InitializeAsync();

        Assert.DoesNotContain(panel.Rows, r => r.Id.StartsWith("diag-", StringComparison.Ordinal));
        Assert.Contains(panel.Rows, r => r.Id == "conn-0");
    }

    [Theory]
    [InlineData(InventoryRuntime.Before, 88)]
    [InlineData(InventoryRuntime.WithRecords, 9)]
    public async Task The_overview_total_counts_the_diagnostics_only_on_a_1_0_10_runtime(string version, int expected)
    {
        // 5 hook rows + 1 HIGH + 1 scan + 79 diagnostics + 2 inventory rows (connector, mcp) = 88; only the 79 diagnostics are left out on 1.0.11.
        _ = Database(1);
        _services = InventoryRuntime.Services(_temp, version);
        var panel = new OverviewPanelViewModel(_services);

        await panel.InitializeAsync();

        var total = int.Parse(panel.AuditSummary.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, total);
    }
}
