using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.App.Views.Controls;
using DefenseClaw.App.Views.Panels;
using TextBlock = System.Windows.Controls.TextBlock;

namespace DefenseClaw.App.Tests.Discovery;

/// <summary>
/// The Skills view of AI Discovery (Mac 1.1.40, CUST-475): rows built from the <c>skill_entry</c> evidence the signals carry, read only, with
/// the runtime's claims labelled unverified and a missing hash shown as missing. Invented values throughout; the shapes are those of
/// runtime 1.0.11 (<c>internal/inventory/ai_skill_facts.go</c>, <c>ai_plugin_skills.go</c>, <c>AISignal</c> in <c>ai_discovery.go</c>).
/// </summary>
[Collection(UiCollection.Name)]
public sealed class AiDiscoverySkillsTests
{
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string ManifestDigest = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    /// <summary>A 1.0.11 skill entry with every fact, from a plugin that is turned off.</summary>
    private static string PluginEntry(string name = "pr-review", string pathHash = "ph-1") => $$"""
        { "type": "skill_entry", "basename": "{{name}}", "path_hash": "{{pathHash}}", "origin": "user",
          "raw_path": "/home/example/secret-place/{{name}}",
          "skill": { "content_hash": "sha256:{{Digest}}", "content_status": "ok", "scope": "plugin",
            "location": "~/.example/plugins/pr-tools/skills/{{name}}", "author": "Example Author", "description": "Reviews a pull request.",
            "version": "1.2.0", "manifest_hash": "sha256:{{ManifestDigest}}", "manifest_size": 812,
            "plugin": { "id": "pr-tools@example-market", "version": "0.4.1", "author": "Example Publisher", "enabled": false } } }
        """;

    private static string Signal(string id, string product, string evidence, string extra = "", string detector = "skill") => $$"""
        "{{id}}": { "signal_id": "{{id}}", "signature_id": "{{id}}", "vendor": "Example", "product": "{{product}}", "category": "skill",
          "detector": "{{detector}}", "state": "seen", "confidence": 0.9, "first_seen": "2026-12-01T10:00:00Z", "last_seen": "2026-12-06T10:00:00Z",
          "supported_connector": "examplecli" {{extra}}, "evidence": [ {{evidence}} ] }
        """;

    private static string State(params string[] signals) =>
        "{ \"version\": 2, \"updated_at\": \"2026-12-06T10:00:00Z\", \"signals\": { " + string.Join(", ", signals) + " } }";

    private static IReadOnlyList<DiscoverySignalRecord> Parse(string state)
    {
        using var document = JsonDocument.Parse(state);
        return document.RootElement.GetProperty("signals").EnumerateObject().Select(p => DiscoverySignalParser.FromState(p.Value)).ToList();
    }

    private static DiscoveryScene Scene(string? state, string? runtime = InventoryRuntimeVersion, Action<TempDirectory>? seed = null) =>
        DiscoveryScene.Open(
            null,
            DiscoveryScene.DiscoveryOn,
            temp =>
            {
                if (state is not null)
                {
                    _ = temp.WriteFile("ai_discovery_state.json", state);
                }

                seed?.Invoke(temp);
            },
            runtime);

    private const string InventoryRuntimeVersion = DefenseClaw.App.Tests.Audit.InventoryRuntime.WithRecords;

    private static string Fact(DiscoverySkillRow row, string label) => row.Details.Single(f => f.Label == label).Value;

    // ---- rows --------------------------------------------------------------------------------------------------

