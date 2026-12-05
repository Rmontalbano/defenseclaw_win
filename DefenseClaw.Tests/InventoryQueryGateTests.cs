using DefenseClaw.Core.Audit;
using DefenseClaw.Tests.TestSupport;
using Microsoft.Data.Sqlite;

namespace DefenseClaw.Tests;

/// <summary>
/// The unread-count reader for a runtime that writes no inventory records (before 1.0.11) runs the statement it ran before them: no walk, no exclusion. Synthetic rows
/// from the real DDL.
/// </summary>
public sealed class InventoryQueryGateTests : IDisposable
{
    // The statement as it was before the inventory records, the literal text.
    private const string PlainSql =
        """
        SELECT (SELECT MAX(rowid) FROM audit_events),
               (SELECT COUNT(*) FROM (SELECT 1 FROM audit_events WHERE rowid > $marker LIMIT $limit))
        """;

    private static readonly DateTimeOffset Base = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly TestAuditDatabase _database = new();

    public void Dispose() => _database.Dispose();

    private void Insert(int count, string action)
    {
        using var connection = _database.OpenWritable();
        using var transaction = connection.BeginTransaction();
        for (var i = 0; i < count; i++)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO audit_events (id, timestamp, action, actor, severity) VALUES ($id, $ts, $action, 'audit_logger', 'INFO')";
            command.Parameters.AddWithValue("$id", $"{action}-{Guid.NewGuid():n}");
            command.Parameters.AddWithValue("$ts", TestAuditDatabase.FormatTimestamp(Base.AddSeconds(i)));
            command.Parameters.AddWithValue("$action", action);
            _ = command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private AuditHeadReader Reader() => new(_database.Path, probe: null, TestTimeouts.Ceiling);

    [Fact]
    public async Task Without_the_inventory_exclusion_the_head_statement_is_the_one_from_before_the_inventory_records()
    {
        Insert(3, "hook_decision");

        var plan = await Reader().ExplainAsync(excludeInventory: false);

        using var connection = _database.OpenWritable();
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + PlainSql;
        command.Parameters.AddWithValue("$marker", 0L);
        command.Parameters.AddWithValue("$limit", 100);
        var expected = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                expected.Add(reader.GetString(3));
            }
        }

        Assert.NotEmpty(plan);
        Assert.Equal(expected, plan);
        Assert.DoesNotContain(plan, line => line.StartsWith("SCAN audit_events", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Without_the_inventory_exclusion_every_row_past_the_marker_counts_up_to_the_limit()
    {
        Insert(1, "hook_decision");
        Insert(300, InventoryAuditRow.DiagnosticAction);

        var plain = await Reader().ReadAsync(1, 100, excludeInventory: false);
        var excluding = await Reader().ReadAsync(1, 100);

        Assert.Equal(301, plain.HeadRowId);
        Assert.Equal(100, plain.Newer);
        Assert.Equal(0, excluding.Newer);
    }

    [Fact]
    public async Task Both_modes_agree_on_a_database_with_no_inventory_rows()
    {
        Insert(40, "hook_decision");

        var plain = await Reader().ReadAsync(10, 100, excludeInventory: false);
        var excluding = await Reader().ReadAsync(10, 100);

        Assert.Equal(excluding, plain);
        Assert.Equal(30, plain.Newer);
    }
}
