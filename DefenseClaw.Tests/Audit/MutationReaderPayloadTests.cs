using DefenseClaw.Core.Audit;
using DefenseClaw.Tests.TestSupport;

namespace DefenseClaw.Tests;

/// <summary>
/// The change history's audit arm on runtime 1.0.4 and later: a native control-plane row (<c>config.change.applied</c>, upstream
/// <c>internal/audit/control_plane_v8.go</c>) keeps its record in <c>payload_json</c> with <c>structured_json</c> NULL, and the runtime's read rule shows it from
/// there. Rows of older runtimes and <c>legacy.audit.*</c> rows read as before. Synthetic rows in the real v8 DDL only.
/// </summary>
public sealed class MutationReaderPayloadTests : IDisposable
{
    private const string ChangePayload =
        """{"defenseclaw.admin.operation":"update","defenseclaw.admin.target_ref":"config:guardrail.mode","defenseclaw.admin.after_state":"observe"}""";

    private readonly TestAuditDatabase _database = RuntimeFixtures.CreateAuditDatabase();

    public void Dispose() => _database.Dispose();

    private void Row(string id, string second, string eventName, string? structured, string? payload) =>
        RuntimeFixtures.InsertV8Event(
            _database, id, $"2026-12-01T10:00:{second}.000000001Z", "config.change.applied", "compliance.activity", eventName,
            details: "change " + id, structuredJson: structured, payloadJson: payload, actor: "cli");

    private async Task<MutationItem> ItemAsync(string id) =>
        Assert.Single((await new MutationReader(_database.Path).ReadAsync()).Items, i => i.Id == id);

    [Fact]
    public async Task A_native_change_row_shows_its_payload_json_as_the_recorded_detail()
    {
        Row("native", "01", "config.change.applied", structured: null, payload: ChangePayload);

        var item = await ItemAsync("native");

        Assert.Equal(ChangePayload, item.StructuredJson);
        Assert.Equal("payload_json", item.RecordedColumn);
        Assert.Empty(item.Oversized);
    }

    [Fact]
    public async Task A_row_with_its_own_structured_json_reads_exactly_as_before()
    {
        // 1.0.0-1.0.3 (structured_json = payload) and every legacy.audit.* row keep their own structured_json.
        Row("old", "01", "config.change.applied", structured: """{"k":"old"}""", payload: ChangePayload);
        Row("compat", "02", "legacy.audit.acknowledge", structured: """{"k":"compat"}""", payload: null);

        var old = await ItemAsync("old");
        var compat = await ItemAsync("compat");

        Assert.Equal("""{"k":"old"}""", old.StructuredJson);
        Assert.Equal(string.Empty, old.RecordedColumn);
        Assert.Equal("""{"k":"compat"}""", compat.StructuredJson);
        Assert.Equal(string.Empty, compat.RecordedColumn);
    }

    [Fact]
    public async Task A_legacy_audit_row_without_structured_json_does_not_show_a_payload_json()
    {
        Row("compat", "01", "legacy.audit.doctor", structured: null, payload: ChangePayload);

        var item = await ItemAsync("compat");

        Assert.Equal(string.Empty, item.StructuredJson);
        Assert.Equal(string.Empty, item.RecordedColumn);
    }

    [Fact]
    public async Task An_oversized_payload_json_is_listed_with_its_size()
    {
        Row("big", "01", "config.change.applied", structured: null, payload: "{\"pad\":\"" + new string('x', MutationReader.PayloadLimit + 10) + "\"}");

        var item = await ItemAsync("big");

        Assert.Equal(string.Empty, item.StructuredJson);
        Assert.Equal("payload_json", Assert.Single(item.Oversized).Column);
        Assert.Equal("payload_json", item.RecordedColumn);
    }

    [Fact]
    public async Task A_table_without_payload_json_reads_as_it_always_did_and_the_plan_is_unchanged()
    {
        Row("plain", "01", "config.change.applied", structured: """{"k":"v"}""", payload: null);
        using (var connection = _database.OpenWritable())
        using (var drop = connection.CreateCommand())
        {
            drop.CommandText = "ALTER TABLE audit_events DROP COLUMN payload_json";
            _ = drop.ExecuteNonQuery();
        }

        SqlitePools.Release(_database.Path);

        var item = await ItemAsync("plain");
        Assert.Equal("""{"k":"v"}""", item.StructuredJson);
        Assert.DoesNotContain(await new MutationReader(_database.Path).ExplainAsync(), line => line.Contains("TEMP B-TREE", StringComparison.Ordinal));
    }
}
