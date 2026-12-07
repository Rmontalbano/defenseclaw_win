using DefenseClaw.Core.Audit;
using DefenseClaw.Tests.TestSupport;

namespace DefenseClaw.Tests;

/// <summary>
/// The runtime's read rule for an audit row's fields (upstream <c>internal/audit/structured_json_read.go</c>, 1.0.4 and later): <c>structured_json</c> when it
/// holds text, else <c>payload_json</c> for a native row (event name set, not <c>legacy.audit.*</c>). Native rows of 1.0.4+ are written with
/// <c>structured_json</c> NULL (<c>event_history_v8.go</c>, GAP-0614); rows of 1.0.0-1.0.3 and every <c>legacy.audit.*</c> row keep their own. Synthetic rows in the
/// real v8 DDL only.
/// </summary>
public sealed class AuditPayloadReadRuleTests : IDisposable
{
    private const string Ts = "2026-12-01T10:00:00.000000001Z";
    private const string FindingPayload =
        """{"defenseclaw.finding.rule_id":"R-SYN-1","defenseclaw.finding.title":"Synthetic finding","defenseclaw.scan.scanner":"skill-scanner"}""";

    private readonly TestAuditDatabase _database = RuntimeFixtures.CreateAuditDatabase();

    public void Dispose() => _database.Dispose();

    private AuditReader Reader() => new(_database.Path);

    private void Row(string id, string eventName, string? structured, string? payload, int second = 0) =>
        RuntimeFixtures.InsertV8Event(
            _database, id, Ts.Replace("00.000000001", second.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + ".000000001", StringComparison.Ordinal),
            "scan-finding", "security.finding", eventName, details: "scanner=skill-scanner", structuredJson: structured, payloadJson: payload);

    private async Task<AuditEvent> PageRowAsync(string id) =>
        Assert.Single((await Reader().QueryAsync(new AuditQuery { Buckets = new[] { "security.finding" } })).Events, e => e.Id == id);

    [Fact]
    public async Task A_native_row_reads_its_fields_from_payload_json_for_the_selected_row_only()
    {
        Row("native", "finding.observed", structured: null, payload: FindingPayload);
        var reader = Reader();
        var row = Assert.Single((await reader.QueryAsync(new AuditQuery { Buckets = new[] { "security.finding" } })).Events);

        // The page did not load the column: the list's statement is the one it always was.
        Assert.Null(row.PayloadJsonRaw);
        Assert.True(row.ReadsPayloadJson);
        Assert.Equal("structured_json", row.FieldsColumn);
        var pages = reader.PageQueryCount;
        var decoded = reader.RowsDecoded;

        var read = await reader.ReadPayloadJsonAsync(row);

        Assert.Equal(FindingPayload, read.Text);
        Assert.Null(read.Oversized);
        Assert.Equal(pages, reader.PageQueryCount);
        Assert.Equal(decoded, reader.RowsDecoded);
    }

    [Fact]
    public async Task A_legacy_row_with_structured_json_reads_as_before_and_its_payload_is_never_asked_for()
    {
        Row("legacy", "legacy.audit.scan.finding", structured: """{"rule_id":"R-OLD"}""", payload: null);

        var row = await PageRowAsync("legacy");

        Assert.False(row.ReadsPayloadJson);
        Assert.Equal("structured_json", row.FieldsColumn);
        Assert.Equal("R-OLD", row.Fields["rule_id"].GetString());
        Assert.Same(AuditPayloadRead.None, await Reader().ReadPayloadJsonAsync(row));
    }

    [Fact]
    public async Task A_one_point_zero_three_native_row_keeps_its_fields_in_structured_json_and_reads_as_before()
    {
        // 1.0.0-1.0.3 wrote structured_json = payload_json for a native row (1.0.3 event_history_v8.go:669).
        Row("old", "finding.observed", structured: FindingPayload, payload: FindingPayload);

        var row = await PageRowAsync("old");

        Assert.False(row.ReadsPayloadJson);
        Assert.Equal("R-SYN-1", row.Fields["defenseclaw.finding.rule_id"].GetString());
        Assert.False((await Reader().ReadPayloadJsonAsync(row)).HasValue);
    }

