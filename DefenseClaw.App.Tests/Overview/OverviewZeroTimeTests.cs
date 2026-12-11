using System.Globalization;
using System.Xml.Linq;
using System.Text.Json;
using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Gateway.Models;

namespace DefenseClaw.App.Tests.Overview;

/// <summary>
/// Just after a gateway start, <c>/health</c> sends Go's zero time (<c>0001-01-01T00:00:00Z</c>) for a scan or activity that has not happened yet, and
/// an empty <c>ai_discovery.details.mode</c>. The Overview reads the zero time as "not yet", leaves an empty mode out, and shows a real time as the
/// rest of the page does (<c>5m ago</c>). Synthetic payloads only.
/// </summary>
public sealed class OverviewZeroTimeTests
{
    private const string Zero = "0001-01-01T00:00:00Z";

    private static GatewayHealth Health(string json) =>
        JsonSerializer.Deserialize<GatewayHealth>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private static ServiceState Discovery(string details) =>
        Health("{\"uptime_ms\":1000,\"ai_discovery\":{\"state\":\"running\",\"details\":" + details + "}}").AiDiscovery!;

    [Fact]
    public void Right_after_a_start_the_ai_discovery_scanner_line_says_no_scan_yet_and_leaves_out_the_empty_mode()
    {
        var detail = OverviewPanelViewModel.AiDiscoveryScannerDetail(
            Discovery("{\"mode\":\"\",\"active_signals\":0,\"last_scan\":\"" + Zero + "\"}"));

        Assert.Equal("0 active signals · no scan yet", detail);
        Assert.DoesNotContain("0001", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("mode", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_real_last_scan_is_shown_as_an_age_with_the_mode()
    {
        var scanned = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var detail = OverviewPanelViewModel.AiDiscoveryScannerDetail(
            Discovery("{\"mode\":\"enhanced\",\"active_signals\":3,\"last_scan\":\"" + scanned + "\"}"));

        Assert.Equal("mode enhanced · 3 active signals · last scan 5m ago", detail);
    }

    [Fact]
    public void With_no_last_scan_and_no_mode_only_the_signals_are_said()
    {
        Assert.Equal("? active signals", OverviewPanelViewModel.AiDiscoveryScannerDetail(Discovery("{}")));
    }

    [Fact]
    public void Go_zero_time_is_no_time()
    {
        var zero = DateTimeOffset.Parse(Zero, CultureInfo.InvariantCulture);
        var real = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

        Assert.Null(OverviewPanelViewModel.WhenSet(zero));
        Assert.Null(OverviewPanelViewModel.WhenSet(null));
        Assert.Equal(real, OverviewPanelViewModel.WhenSet(real));
    }

    [Fact]
    public void Service_cards_show_no_since_for_a_zero_time_and_no_empty_mode()
    {
        var health = Health(
            "{\"started_at\":\"" + Zero + "\",\"uptime_ms\":1000," +
            "\"watcher\":{\"state\":\"running\",\"since\":\"" + Zero + "\",\"details\":{\"skill_dirs\":2,\"plugin_dirs\":1}}," +
            "\"ai_discovery\":{\"state\":\"running\",\"since\":\"" + Zero + "\",\"details\":{\"mode\":\" \",\"active_signals\":0,\"new_signals\":0,\"last_scan\":\"" + Zero + "\"}}}");
        var snapshot = new GatewaySnapshot { State = AppGatewayState.Running, ApiPort = 18970, Health = health, PolledAt = DateTimeOffset.UtcNow };

        var cards = OverviewPanelViewModel.BuildServiceCards(snapshot, health, Array.Empty<string>(), new HashSet<string>(), null);

        Assert.All(cards, card => Assert.DoesNotContain("Jan 1", card.SinceText, StringComparison.Ordinal));
        Assert.Equal(string.Empty, cards.Single(c => c.Key == "gateway").SinceText);
        Assert.Equal(string.Empty, cards.Single(c => c.Key == "watcher").SinceText);
        var discovery = cards.Single(c => c.Key == "ai_discovery");
        Assert.Equal(string.Empty, discovery.SinceText);
        Assert.Equal("0 active, 0 new", discovery.Detail);
    }
}

[Collection(UiCollection.Name)]
public sealed class OverviewConnectorZeroTimeTests
{
    [Fact]
    public void A_connector_whose_last_activity_is_go_zero_time_reads_never()
    {
        using var scene = OverviewScene.Create(seedAudit: false, seedAgents: false);
        var vm = new OverviewPanelViewModel(scene.Services);
        var health = JsonSerializer.Deserialize<GatewayHealth>(
            "{\"uptime_ms\":1000,\"connectors\":[{\"name\":\"codex\",\"state\":\"running\",\"requests\":0,\"last_activity_at\":\"0001-01-01T00:00:00Z\"}]}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var snapshot = OverviewScene.Snapshot(health: health);
        scene.Publish(snapshot);
        vm.Apply(snapshot);

        var row = vm.ConnectorRows.Single(r => r.Name == "codex");
        Assert.Equal("never", row.LastActivityShort);
        Assert.Equal(string.Empty, row.LastActivity);
    }
}

/// <summary>
/// The Connectors table's Calls, Blocks and Last Activity are the gateway's own counters from <c>/health</c> (<c>connectors[]</c>: <c>requests</c>,
/// <c>tool_blocks</c> + <c>subprocess_blocks</c>, <c>last_activity_at</c>), which start again at zero with each gateway start. The Hook Calls tile
/// counts the audit store, all time. The table's headers say so, so a "never" beside a non-zero tile reads as what it is.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class OverviewConnectorCountersTests
{
    [Fact]
    public void Calls_blocks_and_last_activity_are_the_gateways_since_start_counters()
    {
        using var scene = OverviewScene.Create(seedAudit: false, seedAgents: false);
        var vm = new OverviewPanelViewModel(scene.Services);
        var seen = DateTimeOffset.UtcNow.AddMinutes(-3).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var health = JsonSerializer.Deserialize<GatewayHealth>(
            "{\"uptime_ms\":1000,\"connectors\":[{\"name\":\"codex\",\"state\":\"running\",\"requests\":7,\"tool_blocks\":2,\"subprocess_blocks\":1,\"last_activity_at\":\"" + seen + "\"}]}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var snapshot = OverviewScene.Snapshot(health: health);
        scene.Publish(snapshot);
        vm.Apply(snapshot);

        var row = vm.ConnectorRows.Single(r => r.Name == "codex");
        Assert.Equal(7, row.Calls);
        Assert.Equal(3, row.Blocks);
        Assert.Equal("3m ago", row.LastActivityShort);
    }

    [Theory]
    [InlineData("Last Activity")]
    [InlineData("Calls")]
    [InlineData("Blocks")]
    public void The_counter_headers_say_since_the_gateway_started(string header)
    {
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var head = XDocument.Load(AppSource.Find("OverviewPanel.xaml"))
            .Descendants(presentation + "TextBlock")
            .Single(t => (string?)t.Attribute("Style") == "{StaticResource OverviewColumnHead}" && (string?)t.Attribute("Text") == header);

        Assert.EndsWith("since the gateway started", (string?)head.Attribute("ToolTip") ?? string.Empty, StringComparison.Ordinal);
    }
}
