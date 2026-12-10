using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Cli;

namespace DefenseClaw.App.Tests.Govern;

/// <summary>
/// One activity at a time on a Govern panel (CUST-507): a read, a state-changing command and a detail read never overlap, so one ending
/// can never clear the busy state of another and a second change can never be confirmed while the first runs. The CLI is a script with
/// gates the test opens (no process, no sleeps); every name is synthetic.
/// </summary>
public sealed class GovernActivityTests : IDisposable
{
    private const string McpJson = """[{"name": "docs", "connector": "claudecode"}, {"name": "wiki", "connector": "claudecode"}]""";

    private const string SkillJson = """[{"name": "pdf-tools"}, {"name": "csv-tools"}]""";

    private readonly TempDirectory _temp = new();
    private readonly AppServices _services;

    public GovernActivityTests()
    {
        _services = TestServices.Create(_temp);
    }

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    /// <summary>A scripted CLI whose list reads and commands can each be held at a gate.</summary>
    private sealed class Cli
    {
        public List<string> Calls { get; } = new();

        public string Json { get; init; } = McpJson;

        public TaskCompletionSource? ListGate { get; set; }

        public TaskCompletionSource? CommandGate { get; set; }

        public Exception? CommandThrows { get; set; }

        public bool ListFails { get; set; }

        public int CommandExit { get; set; }

        public IEnumerable<string> Lists => Calls.Where(c => c.Contains(" list ", StringComparison.Ordinal));

        public IEnumerable<string> Mutations => Calls.Where(c => !c.Contains(" list ", StringComparison.Ordinal));

        public async Task<CliInvocation> Handle(IReadOnlyList<string> argv)
        {
            Calls.Add(string.Join(' ', argv));
            if (argv.Count >= 2 && argv[1] == "list")
            {
                if (ListGate is { } listGate)
                {
                    await listGate.Task;
                }

                return ListFails
                    ? Result(2, argv, (CliStream.StandardError, "Traceback: fixture failure"))
                    : Result(0, argv, (CliStream.StandardOutput, Json));
            }

            if (CommandGate is { } gate)
            {
                await gate.Task;
            }

            if (CommandThrows is { } ex)
            {
                throw ex;
            }

            return CommandExit == 0
                ? Result(0, argv, (CliStream.StandardOutput, "{}"))
                : Result(CommandExit, argv, (CliStream.StandardError, "Error: fixture refusal"));
        }
    }

    private static CliInvocation Result(int exit, IReadOnlyList<string> argv, params (CliStream Stream, string Text)[] lines)
    {
        var invocation = InvocationFactory.Create(retainFullOutput: true, argv.ToArray());
        foreach (var (stream, text) in lines)
        {
            InvocationFactory.Append(invocation, text, stream);
        }

        InvocationFactory.Finish(invocation, exit);
        return invocation;
    }

    private async Task<(GovernPanelViewModelBase Vm, Cli Cli)> LoadedPanel(bool skills = false)
    {
        var cli = new Cli { Json = skills ? SkillJson : McpJson };
        GovernPanelViewModelBase vm = skills ? new SkillsPanelViewModel(_services) : new McpsPanelViewModel(_services);
        vm.RunCli = (argv, _) => cli.Handle(argv);
        vm.ScannerFinder = _ => Task.FromResult<string?>(@"C:\scanners\scanner.exe");
        await vm.InitializeAsync();
        Assert.Equal(GovernState.Loaded, vm.State);
        Assert.True(vm.IsDataTrusted);
        return (vm, cli);
    }

    private static void Act(GovernPanelViewModelBase vm, GovernRow row, GovernVerbs verb) => ((IGovernRowHost)vm).OnRowAction(row, verb);

