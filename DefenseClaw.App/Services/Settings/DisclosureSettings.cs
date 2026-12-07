namespace DefenseClaw.App.Services.Settings;

/// <summary>
/// Disclosure: which collapsible page sections the operator opened or closed (CUST-474), by a storage key such as
/// <c>overview.section.doctor</c> (the Mac's <c>DCDisclosureSection</c> keys), so a section stays as it was left across navigation and a restart.
/// A key with no entry is at the section's own default. Never a secret, a path or a name: booleans under fixed keys the app defines.
/// <para>
/// At most <see cref="MaxEntries"/> entries, keys at most <see cref="MaxKeyLength"/> long; the dictionary cleans itself on the way in, so a
/// hand-edited file cannot grow it. Equality is by content, so writing the state the store already holds is not a change.
/// </para>
/// </summary>
internal sealed record DisclosureSettings
{
    /// <summary>How many sections are remembered. The Overview has four; the rest is room for other pages.</summary>
    public const int MaxEntries = 32;

    /// <summary>The longest key kept. Real keys are under 32 characters.</summary>
    public const int MaxKeyLength = 64;

    /// <summary>The section keys this build uses (the Overview's four). Kept ahead of any other key when the cap applies.</summary>
    internal static readonly IReadOnlySet<string> KnownKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "overview.section.activity", "overview.section.doctor", "overview.section.configuration", "overview.section.observability",
    };

    private static readonly IReadOnlyDictionary<string, bool> NoEntries = new Dictionary<string, bool>(0, StringComparer.Ordinal);

    private readonly IReadOnlyDictionary<string, bool> _expanded = NoEntries;

    /// <summary>The remembered state of each section that has one: true for open.</summary>
    public IReadOnlyDictionary<string, bool> Expanded
    {
        get => _expanded;
        init => _expanded = Clean(value);
    }

    /// <summary>The remembered state of <paramref name="key"/>, or <paramref name="fallback"/> (the section's default) when there is none.</summary>
    public bool IsExpanded(string key, bool fallback) => _expanded.TryGetValue(key, out var open) ? open : fallback;

    /// <summary>These entries with <paramref name="key"/> set to <paramref name="expanded"/>; this instance when it already is.</summary>
    public DisclosureSettings With(string key, bool expanded)
    {
        if (_expanded.TryGetValue(key, out var existing) && existing == expanded)
        {
            return this;
        }

        var next = new Dictionary<string, bool>(_expanded, StringComparer.Ordinal) { [key] = expanded };
        return new DisclosureSettings { Expanded = next };
    }

    /// <summary>Record equality would compare the dictionary by reference; two settings holding the same entries are the same settings.</summary>
    public bool Equals(DisclosureSettings? other)
    {
        if (other is null || _expanded.Count != other._expanded.Count)
        {
            return false;
        }

        foreach (var (key, open) in _expanded)
        {
            if (!other._expanded.TryGetValue(key, out var theirs) || theirs != open)
            {
                return false;
            }
        }

        return true;
    }

    public override int GetHashCode()
    {
        var hash = 0;
        foreach (var (key, open) in _expanded)
        {
            hash ^= HashCode.Combine(key, open);
        }

        return hash;
    }

    internal static IReadOnlyDictionary<string, bool> Clean(IEnumerable<KeyValuePair<string, bool>>? entries)
    {
        if (entries is null)
        {
            return NoEntries;
        }

        // The app's own keys first, so a hand-edited file full of other keys cannot push a real section out of the cap.
        var cleaned = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (rawKey, open) in entries
                     .OrderBy(static pair => KnownKeys.Contains(pair.Key?.Trim() ?? string.Empty) ? 0 : 1)
                     .ThenBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            var key = rawKey?.Trim() ?? string.Empty;
            if (key.Length == 0 || key.Length > MaxKeyLength || cleaned.Count >= MaxEntries)
            {
                continue;
            }

            cleaned[key] = open;
        }

        return cleaned.Count == 0 ? NoEntries : cleaned;
    }
}
