using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DefenseClaw.Core.Cli;
using DefenseClaw.Core.IO;

namespace DefenseClaw.App.Services.Updates;

/// <summary>Outcome bucket the Updates window keys its layout off.</summary>
public enum UpdateCheckState
{
    /// <summary>Before the first check completes.</summary>
    Unknown = 0,

    /// <summary>Installed version is the latest release (or newer — e.g. a pre-release build).</summary>
    UpToDate,

    /// <summary>A newer release is published on GitHub.</summary>
    UpdateAvailable,

    /// <summary>
    /// The check could not produce a trustworthy comparison — GitHub was unreachable, rate
    /// limited, or the installed version could not be determined. Never conflated with
    /// <see cref="UpToDate"/>: silence about updates is not the same as confirming there are
    /// none.
    /// </summary>
    CheckFailed,
}

/// <summary>Where a release record came from.</summary>
public enum UpdateSource
{
    /// <summary>GitHub's REST API (<c>api.github.com/…/releases/latest</c>): the full record, asset sizes included. The default, so a cache file written before the field existed reads as this.</summary>
    Api = 0,

    /// <summary>
    /// The release page's redirect (<c>github.com/…/releases/latest</c> → <c>…/releases/tag/{tag}</c>), used when the API refused or did not
    /// answer. Only the tag is learnt: the asset list is the fixed names the upgrade fetches, at their predictable URLs, sizes unknown (0).
    /// </summary>
    ReleasePage = 1,
}

/// <summary>One release asset, straight off the GitHub API — name and size only, never a
/// download of the bytes themselves unless a caller explicitly fetches a known-small sidecar.</summary>
public sealed record ReleaseAsset
{
    public required string Name { get; init; }

    /// <summary>Bytes, as GitHub's API listed them; 0 means unknown (a record found through <see cref="UpdateSource.ReleasePage"/> has no sizes).</summary>
    public long Size { get; init; }

    public string? DownloadUrl { get; init; }

    public string? ContentType { get; init; }
}

/// <summary>Result of one <see cref="UpdateChecker.CheckAsync"/> call.</summary>
public sealed record UpdateCheckResult
{
    public static readonly UpdateCheckResult NotCheckedYet = new()
    {
        State = UpdateCheckState.Unknown,
        Detail = "Update status has not been checked yet.",
    };

    public UpdateCheckState State { get; init; } = UpdateCheckState.Unknown;

    /// <summary>e.g. <c>0.8.7</c>. Null when it could not be determined.</summary>
    public string? InstalledVersion { get; init; }

    /// <summary>The latest release's tag, e.g. <c>v0.8.7</c> or <c>0.8.7</c>.</summary>
    public string? LatestVersion { get; init; }

    public string? ReleaseName { get; init; }

    public DateTimeOffset? PublishedAt { get; init; }

    public string? HtmlUrl { get; init; }

    public IReadOnlyList<ReleaseAsset> Assets { get; init; } = Array.Empty<ReleaseAsset>();

    /// <summary>True when the last GitHub fetch hit the API's rate limit (unauthenticated: 60/hour/IP).</summary>
    public bool IsRateLimited { get; init; }

    /// <summary>Human-readable explanation, always set for <see cref="UpdateCheckState.CheckFailed"/>.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Additional context — e.g. why comparison was ambiguous, or that data is stale.</summary>
    public string Detail { get; init; } = string.Empty;

    public DateTimeOffset CheckedAt { get; init; }

    /// <summary>True when this result came from the 24h on-disk cache rather than a live fetch.</summary>
    public bool FromCache { get; init; }

    /// <summary>Where the release record came from (the API, or the release page when the API refused); null when there is no record.</summary>
    public UpdateSource? Source { get; init; }

    /// <summary>
    /// True when this check asked GitHub and got no usable answer. A comparison on such a result is the last good one, read back from the
    /// cache (<see cref="CheckedAt"/> says when it was fetched): it is not a current answer, and no surface may show it as "Up to date".
    /// </summary>
    public bool LiveCheckFailed { get; init; }

