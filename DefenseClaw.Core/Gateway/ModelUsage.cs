using System.Globalization;
using System.Text.Json;

namespace DefenseClaw.Core.Gateway;

/// <summary>How a read of <c>GET /usage</c> ended.</summary>
public enum ModelUsageStatus
{
    /// <summary>The gateway's usage store is on and answered (it may hold no rows).</summary>
    Recorded,

    /// <summary>The gateway answered <c>enabled: false</c>: the usage store is off on the running gateway.</summary>
    StoreOff,

    /// <summary>Nothing usable: the route is missing (404), refused (401), failed (5xx), timed out, was too large, or is not a usage report.</summary>
    Unreadable,

    /// <summary>
    /// The gateway refused the rollup for this caller (HTTP 403, <c>modelusage.ErrAdminOnly</c>): the per-group rollup for a non-administrator, or any
    /// rollup for a caller it identified as nobody (<c>store.go</c> Run@1.0.10 and 1.0.11). Only <see cref="ModelUsageReader.ReportFromGateway"/> gives it.
    /// </summary>
    NotPermitted,

    /// <summary>The gateway does not know the rollup (HTTP 400, <c>unknown rollup</c>). Only <see cref="ModelUsageReader.ReportFromGateway"/> gives it.</summary>
    NotSupported,
}

/// <summary>
/// What the gateway's <c>GET /usage?by=model&amp;since=24h</c> said, summed: calls, and the cost of the calls that have a price.
/// </summary>
/// <param name="Status">How the read ended.</param>
/// <param name="Rows">Rows read (by model; the key <c>other</c> is every model with no price-table entry).</param>
/// <param name="Calls">The calls of every row.</param>
/// <param name="PricedCalls">The calls that have a cost: <c>cost_calls</c> of the rows that carry a <c>cost_usd</c> (never more than the row's calls).</param>
/// <param name="CostUsd">The sum of the <c>cost_usd</c> that rows carry; null when no row carries one - an unpriced row has no cost, never zero.</param>
/// <param name="MaybeMore">The gateway returned as many rows as asked for, so there may be more it did not send.</param>
public sealed record ModelUsageSummary(ModelUsageStatus Status, int Rows, long Calls, long PricedCalls, double? CostUsd, bool MaybeMore)
{
    /// <summary>The gateway could not be read.</summary>
    public static ModelUsageSummary Unreadable { get; } = new(ModelUsageStatus.Unreadable, 0, 0, 0, null, false);

    /// <summary>The gateway's usage store is off.</summary>
    public static ModelUsageSummary Off { get; } = new(ModelUsageStatus.StoreOff, 0, 0, 0, null, false);
}

/// <summary>One by-model row of <c>GET /usage</c>, for display.</summary>
/// <param name="Key">The matched price entry (<c>provider/model</c>), or <c>other</c> for every model without a price (<c>api_usage.go</c>@1.0.11), bounded.</param>
/// <param name="Calls">Calls in the window.</param>
/// <param name="InputTokens">Input tokens.</param>
/// <param name="OutputTokens">Output tokens.</param>
/// <param name="CostUsd">The row's cost; null when the runtime omits it (no call had a known cost), never zero.</param>
/// <param name="CostCalls">Calls that have a cost.</param>
public sealed record ModelUsageRow(string Key, long Calls, long InputTokens, long OutputTokens, double? CostUsd, long CostCalls);

/// <summary>The rows of <c>GET /usage?by=model&amp;since=24h</c>, as read for the Routing page.</summary>
/// <param name="Status">How the read ended.</param>
/// <param name="Rows">The rows read, in the order given.</param>
/// <param name="MaybeMore">The gateway returned as many rows as asked for.</param>
/// <param name="Scope">The report's <c>scope</c> (<c>own</c> or <c>all</c>); empty when absent.</param>
public sealed record ModelUsageReport(ModelUsageStatus Status, IReadOnlyList<ModelUsageRow> Rows, bool MaybeMore, string Scope)
{
    /// <summary>The gateway could not be read.</summary>
    public static ModelUsageReport Unreadable { get; } = new(ModelUsageStatus.Unreadable, [], false, string.Empty);

    /// <summary>The gateway's usage store is off.</summary>
    public static ModelUsageReport Off { get; } = new(ModelUsageStatus.StoreOff, [], false, string.Empty);

