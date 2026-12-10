using DefenseClaw.App.Services;

namespace DefenseClaw.App.Tests.PendingRestart;

/// <summary>
/// A config editor save that changes <c>fleet.auto_register</c> queues a gateway restart on 1.0.12 (<see cref="DefenseClaw.Core.Runtime.RuntimeCapability.FleetRegistrationRestart"/>)
/// and, as before, none on 1.0.11 and older. Synthetic values only.
/// </summary>
public sealed class FleetRegistrationRestartQueueTests
{
    private const string Before = "fleet:\n  auto_register: false\n";
    private const string After = "fleet:\n  auto_register: true\n";

    [Fact]
    public void On_1_0_12_the_save_queues_a_restart_that_names_the_fleet_section()
    {
        var reason = RestartQueueRules.ConfigSaveReason(Before, After, RestartQueueRules.ConfigSavedText, gatewayHotReloads: true, routingHotReloads: true, routingEnabledInGateway: true, fleetRegistrationRestart: true);

        Assert.NotNull(reason);
        Assert.Contains("fleet", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Before_1_0_12_the_same_save_queues_nothing()
    {
        Assert.Null(RestartQueueRules.ConfigSaveReason(Before, After, RestartQueueRules.ConfigSavedText, gatewayHotReloads: true, routingHotReloads: true, routingEnabledInGateway: true));
    }
}
