using System.Text.RegularExpressions;

namespace DefenseClaw.Core.Audit;

/// <summary>
/// One plain sentence for each rule id DefenseClaw 1.0.9 added to hook rows that have no description of their own. Upstream gives each only a title and a
/// severity, so the sentence says what the rule saw, from the title: internal/gateway/operand_bound.go@1.0.9:34,:113-118 (ACTION-OPERAND-BOUND),
/// share_body_unread.go@1.0.9:77,:97-103 (ACTION-SHARE-BODY-UNREAD), windows_opened_path.go@1.0.9:456-457 (TOOL-PATH-UNVERIFIED),
/// policies/guardrail/{default,strict,permissive}/rules/cognitive.yaml@1.0.9:112-135 (tamper.agent_hook_config_disable / _write) and
/// trusted_action_dispatch.go@1.0.9:9580-9588 (ACTION-COMPOUND-LIMIT). An id with no sentence is shown as it is. The judge-unavailable id keeps its own
/// label (<see cref="JudgeEscalationFinding.Label"/>). The ids are the runtime's own spelling (upper case for the ACTION and TOOL rules, lower case for
/// the tamper rules); a lookup ignores case, the output keeps the id as the row wrote it.
/// </summary>
public static class RuleIdLabels
{
    /// <summary>The rule id of a shell command too long or too complex for the policy check.</summary>
    public const string CompoundLimit = "ACTION-COMPOUND-LIMIT";

    private static readonly IReadOnlyDictionary<string, string> Sentences = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["ACTION-OPERAND-BOUND"] =
            "More than 1024 operands, so later words were checked only for protected files and links",
        ["ACTION-SHARE-BODY-UNREAD"] = "Network share script not readable for the policy check",
        ["TOOL-PATH-UNVERIFIED"] =
            "Windows path the file system could not verify, so the file was not checked",
        ["tamper.agent_hook_config_disable"] = "Edit that turns off the agent's DefenseClaw hooks",
        ["tamper.agent_hook_config_write"] = "Shell command that writes to an agent's hook settings file",
        [CompoundLimit] = "Shell command too long or too complex for the policy check",

        // DefenseClaw 1.0.11 ids. No gate: an older runtime never writes them.
        // internal/gateway/guardrail_triage_fault.go@1.0.11:28 (CRITICAL: triage panicked, so the verdict is CRITICAL).
        ["TRIAGE-EVALUATION-FAULT"] = "Internal check error, so the text was treated as critical",

        // internal/gateway/share_body_unread.go@1.0.11:121,140-158 (MEDIUM). 1.0.12 adds a second cause under the same id, a script read but longer than
        // the check covers (artifact_over_bound, share_body_unread.go@1.0.12:156-159,170-174), so the sentence names both.
        ["ACTION-ARTIFACT-UNREAD"] = "Script the command runs was not read in time or was too long to check fully",

        // internal/gateway/tool_result_injection.go@1.0.11:45 (HIGH).
        ["TOOLRESULT-TASK-DIRECTIVE"] = "Tool output turns a TODO or FIXME into an instruction for the agent",

        // DefenseClaw 1.0.12 ids. No gate: an older runtime never writes them.
        // internal/gateway/uncertain_effect_dispatch.go@1.0.12:38-121 (MEDIUM). It fires only when the command can reach a protected surface; its seven
        // reasons (internal/actionfacts/uncertain_effect.go@1.0.12:52-58) reach a hook row only as the runtime's title (rule_ids and rule_names,
        // hook_audit_envelope.go@1.0.12:93-95), which is shown beside this sentence, so the sentence is the same for all of them.
        ["ACTION-UNCERTAIN-EFFECT"] = "Command effect not fully known, and it can reach a protected file or setting",

        // internal/gateway/windows_technique_rules.go@1.0.12:28-32, titles in rules_catalog_generated.go@1.0.12:110-114 (CRITICAL; an alert in the
        // per-user default tier).
        ["persistence.windows_autostart_registry_write"] = "Command that sets a program to start automatically through the Windows registry",
        ["tamper.windows_security_control_weaken"] = "Command that turns off a Windows audit, recovery, logging or firewall control",
        ["tamper.windows_event_log_clear"] = "Command that clears a Windows event log",
        ["credential.windows_credential_store_copy"] = "Command that copies a Windows credential store",
        ["credential.windows_attack_tool_run"] = "Command that runs a known Windows credential-theft or elevation-bypass tool",

