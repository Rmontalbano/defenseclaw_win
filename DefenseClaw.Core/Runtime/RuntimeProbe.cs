using System.Globalization;
using System.Text.Json;

namespace DefenseClaw.Core.Runtime;

/// <summary>
/// The text the read-only probes returned. A null screen is a probe that was not run or did not answer; it is never treated as an
/// empty command list.
/// </summary>
/// <param name="VersionJson">Stdout of <c>defenseclaw --version-json</c>.</param>
/// <param name="RootHelp"><c>defenseclaw --help</c>.</param>
/// <param name="SetupHelp"><c>defenseclaw setup --help</c>.</param>
/// <param name="GuardrailHelp"><c>defenseclaw guardrail --help</c>.</param>
/// <param name="ConfigHelp"><c>defenseclaw config --help</c>.</param>
/// <param name="SandboxHelp"><c>defenseclaw sandbox --help</c>, probed only when the root lists <c>sandbox</c>.</param>
/// <param name="AcpHelp"><c>defenseclaw acp --help</c>, probed only when the root lists <c>acp</c>.</param>
/// <param name="RedactionHelp"><c>defenseclaw setup redaction --help</c>, probed only when <c>setup</c> lists <c>redaction</c>.</param>
/// <param name="DiscoveryHelp"><c>defenseclaw agent discovery --help</c> (0.8.10 has the screen too; what it lists decides whether <c>runtime</c> exists).</param>
/// <param name="DiscoveryRuntimeHelp"><c>defenseclaw agent discovery runtime --help</c>, probed only when <c>agent discovery --help</c> lists <c>runtime</c>.</param>
public sealed record RuntimeProbeScreens(
    string? VersionJson,
    string? RootHelp,
    string? SetupHelp,
    string? GuardrailHelp,
    string? ConfigHelp,
    string? SandboxHelp,
    string? AcpHelp,
    string? RedactionHelp,
    string? DiscoveryHelp = null,
    string? DiscoveryRuntimeHelp = null);

/// <summary>
/// Turns probe text into an identity and capability flags. Pure: no process, no clock, no file.
/// <para>
/// <b>What a marker is.</b> A capability is present when the relevant <c>--help</c> screen lists specific subcommands in its
/// <c>Commands:</c> block — the same test the Mac app applies to the setup and discovery-runtime screens. The markers were
/// chosen from the 309 help screens captured from source commit 95159fd and checked against the installed 0.8.10: each is
/// absent on 0.8.10 and present at the pin. Where 0.8.10 has a command of the same name with different contents (its
/// <c>sandbox</c> group is the old Linux-only standalone mode, with only <c>init</c> and <c>setup</c>), the marker is a
/// subcommand only the newer one has.
/// </para>
/// <para>
/// The command list parser accepts lowercase names only and ignores wrapped description lines, and only the column-0
/// <c>Commands:</c> heading counts, so the indented "Commands:" inside 0.8.10's sandbox description is not mistaken for it.
/// </para>
/// </summary>
public static class RuntimeProbe
{
    internal static readonly string[] PolicyModelMarkers = ["protection"];
    internal static readonly string[] AcpMarkers = ["setup", "adopt"];
    internal static readonly string[] RedactionSetupMarkers = ["redaction"];
    internal static readonly string[] RedactionMarkers = ["apply", "bucket", "defaults", "destination", "profile", "remove-all", "route", "status"];
    internal static readonly string[] SandboxMarkers = ["pack", "approvals", "doctor"];
    internal static readonly string[] ConfigMarkers = ["get"];
    internal static readonly string[] RegistryMarkers = ["amp", "devin", "kiro"];

    /// <summary>What <c>agent discovery --help</c> lists when the runtime planes exist (0.8.10's lists disable, enable, scan, setup and status).</summary>
    internal static readonly string[] AiRuntimeGroupMarkers = ["runtime"];

    /// <summary>What <c>agent discovery runtime --help</c> lists: the four reads and the poll the Runtime panel is built on.</summary>
    internal static readonly string[] AiRuntimeMarkers = ["status", "scan", "findings", "permissions"];

