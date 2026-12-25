using System.Collections.Specialized;
using System.ComponentModel;
using DefenseClaw.App.Services.Settings;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// The Overview's four collapsible sections (CUST-474), as Mac 1.1.40 draws them under the live cards: Activity (open at first), then Health
/// Checks and Discovered Agents, Configuration and Observability (closed at first). Each remembers being opened or closed in the app's settings
/// store under the Mac's storage key, so it stays as it was left across navigation and a restart.
/// <para>
/// A closed section never hides something urgent: the attention list and the pending-restart row are above every section, the two error bars
/// (event history failing, doctor results unreadable) are drawn outside the collapsible part, and the header counts the warnings drawn inside it.
/// The counts are derived from rows the panel already holds: no read of their own.
/// </para>
/// </summary>
public sealed partial class OverviewPanelViewModel
{
    internal const string ActivitySectionKey = "overview.section.activity";
    internal const string HealthSectionKey = "overview.section.doctor";
    internal const string ConfigurationSectionKey = "overview.section.configuration";
    internal const string ObservabilitySectionKey = "overview.section.observability";

    /// <summary>The tone keys a row is drawn in when it is a warning or worse.</summary>
    private static readonly HashSet<string> WarningTones = new(StringComparer.Ordinal) { "Warn", "Bad", "High", "Critical", "Error" };

    private OverviewSection? _activitySection;
    private OverviewSection? _healthSection;
    private OverviewSection? _configurationSection;
    private OverviewSection? _observabilitySection;
    private bool _sectionsWired;

    /// <summary>The Activity card's summary when the audit counts could not be read.</summary>
    internal const string AuditCountsUnavailable = "Audit counts unavailable";

    // What the doctor tiles count (failed and warned, less results live health contradicts), and whether the agents read failed: set by the
    // code that draws them, read by the section counts.
    private int _doctorFailedCount;
    private int _doctorWarnedCount;
    private bool _agentsReadFailed;

    /// <summary>Activity: last 24 h. Open until the operator closes it.</summary>
    public OverviewSection ActivitySection => _activitySection ??= NewSection(ActivitySectionKey, "Activity", expanded: true);

    /// <summary>Doctor, the discovered AI agents and AI BOM coverage. Closed until opened.</summary>
    public OverviewSection HealthSection => _healthSection ??= NewSection(HealthSectionKey, "Health checks and discovered agents", expanded: false);

    /// <summary>Configuration, effective policy, admission overrides and operator lists. Closed until opened.</summary>
    public OverviewSection ConfigurationSection => _configurationSection ??= NewSection(ConfigurationSectionKey, "Configuration", expanded: false);

    /// <summary>Observability destinations and local storage. Closed until opened.</summary>
    public OverviewSection ObservabilitySection => _observabilitySection ??= NewSection(ObservabilitySectionKey, "Observability", expanded: false);

    /// <summary>The four sections in page order.</summary>
    internal IReadOnlyList<OverviewSection> Sections => new[] { ActivitySection, HealthSection, ConfigurationSection, ObservabilitySection };

    /// <summary>Builds the four from the saved state and counts once; called by the constructor.</summary>
    private void InitSections()
    {
        _ = Sections;
        RecountSectionWarnings();
    }

    private OverviewSection NewSection(string key, string title, bool expanded)
    {
        WireSections();
        var open = Services.Settings.Current.Disclosure.IsExpanded(key, expanded);
        return new OverviewSection(key, title, open, SaveSection);
    }

    private void SaveSection(string key, bool expanded) =>
        _ = Services.Settings.Update(s => s with { Disclosure = s.Disclosure.With(key, expanded) });

    /// <summary>Recounts the warnings whenever a row collection or a flag behind one changes. Once per view-model; it lives as long as the panel.</summary>
    private void WireSections()
    {
        if (_sectionsWired)
        {
            return;
        }

        _sectionsWired = true;
        PropertyChanged += OnPropertyChangedForSections;
        foreach (var collection in new INotifyCollectionChanged[]
                 {
                     ConfigurationRows, EffectivePolicyRows, AdmissionOverrideRows, OperatorListRows, ObservabilityRows, DoctorChecks, BomCoverageRows,
                 })
        {
            collection.CollectionChanged += OnCollectionChangedForSections;
        }
    }

    private void OnPropertyChangedForSections(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or
            nameof(AuditSummary) or
            nameof(DoctorIsStale) or
            nameof(DoctorHasReadError) or
            nameof(DoctorHasData) or
            nameof(DoctorSummary) or
            nameof(AgentsNote) or
            nameof(EffectivePolicyState) or
            nameof(HasEventHistoryFailure) or
            nameof(LocalStorageToneKey))
        {
            RecountSectionWarnings();
        }
    }

    private void OnCollectionChangedForSections(object? sender, NotifyCollectionChangedEventArgs e) => RecountSectionWarnings();

    /// <summary>The warnings each section's content draws now. Cheap: a few dozen rows at most.</summary>
    internal void RecountSectionWarnings()
    {
        if (_activitySection is null || _healthSection is null || _configurationSection is null || _observabilitySection is null)
        {
            return;
        }

        // A read that failed is a warning too; an explanatory note ("No AI usage detected yet", "and 3 more") is not.
        _activitySection.WarningCount = string.Equals(AuditSummary, AuditCountsUnavailable, StringComparison.Ordinal) ? 1 : 0;

        // Every failed and warned check, as the tiles count them: the list below them stops at MaxDoctorProblemsShown.
        _healthSection.WarningCount =
            _doctorFailedCount + _doctorWarnedCount +
            (DoctorIsStale ? 1 : 0) +
            (DoctorHasReadError ? 1 : 0) +
            (_agentsReadFailed && AgentsNote.Length > 0 ? 1 : 0) +
            BomCoverageRows.Count(static r => IsWarning(r.NoteKey));

        // All the settings, not only the four on screen before "Show more".
        _configurationSection.WarningCount =
            (_statusProblem is { Length: > 0 } ? 1 : 0) +
            (EffectivePolicyState == EffectivePolicyCardState.Error ? 1 : 0) +
            _allConfigurationRows.Count(static r => IsWarning(r.ToneKey)) +
            EffectivePolicyRows.Count(static r => IsWarning(r.ToneKey)) +
            AdmissionOverrideRows.Count(static r => IsWarning(r.ToneKey)) +
            OperatorListRows.Count(static r => IsWarning(r.ToneKey));

        // What is failing, not what is explained: the plan note (a plan this runtime cannot compile) and the Agent360 route note are not counted.
        _observabilitySection.WarningCount =
            (HasEventHistoryFailure ? 1 : 0) +
            (IsWarning(LocalStorageToneKey) ? 1 : 0) +
            ObservabilityRows.Count(static r => IsWarning(r.StateKey) || IsWarning(r.LastResultKey));
    }

    private static bool IsWarning(string? tone) => tone is not null && WarningTones.Contains(tone);

    /// <summary>The palette's "Run doctor" opens the section that holds the button before the view focuses it.</summary>
    private void OpenHealthSectionForFocus() => HealthSection.IsExpanded = true;
}
