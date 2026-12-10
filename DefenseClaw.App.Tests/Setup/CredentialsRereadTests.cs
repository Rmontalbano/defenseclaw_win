using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Cli;

namespace DefenseClaw.App.Tests.Setup;

/// <summary>
/// The Credentials card's list read (CUST-507): the re-read that coming back from a console asks for is not dropped when another read is
/// already out. That read may have started before the value was typed, so it runs once more and the newer list is what shows.
/// </summary>
public sealed class CredentialsRereadTests : IDisposable
{
    private const string Missing = """
        [{"env_name": "EXAMPLE_JUDGE_KEY", "canonical_env_name": "EXAMPLE_JUDGE_KEY", "feature": "LLM judge", "description": "d", "requirement": "required", "source": "unset", "set": false}]
        """;

    private const string Stored = """
        [{"env_name": "EXAMPLE_JUDGE_KEY", "canonical_env_name": "EXAMPLE_JUDGE_KEY", "feature": "LLM judge", "description": "d", "requirement": "required", "source": "dotenv", "set": true}]
        """;

    private readonly TempDirectory _temp = new();
    private readonly AppServices _services;

    public CredentialsRereadTests()
    {
        _services = TestServices.Create(_temp);
    }

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    private static CliInvocation Finished(IReadOnlyList<string> argv, string stdout)
    {
        var invocation = InvocationFactory.Create(retainFullOutput: true, argv.ToArray());
        foreach (var line in stdout.Split('\n'))
        {
            InvocationFactory.Append(invocation, line.TrimEnd('\r'));
        }

        InvocationFactory.Finish(invocation, 0);
        return invocation;
    }

    [Fact]
    public void A_refresh_asked_for_while_a_read_is_in_flight_runs_after_it_and_the_caller_waits_for_it()
    {
        var gate = new TaskCompletionSource<CliInvocation>();
        var reads = 0;
        var loaded = 0;
        var credentials = new CredentialsViewModel(_services, new CredentialTerminal(_services.Paths))
        {
            RunRead = argv => ++reads == 1 ? gate.Task : Task.FromResult(Finished(argv, Stored)),
        };
        credentials.Loaded += (_, _) => loaded++;

        // The page came on screen: a read starts. The operator then stores a key and a second refresh is asked for.
        var first = credentials.RefreshAsync();
        var second = credentials.RefreshAsync();

        Assert.False(second.IsCompleted);
        Assert.True(credentials.IsLoading);
        Assert.Equal(1, reads);

        // The first read answers with the list as it was before the key was stored.
        gate.SetResult(Finished(new[] { "keys", "list", "--json" }, Missing));

        Assert.True(first.IsCompleted && second.IsCompleted);
        Assert.Equal(2, reads);
        Assert.Equal(0, credentials.MissingRequiredCount);
        Assert.False(credentials.IsLoading);
        Assert.Equal(1, loaded);
    }
}