    [Fact]
    public async Task A_legacy_audit_row_without_structured_json_never_shows_its_payload_json()
    {
        Row("compat", "legacy.audit.connector.hook", structured: null, payload: FindingPayload);

        var row = await PageRowAsync("compat");

        Assert.False(row.ReadsPayloadJson);
        Assert.False((await Reader().ReadPayloadJsonAsync(row)).HasValue);
        var withPayload = Assert.Single(await Reader().GetByIdsAsync(new[] { "compat" }, includePayload: true));
        Assert.Equal("structured_json", withPayload.FieldsColumn);
        Assert.Empty(withPayload.Fields);
    }

    [Fact]
    public async Task The_statement_checks_the_rule_again_so_a_stale_row_model_cannot_show_payload_json()
    {
        Row("both", "finding.observed", structured: """{"k":"v"}""", payload: FindingPayload);

        // A row model that (wrongly) has no structured_json: the database's own column still wins.
        var stale = new AuditEvent { Id = "both", Timestamp = DateTimeOffset.UnixEpoch, RawTimestamp = Ts, Action = "scan-finding", EventName = "finding.observed" };

        Assert.True(stale.ReadsPayloadJson);
        Assert.False((await Reader().ReadPayloadJsonAsync(stale)).HasValue);
    }

    [Fact]
    public async Task A_table_with_payload_json_but_not_the_rules_other_columns_reads_as_nothing_instead_of_failing()
    {
        // The runtime adds event_name and payload_json in one migration (1.0.11 internal/audit/store.go, "observability v8"), so this shape is only a
        // hand-made or damaged file; the read rule also needs structured_json and event_name, and the probe now checks all three.
        var directory = Directory.CreateTempSubdirectory("dc-payload-probe-");
        var path = Path.Combine(directory.FullName, "audit.db");
        try
        {
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE audit_events (id TEXT, timestamp TEXT, action TEXT, payload_json TEXT); INSERT INTO audit_events VALUES ('p', 'x', 'scan-finding', '{}');";
                _ = command.ExecuteNonQuery();
            }

            var row = new AuditEvent { Id = "p", Timestamp = DateTimeOffset.UnixEpoch, RawTimestamp = Ts, Action = "scan-finding", EventName = "finding.observed" };
            Assert.False((await new AuditReader(path).ReadPayloadJsonAsync(row)).HasValue);
        }
        finally
        {
            SqlitePools.Release(directory.FullName);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task An_oversized_payload_json_comes_back_as_its_size()
    {
        Row("big", "finding.observed", structured: null, payload: "{\"pad\":\"" + new string('x', (int)AuditReader.PayloadJsonLimitBytes + 10) + "\"}");

        var read = await Reader().ReadPayloadJsonAsync(await PageRowAsync("big"));

        Assert.Null(read.Text);
        Assert.Equal("payload_json", read.Oversized!.Column);
        Assert.True(read.HasValue);
    }

    [Fact]
    public async Task By_id_with_the_payload_gives_the_alert_fields_of_a_native_row_and_without_it_nothing_changes()
    {
        Row("native", "finding.observed", structured: null, payload: FindingPayload);

        var plain = Assert.Single(await Reader().GetByIdsAsync(new[] { "native" }));
        var full = Assert.Single(await Reader().GetByIdsAsync(new[] { "native" }, includePayload: true));

        Assert.Null(plain.PayloadJsonRaw);
        Assert.Empty(plain.Fields);
        Assert.Equal("payload_json", full.FieldsColumn);
        Assert.Equal("Synthetic finding", full.Fields["defenseclaw.finding.title"].GetString());
    }
}
