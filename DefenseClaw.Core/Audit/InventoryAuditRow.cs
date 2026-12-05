namespace DefenseClaw.Core.Audit;

/// <summary>
/// The inventory records the gateway writes into the audit trail after each AI Discovery scan (runtime 1.0.11, <c>internal/gateway/inventory_events.go</c>):
/// one summary row (<c>ai.discovery.completed</c>) and one row per component (<c>ai_component.observed</c>) for each collection, with the
/// collection's action. A partial or over-limit snapshot is written under <see cref="DiagnosticAction"/> instead, with the summary at MEDIUM; such rows stay on
/// this machine and are most of the table on a busy machine. None of these rows is a scan, a finding or a decision: they are never actionable, never unread,
/// never an alert, and the diagnostics are hidden by default. Older runtimes write none of them, so their absence is the gate.
/// </summary>
public static class InventoryAuditRow
{
    /// <summary>The action of a partial, overflowed or otherwise non-authoritative inventory snapshot, kept in local audit only.</summary>
    public const string DiagnosticAction = "local_inventory_diagnostic";

    /// <summary>
    /// Whether the inventory diagnostics are shown when a panel opens. The one place the default lives (manager's ruling, 2026-12-04): flip it to show them.
    /// </summary>
    public const bool ShowDiagnosticsByDefault = false;

    /// <summary>The label of the control that shows or hides <see cref="DiagnosticAction"/> rows.</summary>
    public const string DiagnosticsToggleLabel = "Inventory diagnostics";

    /// <summary>The type the Audit panel's TYPE column and <c>type:</c> search give an inventory row.</summary>
    public const string TypeName = "inventory";

    /// <summary>Each inventory action and its plain label: the operator actions, the Secure Client managed actions, and the local diagnostic.</summary>
    private static readonly (string Action, string Label)[] Labels =
    {
        ("connector_inventory", "Connector inventory"),
        ("mcp_inventory", "MCP server inventory"),
        ("skill_inventory", "Skill inventory"),
        ("plugin_inventory", "Plugin inventory"),
        ("agent_inventory", "Agent inventory"),
        ("managed_connector_inventory", "Connector inventory"),
        ("managed_mcp_inventory", "MCP server inventory"),
        ("managed_skill_inventory", "Skill inventory"),
        ("managed_plugin_inventory", "Plugin inventory"),
        ("managed_agent_inventory", "Agent inventory"),
        (DiagnosticAction, "Inventory diagnostic"),
    };

    /// <summary>Every inventory action, as stored.</summary>
    public static IReadOnlyList<string> Actions { get; } = Labels.Select(static l => l.Action).ToArray();

    /// <summary>The inspector label of an inventory row.</summary>
    public const string NoteLabel = "Inventory record";

    /// <summary>What a diagnostic row is, in one line.</summary>
    public const string DiagnosticNote = "Incomplete inventory snapshot. Kept in local audit only.";

    /// <summary>What a complete inventory row is, in one line.</summary>
    public const string RecordNote = "Inventory snapshot after a discovery scan. Not a scan or a finding.";

    /// <summary>True for any inventory action (compared without case, trimmed).</summary>
    public static bool IsInventory(string? action) => LabelOf(action) is not null;

    /// <summary>True for <see cref="DiagnosticAction"/>.</summary>
    public static bool IsDiagnostic(string? action) =>
        action is not null && string.Equals(action.Trim(), DiagnosticAction, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when an action filter or search value names the diagnostics: a part of <see cref="DiagnosticAction"/> (ignoring case) that no other inventory action
    /// has, so <c>local_inventory_diagnostic</c> or <c>diagnostic</c> do and <c>inventory</c> does not. Such a filter shows them even while they are hidden.
    /// </summary>
    public static bool NamesDiagnostic(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        return DiagnosticAction.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
            && !Labels.Any(l => !IsDiagnostic(l.Action) && l.Action.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The plain label of an inventory action; null for any other action.</summary>
    public static string? LabelOf(string? action)
    {
        if (string.IsNullOrWhiteSpace(action))
        {
            return null;
        }

        var trimmed = action.Trim();
        foreach (var (name, label) in Labels)
        {
            if (string.Equals(name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return label;
            }
        }

        return null;
    }

    /// <summary>The labelled values the Audit inspector and the Logs detail add for an inventory row; empty for any other row.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Notes(string? action)
    {
        if (LabelOf(action) is not { } label)
        {
            return Array.Empty<KeyValuePair<string, string>>();
        }

        return new[]
        {
            new KeyValuePair<string, string>(NoteLabel, label),
            new KeyValuePair<string, string>("Meaning", IsDiagnostic(action) ? DiagnosticNote : RecordNote),
        };
    }

    /// <summary>
    /// A fixed SQL predicate over <paramref name="actionColumn"/> (a column name the caller owns) that keeps every row but the inventory rows
    /// (<paramref name="allInventory"/>) or but the diagnostics. Built from constants only; a NULL action is kept.
    /// </summary>
    internal static string SqlExclusion(string actionColumn, bool allInventory)
    {
        var names = allInventory ? Actions : new[] { DiagnosticAction };
        return $"({actionColumn} IS NULL OR {actionColumn} NOT IN ({string.Join(", ", names.Select(static n => "'" + n + "'"))}))";
    }
}
