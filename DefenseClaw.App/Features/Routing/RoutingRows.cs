using System.Globalization;
using DefenseClaw.Core.Gateway;
using DefenseClaw.Core.Gateway.Models;
using DefenseClaw.Core.Logs;
using DefenseClaw.Core.Routing;
using DefenseClaw.Core.Text;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// One line of a Routing page section. <paramref name="Text"/> is the main line, <paramref name="Detail"/> an optional second line, and
/// <paramref name="Mark"/> an optional badge at the end (<paramref name="MarkTone"/> is <c>Neutral</c>, <c>Ok</c> or <c>Warn</c>). Every part is built from
/// the runtime's bounded text and the page's own constants; none is ever run.
/// </summary>
/// <param name="Text">The main line.</param>
/// <param name="Detail">The second line; empty for none.</param>
/// <param name="Mark">The badge; empty for none.</param>
/// <param name="MarkTone">The badge's tone.</param>
/// <param name="ToolTip">The tooltip; empty for none.</param>
public sealed record ModelRoutingRow(string Text, string Detail = "", string Mark = "", string MarkTone = "Neutral", string ToolTip = "")
{
    /// <summary>True when there is a second line.</summary>
    public bool HasDetail => Detail.Length > 0;

    /// <summary>True when there is a badge.</summary>
    public bool HasMark => Mark.Length > 0;

    /// <summary>True when there is a tooltip.</summary>
    public bool HasToolTip => ToolTip.Length > 0;

    /// <summary>The row as one phrase for a screen reader.</summary>
    public string AutomationName => string.Join(", ", new[] { Text, Mark, Detail }.Where(static s => s.Length > 0));
}

/// <summary>A command shown as copy-only text, with the label before it.</summary>
/// <param name="Label">What the command does, as a lead-in (<c>Set up with:</c>).</param>
/// <param name="Command">The command, from a constant.</param>
public sealed record RoutingHint(string Label, string Command);

/// <summary>Turns the Core routing records into page rows. Pure: no I/O. Every runtime text is already bounded by the readers.</summary>
internal static class RoutingRowBuilder
{
    private const string Neutral = "Neutral";
    private const string Warn = "Warn";

    public static IReadOnlyList<ModelRoutingRow> RouteOnly(RoutingStatus status, RoutingHealth? health)
    {
        var rows = new List<ModelRoutingRow>();
        var live = health?.RouteOnly ?? [];
        foreach (var connector in live)
        {
            if (connector.Ready && connector.Warning.Length == 0)
            {
                rows.Add(new ModelRoutingRow(connector.Connector, string.Empty, "ready", "Ok"));
            }
            else if (connector.Ready)
            {
                rows.Add(new ModelRoutingRow(connector.Connector, connector.Text, "ready", "Ok"));
            }
            else
            {
                rows.Add(new ModelRoutingRow(connector.Connector, connector.Text, "not ready", Warn));
            }
        }

        foreach (var name in status.RouteOnly)
        {
            if (!live.Any(c => string.Equals(c.Connector, name, StringComparison.OrdinalIgnoreCase)))
            {
                rows.Add(new ModelRoutingRow(name, string.Empty, "configured"));
            }
        }

        return rows;
    }

    public static bool AnyRouteOnlyNotReady(RoutingHealth? health) => health?.RouteOnly.Any(static c => !c.Ready) == true;

    public static IReadOnlyList<ModelRoutingRow> Models(RoutingStatus status) =>
        status.Models.Select(static m =>
        {
            var target = m.Provider.Length > 0 && m.Model.Length > 0 ? m.Provider + "/" + m.Model : m.Model.Length > 0 ? m.Model : m.Provider;
            var marks = new List<string>();
            if (m.IsDefault)
            {
                marks.Add("default");
            }

            if (m.Locked)
            {
                marks.Add("locked");
            }

            return new ModelRoutingRow(Join(m.Alias, target), string.Empty, string.Join(", ", marks));
        }).ToList();

    public static IReadOnlyList<ModelRoutingRow> Rules(RoutingStatus status) =>
        status.Rules.Select(static r => new ModelRoutingRow(
            Join(
                r.Id,
                r.Action,
                r.Allow.Count > 0 ? "allow " + string.Join(", ", r.Allow) : string.Empty,
                r.Default.Length > 0 ? "default " + r.Default : string.Empty),
            r.Match.Length > 0 ? "Match: " + r.Match : string.Empty)).ToList();

