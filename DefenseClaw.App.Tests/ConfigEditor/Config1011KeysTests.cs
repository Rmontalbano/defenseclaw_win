using DefenseClaw.App.ViewModels.ConfigEditor;
using DefenseClaw.Core.Config;

namespace DefenseClaw.App.Tests.ConfigEditor;

/// <summary>
/// The three config keys 1.0.11 added to the editor's reach: <c>ai_discovery.include_skill_content_hashes</c>, <c>ai_discovery.include_skill_manifests</c> and
/// <c>guardrail.include_hook_event_content</c>. Each is in the catalogue only for a runtime that has them; a 1.0.10 profile is the catalogue as it was.
/// </summary>
public sealed class Config1011KeysTests
{
    private static readonly ConfigChoiceProfile Older = ConfigChoiceProfile.ForHost();
    private static readonly ConfigChoiceProfile Current = ConfigChoiceProfile.ForHost(config1011Keys: true);

    [Theory]
    [InlineData("ai_discovery.include_skill_content_hashes", "Read skill files to fingerprint them. Default on.")]
    [InlineData("ai_discovery.include_skill_manifests", "Send each skill's SKILL.md text with the skill inventory. Default off.")]
    [InlineData("guardrail.include_hook_event_content", "Claude Code only. Writes hook event text sent to AI Defense into the audit trail. Default off.")]
    public void The_key_has_its_hint_for_a_runtime_that_has_it_and_is_unknown_to_one_that_does_not(string path, string hint)
    {
        var info = ConfigFieldCatalog.Resolve(path, Current);

        Assert.NotNull(info);
        Assert.Equal(hint, info.Hint);
        Assert.False(info.IsChoice);
        Assert.Null(info.ReadOnlyReason);
        Assert.Null(ConfigFieldCatalog.Resolve(path, Older));
        Assert.Null(ConfigFieldCatalog.Resolve(path));
        Assert.Single(ConfigFieldCatalog.ExactPaths, p => p == path);
    }

    [Fact]
    public void The_flag_alone_changes_only_these_keys()
    {
        foreach (var path in ConfigFieldCatalog.ExactPaths)
        {
            if (path is "ai_discovery.include_skill_content_hashes" or "ai_discovery.include_skill_manifests" or "guardrail.include_hook_event_content")
            {
                continue;
            }

            var a = ConfigFieldCatalog.Resolve(path, Older);
            var b = ConfigFieldCatalog.Resolve(path, Current);
            Assert.Equal(a?.Hint, b?.Hint);
            Assert.Equal(a?.Options, b?.Options);
            Assert.Equal(a?.ReadOnlyReason, b?.ReadOnlyReason);
        }
    }

    private const string Yaml = "ai_discovery:\n  include_shell_history: true\n  include_skill_manifests: false\nguardrail:\n  include_hook_event_content: false\n";

    private static IEnumerable<FormField> Flatten(IEnumerable<FormGroup> groups) =>
        groups.SelectMany(g => g.Fields.Concat(Flatten(g.SubGroups)));

    [Fact]
    public void The_form_shows_a_bool_with_the_hint_for_a_1_0_11_profile_and_keeps_the_key_hintless_for_1_0_10()
    {
        var current = ConfigFormBuilder.Build(Yaml, ConfigStore.Parse(Yaml), _ => { }, _ => { }, Current);
        var older = ConfigFormBuilder.Build(Yaml, ConfigStore.Parse(Yaml), _ => { }, _ => { }, Older);

        var manifests = Flatten(current.Sections).Single(f => f.Path == "ai_discovery.include_skill_manifests");
        var hook = Flatten(current.Sections).Single(f => f.Path == "guardrail.include_hook_event_content");
        Assert.Equal(FormFieldKind.Bool, manifests.Kind);
        Assert.Equal(FormFieldKind.Bool, hook.Kind);
        Assert.Equal("Send each skill's SKILL.md text with the skill inventory. Default off.", manifests.Hint);
        Assert.Equal("Claude Code only. Writes hook event text sent to AI Defense into the audit trail. Default off.", hook.Hint);

        var olderManifests = Flatten(older.Sections).Single(f => f.Path == "ai_discovery.include_skill_manifests");
        Assert.True(string.IsNullOrEmpty(olderManifests.Hint));
        Assert.Equal(FormFieldKind.Bool, olderManifests.Kind);
        Assert.Equal(Flatten(older.Sections).Select(f => f.Path), Flatten(current.Sections).Select(f => f.Path));
        Assert.Equal(older.Warnings, current.Warnings);
    }

    [Fact]
    public void A_key_absent_from_config_yaml_does_not_appear_as_a_field()
    {
        const string yaml = "ai_discovery:\n  include_shell_history: true\n";
        var built = ConfigFormBuilder.Build(yaml, ConfigStore.Parse(yaml), _ => { }, _ => { }, Current);

        Assert.DoesNotContain(Flatten(built.Sections), f => f.Path.EndsWith("include_skill_manifests", StringComparison.Ordinal));
    }
}
