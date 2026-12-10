using DefenseClaw.Core.Paths;
using DefenseClaw.Core.Runtime;
using DefenseClaw.Tests.TestSupport;

namespace DefenseClaw.Tests;

/// <summary>
/// The pinned CLI as one state with a source (CUST-507): a managed layout's own CLI is not replaced by the operator's setting (blank or not); a pin
/// change cannot be overtaken by a scan that publishes the old answer; a PATH refresh whose registry read failed is tried again. Paths are synthetic.
/// </summary>
public sealed class CliPinTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private const string FakeBin = @"C:\fake\Programs\DefenseClaw\bin";
    private const string FakePathEntry = @"C:\fake\on-path";
    private const string Chosen = @"D:\tools\dc\defenseclaw.exe";

    [Fact]
    public void A_blank_user_setting_at_start_keeps_the_managed_layouts_own_cli()
    {
        var managed = new InstallationMachine().WithSecureClientLayout().Resolve();
        var paths = RuntimeEnvironment.CreatePaths(RuntimeSelection.Installed, managed);

        // What AppServices does at start for the default runtime, with nothing set in Settings.
        paths.SetCliPathOverride(null);

        Assert.Equal(managed.Layout!.CliPath, paths.CliPathOverride);
        Assert.Equal(CliPathOverrideSource.Managed, paths.CliPathOverrideSource);
        Assert.Null(paths.CliPathOverrideRefusal);
    }

    [Fact]
    public void A_user_setting_does_not_replace_the_managed_pin_and_says_why()
    {
        var managed = new InstallationMachine().WithSecureClientLayout().Resolve();
        var paths = RuntimeEnvironment.CreatePaths(RuntimeSelection.Installed, managed);
        var refused = new List<string>();
        paths.CliPathOverrideRefused += (_, e) => refused.Add(e.Reason);

        paths.SetCliPathOverride(Chosen);

        Assert.Equal(managed.Layout!.CliPath, paths.CliPathOverride);
        Assert.Equal(DefenseClawPaths.PinnedCliRefusal, paths.CliPathOverrideRefusal);
        Assert.Equal(new[] { DefenseClawPaths.PinnedCliRefusal }, refused);
    }

    [Fact]
    public void A_runtime_chosen_under_advanced_keeps_its_cli_against_a_user_setting()
    {
        var paths = RuntimeEnvironment.CreatePaths(RuntimeSelection.ForCli(@"D:\dev\dc\defenseclaw.exe", @"D:\dev\dc\home", "http://127.0.0.1:18972"));

        paths.SetCliPathOverride(Chosen);
        paths.SetCliPathOverride(null);

        Assert.Equal(@"D:\dev\dc\defenseclaw.exe", paths.CliPathOverride);
        Assert.Equal(CliPathOverrideSource.Runtime, paths.CliPathOverrideSource);
    }

    [Fact]
    public void A_pinned_cli_that_fails_the_check_is_not_used_and_the_user_setting_still_does_not_take_over()
    {
        // A runtime's own CLI on a network share: the syntax check refuses it (CUST-507 review L4).
        const string Share = @"\\server\share\dc\defenseclaw.exe";
        var paths = RuntimeEnvironment.CreatePaths(RuntimeSelection.ForCli(Share, @"D:\dev\dc\home", "http://127.0.0.1:18972"));

        // Raised before anyone listened: kept for the app to report.
        var refusedPin = paths.CliPinRefusal;
        Assert.NotNull(refusedPin);
        Assert.Equal(Share, refusedPin!.Path);
        Assert.Null(paths.CliPathOverride);

        var refused = new List<string>();
        paths.CliPathOverrideRefused += (_, e) => refused.Add(e.Reason);
        paths.SetCliPathOverride(Chosen);

        Assert.Null(paths.CliPathOverride);
        Assert.Equal(DefenseClawPaths.PinnedCliRefusal, paths.CliPathOverrideRefusal);
        Assert.Equal(new[] { DefenseClawPaths.PinnedCliRefusal }, refused);
        Assert.NotEqual(CliPathOverrideSource.User, paths.CliPathOverrideSource);
    }

    [Fact]
    public void A_usable_pin_leaves_no_pin_refusal()
    {
        var paths = RuntimeEnvironment.CreatePaths(RuntimeSelection.ForCli(@"D:\dev\dc\defenseclaw.exe", @"D:\dev\dc\home", "http://127.0.0.1:18972"));

        Assert.Null(paths.CliPinRefusal);
    }

    [Fact]
    public void The_user_setting_still_works_without_a_pin()
    {
        var paths = new DefenseClawPaths(binDirectory: FakeBin, searchPath: new[] { FakePathEntry }, fileExists: p => p == Chosen);

        paths.SetCliPathOverride(Chosen);
        Assert.Equal(CliPathOverrideSource.User, paths.CliPathOverrideSource);
        Assert.Equal(Chosen, paths.CliPath);

        paths.SetCliPathOverride(" ");
        Assert.Equal(CliPathOverrideSource.None, paths.CliPathOverrideSource);
        Assert.Null(paths.CliPathOverride);
    }

    /// <summary>Blocks the first timestamp read after the armed probe: in a scan that has just found its file, that is the publish.</summary>
    private sealed class PublishGateClock : TimeProvider
    {
        private int _armed;

        public ManualResetEventSlim AtPublish { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public override long GetTimestamp()
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                AtPublish.Set();
                _ = Release.Wait(Bound);
            }

            return 0;
        }
    }

    [Fact]
    public async Task A_pin_set_while_a_scan_publishes_is_not_overtaken_by_the_old_answer()
    {
        var onPath = Path.Combine(FakePathEntry, "defenseclaw.exe");
        var clock = new PublishGateClock();
        var paths = new DefenseClawPaths(
            binDirectory: FakeBin,
            searchPath: new[] { FakePathEntry },
            fileExists: p =>
            {
                if (p == onPath)
                {
                    clock.Arm();
                    return true;
                }

                return p == Chosen;
            },
            timeProvider: clock);

        // The scan has found the PATH copy and is about to remember it.
        var scan = Task.Run(() => paths.FindExecutable("defenseclaw"));
        Assert.True(clock.AtPublish.Wait(Bound));

        // The operator's choice lands now. It either finishes (and the scan then publishes after it) or waits for the publish to end.
        var set = new Thread(() => paths.SetCliPathOverride(Chosen)) { IsBackground = true };
        set.Start();
        Assert.True(SpinWait.SpinUntil(() => !set.IsAlive || (set.ThreadState & ThreadState.WaitSleepJoin) != 0, Bound));

        clock.Release.Set();
        Assert.True(set.Join(Bound));
        _ = await scan.WaitAsync(Bound);

        Assert.Equal(Chosen, paths.FindExecutable("defenseclaw"));
        Assert.True(paths.TryGetKnownExecutable("defenseclaw", out var known));
        Assert.Equal(Chosen, known);
    }

    [Fact]
    public void A_path_refresh_whose_registry_read_failed_is_tried_again_on_the_next_scan()
    {
        const string Installed = @"C:\fake\new-install";
        var cli = Path.Combine(Installed, "defenseclaw.exe");
        var reads = 0;
        var clock = new ManualClock();
        var paths = new DefenseClawPaths(
            binDirectory: FakeBin,
            searchPath: new[] { FakePathEntry },
            fileExists: p => p == cli,
            timeProvider: clock,
            persistedSearchPath: () => ++reads == 1 ? throw new IOException("registry busy") : new[] { Installed });

        Assert.Null(paths.CliPath);

        paths.InvalidateExecutableCache();
        Assert.Null(paths.CliPath);
        Assert.Equal(1, reads);

        clock.Advance(DefenseClawPaths.MissingLookupLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(cli, paths.CliPath);
        Assert.Equal(2, reads);
    }
}
