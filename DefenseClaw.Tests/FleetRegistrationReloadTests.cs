using DefenseClaw.Core.Config;

namespace DefenseClaw.Tests;

/// <summary>
/// <c>fleet.auto_register</c> and <c>fleet.verdict_cache_size</c> and the gateway restart (1.0.12): the gateway sets them up at start and holds them back on
/// reload (configwrite.go:658-664 and config_manager.go:2450-2453@1.0.12). 1.0.11 listed them as hot (configwrite.go:651-653@1.0.11), so a runtime without
/// the capability keeps the old answer. The other fleet keys are unchanged. Synthetic values only.
/// </summary>
public sealed class FleetRegistrationReloadTests
{
    private const string Before = "fleet:\n  auto_register: false\n  verdict_cache_size: 100\n  allow_key_over_http: false\n  trust_proxy_headers: false\n";

    [Theory]
    [InlineData("auto_register: false", "auto_register: true", "fleet.auto_register")]
    [InlineData("verdict_cache_size: 100", "verdict_cache_size: 500", "fleet.verdict_cache_size")]
    public void On_1_0_12_a_changed_registration_key_needs_a_restart(string from, string to, string path)
    {
        var after = Before.Replace(from, to, StringComparison.Ordinal);

        var verdict = ConfigReloadRules.Classify(Before, after, routingHotReload: true, routingEnabledInGateway: true, fleetRegistrationRestart: true);

        Assert.Equal([path], verdict.ChangedPaths);
        Assert.Equal([path], verdict.RestartPaths);
        Assert.False(verdict.HotOnly);
    }

    [Theory]
    [InlineData("auto_register: false", "auto_register: true")]
    [InlineData("verdict_cache_size: 100", "verdict_cache_size: 500")]
    public void Before_1_0_12_the_same_change_is_still_applied_in_place(string from, string to)
    {
        var after = Before.Replace(from, to, StringComparison.Ordinal);

        Assert.True(ConfigReloadRules.Classify(Before, after, routingHotReload: true, routingEnabledInGateway: true).HotOnly);
        Assert.True(ConfigReloadRules.Classify(Before, after, routingHotReload: true, routingEnabledInGateway: true, fleetRegistrationRestart: false).HotOnly);
        Assert.True(ConfigReloadRules.Classify(Before, after).HotOnly);
    }

    [Theory]
    [InlineData("allow_key_over_http: false", "allow_key_over_http: true")]
    [InlineData("trust_proxy_headers: false", "trust_proxy_headers: true")]
    public void On_1_0_12_the_other_hot_fleet_keys_stay_hot(string from, string to)
    {
        var after = Before.Replace(from, to, StringComparison.Ordinal);

        Assert.True(ConfigReloadRules.Classify(Before, after, routingHotReload: true, routingEnabledInGateway: true, fleetRegistrationRestart: true).HotOnly);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void The_path_rule_follows_the_capability(bool capability, bool restart)
    {
        Assert.Equal(restart, ConfigReloadRules.NeedsRestart(["fleet", "auto_register"], routingHotReload: true, fleetRegistrationRestart: capability));
        Assert.Equal(restart, ConfigReloadRules.NeedsRestart(["fleet", "verdict_cache_size"], routingHotReload: true, fleetRegistrationRestart: capability));
        Assert.True(ConfigReloadRules.NeedsRestart(["fleet", "mqtt_broker_url"], routingHotReload: true, fleetRegistrationRestart: capability));
        Assert.False(ConfigReloadRules.NeedsRestart(["fleet", "allow_key_over_http"], routingHotReload: true, fleetRegistrationRestart: capability));
        Assert.False(ConfigReloadRules.NeedsRestart(["guardrail", "mode"], routingHotReload: true, fleetRegistrationRestart: capability));
    }

    [Fact]
    public void The_list_is_the_two_keys_1_0_12_added()
    {
        Assert.Equal(["fleet.auto_register", "fleet.verdict_cache_size"], ConfigReloadRules.FleetRegistrationRestartKeys);
    }
}
