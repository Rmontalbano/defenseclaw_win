using System.Text.Json;

namespace DefenseClaw.Core.Audit;

/// <summary>
/// Keyset pagination cursor. Ordering uses <c>retention_timestamp_unix_nano</c> — the
/// column the DB's own retention triggers maintain, and which the
/// <c>idx_retention_audit_events_timestamp(retention_timestamp_unix_nano, id)</c> index
/// covers. Ordering on the raw <c>timestamp</c> text is not safe: Go writes RFC3339Nano
/// with trailing zeros trimmed, so <c>…:23.1Z</c> sorts after <c>…:23.15Z</c>.
/// </summary>
/// <param name="TimestampNanos">The sort timestamp, nanoseconds since the epoch.</param>
/// <param name="Id">The event id (empty for a row whose id is NULL).</param>
/// <param name="RowId">
/// The SQLite rowid of the row, which breaks a tie that the id cannot: <c>id TEXT PRIMARY KEY</c> admits any number of NULLs, so rows without an id
/// on one timestamp tie on both. 0 means the cursor does not know it (a token from before it existed, a caller that has only a timestamp and an id);
/// the page then continues by (timestamp, id) alone.
/// </param>
public readonly record struct AuditCursor(long TimestampNanos, string Id, long RowId = 0)
{
    /// <summary>Round-trippable token for stashing in view state: <c>NANOS:ID</c>, or <c>NANOS@ROWID:ID</c> when the rowid is known.</summary>
    public string ToToken() => RowId > 0 ? $"{TimestampNanos}@{RowId}:{Id}" : $"{TimestampNanos}:{Id}";

    public static bool TryParse(string? token, out AuditCursor cursor)
    {
        cursor = default;
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var separator = token.IndexOf(':');
        if (separator <= 0 || separator == token.Length - 1)
        {
            return false;
        }

        var head = token.AsSpan(0, separator);
        long rowId = 0;
        var at = head.IndexOf('@');
        if (at >= 0)
        {
            if (!long.TryParse(head[(at + 1)..], out rowId) || rowId <= 0)
            {
                return false;
            }

            head = head[..at];
        }

        if (!long.TryParse(head, out var nanos))
        {
            return false;
        }

        cursor = new AuditCursor(nanos, token[(separator + 1)..], rowId);
        return true;
    }
}

/// <summary>
/// One row of <c>audit_events</c>. <see cref="StructuredJson"/> is parsed on first
/// access — the column is often several kilobytes and most rows are never expanded in
/// the UI.
/// </summary>
public sealed class AuditEvent
{
    private readonly object _parseGate = new();
    private IReadOnlyDictionary<string, JsonElement>? _structured;
    private bool _parsed;
    private IReadOnlyDictionary<string, JsonElement>? _payload;
    private bool _payloadParsed;

    public required string Id { get; init; }

    /// <summary>Parsed timestamp. Falls back to <see cref="TimestampNanos"/> when the text is odd.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>The column verbatim, e.g. <c>2026-07-28T19:41:04.536967Z</c>.</summary>
    public required string RawTimestamp { get; init; }

    /// <summary>Sort key; see <see cref="AuditCursor"/>.</summary>
    public long TimestampNanos { get; init; }

    /// <summary>e.g. <c>scan-finding</c>, <c>hook_decision</c>, <c>tool_invocation</c>.</summary>
    public required string Action { get; init; }

    public string? Target { get; init; }

    public string? Actor { get; init; }

    public string? Details { get; init; }

    /// <summary>INFO / LOW / MEDIUM / HIGH / CRITICAL as stored.</summary>
    public string? Severity { get; init; }

    /// <summary>e.g. <c>platform.health</c>, <c>asset.scan</c>, <c>guardrail.evaluation</c>.</summary>
    public string? Bucket { get; init; }

    /// <summary>Often NULL — plenty of platform events are not connector-scoped.</summary>
    public string? Connector { get; init; }

    public string? EventName { get; init; }

    public string? AgentName { get; init; }

    public string? ToolName { get; init; }

    public string? SessionId { get; init; }

    public string? RunId { get; init; }

    public string? RequestId { get; init; }

    public string? TraceId { get; init; }

    public string? Source { get; init; }

    public string? Signal { get; init; }

    public string? BinaryVersion { get; init; }

    /// <summary>Raw <c>structured_json</c> column; null when the row carries none, and when it was too large to load (see <see cref="Oversized"/>).</summary>
    public string? StructuredJsonRaw { get; init; }

    /// <summary>
    /// The values of this row that were bigger than the reader's payload limit (<see cref="AuditReader.DefaultPayloadLimitBytes"/>) and so were
    /// left in the database: their columns (<see cref="Details"/>, <see cref="StructuredJsonRaw"/>) are null, and each entry says which column,
    /// how big and the limit. Empty for a complete row. A row with entries is not an empty row and not a failed read: it is a row whose
    /// payload is unavailable, for that reason.
    /// </summary>
    public IReadOnlyList<OversizedValue> Oversized { get; init; } = Array.Empty<OversizedValue>();

