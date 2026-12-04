using System.Text.Json;
using DefenseClaw.App.ViewModels;
using static DefenseClaw.App.Tests.Discovery.DiscoveryData;

namespace DefenseClaw.App.Tests.Discovery;

/// <summary>What a runtime 1.0.11 adds to a skill's evidence (<c>skill</c>) and how it is read and shown: tolerant, bounded, home-relative only.</summary>
public sealed class AiDiscoverySkillFactsTests
{
    private static DiscoverySignalRecord SignalOf(string evidenceItemJson)
    {
        var json = "{ \"vendor\": \"Example\", \"product\": \"Example Skill\", \"category\": \"skill\", \"detector\": \"skill_entry\", \"state\": \"seen\","
            + " \"signature_id\": \"example-skill\", \"evidence\": [ " + evidenceItemJson + " ] }";
        using var document = JsonDocument.Parse(json);
        return DiscoverySignalParser.FromState(document.RootElement);
    }

    private static DiscoverySkillFacts? SkillOf(string skillJson) =>
        SignalOf("{ \"type\": \"skill_entry\", \"basename\": \"SKILL.md\", \"skill\": " + skillJson + " }").Evidence[0].Skill;

    private static string[] Lines(DiscoverySignalRecord signal) =>
        DiscoverySignalLine.For(signal, Now, forModel: false).DetailText.Split('\n');

    private const string Full = """
        {
          "content_hash": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "content_status": "ok",
          "scope": "plugin", "location": "~/.example/skills/pr-review", "author": "Example Author", "description": "Reviews a pull request.",
          "version": "1.2.0",
          "plugin": { "id": "pr-tools@example-market", "version": "0.4.1", "author": "Example Author", "enabled": false },
          "manifest_hash": "sha256:feedface", "manifest_size": 812
        }
        """;

    [Fact]
    public void A_full_skill_object_is_read()
    {
        var skill = SkillOf(Full)!;

        Assert.Equal("ok", skill.ContentStatus);
        Assert.Equal("sha256:0123456789ab", skill.ShortHash);
        Assert.Equal("plugin", skill.Scope);
        Assert.Equal("~/.example/skills/pr-review", skill.Location);
        Assert.Equal("Example Author", skill.Author);
        Assert.Equal("Reviews a pull request.", skill.Description);
        Assert.Equal("1.2.0", skill.Version);
        Assert.Equal(new DiscoverySkillPlugin("pr-tools@example-market", "0.4.1", "Example Author", false), skill.Plugin);
    }

    [Fact]
    public void The_detail_of_a_skill_signal_lists_the_facts_in_order()
    {
        var lines = Lines(SignalOf("{ \"type\": \"skill_entry\", \"basename\": \"SKILL.md\", \"skill\": " + Full + " }"));

        Assert.Contains("Scope: plugin", lines);
        Assert.Contains("Location: ~/.example/skills/pr-review", lines);
        Assert.Contains("Version: 1.2.0", lines);
        Assert.Contains("Author: Example Author", lines);
        Assert.Contains("Plugin: pr-tools@example-market · 0.4.1 · disabled", lines);
        Assert.Contains("Content: Hashed sha256:0123456789ab", lines);
        Assert.True(Array.IndexOf(lines, "Scope: plugin") < Array.IndexOf(lines, "Content: Hashed sha256:0123456789ab"));
    }

    [Fact]
    public void A_signal_without_a_skill_object_has_the_detail_it_had_before()
    {
        var plain = SignalOf("{ \"type\": \"skill_entry\", \"basename\": \"SKILL.md\", \"quality\": 1, \"match_kind\": \"exact\" }");

        Assert.Null(plain.Evidence[0].Skill);
        var lines = Lines(plain);
        Assert.DoesNotContain(lines, static l => l.StartsWith("Scope:") || l.StartsWith("Location:") || l.StartsWith("Content:") || l.StartsWith("Plugin:"));
        Assert.Equal(new DiscoveryEvidenceItem("skill_entry", "SKILL.md", 1, "exact"), plain.Evidence[0]);
    }

    [Theory]
    [InlineData("\"text\"")]
    [InlineData("7")]
    [InlineData("[1]")]
    [InlineData("null")]
    [InlineData("{}")]
    public void A_skill_member_that_is_not_an_object_with_content_is_ignored(string skillJson)
    {
        Assert.Null(SkillOf(skillJson));
    }

    [Fact]
    public void Members_of_the_wrong_kind_are_ignored()
    {
        var skill = SkillOf("""
            { "content_status": 3, "content_hash": ["x"], "scope": true, "location": {}, "author": 1, "version": null,
              "plugin": "name@market", "description": "Kept." }
            """)!;

        Assert.Null(skill.ContentStatus);
        Assert.Null(skill.ShortHash);
        Assert.Null(skill.Scope);
        Assert.Null(skill.Location);
        Assert.Null(skill.Author);
        Assert.Null(skill.Version);
        Assert.Null(skill.Plugin);
        Assert.Equal("Kept.", skill.Description);

        var plugin = SkillOf("{ \"plugin\": { \"id\": 5, \"version\": \"1\" } }");
        Assert.Null(plugin);
        var odd = SkillOf("{ \"plugin\": { \"id\": \"a@b\", \"enabled\": \"no\" } }")!;
        Assert.Null(odd.Plugin!.Enabled);
    }

