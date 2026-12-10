using DefenseClaw.Core.Audit;
using DefenseClaw.Tests.TestSupport;
using Microsoft.Data.Sqlite;

namespace DefenseClaw.Tests;

/// <summary>
/// CUST-506: Hook Calls on runtime 1.0.10 and later. Since 1.0.10 a benign per-user allow keeps only its <c>hook_decision</c> row, listed in
/// <c>audit_hook_lone</c>; every other call keeps its <c>connector-hook</c> row beside its <c>hook_decision</c> row (upstream
/// <c>internal/audit/hook_row_of_record_sql.go</c>, <c>hook_row_tracking.go</c>, <c>internal/gateway/hook_decision_row_of_record.go</c>). A call
/// counts once. A database no 1.0.10 gateway has opened has no <c>audit_hook_lone</c> and must count exactly as before. Synthetic rows only:
/// the row shapes and the table DDL follow the upstream source; no value comes from a real database.
/// </summary>
public sealed class ConnectorHookTotalsReaderLoneRowTests : IDisposable
{
    private static readonly DateTimeOffset Base = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Patience = TestTimeouts.Ceiling;

    private readonly List<IDisposable> _owned = [];
    private int _n;

    public void Dispose()
    {
        foreach (var owned in _owned)
        {
            owned.Dispose();
        }
    }

    /// <summary>The fixture schema (it has the native record columns), plus <c>audit_hook_lone</c> when a 1.0.10+ gateway has opened it.</summary>
    private TestAuditDatabase Database(bool tracked)
    {
        var database = new TestAuditDatabase();
        _owned.Add(database);
        if (tracked)
        {
            // The shape of upstream hookLoneDDL (internal/audit/hook_row_tracking.go 1.0.10:56-66).
            Execute(database, """
                CREATE TABLE IF NOT EXISTS audit_hook_lone (audit_event_id TEXT PRIMARY KEY, semantic_event_id TEXT) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS idx_audit_hook_lone_semantic ON audit_hook_lone(semantic_event_id) WHERE semantic_event_id IS NOT NULL;
                CREATE TRIGGER IF NOT EXISTS trg_audit_hook_lone_delete AFTER DELETE ON audit_events WHEN OLD.action = 'hook_decision'
                BEGIN DELETE FROM audit_hook_lone WHERE audit_event_id = OLD.id; END;
                """);
        }

        return database;
    }

    private static void Execute(TestAuditDatabase database, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database.Path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        _ = command.ExecuteNonQuery();
    }

    private static string Details(string action, string mode = "action") =>
        $"connector=claudecode result=ok action={action} raw_action={action} severity=NONE mode={mode}";

    /// <summary>A hook_decision record body: the keys upstream reads (cli/defenseclaw/hook_metrics.py 1.0.10:379-397).</summary>
    private static string Body(string action, bool enforced = false, string mode = "action", string hookEvent = "PreToolUse") =>
        "{\"defenseclaw.guardrail.effective_action\":\"" + action + "\",\"defenseclaw.guardrail.raw_action\":\"" + action +
        "\",\"defenseclaw.guardrail.mode\":\"" + mode + "\",\"defenseclaw.guardrail.would_block\":false,\"defenseclaw.guardrail.enforced\":" +
        (enforced ? "true" : "false") + ",\"defenseclaw.hook.event\":\"" + hookEvent + "\"}";

    private sealed record Row(string Action, string Connector, string? Details, string? Payload, long? Enforced, string Target, bool Lone, string? Awaiting);

