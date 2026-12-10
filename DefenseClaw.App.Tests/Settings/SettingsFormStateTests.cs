using DefenseClaw.App.Services;
using DefenseClaw.App.Services.Settings;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Audit;

namespace DefenseClaw.App.Tests.Settings;

/// <summary>
/// The Settings form against the store (CUST-507): a toggle on this page (or the tray's Pause) writes the store, and the reload that follows
/// copies in only the sections that changed, so a developer-runtime or archive path that is half typed and waits for its Apply stays. And an
/// archive Apply whose check lands after a Clear (or a newer Apply) saves nothing.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class SettingsFormStateTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly AppServices _services;

    public SettingsFormStateTests()
    {
        _services = TestServices.Create(_temp);
    }

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    private SettingsPanelViewModel Build() =>
        UiThread.Run(() => new SettingsPanelViewModel(_services, hooks: null, new FakePlatform().Build()));

    [Fact]
    public void A_toggle_on_the_page_does_not_wipe_paths_that_are_typed_but_not_applied()
    {
        var vm = Build();
        UiThread.Run(() => vm.SetActive(true));
        try
        {
            UiThread.Run(() =>
            {
                vm.RuntimeCliPath = @"D:\half\typed\defenseclaw.exe";
                vm.RuntimeHomeDirectory = @"D:\half\home";
                vm.ArchivePathText = @"D:\half\audit-old.db";

                // The page's own switches write the store, and the page follows the store.
                vm.NotifyHigh = !vm.NotifyHigh;
                vm.CloseToTray = !vm.CloseToTray;
            });
            Assert.True(_services.Monitor.SetPaused(true));
            UiThread.WaitFor(() => vm.IsMonitoringPaused, "the page to show the pause", timeoutMilliseconds: 5_000);

            Assert.Equal(@"D:\half\typed\defenseclaw.exe", vm.RuntimeCliPath);
            Assert.Equal(@"D:\half\home", vm.RuntimeHomeDirectory);
            Assert.Equal(@"D:\half\audit-old.db", vm.ArchivePathText);

            // A change to the developer section itself (another writer, a hand edit) is still copied in.
            Assert.True(_services.Settings.Update(s => s with { Developer = s.Developer with { CliPath = @"D:\elsewhere\defenseclaw.exe" } }));
            UiThread.WaitFor(() => vm.RuntimeCliPath == @"D:\elsewhere\defenseclaw.exe", "the page to show the stored CLI path", timeoutMilliseconds: 5_000);
            Assert.Equal(@"D:\half\audit-old.db", vm.ArchivePathText);
        }
        finally
        {
            UiThread.Run(() => vm.SetActive(false));
        }
    }

    [Fact]
    public async Task An_archive_check_that_lands_after_a_clear_does_not_add_the_archive_back()
    {
        Assert.True(_services.Settings.Update(s => s with { Archive = s.Archive with { Path = @"D:\archives\saved.db" } }));
        var vm = Build();
        var gate = new TaskCompletionSource<AuditArchiveCheck>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.InspectArchive = (_, _) => gate.Task;

        UiThread.Run(() =>
        {
            vm.ArchivePathText = @"D:\archives\newer.db";
            _ = vm.ApplyArchiveCommand.ExecuteAsync(null);
            Assert.Equal("Checking the archive…", vm.ArchiveMessage);
            Assert.True(vm.ClearArchiveCommand.CanExecute(null));
            vm.ClearArchiveCommand.Execute(null);
        });

        gate.SetResult(new AuditArchiveCheck(@"D:\archives\newer.db", null, null, 29));
        await vm.LastArchiveApply;
        UiThread.Run(UiThread.Settle);

        Assert.Null(_services.Settings.Current.Archive.Path);
        Assert.Equal(string.Empty, vm.SavedArchivePath);
        Assert.Equal("The archive is no longer used. The file was not changed.", vm.ArchiveMessage);
    }

    [Fact]
    public async Task Of_two_applies_the_later_one_decides_even_when_the_earlier_check_lands_last()
    {
        var vm = Build();
        var slow = new TaskCompletionSource<AuditArchiveCheck>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.InspectArchive = (path, _) => path.EndsWith("first.db", StringComparison.Ordinal)
            ? slow.Task
            : Task.FromResult(new AuditArchiveCheck(path, null, null, 29));

        Task first = Task.CompletedTask;
        UiThread.Run(() =>
        {
            vm.ArchivePathText = @"D:\archives\first.db";
            first = vm.ApplyArchiveCommand.ExecuteAsync(null);
            vm.ArchivePathText = @"D:\archives\second.db";
        });

        // The command refuses a second run while the first is out; the method is what a second Apply would reach.
        await UiThread.Run(() => vm.ApplyArchiveCommand.CanExecute(null) ? vm.ApplyArchiveCommand.ExecuteAsync(null) : RunApply(vm));
        Assert.Equal(@"D:\archives\second.db", _services.Settings.Current.Archive.Path);

        slow.SetResult(new AuditArchiveCheck(@"D:\archives\first.db", null, null, 29));
        await first;
        UiThread.Run(UiThread.Settle);

        Assert.Equal(@"D:\archives\second.db", _services.Settings.Current.Archive.Path);
    }

    private static Task RunApply(SettingsPanelViewModel vm)
    {
        var method = typeof(SettingsPanelViewModel).GetMethod("ApplyArchiveAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        return (Task)method.Invoke(vm, null)!;
    }
}
