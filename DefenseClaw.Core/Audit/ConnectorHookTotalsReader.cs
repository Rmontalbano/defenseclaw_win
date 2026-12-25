using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace DefenseClaw.Core.Audit;

/// <summary>How a <see cref="ConnectorHookTotalsReader.ReadAsync"/> ended, short of throwing.</summary>
public enum ConnectorHookTotalsStatus
{
    /// <summary>The totals were read; they may legitimately be zero.</summary>
    Ok,

    /// <summary>There is no <c>audit.db</c> yet, or it holds no readable <c>audit_events</c> table: nothing has been recorded.</summary>
    NoDatabase,
}

/// <summary>All-time connector-hook rows and the enforced blocks among them, for one connector or the fleet.</summary>
public readonly record struct HookCounts(long Calls, long Blocks);

/// <summary>
/// The newest hook rows (<see cref="ConnectorHookTotalsReader.RecentWindow"/>) of one connector or the fleet, as the TUI's tile captions
/// read them: the decision split, the busiest target, and the most blocked target.
/// </summary>
/// <param name="Allow">Recent hook rows decided allow.</param>
/// <param name="Alert">Recent hook rows decided alert (a warn, or a block that observe mode did not enforce).</param>
/// <param name="Block">Recent hook rows decided block.</param>
/// <param name="TopHook">The target most hook rows hit (the TUI's "top"); empty when no row names one.</param>
/// <param name="TopBlockedTarget">The target most recent blocks hit; empty when there is none.</param>
/// <param name="TopBlockedCount">How many recent blocks that target took.</param>
public sealed record RecentHookSplit(int Allow, int Alert, int Block, string TopHook, string TopBlockedTarget, int TopBlockedCount)
{
    public static RecentHookSplit Empty { get; } = new(0, 0, 0, string.Empty, string.Empty, 0);

    public int Total => Allow + Alert + Block;
}

/// <summary>What <see cref="ConnectorHookTotalsReader.ReadAsync"/> found.</summary>
public sealed record ConnectorHookTotals(ConnectorHookTotalsStatus Status, TimeSpan Elapsed)
{
    private static readonly IReadOnlyDictionary<string, HookCounts> NoCounts = new Dictionary<string, HookCounts>(StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlyDictionary<string, RecentHookSplit> NoRecent = new Dictionary<string, RecentHookSplit>(StringComparer.OrdinalIgnoreCase);

    /// <summary>All-time counts per connector (lower-cased and trimmed; rows with no connector are under the empty string).</summary>
    public IReadOnlyDictionary<string, HookCounts> ByConnector { get; init; } = NoCounts;

    /// <summary>
    /// False while the block count is still catching up on a database it has not scanned before: <see cref="HookCounts.Blocks"/> is then a
    /// lower bound.
    /// </summary>
    public bool BlocksComplete { get; init; } = true;

    /// <summary>
    /// False while the lone <c>hook_decision</c> rows (runtime 1.0.10 and later) are still being counted: <see cref="HookCounts.Calls"/> is
    /// then a lower bound. Always true on a database without <c>audit_hook_lone</c> (runtimes before 1.0.10), where calls are exact.
    /// </summary>
    public bool CallsComplete { get; init; } = true;

    /// <summary>How many hook rows the block scan has covered, against <see cref="HookRows"/>; the progress of a catch-up.</summary>
    public long BlocksScanned { get; init; }

    /// <summary>Every hook row in the database.</summary>
    public long HookRows { get; init; }

    /// <summary>The newest hook rows, whole fleet.</summary>
    public RecentHookSplit Recent { get; init; } = RecentHookSplit.Empty;

    /// <summary>The newest hook rows per connector (the newest <see cref="ConnectorHookTotalsReader.RecentWindow"/> across the fleet, split by connector).</summary>
    public IReadOnlyDictionary<string, RecentHookSplit> RecentByConnector { get; init; } = NoRecent;

    /// <summary>The fleet's all-time counts.</summary>
    public HookCounts Fleet
    {
        get
        {
            long calls = 0;
            long blocks = 0;
            foreach (var counts in ByConnector.Values)
            {
                calls += counts.Calls;
                blocks += counts.Blocks;
            }

            return new HookCounts(calls, blocks);
        }
    }

    /// <summary>The all-time counts of <paramref name="connector"/> (without case); zero for one with no hook row.</summary>
    public HookCounts For(string connector) =>
        ByConnector.TryGetValue(connector?.Trim() ?? string.Empty, out var counts) ? counts : default;

    /// <summary>The recent split of <paramref name="connector"/>; empty for one the window has no row for.</summary>
    public RecentHookSplit RecentFor(string connector) =>
        RecentByConnector.TryGetValue(connector?.Trim() ?? string.Empty, out var split) ? split : RecentHookSplit.Empty;

    public static ConnectorHookTotals None(ConnectorHookTotalsStatus status, TimeSpan elapsed) => new(status, elapsed);
}

/// <summary>
/// The Overview's Hook Calls and Blocks tiles, counted the way the 0.8.10 TUI counts them
/// (<c>services/overview_state.py</c> over <c>Store.connector_hook_event_stats</c>): <b>all time</b>, grouped by connector, not the newest 500 rows.
/// <para>
/// <b>The definitions.</b> A <i>hook call</i> is a row whose <c>action</c> is <c>connector-hook</c>. A <i>block</i> is a hook row the gateway
/// <i>enforced</i> (<c>hook_metrics.connector_hook_decision</c>): <c>enforced</c> set, or <c>action=block|deny</c> in its details unless
/// <c>mode=observe</c> or <c>enforced=0</c> (that is an alert: a would-block). Tokens are exact, so <c>raw_action=block</c> is not <c>action=</c>.
/// </para>
/// <para>
/// <b>Cost on a 10 GB database.</b> Hook calls are <c>COUNT(*) … GROUP BY connector</c> over <c>idx_audit_action_connector_timestamp</c>, a covering
/// index: no table row is touched (0.25 s on 73 000 hook rows of a 9.8 GB file, warm). Whether a row is a block needs its <c>details</c>, which
/// is a table read per row (1-9 s for the same 73 000 rows, cold), and that is too much to repeat on a timer. So the scan is <b>incremental
/// and resumable</b>: it walks <c>(timestamp, rowid)</c> upward in chunks along <c>idx_audit_action_timestamp</c> (no sort), keeps a
/// per-connector tally and a watermark, and each later read covers only the rows after the watermark. A first read on a large database
/// stops after <see cref="ScanBudget"/> and reports <see cref="ConnectorHookTotals.BlocksComplete"/> false; the next read carries on. If the
/// cheap total ever disagrees with the rows scanned (retention pruned old rows, or a row landed behind the watermark), the tally is dropped and
/// rebuilt, at most once per <see cref="RebuildCooldown"/>.
/// </para>
/// <para>
/// The newest <see cref="RecentWindow"/> hook rows (an index walk, no sort) feed the captions. Read-only, off the caller's thread and stoppable,
/// exactly as <see cref="RecentAuditMetricsReader"/>. Not covered: rows whose connector or decision only exists in <c>structured_json</c> (legacy
/// rows; the TUI resolves those through SQLite callbacks), which count as hook calls under the connector column's value (empty when null).
/// </para>
/// <para>
/// <b>Runtime 1.0.10 and later</b> (upstream #1384, <c>internal/audit/hook_row_of_record_sql.go</c>): a benign per-user allow keeps only its
/// <c>hook_decision</c> row; every other call keeps its <c>connector-hook</c> row beside it. A call counts once: its <c>connector-hook</c> row, or
/// its <c>hook_decision</c> row when the gateway listed that row in <c>audit_hook_lone</c>. Those lone rows are counted by a second incremental
/// walk with its own watermark, against the cheap <c>COUNT(*)</c> of <c>audit_hook_lone</c>; their verdict fields are in the record body
/// (<c>payload_json</c>, else the projected record's <c>body</c>). Since 1.0.10 the table lists every benign allow, so it holds most calls.
/// A database without <c>audit_hook_lone</c> (no 1.0.10 gateway has opened it) runs the statements it ran before, plus one
/// <c>sqlite_master</c> lookup per read to find that out.
/// </para>
/// </summary>
public sealed class ConnectorHookTotalsReader
{
    /// <summary>The TUI's window for "recent": the newest 500 hook rows.</summary>
    public const int RecentWindow = 500;

