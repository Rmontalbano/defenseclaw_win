using DefenseClaw.App.Services;

namespace DefenseClaw.App.Tests.GatewayAdmin;

/// <summary>
/// The administrator status cache: a toggle saved while a status read is in flight must not be lost, and an older read must never overwrite a
/// newer one (CUST-507).
/// </summary>
public sealed class GatewayAdminRefreshTests
{
    /// <summary>A rig whose next mode read takes the value, then waits until the test lets it go (a read that began before the save).</summary>
    private sealed class Held
    {
        private int _armed;

        public Held()
        {
            var deps = Rig.Dependencies;
            Service = new GatewayAdminService(new GatewayAdminDependencies
            {
                Supported = deps.Supported,
                ModeOn = ReadMode,
                SaveMode = deps.SaveMode,
                Snapshot = deps.Snapshot,
                InAppSession = deps.InAppSession,
                InstalledVersion = deps.InstalledVersion,
                Layout = deps.Layout,
                Fs = deps.Fs,
                Account = deps.Account,
                Elevation = deps.Elevation,
                Elevator = deps.Elevator,
                Release = deps.Release,
                Manifest = deps.Manifest,
                Stage = deps.Stage,
                EnvironmentNames = deps.EnvironmentNames,
                Clock = deps.Clock,
            });
        }

        public AdminRig Rig { get; } = new(helperInstalled: true, copyInstalled: true);

        public GatewayAdminService Service { get; }

        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public void ArmNextRead() => Volatile.Write(ref _armed, 1);

        private bool ReadMode()
        {
            var value = Rig.ModeOn;
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Entered.Set();
                Assert.True(Release.Wait(TimeSpan.FromSeconds(10)));
            }

            return value;
        }
    }

    private static Task<bool> WaitForStatus(GatewayAdminService service, Func<GatewayAdminStatus, bool> condition)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Changed += (_, _) =>
        {
            if (condition(service.Status))
            {
                done.TrySetResult(true);
            }
        };
        if (condition(service.Status))
        {
            done.TrySetResult(true);
        }

        return done.Task;
    }

    [Fact]
    public async Task A_toggle_saved_during_a_status_read_is_read_again()
    {
        var held = new Held();
        _ = await held.Service.RefreshAsync();
        Assert.False(held.Service.Status.ModeOn);

        held.ArmNextRead();
        held.Service.RequestRefresh();
        Assert.True(held.Entered.Wait(TimeSpan.FromSeconds(10)));

        // The read in flight took "off". The operator turns the mode on now; the old code dropped this request.
        Assert.True(held.Service.TrySetMode(true));
        var on = WaitForStatus(held.Service, s => s.ModeOn);
        held.Release.Set();

        var finished = await Task.WhenAny(on, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(on, finished);
        Assert.True(held.Service.Status.ModeOn);
        Assert.True(held.Service.Status.IsActive);
    }

    [Fact]
    public async Task IsActive_follows_the_switch_while_a_read_is_still_in_flight()
    {
        var held = new Held();
        _ = await held.Service.RefreshAsync();

        held.ArmNextRead();
        held.Service.RequestRefresh();
        Assert.True(held.Entered.Wait(TimeSpan.FromSeconds(10)));

        Assert.True(held.Service.TrySetMode(true));

        // The cached status still says off until the read runs again, but the path a start takes follows the switch now.
        Assert.True(held.Service.IsActive);
        Assert.True(held.Service.TrySetMode(false));
        Assert.False(held.Service.IsActive);

        held.Release.Set();
    }

    [Fact]
    public async Task An_older_read_never_overwrites_a_newer_one()
    {
        var held = new Held();
        _ = await held.Service.RefreshAsync();

        held.ArmNextRead();
        var older = held.Service.RefreshAsync();
        Assert.True(held.Entered.Wait(TimeSpan.FromSeconds(10)));

        held.Rig.ModeOn = true;
        var newer = await held.Service.RefreshAsync();
        Assert.True(newer.ModeOn);

        held.Release.Set();
        var olderResult = await older;

        Assert.True(held.Service.Status.ModeOn);
        Assert.True(olderResult.ModeOn);
    }
}
