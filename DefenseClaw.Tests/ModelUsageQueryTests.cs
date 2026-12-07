using System.Net;
using System.Text.Json;
using DefenseClaw.Core.Gateway;
using DefenseClaw.Core.Routing;

namespace DefenseClaw.Tests;

/// <summary>
/// The Routing page's usage queries (CUST-476): an allow-list of 18 constant routes (3 periods by 6 groupings), each one the gateway accepts at 1.0.10
/// and 1.0.11 (<c>api_usage.go</c> parseUsageWindow, <c>store.go</c> byColumn plus the group rollup); and how a refusal reads (403 not permitted,
/// 400 not supported, a 403 from the request guard unreadable). Synthetic only.
/// </summary>
public sealed class ModelUsageQueryTests
{
    // The by values handleUsage serves at both tags (api_usage.go:90), and the since forms parseUsageWindow takes.
    private static readonly string[] GatewayRollups = ["model", "connector", "route", "profile", "role", "provider", "user", "group", "hour"];

    [Fact]
    public void The_allow_list_is_every_period_by_every_grouping_and_nothing_else()
    {
        Assert.Equal([ModelUsagePeriod.Day, ModelUsagePeriod.Week, ModelUsagePeriod.Month], ModelUsageQuery.Periods);
        Assert.Equal(
            [ModelUsageGrouping.Model, ModelUsageGrouping.Connector, ModelUsageGrouping.Route, ModelUsageGrouping.User, ModelUsageGrouping.Group, ModelUsageGrouping.Profile],
            ModelUsageQuery.Groupings);
        Assert.Equal(18, ModelUsageQuery.AllRoutes.Count);
        Assert.Equal(Enum.GetValues<ModelUsagePeriod>().Length, ModelUsageQuery.Periods.Count);
        Assert.Equal(Enum.GetValues<ModelUsageGrouping>().Length, ModelUsageQuery.Groupings.Count);

        foreach (var period in ModelUsageQuery.Periods)
        {
            foreach (var grouping in ModelUsageQuery.Groupings)
            {
                Assert.Contains(ModelUsageQuery.Route(period, grouping), ModelUsageQuery.AllRoutes);
            }
        }
    }

    [Theory]
    [InlineData(ModelUsagePeriod.Day, ModelUsageGrouping.Model, "usage?by=model&since=24h&limit=100")]
    [InlineData(ModelUsagePeriod.Week, ModelUsageGrouping.Connector, "usage?by=connector&since=7d&limit=100")]
    [InlineData(ModelUsagePeriod.Month, ModelUsageGrouping.Route, "usage?by=route&since=30d&limit=100")]
    [InlineData(ModelUsagePeriod.Week, ModelUsageGrouping.User, "usage?by=user&since=7d&limit=100")]
    [InlineData(ModelUsagePeriod.Week, ModelUsageGrouping.Group, "usage?by=group&since=7d&limit=100")]
    [InlineData(ModelUsagePeriod.Day, ModelUsageGrouping.Profile, "usage?by=profile&since=24h&limit=100")]
    public void A_route_is_built_from_constants(ModelUsagePeriod period, ModelUsageGrouping grouping, string expected)
    {
        Assert.Equal(expected, ModelUsageQuery.Route(period, grouping));
    }

    [Fact]
    public void Day_by_model_is_the_overviews_route_and_the_limit_is_the_row_limit()
    {
        Assert.Equal(ModelUsageReader.Route, ModelUsageQuery.Route(ModelUsagePeriod.Day, ModelUsageGrouping.Model));
        Assert.All(ModelUsageQuery.AllRoutes, r => Assert.EndsWith("&limit=" + ModelUsageReader.RowLimit, r, StringComparison.Ordinal));
    }

    [Fact]
    public void Every_route_names_a_rollup_and_a_window_the_gateway_accepts()
    {
        foreach (var route in ModelUsageQuery.AllRoutes)
        {
            var query = route["usage?".Length..].Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
            Assert.Equal(new[] { "by", "since", "limit" }, query.Keys.ToArray());
            Assert.Contains(query["by"], GatewayRollups);

            // parseUsageWindow: Nd with 1 <= N <= 3650, or a positive Go duration up to 3650 days.
            var since = query["since"];
            Assert.True(
                (since.EndsWith('d') && int.Parse(since[..^1]) is >= 1 and <= 3650) || since == "24h",
                since);
            Assert.InRange(int.Parse(query["limit"]), 1, 1000);
            Assert.DoesNotContain(' ', route);
        }
    }

