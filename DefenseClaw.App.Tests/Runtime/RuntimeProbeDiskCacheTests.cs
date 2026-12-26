using System.Text.Json;
using System.Text.Json.Nodes;
using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.Core.Paths;
using DefenseClaw.Core.Runtime;

namespace DefenseClaw.App.Tests.Runtime;

/// <summary>
/// <see cref="RuntimeProbeDiskCache"/> under a <see cref="RuntimeDetector"/>: each "launch" is a new detector and a new cache over the same file in a
/// scratch folder, which is what a second app process is. The CLI is a scratch file whose stamps are real and whose answers come from fixtures;
/// nothing starts a process or touches the real <c>%LOCALAPPDATA%</c>.
/// </summary>
public sealed class RuntimeProbeDiskCacheTests : IDisposable
{
    private const int FullRound = 10;

    /// <summary>What a launch served from the file still asks: <c>--version-json</c> and <c>--help</c>.</summary>
    private const int Served = 2;

    private readonly TempDirectory _temp = new();
    private readonly string _exe;
    private readonly string _cacheFile;
    private readonly List<string> _asked = [];
    private string? _installed = "environment 1";
    private readonly Dictionary<string, string?> _overrides = new(StringComparer.Ordinal);

    public RuntimeProbeDiskCacheTests()
    {
        _exe = _temp.WriteFile("defenseclaw.exe", "not a program");
        _cacheFile = Path.Combine(_temp.Path, "local-data", "cache", "runtime-probe-cache.json");
    }

    public void Dispose() => _temp.Dispose();

    private static string Fixture(string file) => PolicyModelTestSupport.Fixture(file);

    private Task<RuntimeProbeOutput> Run(IReadOnlyList<string> arguments, CancellationToken token)
    {
        var probe = string.Join(' ', arguments);
        lock (_asked)
        {
            _asked.Add(probe);
        }

        var text = _overrides.TryGetValue(probe, out var replaced)
            ? replaced
            : probe switch
            {
                "--version-json" => Fixture("version.json"),
                "--help" => Fixture("root.txt"),
                "setup redaction --help" => Fixture("setup-redaction.txt"),
                "agent discovery --help" => "Usage: defenseclaw agent discovery\n\nCommands:\n  runtime  The runtime planes.\n  scan     Scan now.\n",
                "agent discovery runtime --help" => "Usage: defenseclaw agent discovery runtime\n\nCommands:\n  findings\n  permissions\n  scan\n  status\n",
                _ => Fixture(probe.Replace(" --help", ".txt", StringComparison.Ordinal)),
            };
        return Task.FromResult(text is null ? RuntimeProbeOutput.Fail("exit 2") : RuntimeProbeOutput.Ok(text));
    }

    /// <summary>One launch of the app: its answer, and how many processes it would have started.</summary>
    private async Task<(RuntimeSnapshot Snapshot, int Probes)> LaunchAsync(bool force = false, string appBuild = "1.2.3+abc", Func<byte[]?>? macKey = null)
    {
        lock (_asked)
        {
            _asked.Clear();
        }

        var detector = new RuntimeDetector(
            Run,
            () => RuntimeFingerprint.ForFile(_exe),
            _exe,
            screenStore: new RuntimeProbeDiskCache(_cacheFile, appBuild, () => _installed, macKey));
        var snapshot = await detector.RefreshAsync(force);
        lock (_asked)
        {
            Assert.Contains("--version-json", _asked);
            return (snapshot, _asked.Count);
        }
    }

    private async Task<RuntimeSnapshot> SeedAsync()
    {
        var (snapshot, probes) = await LaunchAsync();
        Assert.Equal(FullRound, probes);
        Assert.True(snapshot.IsKnown);
        Assert.True(File.Exists(_cacheFile));
        return snapshot;
    }

    /// <summary>The next launch asks the CLI everything, and the one after that is served by what it wrote.</summary>
    private async Task AssertMissThenRewrittenAsync(string because)
    {
        var (snapshot, probes) = await LaunchAsync();
        Assert.True(probes == FullRound, $"{because}: {probes} probes");
        Assert.True(snapshot.IsKnown, because);
        Assert.True((await LaunchAsync()).Probes == Served, because);
    }