    /// <summary>The gateway refused the rollup for this caller (HTTP 403).</summary>
    public static ModelUsageReport NotPermitted { get; } = new(ModelUsageStatus.NotPermitted, [], false, string.Empty);

    /// <summary>The gateway does not know the rollup (HTTP 400).</summary>
    public static ModelUsageReport NotSupported { get; } = new(ModelUsageStatus.NotSupported, [], false, string.Empty);
}

/// <summary>
/// Reads the gateway's authenticated <c>GET /usage</c> (DefenseClaw 1.0.10 <c>handleUsage</c>, <c>internal/gateway/api_usage.go</c>; mounted behind the
/// gateway's token check like every route but <c>GET /health</c>) into one <see cref="ModelUsageSummary"/>. Pure: no I/O of its own; the caller fetches the body
/// with the bounded JSON read (<see cref="GatewayClient.GetBoundedJsonAsync"/>), which reads at most <see cref="MaxBytes"/>.
/// <para>
/// <b>Bounded.</b> The query asks for at most <see cref="RowLimit"/> rows (the store's default is 200 and its cap 1000); a row is about 250 bytes, so
/// <see cref="MaxBytes"/> holds them all. <b>Shape.</b> <c>{enabled, by, scope, from, to, rows[]}</c>; the store off answers 200
/// <c>{"enabled":false,"hint":…,"rows":[]}</c>. A row is <c>{key, calls, errors?, usage_calls, input_tokens, output_tokens, cache_read_tokens,
/// cache_creation_tokens, reasoning_tokens, cost_usd?, cost_calls, latency_ms_sum}</c>; <c>cost_usd</c> is omitted when no call of the row had a known cost.
/// </para>
/// </summary>
public static class ModelUsageReader
{
    /// <summary>The route and query, relative to the gateway's base address: the last 24 hours rolled up by model.</summary>
    public const string Route = "usage?by=model&since=24h&limit=100";

    /// <summary>The most rows asked for. By model there is one row per price-table entry plus <c>other</c>.</summary>
    public const int RowLimit = 100;

    /// <summary>The longest answer read (64 KiB).</summary>
    public const int MaxBytes = 64 * 1024;

    /// <summary>The longest row key kept: a model entry, a connector, a route decision, a profile, a group, or an owner key such as <c>windows_sid:S-1-…</c>.</summary>
    public const int KeyLimit = 128;

    /// <summary>Turns the gateway client's answer into a summary. The document is not disposed here.</summary>
    public static ModelUsageSummary FromGateway(GatewayResult<JsonDocument> result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return result.IsOk && result.Value is { } document ? Parse(document.RootElement) : ModelUsageSummary.Unreadable;
    }

    /// <summary>Reads a body from text (fixtures and tests); text that is not JSON is <see cref="ModelUsageStatus.Unreadable"/>.</summary>
    public static ModelUsageSummary ParseText(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        try
        {
            using var document = JsonDocument.Parse(json);
            return Parse(document.RootElement);
        }
        catch (JsonException)
        {
            return ModelUsageSummary.Unreadable;
        }
    }

