using System.Text.Json;
using DefenseClaw.Core.Gateway;
using DefenseClaw.Core.Logs;
using DefenseClaw.Core.Routing;

namespace DefenseClaw.Tests;

/// <summary>
/// The pure readers behind the Routing page: <c>routing status --json</c>, <c>routing pricing show --json</c> and the by-model usage rows. Synthetic
/// bodies shaped from DefenseClaw 1.0.11 (<c>cmd_routing.py</c> _status_data, pricing show; <c>api_usage.go</c>).
/// </summary>
public class RoutingReadersTests
{
    private const string Unconfigured =
        "{\"managed\":false,\"enabled\":false,\"classifier\":\"vllm_sr\",\"default_alias\":\"\",\"models\":[],\"rules\":0,\"budgets\":0," +
        "\"rule_list\":[],\"budget_list\":[],\"route_only\":[],\"locked\":[],\"health\":{\"state\":\"disabled\"},\"effective\":null,\"warnings\":[]}";

    private const string On =
        "{\"managed\":true,\"enabled\":true,\"classifier\":\"rules\",\"default_alias\":\"fast\"," +
        "\"models\":[{\"alias\":\"fast\",\"provider\":\"example-provider\",\"model\":\"example-model-a\",\"default\":true,\"locked\":false}," +
        "{\"alias\":\"deep\",\"provider\":\"example-provider\",\"model\":\"example-model-b\",\"default\":false,\"locked\":true}]," +
        "\"rule_list\":[{\"id\":\"r1\",\"match\":{\"category\":\"code\",\"min_tokens\":2000,\"stream\":true,\"connectors\":[\"codex\",\"claudecode\"],\"odd\":{\"x\":1}},\"action\":\"route\",\"allow\":[\"deep\"],\"default\":\"fast\"}]," +
        "\"budget_list\":[{\"id\":\"b-config\",\"scope\":\"global\",\"period\":\"day\",\"limit_usd\":5}]," +
        "\"route_only\":[\"codex\"],\"health\":{\"state\":\"running\",\"since\":\"2026-12-01T10:00:00Z\",\"last_error\":\"\"}," +
        "\"effective\":{\"budgets\":[{\"id\":\"b1\",\"scope\":\"global\",\"subject\":\"all\",\"period\":\"day\",\"limit_usd\":5.0,\"spent_usd\":5.25,\"percent_used\":105,\"on_exceed\":\"block\",\"exceeded\":true,\"resets_at\":\"2026-12-05T00:00:00Z\"}]," +
        "\"recent\":[{\"time\":\"2026-12-04T09:00:00Z\",\"request_id\":\"req-1\",\"connector\":\"codex\",\"category\":\"code\",\"selected_alias\":\"deep\",\"selected_model\":\"example-model-b\",\"outcome\":\"routed\",\"reasons\":[\"x\"]}," +
        "\"skip me\",{\"time\":\"2026-12-04T09:01:00Z\",\"request_id\":\"req-2\",\"outcome\":\"default\"}]}," +
        "\"warnings\":[\"upstream for codex is not set\"]}";

    [Fact]
    public void The_default_install_is_unconfigured_with_no_warnings()
    {
        var status = RoutingStatusReader.Parse(Unconfigured)!;

        Assert.True(status.IsUnconfigured);
        Assert.False(status.Enabled);
        Assert.Equal("vllm_sr", status.Classifier);
        Assert.Equal("disabled", status.HealthState);
        Assert.False(status.HasLiveView);
        Assert.Empty(status.Warnings);
        Assert.Empty(status.Recent);
    }

