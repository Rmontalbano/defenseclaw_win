using DefenseClaw.App.Services;
using DefenseClaw.Core.EmergencyStops;
using DefenseClaw.Core.Gateway.Models;
using DefenseClaw.Core.Runtime;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// Emergency Stop on the Overview (runtime 1.0.14, CUST-536): the first row of "What needs attention" while a stop is in force - it is why agents are
/// blocked, so it goes above everything else - and the dialog that starts and releases one (<see cref="EmergencyStop"/>).
/// <para>
/// The row reads <c>/health</c>, which does not say which agents a stop covers, so the text does not either. While the gateway is not answering, the
/// saved state is read with the CLI instead (<see cref="EmergencyStopStatusService"/>): the agent hooks keep blocking then.
/// </para>
/// </summary>
public sealed partial class OverviewPanelViewModel
{
    internal const string EmergencyStopActiveTitle = "Emergency Stop is active";

    internal const string EmergencyStopInvalidTitle = "Emergency Stop is blocking every agent: its saved state is damaged";

    internal const string EmergencyStopUncheckedTitle = "Could not check for an Emergency Stop";

    /// <summary>Shows what is in force. Reads only; displayed and copyable, never run by the app.</summary>
    internal const string EmergencyStopStatusCommand = "defenseclaw emergency-stop status --verbose";

    /// <summary>The id of the row's button: the Emergency Stop dialog. Opening it changes nothing.</summary>
    internal const string OpenEmergencyStopActionId = "open-emergency-stop";

    private static readonly AttentionActions OpenEmergencyStopAction = new(new[]
    {
        new AttentionAction(OpenEmergencyStopActionId, "Open Emergency Stop", "Shows the active stops and lets you release them. Asks before it changes anything."),
    });

    /// <summary>The dialog that shows, starts and releases stops.</summary>
    public EmergencyStopViewModel EmergencyStop { get; }

    /// <summary>The Quick Actions button is drawn: the runtime has the commands.</summary>
    public bool ShowEmergencyStop => Services.Runtime.Capabilities.Has(RuntimeCapability.EmergencyStop);

    private void OnEmergencyStopChanged(object? sender, EventArgs e) => BuildAttention(_snapshot);

    /// <summary>Adds the row, first. Called once from <see cref="BuildAttention"/>, before any other row. Nothing unless a stop is in force or could not be ruled out.</summary>
    private void AppendEmergencyStopAttention(List<AttentionRow> rows, GatewaySnapshot snapshot)
    {
        if (snapshot.Health is { } health)
        {
            Services.EmergencyStops.Forget();
            if (health.EmergencyStop is { } reported)
            {
                rows.Add(EmergencyStopRow(reported, "It can cover every agent or only some.", gatewayDown: false));
            }

            return;
        }

        if (snapshot.State is not (AppGatewayState.GatewayStopped or AppGatewayState.Degraded))
        {
            return;
        }

        // Only a panel on screen starts the read; one built in the background shows what is known.
        if (_activation is { IsCancellationRequested: false })
        {
            Services.EmergencyStops.Request();
        }

        if (Services.EmergencyStops.Current is not { } reading)
        {
            return;
        }

        if (reading.Status is not { } status)
        {
            rows.Add(new AttentionRow
            {
                Title = EmergencyStopUncheckedTitle,
                Detail = $"The gateway is not answering and the saved state could not be read: {reading.Problem}. If a stop is active, agents stay blocked.",
                SeverityKey = "Medium",
                Command = EmergencyStopStatusCommand,
                Actions = OpenEmergencyStopAction,
            });
        }
        else if (status.ToHealth() is { } saved)
        {
            var scopes = status.Stops.Select(static s => s.Scope).Distinct(StringComparer.Ordinal).ToList();
            rows.Add(EmergencyStopRow(saved, scopes.Count > 0 ? $"It covers {string.Join("; ", scopes)}." : "It can cover every agent or only some.", gatewayDown: true));
        }
    }

    private static AttentionRow EmergencyStopRow(EmergencyStopHealth stop, string scope, bool gatewayDown)
    {
        if (stop.Invalid)
        {
            return new AttentionRow
            {
                Title = EmergencyStopInvalidTitle,
                Detail = "DefenseClaw cannot trust the saved stop, so it blocks every agent until that is reset." +
                         (stop.Reason.Length > 0 ? $" It reports: {stop.Reason}." : string.Empty) +
                         " To reset it: " + CommandReview.CommandLine(CommandReview.DefaultExecutable, EmergencyStopCommands.ReleaseAll(resetStore: true)),
                SeverityKey = "Critical",
                Command = EmergencyStopStatusCommand,
                Actions = OpenEmergencyStopAction,
            };
        }

        return new AttentionRow
        {
            Title = stop.ActiveCount > 1 ? $"{EmergencyStopActiveTitle} ({stop.ActiveCount} stops)" : EmergencyStopActiveTitle,
            Detail = $"Someone stopped agents on purpose. {EmergencyStopModeSentence(stop.Mode)} {scope} " +
                     (gatewayDown
                         ? "It holds while the gateway is down, and starting the gateway does not clear it."
                         : "It lasts until it is released or its time runs out; restarting the gateway does not clear it."),
            SeverityKey = "Critical",
            Command = EmergencyStopStatusCommand,
            Actions = OpenEmergencyStopAction,
        };
    }

    /// <summary>What the mode does, in plain words. Each mode includes the ones before it.</summary>
    internal static string EmergencyStopModeSentence(string mode) => mode switch
    {
        "deny" => "Tool calls and model requests are blocked (mode: deny).",
        "halt" => "Tool calls and model requests are blocked, and agent turns are ended (mode: halt).",
        "contain" => "Tool calls and model requests are blocked, and matching agent processes are frozen (mode: contain).",
        "terminate" => "Tool calls and model requests are blocked, and matching agent processes are ended (mode: terminate).",
        "" => "Agent activity is blocked.",
        _ => $"Agent activity is blocked (mode: {mode}).",
    };
}
