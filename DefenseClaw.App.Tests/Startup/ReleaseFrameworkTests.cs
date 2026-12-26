using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Xml.Linq;
using DefenseClaw.App.Tests.TestSupport;

namespace DefenseClaw.App.Tests.Startup;

/// <summary>
/// The release exe leaves framework files out (<c>DefenseClaw.App/ReleaseFramework.targets</c>). A package update that starts to use one of
/// them must fail here, not on the operator's machine: every assembly we ship beside the framework is read (metadata only, nothing is run).
/// </summary>
public sealed class ReleaseFrameworkTests
{
    /// <summary>What DefenseClaw.WinFormsShim provides in place of System.Windows.Forms.dll.</summary>
    private static readonly string[] ShimMembers =
        ["Cursor.Hide", "Cursor.Show", "Screen.FromPoint", "Screen.GetWorkingArea", "Screen.get_WorkingArea"];

    /// <summary>The types those members are on. A type can be used without calling a member of it (a base class, a cast, a signature), so types are checked too.</summary>
    private static readonly string[] ShimTypes = ["Cursor", "Screen"];

    /// <summary>
    /// Every assembly we ship beside the framework, from the app's own dependency list, so a package added later is checked without anyone
    /// remembering to name it here.
    /// </summary>
    private static IReadOnlyList<string> Ours()
    {
        using var deps = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "DefenseClaw.App.deps.json")));
        return deps.RootElement.GetProperty("targets").EnumerateObject()
            .SelectMany(target => target.Value.EnumerateObject())
            .Where(library => library.Value.TryGetProperty("runtime", out _))
            .SelectMany(library => library.Value.GetProperty("runtime").EnumerateObject())
            .Select(file => Path.GetFileName(file.Name))
            .Where(file => file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static HashSet<string> LeftOut() =>
        XDocument.Load(Path.Combine(AppSource.ProjectDirectory, "ReleaseFramework.targets"))
            .Descendants("DcUnusedFramework")
            .SelectMany(e => ((string?)e.Attribute("Include") ?? "").Split(';'))
            .Where(name => name.Length > 0 && name[0] != '$')
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void Nothing_we_ship_uses_a_framework_file_the_release_leaves_out_except_the_Windows_Forms_stand_in()
    {
        var leftOut = LeftOut();
        Assert.Contains("System.Windows.Forms", leftOut);

        var ours = Ours();
        Assert.Superset(
            new HashSet<string> { "DefenseClaw.App.dll", "DefenseClaw.Core.dll", "Wpf.Ui.dll", "ICSharpCode.AvalonEdit.dll", "H.NotifyIcon.Wpf.dll", "YamlDotNet.dll" },
            ours.ToHashSet());

        var used = new SortedSet<string>(StringComparer.Ordinal);
        var usedTypes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in ours)
        {
            using var pe = new PEReader(File.OpenRead(Path.Combine(AppContext.BaseDirectory, name)));
            var metadata = pe.GetMetadataReader();
            foreach (var handle in metadata.TypeReferences)
            {
                var type = metadata.GetTypeReference(handle);
                if (type.ResolutionScope.Kind == HandleKind.AssemblyReference &&
                    metadata.GetString(metadata.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name) is var from &&
                    leftOut.Contains(from))
                {
                    _ = usedTypes.Add($"{from}: {metadata.GetString(type.Name)}");
                }
            }

            foreach (var handle in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(handle);
                if (member.Parent.Kind != HandleKind.TypeReference)
                {
                    continue;
                }

                var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
                if (type.ResolutionScope.Kind != HandleKind.AssemblyReference)
                {
                    continue;
                }

                var assembly = metadata.GetString(metadata.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name);
                if (leftOut.Contains(assembly))
                {
                    _ = used.Add($"{assembly}: {metadata.GetString(type.Name)}.{metadata.GetString(member.Name)}");
                }
            }
        }

        Assert.Equal(ShimMembers.Select(m => "System.Windows.Forms: " + m), used);
        Assert.Equal(ShimTypes.Select(t => "System.Windows.Forms: " + t), usedTypes);
    }

    [Theory]
    [InlineData("System.Windows.Controls.Ribbon")]
    [InlineData("WindowsFormsIntegration")]
    [InlineData("D3DCompiler_47_cor3")]
    [InlineData("UIAutomationProvider")]
    [InlineData("UIAutomationTypes")]
    [InlineData("PresentationFramework.Aero2")]
    [InlineData("PresentationFramework.AeroLite")]
    [InlineData("PresentationFramework.Classic")]
    [InlineData("PresentationFramework.Fluent")]
    [InlineData("PresentationUI")]
    [InlineData("ReachFramework")]
    public void Files_WPF_loads_by_itself_are_never_left_out(string name) => Assert.DoesNotContain(name, LeftOut());
}
