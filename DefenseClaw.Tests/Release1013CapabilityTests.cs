using DefenseClaw.Core.Config;
using DefenseClaw.Core.Runtime;

namespace DefenseClaw.Tests;

/// <summary>
/// The version-judged capabilities of DefenseClaw 1.0.13, synthetic throughout: each is present from 1.0.13 on, absent before it (1.0.12 and
/// 1.0.1 included), absent on a runtime whose commands were never read, and named with its release in About. Every earlier capability stays present on 1.0.13.
/// </summary>
public sealed class Release1013CapabilityTests
{
    private const string Help = "Usage: defenseclaw [OPTIONS] COMMAND [ARGS]...\n\nCommands:\n  setup  Configure.\n";

    private static readonly RuntimeCapability[] Added =
    [
        RuntimeCapability.RuntimeVisibilityPlaneD,
        RuntimeCapability.PriorityProfileSelection,
        RuntimeCapability.Config1013Keys,
    ];

    public static TheoryData<RuntimeCapability> Capabilities()
    {
        var data = new TheoryData<RuntimeCapability>();
        foreach (var capability in Added)
        {
            data.Add(capability);
        }

        return data;
    }

    private static RuntimeSnapshot Probe(string version, string? help = Help) =>
        RuntimeProbe.Evaluate(
            new RuntimeProbeScreens("{\"name\":\"defenseclaw-cli\",\"version\":\"" + version + "\",\"schema_version\":1}", help, help, null, null, null, null, null),
            "test", "fp", DateTimeOffset.UnixEpoch);

    [Theory]
    [MemberData(nameof(Capabilities))]
    public void A_capability_is_present_from_1_0_13_on_and_absent_before_it(RuntimeCapability capability)
    {
        foreach (var version in new[] { "0.8.10", "1.0.0", "1.0.1", "1.0.10", "1.0.11", "1.0.12", "nightly" })
        {
            Assert.False(Probe(version).Capabilities.Has(capability));
        }

        foreach (var version in new[] { "1.0.13", "1.0.14", "1.1.0", "2.0.0" })
        {
            Assert.True(Probe(version).Capabilities.Has(capability));
        }
    }

    [Theory]
    [MemberData(nameof(Capabilities))]
    public void A_capability_is_absent_without_evidence_and_names_its_release(RuntimeCapability capability)
    {
        Assert.False(RuntimeCapabilities.Unknown.Has(capability));
        Assert.False(Probe("1.0.13", help: null).Capabilities.Has(capability));
        Assert.Contains("1.0.13", RuntimeCapabilityCatalog.DisplayName(capability), StringComparison.Ordinal);
        Assert.Contains("1.0.13", RuntimeCapabilityCatalog.Marker(capability), StringComparison.Ordinal);
        Assert.Contains(capability, RuntimeCapabilityCatalog.All);
    }

    [Fact]
    public void Everything_a_1_0_12_runtime_has_a_1_0_13_runtime_has_too_and_what_1_0_13_adds_is_this_list()
    {
        var at1012 = RuntimeCapabilityCatalog.All.Where(c => Probe("1.0.12").Capabilities.Has(c)).ToHashSet();
        var at1013 = RuntimeCapabilityCatalog.All.Where(c => Probe("1.0.13").Capabilities.Has(c)).ToHashSet();

        Assert.Subset(at1013, at1012);
        Assert.Equal(Added.ToHashSet(), at1013.Except(at1012).ToHashSet());
    }

    [Fact]
    public void The_release_constant_is_1_0_13()
    {
        Assert.Equal(new Version(1, 0, 13), RuntimeProbe.Release1013);
        Assert.True(RuntimeProbe.Release1013 > RuntimeProbe.Release1012);
    }

    [Fact]
    public void The_1_0_13_guardrail_and_discovery_keys_reload_in_place()
    {
        const string before = """
            guardrail:
              profile_selection: strictest
              profiles:
                dev:
                  priority: 20
            ai_discovery:
              runtime:
                enable_file_drop_detection: false
                file_drop_roots: []
            """;

        const string after = """
            guardrail:
              profile_selection: priority
              profiles:
                dev:
                  priority: 10
            ai_discovery:
              runtime:
                enable_file_drop_detection: true
                file_drop_roots:
                  - C:\work
            """;

        var verdict = ConfigReloadRules.Classify(before, after, routingHotReload: true, routingEnabledInGateway: true, fleetRegistrationRestart: true);
        Assert.True(verdict.HotOnly);
        Assert.Empty(verdict.RestartPaths);
        Assert.Contains("guardrail.profile_selection", verdict.ChangedPaths);
        Assert.Contains("guardrail.profiles.dev.priority", verdict.ChangedPaths);
        Assert.Contains("ai_discovery.runtime.enable_file_drop_detection", verdict.ChangedPaths);
        Assert.Contains("ai_discovery.runtime.file_drop_roots", verdict.ChangedPaths);
    }
}