    private void EditFile(Action<JsonObject> edit)
    {
        var root = JsonNode.Parse(File.ReadAllText(_cacheFile))!.AsObject();
        edit(root);
        File.WriteAllText(_cacheFile, root.ToJsonString());
    }

    [Fact]
    public async Task The_same_cli_costs_the_next_launch_two_probes_and_gives_an_equal_snapshot()
    {
        var first = await SeedAsync();

        var (second, probes) = await LaunchAsync();

        Assert.Equal(Served, probes);
        Assert.Equal(first.Identity, second.Identity);
        Assert.Equal(first.Fingerprint, second.Fingerprint);
        Assert.Equal(first.UnknownReason, second.UnknownReason);
        Assert.True(second.Capabilities.IsKnown);
        Assert.NotEmpty(second.Capabilities.Present);
        Assert.Equal(first.Capabilities.Present.ToArray(), second.Capabilities.Present.ToArray());
        Assert.Equal(first.Capabilities.Notes, second.Capabilities.Notes);
        Assert.Equal(first.Capabilities.SetupCommands.Order(StringComparer.Ordinal), second.Capabilities.SetupCommands.Order(StringComparer.Ordinal));
        Assert.Equal(first.Capabilities.AiRuntimeCommands.Order(StringComparer.Ordinal), second.Capabilities.AiRuntimeCommands.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_cli_of_another_size_is_probed_fully()
    {
        _ = await SeedAsync();
        var written = File.GetLastWriteTimeUtc(_exe);
        File.WriteAllText(_exe, "not a program, and longer");
        File.SetLastWriteTimeUtc(_exe, written);

        await AssertMissThenRewrittenAsync("size");
    }

    [Fact]
    public async Task A_cli_written_at_another_time_is_probed_fully()
    {
        _ = await SeedAsync();
        File.SetLastWriteTimeUtc(_exe, File.GetLastWriteTimeUtc(_exe).AddMinutes(-7));

        await AssertMissThenRewrittenAsync("time");
    }

    [Fact]
    public async Task Any_change_in_the_version_text_is_probed_fully_even_with_the_same_version_number()
    {
        _ = await SeedAsync();
        _overrides["--version-json"] = Fixture("version.json") + "a warning on stderr\n";

        await AssertMissThenRewrittenAsync("version text");
    }

    [Fact]
    public async Task Another_build_of_the_app_probes_fully()
    {
        _ = await SeedAsync();

        Assert.Equal(FullRound, (await LaunchAsync(appBuild: "1.2.4+def")).Probes);
        Assert.Equal(Served, (await LaunchAsync(appBuild: "1.2.4+def")).Probes);
    }

    [Fact]
    public async Task A_forced_detection_probes_fully_and_rewrites_the_file()
    {
        _ = await SeedAsync();
        _overrides["guardrail --help"] = "Usage: defenseclaw guardrail\n\nCommands:\n  status  Say how it is.\n";

        var (forced, probes) = await LaunchAsync(force: true);
        Assert.Equal(FullRound, probes);
        Assert.False(forced.Capabilities.Has(RuntimeCapability.PolicyModel));

        var (after, afterProbes) = await LaunchAsync();
        Assert.Equal(Served, afterProbes);
        Assert.False(after.Capabilities.Has(RuntimeCapability.PolicyModel));
    }

    [Fact]
    public async Task A_round_with_a_failed_probe_is_never_stored()
    {
        _overrides["config --help"] = null;

        Assert.True((await LaunchAsync()).Snapshot.IsKnown);
        Assert.False(File.Exists(_cacheFile));
        Assert.Equal(FullRound, (await LaunchAsync()).Probes);

        // Nor does a forced one leave the older answer behind.
        _overrides.Clear();
        _ = await SeedAsync();
        _overrides["config --help"] = null;
        _ = await LaunchAsync(force: true);
        Assert.False(File.Exists(_cacheFile));
    }

    [Fact]
    public async Task An_edited_file_is_probed_fully_whatever_was_edited()
    {
        var edits = new Dictionary<string, Action<JsonObject>>
        {
            ["a screen's text"] = root => root["screens"]!["guardrail --help"] = "Usage: x\n\nCommands:\n  protection\n",
            ["a blank screen"] = root => root["screens"]!["config --help"] = "",
            ["a screen removed"] = root => _ = root["screens"]!.AsObject().Remove("config --help"),
            ["a second-round screen removed"] = root => _ = root["screens"]!.AsObject().Remove("acp --help"),
            ["a screen added"] = root => root["screens"]!["doctor --help"] = "Usage: x",
            ["two screens swapped"] = root =>
            {
                var screens = root["screens"]!;
                var (config, guardrail) = ((string)screens["config --help"]!, (string)screens["guardrail --help"]!);
                screens["config --help"] = guardrail;
                screens["guardrail --help"] = config;
            },
            ["a MAC"] = root => root["macs"]!["--help"] = new string('0', 64),
            ["a MAC removed"] = root => _ = root["macs"]!.AsObject().Remove("--help"),
            ["every MAC removed"] = root => root["macs"] = null,
            ["the schema"] = root => root["schema"] = 99,
            ["the identity removed"] = root => root["cli"] = null,
            ["the app build removed"] = root => _ = root["cli"]!.AsObject().Remove("appBuild"),
        };

        foreach (var (what, edit) in edits)
        {
            _ = await LaunchAsync(force: true);
            Assert.Equal(Served, (await LaunchAsync()).Probes);
            EditFile(edit);

            await AssertMissThenRewrittenAsync(what);
        }
    }

    [Fact]
    public async Task A_file_made_for_another_cli_or_app_build_cannot_be_relabelled()
    {
        // The identity in the file is under the MACs too: rewriting it to match what is installed now proves nothing.
        _ = await SeedAsync();
        File.SetLastWriteTimeUtc(_exe, File.GetLastWriteTimeUtc(_exe).AddMinutes(-7));
        EditFile(root => root["cli"]!["lastWriteUtcTicks"] = File.GetLastWriteTimeUtc(_exe).Ticks);
        await AssertMissThenRewrittenAsync("ticks");

        EditFile(root => root["cli"]!["appBuild"] = "1.2.4+def");
        Assert.Equal(FullRound, (await LaunchAsync(appBuild: "1.2.4+def")).Probes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[1,2,3]")]
    [InlineData("this is not json")]
    [InlineData("{\"schema\":1,\"cli\":{\"exe\":\"C:\\\\x\\\\defenseclaw.exe\",\"len")]
    public async Task A_file_that_is_not_one_of_ours_is_probed_fully_and_replaced(string content)
    {
        _ = await SeedAsync();
        File.WriteAllText(_cacheFile, content);

        await AssertMissThenRewrittenAsync(content);
    }

    [Fact]
    public async Task A_truncated_file_is_probed_fully()
    {
        _ = await SeedAsync();
        var text = File.ReadAllText(_cacheFile);
        File.WriteAllText(_cacheFile, text[..(text.Length / 2)]);

        await AssertMissThenRewrittenAsync("truncated");
    }

    [Fact]
    public async Task A_file_that_cannot_be_opened_is_probed_fully()
    {
        _ = await SeedAsync();
        using (new FileStream(_cacheFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var (snapshot, probes) = await LaunchAsync();
            Assert.Equal(FullRound, probes);
            Assert.True(snapshot.IsKnown);
        }

        // The write that could not happen left the old file, which is still a good one.
        Assert.Equal(Served, (await LaunchAsync()).Probes);
    }

    [Fact]
    public async Task Another_key_or_no_key_serves_nothing()
    {
        static byte[] Key(byte fill) => Enumerable.Repeat(fill, 32).ToArray();

        _ = await LaunchAsync(macKey: () => Key(1));
        Assert.Equal(Served, (await LaunchAsync(macKey: () => Key(1))).Probes);
        Assert.Equal(FullRound, (await LaunchAsync(macKey: () => Key(2))).Probes);
        Assert.Equal(FullRound, (await LaunchAsync(macKey: () => null)).Probes);
        Assert.Equal(FullRound, (await LaunchAsync(macKey: () => null)).Probes); // and what it wrote is unsigned, so still nothing
    }

    [Fact]
    public async Task The_key_of_another_cache_is_not_accepted_here()
    {
        // A key file made for the Setup hub's cache, put beside this one: protected for another purpose, so it is replaced and what is there is retired.
        var other = new SignedScreenFile(_temp.File("other.json"), 1, "SetupHelpDiskCache");
        Assert.True(other.Write(new CliIdentity("x", 1, 1, "1"), new Dictionary<string, string> { ["a"] = "b" }));

        _ = await SeedAsync();
        File.Copy(_temp.File("other.json.key"), _cacheFile + ".key", overwrite: true);

        await AssertMissThenRewrittenAsync("key");
    }

    // ------------------------------------------------------------------ the environment behind the launcher

    [Fact]
    public async Task Another_environment_behind_the_same_launcher_is_probed_fully()
    {
        _ = await SeedAsync();

        _installed = "environment 2";

        await AssertMissThenRewrittenAsync("environment");
    }

    [Fact]
    public async Task An_environment_that_cannot_be_told_is_neither_served_nor_kept()
    {
        _ = await SeedAsync();
        var kept = File.ReadAllText(_cacheFile);

        _installed = null;

        Assert.Equal(FullRound, (await LaunchAsync()).Probes);
        Assert.Equal(FullRound, (await LaunchAsync()).Probes);
        Assert.Equal(kept, File.ReadAllText(_cacheFile));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_round_during_which_the_environment_changed_is_not_kept(bool forced)
    {
        var screens = new RuntimeProbeScreens("{}", "root", "setup", null, null, null, null, null, null, null);
        var cache = new RuntimeProbeDiskCache(_cacheFile, "build", () => _installed);
        var fingerprint = RuntimeFingerprint.ForFile(_exe)!;
        if (forced)
        {
            cache.Clear();
        }
        else
        {
            Assert.Null(cache.TryLoad(fingerprint, "{}"));
        }

        _installed = "environment 2";
        cache.Save(fingerprint, screens);
        Assert.False(File.Exists(_cacheFile));

        Assert.Null(cache.TryLoad(fingerprint, "{}"));
        cache.Save(fingerprint, screens);
        Assert.True(File.Exists(_cacheFile));
    }

    private (DefenseClawPaths Paths, string Packages) Venv()
    {
        var paths = TestServices.IsolatedPaths(_temp.Path);
        var root = Path.GetDirectoryName(Path.GetDirectoryName(paths.VenvPythonPath))!;
        var packages = Path.Combine(root, "Lib", "site-packages");
        _ = Directory.CreateDirectory(Path.Combine(packages, "defenseclaw-1.0.14.dist-info"));
        _ = Directory.CreateDirectory(Path.GetDirectoryName(paths.VenvPythonPath)!);
        File.WriteAllText(paths.VenvPythonPath, "python");
        File.WriteAllText(Path.Combine(root, "pyvenv.cfg"), "home = x");
        File.WriteAllText(Path.Combine(packages, "defenseclaw-1.0.14.dist-info", "RECORD"), "files");
        return (paths, packages);
    }

    [Fact]
    public void The_stamp_moves_with_the_package_record_the_interpreter_and_the_package_folder()
    {
        var (paths, packages) = Venv();
        var first = RuntimeInstallStamp.For(paths);
        Assert.NotNull(first);
        Assert.Equal(first, RuntimeInstallStamp.For(paths));

        File.SetLastWriteTimeUtc(Path.Combine(packages, "defenseclaw-1.0.14.dist-info", "RECORD"), new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var second = RuntimeInstallStamp.For(paths);
        Assert.NotEqual(first, second);

        File.WriteAllText(paths.VenvPythonPath, "another python");
        var third = RuntimeInstallStamp.For(paths);
        Assert.NotEqual(second, third);

        Directory.SetLastWriteTimeUtc(packages, new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.NotEqual(third, RuntimeInstallStamp.For(paths));
    }

    [Fact]
    public void No_environment_a_damaged_one_and_an_editable_one_have_no_stamp()
    {
        Assert.Null(RuntimeInstallStamp.For(TestServices.IsolatedPaths(Path.Combine(_temp.Path, "empty"))));

        var (paths, packages) = Venv();
        var origin = Path.Combine(packages, "defenseclaw-1.0.14.dist-info", "direct_url.json");
        File.WriteAllText(origin, "{\"url\":\"file:///x\",\"dir_info\":{\"editable\":true}}");
        Assert.Null(RuntimeInstallStamp.For(paths));

        File.WriteAllText(origin, "{\"url\":\"file:///x.whl\",\"archive_info\":{}}");
        Assert.NotNull(RuntimeInstallStamp.For(paths));

        File.Delete(Path.Combine(packages, "defenseclaw-1.0.14.dist-info", "RECORD"));
        Assert.Null(RuntimeInstallStamp.For(paths));

        Directory.Delete(packages, recursive: true);
        Assert.Null(RuntimeInstallStamp.For(paths));
    }

    // ------------------------------------------------------------------ who gets one

    private RuntimeService Service(DefenseClawPaths paths, RuntimeProbeRunner? runner = null) => new(paths, runner);

    [Fact]
    public void The_installed_runtime_has_a_cache_under_the_apps_own_folder()
    {
        // Paths as the app builds them, over an environment that names a scratch home. Composing touches no file and starts nothing.
        var paths = new DefenseClawPaths(environment: name => name == DefenseClawPaths.HomeVariableName ? _temp.Path : null);
        using var service = Service(paths);

        Assert.Equal(RuntimeProbeDiskCache.DefaultFilePath(), service.ScreenStore?.FilePath);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.Equal(Path.Combine(local, "DefenseClaw.App", "cache", "runtime-probe-cache.json"), RuntimeProbeDiskCache.DefaultFilePath());
    }

    [Fact]
    public void A_container_a_developer_runtime_a_supplied_runner_and_an_isolated_composition_have_none()
    {
        DefenseClawPaths Installed() => new(environment: name => name == DefenseClawPaths.HomeVariableName ? _temp.Path : null);

        using var container = Service(RuntimeEnvironment.CreatePaths(RuntimeSelection.ForContainer("dc", "http://127.0.0.1:18970", _temp.Path)));
        using var developer = Service(RuntimeEnvironment.CreatePaths(RuntimeSelection.ForCli(_exe, _temp.Path, null)));
        using var supplied = Service(Installed(), Run);
        using var isolated = Service(TestServices.IsolatedPaths(_temp.Path));

        Assert.Equal(RuntimeKind.Container, container.Selection.Kind);
        Assert.Equal(RuntimeKind.Cli, developer.Selection.Kind);
        Assert.Null(container.ScreenStore);
        Assert.Null(developer.ScreenStore);
        Assert.Null(supplied.ScreenStore);
        Assert.Null(isolated.ScreenStore);
    }

    [Fact]
    public void The_app_build_names_the_version_and_the_modules()
    {
        var build = RuntimeProbeDiskCache.CurrentAppBuild();

        Assert.Equal(build, RuntimeProbeDiskCache.CurrentAppBuild());
        Assert.Equal(3, build.Split('|').Length);
        Assert.Contains(typeof(RuntimeDetector).Assembly.ManifestModule.ModuleVersionId.ToString("N"), build, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_file_holds_the_screens_and_the_identity_and_no_verdict()
    {
        _ = await SeedAsync();

        using var document = JsonDocument.Parse(File.ReadAllText(_cacheFile));
        Assert.Equal(new[] { "cli", "macs", "schema", "screens" }, document.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(FullRound - 1, document.RootElement.GetProperty("screens").EnumerateObject().Count());
        Assert.Equal(Fixture("version.json"), document.RootElement.GetProperty("cli").GetProperty("version").GetString());
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_cacheFile)!, "*.tmp"));
    }
}
