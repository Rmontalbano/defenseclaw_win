using DefenseClaw.App.Services;

namespace DefenseClaw.App.Tests.Unread;

/// <summary>
/// The order the sidebar hears the counts in (CUST-507): a raise queued from a pool thread that lands after a newer one raised in place cannot put the
/// older counts back. The dispatcher is a hand-held queue, so the interleaving is the test's, not the scheduler's.
/// </summary>
public sealed class UnreadPublishOrderTests
{
    [Fact]
    public async Task A_queued_older_count_delivered_after_a_newer_one_does_not_overwrite_it()
    {
        using var scene = new UnreadScene();
        var queued = new List<Action>();
        using var service = new UnreadCountsService(
            scene.Store,
            scene.NewReader(),
            scene.Services.Cli,
            scene.Tick,
            post: action =>
            {
                lock (queued)
                {
                    queued.Add(action);
                }
            });

        var heard = new List<int>();
        service.Changed += (_, e) => heard.Add(e.Counts[UnreadCountsService.ActivityId]);
        await service.RefreshAsync();
        await UnreadScene.WaitUntilAsync(() => service.PassCount >= 2 && !service.IsPassRunning, "the catch-up pass");
        Drain(queued);
        heard.Clear();

        // Three runs land (a pool thread's publish, queued), then the operator opens Activity (the UI thread's, queued after it).
        scene.RunCommands(3);
        Assert.Equal(3, service.CountOf(UnreadCountsService.ActivityId));
        await service.PanelShown(UnreadCountsService.ActivityId);
        Assert.Equal(0, service.CountOf(UnreadCountsService.ActivityId));

        Action[] actions;
        lock (queued)
        {
            actions = queued.ToArray();
            queued.Clear();
        }

        Assert.True(actions.Length >= 2, "both publishes were queued");

        // The newer raise runs first (in place on the UI thread), the older one after it (it was waiting in the dispatcher).
        for (var i = actions.Length - 1; i >= 0; i--)
        {
            actions[i]();
        }

        Assert.NotEmpty(heard);
        Assert.Equal(0, heard[^1]);
        Assert.DoesNotContain(3, heard);
    }

    private static void Drain(List<Action> queued)
    {
        Action[] actions;
        lock (queued)
        {
            actions = queued.ToArray();
            queued.Clear();
        }

        foreach (var action in actions)
        {
            action();
        }
    }
}
