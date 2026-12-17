using DefenseClaw.Core.Config;
using DefenseClaw.Core.Runtime;

namespace DefenseClaw.App.Services.Updates;

/// <summary>
/// What a rollback leaves behind in config.yaml. install.ps1 -Rollback swaps the whole data folder (install.ps1@1.0.8 Invoke-Rollback -> Switch-WithPrevious):
/// the config.yaml saved at upgrade time comes back, and today's data folder becomes the new <c>previous\</c>. So the older release never meets a key it
/// refuses; settings made since the upgrade are what is left behind, and a second <c>defenseclaw rollback</c> brings them back. Read-only.
/// </summary>
public static class RollbackConfigKeys
{
    /// <summary>The sentence for the rollback note and the full text of the review warning.</summary>
    public sealed record Result(IReadOnlyList<string> Keys, string Note, string Warning);

    public const string WarningTitle = "Settings made since the upgrade";

    /// <param name="configText">Today's config.yaml text.</param>
    /// <param name="backTo">The version in <c>previous\VERSION</c>.</param>
    public static Result? Evaluate(string? configText, string? backTo)
    {
        if (string.IsNullOrWhiteSpace(configText) ||
            !InstallScriptPlan.TryNormalizeVersion(backTo, out var normalized) || !Version.TryParse(normalized, out var target))
        {
            return null;
        }

        var reader = ConfigYamlReader.Parse(configText);
        var keys = ConfigKeyFloors.RefusedBy(reader, target);
        if (target < RuntimeProbe.Release1013 &&
            reader.List("ai_discovery", "runtime", "planes")?.Any(p => string.Equals(p.Trim(), "d", StringComparison.OrdinalIgnoreCase)) == true)
        {
            keys = [.. keys, "ai_discovery.runtime.planes (d)"];
        }

        if (keys.Count == 0)
        {
            return null;
        }

        var note = "DefenseClaw " + normalized + " does not accept " + Listed(keys) + ", so the config.yaml it gets back leaves them out. " +
                   "Today's file is kept in previous\\data. Run 'defenseclaw rollback' again to bring it back.";
        return new Result(keys, note, "Rollback puts back the config.yaml saved when you upgraded. " + note);
    }

    private const int MaxListed = 3;
    private const int NamedWhenMore = 2;

    /// <summary>Up to 3 keys by name; with more, the first 2 and "and N more". The full list stays in <see cref="Result.Keys"/>.</summary>
    private static string Listed(IReadOnlyList<string> keys) =>
        keys.Count <= MaxListed
            ? string.Join(", ", keys)
            : string.Join(", ", keys.Take(NamedWhenMore)) + ", and " + (keys.Count - NamedWhenMore).ToString(System.Globalization.CultureInfo.InvariantCulture) + " more";
}
