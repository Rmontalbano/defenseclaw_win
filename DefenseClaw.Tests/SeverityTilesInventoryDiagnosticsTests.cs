using System.Globalization;
using DefenseClaw.Core.Audit;
using DefenseClaw.Tests.TestSupport;

namespace DefenseClaw.Tests;

/// <summary>
/// The Overview's 24-hour severity tiles leave out the 1.0.11 inventory diagnostics (CUST-464) and stay on the covering severity index: the
/// diagnostics are counted per severity on the action index and taken off the fast per-spelling counts. Synthetic rows in the owner's shape
/// (counts only: 860 MEDIUM summaries and 15,491 INFO component rows a day, 79 per scan), never real data.
/// </summary>
public sealed class SeverityTilesInventoryDiagnosticsTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private readonly TestAuditDatabase _database = new();

    public void Dispose() => _database.Dispose();

    /// <summary>The Overview's window: 24 hours back from a moment with a fraction of a second, so the boundary-second branch runs too.</summary>
    private static AuditQuery Window(bool hide) => new() { From = Now.AddHours(-24).AddMilliseconds(500), HideInventoryDiagnostics = hide };

    private void SeedOwnerShape(bool withDiagnostics)
    {
        using var connection = _database.OpenWritable();
        using var transaction = connection.BeginTransaction();
        var n = 0;

        void Insert(DateTimeOffset at, string action, string severity, string eventName)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO audit_events (id, timestamp, action, target, actor, severity, bucket, event_name)
                VALUES ($id, $ts, $action, '', 'system', $severity, 'ai.discovery', $event)
                """;
            command.Parameters.AddWithValue("$id", "row-" + (n++).ToString(CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$ts", TestAuditDatabase.FormatTimestamp(at));
            command.Parameters.AddWithValue("$action", action);
            command.Parameters.AddWithValue("$severity", severity);
            command.Parameters.AddWithValue("$event", eventName);
            command.ExecuteNonQuery();
        }

        // Real rows in the window: 25 INFO, 4 MEDIUM, 2 HIGH, 1 CRITICAL.
        for (var i = 0; i < 25; i++)
        {
            Insert(Now.AddMinutes(-30 * i - 1), "ai_discovery", "INFO", "ai.discovery.completed");
        }

        for (var i = 0; i < 4; i++)
        {
            Insert(Now.AddHours(-i - 1), "guardrail-warn", "MEDIUM", "guardrail.verdict");
        }

        Insert(Now.AddHours(-2), "scan-finding", "HIGH", "finding.observed");
        Insert(Now.AddHours(-3), "scan-finding", "HIGH", "finding.observed");
        Insert(Now.AddHours(-4), "scan-finding", "CRITICAL", "finding.observed");

        // Older than the window: never counted.
        Insert(Now.AddHours(-30), "scan-finding", "HIGH", "finding.observed");

        if (withDiagnostics)
        {
            // 860 MEDIUM summaries and 15,491 INFO component rows across the day, in scans of 79.
            var at = Now.AddMinutes(-2);
            var medium = 0;
            var info = 0;
            while (medium < 860 || info < 15_491)
            {
                for (var row = 0; row < 79; row++)
                {
                    if (row == 0 && medium < 860)
                    {
                        Insert(at, InventoryAuditRow.DiagnosticAction, "MEDIUM", "ai.discovery.completed");
                        medium++;
                    }
                    else if (info < 15_491)
                    {
                        Insert(at, InventoryAuditRow.DiagnosticAction, "INFO", "ai_component.observed");
                        info++;
                    }
                }

                at = at.AddSeconds(-80);
            }

            // Diagnostics before the window are not taken off anything.
            Insert(Now.AddHours(-26), InventoryAuditRow.DiagnosticAction, "MEDIUM", "ai.discovery.completed");
        }

        transaction.Commit();
    }

    [Fact]
    public async Task On_the_owners_shape_the_tiles_count_only_the_rows_that_are_not_inventory_diagnostics()
    {
        SeedOwnerShape(withDiagnostics: true);
        var reader = new AuditReader(_database.Path);

        var hidden = await reader.CountBySeverityAsync(Window(hide: true));
        var all = await reader.CountBySeverityAsync(Window(hide: false));

        Assert.Equal(25, hidden[AuditSeverity.Info]);
        Assert.Equal(4, hidden[AuditSeverity.Medium]);
        Assert.Equal(2, hidden[AuditSeverity.High]);
        Assert.Equal(1, hidden[AuditSeverity.Critical]);
        Assert.Equal(32, hidden.Values.Sum());

        // Without the hide the diagnostics are all there: 860 MEDIUM and 15,491 INFO more.
        Assert.Equal(4 + 860, all[AuditSeverity.Medium]);
        Assert.Equal(25 + 15_491, all[AuditSeverity.Info]);
    }

    [Fact]
    public async Task On_a_database_with_no_diagnostics_the_tiles_are_the_same_with_or_without_the_hide()
    {
        SeedOwnerShape(withDiagnostics: false);
        var reader = new AuditReader(_database.Path);

        var hidden = await reader.CountBySeverityAsync(Window(hide: true));
        var all = await reader.CountBySeverityAsync(Window(hide: false));

        Assert.Equal(all.OrderBy(p => p.Key), hidden.OrderBy(p => p.Key));
        Assert.Equal(32, all.Values.Sum());
    }

    [Fact]
    public async Task A_level_left_with_only_diagnostics_is_no_tile_as_in_the_exact_count()
    {
        _database.InsertEvent("diag-1", Now.AddHours(-1), InventoryAuditRow.DiagnosticAction, "MEDIUM", "ai.discovery");
        _database.InsertEvent("real-1", Now.AddHours(-1), "scan-finding", "HIGH", "security.finding");
        var reader = new AuditReader(_database.Path);

        var hidden = await reader.CountBySeverityAsync(Window(hide: true));

        Assert.False(hidden.ContainsKey(AuditSeverity.Medium));
        Assert.Equal(1, hidden[AuditSeverity.High]);
    }

    [Fact]
    public async Task The_audit_panels_default_total_counts_only_the_rows_that_are_not_diagnostics()
    {
        SeedOwnerShape(withDiagnostics: true);
        var reader = new AuditReader(_database.Path);

        Assert.Equal(32, await reader.CountAsync(Window(hide: true)));
        Assert.Equal(32 + 16_351, await reader.CountAsync(Window(hide: false)));
        Assert.Equal(3, await reader.CountAsync(Window(hide: true) with { MinimumSeverity = AuditSeverity.High }));
        Assert.Equal(4 + 3, await reader.CountAsync(Window(hide: true) with { MinimumSeverity = AuditSeverity.Medium }));

        // All time: the HIGH row before the window counts, and the diagnostic before it is still left out.
        Assert.Equal(33, await reader.CountAsync(new AuditQuery { HideInventoryDiagnostics = true }));

        // A filter besides the window takes the exact statement, with the same answer.
        Assert.Equal(32, await reader.CountAsync(Window(hide: true) with { Bucket = "ai.discovery" }));
    }

    [Fact]
    public async Task The_audit_panels_default_total_stays_on_the_retention_index_and_seeks_the_diagnostics()
    {
        SeedOwnerShape(withDiagnostics: true);
        var reader = new AuditReader(_database.Path);

        var plan = await reader.ExplainAsync(Window(hide: true), AuditQueryShape.Count);

        Assert.Contains(plan, l => !l.StartsWith("diagnostics: ", StringComparison.Ordinal) && l.Contains("idx_retention_audit_events_timestamp", StringComparison.Ordinal));
        Assert.Contains(plan, l => l.StartsWith("diagnostics: ", StringComparison.Ordinal) && l.Contains("idx_audit_action_timestamp (action=? AND timestamp>?)", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, l => l.Contains("SCAN audit_events", StringComparison.Ordinal) || l.Contains("SCAN e", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_hidden_tiles_stay_on_the_covering_severity_index_and_seek_the_diagnostics_on_the_action_index()
    {
        SeedOwnerShape(withDiagnostics: true);
        var reader = new AuditReader(_database.Path);

        var plan = await reader.ExplainAsync(Window(hide: true), AuditQueryShape.CountBySeverity);

        Assert.Contains(plan, l => l.Contains("COVERING INDEX idx_audit_severity_timestamp", StringComparison.Ordinal));
        var diagnostics = plan.Where(l => l.StartsWith("diagnostics: ", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(diagnostics);
        Assert.Contains(diagnostics, l => l.Contains("USING INDEX idx_audit_action_timestamp (action=? AND timestamp>?)", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, l => l.Contains("SCAN audit_events", StringComparison.Ordinal) || l.Contains("SCAN e", StringComparison.Ordinal));
    }
}
