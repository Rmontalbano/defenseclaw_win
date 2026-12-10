using System.ComponentModel;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels.ConfigEditor;

namespace DefenseClaw.App.Tests.ConfigEditor;

/// <summary>
/// The config editor's load against its other modes (CUST-507): a load closes the save review it makes stale; two loads never run side by
/// side (the second is run after the first, and IsLoading covers both); a Reload pressed during a save waits for the save; and the "Review the
/// difference" button cannot open its review over the save review. The masked source read is a gate the test opens, so every interleaving is
/// driven by hand; nothing outside the scratch directory is touched.
/// </summary>
public sealed class ConfigEditorLoadStateTests
{
    [Fact]
    public async Task A_reload_that_discards_the_edits_closes_the_save_review_that_described_them()
    {
        using var harness = await ConfigEditorHarness.LoadAsync();
        var vm = harness.ViewModel;
        vm.RawText = harness.Raw.Replace("model: gpt-4o", "model: gpt-4.1", StringComparison.Ordinal);
        await vm.ReviewAndSaveCommand.ExecuteAsync(null);
        Assert.True(vm.IsReviewing);

        vm.UnsavedChangesPrompt = _ => Task.FromResult(UnsavedChangesChoice.Discard);
        await vm.ReloadCommand.ExecuteAsync(null);

        Assert.Equal(harness.Raw, vm.RawText);
        Assert.False(vm.IsReviewing);
        Assert.Null(vm.Review);
    }

    [Fact]
    public async Task A_load_asked_for_while_one_runs_runs_after_it_and_loading_covers_both()
    {
        using var harness = await ConfigEditorHarness.LoadAsync();
        var vm = harness.ViewModel;
        var masked = LineEndings.With(ConfigSamples.MaskedSource, harness.Eol);
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var unanswered = 0;
        var violations = new List<string>();

        vm.FormSourceOverride = async _ =>
        {
            reads++;
            if (!vm.IsLoading)
            {
                violations.Add($"read {reads} ran while the editor did not say it was loading");
            }

            if (reads > 1)
            {
                return masked;
            }

            unanswered++;
            reached.SetResult();
            var text = await gate.Task;
            unanswered--;
            return text;
        };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConfigEditorWindowViewModel.IsLoading) && !vm.IsLoading && unanswered > 0)
            {
                violations.Add("loading was cleared while a load was still reading");
            }
        };

        var first = vm.ReloadDiscardingEditsCommand.ExecuteAsync(null);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = vm.ReloadCommand.ExecuteAsync(null);

        gate.SetResult(masked);
        await first;
        await second;

        Assert.Empty(violations);
        Assert.Equal(2, reads);
        Assert.False(vm.IsLoading);
    }

    [Fact]
    public async Task A_reload_pressed_while_a_save_runs_waits_for_the_save()
    {
        using var harness = await ConfigEditorHarness.LoadAsync();
        var vm = harness.ViewModel;
        var masked = LineEndings.With(ConfigSamples.MaskedSource, harness.Eol);
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var violations = new List<string>();

        // The save's own re-read of the masked source (after the write) is held open, so the save is still running.
        vm.FormSourceOverride = _ =>
        {
            if (vm.IsSaving && !reached.Task.IsCompleted)
            {
                reached.SetResult();
                return gate.Task;
            }

            return Task.FromResult(masked);
        };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConfigEditorWindowViewModel.IsLoading) && vm.IsLoading && vm.IsSaving)
            {
                violations.Add("a load started while the save was still running");
            }
        };

        var edited = harness.Raw.Replace("model: gpt-4o", "model: gpt-4.1", StringComparison.Ordinal);
        vm.RawText = edited;
        var save = vm.SaveCommand.ExecuteAsync(null);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(vm.IsSaving);

        // The changed-on-disk notice's Reload is not covered by the save; it is pressed now.
        var reload = vm.ReloadDiscardingEditsCommand.ExecuteAsync(null);

        gate.SetResult(masked);
        await save;
        await reload;

        Assert.Empty(violations);
        Assert.False(vm.IsSaving);
        Assert.False(vm.IsLoading);
        Assert.Equal(LineEndings.Normalize(edited), LineEndings.Normalize(vm.RawText));
    }

    [Fact]
    public async Task The_external_change_review_does_not_open_over_the_save_review()
    {
        using var harness = await ConfigEditorHarness.LoadAsync();
        var vm = harness.ViewModel;
        vm.RawText = harness.Raw.Replace("model: gpt-4o", "model: gpt-4.1", StringComparison.Ordinal);
        harness.WriteConfigExternally(harness.Raw.Replace("mode: observe", "mode: action", StringComparison.Ordinal));
        await vm.HandleDiskChangeAsync();
        Assert.True(vm.ShowExternalChangeBanner);

        await vm.ReviewAndSaveCommand.ExecuteAsync(null);
        Assert.True(vm.IsReviewing);

        await vm.ReviewExternalChangeCommand.ExecuteAsync(null);

        Assert.False(vm.IsReviewingExternalChange);
        Assert.True(vm.IsReviewing);
    }
}