    /// <summary>A comparison (up to date or update available) that is only the last good answer, because the live check failed.</summary>
    public bool IsStale => LiveCheckFailed && State is UpdateCheckState.UpToDate or UpdateCheckState.UpdateAvailable;

    public bool IsUpdateAvailable => State == UpdateCheckState.UpdateAvailable;

    /// <summary>Why the live check failed, in one short sentence: the rate limit, or the error. Null when it did not fail.</summary>
    public string? FailureReason => !LiveCheckFailed
        ? null
        : IsRateLimited
            ? UpdateChecker.RateLimitReason
            : ErrorMessage ?? "The release check failed.";
}

/// <summary>
/// Checks the installed DefenseClaw version against the latest GitHub release.
/// <para>
/// Reads only: one GET against <c>/releases/latest</c>, cached for 24h in
/// <c>%LOCALAPPDATA%</c> so a shell that polls this on every open does not burn through the
/// unauthenticated GitHub rate limit (60 requests/hour/IP). A 403/429 is treated as an
/// ordinary "try later" outcome, never an exception the caller has to guard against — and
/// falls back to a stale cache entry when one exists, rather than going blank.
/// </para>
/// <para>
/// The installed version comes from whichever of two read-only sources answers first: the
/// gateway's own <c>/health</c> provenance (already polled by <see cref="GatewayMonitor"/>,
/// so this is free), or the CLI via <see cref="CliRunner"/> when the gateway is not answering —
/// preferring the structured <c>defenseclaw --version-json</c> (0.8.10+) and falling back to
/// the older <c>defenseclaw --version</c> text only when that flag is not understood. Neither
/// path writes anything.
/// </para>
/// </summary>
public sealed class UpdateChecker : IDisposable
{
    public const string RepoOwner = "cisco-ai-defense";
    public const string RepoName = "defenseclaw";
    public const string UserAgentValue = "DefenseClaw-Windows-Companion";

    public static readonly Uri LatestReleaseEndpoint =
        new($"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest");

    /// <summary>
    /// The fallback when the API refuses: github.com answers this with a redirect to the latest release's tag page. Like the API's
    /// <c>/releases/latest</c>, it never points at a draft or a prerelease (GitHub excludes both), and this path cannot tell them apart
    /// anyway: it only ever reads the tag out of the redirect.
    /// </summary>
    public static readonly Uri LatestReleasePage =
        new($"https://github.com/{RepoOwner}/{RepoName}/releases/latest");

    /// <summary>
    /// The assets a record found through <see cref="UpdateSource.ReleasePage"/> lists: exactly the files the install.ps1 upgrade fetches
    /// (the script, checksums.txt and the three sigstore files cosign is given). Their URLs are the predictable
    /// <c>…/releases/download/{tag}/{name}</c> (<see cref="UpgradeRunner.AssetUrl"/>); sizes are unknown (0). Listing a name does not mean it
    /// exists: the upgrade downloads each by URL and treats a 404 as missing, and checks size, hash and signature on the bytes it got.
    /// </summary>
    internal static readonly IReadOnlyList<string> ReleasePageAssetNames =
    [
        UpgradeRunner.InstallScriptAssetName,
        UpgradeRunner.ChecksumsAssetName,
        ChecksumsSignatureVerifier.BundleAssetName,
        ChecksumsSignatureVerifier.SignatureAssetName,
        ChecksumsSignatureVerifier.CertificateAssetName,
    ];

    public static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(24);

    /// <summary>The status-line reason for a rate-limited check. GitHub's own message is not used: it names this machine's public IP.</summary>
    public const string RateLimitReason = "GitHub's API rate limit was reached.";

    /// <summary>
    /// How far ahead of this machine's clock a cache entry's <c>FetchedAt</c> may be before the entry is not trusted.
    /// A <c>FetchedAt</c> in the future makes "now minus fetched" negative, which is always inside
    /// <see cref="CacheLifetime"/>: such an entry would be served as fresh forever.
    /// </summary>
    public static readonly TimeSpan CacheClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>The only place a release link may point: this repository, on github.com, over https.</summary>
    public static string RepoUrlPrefix => $"https://github.com/{RepoOwner}/{RepoName}/";

