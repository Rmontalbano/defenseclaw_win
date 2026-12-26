using System.IO;
using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.GatewayAdmin.Contract;

namespace DefenseClaw.App.Tests.GatewayAdmin;

/// <summary>An app that ships a newer helper than the one in Program Files replaces it, reviewed and with a prompt, before it is used (CUST-542).</summary>
public sealed class HelperUpdateTests
{
    private const string Staged = @"C:\TestApp\DefenseClaw.GatewayAdmin.exe";

    private static AdminRig Rig(int revision = 0, bool copy = true)
    {
        var rig = new AdminRig(copyInstalled: copy) { ModeOn = true };
        rig.InstallOtherHelper(revision);
        return rig;
    }

    private static AdminVerb[] Verbs(AdminPlan plan)
    {
        Assert.Null(plan.Refusal);
        return plan.Steps.Select(static s => s.Verb).ToArray();
    }

    [Fact]
    public async Task An_older_helper_is_reported_as_trusted_but_outdated()
    {
        var status = await Rig().Service.RefreshAsync();

        Assert.True(status.HelperTrusted);
        Assert.True(status.HelperOutdated);
        Assert.StartsWith("On. The administrator copy matches the installed gateway.", status.Headline, StringComparison.Ordinal);
        Assert.EndsWith(GatewayAdminStatus.HelperOutdatedSentence, status.Headline, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HelperRevision.Current)]     // the same helper from another build
    [InlineData(HelperRevision.Current + 1)] // a newer one
    public async Task A_helper_that_is_not_older_is_used_as_it_is(int revision)
    {
        var rig = Rig(revision);

        Assert.False((await rig.Service.RefreshAsync()).HelperOutdated);
        Assert.Equal(new[] { AdminVerb.Start }, Verbs(await rig.Service.PlanAsync(GatewayAction.Start, CancellationToken.None)));
        Assert.Contains("Nothing to prepare", (await rig.Service.PlanPrepareAsync(CancellationToken.None)).Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_helper_next_to_the_app_the_installed_one_keeps_working()
    {
        var rig = Rig();
        rig.Stage.Helper = null;

        Assert.False((await rig.Service.RefreshAsync()).HelperOutdated);
        Assert.Equal(new[] { AdminVerb.Restart }, Verbs(await rig.Service.PlanAsync(GatewayAction.Restart, CancellationToken.None)));
    }

    [Fact]
    public async Task The_file_that_is_already_installed_is_never_offered_again()
    {
        // A helper next to the app that is not from this build records its own older revision; offering it again after it was installed would never end.
        var rig = Rig();
        rig.Stage.Helper = new StagedHelper(Staged, AdminRig.Sha(AdminRig.Helper.Reverse().ToArray()));

        Assert.False((await rig.Service.RefreshAsync()).HelperOutdated);
    }

    [Fact]
    public async Task A_helper_left_over_from_another_build_is_not_offered()
    {
        // It may be older itself, or not know install-helper: every start would fail on it while the installed helper is in order.
        var rig = Rig();
        rig.Stage.Helper = rig.Stage.Helper! with { IsThisBuild = false };

        Assert.False((await rig.Service.RefreshAsync()).HelperOutdated);
        Assert.Equal(new[] { AdminVerb.Start }, Verbs(await rig.Service.PlanAsync(GatewayAction.Start, CancellationToken.None)));
    }

    [Fact]
    public void A_helper_is_of_this_build_when_it_carries_the_apps_version()
    {
        using var temp = new TempDirectory();
        var source = typeof(GatewayAdminService).Assembly.Location;
        var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(source).ProductVersion!;
        File.Copy(source, Path.Combine(temp.Path, AdminLayout.HelperFileName));

        var same = new FileHelperStage(temp.Path, version);
        Assert.True(same.Locate(out _)!.IsThisBuild);
        Assert.True(same.Locate(out _)!.IsThisBuild); // and from the cache
        Assert.False(new FileHelperStage(temp.Path, version + "x").Locate(out _)!.IsThisBuild);

        File.WriteAllText(Path.Combine(temp.Path, AdminLayout.HelperFileName), "no version");
        Assert.False(new FileHelperStage(temp.Path, version).Locate(out _)!.IsThisBuild);
    }

    [Fact]
    public async Task Declining_in_the_helpers_window_shows_what_the_helper_had_already_done()
    {
        var rig = Rig(HelperRevision.Current);
        var plan = await rig.Service.PlanAsync(GatewayAction.Restart, CancellationToken.None);
        rig.Elevator.OnRun = _ => rig.LeaveResult(AdminVerb.Restart, AdminExit.Declined, "The gateway is stopped.");
        rig.Elevator.Behaviour = _ => ElevationOutcome.Completed(AdminExit.Declined);

        var outcome = await rig.Service.ExecuteAsync(plan, plan.Steps[0], CancellationToken.None);

        Assert.True(outcome.Cancelled);
        Assert.Contains("The gateway is stopped.", outcome.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("changed nothing", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_modified_helper_is_not_outdated_but_untrusted_and_installed_again()
    {
        var rig = Rig();
        rig.Fs.Items[rig.Layout.HelperExe].Data = [1, 2, 3];

        var status = await rig.Service.RefreshAsync();
        Assert.False(status.HelperTrusted);
        Assert.False(status.HelperOutdated);
        Assert.Equal(new[] { AdminVerb.InstallCopy, AdminVerb.Start }, Verbs(await rig.Service.PlanAsync(GatewayAction.Start, CancellationToken.None)));
    }

    [Theory]
    [InlineData(GatewayAction.Start, AdminVerb.Start)]
    [InlineData(GatewayAction.Restart, AdminVerb.Restart)]
    public async Task Start_and_restart_update_the_helper_first_from_the_reviewed_file(GatewayAction action, AdminVerb verb)
    {
        var rig = Rig();

        var plan = await rig.Service.PlanAsync(action, CancellationToken.None);

        Assert.Equal(new[] { AdminVerb.InstallHelper, verb }, Verbs(plan));
        Assert.True(plan.Steps[0].BootstrapsHelper);
        Assert.False(plan.Steps[0].WritesManifest);
        Assert.Empty(rig.Release.Asked);
        Assert.Equal(Staged, plan.Review!.Steps[0].Executable);
        Assert.Contains("updated first", plan.Review.Summary, StringComparison.Ordinal);
        Assert.Contains("2 Windows prompts", plan.Review.Summary, StringComparison.Ordinal);

        Assert.True((await rig.Service.ExecuteAsync(plan, plan.Steps[0], CancellationToken.None)).Succeeded);
        var request = Assert.Single(rig.Elevator.Requests);
        Assert.Equal(new ElevationRequest(Staged, AdminVerb.InstallHelper, AdminRig.Sha(AdminRig.Helper)), request);
        Assert.Empty(rig.Manifest.Written);
    }

    [Fact]
    public async Task A_restart_that_also_brings_a_newer_gateway_still_writes_its_manifest()
    {
        var rig = Rig();
        var newer = AdminRig.Gateway.Reverse().ToArray();
        rig.Fs.Items[rig.Layout.InstalledGatewayPath].Data = newer;
        rig.Release.Release = rig.Release.Release! with { GatewaySha256 = AdminRig.Sha(newer) };

        var plan = await rig.Service.PlanAsync(GatewayAction.Restart, CancellationToken.None);

        Assert.Equal(new[] { AdminVerb.InstallHelper, AdminVerb.Restart }, Verbs(plan));
        Assert.True(plan.Steps[1].WritesManifest);
    }

    [Fact]
    public async Task A_start_with_no_copy_updates_the_helper_and_makes_the_copy_with_one_prompt()
    {
        var plan = await Rig(copy: false).Service.PlanAsync(GatewayAction.Start, CancellationToken.None);

        Assert.Equal(new[] { AdminVerb.InstallCopy, AdminVerb.Start }, Verbs(plan));
        Assert.True(plan.Steps[0].BootstrapsHelper);
        Assert.True(plan.Steps[0].WritesManifest);
    }

    [Fact]
    public async Task Stop_does_not_wait_for_an_update()
    {
        var plan = await Rig().Service.PlanAsync(GatewayAction.Stop, CancellationToken.None);

        Assert.Equal(new[] { AdminVerb.Stop }, Verbs(plan));
        Assert.False(plan.Steps[0].BootstrapsHelper);
    }

    [Fact]
    public async Task Prepare_updates_only_the_helper_when_the_copy_is_in_order_and_needs_no_network()
    {
        var rig = Rig();

        var plan = await rig.Service.PlanPrepareAsync(CancellationToken.None);

        Assert.Equal(new[] { AdminVerb.InstallHelper }, Verbs(plan));
        Assert.Equal("Update the administrator helper?", plan.Review!.Title);
        Assert.Contains("The gateway is not started", Assert.Single(plan.Review.Warnings).Message, StringComparison.Ordinal);
        Assert.Equal(AdminRig.Sha(AdminRig.Helper), plan.StagedHelperSha256);
        Assert.Empty(rig.Release.Asked);
    }

    [Fact]
    public async Task Repair_ownership_updates_the_helper_first()
    {
        var rig = Rig();
        rig.Fs.AddFile(Path.Combine(rig.Layout.DataDirectory, "audit.db"), [1], AdminAcl.Administrators);

        var plan = await rig.Service.PlanRepairOwnershipAsync(CancellationToken.None);

        Assert.Equal(new[] { AdminVerb.InstallHelper, AdminVerb.RepairOwnership }, Verbs(plan));
        Assert.NotNull(plan.StagedHelperSha256);
    }

    [Fact]
    public async Task Once_updated_the_status_and_the_plans_are_back_to_normal()
    {
        var rig = Rig();
        Assert.True((await rig.Service.RefreshAsync()).HelperOutdated);

        rig.InstallHelper();
        rig.Fs.AddFile(rig.Layout.HelperRecordPath, System.Text.Encoding.UTF8.GetBytes(new HelperRecord(1, AdminRig.Sha(AdminRig.Helper), "x", HelperRevision.Current).ToJson()));

        Assert.False((await rig.Service.RefreshAsync()).HelperOutdated);
        Assert.Equal(new[] { AdminVerb.Start }, Verbs(await rig.Service.PlanAsync(GatewayAction.Start, CancellationToken.None)));
    }
}
