using System.Net;
using DefenseClaw.App.Services;
using DefenseClaw.App.Services.Updates;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels.Updates;

namespace DefenseClaw.App.Tests.Updates;

/// <summary>
/// The release-page fallback (when GitHub's API refuses or does not answer): only a 301/302 to this repository's
/// <c>/releases/tag/{X.Y.Z}</c> is accepted, the record it builds lists the upgrade's fixed files at their predictable URLs with no sizes,
/// and it is cached and shown as from the release page. Two fake handlers stand in for api.github.com and github.com: no request leaves the process.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class UpdateCheckFallbackTests : IDisposable
{
    private const string Repo = "https://github.com/cisco-ai-defense/defenseclaw/";
    private const string TagPage = Repo + "releases/tag/1.0.13";

    private readonly TempDirectory _temp = new();
    private readonly AppServices _services;

    public UpdateCheckFallbackTests() => _services = TestServices.Create(_temp);

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    /// <summary>Answers by exact URL and records every URL asked for. An unrouted URL is a test failure, not a 404: nothing may be asked that the test did not expect.</summary>
    private sealed class Routes : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpResponseMessage>> _routes = new(StringComparer.Ordinal);

        public List<string> Requested { get; } = [];

        public Routes Status(Uri url, HttpStatusCode status)
        {
            _routes[url.AbsoluteUri] = () => new HttpResponseMessage(status) { Content = new StringContent("{\"message\":\"API rate limit exceeded for 203.0.113.9.\"}") };
            return this;
        }

        public Routes Redirect(Uri url, string? location, HttpStatusCode status = HttpStatusCode.Found)
        {
            _routes[url.AbsoluteUri] = () =>
            {
                var response = new HttpResponseMessage(status);
                if (location is not null)
                {
                    response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
                }

                return response;
            };
            return this;
        }

        public Routes Json(Uri url, string json)
        {
            _routes[url.AbsoluteUri] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            return this;
        }

        public Routes Throw(Uri url, Exception exception)
        {
            _routes[url.AbsoluteUri] = () => throw exception;
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Requested.Add(url);
            return _routes.TryGetValue(url, out var route)
                ? Task.FromResult(route())
                : throw new InvalidOperationException("Unexpected request: " + url);
        }
    }

    private (UpdateChecker Checker, Routes Api, Routes Page, string CacheFile) Rig(string? cacheJson = null)
    {
        var cacheFile = _temp.File("cache-" + Guid.NewGuid().ToString("N") + ".json");
        if (cacheJson is not null)
        {
            File.WriteAllText(cacheFile, cacheJson);
        }

        var api = new Routes();
        var page = new Routes();
        var checker = new UpdateChecker(_services, new HttpClient(api), ownsHttpClient: true, cacheFilePath: cacheFile, releasePageHttpClient: new HttpClient(page));
        return (checker, api, page, cacheFile);
    }

    private static string ApiJson(string tag) =>
        $$"""
        {"tag_name":"{{tag}}","name":"DefenseClaw {{tag}}","published_at":"2026-12-11T00:00:00Z","html_url":"{{Repo}}releases/tag/{{tag}}",
         "assets":[{"name":"install.ps1","size":123456,"browser_download_url":"{{Repo}}releases/download/{{tag}}/install.ps1","content_type":"text/plain"}]}
        """;

    private static string StaleCacheJson(string tag, DateTimeOffset fetchedAt) =>
        $$"""
        {"tagName":"{{tag}}","htmlUrl":"{{Repo}}releases/tag/{{tag}}","assets":[],"fetchedAt":"{{fetchedAt:O}}"}
        """;

    // ------------------------------------------------------------------ success

    [Fact]
    public async Task A_rate_limited_api_falls_back_to_the_release_page_redirect()
    {
        var (checker, api, page, cacheFile) = Rig();
        using var owned = checker;
        api.Status(UpdateChecker.LatestReleaseEndpoint, HttpStatusCode.Forbidden);
        page.Redirect(UpdateChecker.LatestReleasePage, TagPage);

        var result = await checker.CheckAsync(forceRefresh: true);

        Assert.Equal([UpdateChecker.LatestReleaseEndpoint.AbsoluteUri], api.Requested);
        Assert.Equal([UpdateChecker.LatestReleasePage.AbsoluteUri], page.Requested);
        Assert.Equal(UpdateSource.ReleasePage, result.Source);
        Assert.Equal("1.0.13", result.LatestVersion);
        Assert.Equal(TagPage, result.HtmlUrl);
        Assert.Null(result.PublishedAt);
        Assert.False(result.FromCache);
        Assert.False(result.LiveCheckFailed);
        Assert.False(result.IsRateLimited);
        Assert.Null(result.FailureReason);
        Assert.Contains("Found on the release page.", result.Detail, StringComparison.Ordinal);

        // Exactly the files the install.ps1 upgrade fetches, at the URLs it builds itself, with no sizes.
        Assert.Equal(
            ["install.ps1", "checksums.txt", "checksums.txt.bundle", "checksums.txt.sig", "checksums.txt.pem"],
            result.Assets.Select(a => a.Name));
        Assert.All(result.Assets, a =>
        {
            Assert.Equal(0, a.Size);
            Assert.Equal(UpgradeRunner.AssetUrl("1.0.13", a.Name).AbsoluteUri, a.DownloadUrl);
            Assert.NotNull(UpdateChecker.TrustedRepoUrl(a.DownloadUrl));
        });
        Assert.Equal(UpgradeChannel.InstallScript, UpgradeRunner.SelectChannel(result.LatestVersion, result.Assets.Select(a => a.Name), UpgradeChannel.SetupInstaller));
        Assert.True(File.Exists(cacheFile));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData((HttpStatusCode)429)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Each_refusal_from_the_api_falls_back(HttpStatusCode status)
    {
        var (checker, api, page, _) = Rig();
        using var owned = checker;
        api.Status(UpdateChecker.LatestReleaseEndpoint, status);
        page.Redirect(UpdateChecker.LatestReleasePage, Repo + "releases/tag/v1.0.13", HttpStatusCode.MovedPermanently);

        var result = await checker.CheckAsync(forceRefresh: true);

        Assert.Equal(UpdateSource.ReleasePage, result.Source);
        Assert.Equal("v1.0.13", result.LatestVersion);
        Assert.Equal(Repo + "releases/download/v1.0.13/install.ps1", result.Assets[0].DownloadUrl);
    }

    [Fact]
    public async Task An_api_timeout_or_a_network_failure_falls_back_too()
    {
        foreach (var failure in new Exception[] { new TaskCanceledException("timed out"), new HttpRequestException("no route") })
        {
            var (checker, api, page, _) = Rig();
            using var owned = checker;
            api.Throw(UpdateChecker.LatestReleaseEndpoint, failure);
            page.Redirect(UpdateChecker.LatestReleasePage, TagPage);

            var result = await checker.CheckAsync(forceRefresh: true);

            Assert.Equal(UpdateSource.ReleasePage, result.Source);
            Assert.Equal("1.0.13", result.LatestVersion);
        }
    }

    // ------------------------------------------------------------------ the API path is unchanged

    [Fact]
    public async Task An_api_answer_never_touches_the_release_page_and_keeps_its_sizes()
    {
        var (checker, api, page, _) = Rig();
        using var owned = checker;
        api.Json(UpdateChecker.LatestReleaseEndpoint, ApiJson("1.0.13"));

        var result = await checker.CheckAsync(forceRefresh: true);

        Assert.Empty(page.Requested);
        Assert.Equal(UpdateSource.Api, result.Source);
        Assert.Equal("DefenseClaw 1.0.13", result.ReleaseName);
        Assert.Equal(123456, Assert.Single(result.Assets).Size);
        Assert.DoesNotContain("release page", result.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task An_api_answer_that_is_not_a_refusal_does_not_fall_back(HttpStatusCode status)
    {
        var (checker, api, page, _) = Rig();
        using var owned = checker;
        api.Status(UpdateChecker.LatestReleaseEndpoint, status);

        var result = await checker.CheckAsync(forceRefresh: true);

        Assert.Empty(page.Requested);
        Assert.Equal(UpdateCheckState.CheckFailed, result.State);
    }

    [Fact]
    public async Task An_unparsable_api_answer_does_not_fall_back()
    {
        var (checker, api, page, _) = Rig();
        using var owned = checker;
        api.Json(UpdateChecker.LatestReleaseEndpoint, "<html>not json</html>");

        var result = await checker.CheckAsync(forceRefresh: true);

        Assert.Empty(page.Requested);
        Assert.Equal(UpdateCheckState.CheckFailed, result.State);
    }

    [Fact]
    public async Task Without_a_release_page_client_there_is_no_fallback()
    {
        var api = new Routes().Status(UpdateChecker.LatestReleaseEndpoint, HttpStatusCode.Forbidden);
        using var checker = new UpdateChecker(_services, new HttpClient(api), ownsHttpClient: true, cacheFilePath: _temp.File("none.json"));

        var result = await checker.CheckAsync(forceRefresh: true);

        Assert.Equal(UpdateCheckState.CheckFailed, result.State);
        Assert.True(result.IsRateLimited);
        Assert.Single(api.Requested);
    }

    // ------------------------------------------------------------------ rejections

    public static TheoryData<string> RefusedLocations => new()
    {
        "https://evil.example/cisco-ai-defense/defenseclaw/releases/tag/1.0.13",                  // wrong host
        "https://github.com.evil.example/cisco-ai-defense/defenseclaw/releases/tag/1.0.13",       // look-alike host
        "https://github.com@evil.example/cisco-ai-defense/defenseclaw/releases/tag/1.0.13",       // user-info trick
        "https://user@github.com/cisco-ai-defense/defenseclaw/releases/tag/1.0.13",               // user-info on the right host
        "http://github.com/cisco-ai-defense/defenseclaw/releases/tag/1.0.13",                     // http scheme
        "https://github.com:8443/cisco-ai-defense/defenseclaw/releases/tag/1.0.13",               // non-default port
        "https://github.com/someone-else/defenseclaw/releases/tag/1.0.13",                        // another owner
        "https://github.com/cisco-ai-defense/defenseclaw-fork/releases/tag/1.0.13",               // another repo
        "https://github.com/Cisco-AI-Defense/defenseclaw/releases/tag/1.0.13",                    // another spelling of the owner
        "https://github.com/cisco-ai-defense/defenseclaw/releases",                               // no tag (a repo with no release)
        "https://github.com/cisco-ai-defense/defenseclaw/releases/tag/",                          // empty tag
        "https://github.com/cisco-ai-defense/defenseclaw/releases/tag/1.0.13/extra",              // extra segment
        "https://github.com/cisco-ai-defense/defenseclaw/releases/download/1.0.13/install.ps1",   // not a tag page
        "https://github.com/cisco-ai-defense/defenseclaw/tree/1.0.13",                            // not a release
        "https://github.com/cisco-ai-defense/defenseclaw/releases/tag/1.0.13?x=1",                // query
        "https://github.com/cisco-ai-defense/defenseclaw/releases/tag/1.0.13#top",                // fragment
        "https://github.com/cisco-ai-defense/defenseclaw/releases/tag/%2e%2e",                    // dot segment, encoded
        "https://github.com/cisco-ai-defense/defenseclaw/releases/tag/1.0.13%2F..%2F..",          // encoded slash
        "https://github.com/cisco-ai-defense/defenseclaw/releases/tag/1.0.13-rc1",                // prerelease tail: install.ps1 refuses it
        "https://github.com/cisco-ai-defense/defenseclaw/releases/tag/1.0",                       // not X.Y.Z
        "https://github.com/cisco-ai-defense/defenseclaw/releases/tag/01.0.13",                   // leading zero
        "https://github.com/cisco-ai-defense/defenseclaw/releases/tag/latest",                    // not a version
        "https://github.com/cisco-ai-defense/defenseclaw/releases/tag/1.0.13%20",                 // escaped space
        "/cisco-ai-defense/defenseclaw/releases/tag/1.0.13",                                      // relative
        "file:///C:/Windows/System32/calc.exe",                                                   // another scheme
    };

    [Theory]
    [MemberData(nameof(RefusedLocations))]
    public void A_redirect_anywhere_else_is_refused(string location)
    {
        var (tag, htmlUrl, problem) = UpdateChecker.ParseReleasePageRedirect(new Uri(location, UriKind.RelativeOrAbsolute));

        Assert.Null(tag);
        Assert.Null(htmlUrl);
        Assert.NotEmpty(problem);
    }

    [Theory]
    [InlineData("https://github.com/cisco-ai-defense/defenseclaw/releases/tag/1.0.13", "1.0.13")]
    [InlineData("https://github.com/cisco-ai-defense/defenseclaw/releases/tag/v2.10.0", "v2.10.0")]
    [InlineData("https://GitHub.com/cisco-ai-defense/defenseclaw/releases/tag/1.0.13", "1.0.13")]
    public void A_redirect_to_a_tag_page_of_this_repository_is_accepted(string location, string expected)
    {
        var (tag, htmlUrl, _) = UpdateChecker.ParseReleasePageRedirect(new Uri(location));

        Assert.Equal(expected, tag);
        Assert.Equal(Repo + "releases/tag/" + expected, htmlUrl);
    }

    [Theory]
    [MemberData(nameof(RefusedLocations))]
    public async Task A_refused_redirect_is_a_failed_check_and_writes_no_cache(string location)
    {
        var (checker, api, page, cacheFile) = Rig();
        using var owned = checker;
        api.Status(UpdateChecker.LatestReleaseEndpoint, HttpStatusCode.Forbidden);
        page.Redirect(UpdateChecker.LatestReleasePage, location);

        var result = await checker.CheckAsync(forceRefresh: true);

        Assert.Equal(UpdateCheckState.CheckFailed, result.State);
        Assert.True(result.LiveCheckFailed);
        Assert.True(result.IsRateLimited);
        Assert.Null(result.LatestVersion);
        Assert.Empty(result.Assets);
        Assert.Contains("The release page did not answer either", result.ErrorMessage, StringComparison.Ordinal);
        Assert.False(File.Exists(cacheFile));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.SeeOther)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Anything_but_a_301_or_302_is_a_failed_check_even_with_a_good_location(HttpStatusCode status)
    {
        var (checker, api, page, cacheFile) = Rig();
        using var owned = checker;
        api.Status(UpdateChecker.LatestReleaseEndpoint, HttpStatusCode.Forbidden);
        page.Redirect(UpdateChecker.LatestReleasePage, TagPage, status);

        var result = await checker.CheckAsync(forceRefresh: true);

        Assert.Equal(UpdateCheckState.CheckFailed, result.State);
        Assert.Contains($"HTTP {(int)status}", result.ErrorMessage, StringComparison.Ordinal);
        Assert.False(File.Exists(cacheFile));
    }

    [Fact]
    public async Task A_redirect_with_no_location_is_a_failed_check()
    {
        var (checker, api, page, _) = Rig();
        using var owned = checker;
        api.Status(UpdateChecker.LatestReleaseEndpoint, HttpStatusCode.Forbidden);
        page.Redirect(UpdateChecker.LatestReleasePage, location: null);

        var result = await checker.CheckAsync(forceRefresh: true);

        Assert.Equal(UpdateCheckState.CheckFailed, result.State);
    }

    [Fact]
    public async Task An_unreachable_release_page_is_a_failed_check()
    {
        var (checker, api, page, _) = Rig();
        using var owned = checker;
        api.Status(UpdateChecker.LatestReleaseEndpoint, HttpStatusCode.Forbidden);
        page.Throw(UpdateChecker.LatestReleasePage, new HttpRequestException("no route"));

        var result = await checker.CheckAsync(forceRefresh: true);

        Assert.Equal(UpdateCheckState.CheckFailed, result.State);
        Assert.Contains("github.com was unreachable", result.ErrorMessage, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the cache

    [Fact]
    public async Task Rate_limit_then_fallback_then_the_cache_serves_it_as_from_the_release_page_until_the_api_answers()
    {
        var (checker, api, page, cacheFile) = Rig(StaleCacheJson("1.0.12", DateTimeOffset.UtcNow.AddDays(-3)));
        using var owned = checker;
        api.Status(UpdateChecker.LatestReleaseEndpoint, HttpStatusCode.Forbidden);
        page.Redirect(UpdateChecker.LatestReleasePage, TagPage);

        // The stale cache is not used: the fallback got a current answer, and it replaces the cache.
        var first = await checker.CheckAsync();
        Assert.Equal("1.0.13", first.LatestVersion);
        Assert.False(first.FromCache);
        Assert.False(first.LiveCheckFailed);

        // Within 24 h the cached record is served with no request, still marked as from the release page, sizes still unknown.
        var second = await checker.CheckAsync();
        Assert.Single(api.Requested);
        Assert.Single(page.Requested);
        Assert.True(second.FromCache);
        Assert.False(second.LiveCheckFailed);
        Assert.Equal(UpdateSource.ReleasePage, second.Source);
        Assert.Equal("1.0.13", second.LatestVersion);
        Assert.All(second.Assets, a => Assert.Equal(0, a.Size));
        Assert.Contains("Found on the release page.", second.Detail, StringComparison.Ordinal);

        // An explicit check that the API answers replaces it with the full record.
        api.Json(UpdateChecker.LatestReleaseEndpoint, ApiJson("1.0.13"));
        var third = await checker.CheckAsync(forceRefresh: true);
        Assert.Equal(UpdateSource.Api, third.Source);
        Assert.Equal(123456, Assert.Single(third.Assets).Size);
        Assert.Single(page.Requested);
        Assert.Contains("\"source\":0", File.ReadAllText(cacheFile).Replace(" ", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task When_the_fallback_fails_too_the_stale_cache_is_the_last_good_answer_with_both_reasons()
    {
        var fetched = DateTimeOffset.UtcNow.AddDays(-3);
        var (checker, api, page, _) = Rig(StaleCacheJson("1.0.12", fetched));
        using var owned = checker;
        api.Status(UpdateChecker.LatestReleaseEndpoint, HttpStatusCode.Forbidden);
        page.Redirect(UpdateChecker.LatestReleasePage, "https://evil.example/x");

        var result = await checker.CheckAsync();

        Assert.True(result.FromCache);
        Assert.True(result.LiveCheckFailed);
        Assert.True(result.IsRateLimited);
        Assert.Equal("1.0.12", result.LatestVersion);
        Assert.Equal(fetched, result.CheckedAt);
        Assert.Equal(UpdateSource.Api, result.Source);
        Assert.Contains("The release page did not answer either", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cache_written_before_the_source_field_reads_as_from_the_api()
    {
        var (checker, _, page, _) = Rig(StaleCacheJson("1.0.12", DateTimeOffset.UtcNow.AddHours(-1)));
        using var owned = checker;

        var result = await checker.CheckAsync();

        Assert.True(result.FromCache);
        Assert.Equal(UpdateSource.Api, result.Source);
        Assert.Empty(page.Requested);
    }

    // ------------------------------------------------------------------ the Updates window

    [Fact]
    public void The_updates_window_says_what_a_release_page_record_cannot_tell()
    {
        UiThread.Run(() =>
        {
            using var vm = new UpdatesWindowViewModel(_services);
            vm.ApplyResult(new UpdateCheckResult
            {
                State = UpdateCheckState.UpdateAvailable,
                InstalledVersion = "0.8.10",
                LatestVersion = "0.8.11",
                Source = UpdateSource.ReleasePage,
                CheckedAt = DateTimeOffset.UtcNow,
                Assets = [new ReleaseAsset { Name = "checksums.txt", DownloadUrl = Repo + "releases/download/0.8.11/checksums.txt" }],
            });

            // The names are present by construction, so the inspector's report would say "published" and "no stubs": the window does not.
            vm.ApplyProvenance(new ProvenanceReport
            {
                ChecksumsAssetPresent = true,
                ChecksumsBundlePresent = true,
                ChecksumsSignaturePresent = true,
                ChecksumsCertificatePresent = true,
                ChecksumsEntryCount = 12,
            });

            Assert.Equal("Not known without GitHub's API", vm.AssetsSummary);
            Assert.Equal("Not verified yet", vm.SigstoreLabel);
            Assert.Equal("Neutral", vm.SigstoreBadgeKey);
            Assert.Equal("Neutral", vm.StubBadgeKey);
            Assert.StartsWith("Not checked.", vm.StubSummary, StringComparison.Ordinal);
            Assert.Equal("Unknown", vm.AuthenticodeLabel);
            Assert.Equal("12 checksum entries", vm.ChecksumsEntryCountText);

            // An API record afterwards gets the usual rows back.
            vm.ApplyResult(new UpdateCheckResult { State = UpdateCheckState.UpToDate, InstalledVersion = "0.8.11", LatestVersion = "0.8.11", Source = UpdateSource.Api, CheckedAt = DateTimeOffset.UtcNow });
            vm.ApplyProvenance(new ProvenanceReport { ChecksumsAssetPresent = true, ChecksumsBundlePresent = true });
            Assert.Equal("signature files published, not verified yet", vm.SigstoreLabel);
            Assert.Equal("0 assets", vm.AssetsSummary);
        });
    }
}
