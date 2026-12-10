using DefenseClaw.App.Services;
using DefenseClaw.App.Services.Settings;
using DefenseClaw.App.Tests.GatewayAdmin;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.Core.Cli;
using DefenseClaw.Core.Install;

namespace DefenseClaw.App.Tests.Shell;

/// <summary>
/// One gateway-action state for the whole app (CUST-507): the shell's start, stop and restart, the automatic start and an Activity Rerun of a
/// gateway verb all go through <see cref="GatewayLifecycle.TryBegin"/>, so none of them runs beside another, and a Rerun with administrator mode on
/// takes the lifecycle's elevated path. Runners, reviews and polls are fakes; nothing starts.
/// </summary>
public sealed class GatewayActionStateTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly List<string[]> _lifecycleRuns = new();
    private readonly List<string> _lifecycleReviews = new();
    private readonly List<GatewayLifecycleNotice> _notices = new();
    private readonly List<IReadOnlyList<string>> _autoRuns = new();
    private readonly List<IDisposable> _disposables = new();
    private GatewaySnapshot _snapshot = Stopped();

    public void Dispose()
    {
        foreach (var d in _disposables)
        {
            d.Dispose();
        }

        _temp.Dispose();
    }

    private static GatewaySnapshot Stopped() => new()
    {
        State = AppGatewayState.GatewayStopped,
        HealthStatus = DefenseClaw.Core.Gateway.GatewayStatus.Unreachable,
        PortRefused = true,
        Install = InstallState.GatewayStopped,
    };

    private GatewayLifecycle Lifecycle(Func<GatewayAction, bool>? confirm = null, IGatewayAdministrator? administrator = null)
    {
        var lifecycle = new GatewayLifecycle(
            () => _snapshot,
            new InstallationGuard(TestInstallations.UserDefault()),
            argv =>
            {
                lock (_lifecycleRuns)
                {
                    _lifecycleRuns.Add(argv.ToArray());
                }

                var invocation = InvocationFactory.CreateFor(GatewayControl.Executable, argv.ToArray());
                InvocationFactory.Finish(invocation, 0);
                return Task.FromResult(invocation);
            },
            () => Task.CompletedTask,
            () => { },
            administrator)
        {
            Confirmer = (_, action) =>
            {
                _lifecycleReviews.Add(GatewayControl.CommandText(action));
                return confirm?.Invoke(action) ?? true;
            },
            ReviewConfirmer = (_, review) =>
            {
                _lifecycleReviews.Add(review.Title);
                return false;
            },
        };
        lifecycle.Notice += (_, n) => _notices.Add(n);
        return lifecycle;
    }

    private GatewayAutoStart AutoStart(
        GatewayLifecycle lifecycle,
        Func<Task<CliInvocation>> run,
        FakeSnapshotSource? source = null,
        Action<Action>? subscribeActionEnded = null)
    {
        var settings = AppSettingsStore.OpenFresh(_temp.File("settings-" + Guid.NewGuid().ToString("N") + ".json"));
        Assert.True(settings.Update(s => s with { Startup = s.Startup with { GatewayAutoStart = true } }));
        var service = new GatewayAutoStart(
            settings,
            source ?? new FakeSnapshotSource(),
            (argv, _) =>
            {
                lock (_autoRuns)
                {
                    _autoRuns.Add(argv.ToArray());
                }

                return run();
            },
            () => true,
            post: action => action(),
            claim: () => lifecycle.TryBegin(GatewayAction.Start, GatewayActionSource.AutoStart),
            actionBusy: subscribeActionEnded is null ? null : () => lifecycle.IsRunning,
            subscribeActionEnded: subscribeActionEnded);
        _disposables.Add(service);
        return service;
    }

    private static CliInvocation Exited(int code)
    {
        var invocation = InvocationFactory.CreateFor(GatewayControl.Executable, new[] { "start" });
        InvocationFactory.Finish(invocation, code);
        return invocation;
    }

    private static void WaitUntil(Func<bool> condition, string what)
    {
        Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(30)), "timed out waiting for " + what);
    }

    private int AutoRunCount
    {
        get
        {
            lock (_autoRuns)
            {
                return _autoRuns.Count;
            }
        }
    }

    // ------------------------------------------------------------------ the lifecycle and the automatic start

    [Fact]
    public async Task The_automatic_start_holds_the_shared_state_so_a_stop_pressed_meanwhile_does_not_run_beside_it()
    {
        var lifecycle = Lifecycle();
        var gate = new TaskCompletionSource<CliInvocation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auto = AutoStart(lifecycle, () => gate.Task);

        auto.Consider(Stopped());
        WaitUntil(() => AutoRunCount == 1, "the automatic start to run");
        _snapshot = new GatewaySnapshot { State = AppGatewayState.Running, Install = InstallState.Running };

        Assert.True(lifecycle.IsRunning);
        Assert.Equal(GatewayActionSource.AutoStart, lifecycle.ActionState.Source);
        Assert.Equal(GatewayActionPhase.Running, lifecycle.ActionState.Phase);

        await lifecycle.RunAsync(GatewayAction.Stop);

        Assert.Empty(_lifecycleReviews);
        Assert.Empty(_lifecycleRuns);
        Assert.Equal(GatewayLifecycle.BusyText, Assert.Single(_notices).Message);

        gate.SetResult(Exited(0));
        WaitUntil(() => !lifecycle.IsRunning, "the automatic start to end");
        Assert.Equal(GatewayAutoStartOutcome.Started, auto.LastOutcome);

        // Idle again: the operator's stop now goes through.
        await lifecycle.RunAsync(GatewayAction.Stop);
        Assert.Equal(new[] { "stop" }, Assert.Single(_lifecycleRuns));
    }

    [Fact]
    public async Task The_automatic_start_does_not_run_while_the_operator_reviews_a_gateway_action()
    {
        GatewayAutoStart? auto = null;
        var lifecycle = Lifecycle(confirm: _ =>
        {
            // The review is open: the automatic start decides now.
            auto!.Consider(Stopped());
            WaitUntil(() => auto.LastReason.StartsWith("Another gateway", StringComparison.Ordinal), "the automatic start to stand aside");
            return false;
        });
        auto = AutoStart(lifecycle, () => Task.FromResult(Exited(0)));

        await lifecycle.RunAsync(GatewayAction.Start);

        Assert.Equal(0, AutoRunCount);
        Assert.Equal(GatewayAutoStartOutcome.None, auto.LastOutcome);
        Assert.False(lifecycle.IsRunning);
    }

    [Fact]
    public async Task An_automatic_start_that_stood_aside_for_a_declined_review_decides_once_more_when_the_state_is_idle()
    {
        GatewayAutoStart? auto = null;
        Action? ended = null;
        var source = new FakeSnapshotSource();
        var lifecycle = Lifecycle(confirm: _ =>
        {
            source.Current = Stopped();
            auto!.Consider(Stopped());
            WaitUntil(() => auto.LastReason == GatewayAutoStart.BusyWaitText, "the automatic start to wait");
            return false;
        });
        auto = AutoStart(lifecycle, () => Task.FromResult(Exited(0)), source, callback => ended = callback);
        auto.Start();

        await lifecycle.RunAsync(GatewayAction.Start);
        Assert.Equal(0, AutoRunCount);

        // The lifecycle announces that the action ended (OfferChanged).
        ended!();

        WaitUntil(() => auto.LastOutcome == GatewayAutoStartOutcome.Started, "the automatic start to run");
        Assert.Equal(1, AutoRunCount);
        Assert.False(lifecycle.IsRunning);

        // Decided; nothing decides again.
        ended();
        auto.Consider(Stopped());
        Assert.Equal(1, AutoRunCount);
    }

    [Fact]
    public async Task An_automatic_start_that_stood_aside_for_the_operators_own_start_does_not_run_once_the_gateway_is_up()
    {
        GatewayAutoStart? auto = null;
        Action? ended = null;
        var source = new FakeSnapshotSource();
        var lifecycle = Lifecycle(confirm: _ =>
        {
            source.Current = Stopped();
            auto!.Consider(Stopped());
            WaitUntil(() => auto.LastReason == GatewayAutoStart.BusyWaitText, "the automatic start to wait");

            // The operator's start runs and the monitor then sees the gateway up.
            source.Current = new GatewaySnapshot { State = AppGatewayState.Running, Install = InstallState.Running };
            return true;
        });
        auto = AutoStart(lifecycle, () => Task.FromResult(Exited(0)), source, callback => ended = callback);
        auto.Start();

        await lifecycle.RunAsync(GatewayAction.Start);
        ended!();

        WaitUntil(() => auto.LastReason.StartsWith("The gateway is not stopped", StringComparison.Ordinal), "the second decision");
        Assert.Equal(0, AutoRunCount);
        Assert.Equal(GatewayAutoStartOutcome.None, auto.LastOutcome);
        Assert.Equal(new[] { "start" }, Assert.Single(_lifecycleRuns));
    }

    [Fact]
    public void A_claim_that_is_no_longer_current_changes_nothing()
    {
        var lifecycle = Lifecycle();
        var first = lifecycle.TryBegin(GatewayAction.Start, GatewayActionSource.Shell)!;
        Assert.Null(lifecycle.TryBegin(GatewayAction.Stop, GatewayActionSource.Rerun));

        first.Dispose();
        var second = lifecycle.TryBegin(GatewayAction.Stop, GatewayActionSource.Rerun)!;
        first.Dispose();
        first.Advance(GatewayActionPhase.Verifying);

        Assert.Equal(new GatewayActionState(GatewayActionPhase.Reviewing, GatewayAction.Stop, GatewayActionSource.Rerun), lifecycle.ActionState);
        second.Dispose();
        Assert.Equal(GatewayActionState.Idle, lifecycle.ActionState);
    }

    // ------------------------------------------------------------------ Activity Rerun

    private (AppServices Services, CommandRerun Rerun, List<string[]> Ran, List<CommandReview> Reviews) Rerun(Action<AppServices, CommandRerun>? configure = null)
    {
        var services = TestServices.Create(_temp);
        _disposables.Add(services);
        var ran = new List<string[]>();
        var reviews = new List<CommandReview>();
        var rerun = new CommandRerun(services, owner: () => null)
        {
            Confirmer = review =>
            {
                reviews.Add(review);
                return true;
            },
            Runner = (tool, argv, _) =>
            {
                ran.Add(argv.ToArray());
                var again = InvocationFactory.CreateFor(tool, argv.ToArray());
                InvocationFactory.Finish(again, 0);
                return Task.FromResult(again);
            },
            RefreshGateway = () => Task.CompletedTask,
            CheckStartHeld = (_, _) => Task.CompletedTask,
        };
        configure?.Invoke(services, rerun);
        return (services, rerun, ran, reviews);
    }

    private static CliInvocation Finished(params string[] argv)
    {
        var invocation = InvocationFactory.CreateFor(GatewayControl.Executable, argv);
        InvocationFactory.Finish(invocation, 0);
        return invocation;
    }

    [Fact]
    public async Task A_rerun_of_a_gateway_verb_waits_for_another_gateway_action_and_runs_nothing()
    {
        var (services, rerun, ran, reviews) = Rerun();
        using var held = services.GatewayLifecycle.TryBegin(GatewayAction.Start, GatewayActionSource.AutoStart);
        Assert.NotNull(held);

        var message = await rerun.RunAsync(Finished("restart"));

        Assert.Equal(GatewayLifecycle.BusyText, message);
        Assert.Empty(reviews);
        Assert.Empty(ran);
    }

    [Fact]
    public async Task A_rerun_holds_the_shared_state_from_its_review_to_its_end()
    {
        var phases = new List<GatewayActionState>();
        var (services, rerun, _, _) = Rerun();
        var lifecycle = services.GatewayLifecycle;
        rerun.Confirmer = _ =>
        {
            phases.Add(lifecycle.ActionState);
            return true;
        };
        rerun.Runner = (tool, argv, _) =>
        {
            phases.Add(lifecycle.ActionState);
            var again = InvocationFactory.CreateFor(tool, argv.ToArray());
            InvocationFactory.Finish(again, 0);
            return Task.FromResult(again);
        };

        _ = await rerun.RunAsync(Finished("stop"));

        Assert.Equal(
            new[]
            {
                new GatewayActionState(GatewayActionPhase.Reviewing, GatewayAction.Stop, GatewayActionSource.Rerun),
                new GatewayActionState(GatewayActionPhase.Running, GatewayAction.Stop, GatewayActionSource.Rerun),
            },
            phases);
        Assert.False(lifecycle.IsRunning);
    }

    [Fact]
    public async Task A_rerun_of_another_gateway_verb_does_not_take_the_shared_state()
    {
        var (services, rerun, ran, _) = Rerun();
        using var held = services.GatewayLifecycle.TryBegin(GatewayAction.Start, GatewayActionSource.Shell);

        _ = await rerun.RunAsync(Finished("watchdog", "stop"));

        Assert.Single(ran);
    }

    [Fact]
    public async Task With_administrator_mode_on_a_rerun_of_a_start_goes_the_lifecycles_elevated_way()
    {
        var rig = new AdminRig { ModeOn = true };
        _ = await rig.Service.RefreshAsync();
        Assert.True(rig.Service.IsActive);
        var lifecycle = Lifecycle(administrator: rig.Service);
        var (_, rerun, ran, reviews) = Rerun((services, _) => services.GatewayLifecycle = lifecycle);

        var message = await rerun.RunAsync(Finished("start"));

        Assert.Equal(string.Empty, message);
        Assert.Empty(reviews);
        Assert.Empty(ran);
        Assert.Empty(_lifecycleRuns);
        _ = Assert.Single(_lifecycleReviews);
        Assert.Empty(rig.Elevator.Requests);
    }
}
