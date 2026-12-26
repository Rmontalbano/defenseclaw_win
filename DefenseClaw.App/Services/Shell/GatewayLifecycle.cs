using System.Diagnostics;
using System.Windows;
using DefenseClaw.App.Views.Shell;
using DefenseClaw.Core.Cli;
using DefenseClaw.Core.Install;
using DefenseClaw.GatewayAdmin.Contract;

namespace DefenseClaw.App.Services;

/// <summary>What a "Start gateway" button does with the current state: drawn or not, pressable or not, and its tooltip.</summary>
/// <param name="Visible">The gateway is down and a start makes sense to offer (stopped, degraded, or not yet known); false while it runs, holds a WSL relay, or is not installed.</param>
/// <param name="Enabled">The gate (<see cref="GatewayControl.Availability(GatewayAction, GatewaySnapshot, InstallationGuard)"/>) lets the start through.</param>
/// <param name="Tip">What the start does, or why it is off (the installation's sentence first).</param>
internal readonly record struct GatewayStartOffer(bool Visible, bool Enabled, string Tip)
{
    public static GatewayStartOffer Hidden { get; } = new(false, false, string.Empty);
}

/// <summary>A result line for a toast: the tray shows it, other surfaces ignore it (the Activity panel has the run).</summary>
internal sealed record GatewayLifecycleNotice(string Title, string Message, ToastLevel Level);

/// <summary>
/// The one implementation of "start / stop / restart the gateway from the shell": the availability gate, the review the operator must confirm, the
/// run through the CLI runner (so it is in Activity), the monitor poll that follows. The tray menu, the command palette and every "Start gateway"
/// button (the dashboard's degraded banner, the Overview's attention row, the tray flyout) call this and nothing else, so they cannot disagree
/// about when it is offered, what it reviews or what it runs. Nothing runs without the review confirming.
/// </summary>
internal sealed class GatewayLifecycle
{
    private readonly Func<GatewaySnapshot> _snapshot;
    private readonly InstallationGuard _installation;
    private readonly Func<IReadOnlyList<string>, Task<CliInvocation>> _run;
    private readonly Func<Task> _refresh;
    private readonly Action _markUserStopped;
    private readonly IGatewayAdministrator? _administrator;
    private readonly Func<bool>? _codexRunning;
    private readonly Action<string, string>? _recordActivity;
    private readonly Func<bool>? _upgradeRunning;
    private readonly object _stateGate = new();
    private GatewayActionState _state = GatewayActionState.Idle;
    private string _progressText = string.Empty;
    private long _claimId;
    private long _currentClaim;

    /// <summary>The claim of the shell action this lifecycle is running (UI thread only), so the review and run steps can move its phase on.</summary>
    private GatewayActionClaim? _activeClaim;

    /// <param name="administrator">
    /// "Run gateway as administrator" (null in a composition without it): while its mode is on, start and restart go through the helper after a
    /// review of what will run elevated, and stop tries the ordinary graceful stop first. The ordinary path is untouched when it is off.
    /// </param>
    /// <param name="snapshot">The gateway state the gate is judged against (the monitor's current one).</param>
    /// <param name="installation">Whether the installation may be changed; its sentence comes before any other reason.</param>
    /// <param name="run">Runs <c>defenseclaw-gateway</c> with an argv: <c>CliRunner.RunGatewayAsync</c>, or a fake. Never a real start in a test.</param>
    /// <param name="refresh">One monitor poll, so the headline follows the run.</param>
    /// <param name="markUserStopped">Remembers that the operator stopped the gateway, which vetoes the automatic start for the session.</param>
    /// <param name="codexRunning">Whether Codex is running now (null: never asked). While it is, every review carries the "Codex is running" warning (CUST-352).</param>
    /// <param name="recordActivity">Writes a line to Activity (title, text) for a start that did not hold; null where there is no Activity.</param>
    /// <param name="upgradeRunning">Whether a runtime upgrade holds the runner now (<c>CliRunner.IsUpgradeRunning</c>), asked before each elevated step; null: only the installation guard is asked.</param>
    public GatewayLifecycle(
        Func<GatewaySnapshot> snapshot,
        InstallationGuard installation,
        Func<IReadOnlyList<string>, Task<CliInvocation>> run,
        Func<Task> refresh,
        Action markUserStopped,
        IGatewayAdministrator? administrator = null,
        Func<bool>? codexRunning = null,
        Action<string, string>? recordActivity = null,
        Func<bool>? upgradeRunning = null)
    {
        _upgradeRunning = upgradeRunning;
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _installation = installation ?? throw new ArgumentNullException(nameof(installation));
        _run = run ?? throw new ArgumentNullException(nameof(run));
        _refresh = refresh ?? throw new ArgumentNullException(nameof(refresh));
        _markUserStopped = markUserStopped ?? throw new ArgumentNullException(nameof(markUserStopped));
        _administrator = administrator;
        _codexRunning = codexRunning;
        _recordActivity = recordActivity;
    }

