using System.Security;
using DefenseClaw.App.Services;
using DefenseClaw.App.Services.Wizards;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels.Wizards;
using DefenseClaw.Core.Cli;
using DefenseClaw.Core.Config;

namespace DefenseClaw.App.Tests.Wizards;

/// <summary>
/// The wizard's run machine (CUST-507): a run that throws something the wizard does not name ends as a failed run, never as "Running…" over a
/// finished one; and Back is refused while a run is in flight even when the caller does not ask the button. The run of <c>keys set</c> is a
/// fake (the first step of the LLM wizard's plan), so nothing starts.
/// </summary>
public sealed class WizardRunStateTests
{
    private const string Name = "EXAMPLE_LLM_KEY";

    private static SecureString Secure(string text)
    {
        var secure = new SecureString();
        foreach (var c in text)
        {
            secure.AppendChar(c);
        }

        return secure;
    }

    private static WizardFieldViewModel Field(WizardViewModel vm, string flag) =>
        vm.Steps.SelectMany(s => s.Fields).First(f => f.Field.Flag == flag);

    private static WizardViewModel Open(AppServices services, WizardDefinition definition)
    {
        var vm = new WizardViewModel(services, definition, new NeverDocker(), (_, _) => null) { PtyAvailable = () => true };
        Assert.True(vm.SelectGoal("main"));
        Field(vm, "--provider").Value = "openai";
        Field(vm, "--model").Value = "example-model";
        Field(vm, "--api-key-env").Value = Name;
        Field(vm, "--api-key").SetEntry(Secure("synthetic-llm-key-0452"));

        for (var i = 0; i < 30 && !vm.IsReview; i++)
        {
            vm.Next();
        }

        Assert.True(vm.IsReview);
        return vm;
    }

    private sealed class NeverDocker : IDockerProbe
    {
        public Task<DockerStatus> ProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new DockerStatus(DockerState.Unknown, "Docker was not looked at.", Array.Empty<string>()));
    }

    [Fact]
    public async Task A_run_that_throws_an_unexpected_exception_ends_as_a_failed_run()
    {
        var definition = await CatalogHelp.RealAsync("llm");
        using var temp = new TempDirectory();
        StaThread.Run(() =>
        {
            using var services = TestServices.Create(temp);
            using var vm = Open(services, definition);
            vm.RunSet = (_, _, _) => throw new InvalidOperationException("synthetic fault");

            vm.ExecuteCommand.ExecuteAsync(null).GetAwaiter().GetResult();

            Assert.False(vm.IsRunning);
            Assert.True(vm.HasRun);
            Assert.False(vm.LastRunSucceeded);
            Assert.Equal("failed", vm.ExitBadgeText);
            Assert.Equal("Bad", vm.ExitBadgeKey);
            Assert.StartsWith("The run failed: synthetic fault", vm.ResultMessage, StringComparison.Ordinal);
            Assert.DoesNotContain("Running", vm.ResultMessage, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Back_is_refused_while_a_run_is_in_flight()
    {
        var definition = await CatalogHelp.RealAsync("llm");
        using var temp = new TempDirectory();
        StaThread.Run(() =>
        {
            using var services = TestServices.Create(temp);
            using var vm = Open(services, definition);
            var page = vm.PageIndex;
            var pageDuringRun = -1;
            vm.RunSet = (name, _, _) =>
            {
                vm.Back();
                pageDuringRun = vm.PageIndex;
                return Task.FromResult(new SecretPtyResult(SecretPtyOutcome.Cancelled, null, 0, 1, "stopped"));
            };

            vm.ExecuteCommand.ExecuteAsync(null).GetAwaiter().GetResult();

            Assert.Equal(page, pageDuringRun);
            Assert.True(vm.IsReview);
        });
    }
}
