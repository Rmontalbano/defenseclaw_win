using System.Collections.Concurrent;
using System.IO;

namespace DefenseClaw.App.Services.Wizards;

/// <summary>
/// Persists <see cref="SetupHelpProbe"/>'s successful help screens under the app's own local data
/// directory, so a relaunch against the same CLI build skips the phase-two fan-out (thirty-plus
/// ~0.8 s Python start-ups behind six at a time) instead of repeating it from zero every process.
/// <para>
/// <b>What makes an entry trustworthy.</b> The file records the <see cref="CliIdentity"/> it was
/// read from, and screens are served only when the CLI now installed has the same identity, resolved
/// with one <c>--version-json</c> call. A different identity, an unreadable or partial file, an
/// unknown <see cref="SchemaVersion"/>, or a CLI too old to report a version all mean "no cache":
/// nothing is served, nothing is trusted, the probes run exactly as they did before this cache
/// existed, and the next successful probe rewrites the file. A cache problem can therefore cost a
/// re-probe but never show a stale card.
/// </para>
/// <para>
/// <b>Only successes are stored,</b> the same rule the in-memory cache keeps: a failed probe is an
/// answer about a moment, not about the CLI. <see cref="Invalidate"/> (the hub's "Re-read catalog")
/// forgets everything, deletes the file, and stops reading it for the rest of the process, so a
/// refresh really does re-ask the CLI.
/// </para>
/// <para>
/// <b>Writes are batched and atomic.</b> Stores only mark the cache dirty; one write follows a
/// quiet <c>flushDelay</c>, so the fan-out costs one file write rather than thirty. The file is written
/// to a fixed temporary name and swapped into place, so a crash mid-write leaves the old file or none, never
/// half of one. Lines lost to a quit inside the delay are simply probed again next time. Nothing is
/// ever written under <c>~/.defenseclaw</c>: this is the app's own cache. The file itself, its MACs and the swap are
/// <see cref="SignedScreenFile"/>, shared with <see cref="RuntimeProbeDiskCache"/>.
/// </para>
/// </summary>
internal sealed class SetupHelpDiskCache
{
    /// <summary>Bump when the file's shape changes; a file with any other value is discarded.</summary>
    public const int SchemaVersion = 2;

    /// <summary>How long stores are coalesced before the file is rewritten.</summary>
    public static readonly TimeSpan DefaultFlushDelay = TimeSpan.FromSeconds(1);

    private readonly SignedScreenFile _file;
    private readonly Func<string, CancellationToken, Task<string?>> _resolveVersion;
    private readonly TimeSpan _flushDelay;
    private readonly object _gate = new();
    private readonly object _writeGate = new();

    private bool _loaded;
    private bool _readEnabled = true;
    private int _generation;

    // What the file said when it was read. Not trusted until its identity matches the installed CLI.
    private CliIdentity? _fileIdentity;
    private Dictionary<string, string>? _fileScreens;

    // What this process would write: screens proven against _writeIdentity, plus the file's own
    // screens once that identity has been shown to match.
    private CliIdentity? _writeIdentity;
    private Dictionary<string, string>? _writeScreens;
    private bool _dirty;
    private bool _flushScheduled;

    private Lazy<Task<CliIdentity?>>? _identity;
    private string? _identityExe;

    private readonly ConcurrentDictionary<Task, byte> _pendingStores = new();

    /// <param name="filePath">The cache file; its directory is created on the first write.</param>
    /// <param name="resolveVersion">
    /// (executable, token) → the CLI's own version string, or null when it cannot say. Null disables
    /// persistence for that CLI.
    /// </param>
    /// <param name="flushDelay">
    /// Coalescing window for writes. <see cref="Timeout.InfiniteTimeSpan"/> never flushes on its
    /// own; the caller must call <see cref="Flush"/> (tests).
    /// </param>
    /// <param name="macKey">
    /// The HMAC key source; a test replaces it. Default: a DPAPI-protected key file beside <paramref name="filePath"/>. Null from the
    /// source means no key: nothing is served from disk.
    /// </param>
    public SetupHelpDiskCache(
        string filePath,
        Func<string, CancellationToken, Task<string?>> resolveVersion,
        TimeSpan? flushDelay = null,
        Func<byte[]?>? macKey = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ArgumentNullException.ThrowIfNull(resolveVersion);

        _file = new SignedScreenFile(filePath, SchemaVersion, nameof(SetupHelpDiskCache), macKey);
        _resolveVersion = resolveVersion;
        _flushDelay = flushDelay ?? DefaultFlushDelay;
    }

