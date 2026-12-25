using System.Text.Json;
using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Gateway.Models;
using DefenseClaw.Core.Install;

namespace DefenseClaw.App.Tests.Overview;

/// <summary>The Emergency Stop row of "What needs attention" (runtime 1.0.14, CUST-538). Synthetic <c>/health</c> only; no stop is ever started.</summary>
[Collection(UiCollection.Name)]
public sealed class EmergencyStopAttentionTests : IDisposable
{
    private const string NoStop = "{\"state\":\"running\",\"details\":{\"active\":false,\"active_count\":0,\"epoch\":0}}";

    private readonly TempDirectory _temp = new();
    private AppServices? _services;

    public void Dispose()
    {
        _services?.Dispose();
        _temp.Dispose();
    }

    private OverviewPanelViewModel Panel()
    {
        _services = TestServices.Create(_temp);
        return new OverviewPanelViewModel(_services);
    }

    private static GatewaySnapshot Snapshot(string? block, int criticalAlerts = 0) => new()
    {
        State = AppGatewayState.Running,
        Install = InstallState.Running,
        Detail = "ok",
        Health = JsonSerializer.Deserialize<GatewayHealth>(
            "{\"uptime_ms\":600000,\"api\":{\"state\":\"running\"}" + (block is null ? string.Empty : ",\"emergency_stop\":" + block) + "}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!,
        CriticalAlertCount = criticalAlerts,
        PolledAt = DateTimeOffset.UtcNow,
    };

    private static string Active(string mode, int count = 1) =>
        "{\"state\":\"running\",\"details\":{\"active\":true,\"active_count\":" + count + ",\"epoch\":1,\"mode\":\"" + mode + "\"}}";

    private static bool IsStopRow(AttentionRow row) => row.Title.StartsWith("Emergency Stop", StringComparison.Ordinal);

    [Theory]
    [InlineData("deny", "blocked (mode: deny)")]
    [InlineData("halt", "agent turns are ended")]
    [InlineData("contain", "processes are frozen")]
    [InlineData("terminate", "processes are ended")]
    [InlineData("later", "mode: later")]
    public void An_active_stop_is_the_first_row_and_says_what_its_mode_does(string mode, string expected)
    {
        var vm = Panel();

        vm.Apply(Snapshot(Active(mode), criticalAlerts: 3));

        var row = vm.Attention[0];
        Assert.Equal("Emergency Stop is active", row.Title);
        Assert.Equal("Critical", row.SeverityKey);
        Assert.Contains(expected, row.Detail, StringComparison.Ordinal);
        Assert.Contains("every agent or only some", row.Detail, StringComparison.Ordinal);
        Assert.Equal("defenseclaw emergency-stop status --verbose", row.Command);
        Assert.Contains(vm.Attention, static r => r.Title.StartsWith("3 CRITICAL", StringComparison.Ordinal));
    }

    [Fact]
    public void Several_stops_are_counted()
    {
        var vm = Panel();

        vm.Apply(Snapshot(Active("deny", count: 2)));

        Assert.Equal("Emergency Stop is active (2 stops)", vm.Attention[0].Title);
    }

    [Fact]
    public void A_damaged_state_says_every_agent_is_blocked_and_how_to_reset_it()
    {
        var vm = Panel();

        vm.Apply(Snapshot("{\"state\":\"error\",\"details\":{\"active\":true,\"invalid\":true,\"invalid_reason\":\"state.json is not valid\"}}"));

        var row = vm.Attention[0];
        Assert.Contains("blocking every agent", row.Title, StringComparison.Ordinal);
        Assert.Contains("state.json is not valid", row.Detail, StringComparison.Ordinal);
        Assert.Contains("release --all --reset-store", row.Detail, StringComparison.Ordinal);
        Assert.Equal("defenseclaw emergency-stop status --verbose", row.Command);
    }

    [Fact]
    public void Without_a_stop_or_on_an_older_runtime_there_is_no_row_and_a_release_takes_it_away()
    {
        var vm = Panel();

        vm.Apply(Snapshot(null));
        Assert.DoesNotContain(vm.Attention, IsStopRow);

        vm.Apply(Snapshot(Active("deny")));
        Assert.Contains(vm.Attention, IsStopRow);

        vm.Apply(Snapshot(NoStop));
        Assert.DoesNotContain(vm.Attention, IsStopRow);
    }
}
