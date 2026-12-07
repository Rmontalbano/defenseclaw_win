namespace DefenseClaw.Core.Audit;

/// <summary>
/// What <see cref="AuditReader.ReadPayloadJsonAsync"/> found for one row: the <c>payload_json</c> text (null when there is none to show), or, when the
/// value is over <see cref="AuditReader.PayloadJsonLimitBytes"/>, its size instead (the text is then null).
/// </summary>
/// <param name="Text">The value, within the limit; null when absent, empty, not read by the rule, or too large.</param>
/// <param name="Oversized">The value's size when it was too large to load; null otherwise.</param>
public sealed record AuditPayloadRead(string? Text, OversizedValue? Oversized)
{
    /// <summary>Nothing to show.</summary>
    public static AuditPayloadRead None { get; } = new(null, null);

    /// <summary>True when there is a value or a reason it is missing.</summary>
    public bool HasValue => !string.IsNullOrEmpty(Text) || Oversized is not null;
}