    [Fact]
    public async Task F5_during_a_running_command_starts_no_read_and_a_second_change_cannot_be_reviewed_or_run()
    {
        var (vm, cli) = await LoadedPanel();
        var docs = vm.Rows.Single(r => r.Name == "docs");
        var wiki = vm.Rows.Single(r => r.Name == "wiki");

        cli.CommandGate = new TaskCompletionSource();
        Act(vm, docs, GovernVerbs.Block);
        Assert.True(vm.IsConfirmOpen);
        var first = vm.ConfirmYesCommand.ExecuteAsync(null);
        Assert.Equal(GovernActivity.Mutating, vm.Activity);

        // F5 asks CanExecute; the refresh is also driven straight (as activation and a scope change do) and must not run beside the command.
        Assert.False(vm.RefreshCommand.CanExecute(null));
        var refresh = vm.RefreshCommand.ExecuteAsync(null);
        Assert.Single(cli.Lists);
        Assert.True(vm.IsBusy);
        Assert.Equal(GovernActivity.Mutating, vm.Activity);

        // The second change is refused at the row and nothing opens.
        Act(vm, wiki, GovernVerbs.Block);
        Assert.False(vm.IsConfirmOpen);
        Assert.Equal("Please wait", vm.ResultTitle);

        cli.CommandGate.SetResult();
        await first;
        await refresh;

        // One command, then one read (the post-success read and the remembered refresh are the same read).
        Assert.Equal(new[] { "mcp block --connector claudecode -- docs" }, cli.Mutations);
        Assert.Equal(2, cli.Lists.Count());
        Assert.Equal(GovernActivity.Idle, vm.Activity);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task A_review_opened_before_a_read_cannot_be_confirmed_until_the_read_ends()
    {
        var (vm, cli) = await LoadedPanel();
        Act(vm, vm.Rows.Single(r => r.Name == "docs"), GovernVerbs.Block);
        Assert.True(vm.IsConfirmOpen);

        cli.ListGate = new TaskCompletionSource();
        var read = vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(GovernActivity.Reading, vm.Activity);

        Assert.False(vm.ConfirmYesCommand.CanExecute(null));
        await vm.ConfirmYesCommand.ExecuteAsync(null);
        Assert.Empty(cli.Mutations);
        Assert.True(vm.IsConfirmOpen);
        Assert.Equal("Please wait", vm.ResultTitle);

        cli.ListGate.SetResult();
        await read;
        Assert.True(vm.ConfirmYesCommand.CanExecute(null));

        await vm.ConfirmYesCommand.ExecuteAsync(null);
        Assert.Equal(new[] { "mcp block --connector claudecode -- docs" }, cli.Mutations);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task A_read_asked_for_during_a_detail_read_runs_after_it_and_the_busy_state_holds_until_both_end()
    {
        var (vm, cli) = await LoadedPanel(skills: true);
        cli.CommandGate = new TaskCompletionSource();
        Act(vm, vm.Rows.Single(r => r.Name == "pdf-tools"), GovernVerbs.Info);
        Assert.Equal(GovernActivity.Inspecting, vm.Activity);

        cli.ListGate = new TaskCompletionSource();
        _ = vm.RefreshCommand.ExecuteAsync(null);
        Assert.Single(cli.Lists);

        cli.CommandGate.SetResult();
        Assert.Equal(GovernActivity.Reading, vm.Activity);
        Assert.True(vm.IsBusy);
        Assert.True(vm.IsOutputOpen);

        cli.ListGate.SetResult();
        Assert.Equal(2, cli.Lists.Count());
        Assert.Equal(GovernActivity.Idle, vm.Activity);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task A_detail_read_that_throws_something_unexpected_still_runs_the_read_asked_for_during_it()
    {
        var (vm, cli) = await LoadedPanel(skills: true);
        cli.CommandGate = new TaskCompletionSource();
        cli.CommandThrows = new InvalidOperationException("fixture fault");
        Act(vm, vm.Rows.Single(r => r.Name == "pdf-tools"), GovernVerbs.Info);
        Assert.Equal(GovernActivity.Inspecting, vm.Activity);

        // A Refresh asked for while the detail read runs is remembered.
        _ = vm.RefreshCommand.ExecuteAsync(null);
        Assert.Single(cli.Lists);

        cli.CommandGate.SetResult();

        Assert.Equal("Command failed", vm.ResultTitle);
        Assert.Contains("fixture fault", vm.ResultMessage, StringComparison.Ordinal);
        Assert.Equal(2, cli.Lists.Count());
        Assert.Equal(GovernActivity.Idle, vm.Activity);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task A_command_that_throws_something_unexpected_is_shown_as_failed_and_the_list_is_read_again()
    {
        var (vm, cli) = await LoadedPanel();
        cli.CommandThrows = new InvalidOperationException("fixture fault");
        Act(vm, vm.Rows.Single(r => r.Name == "docs"), GovernVerbs.Block);

        await vm.ConfirmYesCommand.ExecuteAsync(null);

        Assert.Equal("Command failed", vm.ResultTitle);
        Assert.Contains("fixture fault", vm.ResultMessage, StringComparison.Ordinal);
        Assert.Equal(2, cli.Lists.Count());
        Assert.Equal(GovernActivity.Idle, vm.Activity);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task A_failed_command_says_the_list_is_read_again_only_when_a_refresh_asked_during_it_runs()
    {
        var (vm, cli) = await LoadedPanel();
        cli.CommandExit = 1;

        // No refresh asked: the list stays as it was and the result says so.
        Act(vm, vm.Rows.Single(r => r.Name == "docs"), GovernVerbs.Block);
        await vm.ConfirmYesCommand.ExecuteAsync(null);
        Assert.Equal("Command failed", vm.ResultTitle);
        Assert.Contains("The list was not re-read.", vm.ResultMessage, StringComparison.Ordinal);
        Assert.Single(cli.Lists);

        // A refresh asked while the command runs is remembered and runs after it: the result must not say the list was not re-read.
        cli.CommandGate = new TaskCompletionSource();
        Act(vm, vm.Rows.Single(r => r.Name == "wiki"), GovernVerbs.Block);
        var run = vm.ConfirmYesCommand.ExecuteAsync(null);
        _ = vm.RefreshCommand.ExecuteAsync(null);
        Assert.Single(cli.Lists);
        cli.CommandGate.SetResult();
        await run;

        Assert.Equal("Command failed", vm.ResultTitle);
        Assert.DoesNotContain("not re-read", vm.ResultMessage, StringComparison.Ordinal);
        Assert.Contains("The list is read again.", vm.ResultMessage, StringComparison.Ordinal);
        Assert.Equal(2, cli.Lists.Count());
        Assert.Equal(GovernActivity.Idle, vm.Activity);
    }

    [Fact]
    public async Task A_hard_failure_after_a_soft_one_does_not_keep_the_last_good_read_warning()
    {
        var (vm, cli) = await LoadedPanel();
        cli.ListFails = true;
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.True(vm.HasRefreshWarning);
        Assert.Equal(GovernState.Loaded, vm.State);

        // A different scope has no good read to fall back on: the error state, and no warning about rows that are gone.
        vm.SelectedConnector = "codex";

        Assert.Equal(GovernState.Error, vm.State);
        Assert.False(vm.HasRefreshWarning);
    }
}
