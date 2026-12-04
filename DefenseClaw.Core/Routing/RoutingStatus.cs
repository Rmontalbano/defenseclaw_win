using System.Text.Json;
using DefenseClaw.Core.Gateway.Models;

namespace DefenseClaw.Core.Routing;

/// <summary>One model alias of the routing config (<c>models[]</c>).</summary>
/// <param name="Alias">The alias the rules name.</param>
/// <param name="Provider">The provider; empty when the runtime sends none.</param>
/// <param name="Model">The model name; empty when the runtime sends none.</param>
/// <param name="IsDefault">The runtime's <c>default</c> flag.</param>
/// <param name="Locked">The runtime's <c>locked</c> flag.</param>
public sealed record RoutingModel(string Alias, string Provider, string Model, bool IsDefault, bool Locked);

/// <summary>One routing rule as written in config (<c>rule_list[]</c>).</summary>
/// <param name="Id">The rule's id.</param>
/// <param name="Action">What the rule does; empty when absent.</param>
/// <param name="Match">The match object as <c>k=v k2=a,b</c>, in the runtime's key order, bounded.</param>
/// <param name="Allow">The aliases the rule allows.</param>
/// <param name="Default">The rule's default alias; empty when absent.</param>
public sealed record RoutingRule(string Id, string Action, string Match, IReadOnlyList<string> Allow, string Default);

/// <summary>One spend budget (<c>effective.budgets[]</c>, else <c>budget_list[]</c>).</summary>
/// <param name="Id">The budget's id.</param>
/// <param name="Scope">What the budget covers.</param>
/// <param name="Subject">Whom it covers.</param>
/// <param name="Period">The period it resets on.</param>
/// <param name="LimitUsd">The limit in USD; null when absent.</param>
/// <param name="SpentUsd">Spend so far; null when the runtime does not say.</param>
/// <param name="PercentUsed">Percent of the limit used; null when the runtime does not say.</param>
/// <param name="OnExceed">What happens past the limit.</param>
/// <param name="Exceeded">The runtime's <c>exceeded</c> flag.</param>
/// <param name="ResetsAt">When the budget resets, as the runtime words it.</param>
public sealed record RoutingBudget(string Id, string Scope, string Subject, string Period, double? LimitUsd, double? SpentUsd, double? PercentUsed, string OnExceed, bool Exceeded, string ResetsAt);

/// <summary>One recent routing decision (<c>effective.recent[]</c>); only these seven fields are read.</summary>
public sealed record RoutingDecision(string Time, string RequestId, string Connector, string Category, string SelectedAlias, string SelectedModel, string Outcome);

/// <summary>
/// What <c>defenseclaw routing status --json</c> said (<c>cmd_routing.py</c> <c>_status_data</c>, :485-545@1.0.11). Every text is display-bounded and
/// credential-masked; nothing here is ever executed.
/// </summary>
/// <param name="Managed">The runtime's <c>managed</c> flag.</param>
/// <param name="Enabled">Routing is on; a missing flag is off.</param>
/// <param name="Classifier">The classifier name; empty when the runtime sends none.</param>
/// <param name="DefaultAlias">The default alias; empty when none.</param>
/// <param name="Models">The configured models, at most <see cref="RoutingStatusReader.MaxModels"/>.</param>
/// <param name="Rules">The configured rules, at most <see cref="RoutingStatusReader.MaxRules"/>.</param>
/// <param name="Budgets">The budgets, at most <see cref="RoutingStatusReader.MaxBudgets"/>.</param>
/// <param name="RouteOnly">The route-only connector names, at most <see cref="RoutingStatusReader.MaxRouteOnly"/>.</param>
/// <param name="HealthState">The health block's <c>state</c>; empty when it names none.</param>
/// <param name="HealthError">The health block's <c>last_error</c>; empty when none.</param>
/// <param name="HasLiveView">The gateway answered: <c>effective</c> is an object.</param>
/// <param name="Recent">Recent decisions, in the order given, at most <see cref="RoutingStatusReader.MaxRecent"/>.</param>
/// <param name="Warnings">The runtime's warnings, at most <see cref="RoutingStatusReader.MaxWarnings"/>.</param>
public sealed record RoutingStatus(
    bool Managed,
    bool Enabled,
    string Classifier,
    string DefaultAlias,
    IReadOnlyList<RoutingModel> Models,
    IReadOnlyList<RoutingRule> Rules,
    IReadOnlyList<RoutingBudget> Budgets,
    IReadOnlyList<string> RouteOnly,
    string HealthState,
    string HealthError,
    bool HasLiveView,
    IReadOnlyList<RoutingDecision> Recent,
    IReadOnlyList<string> Warnings)
{
    /// <summary>Routing is off and nothing is configured: the default install.</summary>
    public bool IsUnconfigured => !Enabled && Models.Count == 0 && Rules.Count == 0 && Budgets.Count == 0 && RouteOnly.Count == 0;
}

