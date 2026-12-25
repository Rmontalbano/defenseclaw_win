using DefenseClaw.Core.Config;
using DefenseClaw.Core.Gateway;
using DefenseClaw.Core.Gateway.Models;
using DefenseClaw.Core.Net;
using DefenseClaw.Core.Paths;

namespace DefenseClaw.Core.Install;

/// <summary>
/// The four states a Windows install can actually be in — every one of them observed on
/// real machines during 0.8.7 bring-up.
/// </summary>
public enum InstallState
{
    /// <summary>No <c>defenseclaw.exe</c> on PATH or in <c>%LOCALAPPDATA%\Programs\DefenseClaw\bin</c>.</summary>
    NotInstalled = 0,

    /// <summary>
    /// Binaries present but <c>~/.defenseclaw</c> has no config.yaml. The CLI answers
    /// "DefenseClaw is not initialized - run 'defenseclaw init' first." and exits 1.
    /// </summary>
    InstalledNotInitialized,

    /// <summary>Initialized, but nothing is listening on the API port.</summary>
    GatewayStopped,

    /// <summary>Sidecar answering on the API port.</summary>
    Running,
}

/// <summary>Full detection result, including the WSL coexistence flag.</summary>
public sealed record InstallStatus
{
    public required InstallState State { get; init; }

    /// <summary>
    /// True when the API port is owned by <c>wslrelay.exe</c>: the gateway answering is a
    /// WSL instance relayed onto Windows, not the native one. The app must say so rather
    /// than pretending the native install is healthy.
    /// </summary>
    public bool WslGatewayDetected { get; init; }

    public PortOwner? PortOwner { get; init; }

    /// <summary>
    /// Whether <see cref="PortOwner"/> is the DefenseClaw gateway from the install directory.
    /// Only <see cref="PortOwnerTrust.Gateway"/> may be sent the bearer token; everything else is
    /// read through <c>/health</c> alone. See <see cref="GatewayPeerVerifier"/>.
    /// </summary>
    public PortOwnerTrust OwnerTrust { get; init; }

    /// <summary>
    /// Which trusted gateway <see cref="PortOwner"/> is (the installed one, or this app's administrator copy);
    /// <see cref="GatewayPeerRoute.None"/> unless <see cref="OwnerTrust"/> is <see cref="PortOwnerTrust.Gateway"/>. Words only.
    /// </summary>
    public GatewayPeerRoute OwnerRoute { get; init; }

    public string? CliPath { get; init; }

    public string? GatewayCliPath { get; init; }

    /// <summary>Version reported by <c>/health</c> provenance, e.g. <c>0.8.7</c>.</summary>
    public string? BinaryVersion { get; init; }

    /// <summary>Raw outcome of the <c>/health</c> probe; null when it was not attempted.</summary>
    public GatewayStatus? HealthProbe { get; init; }

    /// <summary>
    /// The full <c>/health</c> result the probe got, so the caller does not have to GET it a
    /// second time. Null exactly when <see cref="HealthProbe"/> is: detection stops before the
    /// probe when the binaries are missing or the install is uninitialized, and a caller that
    /// still wants a health answer in those states fetches one itself.
    /// </summary>
    public GatewayResult<GatewayHealth>? Health { get; init; }

    public int Port { get; init; }

    /// <summary>Human-readable explanation for the status banner.</summary>
    public string Detail { get; init; } = string.Empty;

    public bool IsRunning => State == InstallState.Running;
}

/// <summary>
/// Composes paths, the gateway probe and the port owner lookup into a single answer for
/// the app's startup banner and tray icon.
/// <para>
/// <b>Which client, which port.</b> The instance-level client passed to the constructor is
/// only the default. A long-lived host whose <c>gateway.api_port</c> can change (the app
/// re-reads config.yaml while running) passes the client that is bound to the <i>same</i>
/// port per call — see <see cref="DetectAsync(int, IGatewayClient, CancellationToken)"/> — so
/// the port that is inspected for an owner and the port that is probed can never disagree.
/// </para>
/// <para>
/// <b>The port owner is looked up whether or not the port answers</b>, deliberately: the WSL
/// case this exists to catch is a relay that <i>answers</i> (<c>wslrelay.exe</c> forwards
/// <c>/health</c> to a gateway inside WSL), so skipping the lookup for a healthy-looking
/// port would hide exactly that. The lookup is a size query plus a fetch of the
/// <c>GetExtendedTcpTable</c> listener table per address family (IPv6 only if IPv4 had no
/// match), and is cheap next to the HTTP probe.
/// </para>
/// </summary>
public sealed class InstallStateDetector
{
    private readonly DefenseClawPaths _paths;
    private readonly IGatewayClient _gateway;
    private readonly IPortOwnerInspector _portInspector;
    private readonly GatewayPeerVerifier _peer;

