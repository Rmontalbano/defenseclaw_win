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
        Assert.Equal("defenseclaw setup tokenomics --enable", vm.UsageHint!.Command);
        Assert.True(vm.ShowUsageLine);

        Assert.Equal(0, seam.UsageCalls);
        Assert.False(vm.HasWarnings || vm.HasRouteOnly || vm.HasModels || vm.HasRules || vm.HasBudgets || vm.HasDecisions || vm.HasUsageRows || vm.HasPrices);
        Assert.Empty(vm.Warnings);
        Assert.Equal(ReadArgv, seam.Argv);
    }

    [Fact]
    public async Task A_runtime_without_tokenomics_leaves_the_usage_line_out()
    {
        var services = await ServicesAsync("1.0.9", Hook);
        var vm = Panel(services, new Seam());

        await vm.ReadAsync(CancellationToken.None);

        Assert.False(vm.ShowUsageLine);
        Assert.Equal(string.Empty, vm.UsageText);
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

        Assert.Equal(ModelUsageReader.Route, seam.UsagePath);
        Assert.Equal(ModelUsageReader.MaxBytes, seam.UsageMax);
        Assert.Equal(1, seam.UsageCalls);
        Assert.Equal("Model usage, last 24 h", vm.UsageText);
        Assert.Equal(2, vm.UsageRows.Count);
        Assert.Equal("acme/swift-1", vm.UsageRows[0].Text);
        Assert.Equal("12 calls, 3,400 input tokens, 1,200 output tokens", vm.UsageRows[0].Detail);
        Assert.Equal("$0.04", vm.UsageRows[0].Mark);
        Assert.Equal("other", vm.UsageRows[1].Text);
        Assert.Equal("no price", vm.UsageRows[1].Mark);

        var price = Assert.Single(vm.PriceRows);
        Assert.Equal("acme/swift-1", price.Text);
        Assert.Equal("input $2.50 / output $10.00 / cache read $0.25 per 1M tokens", price.Detail);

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
        Assert.Equal("No model calls in the last 24 h.", await LineAsync("{\"enabled\":true,\"rows\":[]}"));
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

    // ------------------------------------------------------------------ the catalog

    [Theory]
    [InlineData("1.0.11", true)]
    [InlineData("1.0.10", true)]
    [InlineData("1.0.9", false)]
    [InlineData("0.8.10", false)]
    public async Task Routing_sits_right_after_policies_in_govern_is_offered_with_the_routing_commands_and_takes_no_chord(string version, bool offered)
    {
        var services = await ServicesAsync(version, Hook);
        var catalog = new PanelCatalog(services);
        var panel = catalog.ById("routing")!;

        Assert.Equal("Routing", panel.Title);
        Assert.Equal("Govern", panel.Group);
        Assert.Equal(RuntimeCapability.RoutingCli, panel.Requires);
        Assert.Equal(typeof(RoutingPanel), panel.ViewType);
        Assert.Equal(["skills", "mcps", "plugins", "tools", "policies", "routing", "sandboxes"], catalog.InGroup("Govern").Select(p => p.Id));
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
            Assert.Contains("Usage is not recorded. Tokenomics is off.", texts);
            Assert.DoesNotContain("Models", texts);
            Assert.DoesNotContain("Prices", texts);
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
}