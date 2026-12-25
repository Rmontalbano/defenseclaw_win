using DefenseClaw.App.Services.Appearance;
using DefenseClaw.App.Services.Wizards;
using DefenseClaw.Core.Runtime;

namespace DefenseClaw.App.Services;

/// <summary>
/// Builds the command palette's list: a "Go to" entry for every panel, the app actions, and the
/// gateway controls. A fixed vocabulary — the palette never runs free-form text, so there is
/// nothing in it that can reach the CLI except through the same reviewed paths the tray uses.
/// </summary>
internal static partial class ShellCommandRegistry
{
    public const string PanelCategory = "Panel";

    public const string AppCategory = "App";

    public const string GatewayCategory = "Gateway";

    /// <summary>The chip on the palette rows the Mac lists in its Actions menu (health check, scan, diagnose, copy / export output).</summary>
    public const string MonitorCategory = "Monitor";

    /// <summary>The id of "Re-run last command" (CUST-264): the newest command in Activity, reviewed again and run.</summary>
    public const string RerunLastId = "app.rerun-last";

    /// <summary>The id of "Cancel running command" (CUST-264): the newest command still running in Activity, stopped.</summary>
    public const string CancelRunningId = "app.cancel-running";

    /// <summary>
    /// The "Go to" entry for every panel, in sidebar order, so the first screen of an empty search
    /// matches the sidebar and each row shows the Ctrl+N chord that jumps there (Settings, last, shows Ctrl+,). Split out of
    /// <see cref="Build"/> unchanged so it can be built without the tray-backed <see cref="ShellActions"/>.
    /// </summary>
    internal static List<ShellCommand> BuildPanelCommands(PanelCatalog catalog, Action<PanelDescriptor> navigateTo)
    {
        // Every panel gets a row, in sidebar order; one the connected runtime does not offer is disabled with the standard sentence and shows no
        // chord (its chord does nothing). The chord is the panel's place in the chord order, not its place in the sidebar.
        var commands = new List<ShellCommand>();
        foreach (var panel in catalog.SidebarOrder)
        {
            commands.Add(GoTo(panel, catalog.ChordFor(panel), navigateTo, catalog.Gate(panel)));
        }

        // The footer panel (Settings) is reached by Ctrl+, rather than a number.
        foreach (var panel in catalog.FooterPanels)
        {
            commands.Add(GoTo(panel, string.Equals(panel.Id, "settings", StringComparison.Ordinal) ? ShellShortcuts.SettingsText : null, navigateTo, catalog.Gate(panel)));
        }

        return commands;
    }

    private static ShellCommand GoTo(PanelDescriptor panel, string? chord, Action<PanelDescriptor> navigateTo, GateDecision gate) =>
        new(
            Id: $"nav.{panel.Id}",
            Title: $"Go to {panel.Title}",
            Category: PanelCategory,
            Description: PanelCatalog.HeadingOf(panel.Group) is { } group ? $"{group} · opens the {panel.Title} panel" : $"Opens the {panel.Title} panel",
            Shortcut: chord,
            Keywords: $"open navigate {panel.Id} {panel.Group}".TrimEnd() + (string.Equals(panel.Id, "settings", StringComparison.Ordinal) ? " preferences options" : string.Empty),
            IsEnabled: gate.IsAvailable,
            DisabledReason: gate.Reason,
            Run: () => navigateTo(panel));