    /// <param name="peer">
    /// The verifier the app's gateway client sends the token through, so that what this reports and what the client does cannot disagree (the
    /// app's own administrator copy used to be trusted by one and called a stranger by the other, CUST-362). Null builds one over
    /// <paramref name="paths"/> and the inspector that trusts only the installer's directories.
    /// </param>
    public InstallStateDetector(
        DefenseClawPaths paths,
        IGatewayClient gateway,
        IPortOwnerInspector? portInspector = null,
        GatewayPeerVerifier? peer = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _portInspector = portInspector ?? new PortOwnerInspector();
        _peer = peer ?? new GatewayPeerVerifier(_paths, _portInspector);
    }

    /// <summary>The verifier this detector judges the port's owner with; a caller that describes the owner uses the same one.</summary>
    public GatewayPeerVerifier PeerVerifier => _peer;

    /// <summary>Detects using the port from <paramref name="config"/>.</summary>
    public Task<InstallStatus> DetectAsync(DefenseClawConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        return DetectAsync(config.Gateway.ApiPort, _gateway, cancellationToken);
    }

    /// <summary>Detects on <paramref name="port"/> using the constructor's gateway client.</summary>
    public Task<InstallStatus> DetectAsync(
        int port = GatewaySection.DefaultApiPort,
        CancellationToken cancellationToken = default) =>
        DetectAsync(port, _gateway, cancellationToken);

    /// <summary>
    /// Detects on <paramref name="port"/>, probing <c>/health</c> through
    /// <paramref name="gateway"/>, which the caller guarantees is bound to that same port.
    /// The probe's full result comes back in <see cref="InstallStatus.Health"/>, so a poller
    /// needs one <c>GET /health</c> per cycle instead of two.
    /// </summary>
    public async Task<InstallStatus> DetectAsync(
        int port,
        IGatewayClient gateway,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(gateway);

        // On the pool: with nothing remembered (or a remembered "missing" after a manual Refresh invalidated it) a lookup waits for a PATH scan,
        // and a manual refresh reaches here on the UI thread.
        var (cliPath, gatewayCliPath) = await Task.Run(() => (_paths.CliPath, _paths.GatewayCliPath)).ConfigureAwait(false);
        var (owner, verdict) = JudgePort(port);
        var wslDetected = owner?.IsWslRelay ?? false;
        var trust = verdict.Trust;

        if (cliPath is null && gatewayCliPath is null)
        {
            return new InstallStatus
            {
                State = InstallState.NotInstalled,
                Port = port,
                PortOwner = owner,
                OwnerTrust = trust,
                OwnerRoute = verdict.Route,
                WslGatewayDetected = wslDetected,
                Detail = wslDetected
                    ? "DefenseClaw is not installed natively, but a WSL gateway is relaying port " +
                      $"{port} through {owner!.ProcessName}."
                    : "defenseclaw.exe was not found on PATH or in the installer's bin directory.",
            };
        }

        if (!_paths.IsInitialized)
        {
            return new InstallStatus
            {
                State = InstallState.InstalledNotInitialized,
                Port = port,
                CliPath = cliPath,
                GatewayCliPath = gatewayCliPath,
                PortOwner = owner,
                OwnerTrust = trust,
                OwnerRoute = verdict.Route,
                WslGatewayDetected = wslDetected,
                Detail = $"No config.yaml in {_paths.DataDirectory}. Run 'defenseclaw init' to set it up.",
            };
        }

        var health = await gateway.GetHealthAsync(cancellationToken).ConfigureAwait(false);

        // /health is unauthenticated on 0.8.7, so anything other than "unreachable"
        // means something is listening and answering.
        var running = health.Status != GatewayStatus.Unreachable;

        return new InstallStatus
        {
            State = running ? InstallState.Running : InstallState.GatewayStopped,
            Port = port,
            CliPath = cliPath,
            GatewayCliPath = gatewayCliPath,
            PortOwner = owner,
            OwnerTrust = trust,
            OwnerRoute = verdict.Route,
            WslGatewayDetected = wslDetected,
            HealthProbe = health.Status,
            Health = health,
            BinaryVersion = health.Value?.Provenance?.BinaryVersion,
            Detail = BuildDetail(running, port, owner, wslDetected, health, verdict),
        };
    }

