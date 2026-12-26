using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DefenseClaw.App.Services;

/// <summary>
/// Which build of the CLI a set of screens was read from. Two identities match only when
/// every part matches, so an upgrade, a reinstall to another path, or a swapped executable each
/// retire the cache.
/// <para>
/// The executable's own size and timestamp are not enough on their own. <c>defenseclaw.exe</c> is a launcher (~171 MB
/// today) that starts a Python environment installed elsewhere, so a release usually moves them, but a repair or a reinstall of the same version
/// does not, and a copy or a restore can keep both. What the CLI reports for itself
/// (<c>--version-json</c>) is what always moves with a release. A cache that must also notice a changed
/// environment puts its stamp into <paramref name="AppBuild"/> (<see cref="RuntimeInstallStamp"/>).
/// </para>
/// </summary>
/// <param name="ExePath">Full path of the CLI.</param>
/// <param name="Length">Its size in bytes.</param>
/// <param name="LastWriteUtcTicks">Its last-write time.</param>
/// <param name="Version">What it reports for itself: the version, or (<see cref="RuntimeProbeDiskCache"/>) the whole <c>--version-json</c> text.</param>
/// <param name="AppBuild">The build of this app that asked, and what else the answers depend on, for a cache whose meaning depends on it; null for one whose does not.</param>
internal sealed record CliIdentity(string ExePath, long Length, long LastWriteUtcTicks, string Version, string? AppBuild = null)
{
    public bool SameAs(CliIdentity? other) =>
        other is not null &&
        string.Equals(ExePath, other.ExePath, StringComparison.OrdinalIgnoreCase) &&
        Length == other.Length &&
        LastWriteUtcTicks == other.LastWriteUtcTicks &&
        string.Equals(Version, other.Version, StringComparison.Ordinal) &&
        string.Equals(AppBuild, other.AppBuild, StringComparison.Ordinal);
}

/// <summary>What <see cref="SignedScreenFile.Read"/> found.</summary>
/// <param name="Identity">The CLI the screens were read from, as the file says; the caller compares it with the one installed now.</param>
/// <param name="Screens">The entries whose MAC verified.</param>
/// <param name="IsWhole">False when any entry in the file was left out of <paramref name="Screens"/> (blank, no MAC, or one that does not match).</param>
internal sealed record SignedScreens(CliIdentity Identity, Dictionary<string, string> Screens, bool IsWhole);

/// <summary>
/// The file behind the app's caches of CLI screens (<see cref="Wizards.SetupHelpDiskCache"/>, <see cref="RuntimeProbeDiskCache"/>): one
/// <see cref="CliIdentity"/>, the screens read from that CLI, and a MAC per screen that binds its text to its name and the identity.
/// <para>
/// A missing, unreadable, partial or foreign file reads as nothing, never as an error, and a write that fails leaves the old file. The file is
/// written to a fixed temporary name and swapped into place, so a crash mid-write never leaves half of one. Not thread-safe for writes: the
/// owner serializes them.
/// </para>
/// </summary>
internal sealed class SignedScreenFile
{
    private const int KeyBytes = 32;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly int _schema;
    private readonly byte[] _keyEntropy;
    private readonly Func<byte[]?>? _macKeyOverride;
    private readonly object _keyGate = new();
    private byte[]? _macKey;
    private bool _macKeyResolved;

    /// <param name="filePath">The cache file; its directory is created on the first write.</param>
    /// <param name="schema">The version of the owner's file shape; a file with any other value is discarded.</param>
    /// <param name="purpose">The owner's name. Part of the key's protection, so one cache's key file is not accepted beside another's.</param>
    /// <param name="macKey">
    /// The HMAC key source; a test replaces it. Default: a DPAPI-protected key file beside <paramref name="filePath"/>. Null from the
    /// source means no key: nothing is served from disk.
    /// </param>
    public SignedScreenFile(string filePath, int schema, string purpose, Func<byte[]?>? macKey = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ArgumentException.ThrowIfNullOrEmpty(purpose);

        FilePath = filePath;
        _schema = schema;
        _keyEntropy = Encoding.UTF8.GetBytes($"DefenseClaw.App.{purpose}.v1");
        _macKeyOverride = macKey;
    }

    public string FilePath { get; }

    /// <summary>
    /// The file's identity and the entries that verify, or null when there is no usable file.
    /// Only an entry whose MAC verifies under this user's key is believed: a file edited or dropped in by anything that
    /// does not hold the key (another program writing the file, a copy from another account) is a cache miss, entry by entry.
    /// </summary>
    public SignedScreens? Read()
    {
        var model = TryRead();
        if (model is null)
        {
            return null;
        }

        var identity = new CliIdentity(model.Cli!.Exe!, model.Cli.Length, model.Cli.LastWriteUtcTicks, model.Cli.Version!, model.Cli.AppBuild);
        var key = MacKey();
        var screens = new Dictionary<string, string>(StringComparer.Ordinal);
        if (key is not null && model.Macs is { } macs)
        {
            foreach (var (screenKey, text) in model.Screens!)
            {
                if (!string.IsNullOrWhiteSpace(text) &&
                    macs.TryGetValue(screenKey, out var mac) &&
                    MacMatches(key, identity, screenKey, text, mac))
                {
                    screens[screenKey] = text;
                }
            }
        }

        return new SignedScreens(identity, screens, screens.Count == model.Screens!.Count);
    }

