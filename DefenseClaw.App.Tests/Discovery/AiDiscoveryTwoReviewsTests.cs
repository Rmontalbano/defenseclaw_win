using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;

namespace DefenseClaw.App.Tests.Discovery;

/// <summary>
/// AI Discovery has two reviews: the panel's and the tuning dialog's (CUST-507). While the tuning review is open or running, the panel's own
/// commands (the toolbar and the palette's "Scan AI components") do not open a second one, as Tune… already waits for the panel's.
/// Nothing runs; every value is synthetic.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class AiDiscoveryTwoReviewsTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly AppServices _services;

    public AiDiscoveryTwoReviewsTests()
    {
        _services = TestServices.Create(_temp);
    }

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public void The_palette_scan_and_the_toolbar_wait_while_the_tuning_review_is_open()
    {
        var vm = new AiDiscoveryPanelViewModel(_services);

        // Control: with nothing else open, the palette's scan opens the panel's review.
        vm.Accept(new AiDiscoveryScan());
        Assert.True(vm.Review.IsOpen);
        vm.Review.DismissCommand.Execute(null);

        vm.Tuning.Review.Open(
            "Change AI Discovery settings?",
            "Sets values in config.yaml.",
            new[] { new DiscoverStep(new[] { "agent", "discovery", "enable", "--yes" }, "Apply the settings.") });

        vm.Accept(new AiDiscoveryScan());
        Assert.False(vm.Review.IsOpen);
        Assert.False(vm.RunScanCommand.CanExecute(null));
        Assert.False(vm.RefreshConnectorsCommand.CanExecute(null));

        vm.Tuning.Review.DismissCommand.Execute(null);
        vm.Accept(new AiDiscoveryScan());
        Assert.True(vm.Review.IsOpen);
    }
}
