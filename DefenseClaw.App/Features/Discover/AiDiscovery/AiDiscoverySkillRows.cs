using System.Globalization;
using System.Text;
using DefenseClaw.Core.Logs;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// One skill as the Skills view lists it (the Mac's <c>DiscoveredSkillRow</c>): one <c>skill_entry</c> evidence item of one discovery signal,
/// with the signal's product, connector, sandbox, state and coverage. It is an observation, not a management target: nothing here can block,
/// quarantine, delete or install a skill.
/// <para>
/// Every text is the runtime's own, bounded and passed through <see cref="DisplayRedaction"/>. Author, description and version are the
/// skill's unverified claims about itself and are labelled so. A hash identifies content; it is never shown as a verdict, and a hash the
/// runtime did not send is "Missing".
/// </para>
/// </summary>
public sealed class DiscoverySkillRow
{
    /// <summary>"Not reported": the runtime sent no metadata for the skill (an older runtime, or none for this entry).</summary>
    public const string NotReported = "Not reported";

    /// <summary>"Missing": the runtime sent metadata for the skill but not this hash.</summary>
    public const string Missing = "Missing";

    private const string None = "—";

    /// <summary>The identity that survives a refresh: signal, product, sandbox, hashed path, name and plugin (the Mac's row id).</summary>
    public required string Key { get; init; }

    public required string Name { get; init; }

    public required string Product { get; init; }

    public string Connector { get; init; } = string.Empty;

    public string Sandbox { get; init; } = string.Empty;

    public string State { get; init; } = string.Empty;

    public string Origin { get; init; } = string.Empty;

    /// <summary>What the runtime said about the skill folder; null when it sent nothing.</summary>
    public DiscoverySkillFacts? Facts { get; init; }

    /// <summary>The signal says its evidence is incomplete; null when the source cannot say (<c>inventory.db</c>).</summary>
    public bool? Partial { get; init; }

    public string CoverageReason { get; init; } = string.Empty;

    public bool HasMetadata => Facts is not null;

    public bool HasState => State.Length > 0;

    public string StateText => State;

    public string StateKey => DiscoveryStates.Tone(State);

    public int StateWeight => DiscoveryStates.Weight(State);

    public string ScopeDisplay => Shown(Facts?.Scope, 32) is { Length: > 0 } scope ? scope : NotReported;

    public string ContentDisplay => Facts is null ? NotReported : Shown(Facts.ContentDisplay, 64) is { Length: > 0 } content ? content : NotReported;

    public string VersionDisplay => Shown(Facts?.Version, 64) is { Length: > 0 } version ? version : None;

    public string PluginDisplay => Shown(Facts?.Plugin?.Id, 256) is { Length: > 0 } plugin ? plugin : None;

    public string StateDisplay => HasState ? State : None;

    /// <summary>The inspector's facts, in order. A claim is labelled unverified; a hash the runtime did not send is "Missing", never a verdict.</summary>
    public IReadOnlyList<DiscoveryFact> Details
    {
        get
        {
            var rows = new List<DiscoveryFact>();
            void Add(string label, string? value)
            {
                if (!string.IsNullOrEmpty(value))
                {
                    rows.Add(new DiscoveryFact(label, value));
                }
            }

            Add("Product", Product);
            Add("Connector", Connector);
            Add("Sandbox", Sandbox);
            Add("Discovery state", State);
            Add("Origin", Origin);
            Add("Scope", ScopeDisplay);

            var facts = Facts;
            if (facts is not null && string.Equals(facts.Scope, "project", StringComparison.OrdinalIgnoreCase))
            {
                Add("Location", "Not sent for project skills");
            }
            else
            {
                Add("Location", Shown(facts?.Location, 512));
            }

            Add("Content status", ContentDisplay);
            Add("Content hash", facts is null ? NotReported : facts.ContentHash ?? Missing);
            Add("Manifest hash", facts is null ? NotReported : facts.ManifestHash ?? Missing);
            if (facts?.ManifestSize is { } size)
            {
                Add("Manifest size", size.ToString("N0", CultureInfo.InvariantCulture) + (size == 1 ? " byte" : " bytes"));
            }

            Add("Author (unverified)", Shown(facts?.Author, 128));
            Add("Version (unverified)", Shown(facts?.Version, 64));
            Add("Description (unverified)", DisplayRedaction.Prose(facts?.Description, 512));

            if (facts?.Plugin is { } plugin)
            {
                Add("Plugin", Shown(plugin.Id, 256));
                Add("Plugin version", Shown(plugin.Version, 64));
                Add("Plugin author (unverified)", Shown(plugin.Author, 128));
                Add("Plugin enabled", plugin.Enabled switch { true => "Yes", false => "No", null => "Unknown" });
            }

            if (Partial == true)
            {
                Add("Coverage", CoverageReason.Length > 0 ? "Incomplete: " + CoverageReason : "Incomplete");
            }

            return rows;
        }
    }

    /// <summary>"pr-review · Codex · plugin": what the inspector's caption and a screen reader say.</summary>
    public string Summary => string.Join(" · ", new[] { Product, Facts?.Scope is { Length: > 0 } ? ScopeDisplay : string.Empty, HasState ? State : string.Empty }
        .Where(static part => part.Length > 0));

