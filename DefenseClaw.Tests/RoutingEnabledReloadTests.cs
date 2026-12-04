using DefenseClaw.Core.Config;

namespace DefenseClaw.Tests;

/// <summary>
/// <c>routing.enabled</c> and the gateway restart (1.0.11): the gateway applies it on reload when the classifier runs in the gateway (<c>rules</c>,
/// <c>systemone</c>), and the 1.0.11 CLI says so (cmd_config.py:793-809@1.0.11). An unset classifier is <c>vllm_sr</c> and restarts; 1.0.10 is unchanged.
/// </summary>
public sealed class RoutingEnabledReloadTests
{
    private static string Config(string? classifier, bool enabled) =>
        "routing:\n" +
        (classifier is null ? string.Empty : $"  classifier: {classifier}\n") +
        $"  enabled: {(enabled ? "true" : "false")}\n" +
        "  default_alias: fast\n";

    [Theory]
    [InlineData("rules")]
    [InlineData("systemone")]
    [InlineData("\"rules\"")]
    public void On_1_0_11_enabled_with_an_in_gateway_classifier_applies_on_reload(string classifier)
    {
        var verdict = ConfigReloadRules.Classify(Config(classifier, false), Config(classifier, true), routingHotReload: true, routingEnabledInGateway: true);

        Assert.True(verdict.HotOnly);
        Assert.Equal(["routing.enabled"], verdict.ChangedPaths);
        Assert.Empty(verdict.RestartPaths);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("vllm_sr")]
    [InlineData("Rules")]
    [InlineData("something_else")]
    public void On_1_0_11_enabled_with_vllm_sr_unset_or_unknown_classifier_still_restarts(string? classifier)
    {
        var verdict = ConfigReloadRules.Classify(Config(classifier, false), Config(classifier, true), routingHotReload: true, routingEnabledInGateway: true);

        Assert.Equal(["routing.enabled"], verdict.RestartPaths);
    }

    [Fact]
    public void A_change_of_classifier_in_the_same_write_keeps_both_restarts()
    {
        var verdict = ConfigReloadRules.Classify(Config("vllm_sr", false), Config("rules", true), routingHotReload: true, routingEnabledInGateway: true);

        Assert.Equal(["routing.classifier", "routing.enabled"], verdict.RestartPaths);
    }

    [Fact]
    public void On_1_0_10_and_older_enabled_restarts_as_before()
    {
        var before = Config("rules", false);
        var after = Config("rules", true);

        Assert.Equal(["routing.enabled"], ConfigReloadRules.Classify(before, after, routingHotReload: true).RestartPaths);
        Assert.Equal(["routing.enabled"], ConfigReloadRules.Classify(before, after, routingHotReload: true, routingEnabledInGateway: false).RestartPaths);
        Assert.Equal(["routing.enabled"], ConfigReloadRules.Classify(before, after, routingHotReload: false).RestartPaths);
        Assert.Equal(["routing.enabled"], ConfigReloadRules.Classify(before, after).RestartPaths);
    }

    [Fact]
    public void A_gateway_set_to_restart_on_reload_restarts_even_with_an_in_gateway_classifier()
    {
        const string mode = "gateway:\n  config_reload:\n    mode: restart\n";
        var verdict = ConfigReloadRules.Classify(mode + Config("rules", false), mode + Config("rules", true), routingHotReload: true, routingEnabledInGateway: true);

        Assert.Equal(["routing.enabled"], verdict.RestartPaths);
    }

    [Fact]
    public void Other_restart_keys_in_the_same_write_still_restart()
    {
        const string before = "routing:\n  classifier: rules\n  enabled: false\n  port: 8080\n";
        const string after = "routing:\n  classifier: rules\n  enabled: true\n  port: 8081\n";

        var verdict = ConfigReloadRules.Classify(before, after, routingHotReload: true, routingEnabledInGateway: true);

        Assert.Equal(["routing.port"], verdict.RestartPaths);
    }
}
