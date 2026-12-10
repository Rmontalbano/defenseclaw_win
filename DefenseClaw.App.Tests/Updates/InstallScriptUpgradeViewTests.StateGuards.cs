using DefenseClaw.App.Services.Updates;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.Services;

namespace DefenseClaw.App.Tests.Updates;

/// <summary>
/// The install.ps1 card's interleavings (CUST-507): a download that ends after the target moved, two pre-flight runs that overlap, a post-flight
/// read that ends during the run, and a run that throws. Each is held on a gate the test releases.
/// </summary>
public sealed partial class InstallScriptUpgradeViewTests
{
    [Fact]
    public async Task A_download_that_ends_after_the_target_moved_is_not_staged_under_the_new_target()
    {
        var cosignGate = new TaskCompletionSource<CosignStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = Build(cosign: () => cosignGate.Task);
        ApplyAndWait(rig, Check("1.0.0", "0.8.10", withSetupExe: false));

        var download = UiThread.Run(() => rig.Vm.DownloadAndVerifyAsync());
        UiThread.WaitFor(() => rig.Vm.IsStaging, "the download to start");

        // "Check again" finds a newer release while 1.0.0's script is still on its way.
        UiThread.Run(() => rig.Vm.ApplyCheck(Check("1.0.1", "0.8.10", withSetupExe: false), UpgradeChannel.SetupInstaller));
        cosignGate.SetResult(Ready);
        await download;
        UiThread.Run(UiThread.Settle);

        UiThread.Run(() =>
        {
            Assert.Equal("1.0.1", rig.Vm.InstallVersion);
            Assert.False(rig.Vm.IsStaged);
            Assert.False(rig.Vm.IsStaging);
            Assert.False(rig.Vm.CanReview);
            Assert.Empty(rig.Vm.StagedPath);
        });
    }

    [Fact]
    public async Task An_older_pre_flight_run_that_ends_last_does_not_replace_the_newer_rows()
    {
        var rig = Build();
        ApplyAndWait(rig, Check("1.0.0", "0.8.10", withSetupExe: false));

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        rig.Probes.FreeHook = _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.Set();
                release.Wait(TestTimeouts.Ceiling);
                return 1024;
            }

            return 100L * 1024 * 1024 * 1024;
        };

        var older = UiThread.Run(() => rig.Vm.RefreshPreflightAsync());
        Assert.True(entered.Wait(TestTimeouts.Ceiling), "the first pre-flight never reached the disk probe");

        await UiThread.Run(() => rig.Vm.RefreshPreflightAsync());
        UiThread.Run(() =>
        {
            Assert.False(rig.Vm.HasPreflightBlock);
            Assert.False(rig.Vm.IsCheckingPreflight);
        });

        release.Set();
        await older;
        UiThread.Run(UiThread.Settle);

        UiThread.Run(() =>
        {
            Assert.False(rig.Vm.HasPreflightBlock);
            Assert.False(rig.Vm.IsCheckingPreflight);
        });
    }

    [Fact]
    public async Task A_post_flight_read_that_ends_during_the_run_does_not_put_pre_run_facts_back()
    {
        var rig = Build();
        await RunUpgradeAsync(rig);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.PostFlight.Hook = async facts =>
        {
            await gate.Task.ConfigureAwait(false);
            return facts;
        };
        var olderRead = UiThread.Run(() => rig.Vm.RefreshState());
        UiThread.WaitFor(() => rig.Vm.IsReadingPostFlight, "the older read to start");

        bool? shownDuringRun = null;
        bool? readingDuringRun = null;
        rig.Launcher.OnStart = () =>
        {
            // The launcher runs off the UI thread (after the async re-hash), so it can wait for the older read to land.
            Assert.False(UiThread.Dispatcher.CheckAccess(), "the launcher ran on the UI thread; this test cannot hold it");
            gate.SetResult();
            Assert.True(olderRead.Wait(TestTimeouts.Ceiling), "the older read did not finish");
            shownDuringRun = UiThread.Run(() => rig.Vm.HasPostFlight);
            readingDuringRun = UiThread.Run(() => rig.Vm.IsReadingPostFlight);
        };

        UiThread.Run(() => rig.Vm.OpenUpgradeReviewCommand.Execute(null));
        await UiThread.Run(() => rig.Vm.ConfirmReviewAsync());

        Assert.False(shownDuringRun);
        Assert.False(readingDuringRun);
    }

    [Fact]
    public async Task A_run_that_throws_leaves_the_review_ready_and_not_running()
    {
        var rig = Build();
        ApplyAndWait(rig, Check("1.0.0", "0.8.10", withSetupExe: false));
        await StageAsync(rig);
        rig.Launcher.Failure = new UnauthorizedAccessException("synthetic: access denied");

        UiThread.Run(() => rig.Vm.OpenUpgradeReviewCommand.Execute(null));
        _ = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => UiThread.Run(() => rig.Vm.ConfirmReviewAsync()));

        UiThread.Run(() =>
        {
            Assert.Equal(CommandReviewPhase.Review, rig.Vm.ReviewPhase);
            Assert.Null(rig.Vm.Review);
            Assert.False(rig.Vm.IsRunning);
        });
    }
}
