using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Cli;

namespace DefenseClaw.App.Tests.Govern;

/// <summary>
/// Registries' read of the sources (CUST-507): a retry after a failed read keeps saying the read failed until it has an answer, and never
/// flashes "No registry sources" on the way. The CLI is a script with a gate the test opens; every value is synthetic.
/// </summary>
public sealed class RegistriesRetryStateTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly AppServices _services;

    public RegistriesRetryStateTests()
    {
        _services = TestServices.Create(_temp);
    }

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    private static CliInvocation List(int exit, string text, CliStream stream)
    {
        var invocation = InvocationFactory.Create(retainFullOutput: true, "registry", "list", "--json");
        InvocationFactory.Append(invocation, text, stream);
        InvocationFactory.Finish(invocation, exit);
        return invocation;
    }

    [Fact]
    public async Task A_retry_after_a_failed_read_does_not_say_no_sources_while_it_runs()
    {
        var calls = 0;
        var gate = new TaskCompletionSource();
        var vm = new RegistriesPanelViewModel(_services)
        {
            ReadSources = async (_, _) =>
            {
                if (++calls == 1)
                {
                    return List(2, "Traceback: fixture failure", CliStream.StandardError);
                }

                await gate.Task;
                return List(0, "[]", CliStream.StandardOutput);
            },
        };

        await vm.InitializeAsync();
        Assert.True(vm.ShowUnavailable);
        Assert.False(vm.ShowNotConfigured);

        var retry = vm.RefreshCommand.ExecuteAsync(null);
        Assert.True(vm.IsLoading);
        Assert.False(vm.ShowNotConfigured);
        Assert.True(vm.ShowUnavailable);

        gate.SetResult();
        await retry;

        // The answer came: there are none.
        Assert.False(vm.HasCliError);
        Assert.True(vm.ShowNotConfigured);
    }
}
