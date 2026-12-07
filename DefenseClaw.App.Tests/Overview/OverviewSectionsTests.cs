using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using DefenseClaw.App.Services;
using DefenseClaw.App.Services.Settings;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.App.Views.Controls;
using DefenseClaw.App.Views.Panels;
using DefenseClaw.Core.Gateway.Models;

namespace DefenseClaw.App.Tests.Overview;

/// <summary>
/// The Overview's collapsible sections (CUST-474; Mac 1.1.40's <c>DCDisclosureSection</c>): Activity open and the other three closed at first,
/// the state kept in the app's settings store so it survives navigation and a restart, and nothing urgent ever folded away: the attention list,
/// the queued restart and the two error bars stay outside every fold, and a closed section's header counts the warnings drawn inside it.
/// Sanitised fixtures only (<see cref="OverviewScene"/>).
/// </summary>
[Collection(UiCollection.Name)]
public sealed class OverviewSectionsTests
{
    private sealed class Scene : IDisposable
    {
        private readonly OverviewScene _data;

        private Scene(OverviewScene data, PanelShell shell, OverviewPanel panel)
        {
            _data = data;
            Shell = shell;
            Panel = panel;
        }

        public PanelShell Shell { get; }

        public OverviewPanel Panel { get; private set; }

        public OverviewPanelViewModel ViewModel => (OverviewPanelViewModel)Shell.ViewModel;

        public AppServices Services => _data.Services;

        public OverviewScene Data => _data;

        public static async Task<Scene> OpenAsync(int width = 1400, int height = 900, bool twoConnectors = true, bool doctorCache = true, GatewayHealth? health = null)
        {
            var data = OverviewScene.Create(twoConnectors: twoConnectors, seedAudit: true);
            if (!doctorCache)
            {
                File.Delete(data.Temp.File("doctor_cache.json"));
            }

            PanelShell? shell = null;
            try
            {
                var panel = UiThread.Run(() =>
                {
                    var snapshot = OverviewScene.Snapshot(twoConnectors: twoConnectors, health: health ?? OverviewScene.Health(twoConnectors));
                    data.Publish(snapshot);
                    shell = new PanelShell(data.Services, width, height);
                    var view = shell.Show<OverviewPanel>();
                    ((OverviewPanelViewModel)shell.ViewModel).Apply(snapshot);
                    shell.Host.Relayout();
                    return view;
                });

                var scene = new Scene(data, shell!, panel);
                await UiThread.Run(() => scene.ViewModel.ReloadDoctorCacheAsync(CancellationToken.None));
                UiThread.Run(() => shell!.Host.Relayout());
                return scene;
            }
            catch
            {
                UiThread.Run(() => shell?.Dispose());
                data.Dispose();
                throw;
            }
        }

        public ToggleButton Toggle(OverviewSection section) =>
            VisualTree.Descendants<ToggleButton>(Panel).Single(t => ReferenceEquals(t.DataContext, section));

        /// <summary>Comes back to the Overview after another panel, the way the sidebar does.</summary>
        public void Revisit()
        {
            _ = Shell.Show<AlertsPanel>();
            Panel = Shell.Show<OverviewPanel>();
            Shell.Host.Relayout();
        }

        public void Dispose()
        {
            UiThread.Run(() => Shell.Dispose());
            _data.Dispose();
        }
    }

