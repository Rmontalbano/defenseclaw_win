using System.Text;
using System.Text.Json;

namespace DefenseClaw.App.ViewModels;

/// <summary>The plugin a skill ships in (<c>skill.plugin</c>): an id like <c>name@marketplace</c>, its version and author, and whether it is enabled.</summary>
public sealed record DiscoverySkillPlugin(string Id, string? Version, string? Author, bool? Enabled);

/// <summary>
/// What a runtime 1.0.11 adds to a <c>skill_entry</c> evidence item (<c>skill</c>): where the skill lives, whether its content was hashed, and
/// the one-line claims its SKILL.md makes about itself. Every field is optional and the text is the runtime's own, bounded and never reworded.
/// The hash is kept only as a short display form. The sibling <c>raw_path</c> member is never read.
/// </summary>
public sealed record DiscoverySkillFacts(
    string? ContentStatus,
    string? ShortHash,
    string? Scope,
    string? Location,
    string? Author,
    string? Description,
    string? Version,
    DiscoverySkillPlugin? Plugin)
{
    private const int LocationLimit = 512;
    private const int DescriptionLimit = 512;
    private const int AuthorLimit = 128;
    private const int VersionLimit = 64;
    private const int PluginIdLimit = 256;
    private const int StatusLimit = 32;
    private const int HashHexShown = 12;

    /// <summary>True when the object said anything the detail can show.</summary>
    public bool HasAny =>
        ContentStatus is not null || ShortHash is not null || Scope is not null || Location is not null
        || Author is not null || Description is not null || Version is not null || Plugin is not null;

    /// <summary>Reads an evidence item's <c>skill</c> member; null when it is not an object or has nothing usable.</summary>
    public static DiscoverySkillFacts? FromEvidence(JsonElement evidenceItem)
    {
        if (evidenceItem.ValueKind != JsonValueKind.Object
            || !evidenceItem.TryGetProperty("skill", out var skill)
            || skill.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // A location is a home-relative path. Anything else could be an absolute path, so it is not shown.
        var location = Line(skill, "location", LocationLimit);
        if (location is not null && !(location.StartsWith("~/", StringComparison.Ordinal) || location.StartsWith("~\\", StringComparison.Ordinal)))
        {
            location = null;
        }

        var facts = new DiscoverySkillFacts(
            Line(skill, "content_status", StatusLimit),
            ShortenHash(Line(skill, "content_hash", 128)),
            Line(skill, "scope", StatusLimit),
            location,
            Line(skill, "author", AuthorLimit),
            Line(skill, "description", DescriptionLimit),
            Line(skill, "version", VersionLimit),
            ParsePlugin(skill));
        return facts.HasAny ? facts : null;
    }

    private static DiscoverySkillPlugin? ParsePlugin(JsonElement skill)
    {
        if (!skill.TryGetProperty("plugin", out var plugin) || plugin.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var id = Line(plugin, "id", PluginIdLimit);
        if (id is null)
        {
            return null;
        }

        bool? enabled = null;
        if (plugin.TryGetProperty("enabled", out var flag) && (flag.ValueKind == JsonValueKind.True || flag.ValueKind == JsonValueKind.False))
        {
            enabled = flag.ValueKind == JsonValueKind.True;
        }

        return new DiscoverySkillPlugin(id, Line(plugin, "version", VersionLimit), Line(plugin, "author", AuthorLimit), enabled);
    }

    private static string? ShortenHash(string? hash)
    {
        if (hash is null)
        {
            return null;
        }

        var colon = hash.IndexOf(':');
        var algorithm = colon > 0 ? hash[..colon] : "sha256";
        var hex = colon >= 0 ? hash[(colon + 1)..] : hash;
        return hex.Length == 0 ? null : algorithm + ":" + (hex.Length > HashHexShown ? hex[..HashHexShown] : hex);
    }

    /// <summary>A string member, trimmed, with control characters dropped and cut to <paramref name="limit"/>; null when missing, not a string or empty.</summary>
    private static string? Line(JsonElement parent, string name, int limit)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var raw = value.GetString();
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        var builder = new StringBuilder(Math.Min(raw.Length, limit));
        foreach (var ch in raw)
        {
            if (!char.IsControl(ch))
            {
                builder.Append(ch);
            }
        }

        var text = builder.ToString().Trim();
        if (text.Length > limit)
        {
            var cut = limit;
            if (char.IsHighSurrogate(text[cut - 1]))
            {
                cut--;
            }

            text = text[..cut].TrimEnd();
        }

        return text.Length == 0 ? null : text;
    }

    /// <summary>The detail rows, in order; a fact the runtime did not send is not a row.</summary>
    public IReadOnlyList<DiscoveryFact> Rows()
    {
        var rows = new List<DiscoveryFact>();
        void Add(string label, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                rows.Add(new DiscoveryFact(label, value));
            }
        }

        Add("Scope", Scope);
        Add("Location", Location);
        Add("Version", Version);
        Add("Author", Author);
        if (Plugin is { } plugin)
        {
            var text = plugin.Id;
            if (!string.IsNullOrEmpty(plugin.Version))
            {
                text += " · " + plugin.Version;
            }

            if (plugin.Enabled == false)
            {
                text += " · disabled";
            }

            Add("Plugin", text);
        }

        Add("Content", ContentText());
        return rows;
    }

    private string? ContentText()
    {
        var status = ContentStatus;
        if (status is null)
        {
            return ShortHash is null ? null : "Hashed " + ShortHash;
        }

        return status.ToLowerInvariant() switch
        {
            "ok" => ShortHash is null ? "Hashed" : "Hashed " + ShortHash,
            "symlink" => "Not hashed: symlink",
            "too_large" => "Not hashed: too large",
            "unreadable" => "Not hashed: unreadable",
            _ => status,
        };
    }
}
