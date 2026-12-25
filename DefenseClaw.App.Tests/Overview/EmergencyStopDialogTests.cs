using System.Windows;
using System.Windows.Automation;
using DefenseClaw.App.Services;
using DefenseClaw.App.Services.Appearance;
using DefenseClaw.App.Tests.Appearance;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.App.Views.Panels;
using DefenseClaw.Core.Cli;
using DefenseClaw.Core.EmergencyStops;
using DefenseClaw.Core.Install;

namespace DefenseClaw.App.Tests.Overview;

/// <summary>
/// The Emergency Stop dialog and the Overview's row while the gateway is down (runtime 1.0.14, CUST-539 and CUST-541). The state and every command are
/// synthetic: no process starts and no stop is ever started. Pictures are written only when <c>DC_RENDER_DIR</c> names a folder.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class EmergencyStopDialogTests : IDisposable
{
    private const string Yaml = "guardrail:\n  connectors:\n    codex:\n      mode: action\n    claudecode:\n      mode: observe\n";

    private static readonly EmergencyStopStatus None = new(false, false, string.Empty, 0, true, []);

    private static readonly EmergencyStopStatus Active = new(true, false, string.Empty, 2, true,
    [
        new("es-one", "deny", "every agent", "Suspicious uploads", null),
        new("es-two", "contain", "codex", string.Empty, DateTimeOffset.UtcNow.AddHours(1)),
    ]);

    private static readonly EmergencyStopStatus Damaged = new(true, true, "state.json is not valid", 0, true, []);

    private readonly TempDirectory _temp = new();
    private readonly List<IReadOnlyList<string>> _ran = [];
    private AppServices? _services;
    private EmergencyStopReading _reading = new(None, null);
    private int _reads;

    public void Dispose()
    {
        _services?.Dispose();
        _temp.Dispose();
    }

    private async Task<AppServices> ServicesAsync(string version = "1.0.14", string yaml = Yaml)
    {
        _services = TestServices.Create(_temp, yaml, runtimeProbeRunner: FirstRun.FirstRunFailModeTests.Versioned(version));
        _ = await _services.Runtime.RefreshAsync();
        _services.EmergencyStops.Fetch = () =>
        {
            _reads++;
            return Task.FromResult(_reading);
        };
        return _services;
    }

    private EmergencyStopViewModel Opened(AppServices services)
    {
        var vm = new EmergencyStopViewModel(services);
        vm.Review.RunStep = (executable, argv, _) =>
        {
            _ran.Add(argv.ToArray());
            var done = InvocationFactory.CreateFor(executable, argv.ToArray());
            InvocationFactory.Finish(done, 0);
            return Task.FromResult(done);
        };
        vm.Open();
        UiThread.WaitFor(() => !vm.IsReading && _reads > 0, "the state to be read");
        return vm;
    }

    private static string[] Argv(EmergencyStopViewModel vm) => Assert.Single(vm.Review.CommandReview!.Steps).Argv.ToArray();

    private static GatewaySnapshot Stopped() => new()
    {
        State = AppGatewayState.GatewayStopped,
        Detail = "stopped",
        PolledAt = DateTimeOffset.UtcNow,
    };

    // ------------------------------------------------------------------ the dialog

    [Fact]
    public async Task Starting_a_stop_is_a_destructive_review_that_runs_only_when_confirmed()
    {
        var services = await ServicesAsync();
        UiThread.Run(() =>
        {
            var vm = Opened(services);
            Assert.Equal("No stop is active", vm.StateText);
            Assert.True(vm.StartCommand.CanExecute(null));
            Assert.False(vm.ReleaseAllCommand.CanExecute(null));
            Assert.False(vm.ResetCommand.CanExecute(null));

            vm.StartCommand.Execute(null);

            Assert.Equal(["emergency-stop", "engage", "--mode=deny"], Argv(vm));
            Assert.Equal(CommandTier.Destructive, vm.Review.CommandReview!.Tier);
            Assert.Contains("every agent on this computer, including any you are using now", vm.Review.CommandReview.Summary, StringComparison.Ordinal);
            Assert.Empty(_ran);

            _reading = new EmergencyStopReading(Active, null);
            var before = _reads;
            vm.Review.ConfirmCommand.Execute(null);
            UiThread.WaitFor(() => _reads > before && vm.IsEngaged, "the state to be read again");

            _ = Assert.Single(_ran);
            Assert.Equal(2, vm.Stops.Count);
        });
    }

    [Fact]
    public async Task Chosen_agents_a_time_limit_and_a_reason_are_in_the_command_and_nobody_chosen_is_not_everybody()
    {
        var services = await ServicesAsync();
        UiThread.Run(() =>
        {
            var vm = Opened(services);
            Assert.Equal(["claudecode", "codex"], vm.Agents.Select(static a => a.Name));

            vm.CoversChosenAgents = true;
            Assert.False(vm.StartCommand.CanExecute(null));
            Assert.Equal("Choose at least one agent.", vm.StartTip);

            vm.Agents[1].IsChosen = true;
            vm.Duration = vm.Durations[1];
            vm.Reason = "drill";
            vm.StartCommand.Execute(null);

            Assert.Equal(["emergency-stop", "engage", "--mode=deny", "--connector=codex", "--ttl=15m", "--reason=drill"], Argv(vm));
        });
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public async Task The_modes_that_touch_agent_programs_need_a_tick(int mode, bool needsTick)
    {
        var services = await ServicesAsync();
        UiThread.Run(() =>
        {
            var vm = Opened(services);
            vm.Mode = vm.Modes[mode];
            vm.StartCommand.Execute(null);

            Assert.Equal(needsTick, vm.Review.RequiresAcknowledgement);
            Assert.Equal(!needsTick, vm.Review.ConfirmCommand.CanExecute(null));
            vm.Review.IsAcknowledged = true;
            Assert.True(vm.Review.ConfirmCommand.CanExecute(null));
        });
    }

    [Fact]
    public async Task A_reason_the_cli_would_rewrite_opens_no_review()
    {
        var services = await ServicesAsync();
        UiThread.Run(() =>
        {
            var vm = Opened(services);
            vm.Reason = "stopped by %USERNAME%";
            vm.StartCommand.Execute(null);

            Assert.False(vm.Review.IsOpen);
            Assert.True(vm.HasFormProblem);
            vm.Reason = "stopped by hand";
            Assert.False(vm.HasFormProblem);
        });
    }

    [Fact]
    public async Task One_stop_or_all_can_be_released()
    {
        _reading = new EmergencyStopReading(Active, null);
        var services = await ServicesAsync();
        UiThread.Run(() =>
        {
            var vm = Opened(services);
            Assert.Equal("2 stops are active", vm.StateText);
            Assert.Contains("Suspicious uploads", vm.Stops[0].Detail, StringComparison.Ordinal);

            vm.ReleaseCommand.Execute(vm.Stops[1]);
            Assert.Equal(["emergency-stop", "release", "--id=es-two"], Argv(vm));
            Assert.True(vm.HandleEscape());
            Assert.True(vm.IsOpen);

            vm.ReleaseAllCommand.Execute(null);
            Assert.Equal(["emergency-stop", "release", "--all"], Argv(vm));
        });
    }

    [Fact]
    public async Task A_damaged_state_offers_the_reset_and_an_unread_one_still_offers_a_release()
    {
        _reading = new EmergencyStopReading(Damaged, null);
        var services = await ServicesAsync();
        UiThread.Run(() =>
        {
            var vm = Opened(services);
            Assert.Equal("Saved state is damaged", vm.StateText);
            Assert.False(vm.ReleaseAllCommand.CanExecute(null));
            vm.ResetCommand.Execute(null);
            Assert.Equal(["emergency-stop", "release", "--all", "--reset-store"], Argv(vm));
            Assert.Equal(CommandTier.Destructive, vm.Review.CommandReview!.Tier);
            _ = vm.HandleEscape();

            _reading = new EmergencyStopReading(null, "timed out");
            vm.RefreshCommand.Execute(null);
            UiThread.WaitFor(() => vm.StateText == "Could not check", "the failed read");
            Assert.Contains("A stop may be active", vm.StateDetail, StringComparison.Ordinal);
            Assert.True(vm.ReleaseAllCommand.CanExecute(null));
            Assert.True(vm.StartCommand.CanExecute(null));
            Assert.False(vm.ResetCommand.CanExecute(null));
        });
    }

    [Fact]
    public async Task Turned_off_in_config_blocks_starting_but_not_releasing()
    {
        _reading = new EmergencyStopReading(Active, null);
        var services = await ServicesAsync(yaml: Yaml + "emergency_stop:\n  enabled: false\n");
        UiThread.Run(() =>
        {
            var vm = Opened(services);
            Assert.False(vm.StartCommand.CanExecute(null));
            Assert.Contains("emergency_stop.enabled: false", vm.StartTip, StringComparison.Ordinal);
            Assert.True(vm.ReleaseAllCommand.CanExecute(null));
        });
    }

    [Fact]
    public async Task A_managed_installation_shows_the_state_and_changes_nothing()
    {
        _reading = new EmergencyStopReading(Active, null);
        var services = await ServicesAsync();
        services.Installation.Replace(TestInstallations.Managed(_temp.Path));
        UiThread.Run(() =>
        {
            var vm = Opened(services);
            Assert.Equal("2 stops are active", vm.StateText);
            Assert.True(vm.IsBlocked);
            Assert.False(vm.StartCommand.CanExecute(null));
            Assert.False(vm.ReleaseAllCommand.CanExecute(null));
            Assert.False(vm.ReleaseCommand.CanExecute(vm.Stops[0]));
        });
    }

    [Fact]
    public async Task An_older_runtime_is_never_asked_and_has_no_button()
    {
        var services = await ServicesAsync("1.0.13");
        UiThread.Run(() =>
        {
            var overview = new OverviewPanelViewModel(services);
            overview.Apply(Stopped());
            Assert.False(overview.ShowEmergencyStop);

            overview.EmergencyStop.Open();
            Assert.True(overview.EmergencyStop.IsBlocked);
            Assert.False(overview.EmergencyStop.StartCommand.CanExecute(null));
            Assert.Equal(0, _reads);
        });
    }

    // ------------------------------------------------------------------ the Overview while the gateway is down

    [Fact]
    public async Task With_the_gateway_down_the_saved_state_makes_the_row_and_its_button_opens_the_dialog()
    {
        _reading = new EmergencyStopReading(Active with { GatewayReachable = false }, null);
        var services = await ServicesAsync();
        _ = await services.EmergencyStops.ReadAsync();
        UiThread.Run(() =>
        {
            var vm = new OverviewPanelViewModel(services);
            vm.Apply(Stopped());

            var row = vm.Attention[0];
            Assert.Equal("Emergency Stop is active (2 stops)", row.Title);
            Assert.Contains("It covers every agent; codex.", row.Detail, StringComparison.Ordinal);
            Assert.Contains("starting the gateway does not clear it", row.Detail, StringComparison.Ordinal);

            vm.Accept(new OverviewFocus(OverviewFocus.EmergencyStopSection));
            Assert.True(vm.EmergencyStop.IsOpen);
        });
    }

    [Fact]
    public async Task A_failed_read_says_so_and_an_unread_or_quiet_state_adds_nothing()
    {
        var services = await ServicesAsync();
        UiThread.Run(() =>
        {
            var vm = new OverviewPanelViewModel(services);
            vm.Apply(Stopped());
            Assert.DoesNotContain(vm.Attention, static r => r.Title.Contains("Emergency Stop", StringComparison.Ordinal));
        });

        _ = await services.EmergencyStops.ReadAsync();
        UiThread.Run(() =>
        {
            var vm = new OverviewPanelViewModel(services);
            vm.Apply(Stopped());
            Assert.DoesNotContain(vm.Attention, static r => r.Title.Contains("Emergency Stop", StringComparison.Ordinal));
        });

        _reading = new EmergencyStopReading(null, "timed out");
        _ = await services.EmergencyStops.ReadAsync();
        UiThread.Run(() =>
        {
            var vm = new OverviewPanelViewModel(services);
            vm.Apply(Stopped());
            var row = Assert.Single(vm.Attention, static r => r.Title.Contains("Emergency Stop", StringComparison.Ordinal));
            Assert.Equal(OverviewPanelViewModel.EmergencyStopUncheckedTitle, row.Title);
            Assert.Contains("timed out", row.Detail, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task The_service_asks_at_most_once_a_minute_and_a_command_that_fails_is_a_problem()
    {
        var services = await ServicesAsync();
        services.EmergencyStops.Request();
        services.EmergencyStops.Request();
        UiThread.Run(() => UiThread.WaitFor(() => services.EmergencyStops.Current is not null, "the read"));
        Assert.Equal(1, _reads);

        services.EmergencyStops.Forget();
        Assert.Null(services.EmergencyStops.Current);

        services.EmergencyStops.Fetch = () => throw new InvalidOperationException("no such file");
        Assert.Equal("no such file", (await services.EmergencyStops.ReadAsync()).Problem);

        var failed = InvocationFactory.Create(retainFullOutput: true, "emergency-stop", "status");
        InvocationFactory.Append(failed, "Error: access denied", CliStream.StandardError);
        InvocationFactory.Finish(failed, 1);
        Assert.Equal(new EmergencyStopReading(null, "Error: access denied"), EmergencyStopStatusService.Interpret(failed));
    }

    // ------------------------------------------------------------------ as drawn

    [Theory]
    [InlineData("Cisco", "Light")]
    [InlineData("Linear", "Dark")]
    public async Task The_open_dialog_lists_the_stops_and_names_each_release_button(string styleName, string modeName)
    {
        _reading = new EmergencyStopReading(Active, null);
        var services = await ServicesAsync();
        using var appearance = new AppearanceFixture(new AppearanceSettings(Enum.Parse<AppearanceStyle>(styleName), Enum.Parse<AppearanceMode>(modeName)));

        UiThread.Run(() =>
        {
            var vm = Opened(services);
            vm.CoversChosenAgents = true;
            var dialog = new EmergencyStopDialog { DataContext = vm };
            using var host = new OffscreenHost(dialog, 940, 900);
            host.Relayout();

            var names = VisualTree.Descendants<DependencyObject>(dialog).Select(AutomationProperties.GetName).ToList();
            Assert.Contains("Release the stop that covers every agent", names);
            Assert.Contains("Release the stop that covers codex", names);
            Assert.Contains(VisualTree.Descendants<Wpf.Ui.Controls.Button>(dialog), static b => b.IsVisible && b.Content?.ToString() == "Start stop…");
            RenderTo.Png(host, $"cust541-emergency-stop-{styleName}-{modeName}");
        });
    }
}