    /// <summary>How much of <c>details</c> is read per row.</summary>
    public const int DetailsLimit = 1024;

    /// <summary>How long <see cref="ReadAsync"/> lets the cheap statements run unless told otherwise.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long one read spends on the block scan before it returns what it has and lets the next read carry on.</summary>
    public static readonly TimeSpan ScanBudget = TimeSpan.FromSeconds(2);

    /// <summary>The soonest a tally that disagrees with the database is thrown away again.</summary>
    public static readonly TimeSpan RebuildCooldown = TimeSpan.FromMinutes(10);

    private readonly string _connectionString;
    private readonly int _chunk;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, long> _blocks = new(StringComparer.OrdinalIgnoreCase);
    private string _markTimestamp = string.Empty;
    private long _markRowId = -1;
    private long _scanned;
    private DateTime _lastRebuild = DateTime.MinValue;
    private long _reads;
    private long _unchangedReads;
    private readonly HookTotalsCacheStore? _cache;
    private readonly AuditChangeProbe? _probe;
    private readonly SnapshotMemo<int, ConnectorHookTotals> _results;
    private HookTotalsFingerprint? _fingerprint;
    private bool _cacheLoaded;

    // The lone hook_decision walk (runtime 1.0.10+): its own watermark, calls and blocks per connector, and the fail-mode entries it saw.
    private readonly Dictionary<string, long> _loneCalls = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _loneBlocks = new(StringComparer.OrdinalIgnoreCase);
    private string _loneMarkTimestamp = string.Empty;
    private long _loneMarkRowId = -1;
    private long _loneScanned;
    private HashSet<string> _awaiting = new(StringComparer.Ordinal);
    private DateTime _lastLoneRebuild = DateTime.MinValue;
    private bool _loneIncomplete;

    /// <summary>The upstream table listing the <c>hook_decision</c> rows that are their call's only hook row (<c>internal/audit/hook_row_tracking.go</c>).</summary>
    internal const string LoneTable = "audit_hook_lone";

    /// <summary>How many of the newest <c>hook_decision</c> rows the captions look through for lone ones; the TUI's window of twice the limit plus 50.</summary>
    internal const int RecentDecisionWindow = (RecentWindow * 2) + 50;

    /// <param name="databasePath">Path to <c>audit.db</c>.</param>
    /// <param name="chunk">How many hook rows one scan statement covers; smaller in a test so a catch-up spans reads.</param>
    /// <param name="cache">
    /// Where the block tally is kept between launches (CUST-279); null keeps it in memory only. Consulted on the first read, not at construction,
    /// so a reader nobody reads from (a tray-only launch) touches neither the database nor the cache.
    /// </param>
    /// <param name="probe">The change probe of this database, shared with the other readers of it; null reads every time.</param>
    /// <param name="timeProvider">The clock the remembered answers' age is measured on; the system's when null.</param>
    public ConnectorHookTotalsReader(
        string databasePath,
        int chunk = 2_000,
        HookTotalsCacheStore? cache = null,
        AuditChangeProbe? probe = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(databasePath);
        ArgumentOutOfRangeException.ThrowIfLessThan(chunk, 1);
        DatabasePath = databasePath;
        _chunk = chunk;
        _cache = cache;
        _probe = probe;
        _results = new SnapshotMemo<int, ConnectorHookTotals>(capacity: 1, time: timeProvider);
        _connectionString = AuditReader.BuildReadOnlyConnectionString(databasePath);
    }

    public string DatabasePath { get; }

    /// <summary>How many times <see cref="ReadAsync"/> has been called, counted when the call is made; the idle-cost tests hold it still.</summary>
    public long ReadCount => Interlocked.Read(ref _reads);

    /// <summary>How many reads returned a completed result without running statements because the probe said the database had not changed.</summary>
    public long UnchangedReads => Interlocked.Read(ref _unchangedReads);

