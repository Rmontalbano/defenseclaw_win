namespace DefenseClaw.Core.Audit;

/// <summary>
/// The audit rows of an Emergency Stop (runtime 1.0.14, Preview): six lifecycle actions, and the blocks a stop made, which name <see cref="RuleId"/>.
/// <para>
/// <b>How they reach the app.</b> <c>alerts --json</c> lists them all (<c>_emergency_stop_alert_clause</c>, cli/defenseclaw/db.py@1.0.14:1540-1561), and the
/// panel merges that list. The lifecycle rows are filed as compliance activity, so the database queue's ordinary arms do not hold them; the queue gains
/// <see cref="QueueArm"/> on such a runtime, so a new stop does not wait for a CLI run. A release is INFO, which the queue never holds: it comes with the
/// runtime's list only.
/// </para>
/// </summary>
public static class EmergencyStopAlert
{
    /// <summary>The rule every block made by a stop names (<c>RuleID</c>, internal/emergencystop/directive.go@1.0.14).</summary>
    public const string RuleId = "EMERGENCY-STOP";

    private static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["emergency-stop-engage"] = "Emergency Stop started",
        ["emergency-stop-release"] = "Emergency Stop released",
        ["emergency-stop-expire"] = "Emergency Stop ended: its time ran out",
        ["emergency-stop-refuse"] = "Emergency Stop change refused",
        ["emergency-stop-invalid"] = "Emergency Stop saved state is damaged",
        ["emergency-stop-enforced"] = "Emergency Stop enforced",
    };

    /// <summary>
    /// The queue's extra arm, searched by <c>idx_audit_action</c> (these rows are few). The bucket test keeps out what the ordinary arms already hold; its
    /// unary plus keeps the planner off the bucket index.
    /// </summary>
    internal static string QueueArm { get; } =
        "e.action IN (" + string.Join(", ", Labels.Keys.Select(static a => $"'{a}'")) + ") AND +e.bucket IS NOT NULL AND +e.bucket <> 'security.finding'";

    /// <summary>What a lifecycle action means, in plain words; null for any other action.</summary>
    public static string? Label(string? action) => Labels.TryGetValue(action?.Trim() ?? string.Empty, out var label) ? label : null;
}