    /// <summary>Does the row match a search? The names, product, connector, sandbox, state, scope, location, content, claims, plugin and content hash are searched.</summary>
    public bool Matches(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        var facts = Facts;
        var parts = new[]
        {
            Name, Product, Connector, Sandbox, State, Origin, facts?.Scope, facts?.Location, facts?.ContentStatus, facts?.Author,
            facts?.Description, facts?.Version, facts?.Plugin?.Id, facts?.Plugin?.Author, facts?.ContentHash,
        };
        return string.Join(' ', parts.Where(static part => !string.IsNullOrEmpty(part))).Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public override string ToString() => $"Skill {Name}, {Product}, scope {ScopeDisplay}, content {ContentDisplay}";

    internal static string Shown(string? value, int limit) => DisplayRedaction.Text(value, limit);
}

/// <summary>
/// Builds the Skills view's rows from discovery signals, and says how complete they are (the Mac's <c>DiscoveredSkillInventory</c>). It reads
/// only what the signals already carry: no SKILL.md is opened and nothing is scanned.
/// </summary>
public static class DiscoverySkillInventory
{
    /// <summary>The evidence type of one skill folder.</summary>
    public const string EvidenceType = "skill_entry";

    /// <summary>The runtime keeps at most 256 evidence rows a signal; more than this many are not read.</summary>
    internal const int MaxEntriesPerSignal = 1024;

    private const int ReasonLimit = 64;

    /// <summary>
    /// One row per <c>skill_entry</c> that names a skill. The same skill in two products, two sandboxes or two places stays two rows; the same
    /// evidence twice is one. Sorted by name, then product.
    /// </summary>
    public static IReadOnlyList<DiscoverySkillRow> Rows(IReadOnlyList<DiscoverySignalRecord> signals)
    {
        ArgumentNullException.ThrowIfNull(signals);

        var rows = new List<DiscoverySkillRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < signals.Count; index++)
        {
            var signal = signals[index];
            foreach (var item in signal.Evidence.Where(static e => e.Type == EvidenceType).Take(MaxEntriesPerSignal))
            {
                var name = DiscoverySkillRow.Shown(item.Basename, 256);
                if (name.Length == 0)
                {
                    continue;
                }

                var product = DiscoverySkillRow.Shown(signal.Product, 256);
                var sandbox = DiscoverySkillRow.Shown(signal.SandboxName, 128);
                var identity = new[]
                {
                    string.IsNullOrEmpty(signal.SignalId) ? "row-" + index.ToString(CultureInfo.InvariantCulture) : signal.SignalId,
                    signal.Product ?? string.Empty, signal.SandboxName ?? string.Empty, item.PathHash ?? string.Empty, item.Basename ?? string.Empty,
                    item.Skill?.Plugin?.Id ?? string.Empty,
                };
                var key = new StringBuilder();
                foreach (var part in identity)
                {
                    _ = key.Append(part.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(part);
                }

                if (!seen.Add(key.ToString()))
                {
                    continue;
                }

                rows.Add(new DiscoverySkillRow
                {
                    Key = key.ToString(),
                    Name = name,
                    Product = product.Length > 0 ? product : "(unknown product)",
                    Connector = DiscoverySkillRow.Shown(signal.SupportedConnector, 64),
                    Sandbox = sandbox,
                    State = DiscoveryStates.Normalize(DiscoverySkillRow.Shown(signal.State, 32)),
                    Origin = DiscoverySkillRow.Shown(item.Origin, 32),
                    Facts = item.Skill,
                    Partial = signal.Partial,
                    CoverageReason = DiscoverySkillRow.Shown(signal.CoverageReason, ReasonLimit),
                });
            }
        }

        return rows
            .OrderBy(static row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static row => row.Product, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static row => row.Key, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// "Skill inventory is incomplete for 2 signals: cap_exceeded, permission_denied." for the skill signals the runtime marked partial (a
    /// skill detector, or skill evidence), even when they list no skill at all; null when none is.
    /// </summary>
    public static string? CoverageNote(IReadOnlyList<DiscoverySignalRecord> signals)
    {
        ArgumentNullException.ThrowIfNull(signals);

        var partial = signals
            .Where(static s => s.Partial == true
                && (string.Equals(s.Detector, "skill", StringComparison.OrdinalIgnoreCase) || s.Evidence.Any(static e => e.Type == EvidenceType)))
            .ToList();
        if (partial.Count == 0)
        {
            return null;
        }

        var reasons = partial
            .Select(static s => DiscoverySkillRow.Shown(s.CoverageReason, ReasonLimit))
            .Where(static reason => reason.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var listed = reasons.Count <= 3
            ? string.Join(", ", reasons)
            : string.Join(", ", reasons.Take(2)) + " and " + (reasons.Count - 2).ToString(CultureInfo.InvariantCulture) + " more";
        var count = partial.Count.ToString(CultureInfo.InvariantCulture) + " signal" + (partial.Count == 1 ? string.Empty : "s");
        return "Skill inventory is incomplete for " + count + (listed.Length == 0 ? "." : ": " + listed + ".");
    }
}
