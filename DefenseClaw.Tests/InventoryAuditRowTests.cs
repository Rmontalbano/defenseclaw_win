using DefenseClaw.Core.Audit;
using DefenseClaw.Tests.TestSupport;
using Microsoft.Data.Sqlite;

namespace DefenseClaw.Tests;

/// <summary>
/// The 1.0.11 inventory audit rows (<see cref="InventoryAuditRow"/>): their labels, that they are never actionable, that the filters leave them out in SQL
/// (so they never use up a page, a window or a head walk), and that a database without them reads exactly as before. Synthetic rows from the real DDL;
/// the proportions are the measured ones (about 79 diagnostic rows for every real scan row).
/// </summary>
public sealed class InventoryAuditRowTests : IDisposable
{
    private static readonly DateTimeOffset Base = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static readonly string[] InventoryActions =
    {
        "connector_inventory", "mcp_inventory", "skill_inventory", "plugin_inventory", "agent_inventory", "local_inventory_diagnostic",
    };

    private readonly TestAuditDatabase _database = new();
    private readonly List<IDisposable> _disposables = new();

    public void Dispose()
    {
        foreach (var item in _disposables)
        {
            item.Dispose();
        }

        _database.Dispose();
    }

    /// <summary>One synthetic row for <see cref="Insert"/>.</summary>
    private sealed record Row(string Id, int Second, string Action, string Severity, string Bucket, string EventName, string? Details = null, string Actor = "gateway");