    /// <summary>True when part of the row was too large to load (see <see cref="Oversized"/>).</summary>
    public bool IsOversized => Oversized.Count > 0;

    public AuditSeverity SeverityLevel => AuditSeverityExtensions.Parse(Severity);

    /// <summary>The SQLite rowid (0 when the row was not read with it); the last tie-break of the page order.</summary>
    public long RowId { get; init; }

    public AuditCursor Cursor => new(TimestampNanos, Id, RowId);

    /// <summary>
    /// Lazily parsed <c>structured_json</c>. Malformed JSON yields an empty map rather
    /// than throwing — one bad row must not break a whole page of results.
    /// </summary>
    public IReadOnlyDictionary<string, JsonElement> StructuredJson
    {
        get
        {
            if (_parsed)
            {
                return _structured!;
            }

            lock (_parseGate)
            {
                if (!_parsed)
                {
                    _structured = ParseStructured(StructuredJsonRaw);
                    _parsed = true;
                }
            }

            return _structured!;
        }
    }

    public string? StructuredString(string key) =>
        StructuredJson.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// Raw <c>payload_json</c> column. Only a query with <see cref="AuditQuery.IncludePayload"/> loads it; null otherwise, when the row or the table has
    /// none, and when it was too large to load (then listed in <see cref="Oversized"/>).
    /// </summary>
    public string? PayloadJsonRaw { get; init; }

    /// <summary>
    /// Lazily parsed <c>payload_json</c>, apart from <see cref="StructuredJson"/>. Empty for a <c>legacy.audit.*</c> compatibility row, whose payload is
    /// the compatibility body rather than the fields (upstream <c>StructuredJSONReadSQL</c> reads such a row's <c>structured_json</c> only).
    /// </summary>
    public IReadOnlyDictionary<string, JsonElement> PayloadJson
    {
        get
        {
            if (_payloadParsed)
            {
                return _payload!;
            }

            lock (_parseGate)
            {
                if (!_payloadParsed)
                {
                    _payload = EventName?.StartsWith(LegacyCompatibilityPrefix, StringComparison.Ordinal) == true
                        ? ParseStructured(null)
                        : ParseStructured(PayloadJsonRaw);
                    _payloadParsed = true;
                }
            }

            return _payload!;
        }
    }

    /// <summary>
    /// A structured field: from <c>structured_json</c> when that has it, else from <c>payload_json</c> (see <see cref="PayloadJson"/>), where a native v8 row
    /// keeps its fields and leaves <c>structured_json</c> empty.
    /// </summary>
    public bool TryGetField(string key, out JsonElement value) =>
        StructuredJson.TryGetValue(key, out value) || PayloadJson.TryGetValue(key, out value);

    /// <summary><see cref="StructuredString"/> that also reads <c>payload_json</c> (see <see cref="TryGetField"/>).</summary>
    public string? FieldString(string key) =>
        TryGetField(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// True for a row the runtime's own read rule (upstream <c>StructuredJSONReadSQL</c>, 1.0.4 and later) takes the fields of from <c>payload_json</c>:
    /// its <c>structured_json</c> is NULL or empty (and was not merely too large to load), and its <c>event_name</c> is set and not a
    /// <c>legacy.audit.*</c> compatibility name. Says nothing about whether <c>payload_json</c> was loaded or holds anything.
    /// </summary>
    public bool ReadsPayloadJson =>
        string.IsNullOrEmpty(StructuredJsonRaw)
        && !Oversized.Any(static o => string.Equals(o.Column, "structured_json", StringComparison.Ordinal))
        && EventName is not null
        && !EventName.StartsWith(LegacyCompatibilityPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The column the read rule takes this row's fields from: <c>payload_json</c> when <see cref="ReadsPayloadJson"/> and it was loaded (or was too large to
    /// load), else <c>structured_json</c>. A row read without <see cref="AuditQuery.IncludePayload"/> is always <c>structured_json</c>.
    /// </summary>
    public string FieldsColumn =>
        ReadsPayloadJson && (!string.IsNullOrEmpty(PayloadJsonRaw) || Oversized.Any(static o => string.Equals(o.Column, "payload_json", StringComparison.Ordinal)))
            ? "payload_json"
            : "structured_json";

    /// <summary>The fields of the row as the read rule gives them: <see cref="PayloadJson"/> when <see cref="FieldsColumn"/> is <c>payload_json</c>, else <see cref="StructuredJson"/>.</summary>
    public IReadOnlyDictionary<string, JsonElement> Fields =>
        string.Equals(FieldsColumn, "payload_json", StringComparison.Ordinal) ? PayloadJson : StructuredJson;

    private const string LegacyCompatibilityPrefix = "legacy.audit.";

    private static IReadOnlyDictionary<string, JsonElement> ParseStructured(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        }

        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["value"] = document.RootElement.Clone(),
                };
            }

            var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                // Clone: the JsonDocument is disposed as we leave this scope.
                result[property.Name] = property.Value.Clone();
            }

            return result;
        }
        catch (JsonException)
        {
            return new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        }
    }
}
