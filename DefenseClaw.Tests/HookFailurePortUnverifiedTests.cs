using DefenseClaw.Core.Audit;

namespace DefenseClaw.Tests;

/// <summary>
/// Hook refusals whose reason says the hook could not verify the listener on the gateway port (refused in every fail mode, upstream hookexec.go:1330-1333@1.0.11),
/// and the three rule ids 1.0.11 added. Synthetic values.
/// </summary>
public sealed class HookFailurePortUnverifiedTests
{
    private const string Tail = "; see logs/hook-failures.jsonl";
    private const string Call = "hook blocked the call itself (fail-closed, PreToolUse): the agent got this block, not a gateway decision recorded for the call: ";
    private const string Result = "the tool had already run; the hook blocked its result (fail-closed, PostToolUse), not the call: ";
    private const string Event = "hook blocked its UserPromptSubmit event itself (fail-closed), not a tool call: ";

    private const string Unproven =
        "the listener on this account's gateway port did not answer, and DefenseClaw could not prove it is this account's own gateway (127.0.0.1:18970), so DefenseClaw sent it nothing.";

    private const string Foreign = "another account's process (PID 4242) holds this account's gateway port 127.0.0.1:18970, so DefenseClaw sent it nothing.";
    private const string Root = "Your DefenseClaw gateway is running as root. Restart it as this account.";

    private const string CheckLine = "Check: defenseclaw-gateway status";

    public static TheoryData<string> Reasons => new() { Unproven, Foreign, Root };

    [Theory]
    [MemberData(nameof(Reasons))]
    public void Each_prefix_gives_the_port_not_verified_texts_for_a_call(string reason)
    {
        var row = HookFailureRow.Parse("guardrail-block", Call + "\"" + reason + "\"" + Tail)!;
        Assert.Equal(HookFailureKind.CallRefused, row.Kind);
        Assert.True(row.PortUnverified);
        Assert.Equal("Hook blocked the call: gateway port not verified", row.Headline);
        Assert.Equal(
            "The hook could not verify the listener on the gateway port, so it blocked it in any fail mode. " + CheckLine + " Logged in logs\\hook-failures.jsonl.",
            row.Explanation);
    }

    [Theory]
    [MemberData(nameof(Reasons))]
    public void Each_prefix_gives_the_port_not_verified_texts_for_a_result(string reason)
    {
        var row = HookFailureRow.Parse("guardrail-block", Result + "\"" + reason + "\"" + Tail)!;
        Assert.Equal(HookFailureKind.ResultRefused, row.Kind);
        Assert.True(row.PortUnverified);
        Assert.Equal("Hook blocked the tool result: gateway port not verified", row.Headline);
        Assert.Equal(
            "The tool had already run. The hook could not verify the listener on the gateway port, so it blocked the result in any fail mode. " + CheckLine +
            " Logged in logs\\hook-failures.jsonl.",
            row.Explanation);
    }

    [Theory]
    [MemberData(nameof(Reasons))]
    public void Each_prefix_gives_the_port_not_verified_texts_for_an_event(string reason)
    {
        var row = HookFailureRow.Parse("guardrail-block", Event + "\"" + reason + "\"" + Tail)!;
        Assert.Equal(HookFailureKind.EventRefused, row.Kind);
        Assert.True(row.PortUnverified);
        Assert.Equal("Hook blocked its UserPromptSubmit event: gateway port not verified", row.Headline);
        Assert.StartsWith("The hook could not verify the listener on the gateway port, so it blocked it in any fail mode. " + CheckLine, row.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void A_dropped_tail_keeps_its_sentence_after_the_new_text()
    {
        var row = HookFailureRow.Parse("guardrail-block", Call + "\"" + Unproven + "\"; see logs/hook-failures.dropped")!;
        Assert.True(row.PortUnverified);
        Assert.EndsWith(" The usual record could not be written, so the call is logged in logs\\hook-failures.dropped.", row.Explanation, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("gateway unreachable")]
    [InlineData("The listener on this account's gateway port did not answer")]
    [InlineData("a note: another account's process")]
    [InlineData("")]
    public void A_reason_without_such_a_prefix_reads_exactly_as_before(string reason)
    {
        var row = HookFailureRow.Parse("guardrail-block", Call + "\"" + reason + "\"" + Tail)!;
        Assert.False(row.PortUnverified);
        Assert.Equal("Hook blocked the call: the gateway did not answer", row.Headline);
        Assert.Equal(
            "The gateway did not answer and this connector's hook_fail_mode is closed, so the hook blocked it. No gateway policy decided it. Logged in logs\\hook-failures.jsonl.",
            row.Explanation);

        var result = HookFailureRow.Parse("guardrail-block", Result + "\"" + reason + "\"" + Tail)!;
        Assert.Equal("Hook blocked the tool result: the gateway did not answer", result.Headline);
        Assert.Equal(
            "The tool had already run. The gateway did not answer and this connector's hook_fail_mode is closed, so the hook blocked the result. " +
            "No gateway policy decided it. Logged in logs\\hook-failures.jsonl.",
            result.Explanation);
    }

    [Fact]
    public void A_call_that_ran_unchecked_is_never_port_not_verified()
    {
        var row = HookFailureRow.Parse("guardrail-warn", "unchecked hook call during gateway outage: \"" + Unproven + "\"" + Tail)!;
        Assert.Equal(HookFailureKind.RanUnchecked, row.Kind);
        Assert.False(row.PortUnverified);
        Assert.Equal("Ran unchecked during a gateway outage", row.Headline);
        Assert.StartsWith("The gateway did not answer and this connector's hook_fail_mode is open", row.Explanation, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ rule labels, 1.0.11

    [Theory]
    [InlineData("TRIAGE-EVALUATION-FAULT", "Internal check error, so the text was treated as critical")]
    [InlineData("ACTION-ARTIFACT-UNREAD", "Script the command runs not read in time for the policy check")]
    [InlineData("TOOLRESULT-TASK-DIRECTIVE", "Tool output turns a TODO or FIXME into an instruction for the agent")]
    public void Each_1_0_11_rule_id_has_its_sentence_in_any_case(string id, string sentence)
    {
        Assert.Equal(sentence, RuleIdLabels.Sentence(id));
        Assert.Equal(sentence, RuleIdLabels.Sentence(id.ToLowerInvariant()));
        Assert.Equal(sentence, RuleIdLabels.Sentence(id, cascadeEra: true));
        Assert.Equal($"{id} ({sentence})", RuleIdLabels.WithLabel(id));
        Assert.True(RuleIdLabels.Has(id));
        Assert.Equal(sentence, Assert.Single(RuleIdLabels.NewSentencesIn(id + ": the finding text")));
    }

    [Fact]
    public void An_existing_id_is_labelled_as_before()
    {
        Assert.Equal("Network share script not readable for the policy check", RuleIdLabels.Sentence("ACTION-SHARE-BODY-UNREAD"));
        Assert.Equal("Shell command too long or too complex for the policy check", RuleIdLabels.Sentence("ACTION-COMPOUND-LIMIT"));
        Assert.Null(RuleIdLabels.Sentence("TOOLRESULT-AGENT-DIRECTIVE"));
        Assert.Null(RuleIdLabels.Sentence(RuleIdLabels.AlignmentDrift));
    }
}
