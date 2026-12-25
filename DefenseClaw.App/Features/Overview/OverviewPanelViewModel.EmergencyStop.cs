using DefenseClaw.App.Services;
using DefenseClaw.Core.Gateway.Models;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// The first row of "What needs attention" while an Emergency Stop is in force (runtime 1.0.14, CUST-538): it is why agents are blocked, so it goes above
/// everything else. Read-only: the row says what is happening and offers the command that shows the details. <c>/health</c> does not say which agents a stop
/// covers, so the text does not either. While the gateway is not answering there is no <c>/health</c> to read, and no row.
/// </summary>
public sealed partial class OverviewPanelViewModel
{
    internal const string EmergencyStopActiveTitle = "Emergency Stop is active";

    internal const string EmergencyStopInvalidTitle = "Emergency Stop is blocking every agent: its saved state is damaged";

    /// <summary>Shows what is in force. Reads only; displayed and copyable, never run by the app.</summary>
    internal const string EmergencyStopStatusCommand = "defenseclaw emergency-stop status --verbose";

    /// <summary>Adds the row, first. Called once from <see cref="BuildAttention"/>, before any other row. Nothing unless the gateway reports a stop.</summary>
    private static void AppendEmergencyStopAttention(List<AttentionRow> rows, GatewaySnapshot snapshot)
    {
        if (snapshot.Health?.EmergencyStop is not { } stop)
        {
            return;
        }

        rows.Add(stop.Invalid
            ? new AttentionRow
            {
                Title = EmergencyStopInvalidTitle,
                Detail = "The gateway cannot trust the saved stop, so it blocks every agent until that is reset." +
                         (stop.Reason.Length > 0 ? $" It reports: {stop.Reason}." : string.Empty) +
                         " To reset it: defenseclaw emergency-stop release --all --reset-store",
                SeverityKey = "Critical",
                Command = EmergencyStopStatusCommand,
            }
            : new AttentionRow
            {
                Title = stop.ActiveCount > 1 ? $"{EmergencyStopActiveTitle} ({stop.ActiveCount} stops)" : EmergencyStopActiveTitle,
                Detail = "Someone stopped agents on purpose. " + EmergencyStopModeSentence(stop.Mode) +
                         " It can cover every agent or only some. It lasts until it is released or its time runs out; restarting the gateway does not clear it.",
                SeverityKey = "Critical",
                Command = EmergencyStopStatusCommand,
            });
    }

    /// <summary>What the mode does, in plain words. Each mode includes the ones before it.</summary>
    private static string EmergencyStopModeSentence(string mode) => mode switch
    {
        "deny" => "Tool calls and model requests are blocked (mode: deny).",
        "halt" => "Tool calls and model requests are blocked, and agent turns are ended (mode: halt).",
        "contain" => "Tool calls and model requests are blocked, and matching agent processes are frozen (mode: contain).",
        "terminate" => "Tool calls and model requests are blocked, and matching agent processes are ended (mode: terminate).",
        "" => "Agent activity is blocked.",
        _ => $"Agent activity is blocked (mode: {mode}).",
    };
}
