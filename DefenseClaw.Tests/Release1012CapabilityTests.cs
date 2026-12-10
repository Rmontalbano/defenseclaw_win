using DefenseClaw.Core.Runtime;

namespace DefenseClaw.Tests;

/// <summary>
/// The version-judged capabilities of DefenseClaw 1.0.12 (CUST-506), synthetic throughout: each is present from 1.0.12 on, absent before it (1.0.11 and
/// 1.0.1 included: the release number is compared as a version, not as text), absent on a runtime whose commands were never read, and named with its
/// release in About. Every earlier capability stays present on 1.0.12.
/// </summary>
public sealed class Release1012CapabilityTests
{
    private const string Help = "Usage: defenseclaw [OPTIONS] COMMAND [ARGS]...\n\nCommands:\n  setup  Configure.\n";

    private static readonly RuntimeCapability[] Added =
    [
        RuntimeCapability.FleetRegistrationRestart,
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
    public void A_capability_is_present_from_1_0_12_on_and_absent_before_it(RuntimeCapability capability)
    {
        foreach (var version in new[] { "0.8.10", "1.0.0", "1.0.1", "1.0.2", "1.0.9", "1.0.10", "1.0.11", "nightly" })
        {
            Assert.False(Probe(version).Capabilities.Has(capability));
        }

        foreach (var version in new[] { "1.0.12", "1.0.13", "1.1.0", "2.0.0" })
        {
            Assert.True(Probe(version).Capabilities.Has(capability));
        }
    }

    [Theory]
    [MemberData(nameof(Capabilities))]
    public void A_capability_is_absent_without_evidence_and_names_its_release(RuntimeCapability capability)
    {
        Assert.False(RuntimeCapabilities.Unknown.Has(capability));
        Assert.False(Probe("1.0.12", help: null).Capabilities.Has(capability));
        Assert.Contains("1.0.12", RuntimeCapabilityCatalog.DisplayName(capability), StringComparison.Ordinal);
        Assert.Contains("1.0.12", RuntimeCapabilityCatalog.Marker(capability), StringComparison.Ordinal);
        Assert.Contains(capability, RuntimeCapabilityCatalog.All);
    }

    [Fact]
    public void Everything_a_1_0_11_runtime_has_a_1_0_12_runtime_has_too_and_what_1_0_12_adds_is_this_list()
    {
        var at1011 = RuntimeCapabilityCatalog.All.Where(c => Probe("1.0.11").Capabilities.Has(c)).ToHashSet();
        var at1012 = RuntimeCapabilityCatalog.All.Where(c => Probe("1.0.12").Capabilities.Has(c)).ToHashSet();

        Assert.Subset(at1012, at1011);
        Assert.Equal(Added.ToHashSet(), at1012.Except(at1011).ToHashSet());
    }

    [Fact]
    public void The_release_constant_is_1_0_12()
    {
        Assert.Equal(new Version(1, 0, 12), RuntimeProbe.Release1012);
        Assert.True(RuntimeProbe.Release1012 > RuntimeProbe.Release1011);
    }
}