    /// <summary>Writes rows one second apart in one transaction; a lone row gets its audit_hook_lone entry in the same transaction, as the gateway does.</summary>
    private void Write(TestAuditDatabase database, IEnumerable<Row> rows)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database.Path, Pooling = false }.ToString());
        connection.Open();
        using var transaction = connection.BeginTransaction();
        foreach (var row in rows)
        {
            var id = $"row-{_n:D6}";
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO audit_events (id, timestamp, action, target, actor, details, connector, enforced, payload_json) " +
                                      "VALUES ($id, $ts, $a, $t, 'defenseclaw', $d, $c, $e, $p)";
                _ = command.Parameters.AddWithValue("$id", id);
                _ = command.Parameters.AddWithValue("$ts", TestAuditDatabase.FormatTimestamp(Base.AddSeconds(_n)));
                _ = command.Parameters.AddWithValue("$a", row.Action);
                _ = command.Parameters.AddWithValue("$t", row.Target);
                _ = command.Parameters.AddWithValue("$d", (object?)row.Details ?? DBNull.Value);
                _ = command.Parameters.AddWithValue("$c", row.Connector);
                _ = command.Parameters.AddWithValue("$e", (object?)row.Enforced ?? DBNull.Value);
                _ = command.Parameters.AddWithValue("$p", (object?)row.Payload ?? DBNull.Value);
                _ = command.ExecuteNonQuery();
            }

            if (row.Lone)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO audit_hook_lone (audit_event_id, semantic_event_id) VALUES ($id, $s)";
                _ = command.Parameters.AddWithValue("$id", id);
                _ = command.Parameters.AddWithValue("$s", (object?)row.Awaiting ?? DBNull.Value);
                _ = command.ExecuteNonQuery();
            }

            _n++;
        }

        transaction.Commit();
    }

    /// <summary>A call that keeps both rows (every call before 1.0.10; a warn, a block, or an observed call since).</summary>
    private static IEnumerable<Row> PairedCall(string action, string connector = "claudecode", string target = "Bash", bool enforced = false)
    {
        yield return new Row("connector-hook", connector, Details(action), null, enforced ? 1 : null, target, false, null);
        yield return new Row("hook_decision", connector, null, Body(action, enforced), enforced ? 1 : 0, string.Empty, false, null);
    }

    /// <summary>A benign per-user allow on 1.0.10+: its hook_decision row alone, listed in audit_hook_lone.</summary>
    private static IEnumerable<Row> LoneAllow(string connector = "claudecode", string hookEvent = "PreToolUse") =>
        [new Row("hook_decision", connector, null, Body("allow", hookEvent: hookEvent), 0, string.Empty, true, null)];

    private static IEnumerable<Row> Times(int count, Func<IEnumerable<Row>> call) => Enumerable.Range(0, count).SelectMany(_ => call());

    private static ConnectorHookTotalsReader Reader(TestAuditDatabase database, int chunk = 10_000, int? maxChunks = null, HookTotalsCacheStore? cache = null)
    {
        var reader = new ConnectorHookTotalsReader(database.Path, chunk, cache);
        if (maxChunks is { } limit)
        {
            reader.MaxChunksPerRead = limit;
        }

        return reader;
    }

    // ---- Runtimes before 1.0.10: unchanged ----

    [Fact]
    public async Task A_database_no_1_0_10_gateway_opened_counts_exactly_as_it_did_before()
    {
        // 1.0.4-1.0.9 keep a hook_decision row beside every connector-hook row. The reader must give the very totals it gives on the
        // connector-hook rows alone.
        var withRecords = Database(tracked: false);
        var hooksOnly = Database(tracked: false);
        foreach (var (database, keepRecords) in new[] { (withRecords, true), (hooksOnly, false) })
        {
            _n = 0;
            var calls = Times(30, () => PairedCall("allow", target: "Read"))
                .Concat(Times(4, () => PairedCall("block", target: "rm -rf")))
                .Concat(Times(3, () => PairedCall("block", enforced: true, target: "curl")))
                .Concat(Times(5, () => PairedCall("alert", connector: "codex", target: "exec")));
            Write(database, keepRecords ? calls : calls.Where(row => row.Action == "connector-hook"));
        }

        var with = await Reader(withRecords).ReadAsync(Patience);
        var without = await Reader(hooksOnly).ReadAsync(Patience);

        Assert.Equal(42, with.Fleet.Calls);
        Assert.Equal(7, with.Fleet.Blocks);
        Assert.Equal(without.ByConnector.OrderBy(p => p.Key), with.ByConnector.OrderBy(p => p.Key));
        Assert.Equal(without.Recent, with.Recent);
        Assert.Equal(without.RecentFor("codex"), with.RecentFor("codex"));
        Assert.Equal(without.HookRows, with.HookRows);
        Assert.Equal(42, with.HookRows);
        Assert.Equal(with.HookRows, with.BlocksScanned);
        Assert.True(with.CallsComplete);
        Assert.True(with.BlocksComplete);

        var plan = await Reader(withRecords).ExplainAsync();
        Assert.DoesNotContain(plan, line => line.Contains("audit_hook_lone", StringComparison.Ordinal));
    }

    // ---- 1.0.10 and later ----

    [Fact]
    public async Task Since_1_0_10_a_benign_allow_kept_only_as_its_hook_decision_row_counts_once()
    {
        var database = Database(tracked: true);
        Write(database, Times(40, () => LoneAllow())
            .Concat(Times(6, () => PairedCall("alert", target: "Bash")))
            .Concat(Times(4, () => PairedCall("block", enforced: true, target: "rm -rf")))
            .Concat(Times(3, () => LoneAllow("codex", "PostToolUse"))));

        var totals = await Reader(database).ReadAsync(Patience);

        Assert.Equal(50, totals.For("claudecode").Calls);
        Assert.Equal(3, totals.For("codex").Calls);
        Assert.Equal(53, totals.Fleet.Calls);   // 63 rows: the 10 paired hook_decision rows are not calls of their own
        Assert.Equal(4, totals.Fleet.Blocks);    // a paired block's hook_decision row does not count it twice
        Assert.True(totals.CallsComplete);
        Assert.True(totals.BlocksComplete);
        Assert.Equal(53, totals.HookRows);
        Assert.Equal(53, totals.BlocksScanned);

        Assert.Equal(new RecentHookSplit(43, 6, 4, "PreToolUse", "rm -rf", 4), totals.Recent);
        Assert.Equal(new RecentHookSplit(3, 0, 0, "PostToolUse", string.Empty, 0), totals.RecentFor("codex"));
    }

    [Fact]
    public async Task The_recent_window_is_the_newest_500_calls_of_either_row_kind()
    {
        var database = Database(tracked: true);
        Write(database, Times(400, () => PairedCall("block", enforced: true, target: "old")));
        Write(database, Times(450, () => LoneAllow()));
        Write(database, Times(50, () => PairedCall("alert", target: "Bash")));

        var totals = await Reader(database).ReadAsync(Patience);

        Assert.Equal(900, totals.Fleet.Calls);
        Assert.Equal(new RecentHookSplit(450, 50, 0, "PreToolUse", string.Empty, 0), totals.Recent);
    }

    [Fact]
    public async Task A_fail_mode_decision_counts_once_before_and_after_its_connector_hook_row_lands()
    {
        var database = Database(tracked: true);
        Write(database, Times(10, () => LoneAllow()));
        // The connector-hook write failed: the fail-closed decision is listed with its semantic event until a connector-hook row of it is stored.
        Write(database, [new Row("hook_decision", "claudecode", null, Body("block", enforced: true), 1, string.Empty, true, "sem-1")]);
        var reader = Reader(database);

        var before = await reader.ReadAsync(Patience);
        Assert.Equal(11, before.Fleet.Calls);
        Assert.Equal(1, before.Fleet.Blocks);

        // The failure report stores the connector-hook row and, in its own transaction, removes the entry (hook_row_tracking.go 1.0.10:195-199).
        Write(database, [new Row("connector-hook", "claudecode", Details("block"), null, 1, "Bash", false, null)]);
        Execute(database, "DELETE FROM audit_hook_lone WHERE semantic_event_id = 'sem-1'");
        Write(database, Times(2, () => LoneAllow()));

        var after = await reader.ReadAsync(Patience);
        Assert.Equal(13, after.Fleet.Calls);
        Assert.Equal(1, after.Fleet.Blocks);
        Assert.True(after.CallsComplete);
    }

    [Fact]
    public async Task A_catch_up_on_lone_rows_reports_calls_as_a_lower_bound_until_it_ends_exact()
    {
        var database = Database(tracked: true);
        Write(database, Times(25, () => PairedCall("block", enforced: true)));
        Write(database, Times(230, () => LoneAllow()));
        var reader = Reader(database, chunk: 40, maxChunks: 1);

        var seen = new List<ConnectorHookTotals>();
        do
        {
            seen.Add(await reader.ReadAsync(Patience));
        }
        while (!seen[^1].CallsComplete && seen.Count < 30);

        var last = seen[^1];
        Assert.True(last.CallsComplete);
        Assert.True(last.BlocksComplete);
        Assert.Equal(255, last.Fleet.Calls);
        Assert.Equal(25, last.Fleet.Blocks);
        Assert.Equal(last.HookRows, last.BlocksScanned);
        Assert.True(seen.Count > 2);
        Assert.All(seen.SkipLast(1), totals =>
        {
            Assert.False(totals.CallsComplete);
            Assert.False(totals.BlocksComplete);
            Assert.True(totals.Fleet.Calls < 255);
            Assert.Equal(255, totals.HookRows);
        });
        Assert.Equal(seen.Select(t => t.Fleet.Calls).Order(), seen.Select(t => t.Fleet.Calls));   // never goes back
    }

    [Fact]
    public async Task Lone_rows_pruned_by_retention_rebuild_the_lone_tally()
    {
        var database = Database(tracked: true);
        Write(database, Times(120, () => LoneAllow()));
        Write(database, Times(10, () => PairedCall("block", enforced: true)));
        var reader = Reader(database, chunk: 50);
        Assert.Equal(130, (await reader.ReadAsync(Patience)).Fleet.Calls);

        Execute(database, "DELETE FROM audit_events WHERE id < 'row-000050'");   // the delete trigger drops their audit_hook_lone entries

        var after = await reader.ReadAsync(Patience);
        Assert.Equal(80, after.Fleet.Calls);
        Assert.Equal(10, after.Fleet.Blocks);
        Assert.True(after.CallsComplete);
    }

    /// <summary>A reader that has rebuilt its lone tally once (after a prune), so its rebuild cooldown is running.</summary>
    private async Task<ConnectorHookTotalsReader> ReaderInItsRebuildCooldownAsync(TestAuditDatabase database)
    {
        Write(database, Times(30, () => LoneAllow()));
        var reader = Reader(database);
        Assert.Equal(30, (await reader.ReadAsync(Patience)).Fleet.Calls);
        Execute(database, "DELETE FROM audit_events WHERE id < 'row-000005'");
        var rebuilt = await reader.ReadAsync(Patience);
        Assert.Equal(25, rebuilt.Fleet.Calls);
        Assert.True(rebuilt.CallsComplete);
        return reader;
    }

    [Fact]
    public async Task A_lone_row_that_lands_behind_the_watermark_inside_the_cooldown_leaves_calls_marked_not_exact()
    {
        var database = Database(tracked: true);
        var reader = await ReaderInItsRebuildCooldownAsync(database);

        // A queued write that commits late, with a timestamp older than everything already walked.
        Execute(database, """
            INSERT INTO audit_events (id, timestamp, action, target, actor, connector, enforced, payload_json)
            VALUES ('late-1', '2026-01-01T00:00:00.0000000Z', 'hook_decision', '', 'defenseclaw', 'claudecode', 0, '{}');
            INSERT INTO audit_hook_lone (audit_event_id) VALUES ('late-1');
            """);
        var totals = await reader.ReadAsync(Patience);

        Assert.Equal(26, totals.HookRows);
        Assert.True(totals.Fleet.Calls < 26);
        Assert.False(totals.CallsComplete);   // an undercount is never shown as exact
    }

    [Fact]
    public async Task A_second_prune_inside_the_cooldown_leaves_calls_marked_not_exact()
    {
        var database = Database(tracked: true);
        var reader = await ReaderInItsRebuildCooldownAsync(database);

        Execute(database, "DELETE FROM audit_events WHERE id < 'row-000010'");
        var totals = await reader.ReadAsync(Patience);

        Assert.Equal(20, totals.HookRows);
        Assert.False(totals.CallsComplete);   // the tally still holds the pruned rows: an overcount is never shown as exact
        Assert.False(totals.BlocksComplete);
    }

    [Fact]
    public async Task A_second_launch_resumes_the_lone_tally_from_the_cache()
    {
        using var cacheRoot = new TempDirectory("dcw-hooktotals-lone");
        var database = Database(tracked: true);
        Write(database, Times(60, () => LoneAllow()));
        Write(database, Times(5, () => PairedCall("block", enforced: true)));
        var first = Reader(database, chunk: 10, maxChunks: 1, cache: new HookTotalsCacheStore(cacheRoot.Path));
        ConnectorHookTotals totals;
        do
        {
            totals = await first.ReadAsync(Patience);
        }
        while (!totals.CallsComplete);

        Write(database, Times(3, () => LoneAllow()));
        var second = await Reader(database, chunk: 10, maxChunks: 1, cache: new HookTotalsCacheStore(cacheRoot.Path)).ReadAsync(Patience);

        Assert.True(second.CallsComplete);
        Assert.True(second.BlocksComplete);
        Assert.Equal(68, second.Fleet.Calls);
        Assert.Equal(5, second.Fleet.Blocks);
        Assert.Equal(63, new HookTotalsCacheStore(cacheRoot.Path).Load()!.Lone!.Scanned);
    }

    [Fact]
    public void A_cache_written_before_lone_rows_were_counted_still_loads_its_block_tally()
    {
        using var cacheRoot = new TempDirectory("dcw-hooktotals-lone");
        var store = new HookTotalsCacheStore(cacheRoot.Path);
        Directory.CreateDirectory(cacheRoot.Path);
        File.WriteAllText(store.FilePath, """{"Version":1,"Path":"C:\\x\\audit.db","CreatedUtcTicks":1,"SchemaVersion":2,"MarkTimestamp":"t","MarkRowId":4,"Scanned":4,"Blocks":{"codex":3}}""");

        var loaded = store.Load();

        Assert.NotNull(loaded);
        Assert.Equal(3, loaded.Blocks["codex"]);
        Assert.Null(loaded.Lone);
    }

    [Fact]
    public void A_cache_whose_lone_part_does_not_add_up_drops_only_that_part()
    {
        using var cacheRoot = new TempDirectory("dcw-hooktotals-lone");
        var store = new HookTotalsCacheStore(cacheRoot.Path);
        var state = new HookTotalsCacheState(new HookTotalsFingerprint("C:\\x\\audit.db", 1, 2), "t", 4, 4, new Dictionary<string, long> { ["codex"] = 3 })
        {
            Lone = new HookTotalsLoneState("u", 9, 5, new Dictionary<string, long> { ["codex"] = 4 }, new Dictionary<string, long>(), []),
        };
        Assert.True(store.Save(state));

        var loaded = store.Load();

        Assert.NotNull(loaded);
        Assert.Equal(3, loaded.Blocks["codex"]);
        Assert.Null(loaded.Lone);   // five lone rows scanned but four calls tallied
    }

    [Fact]
    public async Task No_lone_statement_is_a_table_scan()
    {
        var database = Database(tracked: true);
        Write(database, Times(20, () => LoneAllow()).Concat(Times(5, () => PairedCall("alert"))));

        var plan = await Reader(database).ExplainAsync();

        Assert.Contains(plan, line => line.Contains("audit_hook_lone", StringComparison.Ordinal));
        // One lone lookup per row in the walk and one in the captions' window; a lone row's body is read by rowid.
        Assert.Equal(2, plan.Count(line => line.StartsWith("SEARCH hook_lone ", StringComparison.Ordinal) && line.EndsWith("(audit_event_id=?)", StringComparison.Ordinal)));
        Assert.Contains(plan, line => line.StartsWith("SEARCH e USING INTEGER PRIMARY KEY", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, line => line.StartsWith("SCAN audit_events", StringComparison.Ordinal) || line.StartsWith("SCAN d", StringComparison.Ordinal));
    }

    // ---- The verdict of a hook_decision row ----

    [Theory]
    [InlineData("allow", false, "action", 0L, "allow")]
    [InlineData("allow", false, "action", null, "allow")]
    [InlineData("block", false, "action", 0L, "block")]   // the record's enforced=false is not "explicitly not enforced"
    [InlineData("block", false, "observe", 0L, "alert")]
    [InlineData("allow", true, "action", 0L, "block")]
    [InlineData("allow", false, "action", 1L, "block")]
    [InlineData("alert", false, "action", 0L, "alert")]
    [InlineData("warn", false, "action", 0L, "alert")]
    public void A_hook_decision_rows_verdict_follows_the_upstream_rule(string action, bool bodyEnforced, string mode, long? column, string expected) =>
        Assert.Equal(expected, ConnectorHookTotalsReader.HookDecisionRowDecision(Body(action, bodyEnforced, mode), column));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    public void A_body_without_verdict_fields_is_an_allow(string? body) =>
        Assert.Equal("allow", ConnectorHookTotalsReader.HookDecisionRowDecision(body, 0));

    [Theory]
    [InlineData("{\"defenseclaw.guardrail.effective_action\":\"allow\",\"defenseclaw.guardrail.raw_action\":\"allow\",\"defenseclaw.guardrail.would_block\":\"true\"}")]
    [InlineData("{\"defenseclaw.guardrail.effective_action\":\"allow\",\"defenseclaw.guardrail.raw_action\":\"block\",\"defenseclaw.guardrail.would_block\":false}")]
    public void A_latent_block_in_the_body_is_an_alert(string body) =>
        Assert.Equal("alert", ConnectorHookTotalsReader.HookDecisionRowDecision(body, null));
}