    /// <summary>
    /// The most full chunks one read scans before it returns what it has, on top of <see cref="ScanBudget"/>. Unbounded by default, so in
    /// production the time budget alone decides. A test sets 1 to make a catch-up span several reads by <i>counting</i> chunks instead of
    /// timing them (a zero time budget gives one chunk per read too, but only because the clock has moved by the time the check runs).
    /// </summary>
    internal int MaxChunksPerRead { get; set; } = int.MaxValue;

    /// <summary>
    /// True when a hook row with these <paramref name="details"/> and <paramref name="enforced"/> flag is an enforced block: the TUI's
    /// <c>aggregate_connector_hook_decision</c> == "block".
    /// </summary>
    public static bool IsEnforcedBlock(string? details, long? enforced)
    {
        var explicitEnforced = enforced is { } flag ? flag != 0 : (bool?)null;
        if (explicitEnforced == true)
        {
            return true;
        }

        string action = string.Empty;
        string mode = string.Empty;
        foreach (var (key, value) in Tokens(details))
        {
            if (key == "action")
            {
                action = value.Trim().ToLowerInvariant();
            }
            else if (key == "mode")
            {
                mode = value.Trim().ToLowerInvariant();
            }
        }

        return IsEnforcedBlock(action, mode, explicitEnforced);
    }

    private static bool IsEnforcedBlock(string action, string mode, bool? explicitEnforced) =>
        action is "block" or "deny" && explicitEnforced != false && mode != "observe";

    /// <summary>The TUI's three-way decision for a recent hook row: <c>allow</c>, <c>alert</c> or <c>block</c>.</summary>
    internal static string Decision(string? details, long? enforced)
    {
        var explicitEnforced = enforced is { } flag ? flag != 0 : (bool?)null;
        if (explicitEnforced == true)
        {
            return "block";
        }

        string action = string.Empty;
        string rawAction = string.Empty;
        string mode = string.Empty;
        bool? wouldBlock = null;
        foreach (var (key, value) in Tokens(details))
        {
            switch (key)
            {
                case "action":
                    action = value.Trim().ToLowerInvariant();
                    break;
                case "raw_action":
                    rawAction = value.Trim().ToLowerInvariant();
                    break;
                case "mode":
                    mode = value.Trim().ToLowerInvariant();
                    break;
                case "would_block":
                    var normalized = value.Trim().ToLowerInvariant();
                    wouldBlock = normalized switch { "true" or "1" or "yes" => true, "false" or "0" or "no" or "" => false, _ => null };
                    break;
            }
        }

        if (IsEnforcedBlock(action, mode, explicitEnforced))
        {
            return "block";
        }

        if (action is "alert" or "warn" or "block" or "deny")
        {
            return "alert";   // a block that was not enforced (observe mode) is a would-block
        }

        return rawAction is "alert" or "warn" or "block" or "deny" || wouldBlock == true ? "alert" : "allow";
    }

    /// <summary>
    /// The verdict of a <c>hook_decision</c> row (upstream <c>hook_metrics._hook_decision_row_decision</c>): the same rule as a connector-hook
    /// row, fed from the record body's <c>defenseclaw.guardrail.*</c> keys. The record says <c>enforced=false</c> for every call it did not
    /// enforce, so only a true value (column or body) counts; a false one is not the "explicitly not enforced" of a connector-hook row.
    /// </summary>
    internal static string HookDecisionRowDecision(string? body, long? enforcedColumn)
    {
        string action = string.Empty;
        string rawAction = string.Empty;
        string mode = string.Empty;
        var wouldBlock = false;
        var enforced = enforcedColumn is { } column && column != 0;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    var root = document.RootElement;
                    action = BodyText(root, "defenseclaw.guardrail.effective_action");
                    rawAction = BodyText(root, "defenseclaw.guardrail.raw_action");
                    mode = BodyText(root, "defenseclaw.guardrail.mode");
                    wouldBlock = BodyFlag(root, "defenseclaw.guardrail.would_block") == true;
                    enforced = enforced || BodyFlag(root, "defenseclaw.guardrail.enforced") == true;
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // An unreadable body has no verdict fields: the call is counted, as an allow unless the column says enforced.
            }
        }

        if (enforced)
        {
            return "block";
        }

        if (action is "block" or "deny")
        {
            return mode == "observe" ? "alert" : "block";
        }

