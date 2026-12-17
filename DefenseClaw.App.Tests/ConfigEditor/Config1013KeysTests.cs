using DefenseClaw.App.ViewModels.ConfigEditor;
using DefenseClaw.Core.Config;

namespace DefenseClaw.App.Tests.ConfigEditor;

/// <summary>
/// The 1.0.13 config keys in <see cref="ConfigFieldCatalog"/> and priority profile notes in <see cref="ConfigRuntimeNotes"/>.
/// </summary>
public sealed class Config1013KeysTests
{
    private static readonly ConfigChoiceProfile Older = ConfigChoiceProfile.ForHost(config1011Keys: true);
    private static readonly ConfigChoiceProfile Current = ConfigChoiceProfile.ForHost(config1011Keys: true, config1013Keys: true);

    [Theory]
    [InlineData("guardrail.profile_selection", true)]
    [InlineData("guardrail.profiles.work.priority", false)]
    [InlineData("guardrail.profiles.work.machine_overlay", false)]
    [InlineData("guardrail.detection_strategy_tool_result", true)]
    [InlineData("guardrail.semantic_tool_result_threshold", false)]
    [InlineData("ai_discovery.runtime.enable_file_drop_detection", false)]
    [InlineData("ai_discovery.runtime.file_drop_roots", false)]
    public void The_1_0_13_keys_resolve_only_when_Config1013Keys_is_on(string path, bool isChoice)
    {
        var info = ConfigFieldCatalog.Resolve(path, Current);

        Assert.NotNull(info);
        Assert.NotEmpty(info.Hint);
        Assert.Equal(isChoice, info.IsChoice);
        Assert.Null(ConfigFieldCatalog.Resolve(path, Older));
        Assert.Null(ConfigFieldCatalog.Resolve(path));
    }

    [Fact]
    public void Profile_selection_offers_strictest_and_priority()
    {
        var info = ConfigFieldCatalog.Resolve("guardrail.profile_selection", Current);

        Assert.NotNull(info);
        Assert.Equal(["strictest", "priority"], info.Options);
    }

    [Fact]
    public void Runtime_notes_explain_priority_selection_only_when_enabled_and_supported()
    {
        const string priorityYaml = """
            guardrail:
              profile_selection: priority
              profile_assignments:
                - profile: work
                  match: { user: alice }
            """;
        const string strictestYaml = """
            guardrail:
              profile_selection: strictest
              profile_assignments:
                - profile: work
                  match: { user: alice }
            """;

        var priorityNotes = ConfigRuntimeNotes.For(priorityYaml, runtimeHas104Keys: true, runtimeHasPriorityProfileSelection: true);
        Assert.Single(priorityNotes);
        Assert.Contains("lowest guardrail.profiles.<name>.priority", priorityNotes[0], StringComparison.Ordinal);

        var olderRuntimeNotes = ConfigRuntimeNotes.For(priorityYaml, runtimeHas104Keys: true, runtimeHasPriorityProfileSelection: false);
        Assert.Single(olderRuntimeNotes);
        Assert.Contains("strictest combination", olderRuntimeNotes[0], StringComparison.Ordinal);

        var strictestNotes = ConfigRuntimeNotes.For(strictestYaml, runtimeHas104Keys: true, runtimeHasPriorityProfileSelection: true);
        Assert.Single(strictestNotes);
        Assert.Contains("strictest combination", strictestNotes[0], StringComparison.Ordinal);
    }
}
