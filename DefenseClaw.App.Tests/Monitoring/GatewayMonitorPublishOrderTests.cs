using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;

namespace DefenseClaw.App.Tests.Monitoring;

/// <summary>
/// The order snapshots reach subscribers (CUST-507): a poll published from the loop is posted to the UI thread, and a pause published on the UI
/// thread is raised at once. The posted poll must not land after the pause and leave the shell saying "live" while monitoring is paused.
/// </summary>
public class GatewayMonitorPublishOrderTests
{
    /// <summary>A UI thread stand-in: posts queue until the test runs them.</summary>
    private sealed class QueueContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public int Pending => _queue.Count;

        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

        public void Drain()
        {
            while (_queue.Count > 0)
            {
                var (callback, state) = _queue.Dequeue();
                callback(state);
            }
        }
    }

    [Fact]
    public async Task A_poll_still_queued_when_monitoring_is_paused_is_not_delivered_after_the_pause()
    {
        using var temp = new TempDirectory();
        using var listener = new RawHttpListener(_ => RawHttpListener.Response(200, "{}"));
        _ = temp.WriteFile("config.yaml", $"config_version: 8\ngateway:\n  api_port: {listener.Port}\n");
        using var services = AppServices.CreateIsolated(TestServices.IsolatedPaths(temp.Path), claudeSettingsPath: temp.File("claude-settings.json"));
        var monitor = services.Monitor;
        var ui = new QueueContext();
        monitor.EventContext = ui;

        var changed = new List<GatewaySnapshot>();
        var polled = new List<GatewaySnapshot>();
        monitor.StateChanged += (_, e) => changed.Add(e.Snapshot);
        monitor.PollCompleted += (_, e) => polled.Add(e.Snapshot);

        // The loop's poll: published off the UI thread, so it is posted and waits in the queue.
        _ = await Task.Run(() => monitor.PollOnceAsync());
        Assert.Equal(1, ui.Pending);

        // The operator pauses on the UI thread: the paused snapshot is raised there and then.
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(ui);
        try
        {
            Assert.True(monitor.SetPaused(true));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.True(Assert.Single(changed).IsPaused);

        // The queued poll now runs: it must not take the shell back to "live".
        ui.Drain();

        Assert.True(changed[^1].IsPaused);
        Assert.True(polled[^1].IsPaused);
        Assert.True(monitor.Current.IsPaused);
    }

    [Fact]
    public async Task Posted_polls_in_order_are_all_delivered()
    {
        using var temp = new TempDirectory();
        using var listener = new RawHttpListener(_ => RawHttpListener.Response(200, "{}"));
        _ = temp.WriteFile("config.yaml", $"config_version: 8\ngateway:\n  api_port: {listener.Port}\n");
        using var services = AppServices.CreateIsolated(TestServices.IsolatedPaths(temp.Path), claudeSettingsPath: temp.File("claude-settings.json"));
        var monitor = services.Monitor;
        var ui = new QueueContext();
        monitor.EventContext = ui;
        var polled = 0;
        monitor.PollCompleted += (_, _) => polled++;

        _ = await Task.Run(() => monitor.PollOnceAsync());
        _ = await Task.Run(() => monitor.PollOnceAsync());
        ui.Drain();

        Assert.Equal(2, polled);
    }
}
