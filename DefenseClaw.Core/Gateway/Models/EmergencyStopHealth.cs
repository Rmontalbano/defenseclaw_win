using System.Text.Json;
using DefenseClaw.Core.Text;

namespace DefenseClaw.Core.Gateway.Models;

/// <summary>
/// An Emergency Stop that is blocking agents, as <c>/health</c>'s <c>emergency_stop.details</c> reports it (runtime 1.0.14, Preview;
/// <c>updateHealthLocked</c>, internal/gateway/emergency_stop.go:353-378@1.0.14):
/// <list type="bullet">
///   <item><c>active</c>, <c>active_count</c> and <c>mode</c> (the strictest of the active stops) while one is active;</item>
///   <item><c>invalid</c> and <c>invalid_reason</c> when the stop's saved state is damaged. The gateway then blocks every agent until it is reset.</item>
/// </list>
/// <c>/health</c> does not say which agents a stop covers, so nothing here does either. Read from <see cref="GatewayHealth.AdditionalData"/>, never bound to
/// a typed member, so a block of the wrong shape can never fail the whole <c>/health</c> parse. The block is absent before 1.0.14, so there is no capability
/// gate: a null answer is "nothing reported".
/// </summary>
/// <param name="Invalid">The saved state is damaged, and every agent is blocked because of it.</param>
/// <param name="Reason">Why the saved state is refused, in the gateway's words, cut for display; empty when it gave none.</param>
/// <param name="Mode"><c>deny</c>, <c>halt</c>, <c>contain</c>, <c>terminate</c>, or a word this app does not know; empty when not reported.</param>
/// <param name="ActiveCount">How many stops are active; 0 when not reported.</param>
public sealed record EmergencyStopHealth(bool Invalid, string Reason, string Mode, int ActiveCount)
{
    /// <summary>The longest text kept of each.</summary>
    public const int MaxChars = 400;

    /// <summary>The stop that is in force; null when none is, or when the gateway does not report one.</summary>
    public static EmergencyStopHealth? From(IReadOnlyDictionary<string, JsonElement>? additionalData)
    {
        if (additionalData is null || !additionalData.TryGetValue("emergency_stop", out var block) || block.ValueKind != JsonValueKind.Object ||
            !block.TryGetProperty("details", out var details) || details.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (IsTrue(details, "invalid"))
        {
            return new EmergencyStopHealth(true, Text(details, "invalid_reason"), string.Empty, 0);
        }

        return IsTrue(details, "active")
            ? new EmergencyStopHealth(false, string.Empty, Text(details, "mode"), Count(details, "active_count"))
            : null;
    }

    private static bool IsTrue(JsonElement details, string key) =>
        details.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;

    private static int Count(JsonElement details, string key) =>
        details.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count > 0 ? count : 0;

    private static string Text(JsonElement details, string key)
    {
        if (!details.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return string.Empty;
        }

        var visible = DisplayNames.Visible((value.GetString() ?? string.Empty).Trim());
        return visible.Length <= MaxChars ? visible : visible[..MaxChars];
    }
}
