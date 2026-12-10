using System.Diagnostics;
using System.Text.Json;

namespace DefenseClaw.Core.Audit;

/// <summary>
/// Which <c>audit.db</c> a saved tally belongs to: its full path, when the file was created (a rebuilt database is a new file) and its SQLite
/// <c>schema_version</c> (a migration may have renumbered rows or changed the columns the scan reads).
/// </summary>
public sealed record HookTotalsFingerprint(string Path, long CreatedUtcTicks, long SchemaVersion)
{
    public bool Matches(HookTotalsFingerprint? other) =>
        other is not null &&
        string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase) &&
        CreatedUtcTicks == other.CreatedUtcTicks &&
        SchemaVersion == other.SchemaVersion;
}

/// <summary>What the block scan had reached: the per-connector enforced-block tally, the watermark it had read up to, and how many hook rows that covered.</summary>
public sealed record HookTotalsCacheState(
    HookTotalsFingerprint Fingerprint,
    string MarkTimestamp,
    long MarkRowId,
    long Scanned,
    IReadOnlyDictionary<string, long> Blocks)
{
    /// <summary>The lone <c>hook_decision</c> walk (runtime 1.0.10+); null when it has walked nothing, as on an older runtime's database.</summary>
    public HookTotalsLoneState? Lone { get; init; }
}

/// <summary>
/// Where the lone <c>hook_decision</c> walk of <see cref="ConnectorHookTotalsReader"/> had got to: its watermark, how many lone rows it
/// counted, their calls and blocks per connector, and the fail-mode entries listed when it saved.
/// </summary>
public sealed record HookTotalsLoneState(
    string MarkTimestamp,
    long MarkRowId,
    long Scanned,
    IReadOnlyDictionary<string, long> Calls,
    IReadOnlyDictionary<string, long> Blocks,
    IReadOnlyList<string> Awaiting);

/// <summary>
/// The block tally of <see cref="ConnectorHookTotalsReader"/> kept on disk between launches (CUST-279), so a second launch resumes from the
/// watermark instead of re-reading every hook row of a multi-gigabyte database.
/// <para>
/// <b>Only ever the app's own cache folder</b> (<c>%LOCALAPPDATA%\DefenseClaw.App\cache</c>); a directory under a <c>.defenseclaw</c> folder is
/// refused. <b>Best effort:</b> a cache that cannot be read, is corrupt, or is of another version loads as "nothing", and a write that fails is
/// logged and dropped; neither can make a read fail. <b>Atomic:</b> written to a temp file beside the target, then moved over it, so a crash leaves
/// the old file or the new one, never half of one.
/// </para>
/// </summary>
public sealed class HookTotalsCacheStore
{
    public const string FileName = "hook-totals.json";

    private const int FormatVersion = 1;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly object _writeLock = new();

    /// <param name="directory">The folder the cache file lives in; created on the first save.</param>
    public HookTotalsCacheStore(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var full = Path.GetFullPath(directory);
        foreach (var segment in full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (string.Equals(segment, ".defenseclaw", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("The hook-totals cache never lives under the DefenseClaw data directory.", nameof(directory));
            }
        }

        Directory = full;
        FilePath = Path.Combine(full, FileName);
    }

    public string Directory { get; }

    public string FilePath { get; }

    /// <summary>The saved state, or null when there is none, it is unreadable, corrupt, of another format, or inconsistent.</summary>
    public HookTotalsCacheState? Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            var dto = JsonSerializer.Deserialize<Dto>(File.ReadAllText(FilePath), Json);
            if (dto is null || dto.Version != FormatVersion || string.IsNullOrEmpty(dto.Path) || dto.Blocks is null ||
                dto.Scanned < 0 || dto.MarkRowId < -1 || dto.MarkTimestamp is null)
            {
                return null;
            }

            var blocks = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var (connector, count) in dto.Blocks)
            {
                if (count < 0 || count > dto.Scanned)
                {
                    return null;
                }

                blocks[connector] = count;
            }

            return new HookTotalsCacheState(
                new HookTotalsFingerprint(dto.Path, dto.CreatedUtcTicks, dto.SchemaVersion),
                dto.MarkTimestamp,
                dto.MarkRowId,
                dto.Scanned,
                blocks)
            {
                Lone = LoadLone(dto),
            };
        }
