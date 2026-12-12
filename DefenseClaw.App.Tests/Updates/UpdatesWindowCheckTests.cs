using DefenseClaw.App.Services;
using DefenseClaw.App.Services.Updates;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels.Updates;

namespace DefenseClaw.App.Tests.Updates;

/// <summary>
/// The Updates window's release check (CUST-507): a check asked for while one runs (the re-check after an upgrade, a Refresh) is remembered
/// and runs after it, never dropped; and closing the window mid-check does not fault on the disposed token source. Checks are held on gates.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class UpdatesWindowCheckTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly AppServices _services;

    public UpdatesWindowCheckTests()
    {
        _services = TestServices.Create(_temp);
    }

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    private sealed class GatedChecks
    {
        private readonly List<(bool Force, TaskCompletionSource<UpdateCheckResult> Gate)> _calls = [];

        public int Count
        {
            get
            {
                lock (_calls)
                {
                    return _calls.Count;
                }
            }
        }

        public bool Forced(int index)
        {
            lock (_calls)
            {
                return _calls[index].Force;
            }
        }

        public Task<UpdateCheckResult> Check(bool force, CancellationToken token)
        {
            var gate = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_calls)
            {
                _calls.Add((force, gate));
            }

            return gate.Task;
        }

        public void Finish(int index, string installed)
        {
            TaskCompletionSource<UpdateCheckResult> gate;
            lock (_calls)
            {
                gate = _calls[index].Gate;
            }

            gate.SetResult(new UpdateCheckResult { State = UpdateCheckState.UpToDate, InstalledVersion = installed, LatestVersion = installed, Detail = "up to date" });
        }
    }

    [Fact]
    public void A_check_asked_for_while_one_runs_runs_after_it_instead_of_being_dropped()
    {
        var checks = new GatedChecks();
        var vm = UiThread.Run(() =>
        {
            var created = new UpdatesWindowViewModel(_services) { CheckRelease = checks.Check };
            _ = created.InitializeAsync();
            return created;
        });
        try
        {
            UiThread.WaitFor(() => checks.Count == 1, "the first check");

            // The post-upgrade re-check (or a Refresh) lands while the first check is still out.
            UiThread.Run(() => _ = vm.RefreshCommand.ExecuteAsync(null));
            UiThread.Settle();
            Assert.Equal(1, checks.Count);

            checks.Finish(0, "1.0.11");
            UiThread.WaitFor(() => checks.Count == 2, "the remembered check");
            Assert.True(checks.Forced(1));
            Assert.True(UiThread.Run(() => vm.IsChecking));

            checks.Finish(1, "1.0.12");
            UiThread.WaitFor(() => !UiThread.Run(() => vm.IsChecking), "the second check to finish");
            Assert.Equal(2, checks.Count);
        }
        finally
        {
            UiThread.Run(vm.Dispose);
        }
    }

    /// <summary>Applies one result to a fresh window view-model (no check runs, nothing is fetched) and returns what it would show.</summary>
    private (string Label, string Badge, bool HasError, bool FromCache, string CacheNote, string Detail) Render(UpdateCheckResult result) =>
        UiThread.Run(() =>
        {
            using var vm = new UpdatesWindowViewModel(_services);
            vm.ApplyResult(result);
            return (vm.StateLabel, vm.StateBadgeKey, vm.HasError, vm.FromCache, vm.CacheNote, vm.StateDetail);
        });

    [Fact]
    public void A_stale_up_to_date_after_a_failed_check_reads_could_not_check_with_the_last_good_time()
    {
        var shown = Render(new UpdateCheckResult
        {
            State = UpdateCheckState.UpToDate,
            InstalledVersion = "1.0.12",
            LatestVersion = "1.0.12",
            CheckedAt = new DateTimeOffset(2026, 12, 9, 18, 46, 0, TimeSpan.Zero),
            FromCache = true,
            LiveCheckFailed = true,
            IsRateLimited = true,
            ErrorMessage = "rate limited",
            Detail = "GitHub's API rate limit was reached. Showing the last good check, from 12/9/2026.",
        });

        Assert.Equal("Could not check", shown.Label);
        Assert.Equal("Warn", shown.Badge);
        Assert.True(shown.HasError);
        Assert.True(shown.FromCache);
        Assert.StartsWith("From the last good check, ", shown.CacheNote, StringComparison.Ordinal);
        Assert.StartsWith("GitHub's API rate limit was reached.", shown.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_stale_update_available_is_still_shown_and_marked_as_from_the_last_good_check()
    {
        var shown = Render(new UpdateCheckResult
        {
            State = UpdateCheckState.UpdateAvailable,
            InstalledVersion = "0.8.10",
            LatestVersion = "0.8.11",
            CheckedAt = DateTimeOffset.UtcNow.AddDays(-1),
            FromCache = true,
            LiveCheckFailed = true,
            ErrorMessage = "GitHub returned HTTP 502",
        });

        Assert.Equal("Update available", shown.Label);
        Assert.True(shown.HasError);
        Assert.StartsWith("From the last good check, ", shown.CacheNote, StringComparison.Ordinal);
    }

    [Fact]
    public void A_good_answer_is_up_to_date_and_a_fresh_cache_hit_is_not_called_a_failure()
    {
        var live = Render(new UpdateCheckResult { State = UpdateCheckState.UpToDate, InstalledVersion = "1.0.13", LatestVersion = "1.0.13", CheckedAt = DateTimeOffset.UtcNow });
        Assert.Equal(("Up to date", "Ok", false, false, string.Empty), (live.Label, live.Badge, live.HasError, live.FromCache, live.CacheNote));

        var cached = Render(new UpdateCheckResult { State = UpdateCheckState.UpToDate, InstalledVersion = "1.0.13", LatestVersion = "1.0.13", CheckedAt = DateTimeOffset.UtcNow.AddHours(-2), FromCache = true });
        Assert.Equal("Up to date", cached.Label);
        Assert.False(cached.HasError);
        Assert.StartsWith("Showing cached data from ", cached.CacheNote, StringComparison.Ordinal);
    }

    [Fact]
    public void Closing_the_window_mid_check_does_not_fault_or_run_a_remembered_check()
    {
        var checks = new GatedChecks();
        Task? first = null;
        var vm = UiThread.Run(() =>
        {
            var created = new UpdatesWindowViewModel(_services) { CheckRelease = checks.Check };
            first = created.InitializeAsync();
            return created;
        });

        UiThread.WaitFor(() => checks.Count == 1, "the first check");
        UiThread.Run(() => _ = vm.RefreshCommand.ExecuteAsync(null));
        UiThread.Run(vm.Dispose);

        checks.Finish(0, "1.0.11");
        UiThread.WaitFor(() => first!.IsCompleted, "the first check to end");

        Assert.False(first!.IsFaulted, first.Exception?.ToString());
        Assert.Equal(1, checks.Count);
    }
}
