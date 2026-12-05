using System.Globalization;
using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Audit;
using Microsoft.Data.Sqlite;

namespace DefenseClaw.App.Tests.Audit;

/// <summary>
/// Synthetic rows shaped like the ones a 1.0.11 gateway writes after each AI Discovery scan: one real scan row, an inventory summary and about 79 diagnostic
/// rows (one MEDIUM summary, the rest INFO components) per scan. Every value is invented. Shared by the Audit and Logs tests.
/// </summary>
internal static class InventoryRowWriter
{
    public const int DiagnosticsPerScan = 79;

    public const string SummaryPayload =
        "{\"defenseclaw.ai.discovery.source\":\"endpoint_connector_inventory\",\"defenseclaw.ai.discovery.result\":\"partial\",\"defenseclaw.ai.discovery.errors\":1,\"defenseclaw.ai.discovery.duration_ms\":0}";

    public const string ScanPayload = "{\"defenseclaw.ai.discovery.source\":\"scheduled\"}";

    /// <summary>
    /// Five quiet hook rows just before <paramref name="newest"/>, one HIGH row six hours before it, then for each of <paramref name="scans"/> scans (five minutes apart, newest
    /// first): the real <c>ai_discovery</c> row (<c>scan-N</c>), when <paramref name="diagnostics"/> the 79 diagnostics (<c>diag-N-J</c>, <c>diag-sum-N</c> at MEDIUM) and when
    /// <paramref name="inventory"/> a <c>connector_inventory</c> and an <c>mcp_inventory</c> row (<c>conn-N</c>, <c>mcp-N</c>) for scan 0 only.
    /// </summary>
    public static void Create(string path, DateTimeOffset newest, int scans, bool diagnostics, bool inventory)
    {
        AuditTestDatabase.Create(path, 5, newest: newest);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        connection.Open();
        using var transaction = connection.BeginTransaction();

        void Add(string id, DateTimeOffset at, string action, string severity, string bucket, string eventName, string source, string actor, string details, string? payload, string? connector = null)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO audit_events (id, timestamp, action, target, actor, details, severity, bucket, connector, event_name, source, signal, payload_json)
                VALUES ($id, $ts, $action, '', $actor, $details, $severity, $bucket, $connector, $event, $source, 'logs', $payload)
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$ts", at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture) + "Z");
            command.Parameters.AddWithValue("$action", action);
            command.Parameters.AddWithValue("$actor", actor);
            command.Parameters.AddWithValue("$details", details);
            command.Parameters.AddWithValue("$severity", severity);
            command.Parameters.AddWithValue("$bucket", bucket);
            command.Parameters.AddWithValue("$connector", (object?)connector ?? DBNull.Value);
            command.Parameters.AddWithValue("$event", eventName);
            command.Parameters.AddWithValue("$source", source);
            command.Parameters.AddWithValue("$payload", (object?)payload ?? DBNull.Value);
            _ = command.ExecuteNonQuery();
        }

        Add("high-1", newest.AddHours(-6), "hook_decision", "HIGH", "guardrail.evaluation", "evt", "sidecar", "audit_logger", "matched a rule", null, "claudecode");

        const string actor = "inventory.ai_discovery";
        for (var i = 0; i < scans; i++)
        {
            var at = newest.AddSeconds(-30 - (i * 300));
            Add($"scan-{i}", at, "ai_discovery", "INFO", "ai.discovery", "ai.discovery.completed", "system", actor, "ai.discovery.completed", ScanPayload);
            if (diagnostics)
            {
                for (var j = 0; j < DiagnosticsPerScan - 1; j++)
                {
                    Add($"diag-{i}-{j}", at.AddMilliseconds(-10 * (j + 1)), InventoryAuditRow.DiagnosticAction, "INFO", "ai.discovery", "ai_component.observed", "system", actor, "ai_component.observed", null);
                }

                Add($"diag-sum-{i}", at.AddMilliseconds(-10 * DiagnosticsPerScan), InventoryAuditRow.DiagnosticAction, "MEDIUM", "ai.discovery", "ai.discovery.completed", "system", actor, "ai.discovery.completed", SummaryPayload);
            }

            if (inventory && i == 0)
            {
                Add("conn-0", at.AddSeconds(-1), "connector_inventory", "INFO", "ai.discovery", "ai_component.observed", "system", actor, "ai_component.observed", null);
                Add("mcp-0", at.AddSeconds(-2), "mcp_inventory", "INFO", "ai.discovery", "ai.discovery.completed", "system", actor, "ai.discovery.completed", null);
            }
        }

        transaction.Commit();
        SqlitePools.Release(path);
    }
}

