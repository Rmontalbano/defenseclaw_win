using DefenseClaw.Core.Gateway;
using DefenseClaw.Core.Gateway.Models;
using DefenseClaw.Core.Install;
using DefenseClaw.Core.Net;
using DefenseClaw.Core.Paths;
using DefenseClaw.Tests.TestSupport;

namespace DefenseClaw.Tests;

/// <summary>
/// Install-state reads (CUST-507): the port owner shown is judged over every listener row with the client's own rule; the CLI lookup does not run
/// on the caller's thread; an install lock that goes away while it is being read is not reported. Synthetic paths and pids only.
/// </summary>
public sealed class InstallStateRaceTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private const string Bin = @"C:\fake\install\bin";
    private const string Installed = Bin + @"\defenseclaw-gateway.exe";
    private static readonly DateTime Started = new(2026, 10, 29, 8, 0, 0, DateTimeKind.Utc);

    private sealed class RowsInspector(params PortOwner[] rows) : IPortOwnerInspector
    {
        public PortOwner? FindListener(int port) => rows.Length > 0 ? rows[0] : null;

        public IReadOnlyList<PortOwner> FindListeners(int port) => rows;
    }

    private sealed class HealthyGateway : IGatewayClient
    {
        public Task<GatewayResult<GatewayHealth>> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(GatewayResult<GatewayHealth>.Ok(new GatewayHealth()));

        public Task<GatewayResult<GatewayStatusResponse>> GetStatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<GatewayResult<IReadOnlyList<GatewayAlert>>> GetAlertsAsync(int? limit = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<GatewayResult<IReadOnlyList<SkillEntry>>> GetSkillsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<GatewayResult<IReadOnlyList<McpEntry>>> GetMcpsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<GatewayResult<IReadOnlyList<ToolCatalogEntry>>> GetToolsCatalogAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<GatewayResult<IReadOnlyList<EnforcementEntry>>> GetEnforceBlockedAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<GatewayResult<IReadOnlyList<EnforcementEntry>>> GetEnforceAllowedAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static PortOwner Row(int pid, string name, string? image) =>
        new(pid, name, "127.0.0.1", 18970, image, 2, false, SocketCreatedUtc: Started.AddMilliseconds(300), ProcessCreatedUtc: Started);

    private static DefenseClawPaths Paths(string data, Func<string, bool>? fileExists = null) =>
        new(
            dataDirectory: data,
            binDirectory: Bin,
            searchPath: Array.Empty<string>(),
            fileExists: fileExists ?? (p => p.StartsWith(Bin, StringComparison.OrdinalIgnoreCase) || File.Exists(p)));

    [Fact]
    public async Task A_stranger_sharing_the_port_with_the_gateway_is_shown_as_the_client_judges_it()
    {
        using var temp = new TempDirectory();
        temp.Write("config.yaml", "config_version: 8\n");
        var paths = Paths(temp.Path);

        // The installed gateway is the first row; a stranger shares the port (SO_REUSEADDR). The client refuses the token on such a port.
        var inspector = new RowsInspector(Row(11524, "defenseclaw-gateway", Installed), Row(7777, "listener", @"C:\fake\other\listener.exe"));
        var verifier = new GatewayPeerVerifier(paths, inspector, currentSessionId: 2, userProfile: PeerFixtures.FakeProfile);
        var detector = new InstallStateDetector(paths, new HealthyGateway(), inspector, verifier);

        var status = await detector.DetectAsync(18970);

        Assert.Equal(verifier.ForPort(18970)(), status.OwnerTrust);
        Assert.Equal(PortOwnerTrust.Other, status.OwnerTrust);
        Assert.Equal(GatewayPeerRoute.None, status.OwnerRoute);
        Assert.Equal(7777, status.PortOwner!.Pid);
        Assert.Contains("sends it no credentials", status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_row_is_judged_as_before()
    {
        using var temp = new TempDirectory();
        temp.Write("config.yaml", "config_version: 8\n");
        var paths = Paths(temp.Path);
        var inspector = new RowsInspector(Row(11524, "defenseclaw-gateway", Installed));
        var verifier = new GatewayPeerVerifier(paths, inspector, currentSessionId: 2, userProfile: PeerFixtures.FakeProfile);

        var status = await new InstallStateDetector(paths, new HealthyGateway(), inspector, verifier).DetectAsync(18970);

        Assert.Equal(PortOwnerTrust.Gateway, status.OwnerTrust);
        Assert.Equal(GatewayPeerRoute.InstallDirectory, status.OwnerRoute);
        Assert.Equal("Gateway responding on 127.0.0.1:18970.", status.Detail);
    }

    [Fact]
    public async Task A_slow_cli_lookup_does_not_hold_the_caller()
    {
        using var temp = new TempDirectory();
        using var asked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var paths = Paths(temp.Path, p =>
        {
            if (p.StartsWith(Bin, StringComparison.OrdinalIgnoreCase))
            {
                asked.Set();
                _ = release.Wait(Bound);
            }

            return false;
        });
        var detector = new InstallStateDetector(paths, new HealthyGateway(), new RowsInspector());

        // The call returns a pending task while the lookup is held open; before the fix it blocked right here until the scan ended.
        using var returned = new ManualResetEventSlim();
        Task<InstallStatus>? pending = null;
        var caller = new Thread(() =>
        {
            pending = detector.DetectAsync(18970);
            returned.Set();
        })
        { IsBackground = true };
        caller.Start();

        var returnedWhileHeld = returned.Wait(Bound);
        Assert.True(asked.Wait(Bound));
        release.Set();
        Assert.True(returnedWhileHeld);
        Assert.True(caller.Join(Bound));
        Assert.Equal(InstallState.NotInstalled, (await pending!).State);
    }

    [Fact]
    public void A_lock_its_installer_removed_while_it_was_read_is_not_reported()
    {
        using var data = new TempDirectory();
        var path = data.File(InterruptedInstallLock.LockName);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "pid"), "4321\r\n");
        var now = new DateTimeOffset(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);
        Directory.SetLastWriteTimeUtc(path, (now - TimeSpan.FromMinutes(10)).UtcDateTime);

        // The installer finishes between the pid read and the process lookup: its lock is gone and so is its process.
        var finding = InterruptedInstallLock.Read(data.Path, now, _ =>
        {
            Directory.Delete(path, recursive: true);
            return null;
        });

        Assert.Null(finding);
    }
}
