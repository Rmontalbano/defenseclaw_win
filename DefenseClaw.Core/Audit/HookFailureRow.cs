using System.Globalization;
using System.Text;

namespace DefenseClaw.Core.Audit;

/// <summary>What a hook did on its own while the gateway did not answer, as an audit row written from <c>logs\hook-failures.jsonl</c> says it.</summary>
public enum HookFailureKind
{
    /// <summary>A pre-execution event: the hook refused the tool call itself, and the agent got that refusal (fail mode closed, or an unverified gateway port).</summary>
    CallRefused,

    /// <summary>A post-execution event: the tool had already run, and the hook refused its result (fail mode closed, or an unverified gateway port).</summary>
    ResultRefused,

    /// <summary>Another named event (a prompt, a session start): the hook refused that event, not a tool call (fail mode closed, or an unverified gateway port).</summary>
    EventRefused,

    /// <summary>A line that names no event (a shell hook before 1.0.7): the hook refused something, and the row does not claim it as the call's verdict.</summary>
    UnnamedEventRefused,

    /// <summary>The call ran without a gateway check (fail mode open).</summary>
    RanUnchecked,
}

/// <summary>One hook-failure row, read from its own text.</summary>
/// <param name="Kind">What the hook did.</param>
/// <param name="Event">The hook event the row names (<c>PreToolUse</c> ...); empty for <see cref="HookFailureKind.RanUnchecked"/> and an unnamed event.</param>
/// <param name="Reason">The hook's own reason, unquoted (at most 300 characters, as the gateway cut it); empty when the row holds none.</param>
/// <param name="Dropped">True when the row ends <c>; see logs/hook-failures.dropped</c> (the hook could not finish its usual <c>hook-failures.jsonl</c> record); false for the usual <c>.jsonl</c> tail.</param>
public sealed record HookFailureRefusal(HookFailureKind Kind, string Event, string Reason, bool Dropped = false)
{
    /// <summary>True when the hook refused something; false for a call that ran unchecked.</summary>
    public bool IsRefusal => Kind != HookFailureKind.RanUnchecked;

    /// <summary>
    /// True for a refusal whose reason says the hook could not verify the listener on the gateway port: upstream refuses that in every fail mode, so the
    /// gateway may be up and hook_fail_mode does not matter. Never true for a call that ran unchecked.
    /// </summary>
    public bool PortUnverified => IsRefusal && HookFailureRow.IsPortUnverifiedReason(Reason);

    /// <summary>The row's title in place of the action word: says it was the hook, not a policy.</summary>
    public string Headline => Kind switch
    {
        HookFailureKind.CallRefused => "Hook blocked the call" + Cause,
        HookFailureKind.ResultRefused => "Hook blocked the tool result" + Cause,
        HookFailureKind.EventRefused => $"Hook blocked its {Event} event" + Cause,
        HookFailureKind.UnnamedEventRefused => "Hook blocked a hook event" + Cause,
        _ => "Ran unchecked during a gateway outage",
    };

    private string Cause => PortUnverified ? ": gateway port not verified" : ": the gateway did not answer";

    /// <summary>Why, in plain words, for the detail pane.</summary>
    public string Explanation => Base + (Dropped
        ? " The usual record could not be written, so the call is logged in " + HookFailureRow.DroppedLog + "."
        : " Logged in " + HookFailureRow.FailuresLog + ".");

    private string Base => PortUnverified
        ? (Kind == HookFailureKind.ResultRefused
            ? "The tool had already run. The hook could not verify the listener on the gateway port, so it blocked the result in any fail mode. Check: defenseclaw-gateway status"
            : "The hook could not verify the listener on the gateway port, so it blocked it in any fail mode. Check: defenseclaw-gateway status")
        : BaseOutage;

    private string BaseOutage => Kind switch
    {
        HookFailureKind.RanUnchecked =>
            "The gateway did not answer and this connector's hook_fail_mode is open, so the call ran without a gateway check. No policy saw it.",
        HookFailureKind.ResultRefused =>
            "The tool had already run. The gateway did not answer and this connector's hook_fail_mode is closed, so the hook blocked the result. " +
            "No gateway policy decided it.",
        _ =>
            "The gateway did not answer and this connector's hook_fail_mode is closed, so the hook blocked it. No gateway policy decided it.",
    };
}

