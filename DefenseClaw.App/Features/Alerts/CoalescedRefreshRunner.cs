namespace DefenseClaw.App.ViewModels;

/// <summary>
/// Serializes and coalesces asynchronous refresh requests: one read runs at a time, at most one follow-up read is queued while a read is
/// in flight, and every caller completes only after a read that started after its call finishes. Tracking the active state with a boolean
/// inside the lock (and starting the loop outside it) prevents a synchronously completing or faulting read from wedging subsequent requests.
/// </summary>
internal sealed class CoalescedRefreshRunner
{
    private readonly Func<Task> _runOnce;
    private readonly object _gate = new();
    private bool _running;
    private TaskCompletionSource? _pending;

    public CoalescedRefreshRunner(Func<Task> runOnce)
    {
        _runOnce = runOnce ?? throw new ArgumentNullException(nameof(runOnce));
    }

    /// <summary>
    /// Requests a refresh and returns a task that completes when a read started after this call completes (or fails with that read's exception).
    /// </summary>
    public Task RequestAsync()
    {
        bool startLoop;
        TaskCompletionSource waiter;
        lock (_gate)
        {
            if (!_running)
            {
                _running = true;
                startLoop = true;
                waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            else
            {
                startLoop = false;
                _pending ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiter = _pending;
            }
        }

        if (startLoop)
        {
            _ = RunLoopAsync(waiter);
        }

        return waiter.Task;
    }

    private async Task RunLoopAsync(TaskCompletionSource current)
    {
        while (true)
        {
            Exception? failure = null;
            try
            {
                await _runOnce().ConfigureAwait(true);
            }
#pragma warning disable CA1031 // Propagated to the waiter(s) for this read so the loop always clears _running and advances queued requests.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failure = ex;
            }

            TaskCompletionSource? next;
            lock (_gate)
            {
                if (_pending is not null)
                {
                    next = _pending;
                    _pending = null;
                }
                else
                {
                    _running = false;
                    next = null;
                }
            }

            if (failure is not null)
            {
                _ = current.TrySetException(failure);
            }
            else
            {
                _ = current.TrySetResult();
            }

            if (next is null)
            {
                return;
            }

            current = next;
        }
    }
}
