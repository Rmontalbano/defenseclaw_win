using System.Collections;
using System.Resources;
using System.Text.RegularExpressions;
using System.Windows.Media;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.Views.Controls;
using Wpf.Ui.Controls;
using Wpf.Ui.Extensions;

namespace DefenseClaw.App.Tests.Icons;

/// <summary>
/// Every glyph the app names draws from the icon font WPF-UI bundles (CUST-464). WPF-UI turns a symbol into text by its low 16 bits, so a symbol
/// whose code point is past U+FFFF (ArrowRouting24 is U+F01E7) comes out as an unrelated letter ("ǧ", U+01E7) plus a control character, not as
/// the icon. The check is on what <see cref="SymbolExtensions.GetString(SymbolRegular)"/> really produces: one character, present in the font.
/// </summary>
public sealed partial class IconFontTests
{
    private static readonly Lazy<IDictionary<int, ushort>> FontMap = new(LoadFontMap);

    [Fact]
    public void Every_sidebar_and_page_header_glyph_is_in_the_bundled_icon_font()
    {
        var broken = DcSections.PanelIds
            .Select(id => (Id: id, Icon: DcSections.IconOfPanelId(id)!.Value))
            .Where(p => !Renders(p.Icon))
            .Select(p => $"{p.Id}: {p.Icon}")
            .ToList();

        Assert.True(broken.Count == 0, "Glyphs that do not render: " + string.Join(", ", broken));
    }

    [Fact]
    public void Every_symbol_the_app_names_in_code_or_xaml_is_in_the_bundled_icon_font()
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in AppSource.Xaml().Concat(Directory.EnumerateFiles(AppSource.ProjectDirectory, "*.cs", SearchOption.AllDirectories)))
        {
            if (file.Contains(@"\obj\", StringComparison.Ordinal) || file.Contains(@"\bin\", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (Match m in SymbolName().Matches(File.ReadAllText(file)))
            {
                var name = m.Groups.Values.Skip(1).First(g => g.Success).Value;
                // Empty is the deliberate "no glyph".
                if (Enum.TryParse<SymbolRegular>(name, out var symbol) && symbol != SymbolRegular.Empty)
                {
                    _ = names.Add(name);
                }
            }
        }

        // A scan that finds nothing would pass for the wrong reason.
        Assert.True(names.Count > 50, $"only {names.Count} symbols found");

        var broken = names.Where(n => !Renders(Enum.Parse<SymbolRegular>(n))).ToList();
        Assert.True(broken.Count == 0, "Glyphs that do not render: " + string.Join(", ", broken));
    }

    [Fact]
    public void The_check_catches_a_symbol_past_the_basic_plane()
    {
        Assert.False(Renders(SymbolRegular.ArrowRouting24));
        Assert.True(Renders(SymbolRegular.ArrowSplit24));
    }

    private static bool Renders(SymbolRegular symbol)
    {
        var text = symbol.GetString();
        return text.Length == 1 && FontMap.Value.ContainsKey(text[0]);
    }

    /// <summary>The character map of the regular icon font inside the WPF-UI assembly the app ships with, copied out to a scratch file.</summary>
    private static IDictionary<int, ushort> LoadFontMap()
    {
        var assembly = typeof(SymbolRegular).Assembly;
        using var stream = assembly.GetManifestResourceStream(assembly.GetName().Name + ".g.resources")
            ?? throw new InvalidOperationException("WPF-UI resources not found.");
        using var reader = new ResourceReader(stream);
        foreach (DictionaryEntry entry in reader)
        {
            if (entry.Key is string key && key.EndsWith("fluentsystemicons-regular.ttf", StringComparison.OrdinalIgnoreCase) && entry.Value is Stream font)
            {
                var path = Path.Combine(Path.GetTempPath(), $"dc-icon-font-{Guid.NewGuid():N}.ttf");
                using (var file = File.Create(path))
                {
                    font.CopyTo(file);
                }

                var map = new Dictionary<int, ushort>(new GlyphTypeface(new Uri(path)).CharacterToGlyphMap);
                try
                {
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // GlyphTypeface may still hold the file; the temp folder is cleaned elsewhere.
                }

                return map;
            }
        }

        throw new InvalidOperationException("fluentsystemicons-regular.ttf not found in the WPF-UI resources.");
    }

    [GeneratedRegex(@"SymbolRegular\.(\w+)|\bSymbol=""(\w+)""|DcIcon\.Symbol=""(\w+)""|DcSymbolIcon (\w+)\}")]
    private static partial Regex SymbolName();
}