    /// <summary>The service for the running app: the app's monitor, installation guard and runner.</summary>
    internal static GatewayLifecycle Create(AppServices services)
    {
        ArgumentNullException.ThrowIfNull(services);

        return new GatewayLifecycle(
            () => services.Monitor.Current,
            services.Installation,
            argv => services.Cli.RunGatewayAsync(argv),
            async () => _ = await services.Monitor.RefreshAsync().ConfigureAwait(true),
            () => services.GatewayAutoStart.MarkUserStopped(),
            services.GatewayAdmin,
            () => services.AgentProcesses.CodexRunning(),
            (title, message) => RecordInActivity(services, title, message),
            () => services.Cli.IsUpgradeRunning)
        {
            PostStartCheck = DefaultPostStartCheck,
        };
    }

    /// <summary>One Activity line for a start that did not hold: a finished entry with the reason as its failure, so the Activity panel shows it as failed.</summary>
    private static void RecordInActivity(AppServices services, string title, string message)
    {
        var entry = services.Cli.BeginExternalRun("DefenseClaw for Windows", new[] { "check", "gateway-stayed-up" }, title + ": " + message);
        services.Cli.CompleteExternalRun(entry, null, message, null);
    }

    /// <summary>Test seam: shows the review and says whether the operator confirmed it (default: the gateway-action dialog window).</summary>
    internal Func<Window?, GatewayAction, bool> Confirmer { get; set; } = static (owner, action) => GatewayActionDialog.Confirm(owner, action);

    /// <summary>Test seam: the review of what will run elevated (default: the same window, around the shared review control).</summary>
    internal Func<Window?, CommandReview, bool> ReviewConfirmer { get; set; } = static (owner, review) => GatewayActionDialog.Confirm(owner, review);

    /// <summary>Test seam: the wait between looks at whether an ordinary stop worked (default: a real second).</summary>
    internal Func<TimeSpan, Task> Delay { get; set; } = static span => Task.Delay(span);

    /// <summary>Test seam: posts UI notifications (default: dispatches onto <see cref="Application.Current"/> when present).</summary>
    internal Action<Action>? DispatchUi { get; set; }

    /// <summary>How long after a start or restart that exited 0 the gateway is looked at again (CUST-352): the 1.0 gateway listens and then exits a second later when a connector's setup fails.</summary>
    internal static readonly TimeSpan DefaultPostStartCheck = TimeSpan.FromSeconds(9);

    /// <summary>
    /// The wait before that second look; zero (the default of a lifecycle built by hand) turns it off. <see cref="Create"/> sets <see cref="DefaultPostStartCheck"/>.
    /// While it runs the action counts as running, and the "succeeded" notice waits for it: a start that did not hold is a warning, not a success.
    /// </summary>
    internal TimeSpan PostStartCheck { get; set; } = TimeSpan.Zero;

