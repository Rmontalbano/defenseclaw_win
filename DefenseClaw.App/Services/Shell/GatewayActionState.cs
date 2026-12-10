namespace DefenseClaw.App.Services;

/// <summary>Where a gateway start, stop or restart is in its run (<see cref="GatewayActionState"/>).</summary>
internal enum GatewayActionPhase
{
    /// <summary>No gateway action is running.</summary>
    Idle = 0,

    /// <summary>A review is open; nothing has run yet.</summary>
    Reviewing,

    /// <summary>The command (or the elevated helper) is running.</summary>
    Running,

    /// <summary>The command finished; the app is checking that a started gateway stays up.</summary>
    Verifying,
}

/// <summary>Who began the gateway action.</summary>
internal enum GatewayActionSource
{
    /// <summary>The tray, the palette, a Start button, the administrator copy actions.</summary>
    Shell = 0,

    /// <summary>The one automatic start of a launch (<see cref="GatewayAutoStart"/>).</summary>
    AutoStart,

    /// <summary>An Activity Rerun of <c>defenseclaw-gateway start|stop|restart</c> (<see cref="CommandRerun"/>).</summary>
    Rerun,
}

/// <summary>
/// The one "gateway action in progress" state of the app, owned by <see cref="GatewayLifecycle"/> (CUST-507). The shell's actions, the automatic
/// start and an Activity Rerun of a gateway verb all take it through <see cref="GatewayLifecycle.TryBegin"/>, so two of them can never run at once,
/// the Start buttons are off while any of them runs, and the tray's offline and recovered toasts stay quiet for all of them.
/// </summary>
/// <param name="Phase">Where the action is.</param>
/// <param name="Action">Start, stop or restart; null for the administrator copy actions (prepare, repair ownership) and while idle.</param>
/// <param name="Source">Who began it; null while idle.</param>
internal sealed record GatewayActionState(GatewayActionPhase Phase, GatewayAction? Action, GatewayActionSource? Source)
{
    public static GatewayActionState Idle { get; } = new(GatewayActionPhase.Idle, null, null);

    public bool IsBusy => Phase != GatewayActionPhase.Idle;
}

/// <summary>
/// Holds <see cref="GatewayActionState"/> for one action. Disposing it returns the state to idle, once; a claim that is no longer the current one
/// changes nothing.
/// </summary>
internal sealed class GatewayActionClaim : IDisposable
{
    private readonly GatewayLifecycle _owner;
    private int _ended;

    internal GatewayActionClaim(GatewayLifecycle owner, long id)
    {
        _owner = owner;
        Id = id;
    }

    internal long Id { get; }

    /// <summary>Moves the action on (Reviewing to Running, Running to Verifying).</summary>
    public void Advance(GatewayActionPhase phase) => _owner.Advance(Id, phase);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _ended, 1) == 0)
        {
            _owner.End(Id);
        }
    }
}