    /// <summary>True when <paramref name="element"/> is inside one of the four folds (a section's body).</summary>
    private static bool IsFolded(DependencyObject element)
    {
        for (var current = VisualTreeHelper.GetParent(element); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is StackPanel panel &&
                BindingOperations.GetBindingExpression(panel, UIElement.VisibilityProperty)?.ParentBinding.Path.Path is { } path &&
                path.EndsWith("Section.IsExpanded", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static AppSettings Saved(AppServices services) => AppSettingsStore.OpenFresh(services.Settings.FilePath).Current;

    // ---- Defaults ----

    [Fact]
    public async Task On_a_fresh_install_activity_is_open_and_the_other_three_are_closed_and_nothing_is_saved_yet()
    {
        using var scene = await OpenAsync();

        UiThread.Run(() =>
        {
            var vm = scene.ViewModel;
            Assert.Equal(
                new[] { ("Activity", true), ("Health checks and discovered agents", false), ("Configuration", false), ("Observability", false) },
                vm.Sections.Select(s => (s.Title, s.IsExpanded)).ToArray());
            Assert.Equal(
                new[] { "overview.section.activity", "overview.section.doctor", "overview.section.configuration", "overview.section.observability" },
                vm.Sections.Select(s => s.Key).ToArray());

            foreach (var section in vm.Sections)
            {
                Assert.Equal(section.IsExpanded, scene.Toggle(section).IsChecked);
            }

            Assert.Empty(scene.Services.Settings.Current.Disclosure.Expanded);
        });
    }

    // ---- The header ----

    [Fact]
    public async Task Each_header_is_a_keyboard_reachable_toggle_named_by_its_title_that_opens_and_closes_its_fold()
    {
        using var scene = await OpenAsync();

        UiThread.Run(() =>
        {
            var vm = scene.ViewModel;
            foreach (var section in vm.Sections)
            {
                var toggle = scene.Toggle(section);
                Assert.True(toggle.Focusable && toggle.IsTabStop, $"{section.Title} is reachable from the keyboard");
                Assert.NotNull(toggle.FocusVisualStyle);
                Assert.Equal(section.AutomationName, AutomationProperties.GetName(toggle));
                Assert.StartsWith(section.Title, AutomationProperties.GetName(toggle), StringComparison.Ordinal);
                Assert.Equal("Shows or hides this section.", AutomationProperties.GetHelpText(toggle));

                // Through UI Automation, the way a screen reader or a script presses it.
                var before = section.IsExpanded;
                var peer = new ToggleButtonAutomationPeer(toggle);
                ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)).Toggle();
                UiThread.Settle();
                Assert.Equal(!before, section.IsExpanded);
            }

            // Doctor's card is in the Health fold: drawn once it is open.
            scene.Shell.Host.Relayout();
            Assert.True(vm.HealthSection.IsExpanded);
            Assert.True(VisualTree.Descendants<DcCardHeader>(scene.Panel).First(h => Equals(h.Content, "Doctor")).IsVisible);
        });
    }

    // ---- Persistence ----

    [Fact]
    public async Task Opening_or_closing_a_section_is_saved_and_a_restart_reads_it_back()
    {
        using var scene = await OpenAsync();

        UiThread.Run(() =>
        {
            var vm = scene.ViewModel;
            vm.ActivitySection.IsExpanded = false;
            vm.ConfigurationSection.IsExpanded = true;
        });

        var saved = Saved(scene.Services).Disclosure;
        Assert.False(saved.IsExpanded(OverviewPanelViewModel.ActivitySectionKey, true));
        Assert.True(saved.IsExpanded(OverviewPanelViewModel.ConfigurationSectionKey, false));
        Assert.False(saved.Expanded.ContainsKey(OverviewPanelViewModel.HealthSectionKey));

        // The file, as the next start reads it.
        var root = JsonNode.Parse(File.ReadAllText(scene.Services.Settings.FilePath))!.AsObject();
        Assert.False((bool)root["disclosure"]!["overview.section.activity"]!);
        Assert.True((bool)root["disclosure"]!["overview.section.configuration"]!);

        // A new view-model over a fresh read of the store (the app after a restart) starts as it was left.
        UiThread.Run(() =>
        {
            var restarted = new OverviewPanelViewModel(scene.Services);
            Assert.False(restarted.ActivitySection.IsExpanded);
            Assert.False(restarted.HealthSection.IsExpanded);
            Assert.True(restarted.ConfigurationSection.IsExpanded);
            Assert.False(restarted.ObservabilitySection.IsExpanded);
        });
    }

    [Fact]
    public async Task The_sections_and_the_connector_scope_survive_navigating_away_and_back()
    {
        using var scene = await OpenAsync();

        UiThread.Run(() =>
        {
            var vm = scene.ViewModel;
            vm.SetActive(true);
            vm.ActivitySection.IsExpanded = false;
            vm.ObservabilitySection.IsExpanded = true;
            var table = VisualTree.Descendants<ListBox>(scene.Panel).Single(l => AutomationProperties.GetName(l) == "Connectors");
            table.SelectedIndex = 1;
            Assert.Equal("hermes", scene.Services.ConnectorScope.Current);
            vm.SetActive(false);

            scene.Revisit();
            var back = scene.ViewModel;
            back.SetActive(true);
            scene.Shell.Host.Relayout();

            Assert.False(back.ActivitySection.IsExpanded);
            Assert.False(back.HealthSection.IsExpanded);
            Assert.False(back.ConfigurationSection.IsExpanded);
            Assert.True(back.ObservabilitySection.IsExpanded);
            Assert.False(scene.Toggle(back.ActivitySection).IsChecked);
            Assert.True(scene.Toggle(back.ObservabilitySection).IsChecked);

            Assert.Equal("hermes", scene.Services.ConnectorScope.Current);
            Assert.Equal("hermes", back.SelectedConnector?.Name);
            Assert.Equal("Enforcement · hermes", back.EnforcementTitle);
            back.SetActive(false);
        });
    }

    // ---- Nothing urgent is folded away ----

    [Fact]
    public async Task Attention_the_installation_banner_and_the_two_error_bars_are_outside_every_fold()
    {
        using var scene = await OpenAsync();

        UiThread.Run(() =>
        {
            var attention = VisualTree.Descendants<ItemsControl>(scene.Panel).Single(i => AutomationProperties.GetName(i) == "What needs attention");
            Assert.False(IsFolded(attention));

            var banner = VisualTree.Descendants<TextBlock>(scene.Panel)
                .Single(t => BindingOperations.GetBindingExpression(t, TextBlock.TextProperty)?.ParentBinding.Path.Path == "InstallationBanner");
            Assert.False(IsFolded(banner));

            var bars = VisualTree.Descendants<Wpf.Ui.Controls.InfoBar>(scene.Panel).ToList();
            Assert.False(IsFolded(bars.Single(b => b.Title == "Event history is failing")));
            Assert.False(IsFolded(bars.Single(b => b.Title == "Doctor results could not be read")));

            // And every card that is folded is in one of the four folds.
            Assert.True(IsFolded(VisualTree.Descendants<DcCardHeader>(scene.Panel).First(h => Equals(h.Content, "Doctor"))));
            Assert.True(IsFolded(VisualTree.Descendants<DcCardHeader>(scene.Panel).First(h => Equals(h.Content, "Observability destinations"))));
        });
    }

    [Fact]
    public async Task A_failing_event_history_is_on_screen_while_observability_is_closed()
    {
        using var scene = await OpenAsync(health: OverviewScene.Health(eventHistoryFailure: "sqlite_write_failed"));

        UiThread.Run(() =>
        {
            var vm = scene.ViewModel;
            Assert.False(vm.ObservabilitySection.IsExpanded);
            Assert.True(vm.HasEventHistoryFailure);

            var bar = VisualTree.Descendants<Wpf.Ui.Controls.InfoBar>(scene.Panel).Single(b => b.Title == "Event history is failing");
            Assert.True(bar.IsVisible);
            Assert.True(vm.ObservabilitySection.HasWarnings);
            Assert.True(scene.Toggle(vm.ObservabilitySection).IsVisible);
        });
    }

    [Fact]
    public async Task Unreadable_doctor_results_are_on_screen_while_the_health_section_is_closed()
    {
        using var scene = await OpenAsync();
        File.WriteAllText(scene.Data.Temp.File("doctor_cache.json"), "{ not json");
        await UiThread.Run(() => scene.ViewModel.ReloadDoctorCacheAsync(CancellationToken.None));

        UiThread.Run(() =>
        {
            scene.Shell.Host.Relayout();
            var vm = scene.ViewModel;
            Assert.False(vm.HealthSection.IsExpanded);
            Assert.True(vm.DoctorHasReadError);
            Assert.True(VisualTree.Descendants<Wpf.Ui.Controls.InfoBar>(scene.Panel).Single(b => b.Title == "Doctor results could not be read").IsVisible);
            Assert.True(vm.HealthSection.HasWarnings);
        });
    }

    [Fact]
    public async Task A_queued_restart_is_on_screen_with_its_buttons_whatever_the_sections_are()
    {
        using var scene = await OpenAsync();

        UiThread.Run(() =>
        {
            var vm = scene.ViewModel;
            vm.SetActive(true);
            foreach (var section in vm.Sections)
            {
                section.IsExpanded = false;
            }

            Assert.True(scene.Services.RestartQueue.Queue("a saved change"));
            UiThread.Settle();
            scene.Shell.Host.Relayout();

            Assert.Contains(vm.VisibleAttention, row => row.OffersRestart);
            var restart = VisualTree.Descendants<Wpf.Ui.Controls.Button>(scene.Panel).Single(b => b.Content as string == "Restart now…" && b.IsVisible);
            Assert.True(restart.IsVisible);
            Assert.False(IsFolded(restart));
            vm.SetActive(false);
        });
    }

    [Fact]
    public async Task A_closed_section_counts_the_warnings_drawn_inside_it_on_its_header()
    {
        // The scene's doctor cache: one warning check, 17 days old (stale). Tall, so the render shows the whole page.
        using var scene = await OpenAsync(1400, 2600);

        UiThread.Run(() =>
        {
            var vm = scene.ViewModel;
            Assert.False(vm.HealthSection.IsExpanded);
            // The FAIL and WARN tiles (not the capped list) plus the stale result.
            var tiles = vm.DoctorTiles.Where(t => t.Label is "FAIL" or "WARN").Sum(t => int.Parse(t.Value, System.Globalization.NumberStyles.AllowThousands, System.Globalization.CultureInfo.CurrentCulture));
            Assert.Equal(tiles + 1, vm.HealthSection.WarningCount);
            Assert.True(vm.HealthSection.WarningCount >= 2);
            Assert.True(vm.DoctorIsStale);
            Assert.Equal($"{vm.HealthSection.WarningCount} warnings", vm.HealthSection.WarningText);

            var toggle = scene.Toggle(vm.HealthSection);
            Assert.Equal($"Health checks and discovered agents, {vm.HealthSection.WarningText}", AutomationProperties.GetName(toggle));
            var badge = VisualTree.Descendants<TextBlock>(toggle).Single(t => t.Text == vm.HealthSection.WarningText);
            Assert.True(badge.IsVisible);

            RenderTo.Png(scene.Shell.Host, "overview-1400x2600-sections");
        });
    }

    [Fact]
    public async Task The_owners_shape_one_connector_no_doctor_run_and_a_healthy_gateway_shows_no_section_badge()
    {
        // Every destination healthy (the scene's second one is degraded on purpose elsewhere).
        var healthy = System.Text.Json.JsonSerializer.Deserialize<GatewayHealth>(
            OverviewScene.HealthJson(twoConnectors: false).Replace("\"state\":\"degraded\"", "\"state\":\"healthy\"", StringComparison.Ordinal).Replace("\"reason\":\"retrying\"", "\"reason\":\"activated\"", StringComparison.Ordinal),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        using var scene = await OpenAsync(twoConnectors: false, doctorCache: false, health: healthy);

        UiThread.Run(() =>
        {
            var vm = scene.ViewModel;

            // The owner's CLI answers status --json (this test host has none, so a failed read would count): one connector, fail mode as configured.
            vm.ApplyStatus(DefenseClawStatusReader.Parse(
                """{"environment":"windows","deployment_mode":"","connectors":[{"name":"claudecode","friendly":"Claude Code","mode":"observe","fail_mode":{"effective":"open","provenance":"config","configured":"open","desired":"open","runtime":"open","current":true,"drift":[]},"enabled":true,"source":"manual"}],"application_protection":{"enabled":false,"health_state":"disabled"}}"""));
            Assert.All(vm.Sections, s => Assert.Equal(0, s.WarningCount));
            Assert.All(vm.Sections, s => Assert.Equal(s.Title, AutomationProperties.GetName(scene.Toggle(s))));
            foreach (var section in vm.Sections)
            {
                Assert.DoesNotContain(VisualTree.Descendants<Border>(scene.Toggle(section)), b => b.IsVisible && Equals(b.Tag, "Warn"));
            }
        });
    }

    // ---- The palette's Run doctor ----

    [Fact]
    public async Task The_palettes_run_doctor_opens_the_health_section_and_shows_its_button()
    {
        using var scene = await OpenAsync();

        UiThread.Run(() =>
        {
            var vm = scene.ViewModel;
            Assert.False(vm.HealthSection.IsExpanded);

            vm.Accept(new OverviewFocus(OverviewFocus.DoctorSection));
            scene.Shell.Host.Relayout();

            Assert.True(vm.HealthSection.IsExpanded);
            Assert.False(vm.DoctorFocusPending);
            var button = (FrameworkElement)scene.Panel.FindName("DoctorRunButton");
            Assert.True(button.IsVisible);
        });
    }

    // ---- The store's section ----

    [Fact]
    public void The_disclosure_section_reads_booleans_only_and_keeps_keys_it_does_not_know()
    {
        using var temp = new TempDirectory();
        var path = temp.File("settings.json");
        File.WriteAllText(path, "{\"schemaVersion\":1,\"disclosure\":{\"overview.section.doctor\":true,\"overview.section.activity\":\"no\",\"other.page\":false,\"bad\":3}}");

        var store = AppSettingsStore.OpenFresh(path);
        var read = store.Current.Disclosure;
        Assert.True(read.IsExpanded("overview.section.doctor", false));
        Assert.True(read.IsExpanded("overview.section.activity", true));
        Assert.False(read.Expanded.ContainsKey("bad"));

        Assert.True(store.Update(s => s with { Disclosure = s.Disclosure.With("overview.section.activity", false) }));
        Assert.Same(store.Current.Disclosure, store.Current.Disclosure.With("overview.section.activity", false));

        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.False((bool)root["disclosure"]!["overview.section.activity"]!);
        Assert.False((bool)root["disclosure"]!["other.page"]!);
        Assert.True((bool)root["disclosure"]!["overview.section.doctor"]!);
    }

    private static Task<Scene> OpenAsync(int width = 1400, int height = 900, bool twoConnectors = true, bool doctorCache = true, GatewayHealth? health = null) =>
        Scene.OpenAsync(width, height, twoConnectors, doctorCache, health);
}