    /// <summary>The version at which the runtime reports configuration schema 8 (the pin self-reports 1.0.0).</summary>
    internal static readonly Version Schema8Version = new(1, 0, 0);

    /// <summary>The release that removed the OpenHands and OmniGent connectors and made a per-user hook's outage mode follow the policy tier.</summary>
    internal static readonly Version Release104 = new(1, 0, 4);

    /// <summary>
    /// The release in which a saved per-user <c>hook_fail_mode</c> wins over the policy tier again (<c>hook_outage_fail_mode.go</c>) and observe mode started
    /// blocking a proven change to DefenseClaw's own active state (internal/gateway/agent_hook.go, <c>provenActiveStateMutation</c>).
    /// </summary>
    internal static readonly Version Release105 = new(1, 0, 5);

    /// <summary>The 1.0.6 release: among other things, the protected-file watch (internal/protectedfiles, absent at 1.0.5).</summary>
    internal static readonly Version Release106 = new(1, 0, 6);

    /// <summary>The 1.0.7 release: the decision model for chosen hook connectors, the audit size-cap warning and the native per-user launcher.</summary>
    internal static readonly Version Release107 = new(1, 0, 7);

    /// <summary>The 1.0.8 release: Claude Cowork protection, Claude Desktop in AI Discovery and <c>guardrail.judge.extra_body</c>.</summary>
    internal static readonly Version Release108 = new(1, 0, 8);

    /// <summary>The 1.0.9 release: <c>connector recover-config</c>, the stale Cowork plugin reason and the shell-write alert floor for protected files. Public so the app's installer checks compare with the same number.</summary>
    public static readonly Version Release109 = new(1, 0, 9);

    /// <summary>The 1.0.10 release: the guardrail cascade, model routing and tokenomics, and OpenClaw on native Windows.</summary>
    public static readonly Version Release1010 = new(1, 0, 10);

    /// <summary>The 1.0.11 release: inventory records after each AI Discovery scan, the effects lane of the cascade on by default, and routing on native Windows with a classifier that runs in the gateway.</summary>
    public static readonly Version Release1011 = new(1, 0, 11);

    /// <summary>The 1.0.12 release: config_version 10 for the sandbox keys, OpenCode install advice pinned to 2.2, and the fleet registration and verdict cache keys made restart-only.</summary>
    public static readonly Version Release1012 = new(1, 0, 12);

    /// <summary>The 1.0.13 release: Plane D runtime visibility, priority guardrail profile selection, and the 1.0.13 config keys.</summary>
    public static readonly Version Release1013 = new(1, 0, 13);

    /// <summary>The 1.0.14 release: Emergency Stop (Preview) and its config keys.</summary>
    public static readonly Version Release1014 = new(1, 0, 14);

    /// <summary>The version that added <c>guardrail use-pack --repin --yes</c> (cmd_guardrail.py at tag 1.0.4; absent at 1.0.3).</summary>
    internal static readonly Version RepinVersion = new(1, 0, 4);


