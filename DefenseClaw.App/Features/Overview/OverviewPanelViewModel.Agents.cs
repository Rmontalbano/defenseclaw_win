using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DefenseClaw.App.Services;
using DefenseClaw.App.Services.FirstRun;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// The Discovered AI agents card (CUST-209): the top eight agents <c>defenseclaw</c> found on this machine, with the Mac's state tags
/// (<c>[NEW]</c> <c>[CHG]</c> <c>[GONE]</c>) and confidence, read from <c>ai_discovery_state.json</c>: a file read and a parse of a few
/// milliseconds, off the UI thread, on the panel's slow cadence. The full table is the AI Discovery panel's; "See all" goes there.
/// </summary>
public sealed partial class OverviewPanelViewModel
{
    public ObservableCollection<DiscoveredAgentRow> AgentRows { get; } = new();

    /// <summary><c>59 active · 2 new · scanned 50s ago · mode enhanced</c>.</summary>
    [ObservableProperty]
    private string _agentsSummary = string.Empty;

    /// <summary>Why the list is empty (off, never scanned, unreadable, nothing found), with the command that would change it; empty when there are rows.</summary>
    [ObservableProperty]
    private string _agentsNote = "Reading ai_discovery_state.json…";

    [ObservableProperty]
    private bool _hasAgents;

    /// <summary><c>+7 more</c>, or empty.</summary>
    [ObservableProperty]
    private string _agentsOverflowText = string.Empty;

    [RelayCommand]
    private void SeeAllAgents() => RequestNavigation("ai-discovery");

    private enum AgentsReadStatus
    {
        Ok,
        NotFound,
        Cancelled,
        Error,
    }

    private readonly record struct AgentsReadOutcome(
        AgentsReadStatus Status,
        DiscoveredAgents Agents,
        IReadOnlyList<string> Detected,
        AiDiscoveryHead Novelty,
        bool OpenClawFound,
        string ErrorMessage);

