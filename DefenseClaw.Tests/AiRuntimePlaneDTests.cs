using DefenseClaw.Core.AiRuntime;
using DefenseClaw.Core.Config;

namespace DefenseClaw.Tests;

/// <summary>
/// Plane D runtime visibility (1.0.13): <c>AiRuntimeCommands.Enable</c> flags, <c>RuntimeMonitoringConfig.EffectivePlanes</c>, and
/// <c>RuntimeMonitoringState.Build</c> showing Plane D only when selected or reported by the gateway.
/// </summary>
public sealed class AiRuntimePlaneDTests
{
    private static RuntimeMonitoringConfig Config(string yaml) => RuntimeMonitoringConfig.From(ConfigYamlReader.Parse(yaml));

    [Fact]
    public void Enable_emits_runtime_visibility_flag_only_when_specified()
    {
        Assert.Equal(
            ["agent", "discovery", "runtime", "enable", "--yes", "--enable-runtime-visibility"],
            AiRuntimeCommands.Enable(new AiRuntimeEnableOptions(RuntimeVisibility: true)));

        Assert.Equal(
            ["agent", "discovery", "runtime", "enable", "--yes", "--no-enable-runtime-visibility"],
            AiRuntimeCommands.Enable(new AiRuntimeEnableOptions(RuntimeVisibility: false)));

        Assert.Equal(
            ["agent", "discovery", "runtime", "enable", "--yes"],
            AiRuntimeCommands.Enable(new AiRuntimeEnableOptions(RuntimeVisibility: null)));
    }

    [Fact]
    public void EffectivePlanes_includes_d_when_listed_and_keeps_empty_default_at_a_b()
    {
        var withD = Config("ai_discovery:\n  runtime:\n    enabled: true\n    planes: [a, b, d]\n");
        Assert.Equal(["a", "b", "d"], withD.EffectivePlanes);
        Assert.True(withD.PlaneSelected("d"));

        var empty = Config("ai_discovery:\n  runtime:\n    enabled: true\n");
        Assert.Equal(["a", "b"], empty.EffectivePlanes);
        Assert.False(empty.PlaneSelected("d"));
    }

    [Fact]
    public void RuntimeMonitoringState_shows_3_planes_normally_and_4_when_plane_d_is_selected_or_reported()
    {
        var withoutD = Config("ai_discovery:\n  runtime:\n    enabled: true\n    planes: [a, b]\n");
        var stateWithoutD = RuntimeMonitoringState.Build(withoutD, RuntimeHealthView.NotReported, gatewayAnswered: false, GatewayElevation.Unknown, null);
        Assert.Equal(3, stateWithoutD.Planes.Count);
        Assert.DoesNotContain(stateWithoutD.Planes, p => p.Id == "d");

        var withD = Config("ai_discovery:\n  runtime:\n    enabled: true\n    planes: [a, b, d]\n");
        var stateWithD = RuntimeMonitoringState.Build(withD, RuntimeHealthView.NotReported, gatewayAnswered: false, GatewayElevation.NotElevated, null);
        Assert.Equal(4, stateWithD.Planes.Count);
        var planeD = stateWithD.Planes.Single(p => p.Id == "d");
        Assert.Equal("D · runtime visibility", planeD.DisplayName);
        Assert.True(planeD.SelectedInConfig);
        Assert.Contains(planeD.Requirements, r => r.State == RuntimeRequirementState.Met && r.Text.Contains("without administrator rights", StringComparison.Ordinal));
        Assert.DoesNotContain(planeD.Requirements, r => r.Text.Contains("Security log", StringComparison.Ordinal));

        var healthWithD = new RuntimeHealthView(
            Reported: true,
            State: "running",
            LastError: string.Empty,
            Degraded: false,
            Planes: new Dictionary<string, RuntimeHealthPlane>(StringComparer.OrdinalIgnoreCase)
            {
                ["d"] = new(Available: true, Running: true, Mechanism: "Toolhelp32", Reason: string.Empty),
            });
        var stateFromHealth = RuntimeMonitoringState.Build(withoutD, healthWithD, gatewayAnswered: true, GatewayElevation.NotElevated, null);
        Assert.Equal(4, stateFromHealth.Planes.Count);
        var healthPlaneD = stateFromHealth.Planes.Single(p => p.Id == "d");
        Assert.Equal(RuntimePlaneRunState.Running, healthPlaneD.Run);
        Assert.Contains("Toolhelp32", healthPlaneD.RunText, StringComparison.Ordinal);
    }
}