    [Fact]
    public void A_routing_setup_that_is_on_reads_in_full()
    {
        var status = RoutingStatusReader.Parse(On)!;

        Assert.False(status.IsUnconfigured);
        Assert.True(status.Managed);
        Assert.True(status.Enabled);
        Assert.Equal("fast", status.DefaultAlias);
        Assert.Equal(2, status.Models.Count);
        Assert.Equal(new RoutingModel("deep", "example-provider", "example-model-b", false, true), status.Models[1]);
        var rule = Assert.Single(status.Rules);
        Assert.Equal("r1", rule.Id);
        Assert.Equal("category=code min_tokens=2000 stream=true connectors=codex,claudecode", rule.Match);
        Assert.Equal(["deep"], rule.Allow);
        Assert.Equal("fast", rule.Default);
        Assert.Equal(["codex"], status.RouteOnly);
        Assert.Equal("running", status.HealthState);
        Assert.True(status.HasLiveView);
        Assert.Equal(["upstream for codex is not set"], status.Warnings);
    }

    [Fact]
    public void Live_budgets_win_and_carry_spend()
    {
        var budget = Assert.Single(RoutingStatusReader.Parse(On)!.Budgets);

        Assert.Equal("b1", budget.Id);
        Assert.Equal(5.0, budget.LimitUsd);
        Assert.Equal(5.25, budget.SpentUsd);
        Assert.Equal(105, budget.PercentUsed);
        Assert.True(budget.Exceeded);
        Assert.Equal("block", budget.OnExceed);
        Assert.Equal("2026-12-05T00:00:00Z", budget.ResetsAt);
    }

    [Fact]
    public void Recent_decisions_keep_their_order_and_skip_non_objects()
    {
        var recent = RoutingStatusReader.Parse(On)!.Recent;

        Assert.Equal(2, recent.Count);
        Assert.Equal("req-1", recent[0].RequestId);
        Assert.Equal("deep", recent[0].SelectedAlias);
        Assert.Equal("routed", recent[0].Outcome);
        Assert.Equal("req-2", recent[1].RequestId);
        Assert.Equal(string.Empty, recent[1].Connector);
    }

    [Fact]
    public void The_budget_list_is_used_when_there_is_no_live_view_or_it_has_no_budgets()
    {
        var noLive = RoutingStatusReader.Parse("{\"enabled\":true,\"budget_list\":[{\"id\":\"b-config\",\"scope\":\"global\",\"period\":\"day\",\"limit_usd\":5,\"on_exceed\":\"warn\"}],\"effective\":null}")!;
        var emptyLive = RoutingStatusReader.Parse("{\"enabled\":true,\"budget_list\":[{\"id\":\"b-config\",\"limit_usd\":5}],\"effective\":{\"budgets\":[],\"recent\":[]}}")!;

        var budget = Assert.Single(noLive.Budgets);
        Assert.Equal("b-config", budget.Id);
        Assert.Equal(5, budget.LimitUsd);
        Assert.Null(budget.SpentUsd);
        Assert.Null(budget.PercentUsed);
        Assert.False(budget.Exceeded);
        Assert.Equal(string.Empty, budget.ResetsAt);
        Assert.Equal("b-config", Assert.Single(emptyLive.Budgets).Id);
        Assert.True(emptyLive.HasLiveView);
    }

    [Fact]
    public void An_empty_object_reads_as_unconfigured_with_empty_text()
    {
        var status = RoutingStatusReader.Parse("{}")!;

        Assert.True(status.IsUnconfigured);
        Assert.Equal(string.Empty, status.Classifier);
        Assert.Equal(string.Empty, status.HealthState);
        Assert.Equal(string.Empty, status.HealthError);
    }

    [Fact]
    public void Values_of_the_wrong_type_are_skipped_never_thrown()
    {
        var status = RoutingStatusReader.Parse(
            "{\"managed\":\"yes\",\"enabled\":1,\"classifier\":5,\"models\":{\"a\":1},\"rule_list\":[1,{\"match\":{}},{\"id\":\"r\",\"allow\":\"deep\",\"match\":[1]}]," +
            "\"budget_list\":[{\"id\":\"b\",\"limit_usd\":\"5\",\"spent_usd\":-1,\"exceeded\":\"true\"}],\"route_only\":[1,\"codex\",null],\"health\":[],\"effective\":7,\"warnings\":\"x\"}")!;

        Assert.False(status.Managed);
        Assert.False(status.Enabled);
        Assert.Equal(string.Empty, status.Classifier);
        Assert.Empty(status.Models);
        var rule = Assert.Single(status.Rules);
        Assert.Empty(rule.Allow);
        Assert.Equal(string.Empty, rule.Match);
        var budget = Assert.Single(status.Budgets);
        Assert.Null(budget.LimitUsd);
        Assert.Null(budget.SpentUsd);
        Assert.False(budget.Exceeded);
        Assert.Equal(["codex"], status.RouteOnly);
        Assert.False(status.HasLiveView);
        Assert.Empty(status.Warnings);
    }

