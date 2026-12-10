using System.Diagnostics;
using DefenseClaw.Core.Cli;
using DefenseClaw.Core.Paths;
using DefenseClaw.Tests.TestSupport;

namespace DefenseClaw.Tests;

/// <summary>
/// The runner's admission state (CUST-507): an upgrade that begins while a change is still being looked up refuses it before it starts; an upgrade
/// cannot begin under a change already running (<see cref="CliRunner.TryEnterUpgradeRun"/>); the in-app installer, recorded with
/// <see cref="CliRunner.BeginExternalRun"/>, counts for the exit prompt; a timeout that fires as the child finishes keeps its exit code. Children are
/// copies of <c>cmd.exe</c>; every value is synthetic. The interleavings are held open with gates, not timed.
/// </summary>
public sealed class UpgradeAdmissionTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static string CmdPath => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static CliRunner Runner(TempDirectory temp, DefenseClawPaths? paths = null) =>
        new(
            paths ?? new DefenseClawPaths(
                dataDirectory: temp.Path,
                binDirectory: Path.Combine(temp.Path, "no-such-bin"),
                searchPath: Array.Empty<string>()),
            neutralWorkingDirectory: Path.Combine(temp.Path, "cwd"),
            installation: () => InstallationContext.Unmanaged(@"C:\data\.defenseclaw"));

    [Fact]
    public async Task An_upgrade_that_begins_while_a_change_is_being_looked_up_refuses_it_before_it_starts()
    {
        using var temp = new TempDirectory();
        var bin = Path.Combine(temp.Path, "bin");
        Directory.CreateDirectory(bin);
        var cli = Path.Combine(bin, "defenseclaw.exe");
        File.Copy(CmdPath, cli);
        var marker = temp.File("ran.txt");

        // The lookup of the CLI is held open: the change has passed the first check, the upgrade has not begun yet.
        using var asked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var paths = new DefenseClawPaths(
            dataDirectory: temp.Path,
            binDirectory: bin,
            searchPath: Array.Empty<string>(),
            fileExists: p =>
            {
                if (string.Equals(p, cli, StringComparison.OrdinalIgnoreCase))
                {
                    asked.Set();
                    _ = release.Wait(Bound);
                }

                return File.Exists(p);
            });
        var runner = Runner(temp, paths);

        var run = runner.RunAsync(["/c", "echo", "x", ">", marker]);
        Assert.True(asked.Wait(Bound));
        using var scope = runner.EnterUpgradeRun();
        release.Set();
        var invocation = await run;

        Assert.Null(invocation.ExitCode);
        Assert.StartsWith(CliRunner.RefusedPrefix, invocation.FailureReason, StringComparison.Ordinal);
        Assert.Contains(CliRunner.UpgradeInProgressReason, invocation.FailureReason, StringComparison.Ordinal);
        Assert.Contains(invocation.OutputLines, l => l.Text.StartsWith("Refused before it started", StringComparison.Ordinal));
        Assert.False(File.Exists(marker));
        Assert.False(invocation.IsRunning);
    }

    [Fact]
    public async Task An_upgrade_cannot_begin_under_a_change_that_is_running_and_can_once_it_ends()
    {
        using var temp = new TempDirectory();
        var runner = Runner(temp);
        using var started = new ManualResetEventSlim();
        CliInvocation? live = null;
        runner.InvocationStarted += (_, i) => live = i;

        var change = runner.RunExecutableAsync(
            CmdPath,
            ["/c", "ping -n 30 127.0.0.1 >nul"],
            options: CliRunOptions.Default with { OnProcessStarted = started.Set });
        Assert.True(started.Wait(Bound));

        Assert.True(runner.HasStateChangingRun);
        Assert.Null(runner.TryEnterUpgradeRun(out var refusal));
        Assert.Equal(CliRunner.ChangeStillRunningReason, refusal);
        Assert.False(runner.IsUpgradeRunning);

        Assert.True(runner.Cancel(live!, out _));
        _ = await change;

        using var scope = runner.TryEnterUpgradeRun(out refusal);
        Assert.NotNull(scope);
        Assert.Null(refusal);
        Assert.True(runner.IsUpgradeRunning);
    }

    [Fact]
    public void An_upgrade_cannot_begin_while_the_blocker_names_work_outside_the_runner_and_can_once_it_clears()
    {
        using var temp = new TempDirectory();
        var runner = Runner(temp);
        string? outside = "A gateway action is running.";
        runner.UpgradeBlocker = () => outside;

        Assert.Null(runner.TryEnterUpgradeRun(out var refusal));
        Assert.Equal("A gateway action is running.", refusal);
        Assert.False(runner.IsUpgradeRunning);

        // The unconditional entry (a caller that has already decided) is not held back.
        runner.EnterUpgradeRun().Dispose();

        outside = null;
        using var scope = runner.TryEnterUpgradeRun(out refusal);
        Assert.NotNull(scope);
        Assert.Null(refusal);
    }

    [Fact]
    public async Task A_read_running_does_not_hold_an_upgrade_back()
    {
        using var temp = new TempDirectory();
        var fake = Path.Combine(temp.Path, "defenseclaw.exe");
        File.Copy(CmdPath, fake);
        var runner = Runner(temp);
        using var started = new ManualResetEventSlim();
        using var hold = new ManualResetEventSlim();

        // A preview ("--dry-run") is a read; the child is held until the upgrade has been entered.
        var read = Task.Run(() => runner.RunExecutableAsync(
            fake,
            ["/c", "echo", "skill", "list", "--dry-run"],
            options: CliRunOptions.Default with { OnProcessStarted = () => { started.Set(); _ = hold.Wait(Bound); } }));
        Assert.True(started.Wait(Bound));

        Assert.False(read.IsCompleted);
        using var scope = runner.TryEnterUpgradeRun(out var refusal);
        hold.Set();
        _ = await read;

        Assert.NotNull(scope);
        Assert.Null(refusal);
    }

    [Fact]
    public void The_in_app_installer_counts_as_a_run_that_outlives_exit_until_it_is_completed()
    {
        using var temp = new TempDirectory();
        var runner = Runner(temp);

        var installer = runner.BeginExternalRun("powershell.exe", ["-NoProfile", "-File", @"C:\staging\install.ps1", "-Version", "1.0.12"], "note");

        Assert.True(runner.HasShutdownSurvivingRun);
        Assert.False(runner.Cancel(installer, out var reason));
        Assert.Contains("upgrade installer", reason, StringComparison.Ordinal);

        runner.CompleteExternalRun(installer, 0, null, "done");

        Assert.False(runner.HasShutdownSurvivingRun);
        Assert.Equal(0, installer.ExitCode);
        Assert.Contains(installer.OutputLines, l => l.Text == "done");
    }

    /// <summary>A clock whose timers fire only when the test says so: the run's timeout lands exactly where the test puts it.</summary>
    private sealed class HandFiredClock : TimeProvider
    {
        private readonly List<HandTimer> _timers = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new HandTimer(callback, state);
            lock (_timers)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        public void FireAll()
        {
            HandTimer[] timers;
            lock (_timers)
            {
                timers = [.. _timers];
            }

            foreach (var timer in timers)
            {
                timer.Fire();
            }
        }

        private sealed class HandTimer(TimerCallback callback, object? state) : ITimer
        {
            private bool _disposed;

            public void Fire()
            {
                if (!Volatile.Read(ref _disposed))
                {
                    callback(state);
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() => Volatile.Write(ref _disposed, true);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public async Task A_timeout_that_fires_as_the_child_finishes_keeps_the_exit_code()
    {
        using var temp = new TempDirectory();
        var clock = new HandFiredClock();
        var runner = new CliRunner(
            new DefenseClawPaths(dataDirectory: temp.Path, binDirectory: Path.Combine(temp.Path, "no-such-bin"), searchPath: Array.Empty<string>()),
            neutralWorkingDirectory: Path.Combine(temp.Path, "cwd"),
            installation: () => InstallationContext.Unmanaged(@"C:\data\.defenseclaw"),
            timeProvider: clock);
        CliInvocation? live = null;
        runner.InvocationStarted += (_, i) => live = i;

        // The start callback holds the run until the child has exited on its own, then fires the run's timeout by hand: the supervisor sees a
        // cancelled token over a process that has already finished. No real timer is involved, so a loaded machine cannot reorder it.
        var options = CliRunOptions.Default with
        {
            Timeout = TimeSpan.FromMinutes(5),
            OnProcessStarted = () =>
            {
                try
                {
                    using var child = Process.GetProcessById(live!.ProcessId!.Value);
                    _ = child.WaitForExit(Bound);
                }
                catch (ArgumentException)
                {
                    // Already gone.
                }

                clock.FireAll();
            },
        };

        var invocation = await runner.RunExecutableAsync(CmdPath, ["/c", "exit", "5"], options: options);

        Assert.Equal(5, invocation.ExitCode);
        Assert.Null(invocation.FailureReason);
    }
}
