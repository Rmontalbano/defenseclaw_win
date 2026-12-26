using DefenseClaw.Core.Runtime;
using DefenseClaw.Tests.TestSupport;

namespace DefenseClaw.Tests;

/// <summary>
/// <see cref="RuntimeDetector"/> with an <see cref="IRuntimeProbeScreenStore"/>: a second launch against the same CLI asks two questions and reaches
/// the same answer, and anything short of a complete round for exactly that CLI is probed as if there were no store. The store here is in memory;
/// the app's file is covered by <c>RuntimeProbeDiskCacheTests</c>.
/// </summary>
public sealed class RuntimeDetectorScreenStoreTests
{
    private const string Fingerprint = @"C:\bin\defenseclaw.exe|171000000|638000000000000000";

    private sealed class MemoryStore : IRuntimeProbeScreenStore
    {
        public (string Fingerprint, RuntimeProbeScreens Screens)? Kept { get; set; }

        public int Loads { get; private set; }

        public int Saves { get; private set; }

        public int Clears { get; private set; }

        /// <summary>Answers whatever is kept, for any runtime: a store that does not check.</summary>
        public bool Careless { get; init; }

        public RuntimeProbeScreens? TryLoad(string fingerprint, string versionJson)
        {
            Loads++;
            return Kept is { } kept && (Careless || (kept.Fingerprint == fingerprint && kept.Screens.VersionJson == versionJson)) ? kept.Screens : null;
        }

        public void Save(string fingerprint, RuntimeProbeScreens screens)
        {
            Saves++;
            Kept = (fingerprint, screens);
        }

        public void Clear()
        {
            Clears++;
            Kept = null;
        }
    }

    private sealed class BrokenStore : IRuntimeProbeScreenStore
    {
        public RuntimeProbeScreens? TryLoad(string fingerprint, string versionJson) => throw new InvalidOperationException("load");

        public void Save(string fingerprint, RuntimeProbeScreens screens) => throw new InvalidOperationException("save");

        public void Clear() => throw new InvalidOperationException("clear");
    }

    /// <summary>The CLI: answers from a fixture set, except what a test overrides (null is "did not answer").</summary>
    private sealed class Cli(string set)
    {
        private readonly List<string> _asked = [];

        public Dictionary<string, string?> Overrides { get; } = new(StringComparer.Ordinal);

        public string[] TakeAsked()
        {
            lock (_asked)
            {
                var asked = _asked.ToArray();
                _asked.Clear();
                return asked;
            }
        }

        public Task<RuntimeProbeOutput> Run(IReadOnlyList<string> arguments, CancellationToken token)
        {
            var probe = string.Join(' ', arguments);
            lock (_asked)
            {
                _asked.Add(probe);
            }

            var text = Overrides.TryGetValue(probe, out var replaced) ? replaced : Fixture(probe);
            return Task.FromResult(text is null ? RuntimeProbeOutput.Fail("exit 2") : RuntimeProbeOutput.Ok(text));
        }

        public string? Fixture(string probe)
        {
            var file = probe switch
            {
                "--version-json" => "version.json",
                "--help" => "root.txt",
                "agent discovery --help" => "agent-discovery.txt",
                "agent discovery runtime --help" => "agent-discovery-runtime.txt",
                "setup redaction --help" => "setup-redaction.txt",
                _ => probe.Replace(" --help", ".txt", StringComparison.Ordinal),
            };
            var path = Path.Combine(FixtureFiles.Directory, "runtime-" + set, file);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
    }

    /// <summary>A new app process: an empty detector over the same CLI and store.</summary>
    private static RuntimeDetector Launch(Cli cli, IRuntimeProbeScreenStore? store, Func<string?>? fingerprint = null) =>
        new(cli.Run, fingerprint ?? (() => Fingerprint), "defenseclaw.exe", screenStore: store)
        {
            ProbeTimeout = TimeSpan.FromSeconds(30),
            TotalTimeout = TimeSpan.FromSeconds(60),
        };