    [Fact]
    public void A_banner_before_the_json_is_skipped()
    {
        var status = RoutingStatusReader.Parse("Using config at <home>\n" + Unconfigured + "\n");

        Assert.NotNull(status);
        Assert.True(status!.IsUnconfigured);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("routing is off")]
    [InlineData("[1,2]")]
    [InlineData("{not json}")]
    public void Text_that_is_not_a_json_object_is_null(string text)
    {
        Assert.Null(RoutingStatusReader.Parse(text));
        Assert.Null(RoutingPricingReader.Parse(text));
    }

    [Fact]
    public void Lists_are_capped()
    {
        var models = string.Join(',', Enumerable.Range(0, 60).Select(i => $"{{\"alias\":\"a{i}\"}}"));
        var recent = string.Join(',', Enumerable.Range(0, 30).Select(i => $"{{\"request_id\":\"r{i}\"}}"));
        var warnings = string.Join(',', Enumerable.Range(0, 9).Select(i => $"\"w{i}\""));
        var routeOnly = string.Join(',', Enumerable.Range(0, 20).Select(i => $"\"c{i}\""));
        var status = RoutingStatusReader.Parse($"{{\"models\":[{models}],\"route_only\":[{routeOnly}],\"warnings\":[{warnings}],\"effective\":{{\"recent\":[{recent}]}}}}")!;

        Assert.Equal(RoutingStatusReader.MaxModels, status.Models.Count);
        Assert.Equal(RoutingStatusReader.MaxRecent, status.Recent.Count);
        Assert.Equal("r0", status.Recent[0].RequestId);
        Assert.Equal(RoutingStatusReader.MaxWarnings, status.Warnings.Count);
        Assert.Equal(RoutingStatusReader.MaxRouteOnly, status.RouteOnly.Count);
    }