    /// <summary>How many times, <see cref="StopSettleInterval"/> apart, an ordinary stop that exited 0 is waited on before it is called failed and a stop as administrator is offered.</summary>
    internal int StopSettleAttempts { get; set; } = 16;

    /// <summary>Pause between looks when waiting for an ordinary stop that exited 0 to finish tearing down.</summary>
    internal TimeSpan StopSettleInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Raised with the result line of a run or a refusal; the tray turns it into a toast.</summary>
    public event EventHandler<GatewayLifecycleNotice>? Notice;

    /// <summary>Raised when the answer to <see cref="IsRunning"/> changes (a run began or ended); a button re-reads its offer.</summary>
    public event EventHandler? OfferChanged;

    /// <summary>Raised when <see cref="ProgressText"/> changes.</summary>
    public event EventHandler? ProgressChanged;

    /// <summary>True while any gateway action (the shell's, the automatic start, a Rerun) is under review or running; a second request is ignored.</summary>
    public bool IsRunning => ActionState.IsBusy;

    /// <summary>Live status line while a gateway action (run, wait, or post-start check) is in flight; empty when idle or waiting on a review dialog.</summary>
    public string ProgressText
    {
        get
        {
            lock (_stateGate)
            {
                return _progressText;
            }
        }
    }

    /// <summary>The one gateway-action state of the app (CUST-507).</summary>
    internal GatewayActionState ActionState
    {
        get
        {
            lock (_stateGate)
            {
                return _state;
            }
        }
    }

    /// <summary>
    /// The one guard point for every gateway action: takes the state for <paramref name="action"/> when it is idle, or returns null when another
    /// action holds it. The claim starts in <see cref="GatewayActionPhase.Reviewing"/> (<see cref="GatewayActionPhase.Running"/> for the automatic
    /// start, which has no review) and must be disposed when the action ends.
    /// </summary>
    internal GatewayActionClaim? TryBegin(GatewayAction? action, GatewayActionSource source)
    {
        GatewayActionClaim claim;
        lock (_stateGate)
        {
            if (_state.IsBusy)
            {
                return null;
            }

            var phase = source == GatewayActionSource.AutoStart ? GatewayActionPhase.Running : GatewayActionPhase.Reviewing;
            _currentClaim = ++_claimId;
            _state = new GatewayActionState(phase, action, source);
            claim = new GatewayActionClaim(this, _currentClaim);
        }

        RaiseOfferChanged();
        return claim;
    }

    internal void Advance(long claim, GatewayActionPhase phase)
    {
        lock (_stateGate)
        {
            if (claim != _currentClaim || !_state.IsBusy || phase == GatewayActionPhase.Idle)
            {
                return;
            }

            _state = _state with { Phase = phase };
        }
    }

    internal void End(long claim)
    {
        bool progressCleared;
        lock (_stateGate)
        {
            if (claim != _currentClaim)
            {
                return;
            }

            _currentClaim = 0;
            _state = GatewayActionState.Idle;
            progressCleared = _progressText.Length > 0;
            _progressText = string.Empty;
        }

        RaiseOfferChanged();
        if (progressCleared)
        {
            RaiseProgressChanged();
        }
    }

    private void SetProgress(string text)
    {
        lock (_stateGate)
        {
            if (string.Equals(_progressText, text, StringComparison.Ordinal))
            {
                return;
            }

            _progressText = text;
        }

        RaiseProgressChanged();
    }

    /// <summary>The buttons and progress bar that read <see cref="IsRunning"/> and <see cref="ProgressText"/> are on the UI thread; the automatic start ends on a pool thread.</summary>
    private void RaiseOfferChanged() => RaiseOnUi(OfferChanged);

    private void RaiseProgressChanged() => RaiseOnUi(ProgressChanged);

