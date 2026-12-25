using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DefenseClaw.App.Services;
using DefenseClaw.Core.Cli;
using DefenseClaw.Core.Config;
using DefenseClaw.Core.Observability;
using DefenseClaw.Core.Time;

namespace DefenseClaw.App.ViewModels;

/// <summary>One line of the Configuration card: a setting and its value. <see cref="Alternate"/> paints the zebra stripe.</summary>
public sealed record ConfigRow
{
    public required string Label { get; init; }

    public required string Value { get; init; }

    /// <summary>Every other row of the card; set when the list is built, so a row that moves keeps the stripe of its new place.</summary>
    public bool Alternate { get; init; }

    /// <summary>Neutral; Ok for a protection that is on (human approval); Warn for a value that is not what was asked for (a hook fail mode that has drifted).</summary>
    public string ToneKey { get; init; } = "Neutral";

    /// <summary>The longer facts behind <see cref="Value"/> (a fail mode's outage behaviour), shown under a collapsed "Outage behaviour" expander and as the value's help text; empty when there are none.</summary>
    public string Detail { get; init; } = string.Empty;

    /// <summary>True when <see cref="Detail"/> has something to show.</summary>
    public bool HasDetail => Detail.Length > 0;

    public override string ToString() => $"{Label}: {Value}";
}

/// <summary>
/// The Configuration card (CUST-209): the Mac's zebra key/value list, four rows and "Show N more settings". It is built from what this
/// panel already holds (config.yaml's <see cref="ConfigDocument"/>, the gateway snapshot) plus ONE read-only <c>defenseclaw status --json</c>,
/// which is the only place the CLI says what each connector's hook fail mode <i>effectively</i> is, who decided it and where the sources
/// disagree, and what the deployment mode is. That read runs on the first visit, on Refresh and when the panel is opened after
/// <see cref="StatusRefreshInterval"/>; it is a CLI process, so it lands in the Activity panel like every command, and it never runs on a timer.
/// </summary>
public sealed partial class OverviewPanelViewModel
{
    /// <summary>Rows shown before "Show N more settings", the Mac's number.</summary>
    internal const int ConfigurationRowsShown = 4;

    /// <summary>How old <c>status --json</c> may be before opening the panel reads it again.</summary>
    internal static readonly TimeSpan StatusRefreshInterval = TimeSpan.FromMinutes(10);

    /// <summary>The argv of the one CLI read this card makes: read-only by <see cref="CommandTiers"/>, which a test holds.</summary>
    internal static readonly string[] StatusArgv = { "status", "--json" };

    private readonly List<ConfigRow> _allConfigurationRows = new();

    /// <summary>Tooltip detail per Configuration row label, filled while the rows are built.</summary>
    private readonly Dictionary<string, string> _configurationDetails = new(StringComparer.Ordinal);
    private DefenseClawStatus _status = DefenseClawStatus.Empty;
    private string? _statusProblem;
    private DateTimeOffset? _statusLoadedAt;
    private MonotonicStamp _statusStamp = MonotonicStamp.Never;
    private int _statusReading;
    private ConfigDocument? _overviewFactsSource;
    private OverviewConfigFacts _overviewFacts = OverviewConfigFacts.Empty;

    /// <summary>
    /// Where the AI Defense row points while config.yaml does not set <c>cisco_ai_defense.endpoint</c>: the runtime's own default, which the TUI prints
    /// in full on this row (<c>CiscoAIDefenseConfig.endpoint</c> of 0.8.10 and of the pinned source). Only its host is shown, like every address.
    /// </summary>
    internal const string DefaultAiDefenseHost = "us.api.inspect.aidefense.security.cisco.com";

    /// <summary>The rows on screen: the first four, or all of them once expanded.</summary>
    public ObservableCollection<ConfigRow> ConfigurationRows { get; } = new();

    [ObservableProperty]
    private bool _configurationExpanded;

    [ObservableProperty]
    private string _configurationMoreText = string.Empty;

    [ObservableProperty]
    private bool _hasConfigurationOverflow;