    /// <summary>Inserts rows in order, in one transaction (a connection a row would be far too slow for thousands).</summary>
    private static void Insert(TestAuditDatabase database, IEnumerable<Row> rows)
    {
        using var connection = database.OpenWritable();
        using var transaction = connection.BeginTransaction();
        foreach (var row in rows)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO audit_events (id, timestamp, action, target, actor, details, severity, bucket, event_name, connector, source, signal)
                VALUES ($id, $ts, $action, '', $actor, $details, $severity, $bucket, $eventName, NULL, 'system', 'logs')
                """;
            command.Parameters.AddWithValue("$id", row.Id);
            command.Parameters.AddWithValue("$ts", TestAuditDatabase.FormatTimestamp(Base.AddSeconds(row.Second)));
            command.Parameters.AddWithValue("$action", row.Action);
            command.Parameters.AddWithValue("$actor", row.Actor);
            command.Parameters.AddWithValue("$details", (object?)row.Details ?? DBNull.Value);
            command.Parameters.AddWithValue("$severity", row.Severity);
            command.Parameters.AddWithValue("$bucket", row.Bucket);
            command.Parameters.AddWithValue("$eventName", row.EventName);
            _ = command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static Row Real(string id, int second, string severity = "INFO") =>
        new(id, second, "ai_discovery", severity, "ai.discovery", "ai.discovery.completed", "scan done", "ai_discovery");

    private static Row Component(string id, int second) =>
        new(id, second, InventoryAuditRow.DiagnosticAction, "INFO", "ai.discovery", "ai_component.observed", "ai_component.observed", "inventory.ai_discovery");

    private static Row DiagnosticSummary(string id, int second) =>
        new(id, second, InventoryAuditRow.DiagnosticAction, "MEDIUM", "ai.discovery", "ai.discovery.completed", "ai.discovery.completed", "inventory.ai_discovery");

    /// <summary>
    /// <paramref name="realRows"/> real scan rows, each followed by <paramref name="perReal"/> diagnostic rows (a MEDIUM summary and INFO components), the way a
    /// busy machine writes them. Ids: <c>real-NNN</c> and <c>inv-NNN-KK</c>. A real row is HIGH when <paramref name="loud"/> says so.
    /// </summary>
    private static IEnumerable<Row> Mixed(int realRows, int perReal, Func<int, bool>? loud = null)
    {
        var second = 0;
        for (var n = 0; n < realRows; n++)
        {
            yield return Real($"real-{n:000}", second++, loud is not null && loud(n) ? "HIGH" : "INFO");
            for (var k = 0; k < perReal; k++)
            {
                yield return k == 0 ? DiagnosticSummary($"inv-{n:000}-{k:00}", second++) : Component($"inv-{n:000}-{k:00}", second++);
            }
        }
    }

    private static IEnumerable<string> RealIds(int count) => Enumerable.Range(0, count).Select(n => $"real-{n:000}");

    private static AuditEvent AuditRow(string action, string? severity, string? details = null) =>
        new() { Id = "x", Timestamp = DateTimeOffset.UnixEpoch, RawTimestamp = string.Empty, Action = action, Severity = severity, Details = details };

    // ------------------------------------------------------------------ labels

    [Theory]
    [InlineData("connector_inventory", "Connector inventory")]
    [InlineData("mcp_inventory", "MCP server inventory")]
    [InlineData("skill_inventory", "Skill inventory")]
    [InlineData("plugin_inventory", "Plugin inventory")]
    [InlineData("agent_inventory", "Agent inventory")]
    [InlineData("local_inventory_diagnostic", "Inventory diagnostic")]
    [InlineData("MCP_INVENTORY", "MCP server inventory")]
    [InlineData("  skill_inventory  ", "Skill inventory")]
    public void Each_inventory_action_has_its_plain_label(string action, string label)
    {
        Assert.Equal(label, InventoryAuditRow.LabelOf(action));
        Assert.True(InventoryAuditRow.IsInventory(action));
    }

    [Theory]
    [InlineData("ai_discovery")]
    [InlineData("hook_decision")]
    [InlineData("inventory")]
    [InlineData("mcp-set")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Any_other_action_is_not_inventory_and_has_no_label(string? action)
    {
        Assert.Null(InventoryAuditRow.LabelOf(action));
        Assert.False(InventoryAuditRow.IsInventory(action));
        Assert.Empty(InventoryAuditRow.Notes(action));
    }

    [Fact]
    public void Only_the_diagnostic_action_is_a_diagnostic()
    {
        Assert.True(InventoryAuditRow.IsDiagnostic("local_inventory_diagnostic"));
        Assert.True(InventoryAuditRow.IsDiagnostic(" LOCAL_INVENTORY_DIAGNOSTIC "));
        Assert.False(InventoryAuditRow.IsDiagnostic("mcp_inventory"));
        Assert.False(InventoryAuditRow.IsDiagnostic(null));
        Assert.Contains("Incomplete", InventoryAuditRow.Notes("local_inventory_diagnostic").Single(n => n.Key == "Meaning").Value, StringComparison.Ordinal);
        Assert.DoesNotContain("Incomplete", InventoryAuditRow.Notes("mcp_inventory").Single(n => n.Key == "Meaning").Value, StringComparison.Ordinal);
    }

    [Fact]
    public void The_default_for_the_diagnostics_is_one_constant_and_it_is_hidden()
    {
        Assert.False(InventoryAuditRow.ShowDiagnosticsByDefault);
        Assert.Equal("Inventory diagnostics", InventoryAuditRow.DiagnosticsToggleLabel);
    }

    [Fact]
    public void The_exclusion_predicate_keeps_a_null_action_and_binds_nothing()
    {
        // (action IS NULL OR action NOT IN (...)): a NULL must not fall out of a NOT IN.
        var all = InventoryAuditRow.SqlExclusion("e.action", allInventory: true);
        var diagnostics = InventoryAuditRow.SqlExclusion("e.action", allInventory: false);

        Assert.Contains("e.action IS NULL", all, StringComparison.Ordinal);
        Assert.Contains("e.action IS NULL", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("$", all, StringComparison.Ordinal);
        Assert.Contains("'mcp_inventory'", all, StringComparison.Ordinal);
        Assert.DoesNotContain("'mcp_inventory'", diagnostics, StringComparison.Ordinal);
        Assert.Contains("'local_inventory_diagnostic'", diagnostics, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ never actionable

    [Theory]
    [InlineData("INFO")]
    [InlineData("LOW")]
    [InlineData("MEDIUM")]
    [InlineData("WARNING")]
    [InlineData("HIGH")]
    [InlineData("CRITICAL")]
    [InlineData("ERROR")]
    [InlineData(null)]
    public void An_inventory_row_is_never_actionable_at_any_severity(string? severity)
    {
        foreach (var action in InventoryActions)
        {
            Assert.False(ActionableRule.IsActionable(AuditRow(action, severity)), $"{action} at {severity}");
            Assert.False(ActionableRule.IsActionable(AuditRow(action, severity, "error failed blocked panic")), $"{action} at {severity} with tokens");
            Assert.False(ActionableRule.IsActionable(severity, "error failed", action, string.Empty, "error: blocked"), $"{action} at {severity} (5 args)");
            Assert.False(ActionableRule.IsActionable(severity, null, action, null, null), $"{action} at {severity} (5 args, no text)");
        }
    }

    [Fact]
    public void The_managed_inventory_actions_are_never_actionable_either()
    {
        foreach (var action in InventoryAuditRow.Actions)
        {
            Assert.False(ActionableRule.IsActionable(AuditRow(action, "CRITICAL", "error")), action);
        }
    }

    [Fact]
    public void A_real_scan_row_beside_them_keeps_the_rule_it_had()
    {
        Assert.True(ActionableRule.IsActionable(AuditRow("ai_discovery", "HIGH")));
        Assert.True(ActionableRule.IsActionable(AuditRow("ai_discovery", "INFO", "scan failed")));
        Assert.False(ActionableRule.IsActionable(AuditRow("ai_discovery", "MEDIUM", "scan done")));
        Assert.True(ActionableRule.IsActionable("INFO", "error", "ai_discovery", string.Empty, "x"));
    }

    // ------------------------------------------------------------------ type

    [Fact]
    public void An_inventory_action_has_the_type_inventory_not_the_word_inside_its_name()
    {
        foreach (var action in InventoryAuditRow.Actions)
        {
            Assert.Equal("inventory", AuditTargetType.FromAction(action));
        }

        // mcp_inventory and skill_inventory would otherwise be an mcp and a skill row.
        Assert.Equal("inventory", AuditTargetType.FromAction("MCP_INVENTORY"));
        Assert.Equal("mcp", AuditTargetType.FromAction("mcp-set"));
    }

    [Fact]
    public void Type_is_decided_by_the_same_table_in_code_and_in_sql_for_inventory_actions()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        foreach (var action in InventoryAuditRow.Actions.Concat(new[] { "MCP_INVENTORY", "ai_discovery", "skill-block" }))
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {AuditTargetType.SqlCase("$action")}";
            command.Parameters.AddWithValue("$action", action);
            Assert.Equal(AuditTargetType.FromAction(action), (string)command.ExecuteScalar()!);
        }
    }

    [Fact]
    public async Task The_type_inventory_search_returns_the_inventory_rows_through_sql()
    {
        Insert(_database, new[]
        {
            Real("real-000", 0),
            new Row("mcp", 1, "mcp_inventory", "INFO", "ai.discovery", "ai.discovery.completed"),
            new Row("skill", 2, "skill_inventory", "INFO", "ai.discovery", "ai.discovery.completed"),
            Component("diag", 3),
            new Row("real-mcp", 4, "mcp-set", "INFO", "enforcement.action", "mcp.set"),
        });
        var reader = new AuditReader(_database.Path);

        var typed = await reader.QueryAsync(new AuditQuery().WithSearch(SearchQuery.Parse("type:inventory")));
        Assert.Equal(new[] { "diag", "skill", "mcp" }, typed.Events.Select(e => e.Id));

        var filtered = await reader.QueryAsync(new AuditQuery
        {
            FieldFilters = new[] { new AuditFieldFilter(AuditField.Type, "inventory") },
        });
        Assert.Equal(new[] { "diag", "skill", "mcp" }, filtered.Events.Select(e => e.Id));

        // A mcp_inventory row is no longer an "mcp" row; mcp-set still is.
        Assert.Equal(new[] { "real-mcp" }, (await reader.QueryAsync(new AuditQuery().WithSearch(SearchQuery.Parse("type:mcp")))).Events.Select(e => e.Id));
    }

    // ------------------------------------------------------------------ the filters, in sql

    [Fact]
    public async Task A_default_query_reads_every_row()
    {
        Insert(_database, Mixed(5, 10));
        var reader = new AuditReader(_database.Path);

        var page = await reader.QueryAsync(new AuditQuery { Limit = 500 });

        Assert.Equal(55, page.Events.Count);
        Assert.Equal(55, await reader.CountAsync(new AuditQuery()));
    }

    [Fact]
    public async Task Hiding_the_diagnostics_keeps_the_real_rows_and_the_other_inventory_rows()
    {
        Insert(_database, new[]
        {
            Real("real-000", 0),
            Component("diag-a", 1),
            DiagnosticSummary("diag-b", 2),
            new Row("conn", 3, "connector_inventory", "INFO", "ai.discovery", "ai_component.observed"),
            new Row("mcp", 4, "mcp_inventory", "INFO", "ai.discovery", "ai.discovery.completed"),
        });
        var reader = new AuditReader(_database.Path);

        var hidden = await reader.QueryAsync(new AuditQuery { HideInventoryDiagnostics = true });
        var excluded = await reader.QueryAsync(new AuditQuery { ExcludeInventory = true });
        var both = await reader.QueryAsync(new AuditQuery { ExcludeInventory = true, HideInventoryDiagnostics = true });

        Assert.Equal(new[] { "mcp", "conn", "real-000" }, hidden.Events.Select(e => e.Id));
        Assert.Equal(new[] { "real-000" }, excluded.Events.Select(e => e.Id));
        Assert.Equal(new[] { "real-000" }, both.Events.Select(e => e.Id));
    }

    [Fact]
    public async Task Diagnostics_do_not_use_up_the_page_limit()
    {
        // 150 real rows with 79 diagnostic rows after each: 12,000 rows, a page of 100.
        Insert(_database, Mixed(150, 79));
        var reader = new AuditReader(_database.Path);

        var plain = await reader.QueryAsync(new AuditQuery { Limit = 100 });
        var excluded = await reader.QueryAsync(new AuditQuery { Limit = 100, ExcludeInventory = true });
        var hidden = await reader.QueryAsync(new AuditQuery { Limit = 100, HideInventoryDiagnostics = true });

        // Without a flag the page is nearly all diagnostics; with one, a full page of real rows, newest first.
        Assert.True(plain.Events.Count(e => e.Action == "ai_discovery") <= 2);
        Assert.Equal(100, excluded.Events.Count);
        Assert.All(excluded.Events, e => Assert.Equal("ai_discovery", e.Action));
        Assert.Equal(RealIds(150).Reverse().Take(100), excluded.Events.Select(e => e.Id));
        Assert.True(excluded.HasMore);

        // Every inventory row here is a diagnostic, so hiding only them gives the same page.
        Assert.Equal(excluded.Events.Select(e => e.Id), hidden.Events.Select(e => e.Id));
    }

    [Fact]
    public async Task The_cursor_walk_with_the_flag_visits_every_real_row_once()
    {
        Insert(_database, Mixed(60, 79));
        var reader = new AuditReader(_database.Path);

        var seen = new List<string>();
        AuditCursor? cursor = null;
        for (var calls = 0; calls < 20; calls++)
        {
            var page = await reader.QueryAsync(new AuditQuery { Limit = 25, ExcludeInventory = true, After = cursor });
            seen.AddRange(page.Events.Select(e => e.Id));
            if (!page.HasMore)
            {
                break;
            }

            cursor = page.NextCursor;
        }

        Assert.Equal(RealIds(60).Reverse(), seen);
    }

    [Fact]
    public async Task The_total_honours_both_flags()
    {
        Insert(_database, new[]
        {
            Real("real-000", 0),
            Real("real-001", 1),
            Component("diag-a", 2),
            Component("diag-b", 3),
            DiagnosticSummary("diag-c", 4),
            new Row("mcp", 5, "mcp_inventory", "INFO", "ai.discovery", "ai.discovery.completed"),
        });
        var reader = new AuditReader(_database.Path);

        Assert.Equal(6, await reader.CountAsync(new AuditQuery()));
        Assert.Equal(3, await reader.CountAsync(new AuditQuery { HideInventoryDiagnostics = true }));
        Assert.Equal(2, await reader.CountAsync(new AuditQuery { ExcludeInventory = true }));
        Assert.Equal(2, await reader.CountAsync(new AuditQuery { ExcludeInventory = true, HideInventoryDiagnostics = true }));
    }

    [Fact]
    public async Task The_total_with_a_window_and_a_minimum_severity_honours_the_flags()
    {
        // A window plus a minimum severity is the shape the per-spelling fast count serves; the flag must still count there.
        Insert(_database, new[]
        {
            Real("real-000", 10, "HIGH"),
            DiagnosticSummary("diag-a", 11),
            DiagnosticSummary("diag-b", 12),
            new Row("diag-high", 13, InventoryAuditRow.DiagnosticAction, "HIGH", "ai.discovery", "ai.discovery.completed"),
        });
        var reader = new AuditReader(_database.Path);
        var window = new AuditQuery { From = Base.AddMinutes(-5), To = Base.AddHours(1), MinimumSeverity = AuditSeverity.Medium };

        Assert.Equal(4, await reader.CountAsync(window));
        Assert.Equal(1, await reader.CountAsync(window with { HideInventoryDiagnostics = true }));
        Assert.Equal(1, await reader.CountAsync(window with { ExcludeInventory = true }));

        var tiles = await reader.CountBySeverityAsync(window with { HideInventoryDiagnostics = true });
        Assert.Equal(1, tiles.Values.Sum());
    }

    [Fact]
    public void The_page_key_and_the_count_key_differ_with_the_flag()
    {
        var plain = new AuditQuery { Limit = 50 };
        var hide = plain with { HideInventoryDiagnostics = true };
        var exclude = plain with { ExcludeInventory = true };

        Assert.NotEqual(plain.PageKey(), hide.PageKey());
        Assert.NotEqual(plain.PageKey(), exclude.PageKey());
        Assert.NotEqual(hide.PageKey(), exclude.PageKey());
        Assert.NotEqual(plain.CountKey(), hide.CountKey());
        Assert.NotEqual(plain.CountKey(), exclude.CountKey());
        Assert.Equal(plain.PageKey(), (plain with { }).PageKey());
    }

    [Fact]
    public async Task The_remembered_answer_of_one_query_is_never_given_to_the_other()
    {
        Insert(_database, Mixed(3, 5));
        var probe = new AuditChangeProbe(_database.Path);
        _disposables.Add(probe);
        var reader = new AuditReader(_database.Path, probe: probe);

        var all1 = await reader.QueryAsync(new AuditQuery { Limit = 100 });
        var real1 = await reader.QueryAsync(new AuditQuery { Limit = 100, HideInventoryDiagnostics = true });
        var all2 = await reader.QueryAsync(new AuditQuery { Limit = 100 });
        var real2 = await reader.QueryAsync(new AuditQuery { Limit = 100, HideInventoryDiagnostics = true });

        Assert.Equal(18, all1.Events.Count);
        Assert.Equal(3, real1.Events.Count);
        Assert.Equal(18, all2.Events.Count);
        Assert.Equal(3, real2.Events.Count);

        Assert.Equal(18, await reader.CountAsync(new AuditQuery()));
        Assert.Equal(3, await reader.CountAsync(new AuditQuery { HideInventoryDiagnostics = true }));
        Assert.Equal(18, await reader.CountAsync(new AuditQuery()));
    }

    // ------------------------------------------------------------------ the Events stream

    [Fact]
    public async Task The_events_stream_with_the_flag_does_not_spend_its_limit_on_diagnostics()
    {
        Insert(_database, Mixed(40, 79));
        var reader = new EventStreamReader(_database.Path, 100);

        var shown = await reader.ReadAsync(EventStreamKind.Events, false, true, null, default);

        Assert.Equal(EventStreamStatus.Ok, shown.Status);
        Assert.Equal(40, shown.Rows.Count);
        Assert.All(shown.Rows, row => Assert.Equal("ai_discovery", row.Action));
    }

    [Fact]
    public async Task The_events_stream_without_the_flag_reads_what_it_always_read()
    {
        Insert(_database, Mixed(40, 79));
        var reader = new EventStreamReader(_database.Path, 100);

        var old = await reader.ReadAsync(EventStreamKind.Events);
        var explicitOff = await new EventStreamReader(_database.Path, 100).ReadAsync(EventStreamKind.Events, false, false, null, default);

        // The 100 newest rows of 3,200, nearly all of them diagnostics.
        Assert.Equal(100, old.Rows.Count);
        Assert.True(old.Rows.Count(r => r.Action == "ai_discovery") <= 2);
        Assert.Equal(old.Rows.Select(r => r.Id), explicitOff.Rows.Select(r => r.Id));
    }

    [Fact]
    public async Task The_events_stream_remembers_the_two_answers_apart()
    {
        Insert(_database, Mixed(5, 20));
        var probe = new AuditChangeProbe(_database.Path);
        _disposables.Add(probe);
        var reader = new EventStreamReader(_database.Path, 500, probe: probe);

        var all = await reader.ReadAsync(EventStreamKind.Events);
        var real = await reader.ReadAsync(EventStreamKind.Events, false, true, null, default);
        var allAgain = await reader.ReadAsync(EventStreamKind.Events);

        Assert.Equal(105, all.Rows.Count);
        Assert.Equal(5, real.Rows.Count);
        Assert.Equal(105, allAgain.Rows.Count);
    }

    [Fact]
    public async Task No_inventory_row_is_an_actionable_stream_event_at_any_severity()
    {
        Insert(_database, new[]
        {
            new Row("diag-medium", 1, InventoryAuditRow.DiagnosticAction, "MEDIUM", "ai.discovery", "ai.discovery.completed", "error partial"),
            new Row("diag-high", 2, InventoryAuditRow.DiagnosticAction, "HIGH", "ai.discovery", "ai.discovery.completed", "failed"),
            new Row("mcp-critical", 3, "mcp_inventory", "CRITICAL", "ai.discovery", "ai.discovery.completed", "error"),
            Real("real-high", 4, "HIGH"),
        });
        var reader = new EventStreamReader(_database.Path);

        var result = await reader.ReadAsync(EventStreamKind.Events);

        Assert.Equal(4, result.Rows.Count);
        Assert.All(result.Rows.Where(r => InventoryAuditRow.IsInventory(r.Action)), r => Assert.False(r.IsActionable, r.Id));
        Assert.True(result.Rows.Single(r => r.Id == "real-high").IsActionable);
    }

    [Fact]
    public async Task The_events_plan_with_the_flag_still_walks_the_timestamp_index_with_no_sort()
    {
        Insert(_database, Mixed(3, 5));

        var plan = await new EventStreamReader(_database.Path).ExplainAsync(EventStreamKind.Events, false, true, default);

        Assert.Contains(plan, line => line.Contains("idx_audit_timestamp", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, line => line.Contains("TEMP B-TREE", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ the sidebar head

    private AuditHeadReader Head(string? path = null)
    {
        var target = path ?? _database.Path;
        var probe = new AuditChangeProbe(target);
        _disposables.Add(probe);
        return new AuditHeadReader(target, probe, TestTimeouts.Ceiling);
    }

    [Fact]
    public async Task The_unread_count_skips_inventory_rows_past_the_marker_and_counts_the_others()
    {
        Insert(_database, new[] { Real("real-000", 0), Real("real-001", 1) });
        var marker = (await Head().ReadAsync(long.MaxValue, 0)).HeadRowId;
        Assert.Equal(2, marker);

        // Past the marker: two other rows among 200 inventory rows.
        var after = new List<Row>();
        for (var i = 0; i < 100; i++)
        {
            after.Add(Component($"inv-a-{i:000}", 10 + i));
        }

        after.Add(Real("real-002", 200));
        after.Add(new Row("mcp", 201, "mcp_inventory", "MEDIUM", "ai.discovery", "ai.discovery.completed"));
        for (var i = 0; i < 100; i++)
        {
            after.Add(DiagnosticSummary($"inv-b-{i:000}", 300 + i));
        }

        after.Add(new Row("hook", 500, "hook_decision", "INFO", "guardrail.evaluation", "guardrail.evaluated"));
        Insert(_database, after);

        var head = await Head().ReadAsync(marker, 100);

        Assert.Equal(AuditHeadStatus.Ok, head.Status);
        Assert.Equal(marker + after.Count, head.HeadRowId);
        Assert.Equal(2, head.Newer);
    }

    [Fact]
    public async Task The_unread_count_of_a_marker_behind_only_inventory_rows_is_zero()
    {
        Insert(_database, new[] { Real("real-000", 0) });
        Insert(_database, Enumerable.Range(0, 300).Select(i => Component($"inv-{i:000}", 10 + i)));

        var head = await Head().ReadAsync(1, 100);

        Assert.Equal(301, head.HeadRowId);
        Assert.Equal(0, head.Newer);
    }

    [Fact]
    public async Task The_unread_count_is_still_bounded_by_its_limit()
    {
        Insert(_database, Enumerable.Range(0, 150).Select(i => Real($"real-{i:000}", i)));

        Assert.Equal(100, (await Head().ReadAsync(0, 100)).Newer);
        Assert.Equal(0, (await Head().ReadAsync(0, 0)).Newer);
    }

    [Fact]
    public async Task The_unread_count_saturates_when_the_walk_ends_inside_inventory_rows_with_more_rows_beyond_it()
    {
        var limit = AuditHeadReader.InventoryWalkLimit;

        // Inside the walk: the marker row, limit - 10 inventory rows, two real rows.
        Insert(_database, new[] { Real("marker", 0) });
        Insert(_database, Enumerable.Range(0, limit - 10).Select(i => Component($"inv-{i}", 10 + i)));
        Insert(_database, new[] { Real("near-1", limit + 20), Real("near-2", limit + 21) });
        Assert.Equal(2, (await Head().ReadAsync(1, 100)).Newer);

        // Beyond it: the real rows lie further from the marker than the walk goes, so it cannot count them; it reports the limit (the badge's "99+")
        // rather than the 0 it found, which real rows past a long run of inventory records would contradict.
        using var far = new TestAuditDatabase();
        Insert(far, new[] { Real("marker", 0) });
        Insert(far, Enumerable.Range(0, limit).Select(i => Component($"inv-{i}", 10 + i)));
        Insert(far, new[] { Real("far-1", limit + 20), Real("far-2", limit + 21) });
        Assert.Equal(100, (await Head(far.Path).ReadAsync(1, 100)).Newer);
        Assert.Equal(0, (await Head(far.Path).ReadAsync(1, 0)).Newer);

        // Exactly the walk's rows past the marker, all inventory: nothing lies beyond it, so the count is the true 0.
        using var exact = new TestAuditDatabase();
        Insert(exact, new[] { Real("marker", 0) });
        Insert(exact, Enumerable.Range(0, limit).Select(i => Component($"inv-{i}", 10 + i)));
        Assert.Equal(0, (await Head(exact.Path).ReadAsync(1, 100)).Newer);
    }

    [Fact]
    public async Task The_head_plan_is_still_a_search_on_the_rowid_and_never_a_scan_of_the_table()
    {
        Insert(_database, Mixed(3, 5));

        var plan = await Head().ExplainAsync();

        Assert.NotEmpty(plan);
        Assert.DoesNotContain(plan, line => line.StartsWith("SCAN audit_events", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan, line => line.Contains("SEARCH audit_events", StringComparison.OrdinalIgnoreCase) && line.Contains("rowid>", StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ "Actionable only" paging

    [Fact]
    public async Task Actionable_paging_with_the_flag_returns_the_rows_it_returns_without_the_inventory_rows()
    {
        // Every fifth real row is HIGH; 30 real rows with 79 diagnostics after each is 2,400 rows, past the 20-page budget of a page of 10 (200 rows).
        using var clean = new TestAuditDatabase();
        Insert(_database, Mixed(30, 79, n => n % 5 == 0));
        Insert(clean, Mixed(30, 0, n => n % 5 == 0));

        var expected = await new AuditReader(clean.Path).QueryActionableAsync(new AuditQuery { Limit = 10 });
        var actual = await new AuditReader(_database.Path).QueryActionableAsync(new AuditQuery { Limit = 10, ExcludeInventory = true });

        Assert.Equal(6, expected.Events.Count);
        Assert.Equal(expected.Events.Select(e => e.Id), actual.Events.Select(e => e.Id));
        Assert.Equal(expected.Hidden, actual.Hidden);
        Assert.False(actual.HasMore);
    }

    [Fact]
    public async Task Actionable_paging_without_the_flag_runs_out_of_budget_in_the_diagnostics()
    {
        // The reason for the flag: 20 pages of 10 rows reach only the newest 200 of the 2,400 rows.
        Insert(_database, Mixed(30, 79, n => n % 5 == 0));

        var page = await new AuditReader(_database.Path).QueryActionableAsync(new AuditQuery { Limit = 10 });

        Assert.True(page.Events.Count < 6);
        Assert.True(page.HasMore);
    }

    [Fact]
    public async Task Actionable_paging_with_the_flag_walks_every_actionable_row_across_many_calls()
    {
        Insert(_database, Mixed(80, 79, n => n % 3 == 0));
        var reader = new AuditReader(_database.Path);

        var shown = new List<string>();
        AuditCursor? cursor = null;
        for (var calls = 0; calls < 50; calls++)
        {
            var page = await reader.QueryActionableAsync(new AuditQuery { Limit = 4, ExcludeInventory = true, After = cursor });
            shown.AddRange(page.Events.Select(e => e.Id));
            if (!page.HasMore)
            {
                break;
            }

            cursor = page.NextCursor;
        }

        var expected = Enumerable.Range(0, 80).Where(n => n % 3 == 0).Reverse().Select(n => $"real-{n:000}");
        Assert.Equal(expected, shown);
    }

    // ------------------------------------------------------------------ a database without inventory rows (the 1.0.10 shape)

    [Fact]
    public async Task A_database_without_inventory_rows_reads_the_same_with_the_flags_on_and_off()
    {
        Insert(_database, Mixed(25, 0, n => n % 4 == 0));
        Insert(_database, new[]
        {
            new Row("hook-1", 100, "hook_decision", "INFO", "guardrail.evaluation", "guardrail.evaluated"),
            new Row("mcp-set", 101, "mcp-set", "MEDIUM", "enforcement.action", "mcp.set"),
        });
        var reader = new AuditReader(_database.Path);

        var plain = await reader.QueryAsync(new AuditQuery { Limit = 100 });
        var actionableOff = await reader.QueryActionableAsync(new AuditQuery { Limit = 5 });
        foreach (var query in new[]
        {
            new AuditQuery { Limit = 100, HideInventoryDiagnostics = true },
            new AuditQuery { Limit = 100, ExcludeInventory = true },
        })
        {
            Assert.Equal(plain.Events.Select(e => e.Id), (await reader.QueryAsync(query)).Events.Select(e => e.Id));
            Assert.Equal(27, await reader.CountAsync(query));

            var actionable = await reader.QueryActionableAsync(query with { Limit = 5 });
            Assert.Equal(actionableOff.Events.Select(e => e.Id), actionable.Events.Select(e => e.Id));
            Assert.Equal(actionableOff.Hidden, actionable.Hidden);
        }

        var streamOff = await new EventStreamReader(_database.Path).ReadAsync(EventStreamKind.Events);
        var streamOn = await new EventStreamReader(_database.Path).ReadAsync(EventStreamKind.Events, false, true, null, default);
        Assert.Equal(streamOff.Rows.Select(r => r.Id), streamOn.Rows.Select(r => r.Id));
        Assert.Equal(streamOff.Rows.Select(r => r.IsActionable), streamOn.Rows.Select(r => r.IsActionable));

        Assert.Equal(27, (await Head().ReadAsync(0, 1000)).Newer);
    }
}