    /// <summary>
    /// The port's verdict over every listener row on it, with the same rule the gateway client applies before it sends the token
    /// (<see cref="GatewayPeerVerifier.ClassifyAll"/>: the worst row decides), so the trust shown and the client's decision cannot disagree when
    /// several sockets share the port. The owner shown is the row that decided it (the first row when all are the gateway).
    /// </summary>
    private (PortOwner? Owner, PeerVerdict Verdict) JudgePort(int port)
    {
        var owners = _portInspector.FindListeners(port);
        if (owners.Count <= 1)
        {
            var only = owners.Count == 1 ? owners[0] : null;
            return (only, _peer.Judge(only));
        }

        PortOwner? firstOther = null;
        PortOwner? firstWsl = null;
        PeerVerdict? firstGatewayVerdict = null;
        var hasUnknown = false;

        foreach (var owner in owners)
        {
            var verdict = _peer.Judge(owner);
            switch (verdict.Trust)
            {
                case PortOwnerTrust.Other:
                    firstOther ??= owner;
                    break;
                case PortOwnerTrust.Unknown:
                    hasUnknown = true;
                    break;
                case PortOwnerTrust.WslRelay:
                    firstWsl ??= owner;
                    break;
                case PortOwnerTrust.Gateway:
                    firstGatewayVerdict ??= verdict;
                    break;
            }
        }

        if (firstOther is not null)
        {
            return (firstOther, new PeerVerdict(PortOwnerTrust.Other, GatewayPeerRoute.None));
        }

        if (hasUnknown)
        {
            return (owners[0], new PeerVerdict(PortOwnerTrust.Other, GatewayPeerRoute.None));
        }

        if (firstWsl is not null)
        {
            return (firstWsl, new PeerVerdict(PortOwnerTrust.WslRelay, GatewayPeerRoute.None));
        }

        return (owners[0], firstGatewayVerdict ?? new PeerVerdict(PortOwnerTrust.Gateway, GatewayPeerRoute.None));
    }

    private string BuildDetail(
        bool running,
        int port,
        PortOwner? owner,
        bool wslDetected,
        GatewayResult<GatewayHealth> health,
        PeerVerdict verdict)
    {
        var trust = verdict.Trust;
        if (wslDetected)
        {
            return $"Port {port} is owned by {owner?.ProcessName} (pid {owner?.Pid}). This is a WSL gateway " +
                   "relayed to Windows, not the native install.";
        }

        if (!running)
        {
            return $"Nothing is listening on 127.0.0.1:{port}. Start it with 'defenseclaw-gateway start'.";
        }

        // Something answers, but not the gateway we know: say so, and that nothing secret is sent.
        // (Unknown — no owner found — stays quiet: the lookup can miss, and it is not evidence.)
        if (trust == PortOwnerTrust.Other)
        {
            return $"Something is answering on 127.0.0.1:{port}, but {_peer.DescribeUntrusted(owner)}. " +
                   "The app reads only /health from it and sends it no credentials.";
        }

        // This app's own administrator gateway is named as such, so an elevated gateway the app started is never read as a stuck or foreign one.
        var who = verdict.Route == GatewayPeerRoute.AdministratorCopy
            ? "The administrator gateway started by this app is responding"
            : "Gateway responding";
        return health.IsOk
            ? $"{who} on 127.0.0.1:{port}."
            : $"{who} on 127.0.0.1:{port}, but /health returned {health.Status}: {health.ErrorMessage}";
    }
}
