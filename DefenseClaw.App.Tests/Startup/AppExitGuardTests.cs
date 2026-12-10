namespace DefenseClaw.App.Tests.Startup;

/// <summary>
/// One exit or restart at a time (CUST-507). A second Exit or Restart while the first waits (a prompt, the self-update hand-off) must not run,
/// or it could shut down before the first one rolls back a failed update. The exit itself is a gated task; no App is built.
/// </summary>
public sealed class AppExitGuardTests
{
    [Fact]
    public async Task A_second_exit_while_the_first_waits_does_not_run()
    {
        var guard = new App.ExitGuard();
        var firstGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;

        var first = App.RunExitOnceAsync(guard, () =>
        {
            runs++;
            return firstGate.Task;
        });
        var second = await App.RunExitOnceAsync(guard, () =>
        {
            runs++;
            return Task.FromResult(true);
        });

        Assert.False(second);
        Assert.Equal(1, runs);
        Assert.True(guard.IsExiting);

        // The first exit stays up (the hand-off failed and the old files went back): Exit works again.
        firstGate.SetResult(false);
        Assert.True(await first);
        Assert.False(guard.IsExiting);
        Assert.True(await App.RunExitOnceAsync(guard, () => Task.FromResult(false)));
    }

    [Fact]
    public async Task Once_shutdown_has_begun_no_further_exit_runs()
    {
        var guard = new App.ExitGuard();

        Assert.True(await App.RunExitOnceAsync(guard, () => Task.FromResult(true)));
        Assert.True(guard.IsExiting);
        Assert.False(await App.RunExitOnceAsync(guard, () => throw new InvalidOperationException("must not run")));
    }

    [Fact]
    public async Task An_exit_that_throws_frees_the_guard()
    {
        var guard = new App.ExitGuard();

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => App.RunExitOnceAsync(guard, () => throw new InvalidOperationException("boom")));

        Assert.False(guard.IsExiting);
    }
}
