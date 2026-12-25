using DefenseClaw.App.ViewModels;

namespace DefenseClaw.App.Tests.Alerts;

public sealed class CoalescedRefreshRunnerTests
{
    [Fact]
    public async Task A_synchronously_completing_read_allows_a_second_refresh()
    {
        var runs = 0;
        var runner = new CoalescedRefreshRunner(() =>
        {
            runs++;
            return Task.CompletedTask;
        });

        await runner.RequestAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await runner.RequestAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task A_synchronously_throwing_read_completes_the_caller_and_allows_a_second_refresh()
    {
        var runs = 0;
        var runner = new CoalescedRefreshRunner(() =>
        {
            runs++;
            if (runs == 1)
            {
                throw new InvalidOperationException("boom");
            }

            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RequestAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        await runner.RequestAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task An_asynchronously_throwing_read_still_runs_a_queued_follow_up_and_recovers()
    {
        var runs = 0;
        var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new CoalescedRefreshRunner(async () =>
        {
            var run = Interlocked.Increment(ref runs);
            if (run == 1)
            {
                await firstGate.Task;
                throw new InvalidOperationException("async boom");
            }
        });

        var first = runner.RequestAsync();
        var queued = runner.RequestAsync();
        Assert.Equal(1, Volatile.Read(ref runs));

        firstGate.SetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        await queued.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, Volatile.Read(ref runs));

        await runner.RequestAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, Volatile.Read(ref runs));
    }

    [Fact]
    public async Task Several_callers_during_one_read_share_one_follow_up_read()
    {
        var runs = 0;
        var gates = new[]
        {
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var started = new[]
        {
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };

        var runner = new CoalescedRefreshRunner(async () =>
        {
            var index = Interlocked.Increment(ref runs) - 1;
            started[index].SetResult();
            await gates[index].Task;
        });

        var first = runner.RequestAsync();
        await started[0].Task.WaitAsync(TimeSpan.FromSeconds(5));

        var waiterA = runner.RequestAsync();
        var waiterB = runner.RequestAsync();
        var waiterC = runner.RequestAsync();

        Assert.Equal(1, Volatile.Read(ref runs));
        Assert.False(waiterA.IsCompleted);

        gates[0].SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        await started[1].Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, Volatile.Read(ref runs));
        Assert.False(waiterA.IsCompleted);
        Assert.False(waiterB.IsCompleted);
        Assert.False(waiterC.IsCompleted);

        var duringSecond = runner.RequestAsync();

        gates[1].SetResult();
        await Task.WhenAll(waiterA, waiterB, waiterC).WaitAsync(TimeSpan.FromSeconds(5));
        await started[2].Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, Volatile.Read(ref runs));
        Assert.False(duringSecond.IsCompleted);

        gates[2].SetResult();
        await duringSecond.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, Volatile.Read(ref runs));
    }
}