/// <summary>
/// Reads the output of <c>defenseclaw routing status --json</c> (<c>cmd_routing.py</c> :485-545@1.0.11, same at 1.0.10). Pure: no I/O. Every key may be
/// missing and a value of the wrong type is skipped; nothing throws. Lists are capped.
/// </summary>
public static class RoutingStatusReader
{
    /// <summary>The most models read.</summary>
    public const int MaxModels = 50;

    /// <summary>The most rules read.</summary>
    public const int MaxRules = 50;

    /// <summary>The most budgets read.</summary>
    public const int MaxBudgets = 50;

    /// <summary>The most recent decisions read.</summary>
    public const int MaxRecent = 10;

    /// <summary>The most warnings read.</summary>
    public const int MaxWarnings = 5;

    /// <summary>The most route-only connectors read.</summary>
    public const int MaxRouteOnly = 8;

    private const int NameLimit = 64;
    private const int TextLimit = 200;

    private static readonly string[] Words = ["routing", "status", "--json"];

    /// <summary>The CLI arguments, from constants.</summary>
    public static IReadOnlyList<string> Argv => Words;

    /// <summary>
    /// Reads the command's stdout. Text before the first <c>{</c> (a banner) is skipped. Null when no JSON object is found, or the text is empty.
    /// </summary>
    public static RoutingStatus? Parse(string stdout)
    {
        ArgumentNullException.ThrowIfNull(stdout);

        var start = stdout.IndexOf('{');
        var end = stdout.LastIndexOf('}');
        if (start < 0 || end < start)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(stdout.Substring(start, end - start + 1));
            return Parse(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Reads a status object; null when <paramref name="root"/> is not an object.</summary>
    public static RoutingStatus? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var models = new List<RoutingModel>();
        foreach (var item in Items(root, "models", MaxModels))
        {
            if (Str(item, "alias", NameLimit) is { Length: > 0 } alias)
            {
                models.Add(new RoutingModel(alias, Str(item, "provider", NameLimit), Str(item, "model", NameLimit), Flag(item, "default"), Flag(item, "locked")));
            }
        }

        var rules = new List<RoutingRule>();
        foreach (var item in Items(root, "rule_list", MaxRules))
        {
            if (Str(item, "id", NameLimit) is { Length: > 0 } id)
            {
                rules.Add(new RoutingRule(id, Str(item, "action", NameLimit), MatchText(item), Strings(item, "allow", MaxRules, NameLimit), Str(item, "default", NameLimit)));
            }
        }

        var hasLive = root.TryGetProperty("effective", out var effective) && effective.ValueKind == JsonValueKind.Object;

        // The TUI reads effective.budgets when it has any, else the config's budget_list.
        var budgetHost = root;
        var budgetKey = "budget_list";
        if (hasLive && effective.TryGetProperty("budgets", out var live) && live.ValueKind == JsonValueKind.Array && live.GetArrayLength() > 0)
        {
            budgetHost = effective;
            budgetKey = "budgets";
        }

        var budgets = new List<RoutingBudget>();
        foreach (var item in Items(budgetHost, budgetKey, MaxBudgets))
        {
            if (Str(item, "id", NameLimit) is { Length: > 0 } id)
            {
                budgets.Add(new RoutingBudget(
                    id,
                    Str(item, "scope", NameLimit),
                    Str(item, "subject", NameLimit),
                    Str(item, "period", NameLimit),
                    Num(item, "limit_usd"),
                    Num(item, "spent_usd"),
                    Num(item, "percent_used"),
                    Str(item, "on_exceed", NameLimit),
                    Flag(item, "exceeded"),
                    Str(item, "resets_at", NameLimit)));
            }
        }

        var recent = new List<RoutingDecision>();
        if (hasLive)
        {
            foreach (var item in Items(effective, "recent", MaxRecent))
            {
                recent.Add(new RoutingDecision(
                    Str(item, "time", NameLimit),
                    Str(item, "request_id", NameLimit),
                    Str(item, "connector", NameLimit),
                    Str(item, "category", NameLimit),
                    Str(item, "selected_alias", NameLimit),
                    Str(item, "selected_model", NameLimit),
                    Str(item, "outcome", NameLimit)));
            }
        }

        var healthState = string.Empty;
        var healthError = string.Empty;
        if (root.TryGetProperty("health", out var health) && health.ValueKind == JsonValueKind.Object)
        {
            healthState = Str(health, "state", NameLimit);
            healthError = Str(health, "last_error", TextLimit);
        }

        return new RoutingStatus(
            Flag(root, "managed"),
            Flag(root, "enabled"),
            Str(root, "classifier", NameLimit),
            Str(root, "default_alias", NameLimit),
            models,
            rules,
            budgets,
            Strings(root, "route_only", MaxRouteOnly, NameLimit),
            healthState,
            healthError,
            hasLive,
            recent,
            Strings(root, "warnings", MaxWarnings, TextLimit));
    }

    // "k=v k2=a,b" in the object's own key order; a value that is not text, a number, a flag or an array of text is left out.
    private static string MatchText(JsonElement rule)
    {
        if (!rule.TryGetProperty("match", out var match) || match.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        foreach (var property in match.EnumerateObject())
        {
            string? value = property.Value.ValueKind switch
            {
                JsonValueKind.String => RoutingHealth.Bound(property.Value.GetString(), NameLimit),
                JsonValueKind.Number => property.Value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Array => string.Join(
                    ',',
                    property.Value.EnumerateArray()
                        .Where(v => v.ValueKind == JsonValueKind.String)
                        .Select(v => RoutingHealth.Bound(v.GetString(), NameLimit))
                        .Where(s => s.Length > 0)),
                _ => null,
            };

            if (value is not null)
            {
                parts.Add(RoutingHealth.Bound(property.Name, NameLimit) + "=" + value);
            }
        }

        return RoutingHealth.Bound(string.Join(' ', parts), TextLimit);
    }

    private static IEnumerable<JsonElement> Items(JsonElement host, string name, int cap)
    {
        if (!host.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        var seen = 0;
        foreach (var item in list.EnumerateArray())
        {
            if (seen >= cap)
            {
                yield break;
            }

            if (item.ValueKind == JsonValueKind.Object)
            {
                seen++;
                yield return item;
            }
        }
    }

    private static List<string> Strings(JsonElement host, string name, int cap, int limit)
    {
        var result = new List<string>();
        if (host.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (result.Count >= cap)
                {
                    break;
                }

                if (item.ValueKind == JsonValueKind.String && RoutingHealth.Bound(item.GetString(), limit) is { Length: > 0 } text)
                {
                    result.Add(text);
                }
            }
        }

        return result;
    }

    private static string Str(JsonElement host, string name, int limit) =>
        host.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? RoutingHealth.Bound(value.GetString(), limit) : string.Empty;

    private static bool Flag(JsonElement host, string name) =>
        host.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static double? Num(JsonElement host, string name) =>
        host.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && double.IsFinite(n) && n >= 0
            ? n
            : null;
}