    [Fact]
    public void A_long_warning_is_bounded_with_an_ellipsis()
    {
        var status = RoutingStatusReader.Parse("{\"warnings\":[\"" + new string('w', 500) + "\"]}")!;

        var warning = Assert.Single(status.Warnings);
        Assert.True(warning.Length <= 201);
        Assert.EndsWith("…", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void A_credential_in_a_warning_is_masked()
    {
        var status = RoutingStatusReader.Parse("{\"warnings\":[\"start failed: password=synthetic-synthetic\"]}")!;

        var warning = Assert.Single(status.Warnings);
        Assert.DoesNotContain("synthetic-synthetic", warning, StringComparison.Ordinal);
        Assert.Contains(DisplayRedaction.Mask, warning, StringComparison.Ordinal);
    }

    [Fact]
    public void The_argv_comes_from_constants()
    {
        Assert.Equal(["routing", "status", "--json"], RoutingStatusReader.Argv);
        Assert.Equal(["routing", "pricing", "show", "--json"], RoutingPricingReader.Argv);
    }

    // ------------------------------------------------------------------ pricing

    [Fact]
    public void An_empty_pricing_object_is_an_empty_table()
    {
        var pricing = RoutingPricingReader.Parse("{}")!;

        Assert.True(pricing.IsEmpty);
        Assert.Equal(string.Empty, pricing.Version);
    }

    [Fact]
    public void Pricing_reads_a_numeric_version_and_the_five_fields()
    {
        var pricing = RoutingPricingReader.Parse(
            "{\"version\":2,\"models\":[{\"provider\":\"example-provider\",\"model\":\"example-model-a\",\"input_per_mtok\":1.5,\"output_per_mtok\":6,\"cache_read_per_mtok\":0.15,\"cache_write_per_mtok\":2}," +
            "{\"provider\":\"example-provider\"},\"x\",{\"model\":\"example-model-b\",\"input_per_mtok\":\"1\"}],\"fallback\":{\"x\":1}}")!;

        Assert.Equal("2", pricing.Version);
        Assert.Equal(2, pricing.Models.Count);
        Assert.Equal(new RoutingPrice("example-provider", "example-model-a", 1.5, 6, 0.15, 2), pricing.Models[0]);
        Assert.Equal(new RoutingPrice(string.Empty, "example-model-b", null, null, null), pricing.Models[1]);
    }

    [Fact]
    public void A_string_pricing_version_is_kept()
    {
        Assert.Equal("2026-11", RoutingPricingReader.Parse("{\"version\":\"2026-11\",\"models\":[]}")!.Version);
    }

    // ------------------------------------------------------------------ usage rows

    [Fact]
    public void A_usage_store_that_is_off_is_off()
    {
        var report = ModelUsageReader.ParseReportText("{\"enabled\":false,\"hint\":\"set observability.tokenomics.enabled to true\",\"rows\":[]}");

        Assert.Equal(ModelUsageStatus.StoreOff, report.Status);
        Assert.Empty(report.Rows);
    }

    [Fact]
    public void Usage_rows_keep_an_unknown_cost_as_null_and_the_other_row()
    {
        var report = ModelUsageReader.ParseReportText(
            "{\"enabled\":true,\"by\":\"model\",\"scope\":\"own\",\"rows\":[" +
            "{\"key\":\"example-provider/example-model-a\",\"calls\":10,\"input_tokens\":1000,\"output_tokens\":200,\"cost_usd\":0.04,\"cost_calls\":10}," +
            "{\"key\":\"other\",\"calls\":3,\"input_tokens\":50,\"output_tokens\":5,\"cost_calls\":0}," +
            "{\"calls\":9},7]}");

        Assert.Equal(ModelUsageStatus.Recorded, report.Status);
        Assert.Equal("own", report.Scope);
        Assert.False(report.MaybeMore);
        Assert.Equal(2, report.Rows.Count);
        Assert.Equal(new ModelUsageRow("example-provider/example-model-a", 10, 1000, 200, 0.04, 10), report.Rows[0]);
        Assert.Equal(new ModelUsageRow("other", 3, 50, 5, null, 0), report.Rows[1]);
    }

    [Fact]
    public void A_full_page_of_rows_may_have_more()
    {
        var rows = string.Join(',', Enumerable.Range(0, ModelUsageReader.RowLimit).Select(i => $"{{\"key\":\"p/m{i}\",\"calls\":1}}"));

        Assert.True(ModelUsageReader.ParseReportText($"{{\"enabled\":true,\"rows\":[{rows}]}}").MaybeMore);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"rows\":[]}")]
    [InlineData("{\"enabled\":\"true\",\"rows\":[]}")]
    public void A_body_that_is_not_a_usage_report_is_unreadable(string body)
    {
        Assert.Equal(ModelUsageStatus.Unreadable, ModelUsageReader.ParseReportText(body).Status);
    }

    [Fact]
    public void The_gateway_answer_is_read_and_a_failure_is_unreadable()
    {
        using var document = JsonDocument.Parse("{\"enabled\":true,\"rows\":[{\"key\":\"other\",\"calls\":1}]}");

        Assert.Single(ModelUsageReader.ReportFromGateway(GatewayResult<JsonDocument>.Ok(document)).Rows);
        Assert.Equal(ModelUsageStatus.Unreadable, ModelUsageReader.ReportFromGateway(GatewayResult<JsonDocument>.Error("gateway returned HTTP 404", 404)).Status);
    }
}