    /// <summary><c>%LOCALAPPDATA%\DefenseClaw.App\cache\setup-help-cache.json</c>, beside the crash logs and update cache.</summary>
    public static string DefaultFilePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DefenseClaw.App",
        "cache",
        "setup-help-cache.json");

    public string FilePath => _file.FilePath;

    /// <summary>
    /// Bumped by <see cref="Invalidate"/>. A probe records it when it starts and hands it back with
    /// its result, so an answer that lands after a refresh is not written into the fresh cache.
    /// </summary>
    public int Generation
    {
        get
        {
            lock (_gate)
            {
                return _generation;
            }
        }
    }

    /// <summary>
    /// The persisted help text for <paramref name="key"/>, or null when there is none worth trusting.
    /// Starts resolving the CLI's identity in the background either way, so on a miss it is ready by
    /// the time the probe that follows needs it for <see cref="StoreAsync"/>; only a possible hit
    /// waits for it.
    /// </summary>
    public async Task<string?> TryGetAsync(string executable, string key)
    {
        var identity = IdentityFor(executable);

        string? candidate;
        int generation;
        lock (_gate)
        {
            EnsureLoaded();
            generation = _generation;
            candidate = _readEnabled && _fileScreens is not null && _fileScreens.TryGetValue(key, out var text)
                ? text
                : null;
        }

        if (candidate is null)
        {
            return null;
        }

        var installed = await identity.ConfigureAwait(false);

        lock (_gate)
        {
            if (generation != _generation || _fileScreens is null)
            {
                return null;
            }

            if (installed is null || !installed.SameAs(_fileIdentity))
            {
                // A different build (or one that cannot say what it is): nothing in the file is
                // about this CLI, so stop looking at it. The write side starts a fresh set.
                _fileScreens = null;
                _fileIdentity = null;
                return null;
            }

            AdoptFileScreens(installed);
            return candidate;
        }
    }

    /// <summary>
    /// Records a successful probe, without making the caller wait: the answer it belongs to is already
    /// in hand, and on a cold cache the CLI's identity - a second Python start-up, running alongside the
    /// first probe - may not be known yet. Ignored when the CLI has no identity to key it by, or when
    /// <paramref name="generation"/> is no longer current (the catalog was refreshed while the probe
    /// ran). Never throws; <see cref="WhenStoresCompleteAsync"/> is for tests that need to know it landed.
    /// </summary>
    public void Store(string executable, string key, string text, int generation)
    {
        var pending = StoreCoreAsync(executable, key, text, generation);
        if (pending.IsCompleted)
        {
            return;
        }

        _ = _pendingStores.TryAdd(pending, 0);
        _ = pending.ContinueWith(
            done => _pendingStores.TryRemove(done, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Completes when every <see cref="Store"/> made so far has been filed (not necessarily flushed).</summary>
    public Task WhenStoresCompleteAsync() => Task.WhenAll(_pendingStores.Keys);

    private async Task StoreCoreAsync(string executable, string key, string text, int generation)
    {
        if (string.IsNullOrWhiteSpace(text) || generation != Generation)
        {
            return;
        }

        var installed = await IdentityFor(executable).ConfigureAwait(false);
        if (installed is null)
        {
            return;
        }

        lock (_gate)
        {
            if (generation != _generation)
            {
                return;
            }

            AdoptFileScreens(installed);
            if (_writeIdentity is null || !_writeIdentity.SameAs(installed))
            {
                _writeIdentity = installed;
                _writeScreens = new Dictionary<string, string>(StringComparer.Ordinal);
            }

            _writeScreens![key] = text;
            _dirty = true;
        }

        ScheduleFlush();
    }

    /// <summary>
    /// Forgets everything: the loaded file, this process's pending screens, the resolved identity, and
    /// the file itself. Nothing is read from disk again in this process; the next stores start a new file.
    /// </summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _generation++;
            _readEnabled = false;
            _loaded = true;
            _fileIdentity = null;
            _fileScreens = null;
            _writeIdentity = null;
            _writeScreens = null;
            _dirty = false;
            _identity = null;
            _identityExe = null;
        }

        lock (_writeGate)
        {
            _file.Delete();
        }
    }

    /// <summary>Writes the pending screens now, if there are any. Returns true when a file was written.</summary>
    public bool Flush()
    {
        CliIdentity identity;
        Dictionary<string, string> screens;
        int generation;
        lock (_gate)
        {
            _flushScheduled = false;
            if (!_dirty || _writeIdentity is null || _writeScreens is null)
            {
                return false;
            }

            identity = _writeIdentity;
            screens = new Dictionary<string, string>(_writeScreens, StringComparer.Ordinal);
            generation = _generation;
            _dirty = false;
        }

        lock (_writeGate)
        {
            // A refresh that landed between the snapshot and here has already deleted the file
            // and cleared the pending set; do not put the forgotten screens back.
            if (Generation != generation)
            {
                return false;
            }

            return _file.Write(identity, screens);
        }
    }

    // ------------------------------------------------------------------ identity

    private Task<CliIdentity?> IdentityFor(string executable)
    {
        lock (_gate)
        {
            if (_identity is null || !string.Equals(_identityExe, executable, StringComparison.OrdinalIgnoreCase))
            {
                _identityExe = executable;
                _identity = new Lazy<Task<CliIdentity?>>(
                    () => Task.Run(() => ResolveIdentityAsync(executable)),
                    LazyThreadSafetyMode.ExecutionAndPublication);
            }

            return _identity.Value;
        }
    }

    private async Task<CliIdentity?> ResolveIdentityAsync(string executable)
    {
        try
        {
            var info = new FileInfo(executable);
            if (!info.Exists)
            {
                return null;
            }

            var version = await _resolveVersion(executable, CancellationToken.None).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(version)
                ? null
                : new CliIdentity(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks, version.Trim());
        }
#pragma warning disable CA1031 // A cache is an optimisation: whatever goes wrong here means "no identity", never a failed probe.
        catch (Exception)
        {
            return null;
        }
#pragma warning restore CA1031
    }

    // ------------------------------------------------------------------ load / write (call under _gate for the load)

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;

        // An entry that did not verify is a miss on its own; the ones that did are still served.
        if (_file.Read() is { Screens.Count: > 0 } stored)
        {
            _fileIdentity = stored.Identity;
            _fileScreens = stored.Screens;
        }
    }

    /// <summary>
    /// Once the file has been shown to describe the installed CLI, its screens join the set this
    /// process rewrites, so a partial warm-up adds to the file instead of replacing it.
    /// </summary>
    private void AdoptFileScreens(CliIdentity installed)
    {
        if (_fileScreens is null || !installed.SameAs(_fileIdentity))
        {
            return;
        }

        if (_writeIdentity is null || !_writeIdentity.SameAs(installed))
        {
            _writeIdentity = installed;
            _writeScreens = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        foreach (var (key, text) in _fileScreens)
        {
            _ = _writeScreens!.TryAdd(key, text);
        }
    }

    private void ScheduleFlush()
    {
        if (_flushDelay == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        lock (_gate)
        {
            if (_flushScheduled)
            {
                return;
            }

            _flushScheduled = true;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(_flushDelay).ConfigureAwait(false);
            _ = Flush();
        });
    }
}
