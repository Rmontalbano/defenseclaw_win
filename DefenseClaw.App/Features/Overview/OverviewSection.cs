using CommunityToolkit.Mvvm.ComponentModel;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// One collapsible section of the Overview (CUST-474; the Mac's <c>DCDisclosureSection</c>): a title, whether it is open, and how many of the
/// warnings drawn inside it there are, so a closed section still says it holds one. Opening or closing it is saved through
/// <paramref name="save"/> (the app's settings store), so it stays as it was left across navigation and a restart.
/// </summary>
public sealed partial class OverviewSection : ObservableObject
{
    private readonly Action<string, bool> _save;

    internal OverviewSection(string key, string title, bool expanded, Action<string, bool> save)
    {
        Key = key;
        Title = title;
        _isExpanded = expanded;
        _save = save;
    }

    /// <summary>The settings key, the Mac's storage key: <c>overview.section.doctor</c>.</summary>
    public string Key { get; }

    /// <summary>The header: "Configuration".</summary>
    public string Title { get; }

    /// <summary>True while the section's content is shown. Bound two-way to the header's toggle; every change is saved.</summary>
    [ObservableProperty]
    private bool _isExpanded;

    /// <summary>How many warnings the section's content draws right now (a failing doctor check, a drifted setting, a failing destination).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarnings))]
    [NotifyPropertyChangedFor(nameof(WarningText))]
    private int _warningCount;

    /// <summary>True while <see cref="WarningCount"/> is above zero: the header shows its badge.</summary>
    public bool HasWarnings => WarningCount > 0;

    /// <summary>"1 warning", "3 warnings"; empty when there are none.</summary>
    public string WarningText => WarningCount switch
    {
        <= 0 => string.Empty,
        1 => "1 warning",
        _ => $"{WarningCount.ToString(System.Globalization.CultureInfo.CurrentCulture)} warnings",
    };

    /// <summary>What a screen reader hears on the header's toggle: the title, then the warnings when there are some.</summary>
    public string AutomationName => HasWarnings ? $"{Title}, {WarningText}" : Title;

    partial void OnIsExpandedChanged(bool value) => _save(Key, value);

    partial void OnWarningCountChanged(int value) => OnPropertyChanged(nameof(AutomationName));

    public override string ToString() => AutomationName;
}
