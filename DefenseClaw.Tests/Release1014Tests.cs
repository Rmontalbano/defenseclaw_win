using DefenseClaw.Core.Config;
using DefenseClaw.Core.Runtime;

namespace DefenseClaw.Tests;

/// <summary>What DefenseClaw 1.0.14 adds to the config: the capability, the rollback floor and the reload rule. Synthetic throughout.</summary>
public sealed class Release1014Tests
{
    private const string Help = "Usage: defenseclaw [OPTIONS] COMMAND [ARGS]...\n\nCommands:\n  setup  Configure.\n";

    private const string Yaml = "emergency_stop:\n  enabled: true\n  layers:\n    process: auto\n";

    private static RuntimeSnapshot Probe(string version, string? help = Help) =>
        RuntimeProbe.Evaluate(
            new RuntimeProbeScreens("{\"name\":\"defenseclaw-cli\",\"version\":\"" + version + "\",\"schema_version\":1}", help, help, null, null, null, null, null),
            "test", "fp", DateTimeOffset.UnixEpoch);

    [Theory]
    [InlineData("0.8.10", false)]
    [InlineData("1.0.1", false)]
    [InlineData("1.0.13", false)]
    [InlineData("nightly", false)]
    [InlineData("1.0.14", true)]
    [InlineData("1.0.15", true)]
    [InlineData("1.1.0", true)]
    public void Its_capabilities_are_there_from_1_0_14_on(string version, bool expected)
    {
        Assert.Equal(expected, Probe(version).Capabilities.Has(RuntimeCapability.EmergencyStop));
        Assert.Equal(expected, Probe(version).Capabilities.Has(RuntimeCapability.Config1014Keys));
    }

    [Fact]
    public void Each_capability_needs_evidence_and_names_its_release()
    {
        foreach (var capability in new[] { RuntimeCapability.Config1014Keys, RuntimeCapability.EmergencyStop })
        {
            Assert.False(RuntimeCapabilities.Unknown.Has(capability));
            Assert.False(Probe("1.0.14", help: null).Capabilities.Has(capability));
            Assert.Contains("1.0.14", RuntimeCapabilityCatalog.DisplayName(capability), StringComparison.Ordinal);
            Assert.Contains("1.0.14", RuntimeCapabilityCatalog.Marker(capability), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void They_are_all_1_0_14_adds_to_what_1_0_13_has()
    {
        var at1013 = RuntimeCapabilityCatalog.All.Where(c => Probe("1.0.13").Capabilities.Has(c)).ToHashSet();
        var at1014 = RuntimeCapabilityCatalog.All.Where(c => Probe("1.0.14").Capabilities.Has(c)).ToHashSet();

        Assert.Subset(at1014, at1013);
        Assert.Equal([RuntimeCapability.Config1014Keys, RuntimeCapability.EmergencyStop], at1014.Except(at1013).Order());
    }

    [Fact]
    public void A_rollback_below_1_0_14_names_the_block_once()
    {
        var reader = ConfigYamlReader.Parse(Yaml);

        Assert.Equal(["emergency_stop"], ConfigKeyFloors.RefusedBy(reader, new Version(1, 0, 13)));
        Assert.Empty(ConfigKeyFloors.RefusedBy(reader, new Version(1, 0, 14)));
    }

    [Fact]
    public void A_changed_added_or_removed_block_applies_without_a_restart()
    {
        foreach (var (before, after) in new[]
        {
            (Yaml, Yaml.Replace("auto", "off", StringComparison.Ordinal)),
            ("guardrail:\n  enabled: true\n", "guardrail:\n  enabled: true\n" + Yaml),
            ("guardrail:\n  enabled: true\n" + Yaml, "guardrail:\n  enabled: true\n"),
        })
        {
            var verdict = ConfigReloadRules.Classify(before, after);

            Assert.True(verdict.HotOnly);
            Assert.Contains(verdict.ChangedPaths, static p => p.StartsWith("emergency_stop", StringComparison.Ordinal));
        }
    }
}