    /// <summary>Reads the usage report in <paramref name="root"/>.</summary>
    public static ModelUsageSummary Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("enabled", out var enabled) ||
            enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return ModelUsageSummary.Unreadable;
        }

        if (enabled.ValueKind == JsonValueKind.False)
        {
            return ModelUsageSummary.Off;
        }

        var rows = 0;
        var calls = 0L;
        var priced = 0L;
        double? cost = null;
        if (root.TryGetProperty("rows", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in list.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                rows++;
                var rowCalls = Count(row, "calls");
                calls = Add(calls, rowCalls);

                // A priced row carries cost_usd; one that does not has no price, which is not a price of zero.
                if (row.TryGetProperty("cost_usd", out var usd) && usd.ValueKind == JsonValueKind.Number &&
                    usd.TryGetDouble(out var amount) && double.IsFinite(amount) && amount >= 0)
                {
                    cost = (cost ?? 0) + amount;
                    var costCalls = row.TryGetProperty("cost_calls", out _) ? Count(row, "cost_calls") : rowCalls;
                    priced = Add(priced, Math.Min(costCalls, rowCalls));
                }
            }
        }

        return new ModelUsageSummary(ModelUsageStatus.Recorded, rows, calls, priced, cost, rows >= RowLimit);
    }

    /// <summary>
    /// Turns the gateway client's answer into a report with rows. The document is not disposed here. HTTP 403 is
    /// <see cref="ModelUsageStatus.NotPermitted"/> and HTTP 400 <see cref="ModelUsageStatus.NotSupported"/> (<c>api_usage.go</c> handleUsage@1.0.10 and
    /// 1.0.11; the app only sends periods the gateway accepts, so a 400 is the rollup); any other failure is unreadable.
    /// </summary>
    public static ModelUsageReport ReportFromGateway(GatewayResult<JsonDocument> result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.IsOk && result.Value is { } document)
        {
            return ParseReport(document.RootElement);
        }

        // handleUsage answers both with http.Error's plain text. A 403 that carries a JSON error is the gateway's request guard (a missing client
        // header, a foreign Origin), not the rollup: that stays unreadable.
        return (result.Status, result.HttpStatusCode) switch
        {
            (GatewayStatus.Unauthorized, 403) => ModelUsageReport.NotPermitted,
            (GatewayStatus.Error, 400) => ModelUsageReport.NotSupported,
            _ => ModelUsageReport.Unreadable,
        };
    }

    /// <summary>Reads a body from text into a report (fixtures and tests); text that is not JSON is <see cref="ModelUsageStatus.Unreadable"/>.</summary>
    public static ModelUsageReport ParseReportText(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        try
        {
            using var document = JsonDocument.Parse(json);
            return ParseReport(document.RootElement);
        }
        catch (JsonException)
        {
            return ModelUsageReport.Unreadable;
        }
    }

    /// <summary>Reads the usage report in <paramref name="root"/> with its rows; the same status rules as <see cref="Parse"/>.</summary>
    public static ModelUsageReport ParseReport(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("enabled", out var enabled) ||
            enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return ModelUsageReport.Unreadable;
        }

        if (enabled.ValueKind == JsonValueKind.False)
        {
            return ModelUsageReport.Off;
        }

        var rows = new List<ModelUsageRow>();
        var seen = 0;
        if (root.TryGetProperty("rows", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in list.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                seen++;
                var key = row.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String
                    ? Models.RoutingHealth.Bound(k.GetString(), KeyLimit)
                    : string.Empty;
                if (key.Length == 0)
                {
                    continue;
                }

                double? cost = row.TryGetProperty("cost_usd", out var usd) && usd.ValueKind == JsonValueKind.Number &&
                    usd.TryGetDouble(out var amount) && double.IsFinite(amount) && amount >= 0
                    ? amount
                    : null;
                rows.Add(new ModelUsageRow(key, Count(row, "calls"), Count(row, "input_tokens"), Count(row, "output_tokens"), cost, Count(row, "cost_calls")));
            }
        }

        var scope = root.TryGetProperty("scope", out var s) && s.ValueKind == JsonValueKind.String ? Models.RoutingHealth.Bound(s.GetString(), 64) : string.Empty;
        return new ModelUsageReport(ModelUsageStatus.Recorded, rows, seen >= RowLimit, scope);
    }

    /// <summary>The summary in plain words: <c>no usage in the last 24 h</c>; <c>12 calls in the last 24 h, $0.04 (9 of 12 calls priced)</c>; no price table, no cost.</summary>
    public static string Describe(ModelUsageSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);

        if (summary.Calls <= 0)
        {
            return "no usage in the last 24 h";
        }

        var calls = summary.Calls.ToString(CultureInfo.InvariantCulture);
        var head = $"{(summary.MaybeMore ? "at least " : string.Empty)}{calls} {(summary.Calls == 1 ? "call" : "calls")} in the last 24 h";
        if (summary.CostUsd is not { } cost)
        {
            return head + ", no price table for these models, so no cost";
        }

        var money = cost > 0 && cost < 0.01 ? "under $0.01" : "$" + cost.ToString("F2", CultureInfo.InvariantCulture);
        return $"{head}, {money} ({summary.PricedCalls.ToString(CultureInfo.InvariantCulture)} of {calls} calls priced)";
    }

    private static long Count(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) && n > 0 ? n : 0;

    private static long Add(long total, long next) => next > long.MaxValue - total ? long.MaxValue : total + next;
}

/// <summary>The usage windows the Routing page offers (the Mac's Day / Week / Month, <c>RuntimeFeaturesView.swift</c>@v1.1.40).</summary>
public enum ModelUsagePeriod
{
    /// <summary>The last 24 hours (<c>since=24h</c>).</summary>
    Day,

