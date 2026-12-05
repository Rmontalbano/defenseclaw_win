using DefenseClaw.Core.Audit;
using DefenseClaw.Tests.TestSupport;

namespace DefenseClaw.Tests;

/// <summary>
/// With the inventory diagnostics hidden (CUST-464), a search or filter that names their action asks for them by name and gets them: the hide is
/// dropped in the query for that filter only. "Actionable only" (<see cref="AuditQuery.ExcludeInventory"/>) still leaves every inventory row out.
/// </summary>
public sealed class InventoryDiagnosticsNamedFilterTests : IDisposable
{
    private static readonly DateTimeOffset Base = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    private readonly TestAuditDatabase _database = new();
    private readonly AuditReader _reader;

    public InventoryDiagnosticsNamedFilterTests()
    {
        _reader = new AuditReader(_database.Path);
        _database.InsertEvent("diag-1", Base.AddMinutes(1), InventoryAuditRow.DiagnosticAction, "MEDIUM", "ai.discovery", eventName: "ai.discovery.completed");
        _database.InsertEvent("diag-2", Base.AddMinutes(2), InventoryAuditRow.DiagnosticAction, "INFO", "ai.discovery", eventName: "ai_component.observed");
        _database.InsertEvent("inv-1", Base.AddMinutes(3), "mcp_inventory", "INFO", "ai.discovery", eventName: "ai_component.observed");
        _database.InsertEvent("real-1", Base.AddMinutes(4), "scan-finding", "HIGH", "security.finding");
    }

    public void Dispose() => _database.Dispose();

    private async Task<string[]> IdsAsync(AuditQuery query) =>
        (await _reader.ListAsync(query)).Select(e => e.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray();

    [Theory]
    [InlineData("action:local_inventory_diagnostic")]
    [InlineData("action:LOCAL_INVENTORY_DIAGNOSTIC")]
    [InlineData("action:diagnostic")]
    public async Task A_search_that_names_the_diagnostic_action_finds_them_while_they_are_hidden(string search)
    {
        var query = new AuditQuery { HideInventoryDiagnostics = true }.WithSearch(SearchQuery.Parse(search));

        Assert.Equal(new[] { "diag-1", "diag-2" }, await IdsAsync(query));
        Assert.Equal(2, await _reader.CountAsync(query));
    }

    [Fact]
    public async Task An_action_filter_that_names_them_finds_them_too()
    {
        var query = new AuditQuery { HideInventoryDiagnostics = true, ActionContains = InventoryAuditRow.DiagnosticAction };

        Assert.Equal(new[] { "diag-1", "diag-2" }, await IdsAsync(query));
    }

    [Fact]
    public async Task A_filter_every_inventory_action_matches_keeps_them_hidden()
    {
        var query = new AuditQuery { HideInventoryDiagnostics = true }.WithSearch(SearchQuery.Parse("action:inventory"));

        Assert.Equal(new[] { "inv-1" }, await IdsAsync(query));
    }

    [Fact]
    public async Task Without_a_naming_filter_they_stay_hidden_and_actionable_only_leaves_them_out_even_by_name()
    {
        Assert.Equal(new[] { "inv-1", "real-1" }, await IdsAsync(new AuditQuery { HideInventoryDiagnostics = true }));

        var actionable = new AuditQuery { HideInventoryDiagnostics = true, ExcludeInventory = true }
            .WithSearch(SearchQuery.Parse("action:local_inventory_diagnostic"));
        Assert.Empty(await IdsAsync(actionable));
    }

    [Theory]
    [InlineData("local_inventory_diagnostic", true)]
    [InlineData(" Diagnostic ", true)]
    [InlineData("local", true)]
    [InlineData("inventory", false)]
    [InlineData("_inventory", false)]
    [InlineData("mcp_inventory", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_a_value_no_other_inventory_action_has_names_the_diagnostics(string? value, bool names) =>
        Assert.Equal(names, InventoryAuditRow.NamesDiagnostic(value));
}
