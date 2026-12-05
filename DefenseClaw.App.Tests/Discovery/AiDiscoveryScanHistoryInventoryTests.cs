using System.Globalization;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Audit;
using Microsoft.Data.Sqlite;

namespace DefenseClaw.App.Tests.Discovery;

/// <summary>
/// The scan history and the line of counts of AI Discovery over an audit trail that also holds the 1.0.11 inventory records (about 80 diagnostic rows after
/// every real scan, and a summary row per inventory source that has the same event name and keys as a scan). The history lists real scans only, the window is
/// not used up by them, and a trail without them reads as it did on 1.0.10. Invented rows; the panel is loaded over a scratch data directory (disk phase
/// only) and never activated. The rows are shaped as runtime 1.0.4 and later write them (a native v8 row: the keys are top-level keys of <c>payload_json</c>,
/// <c>structured_json</c> is NULL, the source column is <c>system</c>, the details are the event name); the tests that name another shape say so.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class AiDiscoveryScanHistoryInventoryTests
{
    private const string State = "ai-discovery-state.0.8.10.json";

    private const string AuditSourceLabel = "Audit trail: ai.discovery bucket";

    /// <summary>
    /// One audit row to write: its action, severity, event name and attributes. The attributes go to <c>payload_json</c> (<c>structured_json</c> NULL) unless
    /// <paramref name="InStructuredJson"/> (the older shape: <c>structured_json</c>, <c>payload_json</c> NULL); with <paramref name="PayloadJson"/> the attributes go to <c>structured_json</c> and this text to <c>payload_json</c> (both columns filled).
    /// </summary>
    private sealed record Spec(DateTimeOffset At, string Action, string Severity, string EventName, string StructuredJson, string Actor, bool InStructuredJson = false, string? PayloadJson = null);

    private static string Json(string source, string result, int errors, long total, long active, long durationMs, long files) =>
        "{\"defenseclaw.ai.discovery.source\":\"" + source + "\",\"defenseclaw.ai.discovery.scan_id\":\"\",\"defenseclaw.ai.discovery.result\":\"" + result +
        "\",\"defenseclaw.ai.discovery.errors\":" + errors.ToString(CultureInfo.InvariantCulture) +
        ",\"defenseclaw.ai.discovery.duration_ms\":" + durationMs.ToString(CultureInfo.InvariantCulture) +
        ",\"defenseclaw.ai.discovery.signals_total\":" + total.ToString(CultureInfo.InvariantCulture) +
        ",\"defenseclaw.ai.discovery.active_signals\":" + active.ToString(CultureInfo.InvariantCulture) +
        ",\"defenseclaw.ai.discovery.new_signals\":0,\"defenseclaw.ai.discovery.changed_signals\":0,\"defenseclaw.ai.discovery.gone_signals\":0" +
        ",\"defenseclaw.ai.discovery.files_scanned\":" + files.ToString(CultureInfo.InvariantCulture) +
        ",\"defenseclaw.ai.discovery.dedupe_suppressed\":0,\"defenseclaw.ai.discovery.privacy_mode\":\"enhanced\"}";

    /// <summary>A real scan's summary row: action <c>ai_discovery</c>, the totals, a source of <c>scheduled</c>.</summary>
    private static Spec RealScan(DateTimeOffset at, int n) =>
        new(at, "ai_discovery", "INFO", "ai.discovery.completed", Json("scheduled", "ok", 0, 20, 100 + n, 150, 1000), "ai_discovery");

    /// <summary>The same scan row with <paramref name="padBytes"/> of padding in its attributes, so the value is bigger than the reader loads.</summary>
    private static Spec Padded(Spec scan, int padBytes) =>
        scan with { StructuredJson = scan.StructuredJson[..^1] + ",\"pad\":\"" + new string('x', padBytes) + "\"}" };

    private static Spec PlaneHealth(DateTimeOffset at) =>
        new(at, "ai_discovery", "INFO", "ai.runtime.plane_health", "{\"defenseclaw.ai.runtime.plane\":\"local\",\"defenseclaw.ai.runtime.healthy\":true}", "ai_discovery");

    /// <summary>An inventory component row (INFO, <c>ai_component.observed</c>), the bulk of what 1.0.11 writes.</summary>
    private static Spec Component(DateTimeOffset at) =>
        new(at, "local_inventory_diagnostic", "INFO", "ai_component.observed", "{\"defenseclaw.ai.component.id\":\"example\",\"defenseclaw.ai.component.product\":\"Example Agent\"}", "inventory.ai_discovery");

    /// <summary>A partial inventory snapshot's summary (MEDIUM, <c>ai.discovery.completed</c>, duration 0): it looks like a scan and is not one.</summary>
    private static Spec DiagnosticSummary(DateTimeOffset at) =>
        new(at, "local_inventory_diagnostic", "MEDIUM", "ai.discovery.completed", Json("endpoint_connector_inventory", "partial", 1, 5, 5, 0, 0), "inventory.ai_discovery");

    /// <summary>A complete inventory summary of an operator action (INFO).</summary>
    private static Spec InventorySummary(DateTimeOffset at, string action, string source) =>
        new(at, action, "INFO", "ai.discovery.completed", Json(source, "ok", 0, 3, 3, 0, 0), "inventory.ai_discovery");

    /// <summary>
    /// <paramref name="scans"/> real scans five minutes apart, the newest at <paramref name="newest"/>; after each, a diagnostic summary, <paramref name="diagnostics"/> - 1
    /// component rows, and the two complete inventory summaries (a connector and an MCP one), a second apart; and a plane-health row every third scan.
    /// </summary>
    private static List<Spec> Trail(DateTimeOffset newest, int scans, int diagnostics, bool withInventorySummaries)
    {
        var rows = new List<Spec>();
        for (var n = 0; n < scans; n++)
        {
            var at = newest.AddMinutes(-5 * (scans - 1 - n));
            rows.Add(RealScan(at, n));
            if (n % 3 == 0)
            {
                rows.Add(PlaneHealth(at.AddSeconds(30)));
            }

            if (diagnostics > 0)
            {
                rows.Add(DiagnosticSummary(at.AddSeconds(1)));
                for (var k = 1; k < diagnostics; k++)
                {
                    rows.Add(Component(at.AddSeconds(1).AddMilliseconds(k)));
                }
            }

            if (withInventorySummaries)
            {
                rows.Add(InventorySummary(at.AddSeconds(2), "connector_inventory", "endpoint_connector_inventory"));
                rows.Add(InventorySummary(at.AddSeconds(2).AddMilliseconds(1), "mcp_inventory", "endpoint_mcp_inventory"));
            }
        }

        return rows;
    }

    private static void WriteAudit(string path, IReadOnlyList<Spec> rows)
    {
        var schema = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "audit-schema.sql"));
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        using (connection)
        {
            connection.Open();
            using (var create = connection.CreateCommand())
            {
                // nosemgrep: csharp-sqli -- test helper: the DDL is the repository's own fixture and runs on a scratch database
                create.CommandText = schema;
                _ = create.ExecuteNonQuery();
            }

            using var transaction = connection.BeginTransaction();
            var index = 0;
            foreach (var row in rows)
            {
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO audit_events (id, timestamp, action, target, actor, details, severity, structured_json, payload_json, bucket, event_name, source)
                    VALUES ($id, $timestamp, $action, '', $actor, $details, $severity, $structured, $payload, 'ai.discovery', $name, 'system')
                    """;
                _ = insert.Parameters.AddWithValue("$id", "row-" + (index++).ToString("D6", CultureInfo.InvariantCulture));
                _ = insert.Parameters.AddWithValue("$timestamp", row.At.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture) + "Z");
                _ = insert.Parameters.AddWithValue("$action", row.Action);
                _ = insert.Parameters.AddWithValue("$actor", row.Actor);
                _ = insert.Parameters.AddWithValue("$details", row.EventName);
                _ = insert.Parameters.AddWithValue("$severity", row.Severity);
                _ = insert.Parameters.AddWithValue("$structured", row.InStructuredJson || row.PayloadJson is not null ? row.StructuredJson : (object)DBNull.Value);
                _ = insert.Parameters.AddWithValue("$payload", row.InStructuredJson ? (object)DBNull.Value : row.PayloadJson ?? row.StructuredJson);
                _ = insert.Parameters.AddWithValue("$name", row.EventName);
                _ = insert.ExecuteNonQuery();
            }

            transaction.Commit();
        }

    }

    private static DiscoveryScene Open(IReadOnlyList<Spec> rows, string runtime = DefenseClaw.App.Tests.Audit.InventoryRuntime.WithRecords) =>
        DiscoveryScene.Open(State, DiscoveryScene.DiscoveryOn, temp => WriteAudit(temp.File("audit.db"), rows), runtime);

    private static DateTimeOffset Newest()
    {
        var t = DateTimeOffset.UtcNow.AddMinutes(-20);
        return new DateTimeOffset(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, TimeSpan.Zero);
    }

    // ------------------------------------------------------------------------------------------ the history lists real scans only

    [Fact]
    public void The_history_lists_real_scans_and_never_an_inventory_summary()
    {
        var newest = Newest();
        var rows = Trail(newest, scans: 3, diagnostics: 4, withInventorySummaries: true);
        using var scene = Open(rows);

        scene.OnUi(() =>
        {
            var history = scene.ViewModel.ScanHistory;

            Assert.Equal(3, history.Count);
            Assert.All(history, scan =>
            {
                Assert.True(scan.IsSummary);
                Assert.Equal("scheduled", scan.Source);
                Assert.Equal(150, scan.DurationMs);
                Assert.Equal("ok", scan.Result);
                Assert.DoesNotContain("inventory", scan.Summary, StringComparison.OrdinalIgnoreCase);
            });
        });
    }

    [Fact]
    public void Thirty_scans_among_seventy_nine_diagnostics_each_still_show_the_newest_twenty_five_real_scans_newest_first()
    {
        var newest = Newest();
        var rows = Trail(newest, scans: 30, diagnostics: 79, withInventorySummaries: true);
        using var scene = Open(rows);

        scene.OnUi(() =>
        {
            var history = scene.ViewModel.ScanHistory;

            Assert.Equal(25, history.Count);
            Assert.Equal(
                Enumerable.Range(0, 25).Select(i => newest.AddMinutes(-5 * i)),
                history.Select(scan => scan.Timestamp));
            Assert.All(history, scan =>
            {
                Assert.Equal("scheduled", scan.Source);
                Assert.Equal(150, scan.DurationMs);
            });

            // The newest scan is the newest real one (n = 29: 129 active), not the inventory summaries a second after it.
            Assert.Equal(129, history[0].ActiveSignals);
            Assert.Equal(105, history[^1].ActiveSignals);
        });
    }

    [Fact]
    public void The_line_of_counts_comes_from_a_real_scan()
    {
        var newest = Newest();
        var rows = Trail(newest, scans: 30, diagnostics: 79, withInventorySummaries: true);
        using var scene = Open(rows);

        scene.OnUi(() =>
        {
            var vm = scene.ViewModel;

            Assert.True(vm.HasHeader);
            Assert.Equal("129 active", vm.HeaderChips.First().Text);
            Assert.StartsWith("The audit trail's last scan: scheduled scan,", vm.HeaderNote, StringComparison.Ordinal);
            Assert.DoesNotContain("inventory", vm.HeaderNote, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(vm.HeaderChips, chip => chip.Text.Contains("inventory", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public void A_trail_of_nothing_but_inventory_rows_has_no_scan_to_show()
    {
        var newest = Newest();
        var rows = Trail(newest, scans: 5, diagnostics: 20, withInventorySummaries: true).Where(r => r.Action != "ai_discovery").ToList();
        using var scene = Open(rows);

        scene.OnUi(() =>
        {
            Assert.Empty(scene.ViewModel.ScanHistory);
            var source = Assert.Single(scene.ViewModel.Sources, s => s.Label == AuditSourceLabel);
            Assert.False(source.Faulted);
        });
    }

    // ------------------------------------------------------------------------------------------ payload_json, the shape the runtime writes

    [Fact]
    public void A_1_0_10_trail_with_the_keys_only_in_payload_json_shows_its_scans_and_the_line_of_counts()
    {
        var newest = Newest();
        using var scene = Open(Trail(newest, scans: 12, diagnostics: 0, withInventorySummaries: false), DefenseClaw.App.Tests.Audit.InventoryRuntime.Before);

        scene.OnUi(() =>
        {
            var vm = scene.ViewModel;
            var history = vm.ScanHistory;

            Assert.Equal(12, history.Count);
            Assert.Equal(newest, history[0].Timestamp);
            Assert.All(history, scan =>
            {
                Assert.True(scan.IsSummary);
                Assert.Equal("scheduled", scan.Source);
                Assert.Equal("ok", scan.Result);
                Assert.Equal(150, scan.DurationMs);
            });

            // The newest scan is n = 11 (111 active); the oldest n = 0.
            Assert.Equal(111, history[0].ActiveSignals);
            Assert.Equal(100, history[^1].ActiveSignals);

            Assert.True(vm.HasHeader);
            Assert.Equal("111 active", vm.HeaderChips.First().Text);
            Assert.StartsWith("The audit trail's last scan: scheduled scan,", vm.HeaderNote, StringComparison.Ordinal);

            var source = Assert.Single(vm.Sources, s => s.Label == AuditSourceLabel);
            Assert.True(source.Available);
            Assert.False(source.Faulted);
            Assert.Equal("12 recent scan events", source.Detail);
        });
    }

    [Fact]
    public void The_1_0_11_shape_with_seventy_nine_payload_only_inventory_rows_a_scan_lists_only_the_real_scans_newest_first()
    {
        var newest = Newest();
        using var scene = Open(Trail(newest, scans: 8, diagnostics: 79, withInventorySummaries: true));

        scene.OnUi(() =>
        {
            var history = scene.ViewModel.ScanHistory;

            Assert.Equal(8, history.Count);
            Assert.Equal(
                Enumerable.Range(0, 8).Select(i => newest.AddMinutes(-5 * i)),
                history.Select(scan => scan.Timestamp));
            Assert.Equal(Enumerable.Range(0, 8).Select(i => (long?)(107 - i)), history.Select(scan => scan.ActiveSignals));
            Assert.All(history, scan =>
            {
                Assert.Equal("scheduled", scan.Source);
                Assert.Equal("ok", scan.Result);
                Assert.Equal(150, scan.DurationMs);
            });
            Assert.Equal("107 active", scene.ViewModel.HeaderChips.First().Text);
        });
    }

    [Fact]
    public void A_scan_row_whose_payload_json_is_over_the_limit_is_not_listed_and_nothing_faults()
    {
        var newest = Newest();
        var rows = Trail(newest, scans: 5, diagnostics: 0, withInventorySummaries: false);
        var oversizedIndex = rows.FindIndex(r => r.EventName == "ai.discovery.completed" && r.At == newest.AddMinutes(-10));
        Assert.True(oversizedIndex >= 0);
        var oversizedAt = rows[oversizedIndex].At;
        rows[oversizedIndex] = Padded(rows[oversizedIndex], (int)AuditReader.PayloadJsonLimitBytes + 1024);
        using var scene = Open(rows);

        scene.OnUi(() =>
        {
            var vm = scene.ViewModel;

            // The row's keys cannot be read, so it is not a scan the history can show; the other four are.
            Assert.Equal(4, vm.ScanHistory.Count);
            Assert.DoesNotContain(vm.ScanHistory, scan => scan.Timestamp == oversizedAt);
            Assert.Equal(newest, vm.ScanHistory[0].Timestamp);
            Assert.Equal("104 active", vm.HeaderChips.First().Text);

            var source = Assert.Single(vm.Sources, s => s.Label == AuditSourceLabel);
            Assert.False(source.Faulted);
        });
    }

    [Fact]
    public void A_row_with_the_keys_in_structured_json_and_nothing_in_payload_json_still_lists_as_a_scan()
    {
        // The shape of the rows from before runtime 1.0.4 (and of this suite's first fixtures).
        var newest = Newest();
        var rows = Trail(newest, scans: 4, diagnostics: 0, withInventorySummaries: false)
            .Select(r => r with { InStructuredJson = true })
            .ToList();
        using var scene = Open(rows, DefenseClaw.App.Tests.Audit.InventoryRuntime.Before);

        scene.OnUi(() =>
        {
            var history = scene.ViewModel.ScanHistory;

            Assert.Equal(4, history.Count);
            Assert.All(history, scan =>
            {
                Assert.Equal("scheduled", scan.Source);
                Assert.Equal(150, scan.DurationMs);
            });
            Assert.Equal(103, history[0].ActiveSignals);
            Assert.Equal("103 active", scene.ViewModel.HeaderChips.First().Text);
        });
    }

    [Fact]
    public void When_a_row_has_both_columns_the_structured_json_wins()
    {
        var newest = Newest();
        var scan = RealScan(newest, 0) with { PayloadJson = Json("process", "failed", 3, 99, 999, 4242, 5) };
        using var scene = Open(new[] { scan });

        scene.OnUi(() =>
        {
            var only = Assert.Single(scene.ViewModel.ScanHistory);

            Assert.Equal("scheduled", only.Source);
            Assert.Equal("ok", only.Result);
            Assert.Equal(150, only.DurationMs);
            Assert.Equal(100, only.ActiveSignals);
        });
    }

    [Fact]
    public void A_database_without_a_payload_json_column_still_shows_the_scans_of_structured_json()
    {
        var newest = Newest();
        var rows = Trail(newest, scans: 3, diagnostics: 0, withInventorySummaries: false).Select(r => r with { InStructuredJson = true }).ToList();
        using var scene = DiscoveryScene.Open(
            State,
            DiscoveryScene.DiscoveryOn,
            temp =>
            {
                var path = temp.File("audit.db");
                WriteAudit(path, rows);
                using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
                {
                    connection.Open();
                    using var drop = connection.CreateCommand();
                    drop.CommandText = "ALTER TABLE audit_events DROP COLUMN payload_json";
                    _ = drop.ExecuteNonQuery();
                }
            },
            DefenseClaw.App.Tests.Audit.InventoryRuntime.Before);

        scene.OnUi(() =>
        {
            Assert.Equal(3, scene.ViewModel.ScanHistory.Count);
            var source = Assert.Single(scene.ViewModel.Sources, s => s.Label == AuditSourceLabel);
            Assert.False(source.Faulted);
            Assert.True(source.Available);
        });
    }

    // ------------------------------------------------------------------------------------------ a 1.0.10-shaped bucket

    [Fact]
    public void A_bucket_without_inventory_rows_gives_the_same_history_as_with_them()
    {
        var newest = Newest();
        using var plain = Open(Trail(newest, scans: 12, diagnostics: 0, withInventorySummaries: false));
        using var busy = Open(Trail(newest, scans: 12, diagnostics: 79, withInventorySummaries: true));

        var before = plain.OnUi(() => plain.ViewModel.ScanHistory.ToArray());
        var after = busy.OnUi(() => busy.ViewModel.ScanHistory.ToArray());

        Assert.Equal(12, before.Length);
        Assert.Equal(before, after);
    }

    [Fact]
    public void A_bucket_without_inventory_rows_lists_real_scans_as_it_did_before_the_filter()
    {
        var newest = Newest();
        using var scene = Open(Trail(newest, scans: 30, diagnostics: 0, withInventorySummaries: false));

        scene.OnUi(() =>
        {
            Assert.Equal(25, scene.ViewModel.ScanHistory.Count);
            Assert.Equal(newest, scene.ViewModel.ScanHistory[0].Timestamp);
            Assert.Equal(129, scene.ViewModel.ScanHistory[0].ActiveSignals);
        });
    }

    // ------------------------------------------------------------------------------------------ the owner's machine

    [Fact]
    public void The_owners_machine_shape_shows_no_new_warning_or_attention_text_in_the_panel()
    {
        // One connector, diagnostics dominating (about 79 a scan, a MEDIUM summary among them), a connector and an MCP inventory summary, real scans every five minutes.
        var newest = Newest();
        using var before = Open(Trail(newest, scans: 30, diagnostics: 0, withInventorySummaries: false));
        using var after = Open(Trail(newest, scans: 30, diagnostics: 79, withInventorySummaries: true));

        (string Label, string Detail, bool Available, bool Faulted, string Key)[] Sources(DiscoveryScene scene) =>
            scene.OnUi(() => scene.ViewModel.Sources.Select(s => (s.Label, s.Detail, s.Available, s.Faulted, s.AvailabilityKey)).ToArray());

        var sourcesBefore = Sources(before);
        var sourcesAfter = Sources(after);

        // The source rows are the same words, the same amber or neutral tone.
        Assert.Equal(sourcesBefore, sourcesAfter);
        var audit = Assert.Single(sourcesAfter, s => s.Label == AuditSourceLabel);
        Assert.True(audit.Available);
        Assert.False(audit.Faulted);
        Assert.Equal("Ok", audit.Key);
        Assert.Equal("25 recent scan events", audit.Detail);

        after.OnUi(() =>
        {
            var vm = after.ViewModel;
            var b = before.ViewModel;

            Assert.Equal(b.HeaderNote.Length > 0, vm.HeaderNote.Length > 0);
            Assert.Equal(b.HeaderChips.Select(c => (c.Text, c.ToneKey)), vm.HeaderChips.Select(c => (c.Text, c.ToneKey)));
            Assert.Equal(b.HasChangesBlockedReason, vm.HasChangesBlockedReason);
            Assert.Equal(b.ChangesBlockedReason, vm.ChangesBlockedReason);
            Assert.True(vm.Trust.IsTrusted);
            Assert.Null(vm.ChangesBlockedReason);

            // No text of the panel names the inventory records, a partial result or an error.
            var text = string.Join('\n', vm.Sources.Select(s => s.Label + " " + s.Detail).Concat(vm.HeaderChips.Select(c => c.Text)).Append(vm.HeaderNote));
            Assert.DoesNotContain("inventory", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("partial", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Could not", text, StringComparison.Ordinal);
        });
    }
}