    /// <summary>Where the fail-mode and deployment rows came from, or why they are config.yaml's alone: <c>from status --json, 3m ago</c>.</summary>
    [ObservableProperty]
    private string _configurationSourceNote = string.Empty;

    [RelayCommand]
    private void ToggleConfiguration()
    {
        ConfigurationExpanded = !ConfigurationExpanded;
        RenderConfigurationRows();
    }

    private readonly record struct StatusReadOutcome(
        bool Cancelled,
        DefenseClawStatus? Status,
        string? Problem,
        DateTimeOffset? LoadedAt);

    private bool TryBeginStatusRead(bool force)
    {
        if (!force && !_statusStamp.HasElapsed(StatusRefreshInterval))
        {
            return false;
        }

        if (Interlocked.Exchange(ref _statusReading, 1) == 1)
        {
            return false;
        }

        _statusStamp = MonotonicStamp.Now();
        return true;
    }

    private async Task<StatusReadOutcome> ReadStatusCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            var invocation = await DiscoverCli.RunReadOnlyAsync(Services, StatusArgv, cancellationToken).ConfigureAwait(false);

            if (invocation.FailureReason is { Length: > 0 } reason)
            {
                return new StatusReadOutcome(Cancelled: false, Status: null, $"status --json did not finish: {reason}", LoadedAt: null);
            }

            if (invocation.ExitCode != 0)
            {
                return new StatusReadOutcome(Cancelled: false, Status: null, $"status --json exited {invocation.ExitCode?.ToString(CultureInfo.CurrentCulture) ?? "?"}", LoadedAt: null);
            }

