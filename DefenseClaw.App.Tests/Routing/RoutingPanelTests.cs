using System.Text.Json;
using System.Windows;
using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.App.Views.Controls;
using DefenseClaw.App.Views.Panels;
using DefenseClaw.App.Views.Shell;
using DefenseClaw.Core.Gateway;
using DefenseClaw.Core.Gateway.Models;
using DefenseClaw.Core.Routing;
using DefenseClaw.Core.Runtime;

namespace DefenseClaw.App.Tests.Routing;

/// <summary>
/// The Routing panel (DefenseClaw 1.0.10 and later): read-only status, from synthetic CLI output, /health blocks and /usage bodies. Held here: the owner's
/// machine (routing off, tokenomics off) reads calm and never asks for usage; the on shape lists every part; an unreadable status is a neutral sentence;
/// the panel sits right after Policies in Govern, only on a runtime with the routing commands, with no chord; and nothing but the two read argv is ever run.
/// Since CUST-476: Routing / Usage / Prices tabs; Day / Week / Month by six groupings, each an allow-listed GET; distinct usage states; no late result.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class RoutingPanelTests : IDisposable
{
    private const string Hook = "guardrail:\n  enabled: true\n  connector: codex\n";

    private const string TokenomicsOn = "observability:\n  tokenomics:\n    enabled: true\n    local_store:\n      enabled: true\n";

    private const string OffStatus =
        "{\"managed\":false,\"enabled\":false,\"classifier\":\"vllm_sr\",\"default_alias\":\"\",\"models\":[],\"rules\":0,\"budgets\":0,\"rule_list\":[],\"budget_list\":[],\"route_only\":[],\"locked\":[],\"health\":{\"state\":\"disabled\"},\"effective\":null,\"warnings\":[]}";

    private const string OnStatus =
        "{\"managed\":false,\"enabled\":true,\"classifier\":\"rules\",\"default_alias\":\"fast\"," +
        "\"models\":[{\"alias\":\"fast\",\"provider\":\"acme\",\"model\":\"swift-1\",\"default\":true},{\"alias\":\"deep\",\"provider\":\"acme\",\"model\":\"deep-2\",\"locked\":true}]," +
        "\"rules\":1,\"budgets\":1," +
        "\"rule_list\":[{\"id\":\"r1\",\"action\":\"route\",\"match\":{\"category\":\"code\",\"tags\":[\"a\",\"b\"]},\"allow\":[\"fast\",\"deep\"],\"default\":\"fast\"}]," +
        "\"budget_list\":[{\"id\":\"b1\",\"scope\":\"global\",\"period\":\"month\",\"limit_usd\":10,\"on_exceed\":\"block\"}]," +
        "\"route_only\":[\"codex\",\"claudecode\"],\"locked\":[],\"health\":{\"state\":\"running\"}," +
        "\"effective\":{\"budgets\":[{\"id\":\"b1\",\"scope\":\"global\",\"period\":\"month\",\"limit_usd\":10,\"spent_usd\":10.5,\"percent_used\":105,\"on_exceed\":\"block\",\"exceeded\":true}]," +
        "\"recent\":[{\"time\":\"10:01:02\",\"request_id\":\"req-1\",\"connector\":\"codex\",\"category\":\"code\",\"selected_alias\":\"fast\",\"selected_model\":\"swift-1\",\"outcome\":\"routed\"}]}," +
        "\"warnings\":[\"classifier fallback in use\"]}";

    private const string Pricing =
        "{\"version\":1,\"models\":[{\"provider\":\"acme\",\"model\":\"swift-1\",\"input_per_mtok\":2.5,\"output_per_mtok\":10,\"cache_read_per_mtok\":0.25}]}";

    private const string UsageBody =
        "{\"enabled\":true,\"by\":\"model\",\"scope\":\"all\",\"rows\":[" +
        "{\"key\":\"acme/swift-1\",\"calls\":12,\"input_tokens\":3400,\"output_tokens\":1200,\"cost_usd\":0.04,\"cost_calls\":12}," +
        "{\"key\":\"other\",\"calls\":3,\"input_tokens\":100,\"output_tokens\":50,\"cost_calls\":0}]}";

    private readonly TempDirectory _temp = new();
    private AppServices? _services;

    public void Dispose()
    {
        _services?.Dispose();
        _temp.Dispose();
    }

    private static RuntimeProbeRunner Runtime(string version) => (args, _) => Task.FromResult(
        args.Contains("--version-json")
            ? RuntimeProbeOutput.Ok("{\"name\":\"defenseclaw-cli\",\"version\":\"" + version + "\",\"schema_version\":1}")
            : RuntimeProbeOutput.Ok("Usage: defenseclaw [OPTIONS] COMMAND [ARGS]...\n\nCommands:\n  setup  Configure.\n"));

    private async Task<AppServices> ServicesAsync(string version, string config)
    {
        _services?.Dispose();
        _services = TestServices.Create(_temp, config, Runtime(version));
        _ = await _services.Runtime.RefreshAsync(force: true);
        return _services;
    }

    private sealed class Seam
    {
        public List<string> Argv { get; } = new();

        public int UsageCalls { get; private set; }

        public string? UsagePath { get; private set; }

        public int? UsageMax { get; private set; }

        public RoutingCliOutput Status { get; set; } = new(0, OffStatus, string.Empty);

        public RoutingCliOutput PricingOutput { get; set; } = new(0, "{}", string.Empty);

        public Func<GatewayResult<JsonDocument>> Usage { get; set; } = () => throw new InvalidOperationException("usage must not be read");

        public Task<RoutingCliOutput> Cli(IReadOnlyList<string> argv, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Argv.Add(string.Join(' ', argv));
            return Task.FromResult(argv[1] == "status" ? Status : PricingOutput);
        }

        public Task<GatewayResult<JsonDocument>> Fetch(string path, int max, CancellationToken ct)
        {
            UsageCalls++;
            UsagePath = path;
            UsageMax = max;
            return Task.FromResult(Usage());
        }
    }

    private static RoutingPanelViewModel Panel(AppServices services, Seam seam, GatewayHealth? health = null)
    {
        var vm = new RoutingPanelViewModel(services)
        {
            CliRead = seam.Cli,
            UsageFetch = seam.Fetch,
            HealthSource = () => health,
        };
        return vm;
    }

    private static GatewayHealth Health(string routing) =>
        JsonSerializer.Deserialize<GatewayHealth>(
            "{\"uptime_ms\":600000,\"api\":{\"state\":\"running\"},\"routing\":" + routing + "}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private static GatewayResult<JsonDocument> Body(string json) => GatewayResult<JsonDocument>.Ok(JsonDocument.Parse(json));

    private static readonly string[] ReadArgv = ["routing status --json", "routing pricing show --json"];

    // ------------------------------------------------------------------ the owner's machine

    [Fact]
    public async Task The_owners_shape_routing_off_and_tokenomics_off_is_calm_and_asks_for_no_usage()
    {
        var services = await ServicesAsync("1.0.11", Hook);
        var seam = new Seam();
        var vm = Panel(services, seam);

        await vm.ReadAsync(CancellationToken.None);

        Assert.Equal("Routing is off.", vm.StatusText);
        Assert.Equal("Neutral", vm.StatusTone);
        Assert.False(vm.HasStatusDetail);
        Assert.Equal("defenseclaw routing setup --classifier rules", vm.SetupHint!.Command);
        Assert.Equal(RoutingPanelViewModel.SetupCommand, vm.SetupHint.Command);
        Assert.Equal("Usage is not recorded. Tokenomics is off.", vm.UsageText);
        Assert.Equal(RoutingUsageState.TokenomicsOff, vm.UsageState);
        Assert.Equal("defenseclaw setup tokenomics --enable", vm.UsageHint!.Command);
        Assert.True(vm.ShowUsageLine);
        Assert.False(vm.CanChooseUsage);
        Assert.Equal(RoutingPanelViewModel.PricesEmptyText, vm.PricesText);

        // Every tab and every choice: still no usage read, nothing run but the two reads.
        foreach (var tab in new[] { RoutingPanelViewModel.UsageTab, RoutingPanelViewModel.PricesTab, RoutingPanelViewModel.RoutingTab })
        {
            vm.ActiveTab = tab;
        }

        foreach (var period in ModelUsageQuery.Periods)
        {
            vm.SelectedPeriod = period;
            foreach (var grouping in ModelUsageQuery.Groupings)
            {
                vm.SelectedGrouping = grouping;
            }
        }

        await vm.LastUsageRead;
        Assert.Equal(RoutingUsageState.TokenomicsOff, vm.UsageState);
        Assert.Equal(0, seam.UsageCalls);
        Assert.False(vm.HasWarnings || vm.HasRouteOnly || vm.HasModels || vm.HasRules || vm.HasBudgets || vm.HasDecisions || vm.HasUsageRows || vm.HasPrices);
        Assert.Empty(vm.Warnings);
        Assert.Equal("Neutral", vm.StatusTone);
        Assert.Equal(ReadArgv, seam.Argv);
    }

    [Fact]
    public async Task A_runtime_without_tokenomics_says_usage_is_not_offered_and_reads_none()
    {
        var services = await ServicesAsync("1.0.9", Hook + TokenomicsOn);
        var seam = new Seam();
        var vm = Panel(services, seam);

        await vm.ReadAsync(CancellationToken.None);
        vm.SelectedGrouping = ModelUsageGrouping.Group;
        await vm.LastUsageRead;

        Assert.False(vm.ShowUsageLine);
        Assert.False(vm.CanChooseUsage);
        Assert.Equal(RoutingUsageState.NotOffered, vm.UsageState);
        Assert.Equal(RoutingPanelViewModel.UsageNotOfferedText, vm.UsageText);
        Assert.Equal(0, seam.UsageCalls);
    }

    // ------------------------------------------------------------------ the on shape

    [Fact]
    public async Task Routing_on_lists_connectors_models_rules_budgets_decisions_usage_and_prices()
    {
        var services = await ServicesAsync("1.0.11", Hook + TokenomicsOn);
        var seam = new Seam
        {
            Status = new(0, OnStatus, string.Empty),
            PricingOutput = new(0, Pricing, string.Empty),
            Usage = () => Body(UsageBody),
        };
        var health = Health(
            "{\"state\":\"running\",\"details\":{\"enabled\":true,\"classifier\":\"rules\",\"model_count\":2,\"route_only\":[{\"connector\":\"codex\",\"ready\":false,\"cause\":\"upstream_not_set\",\"problem\":\"upstream is not set\",\"fix\":\"set it\"}]}}");
        var vm = Panel(services, seam, health);

        await vm.ReadAsync(CancellationToken.None);

        Assert.Equal("Routing is on · classifier rules · running", vm.StatusText);
        Assert.Equal("Warn", vm.StatusTone);
        Assert.Null(vm.SetupHint);
        Assert.Equal("classifier fallback in use", Assert.Single(vm.Warnings).Text);

        Assert.Equal(2, vm.RouteOnlyRows.Count);
        Assert.Equal("codex", vm.RouteOnlyRows[0].Text);
        Assert.Equal("not ready", vm.RouteOnlyRows[0].Mark);
        Assert.Equal("Warn", vm.RouteOnlyRows[0].MarkTone);
        Assert.StartsWith("not ready (upstream_not_set)", vm.RouteOnlyRows[0].Detail, StringComparison.Ordinal);
        Assert.Equal("claudecode", vm.RouteOnlyRows[1].Text);
        Assert.Equal("configured", vm.RouteOnlyRows[1].Mark);
        Assert.Equal("Neutral", vm.RouteOnlyRows[1].MarkTone);

        Assert.Equal("fast · acme/swift-1", vm.ModelRows[0].Text);
        Assert.Equal("default", vm.ModelRows[0].Mark);
        Assert.Equal("deep · acme/deep-2", vm.ModelRows[1].Text);
        Assert.Equal("locked", vm.ModelRows[1].Mark);

        var rule = Assert.Single(vm.RuleRows);
        Assert.Equal("r1 · route · allow fast, deep · default fast", rule.Text);
        Assert.Equal("Match: category=code tags=a,b", rule.Detail);

        var budget = Assert.Single(vm.BudgetRows);
        Assert.Equal("b1 · $10.50 of $10.00 per month · block", budget.Text);
        Assert.Equal("global", budget.Detail);
        Assert.Equal("used up", budget.Mark);
        Assert.Equal("Warn", budget.MarkTone);

        var decision = Assert.Single(vm.DecisionRows);
        Assert.Equal("10:01:02 · codex · fast · routed", decision.Text);
        Assert.Equal("Request req-1", decision.ToolTip);

        // Week by model first, as on the Mac.
        Assert.Equal("usage?by=model&since=7d&limit=100", seam.UsagePath);
        Assert.Equal(ModelUsageReader.MaxBytes, seam.UsageMax);
        Assert.Equal(1, seam.UsageCalls);
        Assert.Equal("Last 7 days by model · everyone", vm.UsageText);
        Assert.Equal(RoutingUsageState.Shown, vm.UsageState);
        Assert.True(vm.CanChooseUsage);
        Assert.Equal(2, vm.UsageRows.Count);
        Assert.Equal("acme/swift-1", vm.UsageRows[0].Text);
        Assert.Equal("12 calls, 3,400 input tokens, 1,200 output tokens", vm.UsageRows[0].Detail);
        Assert.Equal("$0.04", vm.UsageRows[0].Mark);
        Assert.Equal("other", vm.UsageRows[1].Text);
        Assert.Equal("no price", vm.UsageRows[1].Mark);

        var price = Assert.Single(vm.PriceRows);
        Assert.Equal("acme/swift-1", price.Text);
        Assert.Equal("input $2.50 / output $10.00 / cache read $0.25 per 1M tokens", price.Detail);
        Assert.Equal("Price table version 1", vm.PricesText);

        Assert.Equal(ReadArgv, seam.Argv);
    }

    [Fact]
    public async Task Enabled_with_a_disabled_health_state_reads_applying_and_an_error_state_warns_with_the_runtimes_text()
    {
        var services = await ServicesAsync("1.0.11", Hook);
        var on = "{\"enabled\":true,\"classifier\":\"rules\",\"health\":{\"state\":\"disabled\"}}";
        var seam = new Seam { Status = new(0, on, string.Empty) };

        var applying = Panel(services, seam, Health("{\"state\":\"disabled\",\"details\":{\"enabled\":true}}"));
        await applying.ReadAsync(CancellationToken.None);
        Assert.Equal("Routing is on · classifier rules · applying", applying.StatusText);
        Assert.Equal("Neutral", applying.StatusTone);

        var failing = Panel(services, seam, Health("{\"state\":\"error\",\"last_error\":\"no upstream\"}"));
        await failing.ReadAsync(CancellationToken.None);
        Assert.Equal("Routing is on · classifier rules · error", failing.StatusText);
        Assert.Equal("Warn", failing.StatusTone);
        Assert.Equal("no upstream", failing.StatusDetail);
    }

    [Fact]
    public async Task The_usage_line_says_what_the_gateway_said_and_stays_neutral()
    {
        var services = await ServicesAsync("1.0.11", Hook + TokenomicsOn);
        var seam = new Seam();

        async Task<string> LineAsync(string json)
        {
            seam.Usage = () => Body(json);
            var vm = Panel(services, seam);
            await vm.ReadAsync(CancellationToken.None);
            Assert.Equal("Neutral", vm.StatusTone);
            return vm.UsageText;
        }

        Assert.Equal("The gateway reports the usage store off.", await LineAsync("{\"enabled\":false,\"rows\":[]}"));
        Assert.Equal("Usage could not be read.", await LineAsync("{\"nothing\":1}"));
        Assert.Equal("No model calls in the last 7 days.", await LineAsync("{\"enabled\":true,\"rows\":[]}"));
    }

    [Fact]
    public async Task Routing_off_with_models_set_up_shows_no_setup_command()
    {
        var services = await ServicesAsync("1.0.11", Hook);
        var seam = new Seam { Status = new(0, OnStatus.Replace("\"enabled\":true,\"classifier\"", "\"enabled\":false,\"classifier\"", StringComparison.Ordinal), string.Empty) };
        var vm = Panel(services, seam);

        await vm.ReadAsync(CancellationToken.None);

        Assert.Equal("Routing is off.", vm.StatusText);
        Assert.Null(vm.SetupHint);
        Assert.True(vm.HasModels);
    }

    // ------------------------------------------------------------------ unreadable status

    [Fact]
    public async Task A_failed_or_non_json_status_is_a_neutral_sentence_with_the_first_error_line()
    {
        var services = await ServicesAsync("1.0.11", Hook);

        var failed = new Seam { Status = new(1, string.Empty, "defenseclaw: boom\nsecond line") };
        var vm = Panel(services, failed);
        await vm.ReadAsync(CancellationToken.None);
        Assert.Equal("Routing status could not be read.", vm.StatusText);
        Assert.Equal("defenseclaw: boom", vm.StatusDetail);
        Assert.Equal("Neutral", vm.StatusTone);
        Assert.Null(vm.SetupHint);
        Assert.Equal(["routing status --json"], failed.Argv);

        var junk = new Seam { Status = new(0, "not json", string.Empty) };
        var other = Panel(services, junk);
        await other.ReadAsync(CancellationToken.None);
        Assert.Equal("Routing status could not be read.", other.StatusText);
        Assert.False(other.HasStatusDetail);
        Assert.Equal("Neutral", other.StatusTone);
    }

    [Fact]
    public async Task A_cancelled_read_with_nothing_read_is_unreadable_and_the_next_read_runs_again()
    {
        var services = await ServicesAsync("1.0.11", Hook);
        var seam = new Seam();
        var vm = Panel(services, seam);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await vm.ReadAsync(cts.Token);
        Assert.Equal("Routing status could not be read.", vm.StatusText);
        Assert.Empty(seam.Argv);

        await vm.ReadAsync(CancellationToken.None);
        Assert.Equal("Routing is off.", vm.StatusText);
    }

    // ------------------------------------------------------------------ copy-only text

    [Fact]
    public async Task Only_the_two_constant_commands_can_be_copied_and_copying_runs_nothing()
    {
        var services = await ServicesAsync("1.0.11", Hook);
        var seam = new Seam();
        var vm = Panel(services, seam);
        var copied = new List<string>();
        vm.ClipboardWriter = text =>
        {
            copied.Add(text);
            return true;
        };

        vm.CopyTextCommand.Execute("rm -rf /");
        Assert.Empty(copied);

        vm.CopyTextCommand.Execute(RoutingPanelViewModel.SetupCommand);
        Assert.Equal([RoutingPanelViewModel.SetupCommand], copied);
        Assert.Equal("Copied.", vm.CopyNote);
        Assert.Empty(seam.Argv);
        Assert.Empty(services.Cli.Activity);
    }

    // ------------------------------------------------------------------ usage choices (CUST-476)

    private const string ConnectorBody =
        "{\"enabled\":true,\"by\":\"connector\",\"scope\":\"own\",\"rows\":[{\"key\":\"codex\",\"calls\":5,\"input_tokens\":500,\"output_tokens\":50,\"cost_calls\":0}]}";

    [Theory]
    [InlineData("1.0.10")]
    [InlineData("1.0.11")]
    public async Task Every_period_and_grouping_sends_its_allow_listed_get_and_nothing_else(string version)
    {
        // At 1.0.10 and 1.0.11 handleUsage takes all six groupings (api_usage.go:90, store.go byColumn and the group rollup): none is hidden.
        var services = await ServicesAsync(version, Hook + TokenomicsOn);
        var paths = new List<string>();
        var vm = new RoutingPanelViewModel(services)
        {
            CliRead = new Seam().Cli,
            HealthSource = () => null,
            UsageFetch = (path, max, _) =>
            {
                paths.Add(path);
                Assert.Equal(ModelUsageReader.MaxBytes, max);
                return Task.FromResult(Body(ConnectorBody));
            },
        };
        await vm.ReadAsync(CancellationToken.None);
        Assert.True(vm.CanChooseUsage);

        foreach (var period in ModelUsageQuery.Periods)
        {
            vm.SelectedPeriod = period;
            await vm.LastUsageRead;
            foreach (var grouping in ModelUsageQuery.Groupings)
            {
                vm.SelectedGrouping = grouping;
                await vm.LastUsageRead;
                Assert.Equal(ModelUsageQuery.Route(period, grouping), paths[^1]);
                Assert.Equal(RoutingUsageState.Shown, vm.UsageState);
            }
        }

        Assert.All(paths, p => Assert.Contains(p, ModelUsageQuery.AllRoutes));
        Assert.Equal(ModelUsageQuery.AllRoutes.OrderBy(static p => p, StringComparer.Ordinal), paths.Distinct().OrderBy(static p => p, StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_undefined_choice_is_refused_and_reads_nothing()
    {
        var services = await ServicesAsync("1.0.11", Hook + TokenomicsOn);
        var seam = new Seam { Usage = () => Body(UsageBody) };
        var vm = Panel(services, seam);
        await vm.ReadAsync(CancellationToken.None);
        var before = seam.UsageCalls;

        vm.ActiveTab = "Delete";
        Assert.Equal(RoutingPanelViewModel.RoutingTab, vm.ActiveTab);

        vm.SelectedGrouping = (ModelUsageGrouping)42;
        await vm.LastUsageRead;
        Assert.Equal(ModelUsageGrouping.Model, vm.SelectedGrouping);
        vm.SelectedPeriod = (ModelUsagePeriod)42;
        await vm.LastUsageRead;
        Assert.Equal(ModelUsagePeriod.Week, vm.SelectedPeriod);

        // Setting back to the value already held changes nothing; only allow-listed routes were ever asked for.
        Assert.Equal(before, seam.UsageCalls);
        Assert.Contains(seam.UsagePath!, ModelUsageQuery.AllRoutes);
    }

    [Fact]
    public async Task Usage_off_not_permitted_not_supported_unavailable_empty_and_shown_are_distinct_states_and_all_neutral()
    {
        var services = await ServicesAsync("1.0.11", Hook + TokenomicsOn);
        var seam = new Seam { Status = new(0, OffStatus, string.Empty) };
        var vm = Panel(services, seam);

        async Task<(RoutingUsageState State, string Text)> ReadAsync(Func<GatewayResult<JsonDocument>> answer, ModelUsageGrouping grouping)
        {
            seam.Usage = answer;
            if (vm.SelectedGrouping == grouping)
            {
                await vm.RefreshCommand.ExecuteAsync(null);
            }
            else
            {
                vm.SelectedGrouping = grouping;
                await vm.LastUsageRead;
            }

            Assert.Equal("Neutral", vm.StatusTone);
            Assert.Empty(vm.Warnings);
            return (vm.UsageState, vm.UsageText);
        }

        var forbidden = await ReadAsync(() => GatewayResult<JsonDocument>.Unauthorized("forbidden", 403), ModelUsageGrouping.Group);
        Assert.Equal((RoutingUsageState.NotPermitted, RoutingPanelViewModel.UsageNotPermittedText), forbidden);
        Assert.False(vm.HasUsageRows);

        var unknown = await ReadAsync(() => GatewayResult<JsonDocument>.Error("gateway returned HTTP 400", 400), ModelUsageGrouping.Profile);
        Assert.Equal((RoutingUsageState.NotSupported, RoutingPanelViewModel.UsageNotSupportedText), unknown);

        var off = await ReadAsync(() => Body("{\"enabled\":false,\"hint\":\"set it\",\"rows\":[]}"), ModelUsageGrouping.Route);
        Assert.Equal((RoutingUsageState.GatewayOff, RoutingPanelViewModel.UsageGatewayOffText), off);

        var down = await ReadAsync(() => GatewayResult<JsonDocument>.Unreachable(), ModelUsageGrouping.User);
        Assert.Equal((RoutingUsageState.Unavailable, RoutingPanelViewModel.UsageUnreadableText), down);

        var empty = await ReadAsync(() => Body("{\"enabled\":true,\"scope\":\"own\",\"rows\":[]}"), ModelUsageGrouping.Model);
        Assert.Equal((RoutingUsageState.Empty, "No model calls in the last 7 days."), empty);

        var shown = await ReadAsync(() => Body(ConnectorBody), ModelUsageGrouping.Connector);
        Assert.Equal((RoutingUsageState.Shown, "Last 7 days by connector · your account"), shown);
        Assert.Equal("codex", Assert.Single(vm.UsageRows).Text);

        vm.SelectedPeriod = ModelUsagePeriod.Day;
        await vm.LastUsageRead;
        Assert.Equal("Last 24 h by connector · your account", vm.UsageText);
        vm.SelectedPeriod = ModelUsagePeriod.Month;
        await vm.LastUsageRead;
        Assert.Equal("Last 30 days by connector · your account", vm.UsageText);
    }

    [Fact]
    public async Task A_refusal_of_any_grouping_reads_as_not_permitted_without_naming_administrators()
    {
        // 1.0.11 internal/modelusage/store.go: an unidentified caller is refused every rollup, not only User and Group.
        var services = await ServicesAsync("1.0.11", Hook + TokenomicsOn);
        var seam = new Seam { Usage = () => GatewayResult<JsonDocument>.Unauthorized("forbidden", 403) };
        var vm = Panel(services, seam);
        await vm.ReadAsync(CancellationToken.None);

        Assert.Equal(ModelUsageGrouping.Model, vm.SelectedGrouping);
        Assert.Equal(RoutingUsageState.NotPermitted, vm.UsageState);
        Assert.Equal("The gateway did not permit this read.", vm.UsageText);
        Assert.DoesNotContain("administrator", vm.UsageText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_page_read_that_stops_before_its_usage_read_leaves_the_usage_alone()
    {
        var services = await ServicesAsync("1.0.11", Hook + TokenomicsOn);
        var seam = new Seam { Status = new(1, string.Empty, "synthetic failure"), Usage = () => Body(UsageBody) };
        var vm = Panel(services, seam);

        // The status read fails and the usage read works: rows are shown, and the page has no status.
        await vm.ReadAsync(CancellationToken.None);
        Assert.Equal(RoutingUsageState.Shown, vm.UsageState);
        var shownText = vm.UsageText;
        var calls = seam.UsageCalls;

        // The next page read stops at the status read: no usage read was made, so nothing about usage may say it failed.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await vm.ReadAsync(cancelled.Token);
        Assert.Equal(calls, seam.UsageCalls);
        Assert.Equal(RoutingUsageState.Shown, vm.UsageState);
        Assert.Equal(shownText, vm.UsageText);
        Assert.DoesNotContain("could not be read", vm.UsageText, StringComparison.Ordinal);

        // And a choice read still running keeps its Loading state.
        var pending = new TaskCompletionSource<GatewayResult<JsonDocument>>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.UsageFetch = (_, _, _) => pending.Task;
        vm.SelectedGrouping = ModelUsageGrouping.Connector;
        Assert.Equal(RoutingUsageState.Loading, vm.UsageState);
        await vm.ReadAsync(cancelled.Token);
        Assert.Equal(RoutingUsageState.Loading, vm.UsageState);
        Assert.Equal(RoutingPanelViewModel.UsageReadingText, vm.UsageText);

        pending.SetResult(Body(ConnectorBody));
        await vm.LastUsageRead;
        Assert.Equal(RoutingUsageState.Shown, vm.UsageState);
    }

    [Fact]
    public async Task A_new_choice_shows_loading_at_once_with_the_old_rows_gone()
    {
        var services = await ServicesAsync("1.0.11", Hook + TokenomicsOn);
        var pending = new TaskCompletionSource<GatewayResult<JsonDocument>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new RoutingPanelViewModel(services)
        {
            CliRead = new Seam().Cli,
            HealthSource = () => null,
            UsageFetch = (path, _, _) => path.Contains("by=model", StringComparison.Ordinal) ? Task.FromResult(Body(UsageBody)) : pending.Task,
        };
        await vm.ReadAsync(CancellationToken.None);
        Assert.Equal(2, vm.UsageRows.Count);

        vm.SelectedGrouping = ModelUsageGrouping.Connector;

        Assert.Equal(RoutingUsageState.Loading, vm.UsageState);
        Assert.Equal(RoutingPanelViewModel.UsageReadingText, vm.UsageText);
        Assert.Empty(vm.UsageRows);
        Assert.True(vm.ShowSpinner);

        pending.SetResult(Body(ConnectorBody));
        await vm.LastUsageRead;
        Assert.Equal(RoutingUsageState.Shown, vm.UsageState);
        Assert.False(vm.ShowSpinner);
    }

    [Fact]
    public async Task A_late_answer_for_an_earlier_choice_never_replaces_the_newer_one()
    {
        var services = await ServicesAsync("1.0.11", Hook + TokenomicsOn);
        var slow = new TaskCompletionSource<GatewayResult<JsonDocument>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new RoutingPanelViewModel(services)
        {
            CliRead = new Seam().Cli,
            HealthSource = () => null,
            UsageFetch = (path, _, _) =>
            {
                if (path.Contains("by=model", StringComparison.Ordinal))
                {
                    slowAsked.TrySetResult();
                    return slow.Task; // ignores the cancellation: the answer arrives late whatever happens
                }

                return Task.FromResult(Body(ConnectorBody));
            },
        };

        var full = vm.ReadAsync(CancellationToken.None);
        await slowAsked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        vm.SelectedGrouping = ModelUsageGrouping.Connector;
        await vm.LastUsageRead;
        Assert.Equal("codex", Assert.Single(vm.UsageRows).Text);

        slow.SetResult(Body(UsageBody));
        await full.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(RoutingUsageState.Shown, vm.UsageState);
        Assert.Equal("codex", Assert.Single(vm.UsageRows).Text);
        Assert.Equal("Last 7 days by connector · your account", vm.UsageText);
        Assert.Equal(RoutingPanelViewModel.OffText, vm.StatusText);
        Assert.False(vm.ShowSpinner);
    }

    [Fact]
    public async Task A_failed_read_again_of_the_same_choice_keeps_the_last_rows_marked_stale_and_a_new_choice_does_not()
    {
        var services = await ServicesAsync("1.0.11", Hook + TokenomicsOn);
        var seam = new Seam { Usage = () => Body(UsageBody) };
        var vm = Panel(services, seam);
        vm.Clock = () => new DateTimeOffset(2026, 12, 7, 9, 30, 0, TimeSpan.Zero);
        await vm.ReadAsync(CancellationToken.None);
        Assert.Equal(RoutingUsageState.Shown, vm.UsageState);

        seam.Usage = () => throw new IOException("connection reset");
        await vm.ReadAsync(CancellationToken.None);

        Assert.Equal(RoutingUsageState.Stale, vm.UsageState);
        Assert.Equal("Usage could not be read. Showing the read from 09:30.", vm.UsageText);
        Assert.Equal(2, vm.UsageRows.Count);

        vm.SelectedGrouping = ModelUsageGrouping.Connector;
        await vm.LastUsageRead;
        Assert.Equal(RoutingUsageState.Unavailable, vm.UsageState);
        Assert.Empty(vm.UsageRows);
    }

    [Fact]
    public async Task The_prices_tab_says_the_unit_and_that_prices_are_not_verified_and_an_unreadable_table_is_its_own_line()
    {
        var services = await ServicesAsync("1.0.11", Hook);
        var seam = new Seam { Status = new(0, OnStatus, string.Empty), PricingOutput = new(1, string.Empty, "boom") };
        var vm = Panel(services, seam);
        await vm.ReadAsync(CancellationToken.None);

        Assert.Equal(RoutingPanelViewModel.PricesUnreadableText, vm.PricesText);
        Assert.False(vm.HasPrices);

        UiThread.Run(() =>
        {
            var view = new RoutingPanel { DataContext = vm };
            using var host = new OffscreenHost(view, 980, 692);
            vm.ActiveTab = RoutingPanelViewModel.PricesTab;
            host.Relayout();

            var texts = VisualTree.Descendants<System.Windows.Controls.TextBlock>(view).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
            Assert.Contains("Prices are USD per 1M tokens.", texts);
            Assert.Contains("Configured prices are not verified provider prices. Check them against your provider.", texts);
            Assert.Contains(RoutingPanelViewModel.PricesUnreadableText, texts);
            Assert.DoesNotContain("Models", texts);
        });
    }

    [Fact]
    public async Task The_tabs_and_choices_work_by_keyboard_and_mouse_and_carry_automation_names()
    {
        var services = await ServicesAsync("1.0.11", Hook + TokenomicsOn);
        var seam = new Seam { Usage = () => Body(UsageBody) };
        var vm = Panel(services, seam);
        await vm.ReadAsync(CancellationToken.None);

        UiThread.Run(() =>
        {
            var view = new RoutingPanel { DataContext = vm };
            using var host = new OffscreenHost(view, 980, 692);
            var tabs = (DcSegmented)view.FindName("TabSwitch");
            var periods = (DcSegmented)view.FindName("PeriodSwitch");
            var groupings = (DcSegmented)view.FindName("GroupingSwitch");

            Assert.Equal("Routing view", System.Windows.Automation.AutomationProperties.GetName(tabs));
            Assert.Equal("Usage period", System.Windows.Automation.AutomationProperties.GetName(periods));
            Assert.Equal("Usage grouping", System.Windows.Automation.AutomationProperties.GetName(groupings));
            Assert.Equal(["Routing", "Usage", "Prices"], tabs.Items.Cast<DcSegment>().Select(System.Windows.Automation.AutomationProperties.GetName));
            Assert.Equal(["Day", "Week", "Month"], periods.Items.Cast<DcSegment>().Select(System.Windows.Automation.AutomationProperties.GetName));
            Assert.Equal(
                ["Model", "Connector", "Route", "User", "Group", "Profile"],
                groupings.Items.Cast<DcSegment>().Select(System.Windows.Automation.AutomationProperties.GetName));
            Assert.Equal(System.Windows.Input.KeyboardNavigationMode.Once, System.Windows.Input.KeyboardNavigation.GetTabNavigation(tabs));
            Assert.True(((FrameworkElement)view.FindName("RoutingTabContent")).IsVisible);

            // Keyboard: Right goes to Usage.
            Assert.True(Press(tabs, System.Windows.Input.Key.Right));
            Assert.Equal(RoutingPanelViewModel.UsageTab, vm.ActiveTab);
            host.Relayout();
            Assert.True(((FrameworkElement)view.FindName("UsageTabContent")).IsVisible);
            Assert.False(((FrameworkElement)view.FindName("RoutingTabContent")).IsVisible);
            Assert.True(periods.IsVisible);
            Assert.Equal(ModelUsagePeriod.Week, periods.SelectedValue);

            // The page beside the sidebar at the window's 980 DIP minimum is about 720 wide: the choices wrap, nothing is cut.
            host.Resize(720, 600);
            RenderTo.Png(host, "routing-usage-720");
            Assert.True(groupings.ActualWidth <= 720);
            host.Resize(980, 692);

            // Mouse: picking a segment selects it.
            ((DcSegment)tabs.Items[2]).IsSelected = true;
            Assert.Equal(RoutingPanelViewModel.PricesTab, vm.ActiveTab);
            host.Relayout();
            Assert.True(((FrameworkElement)view.FindName("PricesTabContent")).IsVisible);

            ((DcSegment)tabs.Items[1]).IsSelected = true;
            host.Relayout();
            Assert.True(Press(periods, System.Windows.Input.Key.Home));
            Assert.Equal(ModelUsagePeriod.Day, vm.SelectedPeriod);
            ((DcSegment)groupings.Items[1]).IsSelected = true;
            Assert.Equal(ModelUsageGrouping.Connector, vm.SelectedGrouping);
        });

        await vm.LastUsageRead;
        Assert.Equal("usage?by=connector&since=24h&limit=100", seam.UsagePath);
    }

    private static bool Press(UIElement target, System.Windows.Input.Key key)
    {
        var press = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!, 0, key)
        {
            RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent,
            Source = target,
        };
        target.RaiseEvent(press);
        return press.Handled;
    }

    // ------------------------------------------------------------------ the catalog

    [Theory]
    [InlineData("1.0.11", true)]
    [InlineData("1.0.10", true)]
    [InlineData("1.0.9", false)]
    [InlineData("0.8.10", false)]
    public async Task Model_routing_sits_after_setup_in_system_is_offered_with_the_routing_commands_and_takes_no_chord(string version, bool offered)
    {
        var services = await ServicesAsync(version, Hook);
        var catalog = new PanelCatalog(services);
        var panel = catalog.ById("routing")!;

        // The sidebar title and group are the Mac's (v1.1.40, CUST-383): "Model Routing" in System. The id stays "routing".
        Assert.Equal("Model Routing", panel.Title);
        Assert.Equal(panel.Title, new RoutingPanelViewModel(services).Title); // the page header says what the sidebar says; the tab stays "Routing"
        Assert.Equal("Routing", RoutingPanelViewModel.RoutingTab);
        Assert.Equal("System", panel.Group);
        Assert.Equal(RuntimeCapability.RoutingCli, panel.Requires);
        Assert.Equal(typeof(RoutingPanel), panel.ViewType);
        Assert.Equal(["setup", "routing", "substrate", "activity"], catalog.InGroup("System").Select(p => p.Id));
        Assert.Equal("Govern", DcSections.OfPanelId("routing"));
        Assert.Equal(panel.Icon, DcSections.IconOfPanelId("routing"));

        Assert.Equal(offered, catalog.IsOffered(panel));
        Assert.Null(catalog.ChordFor(panel));
        Assert.Equal(
            ["overview", "alerts", "logs", "audit", "activity", "skills", "mcps", "plugins", "tools", "inventory", "ai-discovery", "registries", "setup", "policies", "ai-runtime"],
            PanelCatalog.ChordIds);
        Assert.Equal(PanelCatalog.ChordIds, catalog.ChordOrder.Take(PanelCatalog.ChordIds.Count).Select(p => p.Id));

        var row = ShellCommandRegistry.BuildPanelCommands(catalog, _ => { }).Single(c => c.Id == "nav.routing");
        Assert.Equal(offered, row.IsEnabled);
        Assert.Null(row.Shortcut);

        UiThread.Run(() =>
        {
            var items = catalog.Panels.ToDictionary(p => p.Id, _ => new DcNavigationItem(), StringComparer.Ordinal);
            MainWindow.ApplyPanelGates(catalog, items);
            Assert.Equal(offered ? Visibility.Visible : Visibility.Collapsed, items["routing"].Visibility);
        });
    }

    [Fact]
    public async Task The_catalog_builds_the_routing_view_model()
    {
        var services = await ServicesAsync("1.0.11", Hook);
        var catalog = new PanelCatalog(services);

        Assert.IsType<RoutingPanelViewModel>(catalog.ById("routing")!.ViewModelFactory(services));
    }

    // ------------------------------------------------------------------ the view

    [Fact]
    public async Task The_view_loads_and_shows_the_status_line_and_no_empty_sections_when_routing_is_off()
    {
        var services = await ServicesAsync("1.0.11", Hook);
        var vm = Panel(services, new Seam());
        await vm.ReadAsync(CancellationToken.None);

        UiThread.Run(() =>
        {
            var view = new RoutingPanel { DataContext = vm };
            using var host = new OffscreenHost(view, 760, 560);

            var texts = VisualTree.Descendants<System.Windows.Controls.TextBlock>(view).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
            Assert.Contains("Routing is off.", texts);
            Assert.DoesNotContain("Usage is not recorded. Tokenomics is off.", texts);
            Assert.DoesNotContain("Models", texts);

            vm.ActiveTab = RoutingPanelViewModel.UsageTab;
            host.Relayout();
            texts = VisualTree.Descendants<System.Windows.Controls.TextBlock>(view).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
            Assert.Contains("Usage is not recorded. Tokenomics is off.", texts);
            Assert.DoesNotContain("Routing is off.", texts);
            Assert.False(((FrameworkElement)view.FindName("PeriodSwitch")).IsVisible);
            Assert.False(((FrameworkElement)view.FindName("GroupingSwitch")).IsVisible);
        });
    }

    // ------------------------------------------------------------------ a hung read (CUST-464 integration)

    [Fact]
    public async Task A_hung_status_read_gives_up_after_the_bound_and_reads_as_could_not_be_read_neutral()
    {
        var services = await ServicesAsync("1.0.11", Hook);
        var vm = new RoutingPanelViewModel(services)
        {
            CliRead = (_, ct) => Task.Delay(Timeout.Infinite, CancellationToken.None).ContinueWith(_ => new RoutingCliOutput(0, OffStatus, string.Empty), TaskScheduler.Default),
            UsageFetch = (_, _, _) => throw new InvalidOperationException("usage must not be read"),
            HealthSource = () => null,
            ReadTimeout = TimeSpan.FromMilliseconds(200),
        };

        var read = vm.ReadAsync(CancellationToken.None);
        Assert.Same(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(10))));
        await read;

        Assert.Equal(RoutingPanelViewModel.UnreadableText, vm.StatusText);
        Assert.Equal("Neutral", vm.StatusTone);
        Assert.Equal("No answer in 0 s.", vm.StatusDetail);
        Assert.False(vm.IsReading);
        Assert.False(vm.ShowSpinner);
        Assert.Empty(vm.Warnings);
    }

    [Fact]
    public async Task A_hung_pricing_read_keeps_the_status_and_leaves_prices_out()
    {
        var services = await ServicesAsync("1.0.11", Hook);
        var vm = new RoutingPanelViewModel(services)
        {
            CliRead = (argv, ct) => argv[1] == "status"
                ? Task.FromResult(new RoutingCliOutput(0, OnStatus, string.Empty))
                : Task.Delay(Timeout.Infinite, CancellationToken.None).ContinueWith(_ => new RoutingCliOutput(0, Pricing, string.Empty), TaskScheduler.Default),
            UsageFetch = (_, _, _) => throw new InvalidOperationException("usage must not be read"),
            HealthSource = () => null,
            ReadTimeout = TimeSpan.FromMilliseconds(200),
        };

        await vm.ReadAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.StartsWith("Routing is on", vm.StatusText, StringComparison.Ordinal);
        Assert.False(vm.HasPrices);
        Assert.False(vm.IsReading);
    }

    [Fact]
    public async Task A_usage_read_that_times_out_or_fails_marks_only_the_usage_unreadable()
    {
        var services = await ServicesAsync("1.0.11", Hook + TokenomicsOn);
        foreach (Func<GatewayResult<JsonDocument>> usage in new Func<GatewayResult<JsonDocument>>[]
                 {
                     () => throw new TaskCanceledException("HTTP timeout"),
                     () => throw new IOException("connection reset"),
                 })
        {
            var seam = new Seam { Status = new(0, OnStatus, string.Empty), PricingOutput = new(0, Pricing, string.Empty), Usage = usage };
            var vm = Panel(services, seam);

            await vm.ReadAsync(CancellationToken.None);

            Assert.StartsWith("Routing is on", vm.StatusText, StringComparison.Ordinal);
            Assert.True(vm.HasModels);
            Assert.Equal(RoutingPanelViewModel.UsageUnreadableText, vm.UsageText);
        }
    }

    [Fact]
    public async Task Leaving_and_coming_back_while_a_read_unwinds_reads_again_for_the_new_visit()
    {
        var services = await ServicesAsync("1.0.11", Hook);
        var calls = 0;
        var firstStarted = new TaskCompletionSource();
        var vm = new RoutingPanelViewModel(services)
        {
            CliRead = async (argv, ct) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    firstStarted.SetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }

                return argv[1] == "status" ? new RoutingCliOutput(0, OffStatus, string.Empty) : new RoutingCliOutput(0, "{}", string.Empty);
            },
            UsageFetch = (_, _, _) => throw new InvalidOperationException("usage must not be read"),
            HealthSource = () => null,
        };

        vm.SetActive(true);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        vm.SetActive(false);
        vm.SetActive(true);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (vm.StatusText != RoutingPanelViewModel.OffText && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal(RoutingPanelViewModel.OffText, vm.StatusText);
    }
    // ------------------------------------------------------------------ the gateway stopped (r14)

    [Fact]
    public async Task With_the_gateway_stopped_routing_status_is_not_run_and_the_page_says_why()
    {
        var services = await ServicesAsync("1.0.12", Hook + TokenomicsOn);
        var seam = new Seam { PricingOutput = new(0, Pricing, string.Empty) };
        var vm = Panel(services, seam);
        vm.GatewayStateSource = () => AppGatewayState.GatewayStopped;

        await vm.ReadAsync(CancellationToken.None);

        // Only the config.yaml read runs: no routing status, no GET /usage.
        Assert.Equal(["routing pricing show --json"], seam.Argv);
        Assert.Equal(0, seam.UsageCalls);
        Assert.Equal("The gateway is not running.", vm.StatusText);
        Assert.Equal("Start it to read routing status.", vm.StatusDetail);
        Assert.Equal("Neutral", vm.StatusTone);
        Assert.Empty(vm.Warnings);
        Assert.False(vm.HasModels);
        Assert.True(vm.HasPrices);
        Assert.Equal(RoutingPanelViewModel.UsageUnreadableText, vm.UsageText);
        Assert.False(vm.IsReading);
    }

    [Fact]
    public async Task When_the_gateway_comes_back_the_page_reads_routing_status_again()
    {
        var services = await ServicesAsync("1.0.12", Hook);
        var seam = new Seam();
        var state = AppGatewayState.GatewayStopped;
        var vm = Panel(services, seam);
        vm.GatewayStateSource = () => state;

        UiThread.Run(() => vm.SetActive(true));
        UiThread.WaitFor(() => !vm.IsReading && vm.StatusText == RoutingPanelViewModel.GatewayStoppedText, "the stopped read", 10_000);
        Assert.DoesNotContain("routing status --json", seam.Argv);

        // Still stopped: nothing new runs.
        UiThread.Run(() => vm.NoteGatewayState(AppGatewayState.GatewayStopped));
        Assert.DoesNotContain("routing status --json", seam.Argv);

        state = AppGatewayState.Running;
        UiThread.Run(() => vm.NoteGatewayState(AppGatewayState.Running));
        UiThread.WaitFor(() => !vm.IsReading && vm.StatusText == RoutingPanelViewModel.OffText, "the read after the gateway came back", 10_000);
        Assert.Contains("routing status --json", seam.Argv);
        UiThread.Run(() => vm.SetActive(false));
    }
}