    /// <summary>
    /// The appearance commands: one per style, the light/dark toggle, and "follow system". Built from the service's state
    /// at that moment, so the toggle says which way it goes and the row for what is already chosen says so instead of
    /// pretending to do something. Separate from <see cref="Build"/> so it needs no tray-backed <see cref="ShellActions"/>.
    /// </summary>
    internal static List<ShellCommand> BuildAppearanceCommands(IAppearanceControl appearance)
    {
        ArgumentNullException.ThrowIfNull(appearance);

        var commands = new List<ShellCommand>();
        foreach (var style in AppearanceCatalog.Styles)
        {
            var captured = style;
            var name = AppearanceCatalog.Name(style);
            commands.Add(new ShellCommand(
                Id: $"appearance.{name.ToLowerInvariant()}",
                Title: $"Appearance: {name}",
                Category: AppCategory,
                Description: AppearanceCatalog.Description(style) + " Keeps light or dark as it is.",
                Shortcut: null,
                Keywords: "theme style look skin appearance colors " + style switch
                {
                    AppearanceStyle.Linear => "product indigo clean compact",
                    AppearanceStyle.Tui => "terminal console cli monospace",
                    AppearanceStyle.Cisco => "mac macos brand blue rounded",
                    _ => "fluent mica windows",
                },
                IsEnabled: appearance.Style != style,
                DisabledReason: $"The {name} style is already in use.",
                Run: () => appearance.SetStyle(captured)));
        }

        commands.Add(new ShellCommand(
            Id: "appearance.toggle",
            Title: "Toggle light/dark",
            Category: AppCategory,
            Description: appearance.IsDark
                ? "Switch to light. Stops following Windows."
                : "Switch to dark. Stops following Windows.",
            Shortcut: ShellShortcuts.ToggleThemeText,
            Keywords: "theme dark light night day mode switch flip",
            IsEnabled: true,
            DisabledReason: null,
            Run: appearance.ToggleLightDark));

        commands.Add(new ShellCommand(
            Id: "appearance.system",
            Title: "Mode: follow system",
            Category: AppCategory,
            Description: "Follow the Windows light or dark setting.",
            Shortcut: null,
            Keywords: "theme dark light auto automatic windows os mode",
            IsEnabled: appearance.Mode != AppearanceMode.System,
            DisabledReason: "Already following the system.",
            Run: () => appearance.SetMode(AppearanceMode.System)));

        return commands;
    }