            var status = DefenseClawStatusReader.Parse(DiscoverCli.TrimToJson(DiscoverCli.Stdout(invocation)));
            return new StatusReadOutcome(Cancelled: false, status, Problem: null, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException)
        {
            return new StatusReadOutcome(Cancelled: true, Status: null, Problem: null, LoadedAt: null);
        }
        catch (CliNotFoundException ex)
        {
            return new StatusReadOutcome(Cancelled: false, Status: null, $"'{ex.ExecutableName}' was not found, so the fail mode and deployment rows come from config.yaml alone", LoadedAt: null);
        }
        catch (JsonException)
        {
            return new StatusReadOutcome(Cancelled: false, Status: null, "status --json did not return JSON", LoadedAt: null);
        }
        catch (SecretInArgumentException ex)
        {
            return new StatusReadOutcome(Cancelled: false, Status: null, ex.Message, LoadedAt: null);
        }
    }

    private void ApplyStatusOutcome(StatusReadOutcome outcome)
    {
        if (outcome.Cancelled)
        {
            _statusStamp = MonotonicStamp.Never;
            return;
        }

        if (outcome.Status is { } status)
        {
            _status = status;
            _statusProblem = null;
            _statusLoadedAt = outcome.LoadedAt;
            PublishCowork();
        }
        else
        {
            _statusProblem = outcome.Problem;
        }

        RebuildAfterStatus();
    }

    /// <summary>
    /// Reads <c>defenseclaw status --json</c> when it is due (or <paramref name="force"/>d). One at a time. A failure is data, not an
    /// exception: the card says the rows are config.yaml's alone, and keeps whatever an earlier read found.
    /// </summary>
    internal async Task RefreshStatusAsync(bool force, CancellationToken cancellationToken)
    {
        if (!TryBeginStatusRead(force))
        {
            return;
        }

        StatusReadOutcome outcome;
        try
        {
            outcome = await ReadStatusCoreAsync(cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            _ = Interlocked.Exchange(ref _statusReading, 0);
        }

        ApplyStatusOutcome(outcome);
    }

    /// <summary>
    /// Takes a <c>status --json</c> read as the current one (what <see cref="RefreshStatusAsync"/> does with a run's output, and what a test
    /// hands in) and redraws everything that uses it: the connector table, the Configuration card and the Activity summary.
    /// </summary>
    internal void ApplyStatus(DefenseClawStatus status, DateTimeOffset? readAt = null)
    {
        ArgumentNullException.ThrowIfNull(status);

        _status = status;
        _statusProblem = null;
        _statusLoadedAt = readAt ?? DateTimeOffset.UtcNow;
        PublishCowork();
        RebuildAfterStatus();
    }

    private void RebuildAfterStatus()
    {
        var snapshot = _snapshot;
        BuildServices(snapshot.Health);
        BuildConnectors(snapshot, snapshot.Health);
        BuildConfiguration();
        RenderActivitySummary();

        // status --json carries the removed connectors' leftovers (1.0.4), which are attention rows.
        BuildAttention(snapshot);
    }

    /// <summary>Rebuilds the Configuration card from config.yaml, the snapshot, the last <c>status --json</c> and the scope. No I/O.</summary>
    internal void BuildConfiguration()
    {
        var scope = Services.ConnectorScope.Current;
        var rows = new List<(string Label, string Value, string Tone)>();
        _configurationDetails.Clear();

        if (scope is not null)
        {
            AddScopedRows(rows, scope);
            AddGlobalRows(rows, suffix: " (global)", scoped: true);
        }
        else
        {
            AddGlobalRows(rows, suffix: string.Empty, scoped: false);
        }

        _allConfigurationRows.Clear();
        for (var i = 0; i < rows.Count; i++)
        {
            _allConfigurationRows.Add(new ConfigRow
            {
                Label = rows[i].Label,
                Value = rows[i].Value,
                ToneKey = rows[i].Tone,
                Detail = _configurationDetails.TryGetValue(rows[i].Label, out var detail) ? detail : string.Empty,
                Alternate = i % 2 == 1,
            });
        }

        ConfigurationSourceNote = _statusProblem is { Length: > 0 } problem
            ? problem
            : _statusLoadedAt is { } at ? $"Fail mode and deployment from defenseclaw status --json, read {Relative(at)}." : "Reading defenseclaw status --json…";

        RenderConfigurationRows();
        BuildPolicyCards();
    }

    private void RenderConfigurationRows()
    {
        var overflow = Math.Max(0, _allConfigurationRows.Count - ConfigurationRowsShown);
        HasConfigurationOverflow = overflow > 0;
        if (overflow == 0)
        {
            ConfigurationExpanded = false;
        }

        ConfigurationMoreText = ConfigurationExpanded ? "Show Fewer Settings" : $"Show {overflow} More Setting{(overflow == 1 ? string.Empty : "s")}";

        var wanted = ConfigurationExpanded ? _allConfigurationRows : _allConfigurationRows.Take(ConfigurationRowsShown).ToList();
        SyncByEquality(ConfigurationRows, wanted, static row => row.Label);
        RecountSectionWarnings();
    }

    /// <summary>The connectors on this install: the gateway's roster, then config.yaml's, then the ones <c>status --json</c> adds.</summary>
    private List<string> Roster()
    {
        var names = new List<string>();
        foreach (var name in _snapshot.ActiveConnectors
                     .Concat(Services.Config.Config.Guardrail.Connectors.Keys)
                     .Concat(_status.Connectors.Select(static c => c.Name)))
        {
            if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(name);
            }
        }

        return names;
    }

    private void AddGlobalRows(List<(string Label, string Value, string Tone)> rows, string suffix, bool scoped)
    {
        var config = Services.Config.Config;
        var roster = Roster();

        if (!scoped)
        {
            rows.Add(roster.Count > 1
                ? ("Agents", $"{roster.Count.ToString(CultureInfo.CurrentCulture)} active", "Neutral")
                : ("Agent", roster.Count == 1 ? roster[0] : "none configured", "Neutral"));
        }

        rows.Add(("Policy posture" + suffix, PolicyPosture(roster), "Neutral"));
        rows.Add(("Enforcement" + suffix, EnforcementLabel(roster), "Neutral"));

        if (!scoped)
        {
            foreach (var name in roster)
            {
                var (text, tone, detail) = FailModeText(name);
                var label = roster.Count > 1 ? $"Hook fail mode ({name})" : "Hook fail mode";
                rows.Add((label, text, tone));
                _configurationDetails[label] = detail;
            }

            AddCoworkRow(rows);
            rows.Add(("Guardrail", GuardrailText(config), "Neutral"));
        }

        // v8 has no global redaction switch: each route carries a profile, so this is the TUI's aggregate ("per-route · unredacted"), from the plan.
        rows.Add(("Redaction" + suffix, RedactionSummary, "Neutral"));

        rows.Add(("Deployment mode" + suffix, _status.DeploymentMode is { Length: > 0 } deployment ? deployment : "not set", "Neutral"));

        if (_status.Environment is { Length: > 0 } environment)
        {
            rows.Add(("Environment" + suffix, environment, "Neutral"));
        }

        if (_status.Scope is { Length: > 0 } statusScope)
        {
            rows.Add(("Scope" + suffix, statusScope, "Neutral"));
        }

        // After the rows the Observability card pinned right behind Guardrail (Redaction, Deployment mode), and not among the four the card opens with.
        AddHumanApprovalRow(rows, suffix, scoped);

        rows.Add(("AI discovery" + suffix, config.AiDiscovery.Enabled
            ? $"on · mode {config.AiDiscovery.Mode ?? "—"} · scan every {config.AiDiscovery.ScanIntervalMin.ToString(CultureInfo.CurrentCulture)} min"
            : "off", "Neutral"));

        AddBackendRows(rows, suffix);

        var host = string.IsNullOrWhiteSpace(config.Gateway.Host) ? "127.0.0.1" : config.Gateway.Host.Trim();
        rows.Add(("Gateway API" + suffix, $"{host}:{Services.ApiPort.ToString(CultureInfo.InvariantCulture)}", "Neutral"));

        AddApplicationProtectionRow(rows, suffix);

        if (_status.SandboxAvailable is { } sandbox)
        {
            rows.Add(("Sandbox" + suffix, sandbox ? "available" : "not available", "Neutral"));
        }

        rows.Add(("Policy dir" + suffix, PolicyDirectoryText(), "Neutral"));
        rows.Add(("Data directory" + suffix, DataDirectorySourceText.Length > 0 ? $"{DataDirectoryText}  ({DataDirectorySourceText})" : DataDirectoryText, "Neutral"));
        rows.Add(("Config file" + suffix, Services.Config.Path, "Neutral"));
        AddConfigReloadRow(rows, suffix);
    }

    /// <summary>
    /// The config.yaml facts the TUI's Configuration box reads that the typed model does not carry (human approval, policy folder, LLM, AI Defense,
    /// notifications), parsed once per parsed config and kept until it is replaced - the same arrangement as <see cref="ObservabilityFacts"/>.
    /// </summary>
    private OverviewConfigFacts OverviewFacts()
    {
        var config = Services.Config;
        if (!ReferenceEquals(config, _overviewFactsSource))
        {
            _overviewFacts = OverviewConfigFacts.FromConfig(config);
            _overviewFactsSource = config;
        }

        return _overviewFacts;
    }

    /// <summary>
    /// The TUI's <c>Human approval</c> row: <c>ON (min HIGH)</c> in green or <c>OFF</c>. It is the guardrail's human-in-the-loop switch; with one
    /// connector that connector's own block wins (<see cref="OverviewConfigFacts.Approval"/>), and scoped to one of several the row is the global
    /// block, as the TUI's scoped box says (<c>global min HIGH</c>).
    /// </summary>
    private void AddHumanApprovalRow(List<(string Label, string Value, string Tone)> rows, string suffix, bool scoped)
    {
        var facts = OverviewFacts();
        var approval = scoped ? facts.GlobalApproval : facts.Approval;
        rows.Add(("Human approval" + suffix, approval.Text, approval.Enabled ? "Ok" : "Neutral"));
    }

    /// <summary>
    /// The TUI's three trailing rows: <c>LLM provider</c> and <c>LLM model</c> (only when config.yaml names one, as the TUI prints them) and
    /// <c>AI Defense</c>, the endpoint of the Cisco service the scanners and the guardrail call. <b>An address is shown as its host:</b> never the
    /// URL the TUI prints, since an endpoint typed from a vendor's console can carry a credential in its userinfo, path or query
    /// (<see cref="EndpointDisplay"/>). An endpoint config.yaml sets empty hides the row (the TUI's does); one it does not set is the runtime's default.
    /// </summary>
    private void AddBackendRows(List<(string Label, string Value, string Tone)> rows, string suffix)
    {
        var facts = OverviewFacts();
        if (facts.LlmProvider.Length > 0)
        {
            rows.Add(("LLM provider" + suffix, facts.LlmProvider, "Neutral"));
        }

        if (facts.LlmModel.Length > 0)
        {
            rows.Add(("LLM model" + suffix, facts.LlmModel, "Neutral"));
        }

        switch (facts.AiDefenseHost)
        {
            case null:
                rows.Add(("AI Defense" + suffix, DefaultAiDefenseHost + "  (default)", "Neutral"));
                break;
            case { Length: > 0 } host:
                rows.Add(("AI Defense" + suffix, host, "Neutral"));
                break;
        }
    }

    /// <summary>The TUI's <c>Policy dir</c>: the folder the policy commands read, as config.yaml writes it, or the runtime's default under the data directory.</summary>
    private string PolicyDirectoryText() => OverviewFacts().PolicyDirectory switch
    {
        null => Path.Combine(Services.Paths.DataDirectory, "policies") + "  (default)",
        { Length: 0 } => "—",
        var configured => configured,
    };

    private void AddScopedRows(List<(string Label, string Value, string Tone)> rows, string scope)
    {
        var connector = ConnectorRows.FirstOrDefault(r => string.Equals(r.Name, scope, StringComparison.OrdinalIgnoreCase));
        Services.Config.Config.Guardrail.Connectors.TryGetValue(scope, out var settings);
        var friendly = _status.Connector(scope)?.Friendly;

        rows.Add(("Connector", $"{(string.IsNullOrWhiteSpace(friendly) ? scope : friendly)} ({scope.ToLowerInvariant()})", "Neutral"));
        rows.Add((ConfiguredModeLabel, connector?.Mode ?? settings?.Mode ?? "?", "Neutral"));
        rows.Add(("Rule pack", RulePackLabel(scope), "Neutral"));
        rows.Add(("Guardrail", Services.Config.Config.Guardrail.Enabled ? "enabled" : "disabled", "Neutral"));

        var (failMode, tone, failDetail) = FailModeText(scope);
        rows.Add(("Hook fail mode", failMode, tone));
        _configurationDetails["Hook fail mode"] = failDetail;
        rows.Add(("Status", connector?.StateText ?? "unknown", "Neutral"));
        rows.Add(("Last activity", connector is { LastActivity.Length: > 0 } ? connector.LastActivity.Replace("last activity ", string.Empty, StringComparison.Ordinal) : "none", "Neutral"));
    }

    /// <summary>
    /// The hook fail mode of one connector as a sentence, with the tone to draw it in. With <c>status --json</c>: the mode the hook effectively
    /// obeys, who decided it, what config.yaml asked for and where the sources disagree. Without it: what config.yaml or the gateway says, labelled
    /// as that (the hook may obey something else, which only the status read can tell).
    /// </summary>
    private (string Text, string Tone, string Detail) FailModeText(string name)
    {
        if (_status.Connector(name)?.FailMode is { Effective.Length: > 0 } mode)
        {
            var parts = new List<string> { $"{mode.Effective} (effective" + (mode.Provenance is { Length: > 0 } provenance ? $", set by {provenance})" : ")") };
            if (mode.Configured is { Length: > 0 } configured && !string.Equals(configured, mode.Effective, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add($"config.yaml says {configured}");
            }

            if (mode.Drift.Count > 0)
            {
                parts.Add("drift: " + string.Join(", ", mode.Drift));
            }

            // 1.0.5 per-user (CUST-397): which saved value, or the policy tier, decides the outage mode. 1.0.10: what the hook does in each failure, from
            // the app's own fixed text (absent before 1.0.10 and for proxy connectors). Both go to the row's "Outage behaviour" expander so the value stays at 3 parts.
            var details = new List<string>(2);
            if (FailModeDecider(name) is { } decidedBy)
            {
                details.Add(decidedBy);
            }

            if (FailureOutcomes.Sentence(mode.OnFailure) is { } outcomes)
            {
                details.Add(outcomes);
            }

            return (string.Join(" · ", parts), mode.HasDrift ? "Warn" : "Neutral", string.Join("\n", details));
        }

        Services.Config.Config.Guardrail.Connectors.TryGetValue(name, out var settings);
        _connectorModes.TryGetValue(name, out var runtime);
        var decider = FailModeDecider(name);
        // On 1.0.5 a saved global value decides a connector without its own (CUST-397), so it is the configured value too.
        var value = runtime?.HookFailMode ?? settings?.HookFailMode ?? (decider is null ? null : Services.Config.Config.Guardrail.HookFailMode);
        if (value is not { Length: > 0 })
        {
            return (decider is null ? "not set" : "not saved, policy tier decides", "Neutral", decider ?? string.Empty);
        }

        var text = $"{value} ({(runtime?.HookFailMode is null ? "config.yaml" : "gateway")})";
        return (text, "Neutral", decider ?? string.Empty);
    }

    private string PolicyPosture(IReadOnlyList<string> roster)
    {
        var modes = roster.Select(ModeOf).Where(static m => m is { Length: > 0 }).Select(static m => m!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var packs = roster
            .Select(RulePackLabel)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (roster.Count == 0 || modes.Count == 0)
        {
            return "not configured";
        }

        if (roster.Count == 1)
        {
            return $"{roster[0]}: {modes[0]} ({packs[0]})";
        }

        return modes.Count > 1 || packs.Count > 1
            ? "per-connector (see the connectors table)"
            : $"all connectors: {modes[0]} ({packs[0]})";
    }

    private string EnforcementLabel(IReadOnlyList<string> roster)
    {
        if (roster.Count == 0)
        {
            return "not configured";
        }

        if (roster.Count > 1)
        {
            return $"{roster.Count.ToString(CultureInfo.CurrentCulture)} connectors (hook observability)";
        }

        var name = roster[0].ToLowerInvariant();
        var mode = ModeOf(roster[0]) ?? "observe";
        if (name == "openclaw" && HasOpenClawNativeWindows)
        {
            return $"openclaw native hooks ({mode})";
        }

        return name is "openclaw" or "zeptoclaw" ? $"{name} proxy guardrail ({mode})" : $"{name} hook observability ({mode})";
    }

    /// <summary>The mode a connector runs in: the gateway's answer, else config.yaml's, else what <c>status --json</c> says.</summary>
    private string? ModeOf(string name)
    {
        if (_connectorModes.TryGetValue(name, out var runtime) && runtime.GuardrailMode is { Length: > 0 } live)
        {
            return live;
        }

        if (Services.Config.Config.Guardrail.Connectors.TryGetValue(name, out var settings) && settings.Mode is { Length: > 0 } configured)
        {
            return configured;
        }

        return _status.Connector(name)?.Mode is { Length: > 0 } fromStatus ? fromStatus : null;
    }

    private static string GuardrailText(DefenseClawConfig config) =>
        config.Guardrail.Enabled
            ? "enabled" + (config.Guardrail.ScannerMode is { Length: > 0 } scanner ? $" · scanner {scanner}" : string.Empty)
            : "disabled";

    /// <summary>
    /// The rule pack config.yaml selects for <paramref name="connector"/>, as the runtime picks it (<see cref="RulePackSelection"/>: the connector's entry before the
    /// global one, <c>rule_pack</c> before <c>rule_pack_dir</c>), with its manifest posture in brackets when that differs from the name.
    /// </summary>
    internal string RulePackLabel(string connector) => RulePackSelection.For(Services.Config.Config.Guardrail, connector).Label();

    /// <summary>The last segment of a rule-pack directory (<c>default</c> when none is named), as the table prints it.</summary>
    internal static string RulePackName(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return "default";
        }

        var trimmed = directory.TrimEnd('\\', '/');
        var cut = trimmed.LastIndexOfAny(new[] { '\\', '/' });
        return cut >= 0 && cut < trimmed.Length - 1 ? trimmed[(cut + 1)..] : trimmed;
    }
}