        return action is "alert" or "warn" || rawAction is "alert" or "warn" or "block" or "deny" || wouldBlock ? "alert" : "allow";
    }

    private static string BodyText(System.Text.Json.JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
            ? (value.GetString() ?? string.Empty).Trim().ToLowerInvariant()
            : string.Empty;

    /// <summary>The body's boolean (upstream <c>_optional_bool</c>): true/false, a number, or the words true/1/yes and false/0/no.</summary>
    private static bool? BodyFlag(System.Text.Json.JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.False => false,
            System.Text.Json.JsonValueKind.Number => value.TryGetDouble(out var number) ? number != 0 : null,
            System.Text.Json.JsonValueKind.String => (value.GetString() ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "true" or "1" or "yes" => true,
                "false" or "0" or "no" or "" => false,
                _ => null,
            },
            _ => null,
        };
    }

    /// <summary>Exact whitespace-delimited <c>key=value</c> tokens (<c>hook_metrics._iter_detail_tokens</c>): quoted values may hold spaces; a token with no <c>=</c> is skipped.</summary>
    private static IEnumerable<(string Key, string Value)> Tokens(string? details)
    {
        var text = (details ?? string.Empty).Trim();
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            var keyStart = i;
            while (i < text.Length && text[i] != '=' && !char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i >= text.Length || text[i] != '=')
            {
                while (i < text.Length && !char.IsWhiteSpace(text[i]))
                {
                    i++;
                }

                continue;
            }

            var key = text[keyStart..i];
            i++;
            if (key.Length == 0)
            {
                continue;
            }

            if (i < text.Length && text[i] == '"')
            {
                i++;
                var value = new System.Text.StringBuilder();
                while (i < text.Length)
                {
                    if (text[i] == '"')
                    {
                        i++;
                        break;
                    }

                    if (text[i] == '\\' && i + 1 < text.Length)
                    {
                        i++;
                    }

                    _ = value.Append(text[i]);
                    i++;
                }

                yield return (key, value.ToString());
                continue;
            }

            var valueStart = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            yield return (key, text[valueStart..i]);
        }
    }

    /// <summary>
    /// Reads the totals: the exact hook-call counts, the block tally brought up to date (as far as <see cref="ScanBudget"/> allows), and the
    /// recent split. One at a time; never blocks the caller's thread.
    /// </summary>
    /// <param name="timeout">How long the cheap statements may run; <see cref="DefaultTimeout"/> when null. The block scan is bounded by <see cref="ScanBudget"/> instead and returns partial totals rather than failing.</param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="TimeoutException">A statement did not finish in <paramref name="timeout"/> and was interrupted.</exception>
    /// <exception cref="SqliteException">The database is locked past the busy timeout, corrupt, or unreadable.</exception>
    public async Task<ConnectorHookTotals> ReadAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        _ = Interlocked.Increment(ref _reads);

        var limit = timeout ?? DefaultTimeout;
        if (limit <= TimeSpan.Zero && limit != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), limit, "The timeout must be positive.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (limit != Timeout.InfiniteTimeSpan)
        {
            linked.CancelAfter(limit);
        }

        try
        {
            return await ReaderOffload.Run(() => ReadCoreAsync(limit, linked.Token), linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && linked.IsCancellationRequested)
        {
            throw new TimeoutException(
                string.Create(CultureInfo.InvariantCulture, $"The hook totals query did not finish within {limit.TotalSeconds:0.##} s and was stopped."));
        }
    }

    /// <summary>
    /// The <c>EXPLAIN QUERY PLAN</c> detail lines of the statements, in the order <c>totals</c>, <c>scan</c>, <c>recent</c>, then on a database
    /// with <c>audit_hook_lone</c> the lone <c>total</c>, <c>awaiting</c>, <c>scan</c> and <c>recent</c>; empty without a database.
    /// </summary>
    public Task<IReadOnlyList<string>> ExplainAsync(CancellationToken cancellationToken = default) =>
        ReaderOffload.Run(() => ExplainCoreAsync(cancellationToken), cancellationToken);

    private async Task<ConnectorHookTotals> ReadCoreAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        if (!File.Exists(DatabasePath))
        {
            return ConnectorHookTotals.None(ConnectorHookTotalsStatus.NoDatabase, clock.Elapsed);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stamp = _probe?.Sample() ?? AuditStamp.Unknown;
            if (_results.TryGet(0, stamp, out var remembered))
            {
                _ = Interlocked.Increment(ref _unchangedReads);
                return remembered;
            }

            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using var interrupt = ReaderOffload.InterruptOnCancel(connection, cancellationToken);

            var columns = await ColumnsAsync(connection, cancellationToken).ConfigureAwait(false);
            if (!columns.Contains("action") || !columns.Contains("timestamp"))
            {
                return ConnectorHookTotals.None(ConnectorHookTotalsStatus.NoDatabase, clock.Elapsed);
            }

            // One read snapshot for the three questions, so the cheap total and the scan agree about which rows exist.
            await using var snapshot = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var calls = await CallsAsync(connection, snapshot, columns, cancellationToken).ConfigureAwait(false);
            long total = 0;
            foreach (var count in calls.Values)
            {
                total += count;
            }

            // Runtime 1.0.10+: the lone hook_decision rows. Without the table (an older runtime's database) none of this runs.
            var tracked = await LoneTrackedAsync(connection, snapshot, cancellationToken).ConfigureAwait(false);
            long loneTotal = 0;
            HashSet<string>? awaiting = null;
            if (tracked)
            {
                loneTotal = await LoneTotalAsync(connection, snapshot, cancellationToken).ConfigureAwait(false);
                awaiting = await AwaitingAsync(connection, snapshot, cancellationToken).ConfigureAwait(false);
            }

            if (_cache is not null)
            {
                await AdoptCacheAsync(connection, snapshot, total, loneTotal, cancellationToken).ConfigureAwait(false);
            }

            if (!tracked)
            {
                ResetLone();
            }
            else
            {
                // A fail-mode entry that is gone was paired by a connector-hook row written since (or pruned): the tally counted its row, so
                // it starts over (upstream counts such a chunk again, db.py connector_hook_event_stats "awaiting").
                if (!_awaiting.IsSubsetOf(awaiting!))
                {
                    ResetLone();
                }

                _awaiting = awaiting!;
            }

            var scanStart = clock.Elapsed;
            var fullChunks = await ScanAsync(connection, snapshot, columns, total, clock, scanStart, limit, cancellationToken).ConfigureAwait(false);
            _loneIncomplete = false;
            if (tracked)
            {
                if (_scanIncomplete)
                {
                    _loneIncomplete = _loneScanned != loneTotal;   // the budget went on the connector-hook rows; the next read carries on
                }
                else
                {
                    await LoneScanAsync(connection, snapshot, columns, loneTotal, clock, scanStart, limit, fullChunks, cancellationToken).ConfigureAwait(false);
                }
            }

            var recent = await RecentAsync(connection, snapshot, columns, tracked, cancellationToken).ConfigureAwait(false);

            var byConnector = new Dictionary<string, HookCounts>(StringComparer.OrdinalIgnoreCase);
            foreach (var (connector, count) in calls)
            {
                byConnector[connector] = new HookCounts(count, _blocks.TryGetValue(connector, out var blocks) ? Math.Min(blocks, count) : 0);
            }

            foreach (var (connector, lone) in _loneCalls)
            {
                var hookRows = byConnector.TryGetValue(connector, out var existing) ? existing : default;
                var allCalls = hookRows.Calls + lone;
                var loneBlocks = _loneBlocks.TryGetValue(connector, out var b) ? b : 0;
                var hookBlocks = _blocks.TryGetValue(connector, out var hb) ? Math.Min(hb, hookRows.Calls) : 0;
                byConnector[connector] = new HookCounts(allCalls, Math.Min(hookBlocks + loneBlocks, allCalls));
            }

            var result = new ConnectorHookTotals(ConnectorHookTotalsStatus.Ok, clock.Elapsed)
            {
                ByConnector = byConnector,
                BlocksComplete = !_scanIncomplete && !_scanStale && !_loneIncomplete,
                CallsComplete = !_loneIncomplete,
                BlocksScanned = Math.Min(_scanned, total) + Math.Min(_loneScanned, loneTotal),
                HookRows = total + loneTotal,
                Recent = recent.Fleet,
                RecentByConnector = recent.ByConnector,
            };

            if (result.BlocksComplete && result.CallsComplete)
            {
                _results.Store(0, stamp, result);
            }

            return result;
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    private bool _scanIncomplete;

    // The connector-hook tally has caught up but disagrees with the cheap count while a rebuild waits for its cooldown. Kept apart from
    // _scanIncomplete, which also holds the lone walk back for the budget, so the lone walk still runs then.
    private bool _scanStale;

    private void ResetTally()
    {
        _blocks.Clear();
        _markTimestamp = string.Empty;
        _markRowId = -1;
        _scanned = 0;
    }

    private void ResetLone()
    {
        _loneCalls.Clear();
        _loneBlocks.Clear();
        _loneMarkTimestamp = string.Empty;
        _loneMarkRowId = -1;
        _loneScanned = 0;
        _awaiting = new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>
    /// First read: resumes from the saved tally when it belongs to this very database (same path, creation time and schema version) and is not
    /// ahead of what the cheap total says exists (retention pruned rows). Later reads: starts over if the database became another one under us.
    /// </summary>
    private async Task AdoptCacheAsync(SqliteConnection connection, SqliteTransaction transaction, long total, long loneTotal, CancellationToken cancellationToken)
    {
        var fingerprint = await FingerprintAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (!_cacheLoaded)
        {
            _cacheLoaded = true;
            var saved = _cache!.Load();
            if (saved is not null && saved.Fingerprint.Matches(fingerprint) && saved.Scanned <= total)
            {
                ResetTally();
                foreach (var (connector, count) in saved.Blocks)
                {
                    _blocks[connector] = count;
                }

                _markTimestamp = saved.MarkTimestamp;
                _markRowId = saved.MarkRowId;
                _scanned = saved.Scanned;

                ResetLone();
                if (saved.Lone is { } lone && lone.Scanned <= loneTotal)
                {
                    foreach (var (connector, count) in lone.Calls)
                    {
                        _loneCalls[connector] = count;
                    }

                    foreach (var (connector, count) in lone.Blocks)
                    {
                        _loneBlocks[connector] = count;
                    }

                    _loneMarkTimestamp = lone.MarkTimestamp;
                    _loneMarkRowId = lone.MarkRowId;
                    _loneScanned = lone.Scanned;
                    _awaiting = new HashSet<string>(lone.Awaiting, StringComparer.Ordinal);
                }
            }
        }
        else if (_fingerprint is not null && !_fingerprint.Matches(fingerprint))
        {
            ResetTally();
            ResetLone();
        }

        _fingerprint = fingerprint;
    }

    private async Task<HookTotalsFingerprint> FingerprintAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA schema_version";
        var version = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        return new HookTotalsFingerprint(Path.GetFullPath(DatabasePath), File.GetCreationTimeUtc(DatabasePath).Ticks, version);
    }

    /// <summary>Writes the tally and its watermark after a completed slice; a no-op without a cache.</summary>
    private void SaveTally()
    {
        if (_cache is null || _fingerprint is null)
        {
            return;
        }

        _ = _cache.Save(new HookTotalsCacheState(_fingerprint, _markTimestamp, _markRowId, _scanned, new Dictionary<string, long>(_blocks, StringComparer.OrdinalIgnoreCase))
        {
            Lone = _loneMarkRowId < 0 && _awaiting.Count == 0   // nothing walked: a database of a runtime before 1.0.10 saves what it saved before
                ? null
                : new HookTotalsLoneState(
                    _loneMarkTimestamp,
                    _loneMarkRowId,
                    _loneScanned,
                    new Dictionary<string, long>(_loneCalls, StringComparer.OrdinalIgnoreCase),
                    new Dictionary<string, long>(_loneBlocks, StringComparer.OrdinalIgnoreCase),
                    _awaiting.ToArray()),
        });
    }

    /// <summary>The all-time hook-call counts per connector: a covering-index group count.</summary>
    private static async Task<Dictionary<string, long>> CallsAsync(SqliteConnection connection, SqliteTransaction transaction, HashSet<string> columns, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // nosemgrep: csharp-sqli -- allow-list: CallsSql emits fixed text with the literal column connector (or NULL when the table lacks one)
        command.CommandText = CallsSql(columns);

        var calls = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var connector = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
            calls[connector] = calls.TryGetValue(connector, out var existing) ? existing + reader.GetInt64(1) : reader.GetInt64(1);
        }

        return calls;
    }

    /// <summary>Whether a 1.0.10+ gateway has opened this database: it has <c>audit_hook_lone</c> (upstream <c>HookRowsTracked</c>).</summary>
    private static async Task<bool> LoneTrackedAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name";
        _ = command.Parameters.AddWithValue("$name", LoneTable);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    /// <summary>How many lone rows exist: one entry per row, kept by the gateway and removed with its row by a delete trigger. Since 1.0.10 it lists every benign allow, so it holds most calls.</summary>
    private static async Task<long> LoneTotalAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = LoneTotalSql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    /// <summary>The listed fail-mode decisions (a semantic event set): empty unless a call's audit write failed; a partial index holds them.</summary>
    private static async Task<HashSet<string>> AwaitingAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = AwaitingSql;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!reader.IsDBNull(0))
            {
                _ = ids.Add(reader.GetString(0));
            }
        }

        return ids;
    }

    private const string LoneTotalSql = $"SELECT COUNT(*) FROM {LoneTable}";

    private const string AwaitingSql = $"SELECT audit_event_id FROM {LoneTable} WHERE semantic_event_id IS NOT NULL";

    /// <summary>One row of the captions' window, whichever kind of hook row it came from.</summary>
    private readonly record struct RecentRow(string Timestamp, long RowId, string Connector, string Target, string Decision);

    /// <summary>
    /// Brings the block tally up to the newest hook row, or as far as the budget goes; rebuilds it when it disagrees with the cheap total.
    /// Returns how many full chunks it read, so the lone walk after it shares <see cref="MaxChunksPerRead"/>.
    /// </summary>
    private async Task<int> ScanAsync(SqliteConnection connection, SqliteTransaction transaction, HashSet<string> columns, long total, Stopwatch clock, TimeSpan scanStart, TimeSpan limit, CancellationToken cancellationToken)
    {
        var resetIfStale = true;
        var fullChunks = 0;
        _scanIncomplete = false;
        _scanStale = false;

        while (true)
        {
            var chunkStart = clock.Elapsed;
            long rows = 0;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                // nosemgrep: csharp-sqli -- allow-list: ScanSql emits fixed text with the const DetailsLimit and literal columns; marks and limit are bound
                command.CommandText = ScanSql(columns);
                _ = command.Parameters.AddWithValue("$ts", _markTimestamp);
                _ = command.Parameters.AddWithValue("$rid", _markRowId);
                _ = command.Parameters.AddWithValue("$limit", _chunk);

                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    rows++;
                    _scanned++;   // per row: a statement stopped by the timeout leaves the tally and the watermark consistent
                    _markRowId = reader.GetInt64(0);
                    _markTimestamp = reader.GetString(1);
                    if (reader.IsDBNull(3))
                    {
                        continue;   // not a block candidate: the statement left details out
                    }

                    var connector = reader.IsDBNull(2) ? string.Empty : reader.GetString(2).Trim().ToLowerInvariant();
                    long? enforced = reader.IsDBNull(4) ? null : reader.GetInt64(4);
                    if (IsEnforcedBlock(reader.GetString(3), enforced))
                    {
                        _blocks[connector] = _blocks.TryGetValue(connector, out var existing) ? existing + 1 : 1;
                    }
                }
            }

            if (rows > 0)
            {
                SaveTally();   // a completed slice: the tally and the watermark agree on exactly the rows read
            }

            if (rows < _chunk)
            {
                // Caught up. The tally must cover exactly the rows the cheap count sees; if it does not, start over once.
                if (_scanned != total && resetIfStale && DateTime.UtcNow - _lastRebuild > RebuildCooldown)
                {
                    _lastRebuild = DateTime.UtcNow;
                    resetIfStale = false;
                    ResetTally();
                    continue;
                }

                // Still disagreeing inside the cooldown (a row landed behind the watermark, or a second prune): blocks are not shown as
                // exact until the next rebuild brings the tally back to the cheap count.
                _scanStale = _scanned != total;
                return fullChunks;
            }

            // Another chunk only if the budget has room and a chunk as slow as the last one still ends inside the caller's timeout.
            var chunkTook = clock.Elapsed - chunkStart;
            fullChunks++;
            if (fullChunks >= MaxChunksPerRead || clock.Elapsed - scanStart > ScanBudget || (limit != Timeout.InfiniteTimeSpan && clock.Elapsed + (chunkTook * 2) > limit))
            {
                _scanIncomplete = true;
                return fullChunks;
            }
        }
    }

    /// <summary>
    /// Brings the lone <c>hook_decision</c> tally (calls and blocks per connector) up to the newest <c>hook_decision</c> row, in the time left
    /// by <see cref="ScanAsync"/>. It walks every <c>hook_decision</c> row once, after its own watermark, and counts the ones
    /// <c>audit_hook_lone</c> lists; when it has caught up and its count disagrees with that table's, it starts over (at most once per
    /// <see cref="RebuildCooldown"/>), as the connector-hook tally does.
    /// </summary>
    private async Task LoneScanAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HashSet<string> columns,
        long loneTotal,
        Stopwatch clock,
        TimeSpan scanStart,
        TimeSpan limit,
        int fullChunks,
        CancellationToken cancellationToken)
    {
        var resetIfStale = true;
        while (true)
        {
            if (fullChunks >= MaxChunksPerRead || clock.Elapsed - scanStart > ScanBudget)
            {
                _loneIncomplete = _loneScanned != loneTotal;
                return;
            }

            var chunkStart = clock.Elapsed;
            long rows = 0;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                // nosemgrep: csharp-sqli -- allow-list: LoneScanSql emits fixed text with literal columns and the const table name; marks and limit are bound
                command.CommandText = LoneScanSql(columns);
                _ = command.Parameters.AddWithValue("$ts", _loneMarkTimestamp);
                _ = command.Parameters.AddWithValue("$rid", _loneMarkRowId);
                _ = command.Parameters.AddWithValue("$limit", _chunk);

                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    rows++;
                    _loneMarkRowId = reader.GetInt64(0);
                    _loneMarkTimestamp = reader.GetString(1);
                    if (reader.GetInt64(3) == 0)
                    {
                        continue;   // paired: its call is counted from its connector-hook row
                    }

                    _loneScanned++;
                    var connector = reader.IsDBNull(2) ? string.Empty : reader.GetString(2).Trim().ToLowerInvariant();
                    _loneCalls[connector] = _loneCalls.TryGetValue(connector, out var calls) ? calls + 1 : 1;
                    long? enforced = reader.IsDBNull(4) ? null : reader.GetInt64(4);
                    if (HookDecisionRowDecision(reader.IsDBNull(5) ? null : reader.GetString(5), enforced) == "block")
                    {
                        _loneBlocks[connector] = _loneBlocks.TryGetValue(connector, out var blocks) ? blocks + 1 : 1;
                    }
                }
            }

            if (rows > 0)
            {
                SaveTally();
            }

            if (rows < _chunk)
            {
                if (_loneScanned != loneTotal && resetIfStale && DateTime.UtcNow - _lastLoneRebuild > RebuildCooldown)
                {
                    _lastLoneRebuild = DateTime.UtcNow;
                    resetIfStale = false;
                    var awaiting = _awaiting;
                    ResetLone();
                    _awaiting = awaiting;
                    continue;
                }

                // Caught up, but the count still disagrees (a row landed behind the watermark, or rows were pruned again inside the
                // cooldown): calls stay marked as not exact until the next rebuild brings the tally back to the table's count.
                _loneIncomplete = _loneScanned != loneTotal;
                return;
            }

            var chunkTook = clock.Elapsed - chunkStart;
            fullChunks++;
            if (fullChunks >= MaxChunksPerRead || clock.Elapsed - scanStart > ScanBudget || (limit != Timeout.InfiniteTimeSpan && clock.Elapsed + (chunkTook * 2) > limit))
            {
                _loneIncomplete = true;
                return;
            }
        }
    }

    private async Task<(RecentHookSplit Fleet, IReadOnlyDictionary<string, RecentHookSplit> ByConnector)> RecentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        HashSet<string> columns,
        bool tracked,
        CancellationToken cancellationToken)
    {
        var rows = new List<RecentRow>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            // nosemgrep: csharp-sqli -- allow-list: RecentSql emits fixed text with the const DetailsLimit and literal columns; $limit is bound
            command.CommandText = RecentSql(columns, tracked);
            _ = command.Parameters.AddWithValue("$limit", RecentWindow);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var connector = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim().ToLowerInvariant();
                var target = reader.IsDBNull(1) ? string.Empty : reader.GetString(1).Trim();
                var details = reader.IsDBNull(2) ? null : reader.GetString(2);
                long? enforced = reader.IsDBNull(3) ? null : reader.GetInt64(3);
                rows.Add(tracked
                    ? new RecentRow(reader.GetString(4), reader.GetInt64(5), connector, target, Decision(details, enforced))
                    : new RecentRow(string.Empty, 0, connector, target, Decision(details, enforced)));   // kept in the statement's order: no merge
            }
        }

        if (tracked)
        {
            // The lone hook_decision rows among the newest decision rows, merged with the connector-hook rows newest first; the window stays
            // the newest RecentWindow calls. Runs only on a database a 1.0.10+ gateway has opened.
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            // nosemgrep: csharp-sqli -- allow-list: RecentLoneSql emits fixed text with literal columns and the const table name; $limit is bound
            command.CommandText = RecentLoneSql(columns);
            _ = command.Parameters.AddWithValue("$limit", RecentDecisionWindow);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var connector = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim().ToLowerInvariant();
                var target = reader.IsDBNull(1) ? string.Empty : reader.GetString(1).Trim();
                long? enforced = reader.IsDBNull(2) ? null : reader.GetInt64(2);
                rows.Add(new RecentRow(reader.GetString(3), reader.GetInt64(4), connector, target, HookDecisionRowDecision(reader.IsDBNull(5) ? null : reader.GetString(5), enforced)));
            }

            rows.Sort(static (a, b) =>
            {
                var byTime = string.CompareOrdinal(b.Timestamp, a.Timestamp);
                return byTime != 0 ? byTime : b.RowId.CompareTo(a.RowId);
            });
            if (rows.Count > RecentWindow)
            {
                rows.RemoveRange(RecentWindow, rows.Count - RecentWindow);
            }
        }

        var fleet = new Tally();
        var perConnector = new Dictionary<string, Tally>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            fleet.Add(row.Decision, row.Target);
            if (!perConnector.TryGetValue(row.Connector, out var tally))
            {
                perConnector[row.Connector] = tally = new Tally();
            }

            tally.Add(row.Decision, row.Target);
        }

        var split = new Dictionary<string, RecentHookSplit>(StringComparer.OrdinalIgnoreCase);
        foreach (var (connector, tally) in perConnector)
        {
            split[connector] = tally.ToSplit();
        }

        return (fleet.ToSplit(), split);
    }

    private async Task<IReadOnlyList<string>> ExplainCoreAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(DatabasePath))
        {
            return Array.Empty<string>();
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var interrupt = ReaderOffload.InterruptOnCancel(connection, cancellationToken);

        var columns = await ColumnsAsync(connection, cancellationToken).ConfigureAwait(false);
        if (!columns.Contains("action") || !columns.Contains("timestamp"))
        {
            return Array.Empty<string>();
        }

        var statements = new List<string> { CallsSql(columns), ScanSql(columns), RecentSql(columns) };
        if (await LoneTrackedAsync(connection, null, cancellationToken).ConfigureAwait(false))
        {
            statements.AddRange([LoneTotalSql, AwaitingSql, LoneScanSql(columns), RecentLoneSql(columns)]);
        }

        var lines = new List<string>();
        foreach (var sql in statements)
        {
            await using var command = connection.CreateCommand();
            // nosemgrep: csharp-sqli -- allow-list: the EXPLAIN prefix and the Sql builders, as annotated above
            command.CommandText = "EXPLAIN QUERY PLAN " + sql;
            foreach (var name in new[] { "$ts", "$rid", "$limit" })
            {
                if (sql.Contains(name, StringComparison.Ordinal))
                {
                    _ = command.Parameters.AddWithValue(name, name == "$ts" ? string.Empty : name == "$rid" ? -1L : _chunk);
                }
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                lines.Add(reader.GetString(3));
            }
        }

        return lines;
    }

    private static string ConnectorColumn(HashSet<string> columns) => columns.Contains("connector") ? "connector" : "NULL";

    private static string DetailsExpression(HashSet<string> columns) =>
        columns.Contains("details") ? $"substr(details, 1, {DetailsLimit.ToString(CultureInfo.InvariantCulture)})" : "NULL";

    private static string EnforcedColumn(HashSet<string> columns) => columns.Contains("enforced") ? "enforced" : "NULL";

    private static string TargetColumn(HashSet<string> columns) => columns.Contains("target") ? "target" : "NULL";

    private static string CallsSql(HashSet<string> columns) =>
        $"SELECT lower(trim(COALESCE({ConnectorColumn(columns)}, ''))), COUNT(*) FROM audit_events WHERE action = 'connector-hook' GROUP BY 1";

    /// <summary>
    /// The next chunk of hook rows after the watermark, oldest first. Details is returned only for a row that could be a block (enforced, or
    /// the words block / deny somewhere in it), so the long tail of allow rows costs no marshalling.
    /// </summary>
    private static string ScanSql(HashSet<string> columns)
    {
        var details = DetailsExpression(columns);
        var enforced = EnforcedColumn(columns);
        var candidate = columns.Contains("details")
            ? $"({enforced} IS NOT NULL AND {enforced} <> 0) OR {details} LIKE '%block%' OR {details} LIKE '%deny%'"
            : $"({enforced} IS NOT NULL AND {enforced} <> 0)";

        return $"SELECT rowid, timestamp, {ConnectorColumn(columns)}, CASE WHEN {candidate} THEN {details} END, {enforced} " +
               "FROM audit_events WHERE action = 'connector-hook' AND timestamp >= $ts AND (timestamp > $ts OR rowid > $rid) " +
               "ORDER BY timestamp, rowid LIMIT $limit";
    }

    /// <summary>The newest connector-hook rows; with <paramref name="tracked"/> also their timestamp and rowid, to merge them with the lone rows.</summary>
    private static string RecentSql(HashSet<string> columns, bool tracked = false) =>
        $"SELECT {ConnectorColumn(columns)}, {TargetColumn(columns)}, {DetailsExpression(columns)}, {EnforcedColumn(columns)}{(tracked ? ", timestamp, rowid" : string.Empty)} " +
        "FROM audit_events WHERE action = 'connector-hook' ORDER BY timestamp DESC, rowid DESC LIMIT $limit";

    /// <summary>
    /// The record body of a native row (upstream <c>HookDecisionBodySQL</c>, <c>internal/audit/hook_row_of_record_sql.go</c> at 1.0.10-1.0.12):
    /// <c>payload_json</c>, else the projected record's <c>body</c>. NULL on a table without either column.
    /// </summary>
    private static string BodyExpression(HashSet<string> columns, string alias)
    {
        var payload = columns.Contains("payload_json") ? $"NULLIF({alias}.payload_json, '')" : "NULL";
        var projected = columns.Contains("projected_record_json")
            ? $"CASE WHEN json_valid(COALESCE({alias}.projected_record_json, '')) THEN json_extract({alias}.projected_record_json, '$.body') END"
            : "NULL";
        return $"COALESCE({payload}, {projected})";
    }

    private static string LoneExists(string alias) =>
        $"EXISTS (SELECT 1 FROM {LoneTable} AS hook_lone WHERE hook_lone.audit_event_id = {alias}.id)";

    /// <summary>The next chunk of <c>hook_decision</c> rows after the lone watermark, oldest first, each marked lone or paired; a lone row brings its body.</summary>
    private static string LoneScanSql(HashSet<string> columns)
    {
        var connector = columns.Contains("connector") ? "d.connector" : "NULL";
        var enforced = columns.Contains("enforced") ? "d.enforced" : "NULL";
        // The chunk is a co-routine (its LIMIT keeps it from being flattened), so the lone lookup runs once per row; a lone row's body is
        // then read by rowid, and a paired row's never.
        return $"SELECT c.rid, c.ts, c.connector, c.lone, c.enforced, CASE WHEN c.lone = 1 THEN (SELECT {BodyExpression(columns, "e")} FROM audit_events AS e WHERE e.rowid = c.rid) END " +
               $"FROM (SELECT d.rowid AS rid, d.timestamp AS ts, {connector} AS connector, CASE WHEN {LoneExists("d")} THEN 1 ELSE 0 END AS lone, {enforced} AS enforced " +
               "FROM audit_events AS d WHERE d.action = 'hook_decision' AND d.timestamp >= $ts AND (d.timestamp > $ts OR d.rowid > $rid) " +
               "ORDER BY d.timestamp, d.rowid LIMIT $limit) AS c";
    }

    /// <summary>
    /// The lone rows among the newest <see cref="RecentDecisionWindow"/> <c>hook_decision</c> rows. Its target is the <c>target</c> column, else
    /// the body's <c>defenseclaw.hook.event</c>, as the TUI's hook list shows it (upstream <c>cli/defenseclaw/db.py</c> 1.0.10:980).
    /// </summary>
    private static string RecentLoneSql(HashSet<string> columns)
    {
        var connector = columns.Contains("connector") ? "d.connector" : "NULL";
        var enforced = columns.Contains("enforced") ? "d.enforced" : "NULL";
        var target = columns.Contains("target") ? "d.target" : "NULL";
        return "SELECT connector, CASE WHEN TRIM(COALESCE(target, '')) <> '' THEN target " +
               "WHEN json_valid(COALESCE(body, '')) THEN json_extract(body, '$.\"defenseclaw.hook.event\"') END, enforced, ts, rid, body FROM (" +
               $"SELECT {connector} AS connector, {target} AS target, {enforced} AS enforced, d.timestamp AS ts, d.rowid AS rid, {BodyExpression(columns, "d")} AS body " +
               "FROM (SELECT rowid AS r FROM audit_events WHERE action = 'hook_decision' ORDER BY timestamp DESC, rowid DESC LIMIT $limit) AS w " +
               "CROSS JOIN audit_events AS d ON d.rowid = w.r " +
               $"WHERE {LoneExists("d")})";
    }

    private static async Task<HashSet<string>> ColumnsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info('audit_events')";

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            _ = columns.Add(reader.GetString(0));
        }

        return columns;
    }

    /// <summary>Counts for one recent scope; insertion-ordered so a tie in the busiest target goes to the first seen, as the TUI's <c>max</c> does.</summary>
    private sealed class Tally
    {
        private readonly Dictionary<string, int> _hits = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _blocked = new(StringComparer.Ordinal);
        private int _allow;
        private int _alert;
        private int _block;

        public void Add(string decision, string target)
        {
            switch (decision)
            {
                case "block":
                    _block++;
                    var key = target.Length == 0 ? "(unknown)" : target;
                    _blocked[key] = _blocked.TryGetValue(key, out var seen) ? seen + 1 : 1;
                    break;
                case "alert":
                    _alert++;
                    break;
                default:
                    _allow++;
                    break;
            }

            if (target.Length > 0)
            {
                _hits[target] = _hits.TryGetValue(target, out var hit) ? hit + 1 : 1;
            }
        }

        public RecentHookSplit ToSplit()
        {
            var (top, _) = Max(_hits);
            var (blockedTarget, blockedCount) = Max(_blocked);
            return new RecentHookSplit(_allow, _alert, _block, top, blockedTarget, blockedCount);
        }

        private static (string Key, int Count) Max(Dictionary<string, int> counts)
        {
            var best = (Key: string.Empty, Count: 0);
            foreach (var (key, count) in counts)
            {
                if (count > best.Count)
                {
                    best = (key, count);
                }
            }

            return best;
        }
    }
}
