using DefenseClaw.Core.Policy;

namespace DefenseClaw.Tests;

/// <summary>
/// The effects lane of the guardrail cascade is on by default from 1.0.11 (cascade_lanes.go@1.0.11:36-40). A runtime with
/// <c>RuntimeCapability.CascadeEffectsLaneOn</c> reads an unset lane as on; a 1.0.10 runtime keeps its lines byte for byte.
/// </summary>
public sealed class GuardrailCascadeEffectsLaneTests
{
    private const string OwnerShape =
        "guardrail:\n  enabled: true\n  connector: codex\n  connectors:\n    codex:\n      mode: observe\n  judge:\n    enabled: false\n";

    private const string Release1010Default =
        "Cascade: default (the rule pack decides; the effects and secret-flow lanes only measure, in shadow)";

    private static string Lanes(string lanes) => "guardrail:\n  cascade:\n    lanes:\n" + lanes;

    [Fact]
    public void The_owners_shape_on_1_0_11_says_the_effects_lane_is_on_and_warns_about_nothing()
    {
        var cascade = GuardrailCascade.Parse(OwnerShape, effectsLaneOn: true);

        Assert.False(cascade.IsSet);
        Assert.Equal("on", cascade.LaneMode("effects"));
        Assert.Equal("shadow", cascade.LaneMode("secret_flow"));
        Assert.Equal(
            new[] { "Cascade: default (the rule pack decides; the effects lane is on; the secret-flow lane only measures, in shadow)" },
            cascade.Lines(new[] { "codex" }));
        Assert.Equal("default", cascade.Summary);
        Assert.Equal("shadow", cascade.SecretFlowMode);
    }

    [Fact]
    public void The_owners_shape_on_1_0_10_is_unchanged()
    {
        var before = GuardrailCascade.Parse(OwnerShape);
        var explicit1010 = GuardrailCascade.Parse(OwnerShape, effectsLaneOn: false);

        Assert.Equal(new[] { Release1010Default }, before.Lines(new[] { "codex" }));
        Assert.Equal(before.Lines(new[] { "codex" }), explicit1010.Lines(new[] { "codex" }));
        Assert.Equal("shadow", explicit1010.LaneMode("effects"));
        Assert.Equal(new[] { Release1010Default }, GuardrailCascade.Default.Lines());
    }

    [Theory]
    [InlineData("      effects: shadow\n")]
    [InlineData("      effects: off\n")]
    [InlineData("      effects: on\n")]
    [InlineData("      effects: shadow\n      secret_flow: off\n")]
    [InlineData("      alignment: alert\n")]
    public void Every_1_0_10_set_cascade_reads_the_same_with_or_without_the_parameter(string lanes)
    {
        var yaml = Lanes(lanes);

        Assert.Equal(GuardrailCascade.Parse(yaml).Lines(), GuardrailCascade.Parse(yaml, effectsLaneOn: false).Lines());
    }

    [Fact]
    public void On_1_0_10_an_explicit_shadow_is_the_default_and_on_is_listed()
    {
        Assert.DoesNotContain(GuardrailCascade.Parse(Lanes("      effects: shadow\n")).Lines(), l => l.StartsWith("lanes.effects", StringComparison.Ordinal));
        Assert.Contains("lanes.effects: on", GuardrailCascade.Parse(Lanes("      effects: on\n")).Lines());
    }

    [Fact]
    public void On_1_0_11_an_explicit_shadow_or_off_is_listed_and_on_is_the_default()
    {
        var shadow = GuardrailCascade.Parse(Lanes("      effects: shadow\n"), effectsLaneOn: true);
        var off = GuardrailCascade.Parse(Lanes("      effects: off\n"), effectsLaneOn: true);
        var on = GuardrailCascade.Parse(Lanes("      effects: on\n"), effectsLaneOn: true);

        Assert.Contains("lanes.effects: shadow", shadow.Lines());
        Assert.Equal("shadow", shadow.SecretFlowMode);
        Assert.Contains("lanes.effects: off", off.Lines());
        Assert.Equal("off", off.SecretFlowMode);
        Assert.Contains("Secret-flow tracking: off", off.Lines());
        Assert.True(on.IsSet);
        Assert.DoesNotContain(on.Lines(), l => l.StartsWith("lanes.effects", StringComparison.Ordinal));
        Assert.Equal("on", on.LaneMode("effects"));
    }

    // Review finding (CUST-464): the "effects lane is on" wording must never reach a 1.0.10 runtime. The expected lines are what a751a37 wrote.
    [Theory]
    [InlineData("on", false, new[] { "Cascade: set in config.yaml", "lanes.effects: on", "Secret-flow tracking: shadow" })]
    [InlineData("shadow", false, new[] { "Cascade: set in config.yaml", "Secret-flow tracking: shadow" })]
    [InlineData("off", false, new[] { "Cascade: set in config.yaml", "lanes.effects: off", "Secret-flow tracking: off" })]
    [InlineData("on", true, new[] { "Cascade: set in config.yaml", "Secret-flow tracking: shadow" })]
    [InlineData("shadow", true, new[] { "Cascade: set in config.yaml", "lanes.effects: shadow", "Secret-flow tracking: shadow" })]
    [InlineData("off", true, new[] { "Cascade: set in config.yaml", "lanes.effects: off", "Secret-flow tracking: off" })]
    public void An_explicit_effects_lane_reads_as_before_on_1_0_10_and_by_the_new_default_on_1_0_11(string effects, bool effectsLaneOn, string[] expected)
    {
        var cascade = GuardrailCascade.Parse(Lanes($"      effects: {effects}\n"), effectsLaneOn);

        Assert.Equal(expected, cascade.Lines());
        if (!effectsLaneOn)
        {
            Assert.DoesNotContain(cascade.Lines(), l => l.Contains("lane is on", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void On_1_0_11_the_default_line_keeps_the_secret_flow_lane_in_shadow_and_other_lanes_unchanged()
    {
        var cascade = GuardrailCascade.Parse(string.Empty, effectsLaneOn: true);

        Assert.Equal("off", cascade.LaneMode("alignment"));
        Assert.Equal("on", cascade.LaneMode("nonshell"));
        Assert.Equal("shadow", cascade.LaneMode("secret_flow"));
        Assert.Equal(string.Empty, cascade.LaneMode("no_such_lane"));
        Assert.True(cascade.EffectsLaneOnByDefault);
        Assert.False(GuardrailCascade.Default.EffectsLaneOnByDefault);
    }
}
