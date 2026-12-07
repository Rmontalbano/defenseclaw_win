using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using DefenseClaw.App.Services;
using DefenseClaw.App.Services.Appearance;
using DefenseClaw.App.Services.Wizards;
using DefenseClaw.App.Tests.Appearance;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.App.Views.ConfigEditor;
using DefenseClaw.App.Views.Panels;
using DefenseClaw.Core.Runtime;
using DefenseClaw.Core.Setup;

namespace DefenseClaw.App.Tests.Setup;

/// <summary>
/// The Setup page in the Mac's order (CUST-385; <c>Features/SetupView.swift</c> and <c>SetupDefinitions.swift</c> at v1.1.34): the 23 area tiles with the Mac's
/// labels and order, each leading to a flow this app already has (Connector Setup to the single-connector wizards, the batch dialog and <c>setup remove</c>);
/// Sandbox honest and closed, ACP Guard gated on the runtime; what no area reaches in a Windows group; the config editor inline beneath.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class SetupAreasTests
{
    /// <summary>The Mac's live grid on runtime 1.0.4, in its order (TUIWizards.all).</summary>
    private static readonly string[] MacOrder =
    {
        "Connector Setup", "Credentials", "Cisco AI Defense", "LLM", "Local OTel", "Galileo", "Token Rotation", "Custom Providers", "Skill Scanner",
        "MCP Scanner", "Gateway", "Guardrail", "Splunk", "Observability", "Webhooks", "Sandbox", "Registries", "Notifications Routing", "AI Discovery",
        "Splunk Dashboards", "Trusted Paths", "Guardrail Actions", "ACP Guard",
    };

    private static WizardDefinition Def(string target, string group, PlatformStatus status = PlatformStatus.NotApplicable, string? title = null) => new()
    {
        Target = target,
        Title = title ?? target,
        Group = group,
        PlatformStatus = status,
        Description = "Configure " + target + ".",
    };

    /// <summary>A catalog like 1.0.4's on Windows: connectors, remove, the Mac's wizard targets, and two the Mac has no tile for.</summary>
    private static readonly WizardDefinition[] Catalog =
    {
        Def("claude-code", WizardGroups.Connectors, PlatformStatus.Certified, "Claude Code"),
        Def("codex", WizardGroups.Connectors, PlatformStatus.Certified, "Codex"),
        Def("cursor", WizardGroups.Connectors, PlatformStatus.NotCertified, "Cursor"),
        Def("remove", WizardGroups.Connectors),
        Def("guardrail", WizardGroups.GuardrailAndPolicy),
        Def("llm", WizardGroups.Credentials, title: "LLM providers"),
        Def("gateway", WizardGroups.Credentials),
        Def("rotate-token", WizardGroups.Credentials),
        Def("provider", WizardGroups.GuardrailAndPolicy),
        Def("registry", WizardGroups.GuardrailAndPolicy),
        Def("trusted-paths", WizardGroups.GuardrailAndPolicy),
        Def("skill-scanner", WizardGroups.Scanners),
        Def("mcp-scanner", WizardGroups.Scanners),
        Def("observability", WizardGroups.Observability),
        Def("local-observability", WizardGroups.Observability),
        Def("galileo", WizardGroups.Observability),
        Def("splunk", WizardGroups.Observability),
        Def("webhook", WizardGroups.Observability),
        Def("notifications", WizardGroups.Other),
        Def("notifications-set", WizardGroups.Other),
        Def("migrate-llm", WizardGroups.Credentials),
        Def("routing", WizardGroups.Other),
    };

    private static SetupPanelViewModel Hub(AppServices services) => UiThread.Run(() =>
    {
        var vm = new SetupPanelViewModel(services);
        vm.ShowCards(Catalog);
        return vm;
    });

    private static SetupAreaViewModel Area(SetupPanelViewModel vm, string id) => vm.Areas.Single(a => a.Id == id);

    // ------------------------------------------------------------------ the grid

    [Fact]
    public void The_grid_is_the_Macs_twenty_three_areas_with_its_labels_in_its_order()
    {
        Assert.Equal(MacOrder, SetupAreas.All.Select(a => a.Title));
        Assert.Equal(SetupAreas.All.Count, SetupAreas.All.Select(a => a.Id).Distinct(StringComparer.Ordinal).Count());

        using var temp = new TempDirectory();
        using var services = TestServices.Create(temp);
        var vm = Hub(services);

        Assert.Equal(MacOrder, vm.Areas.Select(a => a.Title));
        Assert.Equal("23 of 23", vm.AreaCountText);

        // Every tile names the flow it reaches: a wizard tile its card, the rest their own route.
        UiThread.Run(() =>
        {
            Assert.Same(vm.Groups.SelectMany(g => g.Cards).Single(c => c.Target == "llm"), Area(vm, "llm").Card);
            Assert.Same(vm.Groups.SelectMany(g => g.Cards).Single(c => c.Target == "guardrail"), Area(vm, "ai-defense").Card);
            Assert.Equal("cisco", Area(vm, "ai-defense").Spec.Goal);
            Assert.Equal("notifications-set", Area(vm, "notification-routing").Card!.Target);
            Assert.Equal("rotate-token", Area(vm, "token-rotation").Card!.Target);
            Assert.Equal("provider", Area(vm, "custom-providers").Card!.Target);
            Assert.Equal("webhook", Area(vm, "webhooks").Card!.Target);
            // (Local OTel and Splunk Dashboards wait on the Docker and Terraform looks, which nothing has answered here.)
            Assert.All(
                vm.Areas.Where(a => a.Spec.Route == SetupAreaRoute.Wizard && a.Id is not ("splunk-dashboards" or "local-observability" or "gateway")),
                a => Assert.True(a.CanOpen, a.Title + ": " + a.Reason));

            // The Windows policy the card already had stays: setup gateway is the OpenClaw fleet uplink, which Windows does not run, and the tile says so.
            Assert.False(Area(vm, "gateway").CanOpen);
            Assert.Contains("OpenClaw", Area(vm, "gateway").Blurb, StringComparison.Ordinal);

            // Registries: setup registry needs a terminal here, and its card sends the operator to the Registries panel - so does the tile.
            Assert.True(Area(vm, "registries").CanOpen);
            vm.OpenAreaCommand.Execute(Area(vm, "registries"));
            Assert.Equal(new NavigationRequest("registries"), services.Navigation.Pending);
        });
    }

    [Fact]
    public void A_wizard_the_installed_CLI_lacks_says_so_instead_of_opening()
    {
        using var temp = new TempDirectory();
        using var services = TestServices.Create(temp);
        var vm = UiThread.Run(() =>
        {
            var hub = new SetupPanelViewModel(services);
            hub.ShowCards(Catalog.Where(d => d.Target != "galileo").ToArray());
            return hub;
        });

        var galileo = Area(vm, "galileo");
        Assert.False(galileo.CanOpen);
        Assert.Null(galileo.Card);
        Assert.Equal("The installed DefenseClaw has no 'defenseclaw setup galileo' command.", galileo.Reason);
        Assert.Equal(galileo.Reason, galileo.Blurb);
    }

    // ------------------------------------------------------------------ Connector Setup

    [Fact]
    public void Connector_Setup_is_one_tile_over_the_existing_single_connector_batch_and_remove_flows()
    {
        using var temp = new TempDirectory();
        using var services = TestServices.Create(temp);
        var shell = UiThread.Run(() =>
        {
            var s = new PanelShell(services, 1468, 875);
            _ = s.Show<SetupPanel>();
            return s;
        });
        try
        {
            var vm = UiThread.Run(() => (SetupPanelViewModel)shell.ViewModel);
            UiThread.WaitFor(() => !vm.IsLoading, "setup catalog read finished");

            UiThread.Run(() =>
            {
                vm.ShowCards(Catalog);
                shell.Host.Relayout();

                // One connector tile in the grid, no connector card anywhere else on the page.
                var connector = Area(vm, "connector");
                Assert.Single(vm.Areas, a => a.Spec.Route == SetupAreaRoute.ConnectorSetup);
                Assert.DoesNotContain(vm.ExtraGroups.SelectMany(g => g.Cards), SetupAreas.IsConnectorCard);
                Assert.True(connector.CanOpen);

                vm.OpenAreaCommand.Execute(connector);
                Assert.True(vm.IsConnectorSetupOpen);
                shell.Host.Relayout();
                RenderTo.Png(shell.Host, "cust385-connector-setup-1468x875");

                // The chooser lists the catalog's own connector cards - the same objects, so the same wizards - and not `setup remove`.
                var cards = vm.Groups.SelectMany(g => g.Cards).ToList();
                Assert.Equal(new[] { "claude-code", "codex", "cursor" }, vm.ConnectorChoices.Select(c => c.Target).Order(StringComparer.Ordinal));
                Assert.All(vm.ConnectorChoices, c => Assert.Contains(c, cards));

                // Its tiles run the hub's own Launch on their card: the single-connector wizard, nothing new.
                var tiles = VisualTree.Descendants<Button>(VisualTree.Find<Border>(shell.Page!, b => b.IsVisible && AutomationProperties.GetName(b) == "Connector Setup")!)
                    .Where(b => b.IsVisible && b.DataContext is WizardCardViewModel card && vm.ConnectorChoices.Contains(card))
                    .ToArray();
                Assert.Equal(3, tiles.Length);
                Assert.All(tiles, t =>
                {
                    Assert.Same(vm.LaunchCommand, t.Command);
                    Assert.Same(t.DataContext, t.CommandParameter);
                });
                Assert.Contains(tiles, t => AutomationProperties.GetName(t) == "Configure Claude Code");

                // Remove is `setup remove`'s card; several at once is the batch dialog.
                Assert.Equal("remove", vm.RemoveConnectorCard!.Target);
                var chooser = VisualTree.Find<Border>(shell.Page!, b => b.IsVisible && AutomationProperties.GetName(b) == "Connector Setup")!;
                var remove = VisualTree.Find<Wpf.Ui.Controls.Button>(chooser, b => b.IsVisible && (b.Content as string) == "Remove a connector…");
                Assert.NotNull(remove);
                Assert.Same(vm.RemoveConnectorCommand, remove!.Command);
                var several = VisualTree.Find<Wpf.Ui.Controls.Button>(chooser, b => b.IsVisible && (b.Content as string) == "Set up several…");
                Assert.NotNull(several);
                Assert.Same(vm.OpenBatchFromChooserCommand, several!.Command);

                several.Command.Execute(null);
                Assert.False(vm.IsConnectorSetupOpen);
                Assert.True(vm.Batch.IsOpen);
                _ = vm.Batch.HandleEscape();

                // The chooser's certification filter.
                vm.IsConnectorSetupOpen = true;
                vm.CertifiedOnly = true;
                Assert.DoesNotContain(vm.ConnectorChoices, c => c.Target == "cursor");
                Assert.True(vm.HandleConnectorSetupEscape());
                Assert.False(vm.IsConnectorSetupOpen);
            });
        }
        finally
        {
            UiThread.Run(shell.Dispose);
        }
    }

    [Fact]
    public void A_connectors_name_finds_the_Connector_Setup_tile()
    {
        using var temp = new TempDirectory();
        using var services = TestServices.Create(temp);
        var vm = Hub(services);

        UiThread.Run(() =>
        {
            vm.SearchText = "claude";
            Assert.Equal(new[] { "connector" }, vm.Areas.Where(a => a.IsShown).Select(a => a.Id));

            vm.SearchText = "splunk";
            Assert.Equal(new[] { "splunk", "splunk-dashboards" }, vm.Areas.Where(a => a.IsShown).Select(a => a.Id).Where(id => id.StartsWith("splunk", StringComparison.Ordinal)));
        });
    }

    // ------------------------------------------------------------------ the other routes

    [Fact]
    public void Credentials_and_Guardrail_Actions_open_their_cards_and_AI_Discovery_its_tuning()
    {
        using var temp = new TempDirectory();
        using var services = TestServices.Create(temp);
        var vm = Hub(services);

        UiThread.Run(() =>
        {
            var asked = new List<string?>();
            vm.SectionRequested += (_, _) => asked.Add(vm.PendingSection);

            vm.IsCredentialsExpanded = false;
            vm.OpenAreaCommand.Execute(Area(vm, "credentials"));
            Assert.True(vm.IsCredentialsExpanded);

            vm.IsGuardrailExpanded = false;
            vm.OpenAreaCommand.Execute(Area(vm, "guardrail-actions"));
            Assert.True(vm.IsGuardrailExpanded);

            vm.ShowConfigEditorCommand.Execute(null);
            Assert.Equal(new[] { SetupPanelViewModel.CredentialsSection, SetupPanelViewModel.GuardrailSection, SetupPanelViewModel.ConfigEditorSection }, asked);

            vm.OpenAreaCommand.Execute(Area(vm, "ai-discovery"));
            Assert.Equal(new NavigationRequest("ai-discovery", AiDiscoveryTune.Instance), services.Navigation.Pending);

            // The deep link brings the inline editor into view; nothing is loaded or run by it.
            vm.PendingSection = null;
            vm.Accept(ConfigEditorFocus.Instance);
            Assert.Equal(SetupPanelViewModel.ConfigEditorSection, vm.PendingSection);
        });

        Assert.Empty(services.Cli.Activity);
    }

    [Fact]
    public void Sandbox_is_honest_and_closed_and_ACP_Guard_keeps_its_slot_behind_its_capability()
    {
        using var temp = new TempDirectory();
        using var unknown = TestServices.Create(temp);
        var vm = Hub(unknown);

        var sandbox = Area(vm, "sandbox");
        Assert.False(sandbox.CanOpen);
        Assert.Equal(SetupAreas.SandboxReason, sandbox.Blurb);
        Assert.Contains("Linux and macOS only", sandbox.TileToolTip, StringComparison.Ordinal);
        Assert.False(RuntimeCapabilityCatalog.IsUsableHere(RuntimeCapability.Sandbox));

        var acp = Area(vm, "acp-guard");
        Assert.False(acp.CanOpen);
        Assert.False(acp.IsComing);
        Assert.Equal(RuntimeCapabilityCatalog.UnsupportedMessage, acp.Reason);
    }

    [Fact]
    public async Task On_a_runtime_with_the_ACP_guard_its_tile_opens_the_ACP_Guard_wizard()
    {
        // CUST-294 replaced the "coming" tile (CUST-385) with the wizard: the tile now opens it, and its blurb is the Mac's.
        using var temp = new TempDirectory();
        using var services = TestServices.Create(temp, runtimeProbeRunner: RuntimeFixtureRunner.For("95159fd"));
        _ = await services.Runtime.RefreshAsync(force: true);
        Assert.True(services.Runtime.Capabilities.Has(RuntimeCapability.AcpGuard));

        var vm = Hub(services);
        var acp = Area(vm, "acp-guard");
        Assert.False(acp.IsComing);
        Assert.True(acp.CanOpen);
        Assert.Equal(SetupAreas.All.Single(a => a.Id == "acp-guard").Blurb, acp.Blurb);
        Assert.Equal(SetupAreas.AcpGuardToolTip, acp.TileToolTip);

        // Sandboxes stay closed on Windows whatever the runtime says.
        Assert.False(Area(vm, "sandbox").CanOpen);
    }

    [Fact]
    public void What_no_area_reaches_goes_in_the_Windows_group_and_nothing_twice()
    {
        using var temp = new TempDirectory();
        using var services = TestServices.Create(temp);
        var vm = Hub(services);

        var extras = vm.ExtraGroups.SelectMany(g => g.Cards).Select(c => c.Target).Order(StringComparer.Ordinal).ToArray();
        // (setup notifications, the master switch, opens the same routing dialog as Notifications Routing: that tile reaches it.)
        Assert.Equal(new[] { "migrate-llm", "routing" }, extras);
        Assert.True(vm.HasExtraGroups);
    }

    [Fact]
    public void A_read_only_installation_closes_the_tiles_that_change_things_and_keeps_the_ones_that_only_show()
    {
        using var temp = new TempDirectory();
        using var services = TestServices.Create(temp, installation: TestInstallations.Managed());
        var vm = Hub(services);

        UiThread.Run(() =>
        {
            Assert.False(Area(vm, "llm").CanOpen);
            Assert.Equal(TestInstallations.ManagedReason, Area(vm, "llm").Reason);
            Assert.Equal(Area(vm, "llm").Spec.Blurb, Area(vm, "llm").Blurb); // the page's banner says why; the tile keeps its words
            Assert.False(Area(vm, "connector").CanOpen);
            Assert.Contains(TestInstallations.ManagedReason, Area(vm, "connector").TileToolTip, StringComparison.Ordinal);
            Assert.True(Area(vm, "credentials").CanOpen);
            Assert.True(Area(vm, "guardrail-actions").CanOpen);
            Assert.True(Area(vm, "ai-discovery").CanOpen);
        });
    }

    // ------------------------------------------------------------------ Mac 1.1.40: the headings and Policy and Runtime (R12)

    /// <summary>The Mac 1.1.40 groups (<c>SetupView.groupOrder</c>), titles in its order.</summary>
    private static readonly (string Title, string[] Areas)[] MacGroups =
    {
        ("Essentials", new[] { "Connector Setup", "Credentials", "LLM", "Guardrail", "Gateway" }),
        ("Protection", new[] { "Skill Scanner", "MCP Scanner", "Guardrail Actions", "Sandbox", "ACP Guard", "AI Discovery", "Trusted Paths", "Token Rotation" }),
        ("Integrations", new[]
        {
            "Cisco AI Defense", "Splunk", "Splunk Dashboards", "Galileo", "Local OTel", "Observability", "Webhooks", "Notifications Routing", "Registries",
            "Custom Providers",
        }),
    };

    /// <summary>A runtime known by its version only (the 1.0.10 entries are judged from it); its <c>setup --help</c> lists no <c>redaction</c>.</summary>
    private static RuntimeProbeRunner Version(string version) => (args, _) => Task.FromResult(
        args.Contains("--version-json")
            ? RuntimeProbeOutput.Ok("{\"name\":\"defenseclaw-cli\",\"version\":\"" + version + "\",\"schema_version\":1}")
            : RuntimeProbeOutput.Ok("Usage: defenseclaw [OPTIONS] COMMAND [ARGS]...\n\nCommands:\n  setup  Configure.\n"));

    /// <summary>Runtime 1.0.11 whose <c>setup</c> help lists <c>redaction</c> (the pinned fixture's help screens), so every entry is offered.</summary>
    private static RuntimeProbeRunner Runtime1011WithRedaction() => (args, _) =>
    {
        var joined = string.Join(' ', args);
        if (joined == "--version-json")
        {
            return Task.FromResult(RuntimeProbeOutput.Ok("{\"name\":\"defenseclaw-cli\",\"version\":\"1.0.11\",\"schema_version\":1}"));
        }

        var file = joined switch
        {
            "setup --help" => "setup.txt",
            "setup redaction --help" => "setup-redaction.txt",
            _ => "root.txt",
        };
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "runtime-95159fd", file);
        return Task.FromResult(File.Exists(path) ? RuntimeProbeOutput.Ok(File.ReadAllText(path)) : RuntimeProbeOutput.Fail("exit 2"));
    };

    private static SetupPolicyEntryViewModel Entry(SetupPanelViewModel vm, string id) => vm.PolicyEntries.Single(e => e.Id == id);

    [Fact]
    public void The_grid_is_grouped_as_the_Mac_1_1_40_groups_it_and_no_tile_is_dropped_or_drawn_twice()
    {
        Assert.Equal(MacGroups.Select(g => g.Title), SetupAreas.Groups.Select(g => g.Title));
        Assert.Equal(
            new[]
            {
                "What most installs need: agents, keys, the model, and the gateway.",
                "Scanners, enforcement actions, sandboxing, and discovery.",
                "Send findings and telemetry elsewhere, or add external catalogs and providers.",
            },
            SetupAreas.Groups.Select(g => g.Caption));

        using var temp = new TempDirectory();
        using var services = TestServices.Create(temp);
        var vm = Hub(services);

        UiThread.Run(() =>
        {
            Assert.Equal(MacGroups.Select(g => g.Title), vm.AreaGroups.Select(g => g.Title));
            foreach (var (title, areas) in MacGroups)
            {
                Assert.Equal(areas, vm.AreaGroups.Single(g => g.Title == title).Areas.Select(a => a.Title));
            }

            // Every area is under exactly one heading, as the same tile object the flat list holds; nothing falls into "More".
            var grouped = vm.AreaGroups.SelectMany(g => g.Areas).ToList();
            Assert.Equal(SetupAreas.All.Count, grouped.Count);
            Assert.Equal(grouped.Count, grouped.Distinct().Count());
            Assert.All(grouped, a => Assert.Contains(a, vm.Areas));
            Assert.DoesNotContain(vm.AreaGroups, g => g.Title == SetupAreas.MoreGroupTitle);
            Assert.All(vm.AreaGroups, g => Assert.True(g.IsShown));

            // An area a future catalog adds and no heading names is not hidden: it lands under "More", as on the Mac.
            var future = new SetupAreaViewModel(new SetupAreaSpec("future", "Future", "A future area.", SetupAreaRoute.Unsupported, Array.Empty<string>()));
            var built = SetupAreaGroupViewModel.Build(vm.Areas.Append(future), SetupAreas.Groups);
            Assert.Equal(SetupAreas.MoreGroupTitle, built[^1].Title);
            Assert.Same(future, Assert.Single(built[^1].Areas));
            Assert.False(built[^1].HasCaption);
        });
    }

    [Fact]
    public void Search_filters_across_the_groups_and_hides_an_emptied_heading_and_Policy_and_Runtime()
    {
        using var temp = new TempDirectory();
        using var services = TestServices.Create(temp);
        var vm = Hub(services);

        UiThread.Run(() =>
        {
            Assert.True(vm.ShowPolicyAndRuntime);

            vm.SearchText = "splunk";
            Assert.Equal(new[] { "Integrations" }, vm.AreaGroups.Where(g => g.IsShown).Select(g => g.Title));
            Assert.Equal(new[] { "splunk", "splunk-dashboards" }, vm.AreaGroups.Single(g => g.IsShown).Areas.Where(a => a.IsShown).Select(a => a.Id));

            // As on the Mac, Policy and Runtime is shown only while the search is empty.
            Assert.False(vm.ShowPolicyAndRuntime);

            // A connector's name still finds Connector Setup, under Essentials.
            vm.SearchText = "codex";
            Assert.Equal(new[] { "Essentials" }, vm.AreaGroups.Where(g => g.IsShown).Select(g => g.Title));

            vm.SearchText = "no such area";
            Assert.DoesNotContain(vm.AreaGroups, g => g.IsShown);
            Assert.True(vm.ShowNoMatch);

            vm.ClearFiltersCommand.Execute(null);
            Assert.All(vm.AreaGroups, g => Assert.True(g.IsShown));
            Assert.True(vm.ShowPolicyAndRuntime);
            Assert.Equal("23 of 23", vm.AreaCountText);
        });
    }

    [Theory]
    [InlineData("1.0.11", true)]
    [InlineData("1.0.10", true)]
    [InlineData("1.0.9", false)]
    [InlineData("1.0.0", false)]
    [InlineData("0.8.10", false)]
    public async Task Policy_and_Runtime_offers_the_Macs_entries_from_1_0_10_and_says_why_not_before(string version, bool offered)
    {
        using var temp = new TempDirectory();
        using var services = TestServices.Create(temp, runtimeProbeRunner: Version(version));
        _ = await services.Runtime.RefreshAsync(force: true);
        var vm = Hub(services);

        UiThread.Run(() =>
        {
            Assert.Equal(
                new[] { "Model Routing, Budgets & Usage", "Guardrail Cascade & Runtime Controls", "Agent Substrate", "Redaction Policy" },
                vm.PolicyEntries.Select(e => e.Title));

            foreach (var id in new[] { "routing", "runtime-controls", "substrate" })
            {
                var entry = Entry(vm, id);
                Assert.Equal(offered, entry.CanOpen);

                // An older runtime: the entry stays, disabled, and the line beside it names the version (never a dead link).
                Assert.Equal(offered ? entry.Spec.Blurb : "Needs DefenseClaw runtime 1.0.10 or later.", entry.Detail);
                Assert.Equal(offered ? entry.Spec.ToolTip : entry.Detail, entry.ToolTip);
                Assert.StartsWith(offered ? entry.Title + ". " : entry.Title + ", not available. ", entry.AutomationName, StringComparison.Ordinal);
            }

            // Agent Substrate says what its page's own "Go to" row says.
            Assert.Equal(SubstratePage.RequiresText, SetupPolicyAndRuntime.RequiresRuntime1010);

            // This runtime's setup help lists no redaction: the entry says so, whatever the version.
            Assert.False(Entry(vm, "redaction").CanOpen);
            Assert.Equal(SetupPolicyAndRuntime.RedactionMissing, Entry(vm, "redaction").Detail);
        });
    }

    [Fact]
    public async Task Policy_and_Runtime_entries_only_open_existing_pages_and_run_nothing()
    {
        using var temp = new TempDirectory();
        using var services = TestServices.Create(temp, runtimeProbeRunner: Runtime1011WithRedaction());
        _ = await services.Runtime.RefreshAsync(force: true);
        Assert.True(services.Runtime.Capabilities.Has(RuntimeCapability.RedactionAdvanced));
        var vm = Hub(services);

        UiThread.Run(() =>
        {
            var redaction = 0;
            vm.OpenRedaction = () => redaction++;
            Assert.All(vm.PolicyEntries, e => Assert.True(e.CanOpen, e.Title + ": " + e.Reason));

            vm.OpenPolicyEntryCommand.Execute(Entry(vm, "routing"));
            Assert.Equal(new NavigationRequest("routing"), services.Navigation.Pending);

            vm.OpenPolicyEntryCommand.Execute(Entry(vm, "runtime-controls"));
            Assert.Equal(new NavigationRequest("policies"), services.Navigation.Pending);

            vm.OpenPolicyEntryCommand.Execute(Entry(vm, "substrate"));
            Assert.Equal(new NavigationRequest(SubstratePage.PanelId), services.Navigation.Pending);

            Assert.Equal(0, redaction);
            vm.OpenPolicyEntryCommand.Execute(Entry(vm, "redaction"));
            Assert.Equal(1, redaction);

            // Without the shell's wiring the redaction entry cannot be pressed (nothing to open), and says what it would open.
            vm.OpenRedaction = null;
            Assert.False(Entry(vm, "redaction").CanOpen);
            Assert.Equal(Entry(vm, "redaction").Spec.Blurb, Entry(vm, "redaction").Detail);
            vm.OpenPolicyEntryCommand.Execute(Entry(vm, "redaction"));
            Assert.Equal(1, redaction);
        });

        // Navigation and a window only: no command ran, nothing was queued, and no entry is a routing or tokenomics switch.
        Assert.Empty(services.Cli.Activity);
        Assert.False(services.RestartQueue.IsPending);
        Assert.All(SetupPolicyAndRuntime.All, s => Assert.True(s.Route is SetupPolicyRoute.Panel or SetupPolicyRoute.Redaction));
        Assert.Equal(new[] { "routing", "policies", SubstratePage.PanelId }, SetupPolicyAndRuntime.All.Where(s => s.Route == SetupPolicyRoute.Panel).Select(s => s.PanelId));
        Assert.All(SetupPolicyAndRuntime.All, s => Assert.DoesNotContain("enable", s.ToolTip + s.Blurb, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void An_unknown_runtime_shows_no_new_warning_only_disabled_entries_that_say_why()
    {
        using var temp = new TempDirectory();
        using var services = TestServices.Create(temp);
        var vm = Hub(services);

        Assert.All(vm.PolicyEntries, e =>
        {
            Assert.False(e.CanOpen);
            Assert.False(string.IsNullOrWhiteSpace(e.Detail));
        });
        Assert.Empty(services.Cli.Activity);
    }

    // ------------------------------------------------------------------ the page

    public static IEnumerable<object[]> Renders() => new[]
    {
        new object[] { 980, 692, "Light" },
        new object[] { 980, 692, "Dark" },
        new object[] { 1468, 875, "Light" },
        new object[] { 1468, 875, "Dark" },
    };

    [Theory]
    [MemberData(nameof(Renders))]
    public void The_page_is_the_grid_first_and_the_config_editor_inline_beneath_it(int width, int height, string mode)
    {
        using var temp = new TempDirectory();
        using var services = TestServices.Create(temp, ConfigSamples.Raw);
        services.ConfigWatcher.Dispose();
        using var fixture = new AppearanceFixture(new AppearanceSettings(AppearanceStyle.Default, Enum.Parse<AppearanceMode>(mode)));

        // The draft is the session's: its FORM is fed the masked view a CLI would print, so nothing runs.
        var session = ConfigEditorSession.For(services);
        session.Editor.FormSourceOverride = _ => Task.FromResult(ConfigSamples.MaskedSource);

        var shell = UiThread.Run(() =>
        {
            var s = new PanelShell(services, width, height);
            _ = s.Show<SetupPanel>();
            return s;
        });
        try
        {
            var vm = UiThread.Run(() => (SetupPanelViewModel)shell.ViewModel);
            UiThread.WaitFor(() => !vm.IsLoading, "setup catalog read finished");
            UiThread.WaitFor(() => session.Editor.HasLoadStarted && !session.Editor.IsLoading, "the inline editor loaded the draft");

            UiThread.Run(() =>
            {
                // A fixture catalog stands in for the CLI's (which this composition cannot reach), so its "could not be read" banner is not the page's.
                vm.ShowCards(Catalog);
                vm.HasLoadError = false;
                vm.LoadError = string.Empty;
                shell.Host.Relayout();
                UiThread.Settle();
                shell.Host.Relayout();
                RenderTo.Png(shell.Host, $"cust385-setup-{width}x{height}-{mode}-top");

                // Top of the page: the heading, then the grid. The heading comes before the first tile, the first tile is Connector Setup.
                var page = shell.Page!;
                var heading = VisualTree.Find<TextBlock>(page, t => t.Text == "Setup Areas")!;
                var tiles = VisualTree.Descendants<Button>(page).Where(b => b.IsVisible && b.DataContext is SetupAreaViewModel).ToArray();
                Assert.Equal(23, tiles.Length);
                Assert.Equal("Open Connector Setup", AutomationProperties.GetName(tiles[0]));
                Assert.True(Y(heading, page) < Y(tiles[0], page));

                // Mac 1.1.40: the headings in its order, each above its own tiles, then Policy and Runtime, a divider and the config editor.
                var headings = new[] { "Essentials", "Protection", "Integrations", "Policy and Runtime" }
                    .Select(text => VisualTree.Find<TextBlock>(page, t => t.IsVisible && t.Text == text)!)
                    .ToArray();
                Assert.All(headings, h => Assert.Equal(AutomationHeadingLevel.Level3, AutomationProperties.GetHeadingLevel(h)));
                for (var i = 1; i < headings.Length; i++)
                {
                    Assert.True(Y(headings[i - 1], page) < Y(headings[i], page), headings[i - 1].Text + " comes before " + headings[i].Text);
                }

                Assert.True(Y(headings[0], page) < Y(tiles[0], page));
                Assert.True(Y(tiles[4], page) < Y(headings[1], page)); // Gateway, the last Essential, is above Protection
                Assert.True(Y(tiles[^1], page) < Y(headings[3], page));

                // The Policy and Runtime entries: a named button each, keyboard reachable, with its line beside it.
                var entries = VisualTree.Descendants<Button>(page).Where(b => b.IsVisible && b.DataContext is SetupPolicyEntryViewModel).ToArray();
                Assert.Equal(
                    new[] { "Open Model Routing, Budgets & Usage", "Open Guardrail Cascade & Runtime Controls", "Open Agent Substrate", "Open Redaction Policy" },
                    entries.Select(AutomationProperties.GetName));
                Assert.All(entries, e =>
                {
                    Assert.True(e.IsTabStop && e.Focusable);
                    Assert.Same(vm.OpenPolicyEntryCommand, e.Command);
                    Assert.Same(e.DataContext, e.CommandParameter);
                    Assert.True(Y(headings[3], page) < Y(e, page));
                });
                Assert.All(vm.PolicyEntries, e => Assert.NotNull(VisualTree.Find<TextBlock>(page, t => t.IsVisible && t.Text == e.Detail)));

                // Beneath Policy and Runtime: the config editor, inline, on the session's draft; the Windows group comes after it.
                var editorHeading = VisualTree.Find<TextBlock>(page, t => t.Text == "Config Editor")!;
                var inline = VisualTree.Find<ConfigEditorView>(page)!;
                Assert.Same(session, inline.Session);
                Assert.Same(session.Editor, inline.ViewModel);
                Assert.True(Y(entries[^1], page) < Y(editorHeading, page));
                Assert.True(Y(editorHeading, page) < Y(inline, page));
                var windows = VisualTree.Find<TextBlock>(page, t => t.Text == "More on Windows")!;
                Assert.True(Y(inline, page) < Y(windows, page));
                Assert.True(Y(windows, page) < Y((FrameworkElement)page.FindName("ReadinessSection"), page));

                // The page does not scroll sideways at any size, the minimum included.
                var pageScroll = (ScrollViewer)page.FindName("PageScroll");
                Assert.Equal(0, pageScroll.ScrollableWidth, 0.5);
                pageScroll.ScrollToVerticalOffset(Y(headings[2], (FrameworkElement)page.FindName("PageContent")));
                shell.Host.Relayout();
                RenderTo.Png(shell.Host, $"cust385-setup-{width}x{height}-{mode}-policy");
                pageScroll.ScrollToTop();
                shell.Host.Relayout();

                // The inline editor's order: the search, the catalog label and Reload, the section list and the form, Revert and Save.
                var search = VisualTree.Find<Wpf.Ui.Controls.TextBox>(inline, t => AutomationProperties.GetName(t) == "Search all settings")!;
                var label = VisualTree.Find<TextBlock>(inline, t => t.Text == session.Editor.CatalogLabel)!;
                var sections = VisualTree.Find<ListBox>(inline, l => l.Name == "SectionList")!;
                var save = VisualTree.Find<Wpf.Ui.Controls.Button>(inline, b => b.IsVisible && (b.Content as string) == "Save")!;
                var revert = VisualTree.Find<Wpf.Ui.Controls.Button>(inline, b => b.IsVisible && (b.Content as string) == "Revert")!;
                // The composition fakes the CLI, so no runtime catalog is read (CUST-391): the built-in layout, and the label says so.
                Assert.StartsWith("built-in catalog · ", session.Editor.CatalogLabel, StringComparison.Ordinal);
                Assert.Equal(session.Editor.Sections.Count, sections.Items.Count);
                Assert.True(Y(search, inline) <= Y(label, inline));
                Assert.True(Y(label, inline) < Y(sections, inline));
                Assert.True(Y(sections, inline) < Y(save, inline));
                Assert.Equal(Y(save, inline), Y(revert, inline), 1);

                // Scrolled to the editor (the toolbar's Config editor button).
                vm.ShowConfigEditorCommand.Execute(null);
                UiThread.Settle();
                shell.Host.Relayout();
                RenderTo.Png(shell.Host, $"cust385-setup-{width}x{height}-{mode}-editor");
                var scroll = (ScrollViewer)page.FindName("PageScroll");
                Assert.True(scroll.VerticalOffset > 0);
            });
        }
        finally
        {
            UiThread.Run(shell.Dispose);
        }
    }

    private static double Y(FrameworkElement element, FrameworkElement root) => element.TranslatePoint(new Point(0, 0), root).Y;
}