    /// <summary>The last 7 days (<c>since=7d</c>).</summary>
    Week,

    /// <summary>The last 30 days (<c>since=30d</c>).</summary>
    Month,
}

/// <summary>The rollups the Routing page offers (the Mac's six, in its order).</summary>
public enum ModelUsageGrouping
{
    /// <summary><c>by=model</c>: one row per price-table entry, plus <c>other</c>.</summary>
    Model,

    /// <summary><c>by=connector</c>.</summary>
    Connector,

    /// <summary><c>by=route</c>: the route decision.</summary>
    Route,

    /// <summary><c>by=user</c>: the usage owner; a non-administrator gets only their own row.</summary>
    User,

    /// <summary><c>by=group</c>: administrators only (HTTP 403 for anyone else).</summary>
    Group,

    /// <summary><c>by=profile</c>.</summary>
    Profile,
}

/// <summary>
/// The only <c>GET /usage</c> queries the Routing page sends: every part is a constant picked by an enum value, so nothing typed and nothing the
/// runtime said reaches the URL. The gateway takes <c>since</c> as a Go duration or <c>Nd</c> days (1-3650) and the rollups below at 1.0.10 and 1.0.11
/// (<c>api_usage.go</c> parseUsageWindow and handleUsage, <c>store.go</c> byColumn and the group rollup); <see cref="ModelUsageReader.RowLimit"/> bounds the rows.
/// </summary>
public static class ModelUsageQuery
{
    private const string Limit = "&limit=100";

    /// <summary>Every period, in the order shown.</summary>
    public static IReadOnlyList<ModelUsagePeriod> Periods { get; } = [ModelUsagePeriod.Day, ModelUsagePeriod.Week, ModelUsagePeriod.Month];

    /// <summary>Every grouping, in the order shown.</summary>
    public static IReadOnlyList<ModelUsageGrouping> Groupings { get; } =
        [ModelUsageGrouping.Model, ModelUsageGrouping.Connector, ModelUsageGrouping.Route, ModelUsageGrouping.User, ModelUsageGrouping.Group, ModelUsageGrouping.Profile];

    /// <summary>Every route this class can build: the whole allow-list.</summary>
    public static IReadOnlySet<string> AllRoutes { get; } = BuildAll();

    /// <summary>The <c>since</c> value of a period; an undefined value throws.</summary>
    public static string Since(ModelUsagePeriod period) => period switch
    {
        ModelUsagePeriod.Day => "24h",
        ModelUsagePeriod.Week => "7d",
        ModelUsagePeriod.Month => "30d",
        _ => throw new ArgumentOutOfRangeException(nameof(period)),
    };

    /// <summary>The <c>by</c> value of a grouping; an undefined value throws.</summary>
    public static string By(ModelUsageGrouping grouping) => grouping switch
    {
        ModelUsageGrouping.Model => "model",
        ModelUsageGrouping.Connector => "connector",
        ModelUsageGrouping.Route => "route",
        ModelUsageGrouping.User => "user",
        ModelUsageGrouping.Group => "group",
        ModelUsageGrouping.Profile => "profile",
        _ => throw new ArgumentOutOfRangeException(nameof(grouping)),
    };

    /// <summary>The route and query for a period and a grouping; an undefined value throws. Day by model is <see cref="ModelUsageReader.Route"/>.</summary>
    public static string Route(ModelUsagePeriod period, ModelUsageGrouping grouping) => Build(period, grouping);

    /// <summary>The window in words: <c>last 24 h</c>, <c>last 7 days</c>, <c>last 30 days</c>.</summary>
    public static string Window(ModelUsagePeriod period) => period switch
    {
        ModelUsagePeriod.Day => "last 24 h",
        ModelUsagePeriod.Week => "last 7 days",
        ModelUsagePeriod.Month => "last 30 days",
        _ => throw new ArgumentOutOfRangeException(nameof(period)),
    };

    private static string Build(ModelUsagePeriod period, ModelUsageGrouping grouping) => "usage?by=" + By(grouping) + "&since=" + Since(period) + Limit;

    private static HashSet<string> BuildAll()
    {
        var all = new HashSet<string>(StringComparer.Ordinal);
        foreach (var period in Periods)
        {
            foreach (var grouping in Groupings)
            {
                _ = all.Add(Build(period, grouping));
            }
        }

        return all;
    }
}
