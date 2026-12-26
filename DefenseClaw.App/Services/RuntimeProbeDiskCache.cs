using System.IO;
using System.Reflection;
using DefenseClaw.Core.Runtime;

namespace DefenseClaw.App.Services;

/// <summary>
/// Keeps the help screens of the last complete runtime probe round between launches, so a login against the same CLI starts two processes
/// (<c>--version-json</c> and <c>--help</c>) instead of up to ten. The capabilities are worked out again from the screens each time; no verdict is stored.
/// <para>
/// <b>All or nothing.</b> What the runtime can do decides, among other things, how the gateway token is resolved, so a round is served only when
/// everything about it checks out: same CLI path, size, last-write time and full <c>--version-json</c> text, same Python
/// environment behind that launcher (<see cref="RuntimeInstallStamp"/>), same build of this app, every entry
/// in the file signed (<see cref="SignedScreenFile"/>), and no entry this app does not know. <see cref="RuntimeDetector"/> then checks that the round
/// is complete and that the CLI's <c>--help</c> still says the same. Anything else is a miss and the runtime is probed as if there were no file.
/// </para>
/// <para>
/// The file is the app's own, under <c>%LOCALAPPDATA%</c>, never under <c>~/.defenseclaw</c>. Nothing is read or written until the detector asks.
/// </para>
/// </summary>
internal sealed class RuntimeProbeDiskCache : IRuntimeProbeScreenStore
{
    /// <summary>Bump when the file's shape or the set of probes changes; a file with any other value is discarded.</summary>
    public const int SchemaVersion = 1;

    /// <summary>The screens a round can hold, by the arguments that ask for them. The version document is part of the identity instead.</summary>
    private static readonly (string Key, Func<RuntimeProbeScreens, string?> Read)[] Screens =
    [
        ("--help", s => s.RootHelp),
        ("setup --help", s => s.SetupHelp),
        ("guardrail --help", s => s.GuardrailHelp),
        ("config --help", s => s.ConfigHelp),
        ("sandbox --help", s => s.SandboxHelp),
        ("acp --help", s => s.AcpHelp),
        ("setup redaction --help", s => s.RedactionHelp),
        ("agent discovery --help", s => s.DiscoveryHelp),
        ("agent discovery runtime --help", s => s.DiscoveryRuntimeHelp),
    ];

    private readonly SignedScreenFile _file;
    private readonly string _appBuild;
    private readonly Func<string?> _installStamp;

    /// <summary>The environment as it was when the round in progress began (<see cref="TryLoad"/> and <see cref="Clear"/> come before the first help screen).</summary>
    private string? _stampAtStart;

    /// <param name="filePath">The cache file; its directory is created on the first write.</param>
    /// <param name="appBuild">Which build of this app is asking (<see cref="CurrentAppBuild"/>): another one may ask for other screens.</param>
    /// <param name="installStamp">What is installed behind the launcher now (<see cref="RuntimeInstallStamp.For"/>); while it answers null nothing is served or kept.</param>
    /// <param name="macKey">The HMAC key source; a test replaces it. See <see cref="SignedScreenFile"/>.</param>
    public RuntimeProbeDiskCache(string filePath, string appBuild, Func<string?> installStamp, Func<byte[]?>? macKey = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appBuild);

        _file = new SignedScreenFile(filePath, SchemaVersion, nameof(RuntimeProbeDiskCache), macKey);
        _appBuild = appBuild;
        _installStamp = installStamp ?? throw new ArgumentNullException(nameof(installStamp));
    }

    /// <summary><c>%LOCALAPPDATA%\DefenseClaw.App\cache\runtime-probe-cache.json</c>, beside the Setup hub's help cache.</summary>
    public static string DefaultFilePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DefenseClaw.App",
        "cache",
        "runtime-probe-cache.json");

    /// <summary>
    /// This build of the app: its informational version, and the module ids of the app and of the library that asks and reads the probes, which
    /// tell two local builds of one version apart.
    /// </summary>
    public static string CurrentAppBuild()
    {
        var app = typeof(RuntimeProbeDiskCache).Assembly;
        var version = app.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return $"{version}|{app.ManifestModule.ModuleVersionId:N}|{typeof(RuntimeDetector).Assembly.ManifestModule.ModuleVersionId:N}";
    }

    public string FilePath => _file.FilePath;

    /// <inheritdoc/>
    public RuntimeProbeScreens? TryLoad(string fingerprint, string versionJson)
    {
        _stampAtStart = _installStamp();
        if (IdentityFor(fingerprint, versionJson) is not { } installed ||
            _file.Read() is not { IsWhole: true } stored ||
            !installed.SameAs(stored.Identity) ||
            !stored.Screens.Keys.All(key => Array.Exists(Screens, screen => screen.Key == key)))
        {
            return null;
        }

        string? Text(string key) => stored.Screens.GetValueOrDefault(key);

        return new RuntimeProbeScreens(
            versionJson,
            RootHelp: Text("--help"),
            SetupHelp: Text("setup --help"),
            GuardrailHelp: Text("guardrail --help"),
            ConfigHelp: Text("config --help"),
            SandboxHelp: Text("sandbox --help"),
            AcpHelp: Text("acp --help"),
            RedactionHelp: Text("setup redaction --help"),
            DiscoveryHelp: Text("agent discovery --help"),
            DiscoveryRuntimeHelp: Text("agent discovery runtime --help"));
    }

    /// <inheritdoc/>
    public void Save(string fingerprint, RuntimeProbeScreens screens)
    {
        ArgumentNullException.ThrowIfNull(screens);

        // An environment that changed while it was being asked may have answered as two different installs.
        if (IdentityFor(fingerprint, screens.VersionJson) is not { } identity ||
            !string.Equals(_installStamp(), _stampAtStart, StringComparison.Ordinal))
        {
            return;
        }

        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, read) in Screens)
        {
            if (read(screens) is { } text)
            {
                texts[key] = text;
            }
        }

        _ = _file.Write(identity, texts);
    }

    /// <inheritdoc/>
    public void Clear()
    {
        _stampAtStart = _installStamp();
        _file.Delete();
    }

    /// <summary>Null for a runtime that is not a CLI file (a container), one that said nothing about itself, and one whose environment cannot be told: none has a cache.</summary>
    private CliIdentity? IdentityFor(string fingerprint, string? versionJson) =>
        !string.IsNullOrWhiteSpace(versionJson) && _stampAtStart is { } stamp && RuntimeFingerprint.TryParseFile(fingerprint, out var path, out var length, out var ticks)
            ? new CliIdentity(path, length, ticks, versionJson, _appBuild + "|" + stamp)
            : null;
}