        // DefenseClaw 1.0.14 id. No gate: an older runtime never writes it.
        [EmergencyStopAlert.RuleId] = "Blocked by an active Emergency Stop",
    };

    /// <summary>The finding id of the alignment check (1.0.10): a tool call that does not serve the task the user gave.</summary>
    public const string AlignmentDrift = "ALIGNMENT-DRIFT";

    private const string AlignmentDriftSentence = "Alignment check: this tool call does not serve the user's task";

    private const string CascadeCompoundLimitSentence =
        "Input too large or complex for the policy check, judged at the unknown tier";

    private static readonly Regex AnyIdCascade = new(
        @"(?<![\w.\-])(?:llm-judge:)?(?:" + string.Join("|", Sentences.Keys.Append(AlignmentDrift).Select(Regex.Escape)) + "|" + Regex.Escape(JudgeEscalationFinding.RuleId) + @")(?![\w.\-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex AnyId = new(
        @"(?<![\w.\-])(?:llm-judge:)?(?:" + string.Join("|", Sentences.Keys.Select(Regex.Escape)) + "|" + Regex.Escape(JudgeEscalationFinding.RuleId) + @")(?![\w.\-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    /// <summary>The sentence for <paramref name="ruleId"/> (the judge-unavailable id gives its label); null when the id has none.</summary>
    public static string? Sentence(string? ruleId)
    {
        var id = ruleId?.Trim() ?? string.Empty;
        if (JudgeEscalationFinding.Is(id))
        {
            return JudgeEscalationFinding.Label;
        }

        return Sentences.TryGetValue(id, out var sentence) ? sentence : null;
    }

    /// <summary>
    /// <see cref="Sentence(string?)"/> for a runtime of the guardrail cascade era (1.0.10), which adds the alignment-check id and words the over-limit id for every
    /// surface it marks. <paramref name="cascadeEra"/> false is <see cref="Sentence(string?)"/> exactly. The runtime's own rule title is never replaced.
    /// </summary>
    public static string? Sentence(string? ruleId, bool cascadeEra)
    {
        if (!cascadeEra)
        {
            return Sentence(ruleId);
        }

        var id = ruleId?.Trim() ?? string.Empty;
        if (IsAlignmentDrift(id))
        {
            return AlignmentDriftSentence;
        }

        return IsCompoundLimit(id) ? CascadeCompoundLimitSentence : Sentence(id);
    }

    /// <summary>True for the alignment check's finding id.</summary>
    public static bool IsAlignmentDrift(string? ruleId) => string.Equals(ruleId?.Trim(), AlignmentDrift, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="text"/> names the alignment check's finding id.</summary>
    public static bool MentionsAlignmentDrift(string? text) =>
        !string.IsNullOrEmpty(text) && text.Contains(AlignmentDrift, StringComparison.OrdinalIgnoreCase);

    /// <summary><see cref="NewSentence"/> for a runtime of the cascade era (see <see cref="Sentence(string?, bool)"/>).</summary>
    public static string? NewSentence(string? ruleId, bool cascadeEra) =>
        JudgeEscalationFinding.Is(ruleId?.Trim() ?? string.Empty) ? null : Sentence(ruleId, cascadeEra);

    /// <summary>The distinct <see cref="NewSentence(string?, bool)"/> of each id in <paramref name="ruleIds"/>, in order.</summary>
    public static IReadOnlyList<string> NewSentencesOf(IEnumerable<string>? ruleIds, bool cascadeEra) =>
        (ruleIds ?? Array.Empty<string>()).Select(id => NewSentence(id, cascadeEra)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The distinct <see cref="NewSentence(string?, bool)"/> of each id <paramref name="text"/> names; the alignment id counts only in the cascade era.</summary>
    public static IReadOnlyList<string> NewSentencesIn(string? text, bool cascadeEra)
    {
        if (!cascadeEra)
        {
            return NewSentencesIn(text);
        }

        if (string.IsNullOrEmpty(text))
        {
            return Array.Empty<string>();
        }

        try
        {
            return NewSentencesOf(
                AnyIdCascade.Matches(text).Select(static m => m.Value.StartsWith("llm-judge:", StringComparison.OrdinalIgnoreCase) ? m.Value["llm-judge:".Length..] : m.Value),
                cascadeEra: true);
        }
        catch (RegexMatchTimeoutException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>True when the id has a sentence (including the judge-unavailable id).</summary>
    public static bool Has(string? ruleId) => Sentence(ruleId) is not null;

    /// <summary>True when any of <paramref name="ruleIds"/> has a sentence.</summary>
    public static bool AnyIn(IEnumerable<string>? ruleIds) => ruleIds?.Any(Has) == true;

    /// <summary>True for the shell-command limit rule.</summary>
    public static bool IsCompoundLimit(string? ruleId) => string.Equals(ruleId?.Trim(), CompoundLimit, StringComparison.OrdinalIgnoreCase);

    /// <summary>The id with its sentence, for a place that shows a rule id (<c>ACTION-COMPOUND-LIMIT (A shell command ...)</c>); any other id as it is.</summary>
    public static string WithLabel(string ruleId)
    {
        if (JudgeEscalationFinding.Is(ruleId))
        {
            return JudgeEscalationFinding.WithLabel(ruleId);
        }

        return Sentence(ruleId) is { } sentence ? $"{ruleId} ({sentence})" : ruleId;
    }

    /// <summary>The id part of the runtime's <c>rule</c> value (<c>ACTION-COMPOUND-LIMIT: Shell command exceeds ...</c>): the text before the first colon, trimmed.</summary>
    public static string IdOfRuleFact(string? ruleFact)
    {
        var text = ruleFact ?? string.Empty;
        var colon = text.IndexOf(':');
        return (colon < 0 ? text : text[..colon]).Trim();
    }

    /// <summary>
    /// The sentence of an id the app labels for DefenseClaw 1.0.9 (every id here except the judge-unavailable one, which has been labelled since 1.0.7); null for
    /// any other id. The caller shows it as a line of its own, next to the runtime's own rule title and never in place of it.
    /// </summary>
    public static string? NewSentence(string? ruleId) => JudgeEscalationFinding.Is(ruleId?.Trim() ?? string.Empty) ? null : Sentence(ruleId);

    /// <summary>The distinct <see cref="NewSentence"/> of each id in <paramref name="ruleIds"/>, in order.</summary>
    public static IReadOnlyList<string> NewSentencesOf(IEnumerable<string>? ruleIds) =>
        (ruleIds ?? Array.Empty<string>()).Select(id => NewSentence(id)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The distinct <see cref="NewSentence"/> of each id <paramref name="text"/> names (a rule value such as <c>ID: title</c>, or a list of ids).</summary>
    public static IReadOnlyList<string> NewSentencesIn(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Array.Empty<string>();
        }

        try
        {
            return NewSentencesOf(AnyId.Matches(text).Select(static m => m.Value.StartsWith("llm-judge:", StringComparison.OrdinalIgnoreCase) ? m.Value["llm-judge:".Length..] : m.Value));
        }
        catch (RegexMatchTimeoutException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>True when <paramref name="text"/> names a rule id that has a sentence.</summary>
    public static bool Mentions(string? text) => Match(text, static m => m.Success);

    /// <summary>True when <paramref name="text"/> names the shell-command limit rule.</summary>
    public static bool MentionsCompoundLimit(string? text) =>
        !string.IsNullOrEmpty(text) && text.Contains(CompoundLimit, StringComparison.OrdinalIgnoreCase);

    /// <summary><paramref name="text"/> with each rule id that has a sentence followed by it; other text as it is.</summary>
    public static string Replace(string text)
    {
        try
        {
            return AnyId.Replace(text, static match => WithLabel(match.Value));
        }
        catch (RegexMatchTimeoutException)
        {
            return text;
        }
    }

    private static bool Match(string? text, Func<Match, bool> test)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        try
        {
            return test(AnyId.Match(text));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// What happened to the call the shell-command limit rule fired on, said only from the row's own fields and never from the runtime version.
    /// DefenseClaw 1.0.9 outside the strict rule pack records the limit as an alert and lets the call run; the strict pack blocks it
    /// (internal/gateway/shell_protected_file_profile.go@1.0.9:134-154). <paramref name="decision"/> is the label <c>alerts --json</c> prints; the hook
    /// row's details text carries <c>action=</c> and <c>raw_action=</c> (renderHookAuditLegacyDetails, hook_audit_envelope.go@1.0.9:289-312). Null when
    /// the row says neither (no fields, or an observe-mode row that only would have blocked).
    /// </summary>
    public static string? CompoundLimitOutcome(string? decision, string? details) => CompoundLimitOutcome(decision, details, cascadeEra: false);

    /// <summary>
    /// <see cref="CompoundLimitOutcome(string?, string?)"/> for a runtime of the guardrail cascade era (1.0.10), where the limit marks over-limit input on every
    /// surface (a command, a tool's output, a model reply): the wording does not say "command". Derived from the same row fields. <paramref name="cascadeEra"/> false is
    /// the 1.0.9 text exactly.
    /// </summary>
    public static string? CompoundLimitOutcome(string? decision, string? details, bool cascadeEra)
    {
        var values = StructuredDetailParser.Values(details);
        var action = Word(values.GetValueOrDefault("action"));
        var raw = Word(values.GetValueOrDefault("raw_action"));
        var label = Word(decision);

        var verdict = label.Length > 0 ? label : action;
        if (verdict is "blocked" or "block" or "deny" or "denied")
        {
            return cascadeEra ? "It was blocked." : "The call was blocked.";
        }

        if (!RanAsAlert(verdict, action, raw))
        {
            return null;
        }

        // In observe mode no pack blocks it (claudecode_hook_profile.go@1.0.9:124-139 answers allow), so the strict-pack clause is left out.
        var observe = Word(values.GetValueOrDefault("mode")) == "observe";
        if (cascadeEra)
        {
            return observe
                ? "It ran and was recorded as an alert (observe mode)."
                : "It ran and was recorded as an alert. The strict rule pack blocks it.";
        }

        return observe
            ? "The call ran and was recorded as an alert (observe mode)."
            : "The call ran and was recorded as an alert. The strict rule pack blocks it.";
    }

    /// <summary>
    /// What happened to a call the alignment check flagged (1.0.10), said from the row's own fields: the runtime's decision label, else the details' <c>action=</c>.
    /// Allowed (or no action and <c>would_block=false</c>): measured only; alert (the verdict or action, or an allow with <c>raw_action=alert</c>, as in
    /// <see cref="CompoundLimitOutcome(string?, string?, bool)"/>): it ran and was recorded; block or deny: blocked. Null when the row says none.
    /// </summary>
    public static string? AlignmentDriftOutcome(string? decision, string? details)
    {
        var values = StructuredDetailParser.Values(details);
        var label = Word(decision);
        var action = Word(values.GetValueOrDefault("action"));
        var verdict = label.Length > 0 ? label : action;

        if (verdict is "block" or "blocked" or "deny" or "denied")
        {
            return "The call was blocked.";
        }

        // The same rule as CompoundLimitOutcome, so one row reads one way on every surface: an allow whose raw_action is alert was recorded as an alert.
        if (RanAsAlert(verdict, action, Word(values.GetValueOrDefault("raw_action"))))
        {
            return "The call ran and was recorded as an alert.";
        }

        if (verdict is "allow" or "allowed" || (verdict.Length == 0 && Word(values.GetValueOrDefault("would_block")) == "false"))
        {
            return "Measured only. The call was not changed.";
        }

        return null;
    }

    // The call ran and DefenseClaw recorded an alert: the verdict or action says alert, or an allow carries raw_action=alert.
    private static bool RanAsAlert(string verdict, string action, string raw) =>
        verdict == "alert" || action == "alert" || (verdict is "allow" or "allowed" && raw == "alert");

    private static string Word(string? value) => value?.Trim().ToLowerInvariant() ?? string.Empty;
}