    private void RaiseOnUi(EventHandler? handler)
    {
        if (handler is null)
        {
            return;
        }

        if (DispatchUi is { } dispatch)
        {
            dispatch(() => handler.Invoke(this, EventArgs.Empty));
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            handler.Invoke(this, EventArgs.Empty);
            return;
        }

        if (dispatcher.HasShutdownStarted)
        {
            return;
        }

        try
        {
            _ = dispatcher.BeginInvoke(() => handler.Invoke(this, EventArgs.Empty));
        }
        catch (InvalidOperationException)
        {
            // Shutdown began between the check and the post.
        }
    }

    /// <summary>Whether a start or restart now goes through the administrator helper (the mode is on and this PC can do it).</summary>
    internal bool AdministratorPathActive => _administrator is { IsActive: true };

    /// <summary>Why the ordinary path must not be tried for <paramref name="action"/> (files an elevated gateway left behind), or null.</summary>
    internal string? NormalPathBlockedReason(GatewayAction action) =>
        AdministratorPathActive ? null : _administrator?.NormalPathBlockedReason(action);

    /// <summary>
    /// For an action run outside <see cref="RunAsync"/> under <paramref name="claim"/> (an Activity Rerun): the same check that a start or
    /// restart that exited 0 stays up, with the same notice and Activity line. Does nothing for a stop or when the check is off.
    /// </summary>
    internal async Task CheckStartHeldAsync(GatewayActionClaim claim, GatewayAction action, CliInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(invocation);
        if (invocation.ExitCode != 0 || action == GatewayAction.Stop || PostStartCheck <= TimeSpan.Zero)
        {
            return;
        }

        claim.Advance(GatewayActionPhase.Verifying);
        await VerifyStaysUpAsync(GatewayControl.Title(action), action).ConfigureAwait(true);
    }

    /// <summary>The words for a gateway action refused because another one holds the state.</summary>
    internal const string BusyText = "Another gateway start, stop or restart is running. Try again when it ends.";

    /// <summary>Why the in-app runtime upgrade cannot begin while a gateway action holds the state (any phase: review, run, post-start check).</summary>
    internal const string UpgradeBlockedText = "A gateway start, stop or restart is running. Wait for it to finish, then upgrade.";

    /// <summary>
    /// <see cref="UpgradeBlockedText"/> while any gateway action holds the state, else null: the runner's upgrade blocker
    /// (<c>CliRunner.UpgradeBlocker</c>). Takes only this lifecycle's own lock, which is never held while the runner's is taken.
    /// </summary>
    internal string? UpgradeBlockReason() => ActionState.IsBusy ? UpgradeBlockedText : null;

    /// <summary>Why the next elevated step must not run now: the installation's reason (a read-only install, an upgrade the guard knows of), or a runtime upgrade the runner holds.</summary>
    private string? StepBlockedReason(AdminPlan plan) =>
        plan.Review!.GuardedBy(_installation).BlockedReason
        ??(_upgradeRunning?.Invoke() == true ? CliRunner.UpgradeInProgressReason : null);

    /// <summary>The gateway state the gate is judged against: the monitor's current snapshot.</summary>
    public GatewaySnapshot Snapshot => _snapshot();

    /// <summary>The offer for <see cref="Snapshot"/>.</summary>
    public GatewayStartOffer StartOffer() => StartOffer(_snapshot(), _installation);

    /// <summary>
    /// The offer for <paramref name="snapshot"/>: drawn while the gateway is stopped, degraded or not yet known (the states
    /// <see cref="GatewayControl.Availability(GatewayAction, GatewaySnapshot)"/> lets a start through for), not while it runs, not for a WSL relay
    /// (a native start would run a second gateway; the WSL banner says what to do) and not when there is no install to start. Pressable when the gate
    /// says so, with the installation's sentence as the tooltip before any other reason.
    /// </summary>
    public static GatewayStartOffer StartOffer(GatewaySnapshot snapshot, InstallationGuard installation)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(installation);