    /// <summary>
    /// The subcommand names a Click help screen lists under its column-0 <c>Commands:</c> heading. Empty when there is no such
    /// heading (a leaf command, or text that is not help at all).
    /// </summary>
    public static IReadOnlySet<string> ParseCommands(string? help)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(help))
        {
            return names;
        }

        var inBlock = false;
        foreach (var raw in help.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!inBlock)
            {
                inBlock = line.TrimEnd() == "Commands:";
                continue;
            }

            if (line.Trim().Length == 0)
            {
                continue;
            }

            if (!char.IsWhiteSpace(line[0]))
            {
                break;
            }

            // The name column sits at two spaces (three at most); a wrapped description is indented further.
            var indent = line.Length - line.TrimStart().Length;
            if (indent > 3)
            {
                continue;
            }

            var token = line.TrimStart().Split([' ', '\t'], 2)[0];
            if (IsCommandName(token))
            {
                _ = names.Add(token);
            }
        }

        return names;
    }

    /// <summary>
    /// Which screens the first round's answers call for: a group is asked about only when its parent lists it. One rule for the round that asks and
    /// for <see cref="IsCompleteRound"/>.
    /// </summary>
    internal static (bool Acp, bool Sandbox, bool Redaction, bool DiscoveryRuntime) SecondRound(string? rootHelp, string? setupHelp, string? discoveryHelp)
    {
        var root = ParseCommands(rootHelp);
        return (
            root.Contains("acp"),
            root.Contains("sandbox"),
            ParseCommands(setupHelp).Contains("redaction"),
            ParseCommands(discoveryHelp).Contains("runtime"));
    }

    /// <summary>
    /// True when every probe the round called for answered, and none is there that it did not call for: the only kind of round that may be kept for
    /// a later launch. The root and setup screens must also list commands, because everything else is judged from them.
    /// </summary>
    public static bool IsCompleteRound(RuntimeProbeScreens screens)
    {
        ArgumentNullException.ThrowIfNull(screens);

        static bool Answered(string? text) => !string.IsNullOrWhiteSpace(text);
        static bool AsCalledFor(bool called, string? text) => called ? Answered(text) : text is null;

        if (!Answered(screens.VersionJson) ||
            !Answered(screens.GuardrailHelp) ||
            !Answered(screens.ConfigHelp) ||
            !Answered(screens.DiscoveryHelp) ||
            ParseCommands(screens.RootHelp).Count == 0 ||
            ParseCommands(screens.SetupHelp).Count == 0)
        {
            return false;
        }

        var second = SecondRound(screens.RootHelp, screens.SetupHelp, screens.DiscoveryHelp);
        return AsCalledFor(second.Acp, screens.AcpHelp) &&
            AsCalledFor(second.Sandbox, screens.SandboxHelp) &&
            AsCalledFor(second.Redaction, screens.RedactionHelp) &&
            AsCalledFor(second.DiscoveryRuntime, screens.DiscoveryRuntimeHelp);
    }

    private static bool IsCommandName(string token)
    {
        if (token.Length == 0 || token[0] is < 'a' or > 'z')
        {
            return false;
        }

        foreach (var c in token)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Parses <c>--version-json</c> output: the first line that is a JSON object with a non-blank string <c>version</c>.
    /// Stdout and stderr arrive combined, so other lines are skipped. Null for anything else.
    /// </summary>
    public static RuntimeIdentity? ParseVersionJson(string? text, string source)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith('{'))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("version", out var version) ||
                    version.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(version.GetString()))
                {
                    continue;
                }

                var name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString())
                    ? n.GetString()!.Trim()
                    : "defenseclaw-cli";
                int? schema = root.TryGetProperty("schema_version", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var parsedSchema)
                    ? parsedSchema
                    : null;

                return new RuntimeIdentity(name, version.GetString()!.Trim(), schema, source);
            }
            catch (JsonException)
            {
            }
        }

        return null;
    }

    /// <summary>The leading <c>major.minor[.patch]</c> of a version string (a leading <c>v</c> and any suffix are ignored).</summary>
    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var span = text.AsSpan().Trim();
        if (span.Length > 0 && (span[0] is 'v' or 'V'))
        {
            span = span[1..];
        }

        var end = 0;
        while (end < span.Length && (char.IsAsciiDigit(span[end]) || span[end] == '.'))
        {
            end++;
        }

        var parts = span[..end].ToString().Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts.Length > 4)
        {
            return false;
        }

        var numbers = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
            {
                return false;
            }
        }

        version = numbers.Length switch
        {
            2 => new Version(numbers[0], numbers[1]),
            3 => new Version(numbers[0], numbers[1], numbers[2]),
            _ => new Version(numbers[0], numbers[1], numbers[2], numbers[3]),
        };
        return true;
    }

    /// <summary>
    /// Decides what the screens say. Unknown (and so every capability absent) when the version document did not parse, or when
    /// neither the root nor the setup screen could be read — a runtime that cannot list its own commands cannot be judged.
    /// </summary>
    public static RuntimeSnapshot Evaluate(RuntimeProbeScreens screens, string source, string? fingerprint, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(screens);

        var identity = ParseVersionJson(screens.VersionJson, source);
        if (identity is null)
        {
            return RuntimeSnapshot.Failed(
                "The runtime did not report a version (defenseclaw --version-json gave no usable answer).", fingerprint, at);
        }

        if (screens.RootHelp is null && screens.SetupHelp is null)
        {
            return RuntimeSnapshot.Failed(
                $"The runtime reports {identity.Display} but its command list could not be read.", fingerprint, at);
        }

        var root = ParseCommands(screens.RootHelp);
        var setup = ParseCommands(screens.SetupHelp);
        var guardrail = ParseCommands(screens.GuardrailHelp);
        var config = ParseCommands(screens.ConfigHelp);
        var sandbox = ParseCommands(screens.SandboxHelp);
        var acp = ParseCommands(screens.AcpHelp);
        var redaction = ParseCommands(screens.RedactionHelp);
        var discovery = ParseCommands(screens.DiscoveryHelp);
        var discoveryRuntime = ParseCommands(screens.DiscoveryRuntimeHelp);

        var present = new List<RuntimeCapability>();
        var notes = new List<string>();

        if (HasAll(guardrail, PolicyModelMarkers))
        {
            present.Add(RuntimeCapability.PolicyModel);
        }

        if (HasAll(acp, AcpMarkers))
        {
            present.Add(RuntimeCapability.AcpGuard);
        }

        if (HasAll(setup, RedactionSetupMarkers) && HasAll(redaction, RedactionMarkers))
        {
            present.Add(RuntimeCapability.RedactionAdvanced);
        }

        if (HasAll(sandbox, SandboxMarkers))
        {
            present.Add(RuntimeCapability.Sandbox);

            // The screen says where sandboxes run. A runtime that names Linux and macOS and not Windows is telling us the
            // commands exist but the machine cannot use them; the panel decides what to do with that, About just says it.
            if (screens.SandboxHelp is { } text &&
                !text.Contains("windows", StringComparison.OrdinalIgnoreCase) &&
                text.Contains("Linux", StringComparison.Ordinal))
            {
                notes.Add("Sandboxes run on Linux and macOS only and may not work on this machine.");
            }
        }

        if (HasAll(config, ConfigMarkers) && identity.ParsedVersion is { } parsed && parsed >= Schema8Version)
        {
            present.Add(RuntimeCapability.CanonicalSchema8);
        }

        // The correlation ledger and agent directory are gateway routes with no CLI surface to probe, so the version decides, as for the schema 8 config,
        // provided the runtime could also list its own commands (a runtime that cannot has not shown it is one). No process is run for it; the Agents
        // panel's own first read still turns a 404 into "not supported".
        if (identity.ParsedVersion is { } gateway && gateway >= Schema8Version && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.CorrelationApi);

            // The IDE plugin inventory route and the agent directory arrived together (1.0.0), and likewise have no CLI screen of their own to probe.
            present.Add(RuntimeCapability.IdeInventory);
            // The same judgement for the effective-policy route (CUST-375): present since 1.0.0 (api.go registers it), no CLI screen to probe.
            present.Add(RuntimeCapability.EffectivePolicy);
            // `alerts --json` has been there since 1.0.0 (cmd_alerts.py), and like the ledger it has no help screen worth probing for one flag.
            present.Add(RuntimeCapability.RuntimeAlerts);
            // The gateway has reloaded config.yaml in place since 1.0.0 (config_writer.py RESTART_KEYS: "Everything else is hot"); nothing to probe (CUST-377).
            present.Add(RuntimeCapability.GatewayConfigReload);
        }

        // 1.0.4 behaviour with no command to probe (a connector that is gone, a rule that moved): the version decides, on the same terms as the ledger above.
        if (identity.ParsedVersion is { } release && release >= Release104 && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.ConnectorsRetired);
            present.Add(RuntimeCapability.PerUserHookRules);
            present.Add(RuntimeCapability.Config104Keys);
        }

        if (identity.ParsedVersion is { } repin && repin >= RepinVersion && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.GuardrailRepin);
        }

        // 1.0.5's fail-mode precedence is a resolver rule with no command to probe: the version decides, on the same terms as 1.0.4's rules above.
        if (identity.ParsedVersion is { } saved && saved >= Release105 && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.SavedFailModeWins);
        }

        // 1.0.5 behaviour with no command to probe (observe now blocks a proven change to DefenseClaw's own state): the version decides, as above.
        if (identity.ParsedVersion is { } selfProtect && selfProtect >= Release105 && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.ObserveBlocksSelfChange);
        }

        // 1.0.5 ACP guard health and the linked Codex home refusal: no screen worth probing, so the version decides, on the same terms as 1.0.4 above.
        if (identity.ParsedVersion is { } acp105 && acp105 >= Release105 && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.AcpGuardHealth);
            present.Add(RuntimeCapability.CodexHomeLinkRefusal);
        }

        // The 1.0.5 install-lock rule is hook behaviour with no command of its own to probe: the version decides, on the same terms as above.
        if (identity.ParsedVersion is { } staleLock && staleLock >= Release105 && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.StaleInstallLockIgnored);
        }

        // The protected-file watch is gateway behaviour with no command of its own to probe: the version decides, on the same terms as above.
        if (identity.ParsedVersion is { } protectedFiles && protectedFiles >= Release106 && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.ProtectedFileWatch);
        }

        // Which OpenCode is guarded changed with the release too (gateway and setup behaviour, no command to probe): the version decides, as above.
        if (identity.ParsedVersion is { } openCodeV2 && openCodeV2 >= Release106 && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.OpenCodeV2Only);
        }

        // What 1.0.7 changed is gateway, hook and config behaviour with no command of its own to probe: the version decides, on the same terms as above.
        if (identity.ParsedVersion is { } release107 && release107 >= Release107 && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.DecisionModelCascade);
            present.Add(RuntimeCapability.AuditStoreCapWarning);
            present.Add(RuntimeCapability.AgentNotInstalledSkip);
            present.Add(RuntimeCapability.HookFailureBlockRows);
            present.Add(RuntimeCapability.JudgeEscalation);
            present.Add(RuntimeCapability.PerUserCliLauncher);
            present.Add(RuntimeCapability.SecretRefGatewayTokenSkipped);
            present.Add(RuntimeCapability.RuntimeMonitoringDegradedReasons);
        }

        // What 1.0.8 changed is gateway, hook and config behaviour with no command of its own to probe: the version decides, on the same terms as above.
        if (identity.ParsedVersion is { } release108 && release108 >= Release108 && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.CoworkProtection);
            present.Add(RuntimeCapability.ClaudeDesktopDiscovery);
            present.Add(RuntimeCapability.JudgeExtraBody);
            present.Add(RuntimeCapability.OpenShellMiddlewareRetired);
            present.Add(RuntimeCapability.PowerShellBridgeFailClosed);
            present.Add(RuntimeCapability.OtlpReplay);
            present.Add(RuntimeCapability.JudgeFallbackOnHookRows);
            present.Add(RuntimeCapability.OpenAiCompatibleProviders);
        }

        // What 1.0.9 changed is gateway, hook and installer behaviour with no command the probe reads: the version decides, on the same terms as above.
        if (identity.ParsedVersion is { } release109 && release109 >= Release109 && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.ConnectorRecoverConfig);
            present.Add(RuntimeCapability.CoworkPluginStale);
            present.Add(RuntimeCapability.CoworkPluginRunsAfterRemoval);
            present.Add(RuntimeCapability.ShellProtectedFileFloor);
            present.Add(RuntimeCapability.JudgeLocalParallelDefault);
            present.Add(RuntimeCapability.HostSensorDropLatch);
        }

        // What 1.0.10 changed is gateway, setup and config behaviour that no help screen the probe reads shows: the version decides, on the same terms as above.
        if (identity.ParsedVersion is { } release1010 && release1010 >= Release1010 && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.SetupKeepsRoster);
            present.Add(RuntimeCapability.OpenClawNativeWindows);
            present.Add(RuntimeCapability.OpenClawTokenSeparate);
            present.Add(RuntimeCapability.AgentSelfUpdateKeepsGateway);
            present.Add(RuntimeCapability.RoutingCli);
            present.Add(RuntimeCapability.RoutingHotReload);
            present.Add(RuntimeCapability.Tokenomics);
            present.Add(RuntimeCapability.DecisionModelProtocol);
            present.Add(RuntimeCapability.GuardrailCascade);
        }

        // What 1.0.11 changed is gateway, config and audit behaviour that no help screen the probe reads shows: the version decides, on the same terms as above.
        if (identity.ParsedVersion is { } release1011 && release1011 >= Release1011 && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.CascadeEffectsLaneOn);
            present.Add(RuntimeCapability.RoutingInGatewayClassifier);
            present.Add(RuntimeCapability.DiscoveryInventoryRecords);
            present.Add(RuntimeCapability.Config1011Keys);
        }

        // 1.0.12 changes config reload rules that no help screen shows: the version decides, on the same terms as above.
        if (identity.ParsedVersion is { } release1012 && release1012 >= Release1012 && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.FleetRegistrationRestart);
        }

        // 1.0.13 adds Plane D runtime visibility, priority profile selection and new config keys: the version decides, on the same terms as above.
        if (identity.ParsedVersion is { } release1013 && release1013 >= Release1013 && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.RuntimeVisibilityPlaneD);
            present.Add(RuntimeCapability.PriorityProfileSelection);
            present.Add(RuntimeCapability.Config1013Keys);
        }

        // 1.0.14 adds Emergency Stop and its config keys: the version decides, on the same terms as above.
        if (identity.ParsedVersion is { } release1014 && release1014 >= Release1014 && (root.Count > 0 || setup.Count > 0))
        {
            present.Add(RuntimeCapability.Config1014Keys);
            present.Add(RuntimeCapability.EmergencyStop);
        }

        if (HasAll(setup, RegistryMarkers))
        {
            present.Add(RuntimeCapability.TuiRegistry);
        }

        // The runtime planes need both screens: the group has to list 'runtime' and the group's own screen has to list the commands the panel
        // is built on. A runtime whose discovery screen was never read has not shown it has them (fail closed), whatever its runtime screen said.
        if (HasAll(discovery, AiRuntimeGroupMarkers) && HasAll(discoveryRuntime, AiRuntimeMarkers))
        {
            present.Add(RuntimeCapability.AiRuntime);
        }

        // A screen the probe wanted but did not get is worth a line: the capability it would have shown is absent for want of evidence.
        AddMissing(notes, screens.GuardrailHelp, "guardrail --help");
        AddMissing(notes, screens.ConfigHelp, "config --help");
        if (root.Contains("acp"))
        {
            AddMissing(notes, screens.AcpHelp, "acp --help");
        }

        if (root.Contains("sandbox"))
        {
            AddMissing(notes, screens.SandboxHelp, "sandbox --help");
        }

        if (setup.Contains("redaction"))
        {
            AddMissing(notes, screens.RedactionHelp, "setup redaction --help");
        }

        if (root.Contains("agent"))
        {
            AddMissing(notes, screens.DiscoveryHelp, "agent discovery --help");
        }

        if (discovery.Contains("runtime"))
        {
            AddMissing(notes, screens.DiscoveryRuntimeHelp, "agent discovery runtime --help");
        }

        // The per-subcommand list is only meaningful when the group exists: a runtime screen read without the group listing it proves nothing.
        var aiRuntimeCommands = discovery.Contains("runtime") ? discoveryRuntime : new HashSet<string>(StringComparer.Ordinal);
        return new RuntimeSnapshot(identity, new RuntimeCapabilities(true, present, setup, notes, aiRuntimeCommands), null, fingerprint, at);
    }

    private static bool HasAll(IReadOnlySet<string> commands, string[] required) =>
        commands.Count > 0 && required.All(commands.Contains);

    private static void AddMissing(List<string> notes, string? screen, string label)
    {
        if (screen is null)
        {
            notes.Add($"'{label}' could not be read. What depends on it is unavailable.");
        }
    }
}
