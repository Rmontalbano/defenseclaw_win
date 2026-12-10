using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Cli;

namespace DefenseClaw.App.Tests.Govern;

/// <summary>
/// The shared review's states (CUST-507): a review that ran nothing always gets its <c>onCancelled</c>, whether it was dismissed, refused at
/// Confirm or replaced by another; a step that faults in an unexpected way ends as failed, with a report and the panel's follow-up. No process
/// starts: the steps are a script.
/// </summary>
public sealed class DiscoverReviewStateTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly AppServices _services;

    public DiscoverReviewStateTests()
    {
        _services = TestServices.Create(_temp);
    }

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    private static CliInvocation Done(IReadOnlyList<string> argv, int exit)
    {
        var invocation = InvocationFactory.Create(retainFullOutput: true, argv.ToArray());
        InvocationFactory.Finish(invocation, exit);
        return invocation;
    }

    private static DiscoverStep[] Steps(string name) => new[] { new DiscoverStep(new[] { "registry", "sync", name, "--json" }, "Sync it.") };

    [Fact]
    public void A_review_replaced_while_it_waits_for_a_decision_is_cancelled_not_dropped()
    {
        var review = new DiscoverActionReview(_services);
        var cancelledA = 0;
        var cancelledB = 0;
        review.Open("Sync a?", "Syncs a.", Steps("a"), onCancelled: () => cancelledA++);
        Assert.True(review.IsConfirming);

        review.Open("Sync b?", "Syncs b.", Steps("b"), onCancelled: () => cancelledB++);

        Assert.Equal(1, cancelledA);
        Assert.True(review.IsConfirming);
        Assert.Equal("Sync b?", review.CommandReview!.Title);

        review.DismissCommand.Execute(null);
        Assert.Equal(1, cancelledA);
        Assert.Equal(1, cancelledB);
        Assert.False(review.IsOpen);
    }

    [Fact]
    public async Task A_review_refused_at_confirm_ran_nothing_so_closing_it_is_a_cancel()
    {
        var review = new DiscoverActionReview(_services)
        {
            RunGuard = () => "Changes are off: the list is old.",
            RunStep = (_, argv, _) => throw new InvalidOperationException("must not run"),
        };
        var cancelled = 0;
        review.Open("Sync a?", "Syncs a.", Steps("a"), onCancelled: () => cancelled++);

        await review.ConfirmCommand.ExecuteAsync(null);
        Assert.True(review.IsFinished);
        Assert.Equal(0, cancelled);

        review.DismissCommand.Execute(null);
        Assert.Equal(1, cancelled);
    }

    [Fact]
    public async Task A_finished_review_is_not_cancelled_when_closed()
    {
        var review = new DiscoverActionReview(_services)
        {
            RunStep = (_, argv, _) => Task.FromResult(Done(argv, 0)),
        };
        var cancelled = 0;
        review.Open("Sync a?", "Syncs a.", Steps("a"), onCancelled: () => cancelled++);

        await review.ConfirmCommand.ExecuteAsync(null);
        review.DismissCommand.Execute(null);

        Assert.Equal(0, cancelled);
    }

    [Fact]
    public async Task A_step_that_throws_something_unexpected_ends_as_failed_with_a_report_and_the_follow_up()
    {
        var gate = new TaskCompletionSource<CliInvocation>();
        var review = new DiscoverActionReview(_services)
        {
            RunStep = (_, _, _) => gate.Task,
        };
        var finished = new List<DiscoverReviewResult>();
        review.Open(
            "Sync a?",
            "Syncs a.",
            Steps("a"),
            result =>
            {
                finished.Add(result);
                return Task.CompletedTask;
            });

        var run = review.ConfirmCommand.ExecuteAsync(null);
        Assert.True(review.IsRunning);

        // A running review cannot be replaced.
        review.Open("Sync b?", "Syncs b.", Steps("b"));
        Assert.Equal("Sync a?", review.CommandReview!.Title);

        gate.SetException(new InvalidOperationException("fixture fault"));
        await run;

        Assert.False(review.IsRunning);
        Assert.True(review.IsFinished);
        Assert.Equal("Bad", review.ResultKey);
        Assert.StartsWith("Did not finish.", review.ResultText, StringComparison.Ordinal);
        Assert.Contains("fixture fault", review.CommandReview.Steps[0].StatusText, StringComparison.Ordinal);
        var result = Assert.Single(finished);
        Assert.False(result.Succeeded);
    }
}