    /// <summary>
    /// Builds the list for the moment the palette opens. Enabled states and toggle titles are read
    /// now, so the palette is never showing launch-time state.
    /// </summary>
    /// <param name="catalog">Source of the panel entries and their chord order.</param>
    /// <param name="actions">The app actions and the availability rules.</param>
    /// <param name="navigateTo">Selects a panel in the sidebar.</param>
    /// <param name="showShortcuts">Opens the keyboard-shortcuts overlay.</param>
    /// <param name="appearance">The look controls; null (a test without a service) leaves the appearance commands out.</param>
    /// <param name="curated">The CLI commands of the connected runtime's TUI registry (see <see cref="CuratedCommandCatalog"/>); null or empty adds none.</param>
    /// <param name="connectorScope">The shared connector scope; null leaves "Cycle connector scope" out.</param>
    public static IReadOnlyList<ShellCommand> Build(
        PanelCatalog catalog,
        ShellActions actions,
        Action<PanelDescriptor> navigateTo,
        Action showShortcuts,
        IAppearanceControl? appearance = null,
        IReadOnlyList<CuratedCommand>? curated = null,
        ConnectorScope? connectorScope = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(navigateTo);
        ArgumentNullException.ThrowIfNull(showShortcuts);

        var commands = BuildPanelCommands(catalog, navigateTo);

        var canRefresh = actions.CanRefreshCurrentPanel;
        commands.Add(new ShellCommand(
            Id: "app.refresh-panel",
            Title: "Refresh current panel",
            Category: AppCategory,
            Description: "Reload the panel you are looking at (also " + ShellShortcuts.RefreshAliasText + ").",
            Shortcut: ShellShortcuts.RefreshText,
            Keywords: "reload update data",
            IsEnabled: canRefresh,
            DisabledReason: "The current panel has no refresh action, or it is already refreshing.",
            Run: () => actions.TryRefreshCurrentPanel()));

        commands.Add(new ShellCommand(
            Id: "app.refresh-gateway",
            Title: "Refresh gateway status",
            Category: AppCategory,
            Description: "Poll the gateway now.",
            Shortcut: null,
            Keywords: "poll health reload status strip",
            IsEnabled: true,
            DisabledReason: null,
            Run: actions.RefreshGatewayStatus));

        commands.Add(new ShellCommand(
            Id: "app.config-editor",
            Title: "Open config editor",
            Category: AppCategory,
            Description: "Edit ~/.defenseclaw/config.yaml with validation and a backup on save.",
            Shortcut: null,
            Keywords: "config yaml settings edit configuration file",
            IsEnabled: true,
            DisabledReason: null,
            Run: actions.OpenConfigEditor));

        commands.Add(new ShellCommand(
            Id: "app.run-doctor",
            Title: "Run health check",
            Category: MonitorCategory,
            Description: "Open the Overview's Doctor card. Nothing runs until you select Run doctor.",
            Shortcut: ShellShortcuts.HealthCheckText,
            Keywords: "doctor run doctor health check diagnose probe fix problems keys credentials",
            IsEnabled: true,
            DisabledReason: null,
            Run: actions.RunHealthCheck));

        commands.Add(new ShellCommand(
            Id: "app.scan-ai",
            Title: "Scan AI components",
            Category: MonitorCategory,
            Description: "Open the AI Discovery scan review. Nothing scans until you confirm.",
            Shortcut: ShellShortcuts.ScanAiText,
            Keywords: "ai discovery scan components agents inventory find",
            IsEnabled: actions.Installation.IsMutable,
            DisabledReason: actions.Installation.BlockedReason,
            Run: actions.ScanAiComponents));

        if (actions.HasEmergencyStop)
        {
            commands.Add(new ShellCommand(
                Id: "app.emergency-stop",
                Title: "Emergency Stop",
                Category: MonitorCategory,
                Description: "See, start or release a stop that blocks agents. Nothing changes until you confirm.",
                Shortcut: null,
                Keywords: "emergency stop kill switch block halt freeze terminate agents release resume",
                IsEnabled: true,
                DisabledReason: null,
                Run: actions.OpenEmergencyStop));
        }

        // Diagnose, copy and export say why they cannot act (one diagnosis at a time; nothing in Activity yet), as the menu bar does (CUST-384).
        var (canDiagnose, diagnoseReason) = actions.DiagnoseState;
        var (canCopy, copyReason) = actions.CopyOutputState;
        var (canExport, exportReason) = actions.ExportOutputState;
        commands.Add(new ShellCommand(
            Id: "app.diagnose",
            Title: "Diagnose in background",
            Category: MonitorCategory,
            Description: "Run the read-only doctor here and show the result as a notification.",
            Shortcut: ShellShortcuts.DiagnoseText,
            Keywords: "doctor health check background diagnostics probe problems",
            IsEnabled: canDiagnose,
            DisabledReason: diagnoseReason,
            Run: () => _ = actions.DiagnoseInBackgroundAsync()));

        commands.Add(new ShellCommand(
            Id: "app.copy-last-output",
            Title: "Copy last command output",
            Category: MonitorCategory,
            Description: "Put the newest Activity entry's output on the clipboard.",
            Shortcut: ShellShortcuts.CopyOutputText,
            Keywords: "clipboard copy activity transcript result",
            IsEnabled: canCopy,
            DisabledReason: copyReason,
            Run: () => actions.CopyLastOutput()));

        commands.Add(new ShellCommand(
            Id: "app.export-last-output",
            Title: "Export last command output",
            Category: MonitorCategory,
            Description: "Save the newest Activity entry (command, outcome and output) to a file.",
            Shortcut: ShellShortcuts.ExportOutputText,
            Keywords: "save file log activity transcript result download",
            IsEnabled: canExport,
            DisabledReason: exportReason,
            Run: () => actions.ExportLastOutput()));

        // The TUI's `!` and Ctrl+C, as rows: both act on Activity, and both say which command they would act on (or why they cannot).
        var (canRerun, rerunReason, rerunLine) = actions.RerunLast;
        commands.Add(new ShellCommand(
            Id: RerunLastId,
            Title: "Re-run last command",
            Category: MonitorCategory,
            Description: canRerun
                ? $"Review {rerunLine} and run it again. Nothing runs until you confirm."
                : "Review the newest command in Activity and run it again.",
            Shortcut: null,
            Keywords: "repeat again retry redo previous activity rerun",
            IsEnabled: canRerun,
            DisabledReason: rerunReason,
            Run: () => _ = actions.RerunLastAsync()));

        var (canCancel, cancelReason, cancelLine) = actions.CancelRunning;
        commands.Add(new ShellCommand(
            Id: CancelRunningId,
            Title: "Cancel running command",
            Category: MonitorCategory,
            Description: canCancel
                ? $"Stop {cancelLine} and everything it started."
                : "Stop the newest command in Activity that is still running.",
            Shortcut: null,
            Keywords: "stop kill abort interrupt running activity ctrl+c",
            IsEnabled: canCancel,
            DisabledReason: cancelReason,
            Run: actions.CancelRunningCommand));

        commands.Add(new ShellCommand(
            Id: "app.check-updates",
            Title: "Check for updates",
            Category: AppCategory,
            Description: "Check for a newer DefenseClaw release and open the Updates window.",
            Shortcut: null,
            Keywords: "update upgrade version release new banner available",
            IsEnabled: true,
            DisabledReason: null,
            Run: actions.CheckForUpdates));

        var autostart = actions.IsAutostartEnabled;
        commands.Add(new ShellCommand(
            Id: "app.toggle-autostart",
            Title: autostart ? "Turn off Start with Windows" : "Turn on Start with Windows",
            Category: AppCategory,
            Description: autostart
                ? "Stop launching DefenseClaw to the tray when you sign in."
                : "Launch DefenseClaw minimized to the tray when you sign in.",
            Shortcut: null,
            Keywords: "autostart startup login sign in boot toggle",
            IsEnabled: true,
            DisabledReason: null,
            Run: actions.ToggleAutostart));

        commands.Add(new ShellCommand(
            Id: "app.reset-seen-alerts",
            Title: "Reset seen-alert history",
            Category: AppCategory,
            Description: "Announce unacknowledged CRITICAL and HIGH findings again, as one notification.",
            Shortcut: null,
            Keywords: "notifications toast alerts seen announced forget repeat high-water mark findings",
            IsEnabled: true,
            DisabledReason: null,
            Run: actions.ResetSeenAlertHistory));

        if (connectorScope is not null)
        {
            commands.Add(new ShellCommand(
                Id: "app.cycle-connector",
                Title: "Cycle connector scope",
                Category: AppCategory,
                Description: connectorScope.Current is { } scoped
                    ? $"Every list is narrowed to {scoped}. Step to the next connector, then back to all."
                    : "Narrow every list to the first connector. Again for the next, then back to all.",
                Shortcut: ShellShortcuts.CycleConnectorText,
                Keywords: "connector scope filter agent claudecode codex all narrow",
                IsEnabled: connectorScope.CanScope,
                DisabledReason: "There is only one connector, so there is nothing to choose between.",
                Run: () => connectorScope.Cycle()));
        }

        commands.Add(new ShellCommand(
            Id: "app.shortcuts",
            Title: "Show keyboard shortcuts",
            Category: AppCategory,
            Description: "The list of every shortcut in the dashboard.",
            Shortcut: ShellShortcuts.HelpText,
            Keywords: "keys keyboard help hotkeys ?",
            IsEnabled: true,
            DisabledReason: null,
            Run: showShortcuts));

        // The Mac's Help menu entry (CUST-325, A13): the docs address is shown here and opened in the default browser, nothing is fetched.
        commands.Add(new ShellCommand(
            Id: "app.docs",
            Title: "Open DefenseClaw docs",
            Category: AppCategory,
            Description: "Opens " + ShellActions.DocsUrl + " in your default browser.",
            Shortcut: null,
            Keywords: "help documentation docs manual guide online",
            IsEnabled: true,
            DisabledReason: null,
            Run: actions.OpenDocs));

        // Agent360 (CUST-354): listed always, enabled while the one shared look says the local Grafana answers; otherwise greyed out with the
        // sentence that points to the Local OTel wizard. Narrowed to the connector the dashboard is scoped to.
        var agent360 = actions.Agent360.Decision;
        commands.Add(new ShellCommand(
            Id: "app.open-agent360",
            Title: "Open Agent360",
            Category: MonitorCategory,
            Description: connectorScope?.Current is { } scopedConnector
                ? $"Opens the Agent360 Grafana dashboard for {scopedConnector} in your browser."
                : "Opens the Agent360 Grafana dashboard of the local observability stack in your browser.",
            Shortcut: null,
            Keywords: "agent360 agent 360 grafana dashboard local observability otel stack drill-down",
            IsEnabled: agent360.IsAvailable,
            DisabledReason: agent360.Reason,
            Run: () => actions.OpenAgent360(connectorScope?.Current)));

        if (appearance is not null)
        {
            commands.AddRange(BuildAppearanceCommands(appearance));
        }

        // Gateway controls. Each one opens the review dialog (exact argv, then confirm) before
        // anything runs, exactly like the tray menu's.
        var snapshot = actions.Snapshot;
        var gatewayAsAdmin = actions.GatewayAdministratorActive;
        foreach (var action in new[] { GatewayAction.Start, GatewayAction.Stop, GatewayAction.Restart })
        {
            var (allowed, reason) = GatewayControl.Availability(action, snapshot, actions.Installation);
            var captured = action;
            commands.Add(new ShellCommand(
                Id: $"gateway.{GatewayControl.Verb(action)}",
                Title: gatewayAsAdmin ? GatewayControl.AdministratorTitle(action) : GatewayControl.Title(action),
                Category: GatewayCategory,
                Description: GatewayControl.Summary(action) + " You review the command first.",
                Shortcut: null,
                Keywords: "daemon sidecar service defenseclaw-gateway",
                IsEnabled: allowed,
                DisabledReason: reason,
                Run: () => _ = actions.RunGatewayActionAsync(captured)));
        }

        if (curated is { Count: > 0 })
        {
            commands.AddRange(BuildCliCommands(curated, actions));

            // The Splunk dashboards' verbs are in neither runtime's TUI registry, so they are not in `curated`; both runtimes have them, and
            // they are listed wherever the registry's rows are (not when DefenseClaw is not installed: there would be no CLI to run them).
            commands.AddRange(BuildCliCommands(SplunkDashboardsCommands.Rows, actions));
        }

        return commands;
    }