    public static IReadOnlyList<ModelRoutingRow> Budgets(RoutingStatus status) =>
        status.Budgets.Select(static b => new ModelRoutingRow(
            Join(b.Id, BudgetAmount(b)),
            Join(b.Scope, b.Subject, b.ResetsAt.Length > 0 ? "resets " + b.ResetsAt : string.Empty),
            b.Exceeded ? "used up" : string.Empty,
            Warn)).ToList();

    public static IReadOnlyList<ModelRoutingRow> Decisions(RoutingStatus status) =>
        status.Recent.Select(static d => new ModelRoutingRow(
            Join(d.Time, d.Connector, d.SelectedAlias.Length > 0 ? d.SelectedAlias : d.SelectedModel, d.Outcome),
            string.Empty,
            string.Empty,
            Neutral,
            d.RequestId.Length > 0 ? "Request " + d.RequestId : string.Empty)).ToList();

    public static IReadOnlyList<ModelRoutingRow> Usage(ModelUsageReport report) =>
        report.Rows.Select(static r => new ModelRoutingRow(
            r.Key,
            $"{Count(r.Calls)} {(r.Calls == 1 ? "call" : "calls")}, {Count(r.InputTokens)} input tokens, {Count(r.OutputTokens)} output tokens",
            r.CostUsd is { } cost ? Money(cost) : "no price")).ToList();

    public static IReadOnlyList<ModelRoutingRow> Prices(RoutingPricing pricing) =>
        pricing.Models.Select(static p =>
        {
            var parts = new List<string>();
            if (p.InputPerMtok is { } input)
            {
                parts.Add("input " + Money(input));
            }

            if (p.OutputPerMtok is { } output)
            {
                parts.Add("output " + Money(output));
            }

            if (p.CacheReadPerMtok is { } cache)
            {
                parts.Add("cache read " + Money(cache));
            }

            if (p.CacheWritePerMtok is { } write)
            {
                parts.Add("cache write " + Money(write));
            }

            if (p.ReasoningPerMtok is { } reasoning)
            {
                parts.Add("reasoning " + Money(reasoning));
            }

            return new ModelRoutingRow(
                p.Provider.Length > 0 ? p.Provider + "/" + p.Model : p.Model,
                parts.Count > 0 ? string.Join(" / ", parts) + " per 1M tokens" : "no prices set");
        }).ToList();

    /// <summary><c>$4.20 of $10.00 per month · on_exceed</c>, <c>42% of $10.00 per month</c>, or <c>$10.00 per month</c> when no spend is reported.</summary>
    public static string BudgetAmount(RoutingBudget budget)
    {
        var period = budget.Period.Length > 0 ? " per " + budget.Period : string.Empty;
        string amount;
        if (budget.SpentUsd is { } spent && budget.LimitUsd is { } limit)
        {
            amount = $"{Money(spent)} of {Money(limit)}{period}";
        }
        else if (budget.PercentUsed is { } percent && budget.LimitUsd is { } limitUsd)
        {
            amount = $"{percent.ToString("0.#", CultureInfo.InvariantCulture)}% of {Money(limitUsd)}{period}";
        }
        else if (budget.LimitUsd is { } onlyLimit)
        {
            amount = Money(onlyLimit) + period;
        }
        else if (budget.SpentUsd is { } onlySpent)
        {
            amount = Money(onlySpent) + " spent" + period;
        }
        else
        {
            amount = string.Empty;
        }

        return Join(amount, budget.OnExceed);
    }

    /// <summary>Dollars: two decimals, or more when the figure is under a cent.</summary>
    public static string Money(double value) =>
        "$" + (value == 0 || value >= 0.01 ? value.ToString("F2", CultureInfo.InvariantCulture) : value.ToString("0.####", CultureInfo.InvariantCulture));

    public static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>The parts that have text, joined with a middle dot.</summary>
    public static string Join(params string[] parts) => string.Join(" · ", parts.Where(static p => p.Length > 0));

    /// <summary>The first non-blank line of <paramref name="text"/>, display-safe and at most <paramref name="limit"/> characters; empty for none.</summary>
    public static string FirstLine(string text, int limit)
    {
        var line = text.Split('\n').Select(static l => l.Trim()).FirstOrDefault(static l => l.Length > 0) ?? string.Empty;
        if (line.Length == 0)
        {
            return string.Empty;
        }

        var visible = DisplayNames.Visible(line);
        var shown = DisplayRedaction.Prose(visible, limit);
        return visible.Length > limit ? shown.TrimEnd() + "…" : shown;
    }
}
