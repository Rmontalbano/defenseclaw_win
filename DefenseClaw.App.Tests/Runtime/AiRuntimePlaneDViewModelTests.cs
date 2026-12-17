using DefenseClaw.App.Services.Updates;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.AiRuntime;

namespace DefenseClaw.App.Tests.Runtime;

/// <summary>
/// Plane D rollback notes (<see cref="RollbackConfigKeys"/>) and enable-summary phrasing (<see cref="AiRuntimePanelViewModel.Describe"/>).
/// </summary>
public sealed class AiRuntimePlaneDViewModelTests
{
    [Fact]
    public void Rollback_flags_plane_d_before_1_0_13_and_accepts_it_at_1_0_13()
    {
        const string yaml = """
            ai_discovery:
              runtime:
                enabled: true
                planes: [a, b, d]
            """;

        var to1012 = RollbackConfigKeys.Evaluate(yaml, "1.0.12");
        Assert.NotNull(to1012);
        Assert.Contains("ai_discovery.runtime.planes (d)", to1012.Keys);
        Assert.Contains("DefenseClaw 1.0.12 does not accept", to1012.Note, StringComparison.Ordinal);

        Assert.Null(RollbackConfigKeys.Evaluate(yaml, "1.0.13"));
    }

    [Fact]
    public void Describe_mentions_plane_d_only_when_set()
    {
        var withOn = AiRuntimePanelViewModel.Describe(new AiRuntimeEnableOptions(RuntimeVisibility: true));
        Assert.Contains("Plane D (runtime visibility): turned on (--enable-runtime-visibility).", withOn, StringComparison.Ordinal);

        var withOff = AiRuntimePanelViewModel.Describe(new AiRuntimeEnableOptions(RuntimeVisibility: false));
        Assert.Contains("Plane D (runtime visibility): turned off (--no-enable-runtime-visibility).", withOff, StringComparison.Ordinal);

        var withNull = AiRuntimePanelViewModel.Describe(new AiRuntimeEnableOptions(RuntimeVisibility: null));
        Assert.DoesNotContain("Plane D", withNull, StringComparison.Ordinal);
    }
}