/// <summary>
/// The audit rows the gateway writes from <c>logs\hook-failures.jsonl</c> (<c>hookFailureRow</c>, internal/gateway/hook_failopen_report.go at tags 1.0.7
/// and 1.0.8): action <c>guardrail-block</c>, severity MEDIUM, target <c>connector:event</c> for a call the hook refused itself while the gateway did not
/// answer (fail mode closed, new in 1.0.7), and action <c>guardrail-warn</c>, severity HIGH, target the connector, for a call that ran unchecked (1.0.6
/// already wrote these). Both are filed under bucket <c>guardrail.evaluation</c> with event names <c>legacy.audit.guardrail.block</c> /
/// <c>legacy.audit.guardrail.warn</c> (zz_generated_telemetry_producers.go), so neither the alert queue nor the runtime's <c>alerts --json</c> list holds
/// them; the Logs and Audit panels do. Every details text ends <c>; see logs/hook-failures.jsonl</c>, which is what tells such a row from a policy's.
/// </summary>
public static class HookFailureRow
{
    /// <summary>The file the rows come from, as the details text names it.</summary>
    public const string FailuresFileName = "hook-failures.jsonl";

    /// <summary>Where that file is, as the app shows it.</summary>
    public const string FailuresLog = @"logs\" + FailuresFileName;

    /// <summary>The file the gateway writes instead (1.0.9 and later) when the hook could not finish its usual record.</summary>
    public const string DroppedFileName = "hook-failures.dropped";

    /// <summary>Where that file is, as the app shows it.</summary>
    public const string DroppedLog = @"logs\" + DroppedFileName;

    /// <summary>The words the Source field shows for these rows.</summary>
    public const string SourceLabel = "Hook (gateway unreachable)";

    /// <summary>The end of every such details text.</summary>
    internal const string Tail = "; see logs/" + FailuresFileName;

    /// <summary>The end of such a details text when the hook could not finish its usual record (1.0.9 and later).</summary>
    internal const string DroppedTail = "; see logs/" + DroppedFileName;

    /// <summary>The text a SQL <c>LIKE</c> matches a refusal's details on (with <see cref="Tail"/>): every refusal says <c>fail-closed</c>, a policy block never does.</summary>
    internal const string RefusalMark = "(fail-closed";

    private const string BlockAction = "guardrail-block";
    private const string WarnAction = "guardrail-warn";
    private const string UncheckedPrefix = "unchecked hook call during gateway outage: ";
    private const string CallPrefix = "hook blocked the call itself (fail-closed, ";
    private const string ResultPrefix = "the tool had already run; the hook blocked its result (fail-closed, ";
    private const string EventPrefix = "hook blocked its ";
    private const string EventSuffix = " event itself (fail-closed), not a tool call: ";
    private const string UnnamedPrefix = "hook blocked a hook event itself (fail-closed;";
    private const int ReasonLimit = 300;

    // The three reasons upstream logs, with fail_mode "closed" in every configured mode, when a per-user hook cannot verify the listener on the gateway
    // port (hookexec.go:1330-1333, foreign_listener.go:23,30,121 and daemon/per_user_listener.go:37 at 1.0.11; unchanged since 1.0.10).
    private static readonly string[] PortUnverifiedPrefixes =
    {
        "the listener on this account's gateway port did not answer, and DefenseClaw could not prove it is this account's own gateway",
        "another account's process",
        "Your DefenseClaw gateway is running as root.",
    };

