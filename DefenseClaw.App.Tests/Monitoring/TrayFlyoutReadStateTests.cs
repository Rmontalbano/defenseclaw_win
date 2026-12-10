using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;

namespace DefenseClaw.App.Tests.Monitoring;

/// <summary>
/// The flyout's feed and read state (CUST-507): a read that fails after a good one keeps the good numbers but says they are from the last read and
/// does not stamp them "Updated just now"; the poll stream is held exactly while the flyout is on screen, paused or not. Synthetic data only.
/// </summary>
[Collection(UiCollection.Name)]
public class TrayFlyoutReadStateTests
{
    [Fact]
    public void A_failed_read_after_a_good_one_keeps_the_numbers_as_last_read_and_does_not_call_them_fresh()
    {
        using var scene = new FlyoutScene();
        scene.Populate();
        var clock = new ManualClock();
        var viewModel = UiThread.Run(() => new TrayFlyoutViewModel(scene.Services, () => { }, () => { }, metricsReader: null, timeProvider: clock));

        try
        {
            UiThread.Run(() => viewModel.SetVisible(true));
            UiThread.WaitFor(
                () => viewModel.Metrics[0].Value != "—" && viewModel.Metrics[2].Value != "—",
                "the first, good reads");
            UiThread.Run(() =>
            {
                Assert.Equal("46", viewModel.Metrics[0].Value);
                Assert.Equal("all time", viewModel.Metrics[0].Detail);
                Assert.Equal("Updated just now", viewModel.UpdatedText);
                viewModel.SetVisible(false);
            });

            // The database turns unreadable, a minute goes by, and the flyout is opened again: both reads fail.
            SqlitePools.Release(scene.AuditPath);
            File.WriteAllText(scene.AuditPath, "this is not a database");
            clock.Advance(TimeSpan.FromMinutes(1));

            UiThread.Run(() => viewModel.SetVisible(true));
            UiThread.WaitFor(() => viewModel.Metrics[0].Detail.EndsWith("(last read)", StringComparison.Ordinal), "the failed audit read to show");
            UiThread.WaitFor(() => viewModel.Metrics[2].Detail == "unacknowledged (last read)", "the failed alert read to show");

            UiThread.Run(() =>
            {
                Assert.Equal("46", viewModel.Metrics[0].Value);
                Assert.Equal("all time (last read)", viewModel.Metrics[0].Detail);
                Assert.StartsWith("all time (last read)", viewModel.Metrics[1].Detail, StringComparison.Ordinal);
                Assert.Equal("12", viewModel.Metrics[2].Value);
                Assert.NotEqual("Updated just now", viewModel.UpdatedText);
                Assert.StartsWith("Updated ", viewModel.UpdatedText, StringComparison.Ordinal);
            });
        }
        finally
        {
            UiThread.Run(viewModel.Dispose);
        }
    }

    [Fact]
    public void The_poll_stream_is_held_while_on_screen_paused_or_not_and_dropped_when_hidden_or_disposed()
    {
        using var scene = new FlyoutScene();

        UiThread.Run(() =>
        {
            var viewModel = new TrayFlyoutViewModel(scene.Services, () => { }, () => { }, metricsReader: null, timeProvider: new ManualClock());
            Assert.False(viewModel.IsTrackingPolls);
            Assert.False(viewModel.IsLive);

            _ = scene.Services.Monitor.SetPaused(true);
            viewModel.Apply(scene.Services.Monitor.Current);
            viewModel.SetVisible(true);
            Assert.True(viewModel.IsTrackingPolls);
            Assert.False(viewModel.IsLive);

            _ = scene.Services.Monitor.SetPaused(false);
            viewModel.Apply(scene.Services.Monitor.Current);
            Assert.True(viewModel.IsTrackingPolls);
            Assert.True(viewModel.IsLive);

            viewModel.SetVisible(false);
            Assert.False(viewModel.IsTrackingPolls);
            Assert.False(viewModel.IsLive);

            viewModel.SetVisible(true);
            viewModel.Dispose();
            Assert.False(viewModel.IsTrackingPolls);
            Assert.False(viewModel.IsLive);

            // Nothing a disposed flyout is told brings a feed back.
            viewModel.SetVisible(true);
            viewModel.Apply(scene.Services.Monitor.Current);
            Assert.False(viewModel.IsTrackingPolls);
            Assert.False(viewModel.IsLive);
        });
    }
}
