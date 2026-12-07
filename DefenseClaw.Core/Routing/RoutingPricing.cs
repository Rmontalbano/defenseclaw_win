using System.Text.Json;
using DefenseClaw.Core.Gateway.Models;

namespace DefenseClaw.Core.Routing;

/// <summary>One price-table entry; prices are USD per million tokens, null when absent (<c>internal/config/tokenomics.go</c>@1.0.10 and 1.0.11).</summary>
public sealed record RoutingPrice(
    string Provider,
    string Model,
    double? InputPerMtok,
    double? OutputPerMtok,
    double? CacheReadPerMtok,
    double? CacheWritePerMtok = null,
    double? ReasoningPerMtok = null);

/// <summary>The price table (<c>observability.pricing</c>): a version and the entries.</summary>
/// <param name="Version">The table's version as text (YAML may write a number); empty when none.</param>
/// <param name="Models">The entries, at most <see cref="RoutingPricingReader.MaxModels"/>.</param>
public sealed record RoutingPricing(string Version, IReadOnlyList<RoutingPrice> Models)
{
    /// <summary>No entries: usage has no prices to apply.</summary>
    public bool IsEmpty => Models.Count == 0;
}

/// <summary>
/// Reads <c>defenseclaw routing pricing show --json</c>, which prints config.yaml's <c>observability.pricing</c> as it is, or <c>{}</c>
/// (<c>cmd_routing.py</c> :1387-1408@1.0.11). Pure: no I/O. Only provider, model and the five per-million-token prices are read.
/// </summary>
public static class RoutingPricingReader
{
    /// <summary>The most entries read.</summary>
    public const int MaxModels = 200;

    private static readonly string[] Words = ["routing", "pricing", "show", "--json"];

    /// <summary>The CLI arguments, from constants.</summary>
    public static IReadOnlyList<string> Argv => Words;

    /// <summary>Reads the command's stdout; null when it is not a JSON object. <c>{}</c> is an empty table.</summary>
    public static RoutingPricing? Parse(string stdout)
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
            return Read(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static RoutingPricing? Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var version = string.Empty;
        if (root.TryGetProperty("version", out var v))
        {
            version = v.ValueKind switch
            {
                JsonValueKind.String => RoutingHealth.Bound(v.GetString(), 64),
                JsonValueKind.Number => RoutingHealth.Bound(v.GetRawText(), 64),
                _ => string.Empty,
            };
        }

        var models = new List<RoutingPrice>();
        if (root.TryGetProperty("models", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (models.Count >= MaxModels)
                {
                    break;
                }

                if (item.ValueKind == JsonValueKind.Object && Str(item, "model") is { Length: > 0 } model)
                {
                    models.Add(new RoutingPrice(
                        Str(item, "provider"),
                        model,
                        Num(item, "input_per_mtok"),
                        Num(item, "output_per_mtok"),
                        Num(item, "cache_read_per_mtok"),
                        Num(item, "cache_write_per_mtok"),
                        Num(item, "reasoning_per_mtok")));
                }
            }
        }

        return new RoutingPricing(version, models);
    }

    private static string Str(JsonElement host, string name) =>
        host.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? RoutingHealth.Bound(value.GetString(), 64) : string.Empty;

    private static double? Num(JsonElement host, string name) =>
        host.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && double.IsFinite(n) && n >= 0
            ? n
            : null;
}