    /// <summary>True when <paramref name="reason"/> (unquoted) starts with one of the three port-not-verified reasons.</summary>
    internal static bool IsPortUnverifiedReason(string? reason)
    {
        if (string.IsNullOrEmpty(reason))
        {
            return false;
        }

        foreach (var prefix in PortUnverifiedPrefixes)
        {
            if (reason.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The SQL condition, over <c>action</c> and <c>details</c> of <c>audit_events</c>, that is true for a refusal row: what a count of policy blocks leaves
    /// out. Constant text; no row an older runtime writes matches it.
    /// </summary>
    public const string RefusalSql =
        "(action = '" + BlockAction + "' AND COALESCE(details, '') LIKE '%" + RefusalMark + "%' AND (COALESCE(details, '') LIKE '%" + Tail + "' OR COALESCE(details, '') LIKE '%" + DroppedTail + "'))";

    /// <summary>Reads a row. Null for any row that is not one of these; never throws.</summary>
    /// <param name="action">The row's action.</param>
    /// <param name="details">The row's details text.</param>
    public static HookFailureRefusal? Parse(string? action, string? details)
    {
        var verb = action?.Trim() ?? string.Empty;
        var isBlock = string.Equals(verb, BlockAction, StringComparison.OrdinalIgnoreCase);
        var isWarn = string.Equals(verb, WarnAction, StringComparison.OrdinalIgnoreCase);
        if ((!isBlock && !isWarn) || string.IsNullOrEmpty(details))
        {
            return null;
        }

        var text = details.Trim();
        var dropped = text.EndsWith(DroppedTail, StringComparison.Ordinal);
        if (!dropped && !text.EndsWith(Tail, StringComparison.Ordinal))
        {
            return null;
        }

        var tailLength = dropped ? DroppedTail.Length : Tail.Length;

        if (isWarn)
        {
            return text.StartsWith(UncheckedPrefix, StringComparison.Ordinal)
                ? new HookFailureRefusal(HookFailureKind.RanUnchecked, string.Empty, ReasonOf(text, tailLength), dropped)
                : null;
        }

        if (text.StartsWith(CallPrefix, StringComparison.Ordinal))
        {
            return new HookFailureRefusal(HookFailureKind.CallRefused, EventUntil(text, CallPrefix.Length, ')'), ReasonOf(text, tailLength), dropped);
        }

        if (text.StartsWith(ResultPrefix, StringComparison.Ordinal))
        {
            return new HookFailureRefusal(HookFailureKind.ResultRefused, EventUntil(text, ResultPrefix.Length, ')'), ReasonOf(text, tailLength), dropped);
        }

        if (text.StartsWith(UnnamedPrefix, StringComparison.Ordinal))
        {
            return new HookFailureRefusal(HookFailureKind.UnnamedEventRefused, string.Empty, ReasonOf(text, tailLength), dropped);
        }

        if (text.StartsWith(EventPrefix, StringComparison.Ordinal))
        {
            var end = text.IndexOf(EventSuffix, EventPrefix.Length, StringComparison.Ordinal);
            if (end > EventPrefix.Length)
            {
                var name = text[EventPrefix.Length..end];
                if (name.Length <= 64 && !name.Contains(' ', StringComparison.Ordinal))
                {
                    return new HookFailureRefusal(HookFailureKind.EventRefused, name, ReasonOf(text, tailLength), dropped);
                }
            }
        }

        return null;
    }

    /// <summary>True for a row the hook refused itself (fail mode closed): a block no policy decided.</summary>
    public static bool IsRefusal(string? action, string? details) => Parse(action, details) is { IsRefusal: true };

    /// <summary>The event name the prefix opens, up to <paramref name="stop"/>; empty when it is not a plain word.</summary>
    private static string EventUntil(string text, int start, char stop)
    {
        var end = text.IndexOf(stop, start);
        if (end <= start || end - start > 64)
        {
            return string.Empty;
        }

        var name = text[start..end];
        return name.Contains(' ', StringComparison.Ordinal) ? string.Empty : name;
    }

    /// <summary>The Go-quoted reason before the tail: the first double quote opens it (no prefix holds one).</summary>
    private static string ReasonOf(string text, int tailLength)
    {
        var open = text.IndexOf('"', StringComparison.Ordinal);
        var tail = text.Length - tailLength;
        if (open < 0 || open >= tail)
        {
            return string.Empty;
        }

        var value = GoUnquote(text, open + 1, tail);
        return value.Length <= ReasonLimit ? value : value[..ReasonLimit];
    }

    /// <summary>The body of a Go <c>strconv.Quote</c> literal from <paramref name="start"/> to its closing quote (or <paramref name="end"/>).</summary>
    private static string GoUnquote(string text, int start, int end)
    {
        var value = new StringBuilder();
        var i = start;
        while (i < end)
        {
            var c = text[i];
            if (c == '"')
            {
                break;
            }

            if (c != '\\' || i + 1 >= end)
            {
                value.Append(c);
                i++;
                continue;
            }

            var e = text[i + 1];
            i += 2;
            switch (e)
            {
                case 'n': value.Append('\n'); break;
                case 't': value.Append('\t'); break;
                case 'r': value.Append('\r'); break;
                case 'a': value.Append('\a'); break;
                case 'b': value.Append('\b'); break;
                case 'f': value.Append('\f'); break;
                case 'v': value.Append('\v'); break;
                case 'x' when Hex(text, i, 2, end) is { } x: value.Append((char)x); i += 2; break;
                case 'u' when Hex(text, i, 4, end) is { } u: value.Append((char)u); i += 4; break;
                case 'U' when Hex(text, i, 8, end) is { } big && big <= 0x10FFFF:
                    value.Append(char.ConvertFromUtf32(big is >= 0xD800 and <= 0xDFFF ? 0xFFFD : big));
                    i += 8;
                    break;
                default: value.Append(e); break;
            }
        }

        // The reason is shown on one line.
        return value.ToString().Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    private static int? Hex(string text, int start, int length, int end) =>
        start + length <= end && int.TryParse(text.AsSpan(start, length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
}
