using System.Security.Cryptography;
using System.Text;
using DefenseClaw.GatewayAdmin.Contract;

namespace DefenseClaw.GatewayAdmin.Tests;

/// <summary>An installed helper is told from a newer one by its recorded revision, and is replaced by <c>install-helper</c> (CUST-542).</summary>
public class HelperRevisionTests
{
    private const string Download = @"C:\Downloads\DefenseClaw.GatewayAdmin.exe";
    private static readonly byte[] NewBytes = Rig.HelperBytes.Reverse().ToArray();

    /// <summary>A machine with an installed helper of <paramref name="revision"/> (null: from before there were any), and this helper started from a download.</summary>
    private static Rig Installed(int? revision)
    {
        var rig = new Rig(withCopy: true);
        if (revision is { } r)
        {
            rig.Fs.AddFile(rig.Layout.HelperRecordPath, Encoding.UTF8.GetBytes(new HelperRecord(1, Rig.Sha(Rig.HelperBytes), "x", r).ToJson()));
        }

        rig.Fs.AddFile(Download, NewBytes, Rig.UserSid, Rig.UserAcl());
        rig.Identity.Value = rig.Caller(image: Download);
        rig.Fs.Changes.Clear();
        return rig;
    }

    private static CopyInspection Helper(Rig rig) => new AdminCopyInspector(rig.Fs).InspectHelper(rig.Layout);

    [Fact]
    public void An_older_helper_is_replaced_after_one_question_and_the_gateway_copy_is_not_touched()
    {
        var rig = Installed(null);
        Assert.Equal(HelperRevision.BeforeRevisions, Helper(rig).Revision);

        var result = rig.Run(AdminVerb.InstallHelper);

        Assert.Equal(AdminExit.Ok, result.ExitCode);
        var asked = Assert.Single(rig.Consent.Asked);
        Assert.Contains(Rig.Sha(NewBytes), asked.Text, StringComparison.Ordinal);
        Assert.Contains("replaces the helper that is there now", asked.Text, StringComparison.Ordinal);
        Assert.Equal(NewBytes, rig.Fs.Items[rig.Layout.HelperExe].Data);
        Assert.True(Helper(rig).Trusted);
        Assert.Equal(HelperRevision.Current, Helper(rig).Revision);
        Assert.DoesNotContain(rig.Fs.Changes, c => c.Contains(AdminLayout.GatewayFileName, StringComparison.Ordinal));
        Assert.Empty(rig.Runner.Requests);
        Assert.Equal("install-helper", AdminRunResult.TryParse(rig.Fs.ReadText(rig.Layout.ResultPath, 1 << 16))!.Verb);
    }

    [Theory]
    [InlineData(AdminVerb.InstallHelper)]
    [InlineData(AdminVerb.InstallCopy)]
    public void A_newer_helper_is_never_replaced_and_nothing_is_asked(AdminVerb verb)
    {
        var rig = Installed(HelperRevision.Current + 1);

        var result = rig.Run(verb);

        Assert.Equal(AdminExit.Refused, result.ExitCode);
        Assert.Contains("is newer", rig.AllLines(result), StringComparison.Ordinal);
        Assert.Empty(rig.Consent.Asked);
        Assert.Empty(rig.Fs.Changes);
    }

    [Fact]
    public void A_modified_helper_is_replaced_whatever_its_record_says()
    {
        var rig = Installed(HelperRevision.Current + 1);
        rig.Fs.Items[rig.Layout.HelperExe].Data = [1, 2, 3];

        Assert.Equal(AdminExit.Ok, rig.Run(AdminVerb.InstallHelper).ExitCode);
        Assert.Equal(NewBytes, rig.Fs.Items[rig.Layout.HelperExe].Data);
        Assert.True(Helper(rig).Trusted);
    }

    [Fact]
    public void The_same_helper_is_left_alone_without_asking()
    {
        var rig = Installed(HelperRevision.Current);
        rig.Fs.AddFile(Download, Rig.HelperBytes, Rig.UserSid, Rig.UserAcl());
        rig.Fs.Changes.Clear();

        Assert.Equal(AdminExit.Ok, rig.Run(AdminVerb.InstallHelper).ExitCode);
        Assert.Empty(rig.Consent.Asked);
        Assert.Empty(rig.MeaningfulChanges);
    }

    [Fact]
    public void Declining_leaves_the_old_helper_working()
    {
        var rig = Installed(null);
        rig.Consent.Answer = false;

        Assert.Equal(AdminExit.Declined, rig.Run(AdminVerb.InstallHelper).ExitCode);
        Assert.Empty(rig.Fs.Changes);
        Assert.True(Helper(rig).Trusted);
    }

    [Fact]
    public void The_installed_helper_does_not_install_itself()
    {
        var rig = new Rig();

        Assert.Equal(AdminExit.Refused, rig.Run(AdminVerb.InstallHelper).ExitCode);
        Assert.Empty(rig.Consent.Asked);
        Assert.Empty(rig.MeaningfulChanges);
    }

    [Fact]
    public void The_report_carries_the_installed_revision()
    {
        var rig = Installed(7);

        Assert.Equal(7, new AdminCopyInspector(rig.Fs).Report(rig.Layout).HelperRevision);
        Assert.Equal(0, HelperRecord.TryParse("{\"schema\":1,\"sha256\":\"" + new string('a', 64) + "\",\"installedUtc\":\"x\"}")!.Revision);
    }

    /// <summary>
    /// Installed helpers are only updated when <see cref="HelperRevision.Current"/> grows, so a changed helper must not ship without somebody deciding.
    /// </summary>
    [Fact]
    public void A_changed_helper_has_a_new_revision_or_a_reason_not_to()
    {
        const int Revision = 1;
        const string Sources = "b3d0add91592786f";

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DefenseClaw.Win.sln")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var files = new[] { "DefenseClaw.GatewayAdmin", "DefenseClaw.GatewayAdmin.Contract" }
            .SelectMany(p => new DirectoryInfo(Path.Combine(root.FullName, p)).EnumerateFiles())
            .Where(f => f.Extension is ".cs" or ".csproj" or ".manifest" && f.Name != "HelperRevision.cs")
            .OrderBy(f => f.Directory!.Name + "/" + f.Name, StringComparer.Ordinal)
            .ToList();
        Assert.True(files.Count > 15, "the helper's sources were not found");
        foreach (var file in files)
        {
            all.AppendData(Encoding.UTF8.GetBytes(file.Directory!.Name + "/" + file.Name + "\n" + File.ReadAllText(file.FullName).ReplaceLineEndings("\n") + "\n"));
        }

        var sources = Convert.ToHexString(all.GetHashAndReset()).ToLowerInvariant()[..16];
        Assert.True(
            Revision == HelperRevision.Current && Sources == sources,
            $"The administrator helper's sources changed (now {sources}). If installed helpers should get this change, raise HelperRevision.Current. " +
            "Then put the revision and this value into this test.");
    }
}
