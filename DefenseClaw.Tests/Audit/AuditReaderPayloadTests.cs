using System.Globalization;
using System.Text.Json;
using DefenseClaw.Core.Audit;
using DefenseClaw.Tests.TestSupport;
using Microsoft.Data.Sqlite;

namespace DefenseClaw.Tests;

/// <summary>
/// <see cref="AuditQuery.IncludePayload"/>: a native v8 row (runtime 1.0.4 and later) keeps its fields as top-level keys of <c>payload_json</c> and leaves
/// <c>structured_json</c> NULL. The column is read only on request, within <see cref="AuditReader.PayloadJsonLimitBytes"/>, and only when the table has it.
/// Synthetic rows from the real DDL only.
/// </summary>
public sealed class AuditReaderPayloadTests : IDisposable
{
    private const string Key = "defenseclaw.ai.discovery.active_signals";

    private static readonly DateTimeOffset Base = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly TestAuditDatabase _database = new(FixtureFiles.AuditSchema);

    public void Dispose() => _database.Dispose();

    private AuditReader Reader() => new(_database.Path);

    private static AuditQuery Query(bool includePayload) => new() { Bucket = "ai.discovery", IncludePayload = includePayload };

    private void Row(string id, int minute, string? structured, string? payload, string eventName = "ai.discovery.completed")
    {
        _database.InsertEvent(id, Base.AddMinutes(minute), "ai_discovery", "INFO", "ai.discovery", details: eventName, structuredJson: structured, eventName: eventName);
        if (payload is not null)
        {
            SetPayload(id, payload);
        }
    }

    private void SetPayload(string id, string payload)
    {
        using var connection = _database.OpenWritable();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE audit_events SET payload_json = $payload WHERE id = $id";
        _ = command.Parameters.AddWithValue("$payload", payload);
        _ = command.Parameters.AddWithValue("$id", id);
        _ = command.ExecuteNonQuery();
    }

    private static string Payload(int active) =>
        "{\"defenseclaw.ai.discovery.source\":\"scheduled\",\"defenseclaw.ai.discovery.result\":\"ok\",\"" + Key + "\":" + active.ToString(CultureInfo.InvariantCulture) + "}";

    private static async Task<AuditEvent> OnlyAsync(AuditReader reader, bool includePayload) =>
        Assert.Single((await reader.QueryAsync(Query(includePayload))).Events);

    [Fact]
    public async Task A_table_without_a_payload_json_column_is_read_without_error_when_the_payload_is_asked_for()
    {
        Row("a", 1, structured: """{"defenseclaw.ai.discovery.source":"scheduled"}""", payload: null);
        using (var connection = _database.OpenWritable())
        using (var drop = connection.CreateCommand())
        {
            // An older database: the column is not there at all.
            drop.CommandText = "ALTER TABLE audit_events DROP COLUMN payload_json";
            _ = drop.ExecuteNonQuery();
        }

        SqlitePools.Release(_database.Path);

        var evt = await OnlyAsync(Reader(), includePayload: true);

        Assert.Null(evt.PayloadJsonRaw);
        Assert.Empty(evt.PayloadJson);
        Assert.Equal("scheduled", evt.FieldString("defenseclaw.ai.discovery.source"));
        Assert.Empty(evt.Oversized);
    }

    [Fact]
    public async Task A_native_row_with_no_structured_json_gives_its_fields_from_payload_json()
    {
        Row("a", 1, structured: null, payload: Payload(active: 129));

        var evt = await OnlyAsync(Reader(), includePayload: true);

        Assert.Equal(Payload(129), evt.PayloadJsonRaw);
        Assert.True(evt.TryGetField(Key, out var active));
        Assert.Equal(JsonValueKind.Number, active.ValueKind);
        Assert.Equal(129, active.GetInt64());
        Assert.Equal("scheduled", evt.FieldString("defenseclaw.ai.discovery.source"));
        Assert.Equal("ok", evt.FieldString("defenseclaw.ai.discovery.result"));
        Assert.Null(evt.FieldString("defenseclaw.ai.discovery.missing"));
        Assert.Empty(evt.Oversized);
    }

