using System.IO;
using System.Text.Json.Nodes;
using DefenseClaw.App.Services.Settings;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;

namespace DefenseClaw.App.Tests.Settings;

/// <summary>The settings store's <c>disclosure</c> section (CUST-474 review): the entry cap never evicts a section the app uses, and a value that is not an object reads as defaults.</summary>
public sealed class DisclosureSettingsTests
{
    [Fact]
    public void The_cap_keeps_the_apps_own_section_keys_ahead_of_unknown_ones()
    {
        // Forty unknown keys that sort before every real one ("a..." < "overview...").
        var entries = Enumerable.Range(0, 40).Select(i => new KeyValuePair<string, bool>($"aaa.synthetic.{i:D2}", true)).ToList();
        entries.Add(new("overview.section.observability", true));
        entries.Add(new("overview.section.doctor", true));

        var settings = new DisclosureSettings { Expanded = entries.ToDictionary(p => p.Key, p => p.Value) };

        Assert.Equal(DisclosureSettings.MaxEntries, settings.Expanded.Count);
        Assert.True(settings.IsExpanded("overview.section.observability", false));
        Assert.True(settings.IsExpanded("overview.section.doctor", false));
    }

    [Fact]
    public void The_known_keys_are_the_overviews_section_keys()
    {
        Assert.Equal(
            new[] { OverviewPanelViewModel.ActivitySectionKey, OverviewPanelViewModel.HealthSectionKey, OverviewPanelViewModel.ConfigurationSectionKey, OverviewPanelViewModel.ObservabilitySectionKey }.Order(StringComparer.Ordinal),
            DisclosureSettings.KnownKeys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("[true,false]")]
    [InlineData("\"open\"")]
    [InlineData("7")]
    [InlineData("null")]
    public void A_disclosure_value_that_is_not_an_object_reads_as_defaults_and_a_save_replaces_it(string value)
    {
        using var temp = new TempDirectory();
        var path = temp.File("settings.json");
        File.WriteAllText(path, "{\"schemaVersion\":1,\"disclosure\":" + value + "}");

        var store = AppSettingsStore.OpenFresh(path);
        Assert.Empty(store.Current.Disclosure.Expanded);
        Assert.True(store.Current.Disclosure.IsExpanded("overview.section.activity", true));

        Assert.True(store.Update(s => s with { Disclosure = s.Disclosure.With("overview.section.doctor", true) }));
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.True((bool)root["disclosure"]!["overview.section.doctor"]!);
    }

    [Fact]
    public void A_corrupt_settings_file_reads_as_defaults()
    {
        using var temp = new TempDirectory();
        var path = temp.File("settings.json");
        File.WriteAllText(path, "{\"disclosure\":{\"overview.section.doctor\":tru");

        Assert.Empty(AppSettingsStore.OpenFresh(path).Current.Disclosure.Expanded);
    }
}
