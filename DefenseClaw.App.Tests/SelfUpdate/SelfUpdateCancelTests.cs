using System.Collections.Concurrent;
using DefenseClaw.App.Services;
using DefenseClaw.App.Services.Updates.SelfUpdate;
using DefenseClaw.App.Tests.TestSupport;

namespace DefenseClaw.App.Tests.SelfUpdate;

/// <summary>
/// Cancel and late completions in the reviewed self-update (CUST-507). A Cancel must stop the install before any file is swapped, the review
/// stays open until it has, and an answer that arrives after Cancel never reopens a closed review. Gates, not sleeps: the download and the
/// UI-thread continuation are held and released by the test.
/// </summary>
public sealed class SelfUpdateCancelTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly string _appExe;
    private readonly string _helperExe;
    private readonly string _dataRoot;
    private readonly List<IDisposable> _disposables = [];

    public SelfUpdateCancelTests()
    {
        var appDir = Path.Combine(_temp.Path, "Programs", "DefenseClawWin");
        _dataRoot = Path.Combine(_temp.Path, "data");
        _ = Directory.CreateDirectory(appDir);
        _appExe = Path.Combine(appDir, SelfUpdatePackage.AppExeName);
        _helperExe = Path.Combine(appDir, SelfUpdatePackage.HelperExeName);
        File.WriteAllText(_appExe, "old-app");
        File.WriteAllText(_helperExe, "old-helper");
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        _temp.Dispose();
    }

    /// <summary>Holds every request whose URL ends with <see cref="HeldSuffix"/> until <see cref="Release"/>; the rest go straight through.</summary>
    private sealed class GatedHandler : DelegatingHandler
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GatedHandler(HttpMessageHandler inner, string heldSuffix)
        {
            InnerHandler = inner;
            HeldSuffix = heldSuffix;
        }

        public string HeldSuffix { get; }

        public ManualResetEventSlim Entered { get; } = new();

        public void Release() => _release.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.ToString().EndsWith(HeldSuffix, StringComparison.Ordinal))
            {
                Entered.Set();
                await _release.Task.ConfigureAwait(false);
            }

            return await base.SendAsync(request, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Reports inline (no posting), so a test can act at an exact stage.</summary>
    private sealed class InlineProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    /// <summary>A UI thread stand-in: continuations queue here and run only when the test pumps.</summary>
    private sealed class QueueContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

        public int Pending => _queue.Count;

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public override void Send(SendOrPostCallback d, object? state) => d(state);

        public void Pump()
        {
            while (_queue.TryTake(out var item))
            {
                item.Callback(item.State);
            }
        }

        /// <summary>Runs queued continuations as they arrive until <paramref name="done"/> holds.</summary>
        public void PumpUntil(Func<bool> done, string what)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (!done())
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"Timed out waiting for {what}.");
                }

                if (_queue.TryTake(out var item, TimeSpan.FromMilliseconds(50)))
                {
                    item.Callback(item.State);
                }
            }
        }

        public void WaitForPending(string what)
        {
            if (!SpinWait.SpinUntil(() => _queue.Count > 0, TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException($"Timed out waiting for {what}.");
            }
        }
    }

    private sealed record Rig(SelfUpdateService Service, AppRestart Restart, GatedHandler Gate);

    private Rig Build(string heldSuffix, Func<string, string?>? productVersion = null)
    {
        var zip = SelfUpdateKit.GoodZip();
        var github = new SelfUpdateKit.FakeGitHub().ServeRelease("1.2.0", zip);
        var gate = new GatedHandler(github, heldSuffix);
        var client = new HttpClient(gate);
        var restart = new AppRestart(() => [], new NoLauncher(), () => _appExe + ".old", () => 4242);
        var installer = new SelfUpdateInstaller(() => client, _appExe, _dataRoot, productVersion ?? (_ => "1.2.0"), () => restart.BlockedReason);
        var store = new SelfUpdateStore(Path.Combine(_dataRoot, "state.json"));
        var answer = new AppUpdateCheck { State = AppUpdateState.UpdateAvailable, Running = "1.1.0", Release = SelfUpdateKit.Release("1.2.0", zip), Message = "available" };
        var watcher = new AppUpdateWatcher((_, _) => Task.FromResult(answer), store, post: a => a());
        Assert.True(AppVersion.TryParse("1.1.0", out var running));
        var service = new SelfUpdateService(watcher, store, installer, restart, running, _appExe, new NoKeys(), () => new NoSignal(), delay: _ => Task.CompletedTask);
        _disposables.Add(service);
        _ = watcher.CheckNowAsync(manual: false).GetAwaiter().GetResult();
        Assert.NotNull(service.Offered);
        return new Rig(service, restart, gate);
    }

    private sealed class NoLauncher : IAppProcessLauncher
    {
        public void Start(string executable, IReadOnlyList<string> arguments) => throw new InvalidOperationException("No process may start in a test.");
    }

    private sealed class NoSignal : IStartedSignal
    {
        public string Name { get; } = SelfUpdateHandshake.NewName();

        public bool Wait(TimeSpan timeout) => false;

        public void Dispose()
        {
        }
    }

    private sealed class NoKeys : IUninstallKeyStore
    {
        public string? GetString(string subKey, string name) => null;

        public bool SetString(string subKey, string name, string value) => false;
    }

    // ------------------------------------------------------------------ the service: no swap after a Cancel

    [Fact]
    public async Task A_cancel_while_the_download_is_checked_stops_the_update_before_any_file_is_swapped()
    {
        var rig = Build(heldSuffix: "never-held");
        rig.Gate.Release();

        // The shell accepts the restart and does nothing more: without the check the swapped files would stay.
        rig.Restart.RestartRequested += (_, _) => { };
        using var cts = new CancellationTokenSource();
        var progress = new InlineProgress(text =>
        {
            if (text == "Checking the download…")
            {
                cts.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Service.InstallAsync(SelfUpdateKit.Release("1.2.0"), progress, cts.Token));

        AssertNothingSwapped(rig);
    }

    [Fact]
    public async Task A_cancel_during_the_stages_last_step_stops_the_update_before_any_file_is_swapped()
    {
        using var cts = new CancellationTokenSource();

        // The version read of the unpacked files is the last thing the stage does; a Cancel there must still stop the swap.
        var rig = Build(heldSuffix: "never-held", productVersion: _ =>
        {
            cts.Cancel();
            return "1.2.0";
        });
        rig.Gate.Release();
        rig.Restart.RestartRequested += (_, _) => { };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Service.InstallAsync(SelfUpdateKit.Release("1.2.0"), null, cts.Token));

        AssertNothingSwapped(rig);
    }

    private void AssertNothingSwapped(Rig rig)
    {
        Assert.False(rig.Service.HasInstalledUpdate);
        Assert.Equal("old-app", File.ReadAllText(_appExe));
        Assert.Equal("old-helper", File.ReadAllText(_helperExe));
        Assert.False(File.Exists(_appExe + ".old"));
        Assert.Null(rig.Restart.PendingHandoff);
    }

    // ------------------------------------------------------------------ the view-model: Cancel during the install

    [Fact]
    public void Cancel_during_the_install_keeps_the_review_open_until_the_install_has_stopped()
    {
        var rig = Build(heldSuffix: ".zip");
        rig.Restart.RestartRequested += (_, _) => { };
        var vm = rig.Service.ViewModel;
        var closed = 0;
        vm.ReviewClosed += (_, _) => closed++;

        var context = new QueueContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            _ = vm.UpdateNowCommand.ExecuteAsync(null);
            context.PumpUntil(() => vm.Phase == SelfUpdatePhase.Review, "the review");

            var install = vm.InstallCommand.ExecuteAsync(null);
            context.PumpUntil(() => rig.Gate.Entered.IsSet || vm.Phase != SelfUpdatePhase.Installing, "the zip download");
            Assert.True(vm.Phase == SelfUpdatePhase.Installing, vm.ErrorText);

            vm.CancelCommand.Execute(null);

            // Still installing (the download has not stopped yet): the review stays, says so, and nothing else can start.
            Assert.Equal(SelfUpdatePhase.Installing, vm.Phase);
            Assert.Equal(0, closed);
            Assert.Equal("Cancelling…", vm.ProgressText);
            Assert.False(vm.CancelCommand.CanExecute(null));
            Assert.False(vm.UpdateNowCommand.CanExecute(null));

            rig.Gate.Release();
            context.PumpUntil(() => install.IsCompleted, "the install to stop");
            context.Pump();
            Assert.Equal(SelfUpdatePhase.Idle, vm.Phase);
            Assert.Equal(1, closed);
            Assert.Empty(vm.ErrorText);
            AssertNothingSwapped(rig);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public void An_unexpected_fault_during_the_install_ends_in_failed_with_its_reason_and_cancel_still_works()
    {
        // The version read of the unpacked files throws something no step expects (CUST-507 review L1).
        var rig = Build(heldSuffix: "never-held", productVersion: _ => throw new InvalidOperationException("synthetic fault"));
        rig.Gate.Release();
        var vm = rig.Service.ViewModel;
        var context = new QueueContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            _ = vm.UpdateNowCommand.ExecuteAsync(null);
            context.PumpUntil(() => vm.Phase == SelfUpdatePhase.Review, "the review");

            var install = vm.InstallCommand.ExecuteAsync(null);
            context.PumpUntil(() => install.IsCompleted, "the install to end");

            Assert.Equal(SelfUpdatePhase.Failed, vm.Phase);
            Assert.Equal(SelfUpdateViewModel.InstallFaultPrefix + "synthetic fault", vm.ErrorText);
            Assert.True(vm.CancelCommand.CanExecute(null));
            AssertNothingSwapped(rig);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public void Checksums_that_arrive_after_cancel_do_not_reopen_the_review()
    {
        var rig = Build(heldSuffix: "checksums.txt");
        var vm = rig.Service.ViewModel;
        var context = new QueueContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            _ = vm.UpdateNowCommand.ExecuteAsync(null);
            Assert.True(rig.Gate.Entered.Wait(TimeSpan.FromSeconds(30)), "the checksums fetch did not start");
            Assert.Equal(SelfUpdatePhase.Loading, vm.Phase);

            // The fetch finishes; its continuation waits for the UI thread. The operator cancels first.
            rig.Gate.Release();
            context.WaitForPending("the review's continuation");
            vm.CancelCommand.Execute(null);
            Assert.Equal(SelfUpdatePhase.Idle, vm.Phase);

            context.Pump();

            Assert.Equal(SelfUpdatePhase.Idle, vm.Phase);
            Assert.True(vm.UpdateNowCommand.CanExecute(null));
            Assert.True(vm.CanReview);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public void The_phase_moves_only_along_the_reviewed_path()
    {
        var rig = Build(heldSuffix: "never-held");
        var vm = rig.Service.ViewModel;

        Assert.False(vm.TryMoveTo(SelfUpdatePhase.Review));
        Assert.False(vm.TryMoveTo(SelfUpdatePhase.Installing));
        Assert.True(vm.TryMoveTo(SelfUpdatePhase.Loading));
        Assert.True(vm.TryMoveTo(SelfUpdatePhase.Review));
        Assert.True(vm.TryMoveTo(SelfUpdatePhase.Installing));
        Assert.False(vm.TryMoveTo(SelfUpdatePhase.Review));
        Assert.False(vm.TryMoveTo(SelfUpdatePhase.Loading));
        Assert.True(vm.TryMoveTo(SelfUpdatePhase.Restarting));
        Assert.False(vm.TryMoveTo(SelfUpdatePhase.Idle));
        Assert.False(vm.CancelCommand.CanExecute(null));
    }
}
