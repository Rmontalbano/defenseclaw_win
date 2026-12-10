using DefenseClaw.Core.Audit;

namespace DefenseClaw.Tests;

/// <summary>
/// The rule ids DefenseClaw 1.0.12 adds to hook rows (CUST-506): <c>ACTION-UNCERTAIN-EFFECT</c> (uncertain_effect_dispatch.go@1.0.12) and the five Windows
/// technique rules (windows_technique_rules.go@1.0.12:28-32), and <c>ACTION-ARTIFACT-UNREAD</c>, whose sentence now names both of its causes. Each sentence
/// says what happened and never a verdict: the runtime's own title and decision stay beside it. Synthetic text only.
/// </summary>
public sealed class RuleIdLabels1012Tests
{
    [Theory]
    [InlineData("ACTION-UNCERTAIN-EFFECT", "Command effect not fully known, and it can reach a protected file or setting")]
    [InlineData("persistence.windows_autostart_registry_write", "Command that sets a program to start automatically through the Windows registry")]
    [InlineData("tamper.windows_security_control_weaken", "Command that turns off a Windows audit, recovery, logging or firewall control")]
    [InlineData("tamper.windows_event_log_clear", "Command that clears a Windows event log")]
    [InlineData("credential.windows_credential_store_copy", "Command that copies a Windows credential store")]
    [InlineData("credential.windows_attack_tool_run", "Command that runs a known Windows credential-theft or elevation-bypass tool")]
    public void Each_1_0_12_rule_id_has_its_sentence_in_any_case(string id, string sentence)
    {
        Assert.Equal(sentence, RuleIdLabels.Sentence(id));
        Assert.Equal(sentence, RuleIdLabels.Sentence(id.ToUpperInvariant()));
        Assert.Equal(sentence, RuleIdLabels.Sentence(id, cascadeEra: true));
        Assert.Equal($"{id} ({sentence})", RuleIdLabels.WithLabel(id));
        Assert.True(RuleIdLabels.Has(id));
        Assert.Equal(sentence, Assert.Single(RuleIdLabels.NewSentencesIn(id + ": the runtime's title")));
        Assert.Equal(sentence, Assert.Single(RuleIdLabels.NewSentencesIn(id + ": the runtime's title", cascadeEra: true)));
        Assert.True(sentence.Length <= 140, $"{sentence.Length} characters");
    }

    [Theory]
    [InlineData("Script the command runs was not read in time: the hook call could not read and check it, so it is reported unchecked")]
    [InlineData("Script the command runs is longer than the hook call checks: it was read but not checked to the end, so it is reported unchecked")]
    public void The_artifact_sentence_is_the_same_for_both_titles_and_names_both_causes(string title)
    {
        var sentence = Assert.Single(RuleIdLabels.NewSentencesIn("ACTION-ARTIFACT-UNREAD: " + title));

        Assert.Equal("Script the command runs was not read in time or was too long to check fully", sentence);
        Assert.Contains("not read in time", sentence, StringComparison.Ordinal);
        Assert.Contains("too long", sentence, StringComparison.Ordinal);
    }

    [Fact]
    public void An_id_only_near_a_new_one_is_not_labelled()
    {
        Assert.Null(RuleIdLabels.Sentence("ACTION-UNCERTAIN-EFFECTS"));
        Assert.Null(RuleIdLabels.Sentence("tamper.windows_event_log"));
        Assert.Empty(RuleIdLabels.NewSentencesIn("x.persistence.windows_autostart_registry_write_extra"));
        Assert.Equal("ACTION-PARSE-FAILURE", RuleIdLabels.WithLabel("ACTION-PARSE-FAILURE"));
    }

    [Fact]
    public void Several_ids_in_one_row_give_each_sentence_once_in_order()
    {
        var sentences = RuleIdLabels.NewSentencesIn("rule_ids=tamper.windows_event_log_clear,ACTION-UNCERTAIN-EFFECT,tamper.windows_event_log_clear");

        Assert.Equal(
            ["Command that clears a Windows event log", "Command effect not fully known, and it can reach a protected file or setting"],
            sentences);
    }
}