    /// <summary>
    /// The normalised form of <paramref name="url"/> when it is an https link into this repository
    /// (<see cref="RepoUrlPrefix"/>), otherwise <c>null</c>. Release links come from GitHub's JSON or from the
    /// cache file on disk, and are then opened with the shell, pasted into copyable commands and, for the sidecar
    /// files, fetched: none of that should follow a link that names another scheme (<c>file:</c>, <c>ms-…:</c>),
    /// another host or another repository. Checked on the parsed address rather than the text, so dot segments,
    /// user-info tricks (<c>https://github.com@evil.example/…</c>) and a non-default port cannot pass a prefix test.
    /// </summary>
    public static string? TrustedRepoUrl(string? url) => TrustedRepoUrl(url, RepoOwner, RepoName);

    /// <summary>The same vetting for another repository on github.com (this app's own releases use it).</summary>
    internal static string? TrustedRepoUrl(string? url, string owner, string repo)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2048 ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort ||
            uri.UserInfo.Length > 0 ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.StartsWith($"/{owner}/{repo}/", StringComparison.Ordinal))
        {
            return null;
        }

        // A dot segment, spelled out or percent-encoded (%2e%2e), would be resolved by whatever opens the link — a
        // browser reads %2e as a dot — to a path outside the repository that the prefix test above never saw.
        foreach (var segment in uri.AbsolutePath.Split('/'))
        {
            if (Uri.UnescapeDataString(segment) is "." or "..")
            {
                return null;
            }

            // An encoded slash or backslash inside a segment is read as a separator by some servers and shells, so one segment
            // of the checked path can be several of the path actually requested.
            if (segment.Contains("%2f", StringComparison.OrdinalIgnoreCase) || segment.Contains("%5c", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return uri.AbsoluteUri;
    }

    /// <summary>
    /// <paramref name="value"/> as a PowerShell single-quoted string, quotes included: nothing inside single quotes is
    /// expanded, so a <c>$(…)</c>, a backtick or a <c>"</c> in a URL is text, not code. The single quote itself is
    /// doubled — and so are the four typographic single quotes, which PowerShell also treats as quote characters.
    /// </summary>
    internal static string PowerShellSingleQuoted(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var builder = new System.Text.StringBuilder(value.Length + 4).Append('\'');
        foreach (var c in value)
        {
            builder.Append(c);
            if (c is '\'' or '‘' or '’' or '‚' or '‛')
            {
                builder.Append(c);
            }
        }

        return builder.Append('\'').ToString();
    }

    private static readonly Regex VersionPattern =
        new(@"\d+\.\d+\.\d+(?:[-.][0-9A-Za-z.]+)?", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly AppServices _services;
    private readonly HttpClient _http;
    private readonly HttpClient? _releasePageHttp;
    private readonly bool _ownsHttpClient;
    private readonly string _cacheFilePath;

    /// <param name="httpClient">The API client (<see cref="CreateHttpClient"/>).</param>
    /// <param name="ownsHttpClient">Dispose both clients with this checker.</param>
    /// <param name="releasePageHttpClient">
    /// The client for the <see cref="LatestReleasePage"/> fallback. It must not follow redirects (<see cref="CreateReleasePageHttpClient"/>):
    /// the redirect itself is the answer. Null turns the fallback off.
    /// </param>
    public UpdateChecker(
        AppServices services,
        HttpClient httpClient,
        bool ownsHttpClient = false,
        string? cacheFilePath = null,
        HttpClient? releasePageHttpClient = null)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _releasePageHttp = releasePageHttpClient;
        _ownsHttpClient = ownsHttpClient;
        _cacheFilePath = cacheFilePath ?? DefaultCacheFilePath();
    }

    /// <summary>The checker the app runs: the API client, and the release-page client for the fallback, both owned by it.</summary>
    public static UpdateChecker CreateLive(AppServices services, HttpClient? apiHttpClient = null) =>
        new(services, apiHttpClient ?? CreateHttpClient(), ownsHttpClient: true, releasePageHttpClient: CreateReleasePageHttpClient());

    /// <summary>A client for <see cref="LatestReleasePage"/>: redirects are not followed, so the 302 and its Location come back as they are.</summary>
    public static HttpClient CreateReleasePageHttpClient(TimeSpan? timeout = null)
    {
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = timeout ?? TimeSpan.FromSeconds(15) }.WithBodyCap();
        http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgentValue);
        return http;
    }

    /// <summary>Builds an <see cref="HttpClient"/> with the headers GitHub's API requires/prefers.</summary>
    public static HttpClient CreateHttpClient(TimeSpan? timeout = null)
    {
        var http = new HttpClient { Timeout = timeout ?? TimeSpan.FromSeconds(15) }.WithBodyCap();
        http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgentValue);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        return http;
    }

    public static string DefaultCacheFilePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DefenseClaw.App",
        "updates",
        "latest-release-cache.json");

    /// <summary>
    /// Runs the check. Uses the on-disk cache when it is fresh, unless
    /// <paramref name="forceRefresh"/> is set (the window's "Check again" action).
    /// </summary>
    public async Task<UpdateCheckResult> CheckAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        var installedVersion = await ResolveInstalledVersionAsync(cancellationToken).ConfigureAwait(false);

        // TryReadCache already drops an entry stamped more than CacheClockSkew ahead of this clock (a clock stepped
        // back, or a forged file), so whatever survives may sit slightly in the future and still counts as fresh.
        var cached = TryReadCache();
        var cacheIsFresh = cached is not null && DateTimeOffset.UtcNow - cached.FetchedAt < CacheLifetime;

        if (!forceRefresh && cacheIsFresh)
        {
            return BuildResult(installedVersion, cached!, fromCache: true, isRateLimited: false, fetchError: null);
        }

        var (release, isRateLimited, fetchError, apiRefused) = await FetchLatestReleaseAsync(cancellationToken).ConfigureAwait(false);

        // The API refused (rate limit, 403/429, 5xx) or did not answer: ask the release page which tag is latest. Its record is cached
        // like an API answer, marked as from the release page: every reader re-vets its links, treats its sizes as unknown, and the
        // upgrade itself rebuilds every URL from the (validated) tag and verifies the bytes it downloads.
        if (release is null && apiRefused && _releasePageHttp is not null)
        {
            var (pageRelease, pageError) = await FetchFromReleasePageAsync(_releasePageHttp, cancellationToken).ConfigureAwait(false);
            if (pageRelease is not null)
            {
                Trace.TraceInformation($"update check: the API did not answer ({fetchError}); release {pageRelease.TagName} was read from the release page.");
            }
            else
            {
                Trace.TraceWarning($"update check: the API did not answer ({fetchError}) and the release page fallback failed: {pageError}");
                fetchError = $"{fetchError} The release page did not answer either: {pageError}";
            }

            release = pageRelease;
        }

        if (release is not null)
        {
            TryWriteCache(release);
            return BuildResult(installedVersion, release, fromCache: false, isRateLimited: false, fetchError: null);
        }

        // Live fetch failed. The stale cache still says what the last good check found (a newer release it saw is still worth
        // offering), but the result is marked LiveCheckFailed: it is the last good answer, not a current one, and every surface says so.
        if (cached is not null)
        {
            var result = BuildResult(installedVersion, cached, fromCache: true, isRateLimited, fetchError ?? "The release check failed.");
            var cachedAtText = cached.FetchedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
            return result with
            {
                LiveCheckFailed = true,
                Detail = isRateLimited
                    ? $"{RateLimitReason} Showing the last good check, from {cachedAtText}."
                    : $"The check failed. Showing the last good check, from {cachedAtText}.",
            };
        }

        return new UpdateCheckResult
        {
            State = UpdateCheckState.CheckFailed,
            InstalledVersion = installedVersion,
            IsRateLimited = isRateLimited,
            ErrorMessage = fetchError ?? "The release check failed for an unknown reason.",
            Detail = isRateLimited
                ? "GitHub's API rate limit (60 requests per hour per IP) was reached. Try again later."
                : fetchError ?? "The release check failed for an unknown reason.",
            CheckedAt = DateTimeOffset.UtcNow,
            FromCache = false,
            LiveCheckFailed = true,
        };
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _http.Dispose();
            _releasePageHttp?.Dispose();
        }
    }

    private UpdateCheckResult BuildResult(
        string? installedVersion,
        CachedRelease release,
        bool fromCache,
        bool isRateLimited,
        string? fetchError)
    {
        var (state, detail) = Compare(installedVersion, release.TagName);

        // Every link is re-checked on its way out, whether the release came from GitHub just now or from the cache file:
        // one that is not in this repository is dropped (the page cannot be opened, the asset cannot be downloaded)
        // and the detail line says so, rather than the window quietly working from an address nobody vetted.
        var htmlUrl = TrustedRepoUrl(release.HtmlUrl);
        var dropped = release.HtmlUrl is { Length: > 0 } && htmlUrl is null ? 1 : 0;
        var assets = new List<ReleaseAsset>();
        foreach (var asset in release.Assets ?? Array.Empty<ReleaseAsset>())
        {
            var downloadUrl = TrustedRepoUrl(asset.DownloadUrl);
            if (asset.DownloadUrl is { Length: > 0 } && downloadUrl is null)
            {
                dropped++;
            }

            assets.Add(asset with { DownloadUrl = downloadUrl });
        }

        if (dropped > 0)
        {
            detail += $" {dropped} release link{(dropped == 1 ? " was" : "s were")} not on {RepoUrlPrefix} and {(dropped == 1 ? "was" : "were")} ignored.";
        }

        var source = release.Source == UpdateSource.ReleasePage ? UpdateSource.ReleasePage : UpdateSource.Api;
        if (source == UpdateSource.ReleasePage)
        {
            detail += " Found on the release page. GitHub's API did not answer.";
        }

        return new UpdateCheckResult
        {
            Source = source,
            State = state,
            InstalledVersion = installedVersion,
            LatestVersion = release.TagName,
            ReleaseName = release.Name,
            PublishedAt = release.PublishedAt,
            HtmlUrl = htmlUrl,
            Assets = assets,
            IsRateLimited = isRateLimited,
            ErrorMessage = state == UpdateCheckState.CheckFailed ? (fetchError ?? detail) : fetchError,
            Detail = detail,
            CheckedAt = release.FetchedAt,
            FromCache = fromCache,
        };
    }

    /// <summary>
    /// Compares the installed version against the latest tag. Never guesses: an unparsable
    /// pair that is not an exact string match comes back as <see cref="UpdateCheckState.CheckFailed"/>
    /// with an honest explanation, rather than silently defaulting either way.
    /// </summary>
    internal static (UpdateCheckState State, string Detail) Compare(string? installed, string? latestTag)
    {
        if (string.IsNullOrWhiteSpace(latestTag))
        {
            return (UpdateCheckState.CheckFailed, "The latest release had no version tag.");
        }

        if (string.IsNullOrWhiteSpace(installed))
        {
            return (UpdateCheckState.CheckFailed,
                "Could not determine the installed version (gateway health carried none, and " +
                "'defenseclaw --version' did not return a parseable version).");
        }

        var normalizedInstalled = NormalizeVersion(installed);
        var normalizedLatest = NormalizeVersion(latestTag);

        if (string.Equals(normalizedInstalled, normalizedLatest, StringComparison.OrdinalIgnoreCase))
        {
            return (UpdateCheckState.UpToDate, $"Installed version {installed} matches the latest release.");
        }

        if (Version.TryParse(normalizedInstalled, out var installedVersion) &&
            Version.TryParse(normalizedLatest, out var latestVersion))
        {
            var comparison = installedVersion.CompareTo(latestVersion);
            if (comparison >= 0)
            {
                return (UpdateCheckState.UpToDate,
                    $"Installed version {installed} is the same as or newer than the latest release ({latestTag}).");
            }

            return (UpdateCheckState.UpdateAvailable,
                $"A newer release ({latestTag}) is available. Installed is {installed}.");
        }

        return (UpdateCheckState.CheckFailed,
            $"Installed version '{installed}' and latest tag '{latestTag}' could not be compared reliably.");
    }

    private static string NormalizeVersion(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length > 0 && (trimmed[0] == 'v' || trimmed[0] == 'V'))
        {
            trimmed = trimmed[1..];
        }

        var cut = trimmed.IndexOfAny(['-', '+']);
        return cut >= 0 ? trimmed[..cut] : trimmed;
    }

    /// <summary>
    /// Best-effort, read-only. Prefers the gateway's own answer (already polled, no extra
    /// process), but only when the port owner verified as the gateway: an unverified peer's
    /// <c>/health</c> version is never used (<see cref="GatewaySnapshot.TrustedBinaryVersion"/>).
    /// Falls back to a CLI call only when the gateway has never reported a trusted version —
    /// and within that fallback, prefers <c>defenseclaw --version-json</c> (0.8.10+) since it is
    /// structured and unambiguous; only when that misses (older CLIs predate the flag) does it
    /// fall back further to the human-readable <c>--version</c> text and regex extraction.
    /// </summary>
    private async Task<string?> ResolveInstalledVersionAsync(CancellationToken cancellationToken)
    {
        var fromHealth = _services.Monitor.Current.TrustedBinaryVersion;
        if (!string.IsNullOrWhiteSpace(fromHealth))
        {
            return fromHealth.Trim();
        }

        var fromVersionJson = await TryResolveVersionViaVersionJsonAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(fromVersionJson))
        {
            return fromVersionJson;
        }

        return await TryResolveVersionViaVersionFlagAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <c>defenseclaw --version-json</c> (supported starting with the 0.8.10 CLI) and
    /// parses its output via <see cref="TryParseVersionJson"/>. A non-zero exit code, unparsable
    /// output, or a blank <c>version</c> field are all treated as a miss — not an error — so the
    /// caller can fall back to <see cref="TryResolveVersionViaVersionFlagAsync"/> for older CLIs
    /// that predate the flag.
    /// </summary>
    private async Task<string?> TryResolveVersionViaVersionJsonAsync(CancellationToken cancellationToken)
    {
        try
        {
            var invocation = await _services.Cli
                .RunAsync(["--version-json"], cancellationToken: cancellationToken, options: new CliRunOptions { Background = true })
                .ConfigureAwait(false);

            if (invocation.ExitCode != 0)
            {
                return null;
            }

            var text = string.Join(
                Environment.NewLine,
                invocation.OutputLines.Select(l => l.Text));

            return TryParseVersionJson(text);
        }
        catch (CliNotFoundException)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable CA1031 // Best-effort version probe; any failure just means "unknown".
        catch (Exception)
        {
            return null;
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// Parses the output of <c>defenseclaw --version-json</c>, e.g.
    /// <c>{"name":"defenseclaw-cli","schema_version":1,"version":"0.8.10"}</c>. Tolerates extra
    /// fields (schema may grow); returns null for anything that is not a JSON object with a
    /// non-blank string <c>version</c> property, so the caller can fall back cleanly rather than
    /// propagate a parse exception.
    /// </summary>
    internal static string? TryParseVersionJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!document.RootElement.TryGetProperty("version", out var versionElement) ||
                versionElement.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var version = versionElement.GetString();
            return string.IsNullOrWhiteSpace(version) ? null : version.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Runs the older, human-readable <c>defenseclaw --version</c> and regex-extracts the
    /// version substring. Kept as the fallback for CLIs older than 0.8.10, which do not
    /// understand <c>--version-json</c> and would otherwise just error or print usage.
    /// </summary>
    private async Task<string?> TryResolveVersionViaVersionFlagAsync(CancellationToken cancellationToken)
    {
        try
        {
            var invocation = await _services.Cli
                .RunAsync(["--version"], cancellationToken: cancellationToken, options: new CliRunOptions { Background = true })
                .ConfigureAwait(false);

            if (invocation.ExitCode != 0)
            {
                return null;
            }

            var text = string.Join(
                Environment.NewLine,
                invocation.OutputLines.Select(l => l.Text));

            var match = VersionPattern.Match(text);
            return match.Success ? match.Value : null;
        }
        catch (CliNotFoundException)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable CA1031 // Best-effort version probe; any failure just means "unknown".
        catch (Exception)
        {
            return null;
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// One GET of the API's latest release. <c>ApiRefused</c> is true for the failures the release-page fallback is for: the API refused
    /// (403/429, the rate limit), failed on its side (5xx), or did not answer (unreachable, timed out). A 404, an unreadable or unparsable
    /// answer is not one of them: the fallback would only be guessing past a real answer.
    /// </summary>
    private async Task<(CachedRelease? Release, bool IsRateLimited, string? Error, bool ApiRefused)> FetchLatestReleaseAsync(
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseEndpoint);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            return (null, false, $"GitHub was unreachable: {ex.Message}", true);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, false, $"The request to GitHub timed out: {ex.Message}", true);
        }

        using (response)
        {
            string body;
            try
            {
                body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                // Over the client's body cap (ReadLimits.HttpBodyBytes) or cut off mid-body.
                return (null, false, $"GitHub's answer could not be read: {ex.Message}", false);
            }

            if (response.StatusCode is HttpStatusCode.Forbidden or (HttpStatusCode)429)
            {
                return (null, true, DescribeRateLimit(response, body), true);
            }

            if (!response.IsSuccessStatusCode)
            {
                return (null, false, $"GitHub returned HTTP {(int)response.StatusCode}: {SummarizeErrorBody(body)}", (int)response.StatusCode >= 500);
            }

            GitHubRelease? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<GitHubRelease>(body, JsonOptions);
            }
            catch (JsonException ex)
            {
                return (null, false, $"Could not parse the GitHub response: {ex.Message}", false);
            }

            if (parsed is null || string.IsNullOrWhiteSpace(parsed.TagName))
            {
                return (null, false, "GitHub's response had no usable release tag.", false);
            }

            var assets = (parsed.Assets ?? [])
                .Select(a => new ReleaseAsset
                {
                    Name = a.Name ?? "(unnamed asset)",
                    Size = a.Size,
                    DownloadUrl = a.BrowserDownloadUrl,
                    ContentType = a.ContentType,
                })
                .ToArray();

            var release = new CachedRelease
            {
                TagName = parsed.TagName,
                Name = parsed.Name,
                PublishedAt = parsed.PublishedAt,
                HtmlUrl = parsed.HtmlUrl,
                Assets = assets,
                FetchedAt = DateTimeOffset.UtcNow,
            };

            return (release, false, null, false);
        }
    }

    /// <summary>
    /// The fallback: GET <see cref="LatestReleasePage"/> without following redirects, and read the latest tag out of the redirect. Only a
    /// 301/302 whose Location is an https link into this repository (<see cref="TrustedRepoUrl(string?)"/>: github.com, default port, no
    /// user-info, no dot segments or encoded slashes) with exactly the path <c>/{owner}/{repo}/releases/tag/{tag}</c>, no query and no
    /// fragment, and a tag in install.ps1's own X.Y.Z shape (an optional leading v) is accepted. Anything else, a 200 included, is a failed
    /// check: never a guess. Nothing in the body is read.
    /// </summary>
    private static async Task<(CachedRelease? Release, string? Error)> FetchFromReleasePageAsync(HttpClient http, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleasePage);
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            return (null, $"github.com was unreachable: {ex.Message}");
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, $"The request to github.com timed out: {ex.Message}");
        }

        using (response)
        {
            if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.MovedPermanently))
            {
                return (null, $"github.com answered HTTP {(int)response.StatusCode}, not a redirect to a release.");
            }

            var (tag, htmlUrl, problem) = ParseReleasePageRedirect(response.Headers.Location);
            if (tag is null || htmlUrl is null)
            {
                return (null, problem);
            }

            var release = new CachedRelease
            {
                TagName = tag,
                HtmlUrl = htmlUrl,
                Assets = ReleasePageAssetNames
                    .Select(name => new ReleaseAsset { Name = name, Size = 0, DownloadUrl = UpgradeRunner.AssetUrl(tag, name).AbsoluteUri })
                    .ToArray(),
                FetchedAt = DateTimeOffset.UtcNow,
                Source = UpdateSource.ReleasePage,
            };

            return (release, null);
        }
    }

    /// <summary>
    /// The tag and the vetted tag-page link from the release page's redirect target, or a reason it is refused. See
    /// <see cref="FetchFromReleasePageAsync"/> for the rules; pure, so each refusal is tested on its own.
    /// </summary>
    internal static (string? Tag, string? HtmlUrl, string Problem) ParseReleasePageRedirect(Uri? location)
    {
        const string Refused = "The release page redirected somewhere that is not a release of this repository.";

        // GitHub sends an absolute Location. A relative one is not resolved: this path takes the redirect as GitHub gave it, or nothing.
        if (location is null || !location.IsAbsoluteUri)
        {
            return (null, null, Refused);
        }

        if (TrustedRepoUrl(location.OriginalString) is not { } trusted || !Uri.TryCreate(trusted, UriKind.Absolute, out var uri) ||
            uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            return (null, null, Refused);
        }

        var segments = uri.AbsolutePath.Split('/');
        if (segments is not ["", var owner, var repo, "releases", "tag", var tag] ||
            !string.Equals(owner, RepoOwner, StringComparison.Ordinal) ||
            !string.Equals(repo, RepoName, StringComparison.Ordinal))
        {
            return (null, null, Refused);
        }

        // The same rule the install.ps1 upgrade applies before it builds any URL: X.Y.Z (no leading zeros), an optional leading v, nothing else.
        if (!InstallScriptPlan.TryNormalizeVersion(tag, out _) || !UpgradeRunner.IsValidReleaseVersion(tag))
        {
            return (null, null, "The release page named a tag that is not a version number.");
        }

        return (tag, trusted, string.Empty);
    }

    private static string DescribeRateLimit(HttpResponseMessage response, string body)
    {
        var remaining = response.Headers.TryGetValues("X-RateLimit-Remaining", out var values)
            ? values.FirstOrDefault()
            : null;

        var message = SummarizeErrorBody(body);
        return remaining == "0"
            ? $"GitHub's API rate limit (60 requests per hour per IP) was reached. {message}".Trim()
            : $"GitHub rejected the request (HTTP {(int)response.StatusCode}). {message}".Trim();
    }

    private static string SummarizeErrorBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("message", out var message) &&
                message.ValueKind == JsonValueKind.String)
            {
                return message.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // Not a JSON error envelope; fall through to a truncated raw body.
        }

        return body.Length > 200 ? body[..200] + "…" : body;
    }

    private CachedRelease? TryReadCache()
    {
        try
        {
            if (!File.Exists(_cacheFilePath))
            {
                return null;
            }

            var json = DefenseClaw.Core.IO.SharedFile.ReadAllText(_cacheFilePath);
            var cached = JsonSerializer.Deserialize<CachedRelease>(json, JsonOptions);

            // Not "fresh forever": see CacheClockSkew. Ignored altogether, so it is not even a stale fallback.
            return cached is not null && cached.FetchedAt > DateTimeOffset.UtcNow + CacheClockSkew ? null : cached;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void TryWriteCache(CachedRelease release)
    {
        try
        {
            var directory = Path.GetDirectoryName(_cacheFilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(release, JsonOptions);
            File.WriteAllText(_cacheFilePath, json);
        }
        catch (IOException)
        {
            // Caching is an optimization; failing to write it is not fatal.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>What the 24h cache file holds — the fetched release, nothing about comparison.</summary>
    private sealed record CachedRelease
    {
        public required string TagName { get; init; }

        public string? Name { get; init; }

        public DateTimeOffset? PublishedAt { get; init; }

        public string? HtmlUrl { get; init; }

        public IReadOnlyList<ReleaseAsset> Assets { get; init; } = [];

        public DateTimeOffset FetchedAt { get; init; }

        /// <summary>Where the record came from; a file written before the field existed has none and reads as <see cref="UpdateSource.Api"/>.</summary>
        public UpdateSource Source { get; init; }
    }

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; init; }

        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("published_at")]
        public DateTimeOffset? PublishedAt { get; init; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; init; }

        [JsonPropertyName("assets")]
        public List<GitHubAsset>? Assets { get; init; }
    }

    private sealed class GitHubAsset
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("size")]
        public long Size { get; init; }

        [JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; init; }

        [JsonPropertyName("content_type")]
        public string? ContentType { get; init; }
    }
}