        if (snapshot.State is not (AppGatewayState.Unknown or AppGatewayState.GatewayStopped or AppGatewayState.Degraded)
            || snapshot.WslGatewayDetected)
        {
            return GatewayStartOffer.Hidden;
        }

        var (allowed, reason) = GatewayControl.Availability(GatewayAction.Start, snapshot, installation);
        return new GatewayStartOffer(
            Visible: true,
            Enabled: allowed,
            Tip: allowed ? GatewayControl.Summary(GatewayAction.Start) + " Asks for confirmation first." : reason ?? "Not available right now.");
    }

    /// <summary>
    /// Start, stop or restart: the gate, the review, the run, the poll. Returns without doing anything when the gate says no (the reason is raised as
    /// a notice), when the operator declines the review, or when another action is running.
    /// </summary>
    /// <param name="action">Start, stop or restart.</param>
    /// <param name="owner">The window to centre the review over; the visible dashboard when null, else the screen.</param>
    public async Task RunAsync(GatewayAction action, Window? owner = null)
    {
        var administrator = _administrator is { IsActive: true } active ? active : null;
        var title = administrator is null ? GatewayControl.Title(action) : GatewayControl.AdministratorTitle(action);

        var (allowed, reason) = GatewayControl.Availability(action, _snapshot(), _installation);
        if (!allowed)
        {
            RaiseNotice(title, reason ?? "Not available right now.", ToastLevel.Info);
            return;
        }

        // The ordinary path with files that an elevated gateway left owned by Administrators: 1.x would refuse them, so the app says why first.
        if (administrator is null && _administrator?.NormalPathBlockedReason(action) is { } blocked)
        {
            RaiseNotice(title, blocked, ToastLevel.Info);
            return;
        }

        var claim = TryBegin(action, GatewayActionSource.Shell);
        if (claim is null)
        {
            // The shell's own second press stays silent, as it always was. The automatic start or a Rerun is not something the operator can see
            // from the button they pressed, so that one is said.
            if (ActionState.Source is GatewayActionSource.AutoStart or GatewayActionSource.Rerun)
            {
                RaiseNotice(title, BusyText, ToastLevel.Info);
            }

            return;
        }

        _activeClaim = claim;
        try
        {
            if (administrator is not null)
            {
                await RunAsAdministratorAsync(action, owner, administrator, title).ConfigureAwait(true);
                return;
            }

            var argv = GatewayControl.Argv(action);

            if (CommandTiers.Classify(argv) != CommandTier.ReadOnly && !Confirm(owner ?? VisibleDashboard(), action))
            {
                return;
            }

            claim.Advance(GatewayActionPhase.Running);
            SetProgress(ProgressLabel(action));

            // A confirmed Stop is the operator's word for the rest of the session: no automatic start follows it.
            if (action == GatewayAction.Stop)
            {
                _markUserStopped();
            }

            var invocation = await _run(argv).ConfigureAwait(true);
            if (invocation.ExitCode == 0 && action != GatewayAction.Stop && PostStartCheck > TimeSpan.Zero)
            {
                claim.Advance(GatewayActionPhase.Verifying);
                await VerifyStaysUpAsync(title, action).ConfigureAwait(true);
                return;
            }

            RaiseNotice(
                title,
                invocation.ExitCode == 0
                    ? GatewayControl.SucceededText(action)
                    : invocation.ExitCode is { } code
                        ? $"Exit code {code}. Output is in Activity."
                        : $"{invocation.FailureReason ?? "The command did not finish"}. See Activity.",
                invocation.ExitCode == 0 ? ToastLevel.Info : ToastLevel.Warning);
            await _refresh().ConfigureAwait(true);
        }
#pragma warning disable CA1031 // Any failure of the run or the poll is reported as a notice; this is called from button handlers.
        catch (Exception ex)
        {
            Trace.TraceWarning($"Gateway {GatewayControl.Verb(action)} failed: {ex.Message}");
            RaiseNotice("Gateway control failed", ex.Message, ToastLevel.Error);
        }
#pragma warning restore CA1031
        finally
        {
            _activeClaim = null;
            claim.Dispose();
        }
    }

    // ---- a start that holds ---------------------------------------------------------------------------------------

    /// <summary>
    /// The review of <paramref name="action"/>, with the "Codex is running" warning while Codex is (CUST-352). Without it the review is the gateway-action
    /// dialog as it always was; with it, the same review plus the bar, through the review dialog. The operator can still go ahead.
    /// </summary>
    private bool Confirm(Window? owner, GatewayAction action)
    {
        if (_codexRunning?.Invoke() != true)
        {
            return Confirmer(owner, action);
        }

        var review = GatewayActionDialog.ReviewFor(action) with { Warnings = new[] { CodexRunningWarning } };
        return ReviewConfirmer(owner, review);
    }

    internal static CommandReviewWarning CodexRunningWarning { get; } = new(AgentProcessProbe.CodexRunningTitle, AgentProcessProbe.CodexRunningMessage);

    /// <summary>
    /// A start or restart that exited 0 is judged after <see cref="PostStartCheck"/>, not at once: the gateway listens, then exits when a connector's
    /// setup fails. Still up, the notice says it succeeded. Down again, the notice is a warning that says why (gateway.log, as the monitor classified
    /// it) and the same words go to Activity. A gateway that has not answered yet but did not stop (still starting) is not called a failure.
    /// </summary>
    private async Task VerifyStaysUpAsync(string title, GatewayAction action)
    {
        SetProgress("Checking that the gateway stays up…");
        await _refresh().ConfigureAwait(true);
        await Delay(PostStartCheck).ConfigureAwait(true);
        await _refresh().ConfigureAwait(true);

        var snapshot = _snapshot();
        if (snapshot.State != AppGatewayState.GatewayStopped)
        {
            RaiseNotice(title, GatewayControl.SucceededText(action), ToastLevel.Info);
            return;
        }

        var reason = snapshot.LastFailure is { } failure
            ? failure.Describe()
            : "The gateway exited shortly after it started and its log gives no reason. Open Logs, then gateway.log.";
        var message = $"{GatewayControl.CommandText(action)} succeeded, but the gateway is not running again. {reason}";
        RaiseNotice(title, message, ToastLevel.Warning);
        try
        {
            _recordActivity?.Invoke(title, message);
        }
#pragma warning disable CA1031 // Activity is a courtesy line; the notice above is already out.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Trace.TraceWarning($"Gateway start check could not be recorded: {ex.Message}");
        }
    }

    // ---- administrator mode ---------------------------------------------------------------------------------------

    /// <summary>
    /// "Prepare administrator copy": the same review and step runner as a start, for the one step that puts the helper and a copy of the
    /// installed gateway in Program Files. Starts and stops nothing.
    /// </summary>
    public Task PrepareAdministratorCopyAsync(Window? owner = null) =>
        RunStandalonePlanAsync("Prepare administrator copy", static (admin, ct) => admin.PlanPrepareAsync(ct), owner);

    /// <summary>"Repair ownership": the reviewed step that gives files an elevated gateway made back to the user.</summary>
    public Task RepairOwnershipAsync(Window? owner = null) =>
        RunStandalonePlanAsync("Repair ownership", static (admin, ct) => admin.PlanRepairOwnershipAsync(ct), owner);

    private async Task RunStandalonePlanAsync(string title, Func<IGatewayAdministrator, CancellationToken, Task<AdminPlan>> planner, Window? owner)
    {
        if (_administrator is null)
        {
            RaiseNotice(title, "Run gateway as administrator is not available here.", ToastLevel.Info);
            return;
        }

        var claim = TryBegin(null, GatewayActionSource.Shell);
        if (claim is null)
        {
            return;
        }

        _activeClaim = claim;
        try
        {
            SetProgress($"Preparing {title}…");
            var plan = await planner(_administrator, CancellationToken.None).ConfigureAwait(true);
            if (await RunPlanAsync(plan, title, owner, _administrator).ConfigureAwait(true))
            {
                await _refresh().ConfigureAwait(true);
            }
        }
#pragma warning disable CA1031 // Called from button handlers: any failure is a notice.
        catch (Exception ex)
        {
            Trace.TraceWarning($"{title} failed: {ex.Message}");
            RaiseNotice(title, ex.Message, ToastLevel.Error);
        }
#pragma warning restore CA1031
        finally
        {
            _activeClaim = null;
            claim.Dispose();
        }
    }

    private async Task RunAsAdministratorAsync(GatewayAction action, Window? owner, IGatewayAdministrator administrator, string title)
    {
        if (action == GatewayAction.Stop)
        {
            if (administrator.Status is { GatewayRunningElevated: true, HelperTrusted: true, CopyTrusted: true })
            {
                SetProgress($"Preparing {title}…");
                var stopPlan = await administrator.PlanAsync(GatewayAction.Stop, CancellationToken.None).ConfigureAwait(true);
                if (await RunPlanAsync(stopPlan, title, owner, administrator, onConfirmed: _markUserStopped).ConfigureAwait(true))
                {
                    await _refresh().ConfigureAwait(true);
                }

                return;
            }

            await StopWithFallbackAsync(owner, administrator, title).ConfigureAwait(true);
            return;
        }

        SetProgress($"Preparing {title}…");
        var plan = await administrator.PlanAsync(action, CancellationToken.None).ConfigureAwait(true);
        if (await RunPlanAsync(plan, title, owner, administrator, quiet: PostStartCheck > TimeSpan.Zero).ConfigureAwait(true))
        {
            if (PostStartCheck > TimeSpan.Zero)
            {
                _activeClaim?.Advance(GatewayActionPhase.Verifying);
                await VerifyStaysUpAsync(title, action).ConfigureAwait(true);
                return;
            }

            await _refresh().ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Stop in administrator mode: when the running gateway is already known to be this app's elevated copy, stop goes straight to the elevated
    /// stop; otherwise the ordinary graceful stop runs first (the same review, the same run) with a short settle wait if it exited 0, and only
    /// if the gateway is still running is a stop as administrator planned, reviewed and asked for.
    /// </summary>
    private async Task StopWithFallbackAsync(Window? owner, IGatewayAdministrator administrator, string title)
    {
        if (!Confirm(owner ?? VisibleDashboard(), GatewayAction.Stop))
        {
            return;
        }

        _activeClaim?.Advance(GatewayActionPhase.Running);
        _markUserStopped();
        SetProgress("Stopping gateway…");
        var invocation = await _run(GatewayControl.Argv(GatewayAction.Stop)).ConfigureAwait(true);
        await _refresh().ConfigureAwait(true);

        if (invocation.ExitCode == 0)
        {
            for (var attempt = 0; _snapshot().IsRunning && attempt < StopSettleAttempts; attempt++)
            {
                SetProgress("Waiting for gateway to stop…");
                await Delay(StopSettleInterval).ConfigureAwait(true);
                await _refresh().ConfigureAwait(true);
            }
        }

        if (!_snapshot().IsRunning)
        {
            RaiseNotice(
                GatewayControl.Title(GatewayAction.Stop),
                invocation.ExitCode == 0 ? GatewayControl.SucceededText(GatewayAction.Stop) : "The gateway is no longer running.",
                ToastLevel.Info);
            return;
        }

        RaiseNotice(title, "The normal stop did not stop the gateway, which may run with administrator rights. Asking to stop it as administrator.", ToastLevel.Info);
        SetProgress($"Preparing {title}…");
        var plan = await administrator.PlanAsync(GatewayAction.Stop, CancellationToken.None).ConfigureAwait(true);
        if (await RunPlanAsync(plan, title, owner, administrator).ConfigureAwait(true))
        {
            await _refresh().ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The review and the steps of one plan. Nothing runs unless the plan was not refused, the installation may be changed, and the operator
    /// confirmed the review; each step is one prompt, and a step that did not succeed ends the run. True when every step succeeded.
    /// </summary>
    private async Task<bool> RunPlanAsync(
        AdminPlan plan,
        string title,
        Window? owner,
        IGatewayAdministrator administrator,
        bool quiet = false,
        Action? onConfirmed = null)
    {
        if (plan.Refusal is { } refusal)
        {
            RaiseNotice(title, refusal, ToastLevel.Info);
            return false;
        }

        var review = plan.Review!.GuardedBy(_installation);
        if (_codexRunning?.Invoke() == true && !review.Warnings.Any(static w => w.Title == AgentProcessProbe.CodexRunningTitle))
        {
            review = review with { Warnings = review.Warnings.Append(CodexRunningWarning).ToArray() };
        }

        if (review.BlockedReason is { } blocked)
        {
            RaiseNotice(title, blocked, ToastLevel.Info);
            return false;
        }

        SetProgress(string.Empty);
        if (!ReviewConfirmer(owner ?? VisibleDashboard(), review))
        {
            return false;
        }

        onConfirmed?.Invoke();
        _activeClaim?.Advance(GatewayActionPhase.Running);
        var last = string.Empty;
        var done = 0;
        foreach (var step in plan.Steps)
        {
            // Asked again before every step, not only at review: an upgrade (or a config change that made the install read-only) can begin while
            // an earlier step's prompt was open, and the next step must not run under it. The notice says how far the plan got.
            if (StepBlockedReason(plan) is { } stepBlocked)
            {
                var ran = done == 0 ? "Nothing was run." : $"Stopped after {done} of {plan.Steps.Count} steps.";
                RaiseNotice(title, $"{ran} {stepBlocked}", ToastLevel.Warning);
                await _refresh().ConfigureAwait(true);
                return false;
            }

            SetProgress(plan.Steps.Count > 1 ? $"Running {title} ({done + 1} of {plan.Steps.Count})…" : $"Running {title}…");
            var outcome = await administrator.ExecuteAsync(plan, step, CancellationToken.None).ConfigureAwait(true);
            if (!outcome.Succeeded && !outcome.Cancelled && step.Verb == AdminVerb.InstallHelper && done + 1 < plan.Steps.Count && administrator.Status.HelperTrusted)
            {
                // The update did not work, but the installed helper is still the file it installed: it does what was asked, as it did before.
                RaiseNotice(title, "The administrator helper was not updated, so the installed one is used. " + outcome.Message, ToastLevel.Warning);
                done++;
                continue;
            }

            if (!outcome.Succeeded)
            {
                RaiseNotice(title, outcome.Message, outcome.Cancelled ? ToastLevel.Info : ToastLevel.Warning);
                await _refresh().ConfigureAwait(true);
                return false;
            }

            last = outcome.Message;
            done++;
        }

        if (!quiet)
        {
            RaiseNotice(title, last, ToastLevel.Info);
        }

        return true;
    }

    private static string ProgressLabel(GatewayAction action) => action switch
    {
        GatewayAction.Start => "Starting gateway…",
        GatewayAction.Stop => "Stopping gateway…",
        _ => "Restarting gateway…",
    };

    private void RaiseNotice(string title, string message, ToastLevel level) =>
        Notice?.Invoke(this, new GatewayLifecycleNotice(title, message, level));

    /// <summary>The dashboard when it is showing: a review opened from the tray flyout or a banner is centred over it. Null (the screen) otherwise.</summary>
    private static Window? VisibleDashboard() =>
        Application.Current is { } app && app.Dispatcher.CheckAccess()
            ? app.Windows.OfType<MainWindow>().FirstOrDefault(static w => w.IsVisible && w.WindowState != WindowState.Minimized)
            : null;
}