#pragma warning disable CA1031 // A cache is an optimisation: whatever is wrong with it, the answer is a full catch-up.
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidOperationException)
#pragma warning restore CA1031
        {
            Trace.TraceWarning($"hook totals cache: ignored an unreadable cache: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>Writes <paramref name="state"/> atomically (temp file, then replace). Returns false, having changed nothing, when the write failed.</summary>
    public bool Save(HookTotalsCacheState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var dto = new Dto
        {
            Version = FormatVersion,
            Path = state.Fingerprint.Path,
            CreatedUtcTicks = state.Fingerprint.CreatedUtcTicks,
            SchemaVersion = state.Fingerprint.SchemaVersion,
            MarkTimestamp = state.MarkTimestamp,
            MarkRowId = state.MarkRowId,
            Scanned = state.Scanned,
            Blocks = new Dictionary<string, long>(state.Blocks, StringComparer.OrdinalIgnoreCase),
        };
        if (state.Lone is { } lone)
        {
            dto.LoneMarkTimestamp = lone.MarkTimestamp;
            dto.LoneMarkRowId = lone.MarkRowId;
            dto.LoneScanned = lone.Scanned;
            dto.LoneCalls = new Dictionary<string, long>(lone.Calls, StringComparer.OrdinalIgnoreCase);
            dto.LoneBlocks = new Dictionary<string, long>(lone.Blocks, StringComparer.OrdinalIgnoreCase);
            dto.LoneAwaiting = [.. lone.Awaiting];
        }

        var temp = FilePath + "." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".tmp";
        try
        {
            lock (_writeLock)
            {
                _ = System.IO.Directory.CreateDirectory(Directory);
                File.WriteAllText(temp, JsonSerializer.Serialize(dto, Json));
                ReplaceWithRetry(temp, FilePath);
            }

            return true;
        }
#pragma warning disable CA1031 // See Load: a failed write costs the next launch a catch-up, nothing else.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
#pragma warning restore CA1031
        {
            Trace.TraceWarning($"hook totals cache: could not write the cache: {ex.GetType().Name}");
            TryDelete(temp);
            return false;
        }
    }

    /// <summary>
    /// Moves the temp file over the cache. A scanner or indexer that has the old file open for a moment makes the replace fail with a
    /// sharing violation; a few short retries ride that out instead of losing the slice (the next launch would rescan it).
    /// </summary>
    private static void ReplaceWithRetry(string temp, string target)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, target, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < ReplaceAttempts && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(ReplaceRetryDelay);
            }
        }
    }

    private const int ReplaceAttempts = 5;
    private static readonly TimeSpan ReplaceRetryDelay = TimeSpan.FromMilliseconds(25);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left behind; the next save overwrites a temp of the same name.
        }
    }

    /// <summary>
    /// The lone part of a saved cache, or null when there is none or it does not add up (each lone row is one call of one connector, and a
    /// connector's blocks are among its calls). A bad lone part costs a lone catch-up only; the connector-hook tally beside it still loads.
    /// </summary>
    private static HookTotalsLoneState? LoadLone(Dto dto)
    {
        if (dto.LoneMarkTimestamp is null || dto.LoneCalls is null || dto.LoneBlocks is null || dto.LoneScanned < 0 || dto.LoneMarkRowId < -1)
        {
            return null;
        }

        long sum = 0;
        foreach (var (connector, calls) in dto.LoneCalls)
        {
            if (calls < 0 || (dto.LoneBlocks.TryGetValue(connector, out var blocks) && (blocks < 0 || blocks > calls)))
            {
                return null;
            }

            sum += calls;
        }

        foreach (var connector in dto.LoneBlocks.Keys)
        {
            if (!dto.LoneCalls.ContainsKey(connector))
            {
                return null;
            }
        }

        if (sum != dto.LoneScanned)
        {
            return null;
        }

        return new HookTotalsLoneState(
            dto.LoneMarkTimestamp,
            dto.LoneMarkRowId,
            dto.LoneScanned,
            new Dictionary<string, long>(dto.LoneCalls, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, long>(dto.LoneBlocks, StringComparer.OrdinalIgnoreCase),
            dto.LoneAwaiting?.ToArray() ?? []);
    }

    private sealed class Dto
    {
        public int Version { get; set; }

        public string? Path { get; set; }

        public long CreatedUtcTicks { get; set; }

        public long SchemaVersion { get; set; }

        public string? MarkTimestamp { get; set; }

        public long MarkRowId { get; set; }

        public long Scanned { get; set; }

        public Dictionary<string, long>? Blocks { get; set; }

        // Since runtime 1.0.12 support (CUST-506): absent in an older cache file, which then loads with no lone part.
        public string? LoneMarkTimestamp { get; set; }

        public long LoneMarkRowId { get; set; } = -1;

        public long LoneScanned { get; set; }

        public Dictionary<string, long>? LoneCalls { get; set; }

        public Dictionary<string, long>? LoneBlocks { get; set; }

        public List<string>? LoneAwaiting { get; set; }
    }
}
