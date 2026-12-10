using System.Windows.Controls;
using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using Wpf.Ui.Controls;

namespace DefenseClaw.App.Tests.Shell;

internal sealed class InitProbeView : Grid
{
}

/// <summary>A panel whose every initialization waits on a gate the test opens or faults.</summary>
internal sealed class InitProbeViewModel : PanelViewModelBase
{
    public InitProbeViewModel(AppServices services)
        : base(services)
    {
    }

    public override string Title => "Init probe";

    public List<TaskCompletionSource> Runs { get; } = new();

    public override Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Runs.Add(gate);
        return gate.Task;
    }
}

/// <summary>
/// A panel's one-shot initialization (CUST-507): a caller that arrives while it runs joins it instead of being told it is done, a run that threw is
/// run again (by the shell, when the panel comes back on screen), and one that finished is never run again. Gates, not sleeps.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class PanelInitStateTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly AppServices _services;

    public PanelInitStateTests()
    {
        _services = TestServices.Create(_temp);
    }

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public async Task A_second_caller_joins_the_running_initialization_and_is_not_told_it_is_done()
    {
        var panel = new InitProbeViewModel(_services);

        var first = panel.EnsureInitializedAsync();
        var second = panel.EnsureInitializedAsync();

        Assert.Single(panel.Runs);
        Assert.Equal(PanelInitState.Running, panel.InitState);
        Assert.False(second.IsCompleted);

        panel.Runs[0].SetResult();
        await second.WaitAsync(TestTimeouts.Ceiling);
        await first.WaitAsync(TestTimeouts.Ceiling);
        Assert.Equal(PanelInitState.Done, panel.InitState);

        // Done is done: no third run.
        Assert.True(panel.EnsureInitializedAsync().IsCompleted);
        Assert.Single(panel.Runs);
    }

    [Fact]
    public async Task An_initialization_that_threw_runs_again_on_the_next_call_and_a_joiner_hears_the_fault()
    {
        var panel = new InitProbeViewModel(_services);

        var first = panel.EnsureInitializedAsync();
        var joined = panel.EnsureInitializedAsync();
        panel.Runs[0].SetException(new InvalidOperationException("the first load failed"));

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(TestTimeouts.Ceiling));
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => joined.WaitAsync(TestTimeouts.Ceiling));
        Assert.Equal(PanelInitState.Faulted, panel.InitState);

        var retry = panel.EnsureInitializedAsync();
        Assert.Equal(2, panel.Runs.Count);
        panel.Runs[1].SetResult();
        await retry.WaitAsync(TestTimeouts.Ceiling);
        Assert.Equal(PanelInitState.Done, panel.InitState);
    }

    [Fact]
    public void The_shell_loads_a_faulted_panel_again_when_it_comes_back_on_screen_and_a_loaded_one_never()
    {
        UiThread.Run(() =>
        {
            InitProbeViewModel? panel = null;
            var catalog = new PanelCatalog(
                _services,
                new[]
                {
                    new PanelDescriptor("init-probe", "Init probe", "Monitor", SymbolRegular.Home24, typeof(InitProbeView), s => panel = new InitProbeViewModel(s)),
                });
            var faults = 0;
            catalog.PanelFaulted += (_, _) => faults++;

            // First visit: GetPage starts the one load, and it fails.
            var view = (InitProbeView)catalog.GetPage(typeof(InitProbeView))!;
            using (new OffscreenHost(view, 100, 100))
            {
                Assert.True(panel!.IsActive);
                Assert.Single(panel.Runs);
                panel.Runs[0].SetException(new InvalidOperationException("the first load failed"));
                UiThread.Settle();
                Assert.Equal(1, faults);
                Assert.Equal(PanelInitState.Faulted, panel.InitState);
                Assert.Single(panel.Runs);
            }

            UiThread.Settle();
            Assert.False(panel.IsActive);

            // Back on screen: loaded again, and this time it works.
            using (new OffscreenHost(view, 100, 100))
            {
                Assert.True(panel.IsActive);
                Assert.Equal(2, panel.Runs.Count);
                panel.Runs[1].SetResult();
                UiThread.Settle();
                Assert.Equal(PanelInitState.Done, panel.InitState);
            }

            UiThread.Settle();

            // And once loaded it is not loaded again.
            using (new OffscreenHost(view, 100, 100))
            {
                Assert.True(panel.IsActive);
                Assert.Equal(2, panel.Runs.Count);
            }

            Assert.Equal(1, faults);
        });
    }
}