    private async Task<AgentsReadOutcome> ReadAgentsCoreAsync(CancellationToken cancellationToken)
    {
        var path = Services.Paths.AiDiscoveryStatePath;
        var claudeDesktop = Services.Runtime.Check(DefenseClaw.Core.Runtime.RuntimeCapability.ClaudeDesktopDiscovery).IsAvailable;
        var agentDiscoveryPath = Services.Paths.AgentDiscoveryStatePath;

        try
        {
            var now = DateTimeOffset.UtcNow;
            return await Task.Run(
                () =>
                {
                    if (!File.Exists(path))
                    {
                        return new AgentsReadOutcome(
                            AgentsReadStatus.NotFound,
                            DiscoveredAgents.None,
                            Array.Empty<string>(),
                            AiDiscoveryHead.None,
                            OpenClawFound: false,
                            string.Empty);
                    }

                    var text = DefenseClaw.Core.IO.SharedFile.ReadAllText(path);
                    OverviewAgentOptions? options = null;
                    if (claudeDesktop)
                    {
                        options = new OverviewAgentOptions(true, ReadClaudeCodeOnDesktopEngine(agentDiscoveryPath));
                    }

                    var openClawFound = OpenClawDiscovery.Found(text);
                    return new AgentsReadOutcome(
                        AgentsReadStatus.Ok,
                        OverviewAgentReader.Parse(text, now, options),
                        OverviewDetectedConnectors.Parse(text),
                        AiDiscoveryNovelty.Parse(text),
                        openClawFound,
                        string.Empty);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new AgentsReadOutcome(AgentsReadStatus.Cancelled, DiscoveredAgents.None, Array.Empty<string>(), AiDiscoveryHead.None, false, string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AgentsReadOutcome(AgentsReadStatus.Error, DiscoveredAgents.None, Array.Empty<string>(), AiDiscoveryHead.None, false, ex.Message);
        }
    }

    private void ApplyAgentsOutcome(AgentsReadOutcome outcome)
    {
        switch (outcome.Status)
        {
            case AgentsReadStatus.Cancelled:
                return;

            case AgentsReadStatus.NotFound:
                // Off in config.yaml, and not running in the gateway either (a config with no ai_discovery section is the gateway's default).
                var enabled = Services.Config.Config.AiDiscovery.Enabled || _snapshot.Health?.AiDiscovery?.IsRunning == true;
                _openClawDetected = false;
                SetDetectedConnectors(Array.Empty<string>());
                SetAgents(
                    DiscoveredAgents.None,
                    enabled
                        ? "No scan has been recorded yet. Try: defenseclaw agent discovery scan"
                        : "AI discovery is off (ai_discovery.enabled is false in config.yaml).");
                Services.UnreadCounts.ReportAiDiscovery(AiDiscoveryHead.None);
                return;

            case AgentsReadStatus.Error:
                _openClawDetected = false;
                SetDetectedConnectors(Array.Empty<string>());
                _agentsReadFailed = true;
                SetAgents(DiscoveredAgents.None, $"ai_discovery_state.json could not be read: {outcome.ErrorMessage}");
                return;

            default:
                _openClawDetected = outcome.OpenClawFound;
                SetDetectedConnectors(outcome.Detected);
                _agentsReadFailed = false;
                SetAgents(outcome.Agents, outcome.Agents.IsEmpty ? "No AI usage detected yet. Try: defenseclaw agent discovery scan" : string.Empty);

                // The text this card was just built from also says when each component was first seen: handed to the sidebar's AI Discovery badge
                // (CUST-265), which is therefore as fresh as this read and costs the file nothing.
                Services.UnreadCounts.ReportAiDiscovery(outcome.Novelty);
                return;
        }
    }

    internal async Task RefreshAgentsAsync(CancellationToken cancellationToken)
    {
        var outcome = await ReadAgentsCoreAsync(cancellationToken).ConfigureAwait(true);
        ApplyAgentsOutcome(outcome);
    }

    /// <summary>Whether <c>agent_discovery.json</c> says Claude Code was found in Claude Desktop; false when the file is missing or unreadable.</summary>
    private static bool ReadClaudeCodeOnDesktopEngine(string path)
    {
        try
        {
            return File.Exists(path) && OverviewAgentReader.ClaudeCodeOnDesktopEngine(DefenseClaw.Core.IO.SharedFile.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void SetAgents(DiscoveredAgents agents, string note)
    {
        SyncByEquality(AgentRows, agents.Rows, static row => row.Id);
        HasAgents = agents.Rows.Count > 0;
        AgentsNote = note;
        AgentsOverflowText = agents.Overflow > 0 ? $"+{agents.Overflow.ToString(CultureInfo.CurrentCulture)} more" : string.Empty;

        if (agents.IsEmpty && agents.Active == 0)
        {
            AgentsSummary = string.Empty;
            return;
        }

        var parts = new List<string> { $"{agents.Active.ToString(CultureInfo.CurrentCulture)} active" };
        if (agents.New > 0)
        {
            parts.Add($"{agents.New.ToString(CultureInfo.CurrentCulture)} new");
        }

        if (agents.Changed > 0)
        {
            parts.Add($"{agents.Changed.ToString(CultureInfo.CurrentCulture)} changed");
        }

        if (agents.Gone > 0)
        {
            parts.Add($"{agents.Gone.ToString(CultureInfo.CurrentCulture)} gone");
        }

        var health = _snapshot.Health?.AiDiscovery;
        var scanned = DateTimeOffset.TryParse(health?.DetailString("last_scan"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var lastScan)
            ? lastScan
            : agents.UpdatedAt;
        if (scanned is { } at)
        {
            parts.Add($"scanned {OverviewAgentReader.Age(at, DateTimeOffset.UtcNow)}");
        }

        var mode = health?.DetailString("mode") ?? Services.Config.Config.AiDiscovery.Mode;
        if (!string.IsNullOrWhiteSpace(mode))
        {
            parts.Add($"mode {mode}");
        }

        AgentsSummary = string.Join(" · ", parts);
    }
}
