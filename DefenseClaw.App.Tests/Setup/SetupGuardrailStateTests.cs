using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Cli;

namespace DefenseClaw.App.Tests.Setup;

/// <summary>
/// The Setup hub's guardrail controls (CUST-507): the connector a review was opened for is the connector the confirmed command
/// names, whatever a read that lands while the review is open does to the scope combo; and a read asked for while another is in
/// flight runs after it instead of being dropped. The CLI is a scripted delegate with gates, so no process starts and every
/// interleaving is driven by hand.
/// </summary>
public sealed class SetupGuardrailStateTests : IDisposable
{
    private const string TwoConnectors =
        "  * enabled:    yes\n" +
        "      Connector    Key         State    Mode     Fail    Rule pack  HILT  Scan        Judge\n" +
        "      -----------  ----------  -------  -------  ------  ---------  ----  ----------  -----\n" +
        "      Claude Code  claudecode  enabled  observe  closed  default    off   regex_only  off  \n" +
        "      Codex        codex       enabled  action   open    strict     on    regex_only  on   \n" +
        "  * port:       4000\n";

    /// <summary>A status whose roster could not be read: the scope combo falls back to "All connectors".</summary>
    private const string NoRoster = "  * enabled:    yes\n  * port:       4000\n";

    private readonly TempDirectory _temp = new();
    private readonly AppServices _services;

    public SetupGuardrailStateTests()
    {
        _services = TestServices.Create(_temp);
    }

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    private static CliInvocation Finished(IReadOnlyList<string> argv, string stdout, int exit = 0)
    {
        var invocation = InvocationFactory.Create(false, argv.ToArray());
        foreach (var line in stdout.Split('\n'))
        {
            InvocationFactory.Append(invocation, line);
        }

        InvocationFactory.Finish(invocation, exit);
        return invocation;
    }

    [Fact]
    public void A_read_that_resets_the_scope_while_the_review_is_open_does_not_widen_the_change_to_every_connector()
    {
        StaThread.Run(() =>
        {
            var vm = new SetupPanelViewModel(_services);
            var status = TwoConnectors;
            var ran = new List<string>();
            vm.GuardrailRun = (argv, _) =>
            {
                ran.Add(string.Join(' ', argv));
                return Task.FromResult(Finished(argv, argv[1] == "status" ? status : "done"));
            };

            vm.LoadGuardrailAsync().GetAwaiter().GetResult();
            vm.SelectedGuardrailScope = vm.GuardrailScopes.Single(s => s.Key == "codex");

            vm.EnableGuardrailCommand.Execute(null);
            Assert.Equal("Enable the guardrail for Codex?", vm.GuardrailReview!.Title);
            Assert.Equal("defenseclaw guardrail enable --yes --connector codex", vm.GuardrailReview.CommandText);

            // F5 or a panel switch reads the posture while the review is open; this read finds no roster and the combo goes back to all.
            status = NoRoster;
            vm.LoadGuardrailAsync().GetAwaiter().GetResult();
            Assert.Equal(string.Empty, vm.SelectedGuardrailScope!.Key);

            // The restart checkbox rebuilds the shown command; it still names the reviewed connector.
            vm.GuardrailRestartAfter = false;
            Assert.Equal("defenseclaw guardrail enable --yes --connector codex --no-restart", vm.GuardrailReview!.CommandText);
            vm.GuardrailRestartAfter = true;

            vm.ConfirmGuardrailCommand.ExecuteAsync(null).GetAwaiter().GetResult();

            Assert.Contains("guardrail enable --yes --connector codex", ran);
            Assert.DoesNotContain("guardrail enable --yes", ran);
        });
    }

    [Fact]
    public void A_review_opened_for_all_connectors_stays_for_all_connectors()
    {
        StaThread.Run(() =>
        {
            var vm = new SetupPanelViewModel(_services);
            var ran = new List<string>();
            vm.GuardrailRun = (argv, _) =>
            {
                ran.Add(string.Join(' ', argv));
                return Task.FromResult(Finished(argv, argv[1] == "status" ? TwoConnectors : "done"));
            };

            vm.LoadGuardrailAsync().GetAwaiter().GetResult();
            vm.DisableGuardrailCommand.Execute(null);

            // The combo is behind the review's scrim; a selection that changes anyway (a binding, a test) does not reach the reviewed command.
            vm.SelectedGuardrailScope = vm.GuardrailScopes.Single(s => s.Key == "claudecode");
            vm.ConfirmGuardrailCommand.ExecuteAsync(null).GetAwaiter().GetResult();

            Assert.Contains("guardrail disable --yes", ran);
            Assert.DoesNotContain(ran, r => r.Contains("--connector", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void A_read_asked_for_while_one_is_in_flight_runs_after_it_instead_of_being_dropped()
    {
        StaThread.Run(() =>
        {
            var vm = new SetupPanelViewModel(_services);
            var gate = new TaskCompletionSource<CliInvocation>();
            var reads = 0;
            vm.GuardrailRun = (argv, _) =>
            {
                reads++;
                return reads == 1 ? gate.Task : Task.FromResult(Finished(argv, TwoConnectors));
            };

            var first = vm.LoadGuardrailAsync();

            // The post-change re-read arrives while the first (pre-change) read is still out.
            var second = vm.LoadGuardrailAsync();
            Assert.False(second.IsCompleted);
            Assert.Equal(1, reads);

            gate.SetResult(Finished(new[] { "guardrail", "status" }, NoRoster));

            Assert.True(first.IsCompleted && second.IsCompleted);
            Assert.Equal(2, reads);
            Assert.Equal(2, vm.GuardrailRows.Count);
            Assert.False(vm.IsGuardrailBusy);
        });
    }
}
