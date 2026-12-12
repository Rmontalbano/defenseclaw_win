using System.Net;
using DefenseClaw.App.Services.Updates;
using DefenseClaw.App.Tests.TestSupport;

namespace DefenseClaw.App.Tests.Updates;

/// <summary>
/// The checker after a failed live lookup: the stale cache is still returned (it is the last good answer) but marked
/// <see cref="UpdateCheckResult.LiveCheckFailed"/>, so no surface shows it as a current "Up to date". Synthetic cache files and a fake
/// HTTP handler: no request leaves the process.
/// </summary>
public sealed class UpdateCheckStaleTests : IDisposable
{
    private const string Repo = "https://github.com/cisco-ai-defense/defenseclaw/";

    private readonly TempDirectory _temp = new();
    private readonly DefenseClaw.App.Services.AppServices _services;

    public UpdateCheckStaleTests() => _services = TestServices.Create(_temp);

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    private static string CacheJson(DateTimeOffset fetchedAt) =>
        $$"""
        {"tagName":"1.0.12","name":"1.0.12","htmlUrl":"{{Repo}}releases/tag/1.0.12","assets":[],"fetchedAt":"{{fetchedAt:O}}"}
        """;

    private UpdateChecker Checker(StubHttpHandler handler, string? cacheJson)
    {
        var cacheFile = _temp.File("cache-" + Guid.NewGuid().ToString("N") + ".json");
        if (cacheJson is not null)
        {
            File.WriteAllText(cacheFile, cacheJson);
        }

        return new UpdateChecker(_services, new HttpClient(handler), ownsHttpClient: true, cacheFilePath: cacheFile);
    }

    [Fact]
    public async Task A_rate_limit_with_a_stale_cache_returns_the_cache_marked_as_the_last_good_answer()
    {
        var fetched = DateTimeOffset.UtcNow.AddDays(-3);
        var handler = new StubHttpHandler().ServeStatus("latest", HttpStatusCode.Forbidden);
        using var checker = Checker(handler, CacheJson(fetched));

        var result = await checker.CheckAsync();

        Assert.True(result.FromCache);
        Assert.True(result.LiveCheckFailed);
        Assert.True(result.IsRateLimited);
        Assert.Equal("1.0.12", result.LatestVersion);
        Assert.Equal(fetched, result.CheckedAt);
        Assert.NotNull(result.ErrorMessage);
        Assert.Equal(UpdateChecker.RateLimitReason, result.FailureReason);
        Assert.StartsWith("GitHub's API rate limit was reached. Showing the last good check, from ", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_server_error_with_a_stale_cache_is_marked_too_and_gives_its_own_reason()
    {
        var handler = new StubHttpHandler().ServeStatus("latest", HttpStatusCode.BadGateway);
        using var checker = Checker(handler, CacheJson(DateTimeOffset.UtcNow.AddDays(-2)));

        var result = await checker.CheckAsync();

        Assert.True(result.LiveCheckFailed);
        Assert.False(result.IsRateLimited);
        Assert.StartsWith("GitHub returned HTTP 502", result.FailureReason, StringComparison.Ordinal);
        Assert.StartsWith("The check failed. Showing the last good check, from ", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failure_with_no_cache_is_a_failed_check_marked_as_such()
    {
        var handler = new StubHttpHandler().ServeStatus("latest", HttpStatusCode.Forbidden);
        using var checker = Checker(handler, cacheJson: null);

        var result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckState.CheckFailed, result.State);
        Assert.True(result.LiveCheckFailed);
        Assert.False(result.FromCache);
    }

    [Fact]
    public async Task A_fresh_cache_is_not_a_failure()
    {
        var handler = new StubHttpHandler();
        using var checker = Checker(handler, CacheJson(DateTimeOffset.UtcNow.AddHours(-1)));

        var result = await checker.CheckAsync();

        Assert.True(result.FromCache);
        Assert.False(result.LiveCheckFailed);
        Assert.Null(result.FailureReason);
        Assert.Empty(handler.Requested);
    }

    [Theory]
    [InlineData(UpdateCheckState.UpToDate, true, true)]
    [InlineData(UpdateCheckState.UpdateAvailable, true, true)]
    [InlineData(UpdateCheckState.CheckFailed, true, false)]
    [InlineData(UpdateCheckState.UpToDate, false, false)]
    public void Only_a_comparison_from_a_failed_check_is_stale(UpdateCheckState state, bool liveFailed, bool stale) =>
        Assert.Equal(stale, new UpdateCheckResult { State = state, LiveCheckFailed = liveFailed }.IsStale);
}