    [Fact]
    public void A_full_entry_shows_its_hashes_manifest_and_plugin_and_labels_the_claims_unverified()
    {
        var row = Assert.Single(DiscoverySkillInventory.Rows(Parse(State(Signal("s1", "Example CLI", PluginEntry())))));

        Assert.Equal(("pr-review", "Example CLI", "plugin", "Hashed", "1.2.0", "pr-tools@example-market", "seen"),
            (row.Name, row.Product, row.ScopeDisplay, row.ContentDisplay, row.VersionDisplay, row.PluginDisplay, row.StateText));
        Assert.Equal("examplecli", Fact(row, "Connector"));
        Assert.Equal("user", Fact(row, "Origin"));
        Assert.Equal("~/.example/plugins/pr-tools/skills/pr-review", Fact(row, "Location"));
        Assert.Equal("sha256:" + Digest, Fact(row, "Content hash"));
        Assert.Equal("sha256:" + ManifestDigest, Fact(row, "Manifest hash"));
        Assert.Equal("812 bytes", Fact(row, "Manifest size"));
        Assert.Equal("Example Author", Fact(row, "Author (unverified)"));
        Assert.Equal("1.2.0", Fact(row, "Version (unverified)"));
        Assert.Equal("Reviews a pull request.", Fact(row, "Description (unverified)"));
        Assert.Equal("pr-tools@example-market", Fact(row, "Plugin"));
        Assert.Equal("0.4.1", Fact(row, "Plugin version"));
        Assert.Equal("Example Publisher", Fact(row, "Plugin author (unverified)"));
        Assert.Equal("No", Fact(row, "Plugin enabled"));

        // No claim appears under a label that does not say it is unverified.
        Assert.DoesNotContain(row.Details, f => f.Label is "Author" or "Version" or "Description");

        // raw_path never reaches the row, its facts, its search text or a screen reader.
        var everything = string.Join('\n', row.Details.Select(f => f.ToString())) + row + row.Summary;
        Assert.DoesNotContain("secret-place", everything, StringComparison.Ordinal);
        Assert.False(row.Matches("secret-place"));
    }

    [Fact]
    public void The_same_skill_name_in_two_products_is_two_rows_and_the_same_evidence_twice_is_one()
    {
        var signals = Parse(State(
            Signal("s1", "Example CLI", PluginEntry() + ", " + PluginEntry()),
            Signal("s2", "Other Agent", PluginEntry())));

        var rows = DiscoverySkillInventory.Rows(signals);

        Assert.Equal(new[] { "Example CLI", "Other Agent" }, rows.Select(r => r.Product).ToArray());
        Assert.All(rows, r => Assert.Equal("pr-review", r.Name));
        Assert.NotEqual(rows[0].Key, rows[1].Key);

        // The same folder in another place (a different path hash) is a separate observation too.
        var twoPlaces = DiscoverySkillInventory.Rows(Parse(State(Signal("s1", "Example CLI", PluginEntry() + ", " + PluginEntry(pathHash: "ph-2")))));
        Assert.Equal(2, twoPlaces.Count);
    }

