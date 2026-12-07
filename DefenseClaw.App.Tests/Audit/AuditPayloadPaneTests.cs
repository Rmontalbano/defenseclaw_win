using System.Globalization;
using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using Microsoft.Data.Sqlite;

namespace DefenseClaw.App.Tests.Audit;

/// <summary>
/// The inspector's JSON box on runtime 1.0.4 and later (CUST-464): a native row keeps its fields in <c>payload_json</c> and leaves <c>structured_json</c>
/// NULL, so the box used to read "(no structured payload)" on every one. It now shows what the runtime's own read rule shows, read for the selected
/// row only, masked like the rest of the pane, and says which column it came from. Rows of older runtimes read exactly as before. Synthetic rows
/// in the real DDL only.
/// </summary>
public sealed class AuditPayloadPaneTests : IDisposable
{
    private const string Secret = "sk-test-0000";
    private const string NativePayload =
        "{\"defenseclaw.finding.title\":\"Synthetic finding\",\"defenseclaw.guardrail.evidence_summary\":\"api_key=" + Secret + "\"}";

    private readonly TempDirectory _temp = new();
    private AppServices? _services;

    public void Dispose()
    {
        _services?.Dispose();
        SqlitePools.Release(_temp.Path);
        _temp.Dispose();
    }

    private string DbPath => Path.Combine(_temp.Path, "audit.db");

    private async Task<AuditPanelViewModel> PanelAsync(params (string Id, string EventName, string? Structured, string? Payload)[] rows)
    {
        AuditTestDatabase.Create(DbPath, 0);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            connection.Open();
            var second = 1;
            foreach (var (id, eventName, structured, payload) in rows)
            {
                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO audit_events (id, timestamp, action, target, actor, details, severity, structured_json, bucket, connector, event_name, payload_json)
                    VALUES ($id, $ts, 'scan-finding', 'skill:demo', 'defenseclaw', 'scanner=skill-scanner', 'HIGH', $structured, 'security.finding', NULL, $event, $payload)
                    """;
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.AddSeconds(-second++).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture) + "Z");
                command.Parameters.AddWithValue("$structured", (object?)structured ?? DBNull.Value);
                command.Parameters.AddWithValue("$event", eventName);
                command.Parameters.AddWithValue("$payload", (object?)payload ?? DBNull.Value);
                _ = command.ExecuteNonQuery();
            }
        }

        SqlitePools.Release(_temp.Path);
        _services = TestServices.Create(_temp);
        var panel = new AuditPanelViewModel(_services) { ActionableOnly = false };
        await panel.InitializeAsync();
        return panel;
    }

    private static async Task<AuditPanelViewModel> SelectAsync(AuditPanelViewModel panel, string id)
    {
        panel.SelectedRow = panel.Rows.Single(r => r.Id == id);
        await panel.LastPayloadLoad;
        return panel;
    }

    [Fact]
    public async Task A_native_row_shows_its_payload_json_masked_and_labelled_and_only_the_selected_row_is_read()
    {
        var panel = await PanelAsync(("native", "finding.observed", null, NativePayload), ("other", "finding.observed", null, NativePayload));
        var pages = _services!.Audit.PageQueryCount;
        var decoded = _services.Audit.RowsDecoded;

        // The page loaded no payload: nothing to show until a row is opened.
        Assert.All(panel.Rows, row => Assert.Null(row.SourceEvent.PayloadJsonRaw));

        await SelectAsync(panel, "native");

        Assert.Equal("payload_json", panel.PayloadColumn);
        Assert.Contains("\"defenseclaw.finding.title\": \"Synthetic finding\"", panel.PayloadText, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, panel.PayloadText, StringComparison.Ordinal);
        Assert.Contains("[redacted]", panel.PayloadText, StringComparison.Ordinal);
        Assert.Equal(pages, _services.Audit.PageQueryCount);
        Assert.Equal(decoded, _services.Audit.RowsDecoded);

        // Closing the pane empties the box and goes back to the default label.
        panel.SelectedRow = null;
        Assert.Equal("structured_json", panel.PayloadColumn);
        Assert.Equal(string.Empty, panel.PayloadText);
    }

    [Fact]
    public async Task A_row_with_structured_json_shows_it_at_once_exactly_as_before()
    {
        // 1.0.0-1.0.3 native rows (structured_json = payload) and legacy.audit.* rows keep their own structured_json.
        var panel = await PanelAsync(("old", "finding.observed", NativePayload, NativePayload), ("compat", "legacy.audit.scan.finding", "{\"k\":\"v\"}", null));

        panel.SelectedRow = panel.Rows.Single(r => r.Id == "old");
        Assert.True(panel.LastPayloadLoad.IsCompleted);
        Assert.Equal("structured_json", panel.PayloadColumn);
        Assert.Equal(panel.SelectedRow.StructuredJson, panel.PayloadText);

        await SelectAsync(panel, "compat");
        Assert.Equal("structured_json", panel.PayloadColumn);
        Assert.Equal(panel.SelectedRow!.StructuredJson, panel.PayloadText);
        Assert.Contains("\"k\": \"v\"", panel.PayloadText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_legacy_audit_row_or_a_row_with_no_payload_still_says_there_is_no_structured_payload()
    {
        var panel = await PanelAsync(("compat", "legacy.audit.connector.hook", null, NativePayload), ("empty", "hook_decision", null, null));

        await SelectAsync(panel, "compat");
        Assert.Equal("structured_json", panel.PayloadColumn);
        Assert.Equal("(no structured payload)", panel.PayloadText);

        await SelectAsync(panel, "empty");
        Assert.Equal("structured_json", panel.PayloadColumn);
        Assert.Equal("(no structured payload)", panel.PayloadText);
    }

    [Fact]
    public async Task A_read_that_fails_after_another_row_was_selected_ends_quietly_and_leaves_the_new_rows_box()
    {
        var panel = await PanelAsync(("first", "finding.observed", null, NativePayload), ("second", "finding.observed", null, NativePayload));
        var slow = new TaskCompletionSource<DefenseClaw.Core.Audit.AuditPayloadRead>(TaskCreationOptions.RunContinuationsAsynchronously);
        panel.PayloadRead = (row, _) => row.Id == "first" ? slow.Task : Task.FromResult(new DefenseClaw.Core.Audit.AuditPayloadRead("{\"k\":\"second\"}", null));

        panel.SelectedRow = panel.Rows.Single(r => r.Id == "first");
        var first = panel.LastPayloadLoad;
        await SelectAsync(panel, "second");
        Assert.Contains("second", panel.PayloadText, StringComparison.Ordinal);

        // The superseded read fails with a database error (not a cancellation): nothing escapes, and the box is still the second row's.
        slow.SetException(new SqliteException("synthetic disk I/O error", 10));
        await first;
        Assert.True(first.IsCompletedSuccessfully);
        Assert.Contains("second", panel.PayloadText, StringComparison.Ordinal);
        Assert.Equal("payload_json", panel.PayloadColumn);
    }

    [Fact]
    public async Task An_oversized_payload_json_says_so_where_the_json_would_be()
    {
        var big = "{\"pad\":\"" + new string('x', (int)DefenseClaw.Core.Audit.AuditReader.PayloadJsonLimitBytes + 10) + "\"}";
        var panel = await PanelAsync(("big", "finding.observed", null, big));

        await SelectAsync(panel, "big");

        Assert.Equal("payload_json", panel.PayloadColumn);
        Assert.StartsWith("(not shown: payload_json is", panel.PayloadText, StringComparison.Ordinal);
    }
}