    [Fact]
    public void Long_text_is_cut_to_the_runtimes_limits_and_control_characters_are_dropped()
    {
        var skill = SkillOf("{ \"author\": \"" + new string('a', 300) + "\", \"description\": \"" + new string('d', 900) + "\", \"version\": \""
            + new string('v', 100) + "\", \"scope\": \"us\\u0007er\\n\", \"location\": \"~/" + new string('l', 700)
            + "\", \"plugin\": { \"id\": \"" + new string('p', 400) + "\", \"version\": \"" + new string('q', 90) + "\", \"author\": \"" + new string('r', 200) + "\" } }")!;

        Assert.Equal(128, skill.Author!.Length);
        Assert.Equal(512, skill.Description!.Length);
        Assert.Equal(64, skill.Version!.Length);
        Assert.Equal("user", skill.Scope);
        Assert.Equal(512, skill.Location!.Length);
        Assert.Equal(256, skill.Plugin!.Id.Length);
        Assert.Equal(64, skill.Plugin.Version!.Length);
        Assert.Equal(128, skill.Plugin.Author!.Length);
    }

    [Theory]
    [InlineData("/home/example/skills/pr-review")]
    [InlineData("C:\\\\Users\\\\example\\\\skills\\\\pr-review")]
    [InlineData("skills/pr-review")]
    public void A_location_that_is_not_home_relative_is_dropped(string location)
    {
        var skill = SkillOf("{ \"scope\": \"user\", \"location\": \"" + location + "\" }")!;

        Assert.Null(skill.Location);
        Assert.DoesNotContain(skill.Rows(), static r => r.Label == "Location");
    }

    [Fact]
    public void A_raw_path_beside_the_skill_never_surfaces()
    {
        var signal = SignalOf("{ \"type\": \"skill_entry\", \"basename\": \"SKILL.md\", \"raw_path\": \"/home/example/secret-place/SKILL.md\", \"skill\": " + Full + " }");

        Assert.DoesNotContain("secret-place", string.Join('\n', Lines(signal)));
        Assert.DoesNotContain("secret-place", signal.ToString() + signal.Evidence[0] + signal.Evidence[0].Skill);
    }

    [Fact]
    public void An_unknown_status_or_scope_is_kept_as_its_bounded_text()
    {
        var skill = SkillOf("{ \"content_status\": \"quarantined\", \"scope\": \"enterprise\" }")!;

        Assert.Equal("enterprise", skill.Scope);
        Assert.Contains(new DiscoveryFact("Scope", "enterprise"), skill.Rows());
        Assert.Contains(new DiscoveryFact("Content", "quarantined"), skill.Rows());
    }

    [Theory]
    [InlineData("symlink", "Not hashed: symlink")]
    [InlineData("too_large", "Not hashed: too large")]
    [InlineData("unreadable", "Not hashed: unreadable")]
    public void A_status_without_a_hash_says_why(string status, string expected)
    {
        var skill = SkillOf("{ \"content_status\": \"" + status + "\" }")!;

        Assert.Contains(new DiscoveryFact("Content", expected), skill.Rows());
    }

    [Fact]
    public void A_plugin_that_is_enabled_or_unmarked_shows_no_disabled_note()
    {
        var enabled = SkillOf("{ \"plugin\": { \"id\": \"a@b\", \"enabled\": true } }")!;
        var unmarked = SkillOf("{ \"plugin\": { \"id\": \"a@b\", \"version\": \"2\" } }")!;

        Assert.Contains(new DiscoveryFact("Plugin", "a@b"), enabled.Rows());
        Assert.Contains(new DiscoveryFact("Plugin", "a@b · 2"), unmarked.Rows());
    }

    [Fact]
    public void The_first_evidence_item_with_skill_facts_is_the_one_shown()
    {
        var json = "{ \"vendor\": \"Example\", \"product\": \"Example Skill\", \"detector\": \"skill_entry\", \"evidence\": ["
            + "{ \"type\": \"skill_entry\" }, { \"type\": \"skill_entry\", \"skill\": { \"scope\": \"user\" } }, { \"type\": \"skill_entry\", \"skill\": { \"scope\": \"project\" } } ] }";
        using var document = JsonDocument.Parse(json);
        var signal = DiscoverySignalParser.FromState(document.RootElement);

        Assert.Contains("Scope: user", Lines(signal));
        Assert.DoesNotContain("Scope: project", Lines(signal));
    }

    [Fact]
    public void A_database_row_reads_the_skill_object_the_same_way()
    {
        var row = new Dictionary<string, object?>
        {
            ["vendor"] = "Example",
            ["product"] = "Example Skill",
            ["evidence_json"] = "[ { \"type\": \"skill_entry\", \"skill\": { \"scope\": \"bundled\", \"location\": \"~/.example/skills/x\" } } ]",
        };

        var signal = DiscoverySignalParser.FromDbRow(row);

        Assert.Equal("bundled", signal.Evidence[0].Skill!.Scope);
        Assert.Equal("~/.example/skills/x", signal.Evidence[0].Skill!.Location);
    }
}