    /// <summary>Replaces the file. False when it could not be written; never throws for that.</summary>
    public bool Write(CliIdentity identity, IReadOnlyDictionary<string, string> screens)
    {
        var temp = FilePath + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                _ = Directory.CreateDirectory(directory);
            }

            var model = new FileModel
            {
                Schema = _schema,
                Cli = new FileCli
                {
                    Exe = identity.ExePath,
                    Length = identity.Length,
                    LastWriteUtcTicks = identity.LastWriteUtcTicks,
                    Version = identity.Version,
                    AppBuild = identity.AppBuild,
                },
                Screens = new Dictionary<string, string>(screens, StringComparer.Ordinal),
                Macs = MacKey() is { } key
                    ? screens.ToDictionary(pair => pair.Key, pair => ComputeMac(key, identity, pair.Key, pair.Value), StringComparer.Ordinal)
                    : null,
            };

            File.WriteAllText(temp, JsonSerializer.Serialize(model, JsonOptions), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (File.Exists(FilePath))
            {
                File.Replace(temp, FilePath, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temp, FilePath);
            }

            return true;
        }
        catch (IOException)
        {
            // A cache that cannot be written is a cache that is not there; the probes already ran.
            TryDelete(temp);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            TryDelete(temp);
            return false;
        }
    }

    /// <summary>Removes the file (the key stays). A file that cannot be removed is left; never throws for that.</summary>
    public void Delete() => TryDelete(FilePath);

    // ------------------------------------------------------------------ integrity (CUST-251)

    private string ComputeMac(byte[] key, CliIdentity identity, string screenKey, string text)
    {
        // Length-prefixed fields: no value can be shifted into its neighbour to make two different entries hash alike.
        var build = identity.AppBuild is { } app
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"|app:{app.Length}:{app}")
            : string.Empty;
        var payload = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{_schema}|{identity.ExePath.Length}:{identity.ExePath}|{identity.Length}|{identity.LastWriteUtcTicks}|{identity.Version.Length}:{identity.Version}{build}|{screenKey.Length}:{screenKey}|{text.Length}:{text}");
        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(payload)));
    }

    private bool MacMatches(byte[] key, CliIdentity identity, string screenKey, string text, string? claimed) =>
        claimed is not null &&
        CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(ComputeMac(key, identity, screenKey, text)),
            Encoding.ASCII.GetBytes(claimed.ToUpperInvariant()));

    /// <summary>
    /// The HMAC key: 32 random bytes, protected for the current Windows user with DPAPI and kept beside the cache file. Created on first use;
    /// a key file that cannot be unprotected (a copy from another account, a forged file) is replaced, which retires every entry that
    /// carried the old one. Null when no key can be had at all - nothing is then trusted on read, and entries are written without a MAC.
    /// <para>
    /// This stops a file that was merely edited or planted (by a script, a sync tool, another account) from putting forged help text in front of the
    /// operator. It does not stop code running as this same user, which can ask DPAPI for the key just as this app does.
    /// </para>
    /// </summary>
    private byte[]? MacKey()
    {
        lock (_keyGate)
        {
            if (_macKeyResolved)
            {
                return _macKey;
            }

            _macKeyResolved = true;
            _macKey = _macKeyOverride is not null ? _macKeyOverride() : LoadOrCreateKey(FilePath + ".key");
            return _macKey;
        }
    }

    private byte[]? LoadOrCreateKey(string keyPath)
    {
        try
        {
            if (File.Exists(keyPath))
            {
                try
                {
                    var key = ProtectedData.Unprotect(File.ReadAllBytes(keyPath), _keyEntropy, DataProtectionScope.CurrentUser);
                    if (key.Length == KeyBytes)
                    {
                        return key;
                    }
                }
                catch (CryptographicException)
                {
                    // Not ours (or damaged): replaced below.
                }
            }

            var fresh = RandomNumberGenerator.GetBytes(KeyBytes);
            var directory = Path.GetDirectoryName(keyPath);
            if (!string.IsNullOrEmpty(directory))
            {
                _ = Directory.CreateDirectory(directory);
            }

            File.WriteAllBytes(keyPath, ProtectedData.Protect(fresh, _keyEntropy, DataProtectionScope.CurrentUser));
            return fresh;
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ reading

    private FileModel? TryRead()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            var model = JsonSerializer.Deserialize<FileModel>(DefenseClaw.Core.IO.SharedFile.ReadAllText(FilePath), JsonOptions);
            return IsUsable(model) ? model : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private bool IsUsable(FileModel? model) =>
        model is { Screens: not null, Cli: { } cli } &&
        model.Schema == _schema &&
        !string.IsNullOrWhiteSpace(cli.Exe) &&
        !string.IsNullOrWhiteSpace(cli.Version);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // What the file holds. Nullable throughout: the file is read from disk, and a hand-edited or
    // truncated one must fail IsUsable rather than a null dereference.
    private sealed class FileModel
    {
        public int Schema { get; set; }

        public FileCli? Cli { get; set; }

        public Dictionary<string, string>? Screens { get; set; }

        /// <summary>Hex HMAC-SHA256 per screen key (see <see cref="MacKey"/>); an entry without a matching one is not served.</summary>
        public Dictionary<string, string>? Macs { get; set; }
    }

    private sealed class FileCli
    {
        public string? Exe { get; set; }

        public long Length { get; set; }

        public long LastWriteUtcTicks { get; set; }

        public string? Version { get; set; }

        /// <summary>Only in a file whose owner keys it by the app's build as well.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AppBuild { get; set; }
    }
}