    [Theory]
    [InlineData("unreadable", "Not hashed: unreadable")]
    [InlineData("too_large", "Not hashed: too large")]
    [InlineData("symlink", "Not hashed: symlink")]
    public void An_unhashed_folder_says_why_and_its_hashes_are_missing_never_safe(string status, string content)
    {
        var entry = "{ \"type\": \"skill_entry\", \"basename\": \"broken\", \"skill\": { \"content_status\": \"" + status + "\", \"scope\": \"user\" } }";
        var row = Assert.Single(DiscoverySkillInventory.Rows(Parse(State(Signal("s1", "Example CLI", entry)))));

        Assert.Equal(content, row.ContentDisplay);
        Assert.Equal(DiscoverySkillRow.Missing, Fact(row, "Content hash"));
        Assert.Equal(DiscoverySkillRow.Missing, Fact(row, "Manifest hash"));
        Assert.DoesNotContain(row.Details, f => f.Label == "Manifest size");
        var words = string.Join(' ', row.Details.Select(f => f.Value)) + row.ContentDisplay;
        Assert.DoesNotContain("safe", words, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("verified", words, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("bad hash")]
    [InlineData("sha256:feedface")]
    [InlineData("md5:0123456789abcdef0123456789abcdef")]
    public void A_hash_of_another_shape_is_missing(string hash)
    {
        var entry = "{ \"type\": \"skill_entry\", \"basename\": \"x\", \"skill\": { \"content_status\": \"ok\", \"content_hash\": \"" + hash
            + "\", \"manifest_hash\": \"" + hash + "\" } }";
        var row = Assert.Single(DiscoverySkillInventory.Rows(Parse(State(Signal("s1", "Example CLI", entry)))));

        Assert.Equal(DiscoverySkillRow.Missing, Fact(row, "Content hash"));
        Assert.Equal(DiscoverySkillRow.Missing, Fact(row, "Manifest hash"));
    }

    [Fact]
    public void A_bare_digest_is_taken_as_sha256()
    {
        var entry = "{ \"type\": \"skill_entry\", \"basename\": \"x\", \"skill\": { \"content_status\": \"ok\", \"content_hash\": \"" + Digest.ToUpperInvariant() + "\" } }";
        var row = Assert.Single(DiscoverySkillInventory.Rows(Parse(State(Signal("s1", "Example CLI", entry)))));

        Assert.Equal("sha256:" + Digest, Fact(row, "Content hash"));
    }

    [Fact]
    public void An_entry_from_an_older_runtime_is_listed_with_its_metadata_not_reported()
    {
        // 1.0.10 writes skill_entry evidence with a name, origin and path hash, and no skill object.
        var entry = "{ \"type\": \"skill_entry\", \"basename\": \"legacy\", \"path_hash\": \"ph-9\", \"bundled\": true, \"origin\": \"bundled\" }";
        var row = Assert.Single(DiscoverySkillInventory.Rows(Parse(State(Signal("s1", "Example CLI", entry)))));

        Assert.False(row.HasMetadata);
        Assert.Equal(DiscoverySkillRow.NotReported, row.ScopeDisplay);
        Assert.Equal(DiscoverySkillRow.NotReported, row.ContentDisplay);
        Assert.Equal(DiscoverySkillRow.NotReported, Fact(row, "Content hash"));
        Assert.Equal("bundled", Fact(row, "Origin"));
        Assert.Equal("—", row.PluginDisplay);
        Assert.DoesNotContain(row.Details, f => f.Label.StartsWith("Plugin", StringComparison.Ordinal));
    }

    [Fact]
    public void A_plugin_without_an_enabled_flag_is_unknown_and_an_enabled_one_is_yes()
    {
        var unmarked = "{ \"type\": \"skill_entry\", \"basename\": \"a\", \"skill\": { \"scope\": \"plugin\", \"plugin\": { \"id\": \"a@m\" } } }";
        var enabled = "{ \"type\": \"skill_entry\", \"basename\": \"b\", \"skill\": { \"scope\": \"plugin\", \"plugin\": { \"id\": \"b@m\", \"enabled\": true } } }";
        var rows = DiscoverySkillInventory.Rows(Parse(State(Signal("s1", "Example CLI", unmarked + ", " + enabled))));

        Assert.Equal("Unknown", Fact(rows[0], "Plugin enabled"));
        Assert.Equal("Yes", Fact(rows[1], "Plugin enabled"));
    }

    [Theory]
    [InlineData("project", "~/work/repo/.claude/skills/x", "Not sent for project skills")]
    [InlineData("user", "~/../other/skills/x", null)]
    [InlineData("user", "/home/example/skills/x", null)]
    public void A_location_is_shown_only_when_it_is_home_relative_and_not_a_project_skill(string scope, string location, string? shown)
    {
        var entry = "{ \"type\": \"skill_entry\", \"basename\": \"x\", \"skill\": { \"scope\": \"" + scope + "\", \"location\": \"" + location + "\" } }";
        var row = Assert.Single(DiscoverySkillInventory.Rows(Parse(State(Signal("s1", "Example CLI", entry)))));

        Assert.Equal(shown, row.Details.SingleOrDefault(f => f.Label == "Location")?.Value);
        Assert.DoesNotContain(row.Details, f => f.Value.Contains(location, StringComparison.Ordinal));
    }

    [Fact]
    public void Runtime_text_is_redacted_and_bounded()
    {
        var entry = "{ \"type\": \"skill_entry\", \"basename\": \"" + new string('n', 400) + "\", \"skill\": { \"scope\": \"user\", "
            + "\"description\": \"Set api_key=sk-exampleexampleexample1234 first.\", \"author\": \"token=abcdef123456\" } }";
        var row = Assert.Single(DiscoverySkillInventory.Rows(Parse(State(Signal("s1", "Example CLI", entry)))));

        Assert.Equal(256, row.Name.Length);
        Assert.DoesNotContain("sk-example", Fact(row, "Description (unverified)"), StringComparison.Ordinal);
        Assert.DoesNotContain("abcdef123456", Fact(row, "Author (unverified)"), StringComparison.Ordinal);
    }

    [Fact]
    public void Only_named_skill_entries_are_rows_and_malformed_members_do_not_drop_valid_ones()
    {
        var entries = "\"bad\", { \"type\": \"skill\" }, { \"type\": \"skill_entry\" }, { \"type\": \"model_file\", \"basename\": \"m.gguf\" },"
            + " { \"type\": \"skill_entry\", \"basename\": \"valid\", \"skill\": \"bad\" }";
        var row = Assert.Single(DiscoverySkillInventory.Rows(Parse(State(Signal("s1", "Example CLI", entries)))));

        Assert.Equal("valid", row.Name);
        Assert.False(row.HasMetadata);
    }

    [Fact]
    public void Search_reaches_the_claims_the_plugin_and_the_hash()
    {
        var row = Assert.Single(DiscoverySkillInventory.Rows(Parse(State(Signal("s1", "Example CLI", PluginEntry())))));

        Assert.True(row.Matches("example publisher"));
        Assert.True(row.Matches("pr-tools@"));
        Assert.True(row.Matches(Digest[..16]));
        Assert.True(row.Matches("examplecli"));
        Assert.False(row.Matches("nothing-like-this"));
    }

    [Fact]
    public void Partial_coverage_is_reported_with_its_reasons_even_when_no_skill_is_listed()
    {
        var signals = Parse(State(
            Signal("s1", "Example CLI", PluginEntry(), ", \"partial\": true, \"coverage_reason\": \"cap_exceeded\""),
            Signal("s2", "Other Agent", string.Empty, ", \"partial\": true, \"coverage_reason\": \"permission_denied\""),
            Signal("s3", "Not A Skill", string.Empty, ", \"partial\": true, \"coverage_reason\": \"parse_error\"", detector: "mcp")));

        Assert.Equal("Skill inventory is incomplete for 2 signals: cap_exceeded, permission_denied.", DiscoverySkillInventory.CoverageNote(signals));
        Assert.Equal("Incomplete: cap_exceeded", Fact(DiscoverySkillInventory.Rows(signals).Single(), "Coverage"));
        Assert.Null(DiscoverySkillInventory.CoverageNote(Parse(State(Signal("s1", "Example CLI", PluginEntry())))));
    }

    // ---- the panel ---------------------------------------------------------------------------------------------

    [Fact]
    public void On_the_owners_shape_the_view_lists_the_skills_with_no_note_and_choosing_it_starts_nothing()
    {
        using var scene = Scene(State(Signal("s1", "Example CLI", PluginEntry() + ", " + PluginEntry("lint", "ph-2"))));

        scene.OnUi(() =>
        {
            var vm = scene.ViewModel;
            Assert.Equal(2, vm.SkillCount);
            vm.ActiveView = AiDiscoveryPanelViewModel.SkillsViewKey;

            Assert.True(vm.IsSkillsView);
            Assert.True(vm.ShowSkillTable);
            Assert.False(vm.ShowEmpty);
            Assert.Equal("2 of 2", vm.SkillCaption);
            Assert.False(vm.HasSkillLimitNote);
            Assert.False(vm.HasSkillMetadataNote);
            Assert.False(vm.HasSkillCoverageNote);

            // No scan, no review, no change: the view only lists what the read found.
            Assert.False(vm.Review.IsOpen);
            Assert.False(vm.IsRunningDiscover);
            Assert.False(vm.IsLoading);
        });
    }

    [Fact]
    public void A_selected_skill_survives_a_refresh_while_it_is_there_and_closes_when_it_is_gone()
    {
        using var scene = Scene(State(Signal("s1", "Example CLI", PluginEntry() + ", " + PluginEntry("lint", "ph-2"))));

        scene.OnUi(() =>
        {
            scene.ViewModel.ActiveView = AiDiscoveryPanelViewModel.SkillsViewKey;
            scene.ViewModel.SelectedSkill = scene.ViewModel.SkillsView.Cast<DiscoverySkillRow>().Single(r => r.Name == "pr-review");
        });

        scene.Reload();
        scene.OnUi(() =>
        {
            Assert.Equal("pr-review", scene.ViewModel.SelectedSkill?.Name);
            Assert.True(scene.ViewModel.HasInspectorSelection);
        });

        _ = scene.Temp.WriteFile("ai_discovery_state.json", State(Signal("s1", "Example CLI", PluginEntry("lint", "ph-2"))));
        scene.Reload();
        scene.OnUi(() =>
        {
            Assert.Null(scene.ViewModel.SelectedSkill);
            Assert.Equal(1, scene.ViewModel.SkillCount);
        });
    }

    [Fact]
    public void An_older_runtime_says_it_reports_no_skill_metadata()
    {
        var entry = "{ \"type\": \"skill_entry\", \"basename\": \"legacy\", \"path_hash\": \"ph-9\", \"origin\": \"user\" }";
        using var older = Scene(State(Signal("s1", "Example CLI", entry)), DefenseClaw.App.Tests.Audit.InventoryRuntime.Before);
        using var current = Scene(State(Signal("s1", "Example CLI", entry)));
        using var unknown = Scene(State(Signal("s1", "Example CLI", entry)), runtime: null);

        Assert.Equal("This runtime does not report skill metadata. Scope, hashes and plugin need runtime 1.0.11.", older.OnUi(() => older.ViewModel.SkillLimitNote));
        Assert.False(older.OnUi(() => older.ViewModel.HasSkillMetadataNote));

        Assert.False(current.OnUi(() => current.ViewModel.HasSkillLimitNote));
        Assert.Equal("No metadata for 1 skill. The runtime did not report scope, hashes or plugin for it.", current.OnUi(() => current.ViewModel.SkillMetadataNote));

        // An unknown runtime is not called old.
        Assert.False(unknown.OnUi(() => unknown.ViewModel.HasSkillLimitNote));
    }

    [Fact]
    public void Empty_unavailable_incomplete_and_no_match_are_told_apart()
    {
        using var none = Scene(State(Signal("s1", "Example CLI", string.Empty, detector: "process")));
        none.OnUi(() =>
        {
            none.ViewModel.ActiveView = AiDiscoveryPanelViewModel.SkillsViewKey;
            Assert.True(none.ViewModel.ShowEmpty);
            Assert.Equal("No skills found", none.ViewModel.EmptyTitle);
        });

        using var incomplete = Scene(State(Signal("s1", "Example CLI", string.Empty, ", \"partial\": true, \"coverage_reason\": \"permission_denied\"")));
        incomplete.OnUi(() =>
        {
            incomplete.ViewModel.ActiveView = AiDiscoveryPanelViewModel.SkillsViewKey;
            Assert.Equal("No complete skill list", incomplete.ViewModel.EmptyTitle);
            Assert.Equal("Skill inventory is incomplete for 1 signal: permission_denied.", incomplete.ViewModel.SkillCoverageNote);
        });

        using var unreadable = Scene("{ not json");
        unreadable.OnUi(() =>
        {
            unreadable.ViewModel.ActiveView = AiDiscoveryPanelViewModel.SkillsViewKey;
            Assert.Equal("Skill inventory unavailable", unreadable.ViewModel.EmptyTitle);
        });

        using var filtered = Scene(State(Signal("s1", "Example CLI", PluginEntry())));
        filtered.OnUi(() =>
        {
            filtered.ViewModel.ActiveView = AiDiscoveryPanelViewModel.SkillsViewKey;
            filtered.ViewModel.SearchText = "nothing-like-this";
            Assert.False(filtered.ViewModel.ShowEmpty);
            Assert.True(filtered.ViewModel.ShowNoMatch);
            Assert.Equal("No skill matches the search", filtered.ViewModel.NoMatchTitle);
            Assert.Equal("0 of 1", filtered.ViewModel.SkillCaption);
        });
    }

    [Fact]
    public void Skills_read_from_inventory_db_say_coverage_is_not_recorded()
    {
        const string row = "INSERT INTO ai_signals (scan_id, fingerprint, signal_id, signature_id, name, vendor, product, category, detector, state, confidence, last_seen, evidence_json) "
            + "VALUES ('scan-1', 'fp-skill', 'sig-skill', 'example-skill', 'example-skill', 'Example', 'Example CLI', 'skill', 'skill', 'seen', 0.9, "
            + "'2026-10-08 15:20:00 +0000 UTC', '[{\"type\":\"skill_entry\",\"basename\":\"pr-review\",\"skill\":{\"scope\":\"user\",\"content_status\":\"ok\"}}]')";
        using var scene = Scene(null, seed: temp => DiscoveryScene.WriteInventory(temp.File("inventory.db"), DiscoveryScene.InventoryOf(row)));

        scene.OnUi(() =>
        {
            Assert.Equal(1, scene.ViewModel.SkillCount);
            Assert.Equal("Read from inventory.db, which does not record whether skill coverage was complete.", scene.ViewModel.SkillCoverageNote);
            Assert.Null(scene.ViewModel.SkillsView.Cast<DiscoverySkillRow>().Single().Partial);
        });
    }

    [Fact]
    public void Products_and_models_are_unchanged_by_skill_evidence()
    {
        using var scene = DiscoveryScene.Open("ai-discovery-state.0.8.10.json", DiscoveryScene.DiscoveryOn);

        scene.OnUi(() =>
        {
            Assert.Equal(4, scene.ViewModel.ProductCount);
            Assert.Equal(3, scene.ViewModel.ModelCount);
            Assert.Equal(0, scene.ViewModel.SkillCount);
        });
    }

    // ---- the view ----------------------------------------------------------------------------------------------

    [Fact]
    public void The_skills_tab_shows_the_mac_columns_an_inspector_without_actions_and_esc_closes_it()
    {
        using var scene = Scene(State(Signal("s1", "Example CLI", PluginEntry()), Signal("s2", "Other Agent", PluginEntry())));

        scene.OnUi(() =>
        {
            var view = new AiDiscoveryPanel { DataContext = scene.ViewModel };
            using var host = new OffscreenHost(view, 980, 692);

            var switcher = VisualTree.Descendants<DcSegmented>(view).First(s => AutomationProperties.GetName(s) == "Discovery view");
            var segments = switcher.Items.OfType<DcSegment>().ToArray();
            Assert.Equal(new[] { "Products", "Models", "Skills" }, segments.Select(s => s.Content?.ToString()).ToArray());
            Assert.Equal(2, segments[2].Count);

            switcher.SelectedValue = "skills";
            host.Relayout();

            var grid = VisualTree.Descendants<System.Windows.Controls.DataGrid>(view).First(g => AutomationProperties.GetName(g) == "Discovered skills");
            Assert.True(grid.IsVisible);
            Assert.Equal(
                new[] { "Name", "Product", "Scope", "Content", "Version", "Plugin", "Discovery state" },
                grid.Columns.Select(c => c.Header?.ToString()).ToArray());
            Assert.Contains(VisualTree.Descendants<TextBlock>(view), t => t.IsVisible && t.Text.StartsWith("Author, description and version are unverified", StringComparison.Ordinal));

            scene.ViewModel.SelectedSkill = scene.ViewModel.SkillsView.Cast<DiscoverySkillRow>().First();
            host.Relayout();

            var inspector = VisualTree.Descendants<DcInspector>(view).First(i => AutomationProperties.GetName(i) == "Skill details");
            Assert.True(inspector.IsVisible);
            inspector.BeginAnimation(UIElement.OpacityProperty, null);
            inspector.Opacity = 1;
            grid.BringIntoView();
            host.Relayout();
            RenderTo.Png(host, "ai-discovery-skills-inspector");
            var texts = VisualTree.Descendants<TextBlock>(inspector).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
            Assert.Contains("Author (unverified)", texts);
            Assert.Contains("Hashes identify content. They do not certify safety.", texts);

            // Read only: the only button in the inspector is its close button, and the table has none.
            Assert.All(VisualTree.Descendants<Button>(inspector).Where(b => b.IsVisible), b => Assert.Equal("Close skill details", AutomationProperties.GetName(b)));
            Assert.DoesNotContain(VisualTree.Descendants<Button>(grid), b => b.IsVisible);

            var press = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(grid)!, 0, Key.Escape) { RoutedEvent = Keyboard.KeyDownEvent, Source = grid };
            grid.RaiseEvent(press);
            Assert.Null(scene.ViewModel.SelectedSkill);

            host.Relayout();
            grid.BringIntoView();
            host.Relayout();
            RenderTo.Png(host, "ai-discovery-skills");
        });
    }

    [Fact]
    public void The_skills_view_code_reads_no_file_and_starts_no_process()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DefenseClaw.Win.sln")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var folder = Path.Combine(root!.FullName, "DefenseClaw.App", "Features", "Discover", "AiDiscovery");
        foreach (var name in new[] { "AiDiscoverySkillRows.cs", "AiDiscoveryPanelViewModel.Skills.cs" })
        {
            var code = File.ReadAllText(Path.Combine(folder, name));
            foreach (var forbidden in new[] { "File.", "SharedFile", "Process", "Directory.", "Gateway", "Review.Open", "RunScan", "DiscoverStep" })
            {
                Assert.DoesNotContain(forbidden, code, StringComparison.Ordinal);
            }
        }
    }
}