    [Fact]
    public async Task Structured_json_wins_over_payload_json_when_both_have_the_key()
    {
        Row("a", 1, structured: "{\"" + Key + "\":7}", payload: Payload(active: 99));

        var evt = await OnlyAsync(Reader(), includePayload: true);

        Assert.True(evt.TryGetField(Key, out var active));
        Assert.Equal(7, active.GetInt64());

        // A key only payload_json has is still found.
        Assert.Equal("ok", evt.FieldString("defenseclaw.ai.discovery.result"));
    }

    [Fact]
    public async Task A_legacy_audit_event_ignores_its_payload_json()
    {
        Row("a", 1, structured: null, payload: Payload(active: 5), eventName: "legacy.audit.x");

        var evt = await OnlyAsync(Reader(), includePayload: true);

        Assert.NotNull(evt.PayloadJsonRaw);
        Assert.Empty(evt.PayloadJson);
        Assert.False(evt.TryGetField(Key, out _));
        Assert.Null(evt.FieldString("defenseclaw.ai.discovery.result"));
    }

    [Fact]
    public async Task An_oversized_payload_json_is_unavailable_and_listed_while_the_other_columns_are_intact()
    {
        var big = "{\"" + Key + "\":1,\"pad\":\"" + new string('x', (int)AuditReader.PayloadJsonLimitBytes + 100) + "\"}";
        Row("a", 1, structured: null, payload: big);

        var evt = await OnlyAsync(Reader(), includePayload: true);

        Assert.Null(evt.PayloadJsonRaw);
        Assert.False(evt.TryGetField(Key, out _));
        var over = Assert.Single(evt.Oversized);
        Assert.Equal("payload_json", over.Column);
        Assert.Equal(AuditReader.PayloadJsonLimitBytes, over.LimitBytes);
        Assert.True(over.Bytes > AuditReader.PayloadJsonLimitBytes);

        Assert.Equal("a", evt.Id);
        Assert.Equal("ai_discovery", evt.Action);
        Assert.Equal("ai.discovery.completed", evt.Details);
        Assert.Equal("ai.discovery.completed", evt.EventName);
        Assert.Equal("ai.discovery", evt.Bucket);
    }

    [Fact]
    public async Task Without_the_opt_in_the_payload_is_not_loaded_even_when_the_column_has_data()
    {
        Row("a", 1, structured: null, payload: Payload(active: 129));

        var evt = await OnlyAsync(Reader(), includePayload: false);

        Assert.Null(evt.PayloadJsonRaw);
        Assert.Empty(evt.PayloadJson);
        Assert.False(evt.TryGetField(Key, out _));
        Assert.Empty(evt.Oversized);
    }

    [Fact]
    public async Task An_oversized_payload_does_not_spoil_the_rows_around_it()
    {
        var big = "{\"pad\":\"" + new string('x', (int)AuditReader.PayloadJsonLimitBytes + 100) + "\"}";
        Row("a", 1, structured: null, payload: Payload(active: 1));
        Row("b", 2, structured: null, payload: big);
        Row("c", 3, structured: null, payload: Payload(active: 3));

        var events = (await Reader().QueryAsync(Query(includePayload: true))).Events;

        Assert.Equal(new[] { "c", "b", "a" }, events.Select(e => e.Id));
        Assert.Equal(new[] { true, false, true }, events.Select(e => e.PayloadJsonRaw is not null));
        Assert.Equal(new[] { 0, 1, 0 }, events.Select(e => e.Oversized.Count));
    }

    // Not covered: that the page statement without IncludePayload never names payload_json. AuditReader.ExplainAsync returns the EXPLAIN QUERY PLAN
    // lines, not the statement's text, and BuildPageSql is private, so there is no seam to read the text from.
}