/// <summary>
/// 1.0.11's inventory rows on the Audit panel: the diagnostics are left out of the query (so a window of them never fills a page or the actionable scan's budget),
/// shown by the switch, never actionable, labelled; the detail masks a secret as the Logs panel does; and data with no inventory rows reads as it did.
/// </summary>
public sealed class AuditInventoryRowsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private const int Scans = 30;

    private sealed class Scope : IDisposable
    {
        private readonly TempDirectory _temp = new();
        private readonly AppServices _services;

        public Scope(int scans, bool diagnostics, bool inventory, bool? show, bool? actionable, string? actionFilter = null)
        {
            var clock = new ManualClock();
            var path = _temp.File("audit.db");
            InventoryRowWriter.Create(path, clock.GetUtcNow(), scans, diagnostics, inventory);
            _services = InventoryRuntime.Services(_temp, InventoryRuntime.WithRecords);
            Panel = new AuditPanelViewModel(_services) { TimeSource = clock, LiveTimerEnabled = false };
            if (show is { } shown)
            {
                Panel.ShowInventoryDiagnostics = shown;
            }

            if (actionable is { } narrowed)
            {
                Panel.ActionableOnly = narrowed;
            }

            if (actionFilter is not null)
            {
                Panel.ActionFilter = actionFilter;
            }
        }

        public AuditPanelViewModel Panel { get; }

        public void Dispose()
        {
            _services.Dispose();
            SqlitePools.Release(_temp.Path);
            _temp.Dispose();
        }
    }

    private static async Task<AuditRow[]> RowsAsync(int scans, bool diagnostics, bool inventory, bool show, bool actionable, string? actionFilter = null)
    {
        using var scope = new Scope(scans, diagnostics, inventory, show, actionable, actionFilter);
        await scope.Panel.InitializeAsync();
        return scope.Panel.Rows.ToArray();
    }

    private static string[] Ids(IEnumerable<AuditRow> rows) => rows.Select(r => r.Id).ToArray();

    private static AuditEvent Event(string action, string severity = "INFO", string? details = "ai_component.observed", string? structured = null) => new()
    {
        Id = "x-1",
        Timestamp = Now,
        RawTimestamp = Now.ToString("O", CultureInfo.InvariantCulture),
        Action = action,
        Target = string.Empty,
        Actor = "inventory.ai_discovery",
        Details = details,
        Severity = severity,
        Bucket = "ai.discovery",
        Source = "system",
        StructuredJsonRaw = structured,
    };

    [Fact]
    public void The_switch_is_off_by_default_and_the_default_is_the_one_constant()
    {
        Assert.False(InventoryAuditRow.ShowDiagnosticsByDefault);
        using var scope = new Scope(1, true, false, show: null, actionable: null);
        Assert.Equal(InventoryAuditRow.ShowDiagnosticsByDefault, scope.Panel.ShowInventoryDiagnostics);
        Assert.Equal("Inventory diagnostics", scope.Panel.InventoryDiagnosticsLabel);
    }

    [Fact]
    public async Task By_default_a_window_of_diagnostics_hides_and_the_real_and_actionable_rows_are_those_of_the_same_data_without_them()
    {
        // 30 scans x 79 diagnostics = 2,370 rows, all newer than the one HIGH row: left in, they would fill many pages and use up the actionable scan's budget.
        Assert.True(Scans * InventoryRowWriter.DiagnosticsPerScan > 2000);

        var withAll = await RowsAsync(Scans, diagnostics: true, inventory: true, show: false, actionable: false);
        var without = await RowsAsync(Scans, diagnostics: false, inventory: true, show: false, actionable: false);
        Assert.Equal(Ids(without), Ids(withAll));
        Assert.DoesNotContain(withAll, r => r.Action == InventoryAuditRow.DiagnosticAction);
        Assert.Contains("scan-29", Ids(withAll));
        Assert.Contains("conn-0", Ids(withAll));

        var actionableWith = await RowsAsync(Scans, diagnostics: true, inventory: true, show: false, actionable: true);
        var actionableWithout = await RowsAsync(Scans, diagnostics: false, inventory: true, show: false, actionable: true);
        Assert.Equal(new[] { "high-1" }, Ids(actionableWithout));
        Assert.Equal(Ids(actionableWithout), Ids(actionableWith));
    }

    [Fact]
    public async Task The_switch_shows_the_diagnostics_and_turning_it_off_hides_them_again()
    {
        using var scope = new Scope(3, diagnostics: true, inventory: true, show: false, actionable: false);
        var panel = scope.Panel;
        await panel.InitializeAsync();
        Assert.DoesNotContain(panel.Rows, r => r.Action == InventoryAuditRow.DiagnosticAction);

        panel.ShowInventoryDiagnostics = true;
        await panel.LastLoad;
        Assert.Contains(panel.Rows, r => r.Id == "diag-sum-0" && r.Severity == "MEDIUM");
        Assert.Contains(panel.Rows, r => r.Id == "diag-0-0" && r.Severity == "INFO");

        panel.ShowInventoryDiagnostics = false;
        await panel.LastLoad;
        Assert.DoesNotContain(panel.Rows, r => r.Action == InventoryAuditRow.DiagnosticAction);
    }

    [Fact]
    public async Task A_filter_that_names_the_diagnostic_action_finds_them_with_the_switch_off_or_on()
    {
        // Integration (CUST-464): an explicit action filter that names the diagnostics wins over the hide, in the query.
        var hidden = await RowsAsync(2, diagnostics: true, inventory: false, show: false, actionable: true, actionFilter: InventoryAuditRow.DiagnosticAction);
        Assert.NotEmpty(hidden);
        Assert.All(hidden, r => Assert.Equal(InventoryAuditRow.DiagnosticAction, r.Action));

        var shown = await RowsAsync(2, diagnostics: true, inventory: false, show: true, actionable: true, actionFilter: InventoryAuditRow.DiagnosticAction);
        Assert.NotEmpty(shown);
        Assert.All(shown, r => Assert.Equal(InventoryAuditRow.DiagnosticAction, r.Action));
    }

    [Fact]
    public async Task A_MEDIUM_diagnostic_is_never_under_Actionable_only_even_with_the_switch_on()
    {
        var rows = await RowsAsync(3, diagnostics: true, inventory: true, show: true, actionable: true);

        Assert.Equal(new[] { "high-1" }, Ids(rows));
    }

    [Fact]
    public async Task Inventory_rows_carry_their_plain_label_and_a_note_while_a_scan_keeps_its_action()
    {
        var rows = await RowsAsync(2, diagnostics: false, inventory: true, show: false, actionable: false);

        var connector = rows.Single(r => r.Id == "conn-0");
        Assert.Equal("Connector inventory", connector.Title);
        Assert.Equal("connector_inventory", connector.Action);
        Assert.Equal("MCP server inventory", rows.Single(r => r.Id == "mcp-0").Title);
        Assert.Equal("ai_discovery", rows.First(r => r.Id == "scan-0").Title);

        var diagnostic = new AuditRow(Event(InventoryAuditRow.DiagnosticAction, "MEDIUM", "ai.discovery.completed"));
        Assert.Equal("Inventory diagnostic", diagnostic.Title);
        Assert.Equal(InventoryAuditRow.DiagnosticAction, diagnostic.Action);
        Assert.Equal("Inventory diagnostic", diagnostic.DetailPairs.Single(p => p.Label == InventoryAuditRow.NoteLabel).Value);
        Assert.Equal(InventoryAuditRow.DiagnosticNote, diagnostic.DetailPairs.Single(p => p.Label == "Meaning").Value);

        var record = new AuditRow(Event("skill_inventory"));
        Assert.Equal(InventoryAuditRow.RecordNote, record.DetailPairs.Single(p => p.Label == "Meaning").Value);

        var scan = new AuditRow(Event("ai_discovery"));
        Assert.DoesNotContain(scan.DetailPairs, p => p.Label == InventoryAuditRow.NoteLabel);
    }

    [Fact]
    public void The_detail_masks_a_secret_in_the_details_and_in_the_structured_json_as_the_Logs_panel_does()
    {
        var row = new AuditRow(Event(
            "hook_decision",
            details: "connector=codex api_key=sk-test-0000 result=ok",
            structured: "{\"details\":\"api_key=sk-test-0000\",\"note\":\"fine\"}"));

        Assert.DoesNotContain("sk-test-0000", row.Details, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-test-0000", row.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-test-0000", row.DetailsText, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-test-0000", row.CopyLine, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-test-0000", row.StructuredJson, StringComparison.Ordinal);
        Assert.DoesNotContain(row.Fields, f => f.Value.Contains("sk-test-0000", StringComparison.Ordinal));
        Assert.DoesNotContain(row.DetailPairs, p => p.Value.Contains("sk-test-0000", StringComparison.Ordinal));
        Assert.Contains("[redacted]", row.Details, StringComparison.Ordinal);
        Assert.Contains("[redacted]", row.StructuredJson, StringComparison.Ordinal);
        Assert.Contains("\"note\": \"fine\"", row.StructuredJson, StringComparison.Ordinal);
        Assert.Contains("connector=codex", row.Details, StringComparison.Ordinal);
    }

    [Fact]
    public void A_wordyordinary_detail_is_not_cut_and_a_plain_one_is_not_changed()
    {
        var wordy = string.Concat(Enumerable.Repeat("synthetic words ", 600));
        Assert.Equal(wordy, new AuditRow(Event("hook_decision", details: wordy)).Details);
        Assert.Equal("synthetic event 3", new AuditRow(Event("hook_decision", details: "synthetic event 3")).Details);
    }

    [Fact]
    public async Task A_1_0_10_shaped_data_set_gives_the_same_rows_and_text_whether_the_switch_is_on_or_off()
    {
        foreach (var actionable in new[] { false, true })
        {
            var off = await RowsAsync(5, diagnostics: false, inventory: false, show: false, actionable: actionable);
            var on = await RowsAsync(5, diagnostics: false, inventory: false, show: true, actionable: actionable);

            Assert.Equal(Ids(off), Ids(on));
            Assert.Equal(off.Select(r => (r.Title, r.DetailsText, r.Severity)), on.Select(r => (r.Title, r.DetailsText, r.Severity)));
        }

        var rows = await RowsAsync(5, diagnostics: false, inventory: false, show: false, actionable: false);
        var scan = rows.First(r => r.Id == "scan-0");
        Assert.Equal("ai_discovery", scan.Title);
        Assert.Equal("ai.discovery.completed", scan.DetailsText);
        Assert.Equal(11, rows.Count());
    }
}
