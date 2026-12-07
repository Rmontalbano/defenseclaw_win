using System.Windows;
using System.Windows.Automation;
using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.App.Views.Controls;
using DefenseClaw.App.Views.Panels;
using DefenseClaw.App.Views.Shell;
using DefenseClaw.Core.Runtime;
using Wpf.Ui.Controls;

namespace DefenseClaw.App.Tests.Substrate;

/// <summary>
/// The Agent Substrate page (CUST-477): in System after Model Routing, offered from runtime 1.0.10 (when <c>defenseclaw substrate</c> appeared), with a
/// "Go to" row that names the version on an older one. Opening it runs nothing, contacts nothing and reads only the probe's version; its commands are
/// constants that Copy puts on the clipboard, and no other text. Synthetic data only; the runtime answers from a fake probe.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class SubstratePanelTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly List<AppServices> _owned = new();
    private int _probeCalls;

    public void Dispose()
    {
        foreach (var services in _owned)
        {
            services.Dispose();
        }

        _temp.Dispose();
    }

    private RuntimeProbeRunner Runtime(string version) => (args, cancellationToken) =>
    {
        Interlocked.Increment(ref _probeCalls);
        return Task.FromResult(
            args.Contains("--version-json")
                ? RuntimeProbeOutput.Ok("{\"name\":\"defenseclaw-cli\",\"version\":\"" + version + "\",\"schema_version\":1}")
                : RuntimeProbeOutput.Ok("Usage: defenseclaw [OPTIONS] COMMAND [ARGS]...\n\nCommands:\n  setup  Configure.\n"));
    };

    private async Task<AppServices> ServicesAsync(string? version)
    {
        var services = TestServices.Create(_temp, runtimeProbeRunner: version is null ? null : Runtime(version));
        _owned.Add(services);
        if (version is not null)
        {
            _ = await services.Runtime.RefreshAsync(force: true);
        }

        return services;
    }

    private static SubstratePanelViewModel Build(AppServices services) =>
        UiThread.Run(() => Assert.IsType<SubstratePanelViewModel>(new PanelCatalog(services).ById(SubstratePage.PanelId)!.ViewModelFactory(services)));

    // ------------------------------------------------------------------ the catalog

    [Theory]
    [InlineData("1.0.11", true)]
    [InlineData("1.0.10", true)]
    [InlineData("1.0.9", false)]
    [InlineData("0.8.10", false)]
    public async Task It_sits_in_system_after_model_routing_is_offered_from_1_0_10_and_takes_no_chord(string version, bool offered)
    {
        var services = await ServicesAsync(version);
        var catalog = new PanelCatalog(services);
        var panel = catalog.ById("substrate")!;

        Assert.Equal(SubstratePage.PanelId, panel.Id);
        Assert.Equal("Agent Substrate", panel.Title);
        Assert.Equal("System", panel.Group);
        Assert.Equal(RuntimeCapability.RoutingCli, panel.Requires);
        Assert.Equal(typeof(SubstratePanel), panel.ViewType);
        Assert.Equal(SymbolRegular.Server24, panel.Icon);
        Assert.Equal(panel.Icon, DcSections.IconOfPanelId("substrate"));
        Assert.Equal("Setup", DcSections.OfPanelId("substrate"));
        Assert.Equal(new[] { "setup", "routing", "substrate", "activity" }, catalog.InGroup("System").Select(p => p.Id).ToArray());

        Assert.Equal(offered, catalog.IsOffered(panel));
        Assert.Null(catalog.ChordTextOf(panel));
        Assert.DoesNotContain(panel, catalog.ChordOrder.Take(ShellShortcuts.NumberedPanels));

        // The palette's row (and so the Go menu's): enabled from 1.0.10, otherwise greyed out with the version it needs.
        var row = ShellCommandRegistry.BuildPanelCommands(catalog, _ => { }).Single(c => c.Id == "nav.substrate");
        Assert.Equal("Go to Agent Substrate", row.Title);
        Assert.Equal(offered, row.IsEnabled);
        Assert.Equal(offered ? null : "Needs DefenseClaw runtime 1.0.10 or later.", row.DisabledReason);
        Assert.Null(row.Shortcut);

        // The sidebar hides the entry where it is not offered, as it does for Model Routing.
        UiThread.Run(() =>
        {
            var items = catalog.Panels.ToDictionary(p => p.Id, _ => new DcNavigationItem(), StringComparer.Ordinal);
            MainWindow.ApplyPanelGates(catalog, items);
            Assert.Equal(offered ? Visibility.Visible : Visibility.Collapsed, items["substrate"].Visibility);
            Assert.Equal(items["routing"].Visibility, items["substrate"].Visibility);
        });
    }

    [Fact]
    public async Task Only_the_substrate_row_names_a_version_every_other_closed_panel_keeps_the_standard_sentence()
    {
        var services = await ServicesAsync("0.8.10");
        var commands = ShellCommandRegistry.BuildPanelCommands(new PanelCatalog(services), _ => { });

        foreach (var id in new[] { "nav.ai-runtime", "nav.agents", "nav.routing" })
        {
            Assert.Equal(RuntimeCapabilityCatalog.UnsupportedMessage, commands.Single(c => c.Id == id).DisabledReason);
        }
    }

    [Fact]
    public async Task A_link_by_its_id_reaches_the_page_once_the_runtime_offers_it()
    {
        var services = await ServicesAsync("1.0.11");
        var catalog = new PanelCatalog(services);

        services.Navigation.Request(SubstratePage.PanelId);
        Assert.Equal("substrate", catalog.InitialPanel.Id);

        Assert.True(services.Settings.Update(s => s with { Startup = s.Startup with { RememberLastPanel = true, LastPanelId = "substrate" } }));
        _ = services.Navigation.TryTake("substrate");
        Assert.Equal("substrate", catalog.InitialPanel.Id);

        // On an older runtime a remembered or requested page that is not offered never opens: the window starts on Overview.
        var old = await ServicesAsync("1.0.9");
        Assert.True(old.Settings.Update(s => s with { Startup = s.Startup with { RememberLastPanel = true, LastPanelId = "substrate" } }));
        Assert.Equal("overview", new PanelCatalog(old).InitialPanel.Id);
    }

    // ------------------------------------------------------------------ the page

    [Fact]
    public async Task On_1_0_11_the_page_shows_the_commands_and_says_it_reads_no_sign_in_or_cluster_state()
    {
        var model = Build(await ServicesAsync("1.0.11"));

        Assert.Equal("Agent Substrate", model.Title);
        Assert.True(model.IsAvailable);
        Assert.Equal("Sign-in and cluster state are not read here", model.StateTitle);
        Assert.Contains("not the local Sandboxes feature", model.IntroText, StringComparison.Ordinal);
        Assert.Equal(("Met", "Ok"), (model.Requirements[0].Mark, model.Requirements[0].MarkTone));
        Assert.All(model.Requirements.Skip(1), r => Assert.Equal(("Not checked", "Neutral"), (r.Mark, r.MarkTone)));
        Assert.Equal(new[] { "Sign in", "Check and list", "Interactive sessions", "Pull work" }, model.CommandGroups.Select(g => g.Heading));
    }

    [Theory]
    [InlineData("1.0.9")]
    [InlineData("0.8.10")]
    public async Task On_an_older_runtime_the_page_names_the_version_it_needs_and_shows_no_command(string version)
    {
        var model = Build(await ServicesAsync(version));

        Assert.False(model.IsAvailable);
        Assert.Equal("Not available with this runtime", model.StateTitle);
        Assert.Equal($"Needs DefenseClaw runtime 1.0.10 or later. The connected runtime is defenseclaw-cli {version}.", model.StateDetail);
        Assert.Equal(("Not met", "Neutral"), (model.Requirements[0].Mark, model.Requirements[0].MarkTone));
    }

    [Fact]
    public async Task Before_the_runtime_is_identified_the_page_says_so_and_shows_no_command()
    {
        var model = Build(await ServicesAsync(null));

        Assert.False(model.IsAvailable);
        Assert.Equal("Runtime not identified yet", model.StateTitle);
        Assert.Equal(SubstratePage.RequiresText, model.StateDetail);
        Assert.Equal("Not known yet", model.Requirements[0].Mark);
    }

    [Fact]
    public async Task Opening_the_page_runs_nothing_probes_nothing_and_raises_nothing()
    {
        var services = await ServicesAsync("1.0.11");
        var probes = _probeCalls;
        var started = 0;
        services.Cli.InvocationStarted += (_, _) => started++;
        var model = Build(services);

        UiThread.Run(() => model.SetActive(true));
        UiThread.Run(() => model.SetActive(false));
        UiThread.Run(() => model.SetActive(true));

        Assert.Equal(probes, _probeCalls);
        Assert.Equal(0, started);
        Assert.Empty(services.Cli.Activity);
        Assert.Null(services.Navigation.Pending);
        Assert.Equal(string.Empty, model.CopyNote);

        // Its commands: copy one of its own, or show Sandboxes. Nothing that could reach the CLI.
        var commands = typeof(SubstratePanelViewModel).GetProperties()
            .Where(p => typeof(System.Windows.Input.ICommand).IsAssignableFrom(p.PropertyType))
            .Select(p => p.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(new[] { "CopyCommandCommand", "OpenSandboxesCommand" }, commands);

        UiThread.Run(() => model.OpenSandboxesCommand.Execute(null));
        Assert.Equal("sandboxes", services.Navigation.Pending?.PanelId);
        UiThread.Run(() => model.SetActive(false));
    }

    [Fact]
    public async Task Copy_puts_only_the_pages_own_commands_on_the_clipboard()
    {
        var model = Build(await ServicesAsync("1.0.11"));
        var copied = new List<string>();
        model.ClipboardWriter = text =>
        {
            copied.Add(text);
            return true;
        };

        UiThread.Run(() =>
        {
            model.CopyCommandCommand.Execute(SubstrateCommands.List);
            model.CopyCommandCommand.Execute("defenseclaw substrate delete everything");
            model.CopyCommandCommand.Execute("rm -rf /");
            model.CopyCommandCommand.Execute(null);
        });

        Assert.Equal(new[] { "defenseclaw substrate list" }, copied);
        Assert.Equal("Copied. Run it in a terminal.", model.CopyNote);

        model.ClipboardWriter = _ => false;
        UiThread.Run(() => model.CopyCommandCommand.Execute(SubstrateCommands.Pull));
        Assert.Equal(DcClipboard.FailureText, model.CopyNote);
    }

    // ------------------------------------------------------------------ the commands

    /// <summary>The subcommands this page may show, each found in <c>SUBSTRATE_COMMANDS</c> of <c>cli/defenseclaw/commands/cmd_substrate.py</c> at 1.0.11.</summary>
    private static readonly string[] VerifiedSubcommands = { "login", "whoami", "doctor", "list", "usage", "approvals", "run", "connect", "pull" };

    [Fact]
    public void Every_command_is_a_verified_substrate_subcommand_built_from_constants_with_only_its_placeholders()
    {
        var all = SubstrateCommands.Groups.SelectMany(g => g.Commands).ToList();

        Assert.Equal(10, all.Count);
        Assert.Equal(all.Count, all.Select(c => c.Command).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(all.Select(c => c.Command).ToHashSet(StringComparer.Ordinal), SubstrateCommands.All);

        foreach (var command in all)
        {
            var words = command.Command.Split(' ');
            Assert.Equal("defenseclaw", words[0]);
            Assert.Equal("substrate", words[1]);
            Assert.Contains(words[2], VerifiedSubcommands);

            // No real address, account or secret: the only variable parts are the two placeholders.
            Assert.DoesNotContain("://", command.Command, StringComparison.Ordinal);
            Assert.DoesNotContain("token", command.Command, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret", command.Command, StringComparison.OrdinalIgnoreCase);
            Assert.All(words.Where(w => w.StartsWith('<')), w => Assert.Contains(w, new[] { SubstrateCommands.AdminUrlPlaceholder, SubstrateCommands.AgentNamePlaceholder }));

            // Copy budgets: a row title and one line of detail.
            Assert.InRange(command.Detail.Length, 1, 140);
            Assert.DoesNotContain(" - ", command.Detail, StringComparison.Ordinal);
            Assert.StartsWith("Copy ", command.CopyName, StringComparison.Ordinal);
        }

        Assert.Equal("defenseclaw substrate login --admin-url <admin-url>", SubstrateCommands.LoginFirst);
        Assert.Equal("defenseclaw substrate run claude", SubstrateCommands.RunClaude);
        Assert.Equal("defenseclaw substrate connect <agent-name>", SubstrateCommands.Connect);
        Assert.Equal("defenseclaw substrate pull <agent-name>", SubstrateCommands.Pull);
        Assert.Equal(all.Count, all.Select(c => c.CopyName).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task No_substrate_command_is_a_palette_row()
    {
        var services = await ServicesAsync("1.0.11");
        var commands = ShellCommandRegistry.BuildPanelCommands(new PanelCatalog(services), _ => { });

        // The page is reachable from the palette's NAVIGATION rows only (owner decision 2026-12-07: substrate commands stay out of the palette).
        Assert.Single(commands, c => c.Id.Contains("substrate", StringComparison.Ordinal));
        Assert.Equal("nav.substrate", Assert.Single(commands, c => c.Title.Contains("Substrate", StringComparison.Ordinal)).Id);
    }

    // ------------------------------------------------------------------ the view

    [Theory]
    [InlineData("1.0.11", true)]
    [InlineData("1.0.9", false)]
    public async Task The_view_fits_the_minimum_window_names_every_copy_button_and_shows_commands_only_when_offered(string version, bool offered)
    {
        var services = await ServicesAsync(version);

        UiThread.Run(() =>
        {
            using var shell = new PanelShell(services, 760, 620);
            var page = shell.Show<SubstratePanel>();

            var toolbar = Assert.Single(VisualTree.Descendants<DcPageToolbar>(page));
            Assert.Equal("Agent Substrate", toolbar.Title);

            var commands = (FrameworkElement)page.FindName("Commands");
            Assert.Equal(offered, commands.IsVisible);

            var copies = VisualTree.Descendants<System.Windows.Controls.Primitives.ButtonBase>(page)
                .Where(b => b.IsVisible && AutomationProperties.GetName(b).StartsWith("Copy ", StringComparison.Ordinal))
                .Select(AutomationProperties.GetName)
                .ToList();
            Assert.Equal(offered ? 10 : 0, copies.Count);
            Assert.Equal(copies.Count, copies.Distinct(StringComparer.Ordinal).Count());

            // The only other button shows Sandboxes.
            Assert.Contains(VisualTree.Descendants<System.Windows.Controls.Primitives.ButtonBase>(page), b => b.IsVisible && AutomationProperties.GetName(b) == "Open Sandboxes");

            // Nothing is wider than the page at the window's minimum content width.
            Assert.All(VisualTree.Descendants<System.Windows.Controls.Border>(page).Where(b => b.IsVisible), b => Assert.True(b.ActualWidth <= page.ActualWidth + 0.5));
        });
    }
}