    /// <summary>
    /// One palette row per curated CLI command: category chip, the TUI's one-line description, the argv as its preview, Copy and Run.
    /// Enter / Run goes through <see cref="ShellActions.RunCuratedAsync"/> (read-only runs, everything else is reviewed first).
    /// An entry whose argv <see cref="CuratedCommandCatalog.Refuses"/> is left out. Searchable by the TUI's name, the command line and
    /// the words of the description; the gateway's start, stop and restart are enabled by the same rule as the Gateway rows above them.
    /// A command that runs Docker Compose (<see cref="WizardWindowsPolicy.CommandNeedsDocker"/>: <c>setup local-observability up | down |
    /// status | logs | reset</c>, and the bare group, which is its <c>up</c>) is listed always, and enabled only while the shared Docker look
    /// says Compose v2 is there and the engine answers - otherwise the row is greyed out with that look's reason, as the Setup card is.
    /// The same for a command that runs Terraform (<see cref="WizardWindowsPolicy.CommandNeedsTerraform"/>: <c>setup splunk dashboards
    /// plan | apply | destroy</c>) and the shared Terraform look.
    /// </summary>
    internal static List<ShellCommand> BuildCliCommands(IReadOnlyList<CuratedCommand> curated, ShellActions actions)
    {
        ArgumentNullException.ThrowIfNull(curated);
        ArgumentNullException.ThrowIfNull(actions);

        var rows = new List<ShellCommand>(curated.Count);
        foreach (var command in curated)
        {
            if (CuratedCommandCatalog.Refuses(command.Argv))
            {
                continue;
            }

            // A row that runs Docker Compose is as available as the one shared Docker look says (read once, so the flag and the reason agree);
            // a row that runs Terraform, as the Terraform look says. No command is both.
            var needsDocker = WizardWindowsPolicy.CommandNeedsDocker(command.Argv);
            var needsTerraform = WizardWindowsPolicy.CommandNeedsTerraform(command.Argv);
            var gate = needsDocker ? actions.LocalStack.Decision : needsTerraform ? actions.Terraform.Decision : GateDecision.Open;

            // start | stop | restart follow the Gateway rows; the gateway's other fixed verbs follow what each needs (policy reload: a running sidecar,
            // CUST-264); the rest follow the Docker or Terraform look. The installation's sentence, below, comes before every one of these.
            var captured = command;
            var (allowed, reason) = command.LifecycleAction is { } lifecycle
                ? GatewayControl.Availability(lifecycle, actions.Snapshot, actions.Installation)
                : command.GatewayVerb is not null
                    ? GatewayVerbs.Availability(command.Argv, actions.Snapshot)
                    : (gate.IsAvailable, gate.Reason);

            // A row that would run a change from here is off on a read-only installation, with the installation's sentence, which comes before
            // any other reason (the Docker look, the gateway's state): nothing about the machine can make it runnable. A row that only copies a
            // command for a terminal runs nothing, so it stays.
            // keys set is the exception to the terminal rule (CUST-328): it opens the Credentials card to store a value, so a read-only installation turns it off.
            if ((!command.NeedsTerminal || command.TypesInApp) && !(command.NeedsArguments && command.Form is null) &&
                actions.Installation.ReasonFor(command.Executable, command.Argv) is { } installationBlock)
            {
                (allowed, reason) = (false, installationBlock);
            }

            rows.Add(new ShellCommand(
                Id: command.Id,
                Title: command.Title,
                Category: command.Category,
                Description: command.Summary,
                Shortcut: null,
                Keywords: $"cli command {command.CommandLineText} {command.Summary}" +
                          (needsDocker ? " docker compose" : string.Empty) +
                          (needsTerraform ? " terraform splunk observability o11y dashboards detectors" : string.Empty),
                IsEnabled: allowed,
                DisabledReason: reason,
                Run: () => _ = actions.RunCuratedAsync(captured),
                Cli: command,
                Copy: () => actions.CopyCurated(captured),
                RunWith: command.Form is null ? null : argument => _ = actions.RunCuratedAsync(captured, argument),
                CopyWith: command.Form is null ? null : argument => actions.CopyCurated(captured, argument)));
        }

        return rows;
    }
}
