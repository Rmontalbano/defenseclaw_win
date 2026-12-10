using DefenseClaw.GatewayAdmin.Contract;

namespace DefenseClaw.GatewayAdmin.Tests;

/// <summary>
/// A restart that stopped the gateway and then did not start it again must say the gateway is stopped, and must never say that no
/// gateway action was performed (CUST-507).
/// </summary>
public class HelperRestartStateTests
{
    /// <summary>A trusted, older copy and a running gateway: the restart stops first, then refreshes the copy.</summary>
    private static Rig RunningWithOldCopy(Action<Rig>? afterStop = null)
    {
        var rig = new Rig();
        rig.InstallCopyFiles(Rig.GatewayBytes.Reverse().ToArray());
        var running = true;
        rig.Running.Value = () => running;
        rig.Runner.Behaviour = request =>
        {
            if (request.Arguments[0] == "stop")
            {
                running = false;
                afterStop?.Invoke(rig);
            }

            return new ProcessOutcome(true, 0, false, new[] { "ok" }, null);
        };
        return rig;
    }

    [Fact]
    public void A_refresh_declined_after_the_stop_says_the_gateway_is_stopped()
    {
        var rig = RunningWithOldCopy();
        rig.Consent.Answer = false;

        var result = rig.Run(AdminVerb.Restart);

        Assert.Equal(AdminExit.Declined, result.ExitCode);
        Assert.Equal(new[] { "run:stop" }, rig.Runner.Events.Where(e => e.StartsWith("run:", StringComparison.Ordinal)).ToArray());
        Assert.Equal(AdminHelper.LeftStoppedLine, result.Lines[^1]);
    }

    [Fact]
    public void A_refresh_refused_after_the_stop_says_the_gateway_is_stopped()
    {
        // The manifest went stale: the refresh is refused after the old gateway already stopped.
        var rig = RunningWithOldCopy(r => r.WriteManifest(created: r.Clock.UtcNow.AddMinutes(-45)));

        var result = rig.Run(AdminVerb.Restart);

        Assert.Equal(AdminExit.Refused, result.ExitCode);
        Assert.Equal(AdminHelper.LeftStoppedLine, result.Lines[^1]);
    }

    [Fact]
    public void A_start_refused_after_the_stop_does_not_claim_nothing_was_done()
    {
        // Files in the data folder became owned by Administrators while the old gateway stopped: the start is refused.
        var rig = RunningWithOldCopy(r => r.Fs.AddFile(Path.Combine(Rig.Profile, ".defenseclaw", "gateway.pid"), new byte[] { 1 }, AdminAcl.Administrators));

        var result = rig.Run(AdminVerb.Restart);

        Assert.Equal(AdminExit.Refused, result.ExitCode);
        var all = rig.AllLines(result);
        Assert.Contains("Run Repair ownership first", all, StringComparison.Ordinal);
        Assert.DoesNotContain("No gateway action was performed", all, StringComparison.Ordinal);
        Assert.Equal(AdminHelper.LeftStoppedLine, result.Lines[^1]);
    }

    [Fact]
    public void An_error_after_the_stop_says_the_gateway_is_stopped()
    {
        var rig = RunningWithOldCopy(r => r.Fs.AfterOpen = path =>
        {
            if (string.Equals(path, r.Layout.InstalledGatewayPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("disk gone");
            }
        });

        var result = rig.Run(AdminVerb.Restart);

        Assert.Equal(AdminExit.Failed, result.ExitCode);
        Assert.Contains("Failed: disk gone", result.Lines);
        Assert.Equal(AdminHelper.LeftStoppedLine, result.Lines[^1]);
    }

    [Fact]
    public void A_start_that_fails_after_the_stop_says_the_gateway_is_stopped()
    {
        var rig = RunningWithOldCopy();
        var inner = rig.Runner.Behaviour;
        rig.Runner.Behaviour = request => request.Arguments[0] == "start"
            ? new ProcessOutcome(true, 1, false, new[] { "bind failed" }, null)
            : inner(request);

        var result = rig.Run(AdminVerb.Restart);

        Assert.Equal(AdminExit.Failed, result.ExitCode);
        Assert.Equal(AdminHelper.LeftStoppedLine, result.Lines[^1]);
    }

    [Fact]
    public void A_restart_that_never_stopped_anything_keeps_its_old_lines()
    {
        // Nothing running, refresh declined: nothing was stopped, so no stopped line.
        var rig = new Rig();
        rig.InstallCopyFiles(Rig.GatewayBytes.Reverse().ToArray());
        rig.Consent.Answer = false;

        var result = rig.Run(AdminVerb.Restart);

        Assert.Equal(AdminExit.Declined, result.ExitCode);
        Assert.DoesNotContain(AdminHelper.LeftStoppedLine, result.Lines);
    }

    [Fact]
    public void A_stop_that_fails_keeps_its_nothing_else_changed_line()
    {
        var rig = new Rig();
        rig.InstallCopyFiles(Rig.GatewayBytes.Reverse().ToArray());
        rig.Running.Value = () => true;
        rig.Runner.Behaviour = _ => new ProcessOutcome(true, 1, false, new[] { "access denied" }, null);

        var result = rig.Run(AdminVerb.Restart);

        Assert.Equal(AdminExit.Failed, result.ExitCode);
        Assert.Equal("The previous gateway did not stop. Nothing else was changed.", result.Lines[^1]);
    }

    [Fact]
    public void A_plain_start_refusal_still_says_no_action_was_performed()
    {
        var rig = new Rig(withCopy: true);
        rig.Running.Value = () => true;

        var result = rig.Run(AdminVerb.Start);

        Assert.Equal(AdminExit.Refused, result.ExitCode);
        Assert.EndsWith("No gateway action was performed.", result.Lines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void The_recorded_result_ends_with_the_stopped_line()
    {
        var rig = RunningWithOldCopy();
        rig.Consent.Answer = false;

        rig.Run(AdminVerb.Restart);

        Assert.Contains(AdminHelper.LeftStoppedLine, rig.Fs.Text(rig.Layout.ResultPath), StringComparison.Ordinal);
    }
}
