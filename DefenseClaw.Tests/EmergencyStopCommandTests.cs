using DefenseClaw.Core.Audit;
using DefenseClaw.Core.Cli;
using DefenseClaw.Core.EmergencyStops;

namespace DefenseClaw.Tests;

/// <summary>The 1.0.14 Emergency Stop command lines, their tiers, and the status document (CUST-539, CUST-541). Synthetic; nothing is run.</summary>
public sealed class EmergencyStopCommandTests
{
    private const string Two = """
        {"ok":true,"engaged":true,"invalid":false,"epoch":4,"active_count":2,"gateway_reachable":false,"degraded":true,
         "directives":[
          {"directive":{"id":"es-one","action":"engage","mode":"deny","scope":{"all":true},"reason":"drill"},"expires_at_unix":0},
          {"directive":{"id":"es-two","action":"engage","mode":"contain","scope":{"connectors":["codex"],"users":[{"name":"someone"}]}},"expires_at_unix":1800000000}]}
        """;

    [Fact]
    public void Engage_passes_every_value_in_its_own_option()
    {
        Assert.Equal(["emergency-stop", "engage", "--mode=deny"], EmergencyStopCommands.Engage("deny", null, null, " "));
        Assert.Equal(
            ["emergency-stop", "engage", "--mode=contain", "--connector=codex", "--connector=claudecode", "--ttl=15m", "--reason=--all is not an option"],
            EmergencyStopCommands.Engage("contain", ["codex", "claudecode"], "15m", "--all is not an option"));
    }

    [Fact]
    public void An_empty_choice_of_agents_never_becomes_every_agent()
    {
        _ = Assert.Throws<ArgumentException>(() => EmergencyStopCommands.Engage("deny", [], null, null));
    }

    [Theory]
    [InlineData("stop", "codex", "15m", "ok")]
    [InlineData("deny", "Codex", "15m", "ok")]
    [InlineData("deny", "--all", "15m", "ok")]
    [InlineData("deny", "codex", "0m", "ok")]
    [InlineData("deny", "codex", "soon", "ok")]
    [InlineData("deny", "codex", "15m", "two\nlines")]
    public void What_the_runtime_would_refuse_is_never_built(string mode, string connector, string ttl, string reason)
    {
        _ = Assert.Throws<ArgumentException>(() => EmergencyStopCommands.Engage(mode, [connector], ttl, reason));
    }

    [Fact]
    public void The_reason_limit_counts_bytes()
    {
        Assert.Null(EmergencyStopCommands.ReasonProblem(new string('a', 512)));
        Assert.NotNull(EmergencyStopCommands.ReasonProblem(new string('a', 513)));
        Assert.NotNull(EmergencyStopCommands.ReasonProblem(new string('\u00e9', 257)));
    }

    [Fact]
    public void Release_names_one_stop_or_all_and_a_reset_is_always_all()
    {
        Assert.Equal(["emergency-stop", "release", "--id=es-one"], EmergencyStopCommands.Release("es-one"));
        Assert.Equal(["emergency-stop", "release", "--all"], EmergencyStopCommands.ReleaseAll());
        Assert.Equal(["emergency-stop", "release", "--all", "--reset-store"], EmergencyStopCommands.ReleaseAll(resetStore: true));
        _ = Assert.Throws<ArgumentException>(() => EmergencyStopCommands.Release("one"));
        _ = Assert.Throws<ArgumentException>(() => EmergencyStopCommands.Release("es-one --all"));
    }

    [Theory]
    [InlineData(CommandTier.Destructive, "emergency-stop", "engage", "--mode=deny")]
    [InlineData(CommandTier.Destructive, "emergency-stop", "engage")]
    [InlineData(CommandTier.StateChanging, "emergency-stop", "release", "--all")]
    [InlineData(CommandTier.StateChanging, "emergency-stop", "resync")]
    [InlineData(CommandTier.ReadOnly, "emergency-stop", "status", "--verbose", "--json")]
    [InlineData(CommandTier.ReadOnly, "emergency-stop", "list")]
    [InlineData(CommandTier.ReadOnly, "emergency-stop", "events")]
    public void Each_command_has_its_tier(CommandTier expected, params string[] argv) => Assert.Equal(expected, CommandTiers.Classify(argv));

    [Fact]
    public void Status_lists_the_stops_and_never_names_an_account()
    {
        var status = EmergencyStopStatus.Parse(Two)!;

        Assert.True(status.Engaged);
        Assert.False(status.GatewayReachable);
        Assert.Equal(["every agent", "codex, for 1 account"], status.Stops.Select(static s => s.Scope));
        Assert.Null(status.Stops[0].ExpiresAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1800000000), status.Stops[1].ExpiresAt);
        Assert.Equal("drill", status.Stops[0].Reason);
        Assert.DoesNotContain("someone", string.Join(' ', status.Stops), StringComparison.Ordinal);

        var health = status.ToHealth()!;
        Assert.Equal(("contain", 2, false), (health.Mode, health.ActiveCount, health.Invalid));
    }

    [Fact]
    public void No_stop_a_damaged_state_and_a_stop_without_details_are_told_apart()
    {
        Assert.Null(EmergencyStopStatus.Parse("{\"ok\":true,\"engaged\":false,\"active_count\":0}")!.ToHealth());

        var damaged = EmergencyStopStatus.Parse("{\"ok\":true,\"engaged\":true,\"invalid\":true,\"invalid_reason\":\"bad state\"}")!.ToHealth()!;
        Assert.True(damaged.Invalid);
        Assert.Equal("bad state", damaged.Reason);

        var bare = EmergencyStopStatus.Parse("{\"ok\":true,\"engaged\":true,\"active_count\":1}")!;
        Assert.Empty(bare.Stops);
        Assert.Equal((string.Empty, 1), (bare.ToHealth()!.Mode, bare.ToHealth()!.ActiveCount));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Emergency Stop: none")]
    [InlineData("{")]
    [InlineData("{\"ok\":true}")]
    [InlineData("{\"ok\":false,\"engaged\":false,\"error\":\"no access\"}")]
    [InlineData("{\"ok\":true,\"engaged\":\"no\"}")]
    public void An_answer_that_cannot_be_read_is_never_no_stop(string? output) => Assert.Null(EmergencyStopStatus.Parse(output));

    [Fact]
    public void The_lifecycle_rows_and_the_rule_have_plain_words()
    {
        Assert.Equal("Emergency Stop started", EmergencyStopAlert.Label("emergency-stop-engage"));
        Assert.All(["release", "expire", "refuse", "invalid", "enforced"], a => Assert.NotNull(EmergencyStopAlert.Label("emergency-stop-" + a)));
        Assert.Null(EmergencyStopAlert.Label("scan-finding"));
        Assert.Null(EmergencyStopAlert.Label(null));
        Assert.Equal("Blocked by an active Emergency Stop", RuleIdLabels.Sentence(EmergencyStopAlert.RuleId));
        Assert.Equal(["Blocked by an active Emergency Stop"], RuleIdLabels.NewSentencesIn("rule=EMERGENCY-STOP mode=deny", cascadeEra: true));
    }
}
