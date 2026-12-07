using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DefenseClaw.Core.Runtime;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// AI Discovery's third view, Skills (the Mac 1.1.40 <c>DiscoveredSkillsView</c>): a read-only table of the skill folders and plugin
/// skills the signals already carry as <c>skill_entry</c> evidence, with an inspector.
/// <para>
/// <b>Read only.</b> Discovery is not management authority: the view has no block, quarantine, delete or install action, opens no SKILL.md
/// and turns no setting on. Choosing it starts no scan and makes no request; it lists what the last read of the files found.
/// </para>
/// <para>
/// <b>What can be missing.</b> The view says apart: no source to read (unavailable), a scan that listed no skill (empty), a search that hides
/// every row (no match), rows the runtime sent no metadata for, and signals the runtime marked partial (incomplete coverage). Skill metadata
/// (scope, hashes, plugin, claims) comes from runtime 1.0.11, the release whose config has <c>ai_discovery.include_skill_content_hashes</c>
/// (<see cref="RuntimeCapability.Config1011Keys"/>); an older runtime gets a line saying so.
/// </para>
/// </summary>
public sealed partial class AiDiscoveryPanelViewModel
{
    public const string SkillsViewKey = "skills";

    private readonly List<DiscoverySkillRow> _allSkills = new();

    /// <summary>The signals came from <c>inventory.db</c>, which keeps no coverage flag.</summary>
    private bool _signalsFromInventory;

    /// <summary>The signal source exists but could not be read.</summary>
    private bool _signalSourceFaulted;

    [ObservableProperty]
    private int _skillCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSkillSelection), nameof(HasInspectorSelection))]
    private DiscoverySkillRow? _selectedSkill;

    /// <summary>The Skills view has nothing to list at all (see <see cref="EmptyTitle"/> for why).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmpty))]
    private bool _hasNoSkills;

    /// <summary>The Skills view is on screen and at least one skill passes the search: the table is shown.</summary>
    [ObservableProperty]
    private bool _showSkillTable;

    /// <summary>"12 of 40".</summary>
    [ObservableProperty]
    private string _skillCaption = string.Empty;

    /// <summary>The runtime is older than 1.0.11 and reports no skill metadata; empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSkillLimitNote))]
    private string _skillLimitNote = string.Empty;

    /// <summary>"No metadata for 3 skills. ..." - empty when every row has metadata, or when the runtime is too old to send any.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSkillMetadataNote))]
    private string _skillMetadataNote = string.Empty;

    /// <summary>The runtime marked skill signals partial, or the source cannot say; empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSkillCoverageNote))]
    private string _skillCoverageNote = string.Empty;

    public bool IsSkillsView => ActiveView == SkillsViewKey;

    public bool HasSkillSelection => SelectedSkill is not null;

    /// <summary>A model or a skill is selected: the page makes room for its inspector.</summary>
    public bool HasInspectorSelection => HasModelSelection || HasSkillSelection;

    public bool HasSkillLimitNote => SkillLimitNote.Length > 0;

    public bool HasSkillMetadataNote => SkillMetadataNote.Length > 0;

    public bool HasSkillCoverageNote => SkillCoverageNote.Length > 0;

    public ICollectionView SkillsView { get; private set; } = null!;

    /// <summary>Closes the skill inspector (its X, Esc).</summary>
    [RelayCommand]
    private void ClearSkillSelection() => SelectedSkill = null;

    private void InitializeSkills()
    {
        SkillsView = CollectionViewSource.GetDefaultView(_allSkills);
        SkillsView.Filter = obj => obj is DiscoverySkillRow row && row.Matches(SearchText);
    }

    /// <summary>Notes where the signals came from, for the coverage line: <c>inventory.db</c> keeps no coverage flag.</summary>
    private void NoteSkillSource(DiscoverySourceInfo source)
    {
        _signalsFromInventory = source.Label.StartsWith("Signal cache: inventory.db", StringComparison.Ordinal);
        _signalSourceFaulted = source.Faulted && !source.Available;
    }

    /// <summary>
    /// Replaces the skill rows with those of <paramref name="signals"/>. The selected skill stays selected when its identity is still there
    /// and it still passes the search.
    /// </summary>
    internal void SetSkills(IReadOnlyList<DiscoverySignalRecord> signals)
    {
        ArgumentNullException.ThrowIfNull(signals);

        var selectedKey = SelectedSkill?.Key;
        _allSkills.Clear();
        _allSkills.AddRange(DiscoverySkillInventory.Rows(signals));
        SkillCount = _allSkills.Count;

        var known = Services.Runtime.Capabilities;
        var withMetadata = known.Has(RuntimeCapability.Config1011Keys);
        SkillLimitNote = known.IsKnown && !withMetadata
            ? "This runtime does not report skill metadata. Scope, hashes and plugin need runtime 1.0.11."
            : string.Empty;

        var bare = _allSkills.Count(static row => !row.HasMetadata);
        SkillMetadataNote = bare == 0 || SkillLimitNote.Length > 0
            ? string.Empty
            : $"No metadata for {Plural(bare, "skill")}. The runtime did not report scope, hashes or plugin for {(bare == 1 ? "it" : "them")}.";

        SkillCoverageNote = DiscoverySkillInventory.CoverageNote(signals)
            ?? (_signalsFromInventory && _allSkills.Count > 0 ? "Read from inventory.db, which does not record whether skill coverage was complete." : string.Empty);

        RefreshSkills();

        var restored = selectedKey is null ? null : _allSkills.FirstOrDefault(row => row.Key == selectedKey);
        SelectedSkill = restored is not null && restored.Matches(SearchText) ? restored : null;
        UpdateEmptyState();
    }

    /// <summary>Applies the search to the skill rows and re-words the count.</summary>
    private void RefreshSkills()
    {
        SkillsView.Refresh();
        var shown = SkillsView.Cast<DiscoverySkillRow>().Count();
        SkillCaption = $"{shown.ToString(CultureInfo.InvariantCulture)} of {_allSkills.Count.ToString(CultureInfo.InvariantCulture)}";

        if (SelectedSkill is { } selected && !selected.Matches(SearchText))
        {
            SelectedSkill = null;
        }
    }

    /// <summary>Why the Skills view shows nothing: unavailable, off, no result yet, an incomplete scan that listed none, none found, or no match.</summary>
    private void UpdateSkillsEmptyState()
    {
        if (_allSkills.Count == 0)
        {
            HasNoSkills = true;
            if (_signalSourceFaulted)
            {
                (EmptyTitle, EmptyDetail) = ("Skill inventory unavailable", "The discovery files could not be read. Refresh to retry.");
            }
            else if (HasSkillCoverageNote)
            {
                (EmptyTitle, EmptyDetail) = ("No complete skill list", "The latest scan could not read every skill folder. The note above says why.");
            }
            else
            {
                (EmptyTitle, EmptyDetail) = NothingFound("No skills found", "The latest scan reported no skill folders or plugin skills.");
            }
        }
        else if (!SkillsView.Cast<object>().Any())
        {
            ShowNoMatch = true;
            NoMatchTitle = "No skill matches the search";
            NoMatchDetail = "Clear or change the search text above.";
        }
        else
        {
            ShowSkillTable = true;
        }
    }
}