    private static void AssertSameAnswer(RuntimeSnapshot expected, RuntimeSnapshot actual)
    {
        Assert.Equal(expected.Identity, actual.Identity);
        Assert.Equal(expected.UnknownReason, actual.UnknownReason);
        Assert.Equal(expected.Fingerprint, actual.Fingerprint);
        Assert.Equal(expected.Capabilities.IsKnown, actual.Capabilities.IsKnown);
        Assert.Equal(expected.Capabilities.Present.ToArray(), actual.Capabilities.Present.ToArray());
        Assert.Equal(expected.Capabilities.Notes, actual.Capabilities.Notes);
        Assert.Equal(expected.Capabilities.SetupCommands.Order(StringComparer.Ordinal), actual.Capabilities.SetupCommands.Order(StringComparer.Ordinal));
        Assert.Equal(expected.Capabilities.AiRuntimeCommands.Order(StringComparer.Ordinal), actual.Capabilities.AiRuntimeCommands.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("0.8.10", 7)]
    [InlineData("95159fd", 10)]
    public async Task A_second_launch_against_the_same_cli_asks_only_for_the_version_and_the_command_list_and_gives_an_equal_snapshot(string set, int fullRound)
    {
        var cli = new Cli(set);
        var store = new MemoryStore();

        var first = await Launch(cli, store).RefreshAsync();
        Assert.Equal(fullRound, cli.TakeAsked().Length);
        Assert.Equal(1, store.Saves);

        var second = await Launch(cli, store).RefreshAsync();

        Assert.Equal(new[] { "--version-json", "--help" }, cli.TakeAsked());
        Assert.True(second.IsKnown);
        AssertSameAnswer(first, second);
        Assert.Equal(1, store.Saves); // what came from the store is not written back
    }

    [Fact]
    public async Task Another_version_text_or_another_file_is_probed_fully()
    {
        var cli = new Cli("95159fd");
        var store = new MemoryStore();
        _ = await Launch(cli, store).RefreshAsync();
        _ = cli.TakeAsked();

        cli.Overrides["--version-json"] = cli.Fixture("--version-json") + "\n";
        _ = await Launch(cli, store).RefreshAsync();
        Assert.Equal(10, cli.TakeAsked().Length);

        _ = await Launch(cli, store, () => Fingerprint + "1").RefreshAsync();
        Assert.Equal(10, cli.TakeAsked().Length);
    }

    [Fact]
    public async Task A_cli_that_still_knows_its_version_but_cannot_run_a_command_is_not_served_from_the_store()
    {
        var cli = new Cli("95159fd");
        var store = new MemoryStore();
        _ = await Launch(cli, store).RefreshAsync();
        foreach (var probe in cli.TakeAsked().Where(p => p != "--version-json"))
        {
            cli.Overrides[probe] = null;
        }

        var broken = await Launch(cli, store).RefreshAsync();

        AssertSameAnswer(await Launch(cli, null).RefreshAsync(), broken);
        Assert.False(broken.IsKnown);
        Assert.Equal(1, store.Saves);
    }

    [Fact]
    public async Task A_changed_command_list_is_probed_fully_and_the_list_is_asked_for_once()
    {
        var cli = new Cli("95159fd");
        var store = new MemoryStore();
        _ = await Launch(cli, store).RefreshAsync();
        _ = cli.TakeAsked();

        cli.Overrides["--help"] = cli.Fixture("--help")!.Replace("  sandbox ", "  sandbax ", StringComparison.Ordinal);
        var changed = await Launch(cli, store).RefreshAsync();

        var asked = cli.TakeAsked();
        Assert.Equal(9, asked.Length); // all but the sandbox screen, which is no longer called for
        Assert.Single(asked, "--help");
        Assert.False(changed.Capabilities.Has(RuntimeCapability.Sandbox));
        Assert.Equal(2, store.Saves);
    }

    [Fact]
    public async Task A_forced_refresh_never_reads_the_store_probes_fully_and_replaces_what_it_holds()
    {
        var cli = new Cli("95159fd");
        var store = new MemoryStore();
        _ = await Launch(cli, store).RefreshAsync();
        _ = cli.TakeAsked();
        var loads = store.Loads;

        cli.Overrides["config --help"] = "Usage: defenseclaw config\n\nCommands:\n  validate  Check it.\n";
        var forced = await Launch(cli, store).RefreshAsync(force: true);

        Assert.Equal(10, cli.TakeAsked().Length);
        Assert.Equal(loads, store.Loads);
        Assert.Equal(1, store.Clears);
        Assert.Equal(2, store.Saves);
        Assert.False(forced.Capabilities.Has(RuntimeCapability.CanonicalSchema8));
        AssertSameAnswer(forced, await Launch(cli, store).RefreshAsync());
    }

    [Fact]
    public async Task A_forced_refresh_that_fails_leaves_nothing_for_the_next_launch()
    {
        var cli = new Cli("95159fd");
        var store = new MemoryStore();
        _ = await Launch(cli, store).RefreshAsync();

        cli.Overrides["--version-json"] = null;
        var failed = await Launch(cli, store).RefreshAsync(force: true);

        Assert.False(failed.IsKnown);
        Assert.Null(store.Kept);
    }

    [Theory]
    [InlineData("--version-json")]
    [InlineData("--help")]
    [InlineData("setup --help")]
    [InlineData("guardrail --help")]
    [InlineData("config --help")]
    [InlineData("agent discovery --help")]
    [InlineData("acp --help")]
    [InlineData("sandbox --help")]
    [InlineData("setup redaction --help")]
    [InlineData("agent discovery runtime --help")]
    public async Task A_round_in_which_one_probe_did_not_answer_is_never_stored(string probe)
    {
        foreach (var answer in new[] { null, "", " \r\n" })
        {
            var cli = new Cli("95159fd");
            cli.Overrides[probe] = answer;
            var store = new MemoryStore();

            _ = await Launch(cli, store).RefreshAsync();

            Assert.Equal(0, store.Saves);
        }
    }

    [Fact]
    public async Task A_probe_that_timed_out_keeps_the_round_out_of_the_store()
    {
        var cli = new Cli("95159fd");
        var store = new MemoryStore();
        async Task<RuntimeProbeOutput> Run(IReadOnlyList<string> arguments, CancellationToken token)
        {
            if (arguments[0] == "guardrail")
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return await cli.Run(arguments, token);
        }

        var snapshot = await new RuntimeDetector(Run, () => Fingerprint, "defenseclaw.exe", screenStore: store)
        {
            ProbeTimeout = TimeSpan.FromSeconds(1),
            TotalTimeout = TimeSpan.FromSeconds(60),
        }.RefreshAsync();

        Assert.True(snapshot.IsKnown); // the round carries on, as it always did
        Assert.Equal(0, store.Saves);
    }

    [Fact]
    public async Task A_cli_file_that_moved_during_the_round_is_not_stored()
    {
        var cli = new Cli("95159fd");
        var store = new MemoryStore();
        var reads = 0;

        var snapshot = await Launch(cli, store, () => Interlocked.Increment(ref reads) == 1 ? Fingerprint : Fingerprint + "1").RefreshAsync();

        Assert.True(snapshot.IsKnown);
        Assert.Equal(0, store.Saves);
    }

    [Fact]
    public async Task A_store_that_hands_back_an_incomplete_round_or_another_version_is_not_believed()
    {
        var cli = new Cli("95159fd");
        var seeded = new MemoryStore();
        _ = await Launch(cli, seeded).RefreshAsync();
        _ = cli.TakeAsked();
        var whole = seeded.Kept!.Value.Screens;

        RuntimeProbeScreens[] doubtful =
        [
            whole with { VersionJson = "{\"version\":\"9.9.9\"}" },
            whole with { VersionJson = null },
            whole with { RootHelp = null },
            whole with { SetupHelp = null },
            whole with { GuardrailHelp = null },
            whole with { ConfigHelp = " " },
            whole with { SandboxHelp = null },
            whole with { AcpHelp = null },
            whole with { RedactionHelp = null },
            whole with { DiscoveryHelp = null },
            whole with { DiscoveryRuntimeHelp = null },
            whole with { RootHelp = "Usage: defenseclaw\n" },

            // A screen nothing called for: the root no longer lists 'acp'.
            whole with { RootHelp = whole.RootHelp!.Replace("  acp ", "  axp ", StringComparison.Ordinal) },
        ];
        Assert.True(RuntimeProbe.IsCompleteRound(whole));
        foreach (var screens in doubtful)
        {
            var store = new MemoryStore { Careless = true, Kept = (Fingerprint, screens) };

            _ = await Launch(cli, store).RefreshAsync();

            Assert.Equal(10, cli.TakeAsked().Length);
        }
    }

    [Fact]
    public async Task A_store_that_throws_costs_the_probes_and_nothing_else()
    {
        var cli = new Cli("95159fd");
        var expected = await Launch(cli, store: null).RefreshAsync();
        _ = cli.TakeAsked();

        var detector = Launch(cli, new BrokenStore());
        AssertSameAnswer(expected, await detector.RefreshAsync());
        AssertSameAnswer(expected, await detector.RefreshAsync(force: true));
        Assert.Equal(20, cli.TakeAsked().Length);
    }

    [Fact]
    public async Task A_cli_that_is_gone_touches_no_store()
    {
        var store = new MemoryStore();

        _ = await Launch(new Cli("95159fd"), store, () => null).RefreshAsync();

        Assert.Equal((0, 0, 0), (store.Loads, store.Saves, store.Clears));
    }

    [Fact]
    public void A_file_fingerprint_comes_apart_again_and_no_other_key_does()
    {
        Assert.True(RuntimeFingerprint.TryParseFile(Fingerprint, out var path, out var length, out var ticks));
        Assert.Equal((@"C:\bin\defenseclaw.exe", 171000000L, 638000000000000000L), (path, length, ticks));

        foreach (var other in new[] { null, "", "supplied-runner", RuntimeFingerprint.ForContainer("dc", 7), "|1|2", "a|b|2", "a|1|2|3", "a|-1|2" })
        {
            Assert.False(RuntimeFingerprint.TryParseFile(other, out _, out _, out _), other);
        }
    }
}
