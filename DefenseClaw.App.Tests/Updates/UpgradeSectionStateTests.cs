using System.Security.Cryptography;
using DefenseClaw.App.Services;
using DefenseClaw.App.Services.Updates;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels.Updates;

namespace DefenseClaw.App.Tests.Updates;

/// <summary>
/// The legacy upgrade section's staging (CUST-507): a download that ends after the channel or the target moved is not staged under the new choice.
/// The script download is held mid-flight.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class UpgradeSectionStateTests : IDisposable
{
    private static readonly CosignStatus Ready = new()
    {
        Availability = CosignAvailability.OnPath,
        Path = @"C:\tools\cosign.exe",
        Detail = "cosign is on PATH.",
    };

    private readonly TempDirectory _temp = new();
    private readonly AppServices _services;
    private readonly StubHttpHandler _http = new();
    private readonly FakeCosign _cosign = new();

    public UpgradeSectionStateTests()
    {
        _services = TestServices.Create(_temp);
    }

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    private static UpdateCheckResult Check(string latest) =>
        new() { State = UpdateCheckState.UpdateAvailable, LatestVersion = latest, InstalledVersion = "0.8.9" };

    /// <summary>Holds the request for one asset until the test releases it; the rest go straight to the stub.</summary>
    private sealed class HeldAsset(HttpMessageHandler inner, string assetName) : DelegatingHandler(inner)
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Entered { get; } = new();

        public void Release() => _release.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (string.Equals(Uri.UnescapeDataString(request.RequestUri!.Segments[^1]), assetName, StringComparison.OrdinalIgnoreCase))
            {
                Entered.Set();
                await _release.Task.ConfigureAwait(false);
            }

            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    private (UpgradeSectionViewModel Section, HeldAsset Held) Build()
    {
        var script = new byte[20 * 1024];
        new Random(7).NextBytes(script);
        _http.Serve(UpgradeRunner.ScriptAssetName, script)
            .Serve(UpgradeRunner.ChecksumsAssetName, $"{Convert.ToHexString(SHA256.HashData(script)).ToLowerInvariant()}  {UpgradeRunner.ScriptAssetName}\n")
            .Serve(ChecksumsSignatureVerifier.BundleAssetName, "{\"synthetic\":\"bundle\"}");

        // The resolver script itself is held: the branch for the channel has been taken and its bytes are on their way.
        var held = new HeldAsset(_http, UpgradeRunner.ScriptAssetName);
        var staging = _temp.File("staging");
        var runner = new UpgradeRunner(_services.Cli, new HttpClient(held), staging, _cosign.VerifierOver(_http, staging));
        var section = UiThread.Run(() =>
        {
            var built = new UpgradeSectionViewModel(_services, runner, () => Task.FromResult(Ready)) { SelectedChannel = UpgradeChannel.ResolverScript };
            built.ApplyCheck(Check("0.8.10"));
            return built;
        });
        UiThread.WaitFor(() => section.CosignLabel != "Checking…", "the cosign probe");
        return (section, held);
    }

    [Fact]
    public async Task A_channel_switch_during_the_download_leaves_nothing_staged_for_the_new_channel()
    {
        var (section, held) = Build();
        try
        {
            var download = UiThread.Run(() => section.DownloadAndVerifyCommand.ExecuteAsync(null));
            Assert.True(held.Entered.Wait(TestTimeouts.Ceiling), "the script download did not start");

            UiThread.Run(() => section.SelectedChannel = UpgradeChannel.SetupInstaller);
            held.Release();
            await download;
            UiThread.Run(UiThread.Settle);

            UiThread.Run(() =>
            {
                Assert.False(section.IsStaged);
                Assert.False(section.IsStaging);
                Assert.Empty(section.CommandPreview);
                Assert.Empty(section.StagedPath);
            });
        }
        finally
        {
            UiThread.Run(section.Dispose);
        }
    }

    [Fact]
    public async Task A_new_target_during_the_download_leaves_nothing_staged_for_it()
    {
        var (section, held) = Build();
        try
        {
            var download = UiThread.Run(() => section.DownloadAndVerifyCommand.ExecuteAsync(null));
            Assert.True(held.Entered.Wait(TestTimeouts.Ceiling), "the script download did not start");

            UiThread.Run(() => section.ApplyCheck(Check("0.8.11")));
            held.Release();
            await download;
            UiThread.Run(UiThread.Settle);

            UiThread.Run(() =>
            {
                Assert.Equal("0.8.11", section.TargetVersion);
                Assert.False(section.IsStaged);
                Assert.Empty(section.CommandPreview);
            });
        }
        finally
        {
            UiThread.Run(section.Dispose);
        }
    }
}
