using System.Text.Json;
using DefenseClaw.Core.Gateway.Models;
using DefenseClaw.Core.Text;

namespace DefenseClaw.Core.EmergencyStops;

/// <summary>One active stop of <c>emergency-stop status --verbose --json</c>.</summary>
/// <param name="Id">The id <c>release --id</c> takes (<c>es-...</c>).</param>
/// <param name="Mode"><c>deny</c>, <c>halt</c>, <c>contain</c> or <c>terminate</c>.</param>
/// <param name="Scope">Who it covers, in words: "every agent", "codex", "codex, for 1 account".</param>
/// <param name="Reason">What the person who started it wrote; empty when nothing.</param>
/// <param name="ExpiresAt">When it ends by itself; null when it holds until it is released.</param>
public sealed record EmergencyStopEntry(string Id, string Mode, string Scope, string Reason, DateTimeOffset? ExpiresAt);

/// <summary>
/// What <c>defenseclaw emergency-stop status --verbose --json</c> says (runtime 1.0.14, Preview; <c>emergencyStopStatusOutput</c>,
/// internal/cli/emergency_stop_status.go@1.0.14). The command asks the gateway and, when that is down, reads the saved state, so it is the one source that
/// still knows about a stop while the gateway is not running. Accounts are counted, never named.
/// </summary>
/// <param name="Engaged">Agents are blocked by a stop now.</param>
/// <param name="Invalid">The saved state is damaged; every agent is blocked until it is reset.</param>
/// <param name="InvalidReason">Why, in the runtime's words.</param>
/// <param name="ActiveCount">How many stops are active.</param>
/// <param name="GatewayReachable">False when the answer was read from the saved state.</param>
/// <param name="Stops">The active stops; can be empty although <paramref name="ActiveCount"/> is not (a standard user on a managed computer).</param>
public sealed record EmergencyStopStatus(
    bool Engaged,
    bool Invalid,
    string InvalidReason,
    int ActiveCount,
    bool GatewayReachable,
    IReadOnlyList<EmergencyStopEntry> Stops)
{
    /// <summary>The most stops kept; the runtime's own limit (<c>MaxActiveDirectives</c>).</summary>
    public const int MaxStops = 256;

    private static readonly string[] OtherScopes = ["groups", "profiles", "sessions", "sandboxes", "tools", "mcp_servers", "skills"];

    /// <summary>The strictest mode among <see cref="Stops"/>; empty when they are not known.</summary>
    public string StrictestMode => EmergencyStopCommands.Modes.LastOrDefault(mode => Stops.Any(s => s.Mode == mode)) ?? string.Empty;

    /// <summary>The same facts as <c>/health</c> would give, or null when no stop is in force.</summary>
    public EmergencyStopHealth? ToHealth() =>
        Invalid ? new EmergencyStopHealth(true, InvalidReason, string.Empty, 0) :
        Engaged ? new EmergencyStopHealth(false, string.Empty, StrictestMode, ActiveCount) : null;

    /// <summary>
    /// Reads the command's output. Null when it is not that document, or says it failed: an answer that cannot be read is never "no stop".
    /// </summary>
    public static EmergencyStopStatus? Parse(string? output)
    {
        var start = output?.IndexOf('{') ?? -1;
        if (start < 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(output!.AsMemory(start));
            var root = document.RootElement;
            if (!root.TryGetProperty("engaged", out var engaged) || engaged.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !IsTrue(root, "ok"))
            {
                return null;
            }

            var stops = new List<EmergencyStopEntry>();
            if (root.TryGetProperty("directives", out var directives) && directives.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in directives.EnumerateArray().Take(MaxStops))
                {
                    if (Entry(item) is { } entry)
                    {
                        stops.Add(entry);
                    }
                }
            }

            var count = root.TryGetProperty("active_count", out var active) && active.ValueKind == JsonValueKind.Number && active.TryGetInt32(out var n) && n > 0 ? n : 0;
            return new EmergencyStopStatus(
                engaged.ValueKind == JsonValueKind.True,
                IsTrue(root, "invalid"),
                Text(root, "invalid_reason"),
                Math.Max(count, stops.Count),
                IsTrue(root, "gateway_reachable"),
                stops);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static EmergencyStopEntry? Entry(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("directive", out var directive) || directive.ValueKind != JsonValueKind.Object ||
            Text(directive, "id") is not { Length: > 0 } id)
        {
            return null;
        }

        DateTimeOffset? expires = item.TryGetProperty("expires_at_unix", out var unix) && unix.ValueKind == JsonValueKind.Number &&
                                  unix.TryGetInt64(out var seconds) && seconds is > 0 and < 253402300800
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
        return new EmergencyStopEntry(id, Text(directive, "mode"), ScopeOf(directive), Text(directive, "reason"), expires);
    }

    private static string ScopeOf(JsonElement directive)
    {
        if (!directive.TryGetProperty("scope", out var scope) || scope.ValueKind != JsonValueKind.Object)
        {
            return "some agents";
        }

        if (IsTrue(scope, "all"))
        {
            return "every agent";
        }

        var connectors = Items(scope, "connectors")
            .Where(static c => c.ValueKind == JsonValueKind.String)
            .Select(static c => Shown(c.GetString()))
            .Where(static c => c.Length > 0)
            .ToList();
        var who = connectors.Count > 0 ? string.Join(", ", connectors) : "every agent";
        var accounts = Items(scope, "users").Count();
        var limits = new List<string>();
        if (accounts > 0)
        {
            limits.Add(accounts == 1 ? "1 account" : $"{accounts} accounts");
        }

        if (OtherScopes.Any(name => Items(scope, name).Any()))
        {
            limits.Add("a narrower scope");
        }

        return limits.Count > 0 ? $"{who}, for {string.Join(" and ", limits)}" : connectors.Count > 0 ? who : "some agents";
    }

    private static IEnumerable<JsonElement> Items(JsonElement element, string key) =>
        element.TryGetProperty(key, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];

    private static bool IsTrue(JsonElement element, string key) => element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;

    private static string Text(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? Shown(value.GetString()) : string.Empty;

    private static string Shown(string? raw)
    {
        var visible = DisplayNames.Visible((raw ?? string.Empty).Trim());
        return visible.Length <= EmergencyStopHealth.MaxChars ? visible : visible[..EmergencyStopHealth.MaxChars];
    }
}