    [Fact]
    public void An_undefined_choice_builds_no_route()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ModelUsageQuery.Route((ModelUsagePeriod)99, ModelUsageGrouping.Model));
        Assert.Throws<ArgumentOutOfRangeException>(() => ModelUsageQuery.Route(ModelUsagePeriod.Day, (ModelUsageGrouping)99));
    }

    [Fact]
    public void Windows_read_in_words()
    {
        Assert.Equal("last 24 h", ModelUsageQuery.Window(ModelUsagePeriod.Day));
        Assert.Equal("last 7 days", ModelUsageQuery.Window(ModelUsagePeriod.Week));
        Assert.Equal("last 30 days", ModelUsageQuery.Window(ModelUsagePeriod.Month));
    }

    // ------------------------------------------------------------------ refusals, through the client's own status mapping

    [Fact]
    public void An_admin_only_refusal_is_not_permitted()
    {
        // handleUsage: http.Error(w, ErrAdminOnly.Error(), 403), a plain-text body.
        var result = GatewayClient.Interpret<JsonDocument>(HttpStatusCode.Forbidden, "this rollup is available to administrators only\n");

        Assert.Equal(ModelUsageStatus.NotPermitted, ModelUsageReader.ReportFromGateway(result).Status);
    }

    [Fact]
    public void An_unknown_rollup_is_not_supported()
    {
        var result = GatewayClient.Interpret<JsonDocument>(HttpStatusCode.BadRequest, "unknown rollup \"example\"\n");

        Assert.Equal(ModelUsageStatus.NotSupported, ModelUsageReader.ReportFromGateway(result).Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":\"missing X-DefenseClaw-Client header\"}")]
    [InlineData(HttpStatusCode.Unauthorized, "unauthorized")]
    [InlineData(HttpStatusCode.NotFound, "404 page not found")]
    [InlineData(HttpStatusCode.InternalServerError, "the usage store could not be read")]
    public void Any_other_refusal_is_unreadable(HttpStatusCode code, string body)
    {
        var result = GatewayClient.Interpret<JsonDocument>(code, body);

        Assert.Equal(ModelUsageStatus.Unreadable, ModelUsageReader.ReportFromGateway(result).Status);
    }

    [Fact]
    public void The_overview_summary_still_reads_any_refusal_as_unreadable()
    {
        var forbidden = GatewayClient.Interpret<JsonDocument>(HttpStatusCode.Forbidden, "this rollup is available to administrators only\n");
        var bad = GatewayClient.Interpret<JsonDocument>(HttpStatusCode.BadRequest, "unknown rollup \"example\"\n");

        Assert.Equal(ModelUsageStatus.Unreadable, ModelUsageReader.FromGateway(forbidden).Status);
        Assert.Equal(ModelUsageStatus.Unreadable, ModelUsageReader.FromGateway(bad).Status);
    }

    [Fact]
    public void A_group_row_without_errors_or_cache_fields_reads_and_an_owner_key_is_kept_whole()
    {
        // The group rollup selects only calls, usage_calls, input, output, cost and cost_calls (store.go Run).
        var owner = "windows_sid:S-1-5-21-1000000000-2000000000-3000000000-1001";
        var report = ModelUsageReader.ParseReportText(
            "{\"enabled\":true,\"by\":\"group\",\"scope\":\"all\",\"rows\":[" +
            "{\"key\":\"example-team\",\"calls\":4,\"usage_calls\":4,\"input_tokens\":40,\"output_tokens\":8,\"cache_read_tokens\":0,\"cache_creation_tokens\":0,\"reasoning_tokens\":0,\"cost_calls\":0,\"latency_ms_sum\":0}," +
            "{\"key\":\"" + owner + "\",\"calls\":2,\"input_tokens\":20,\"output_tokens\":4,\"cost_usd\":0.5,\"cost_calls\":2}]}");

        Assert.Equal(new ModelUsageRow("example-team", 4, 40, 8, null, 0), report.Rows[0]);
        Assert.Equal(owner, report.Rows[1].Key);
        Assert.Equal("all", report.Scope);
    }

    [Fact]
    public void Pricing_reads_cache_write_and_reasoning()
    {
        var pricing = RoutingPricingReader.Parse(
            "{\"models\":[{\"provider\":\"example-provider\",\"model\":\"example-model-a\",\"input_per_mtok\":1,\"output_per_mtok\":2,\"cache_write_per_mtok\":1.25,\"reasoning_per_mtok\":3}]}")!;

        Assert.Equal(new RoutingPrice("example-provider", "example-model-a", 1, 2, null, 1.25, 3), Assert.Single(pricing.Models));
    }
}
