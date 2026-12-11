using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Xml.Linq;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.Views.Controls;

namespace DefenseClaw.App.Tests.Tables;

/// <summary>
/// Pills, chips and badges are small-radius rectangles, not capsules: the owner's call. They share one radius token, <c>DcRadiusS</c> (4 in Default
/// and Linear, 6 in Cisco, 0 in TUI). <c>DcDotRadius</c> (a radius larger than the element, which Border clamps to a circle) is kept for true round
/// things: status dots and thin edge bars, never for an element that holds text.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class PillShapeTests
{
    private const double MaxBadgeRadius = 6;

    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void The_state_pill_has_the_badges_small_radius()
    {
        UiThread.Run(() =>
        {
            var pill = new DcStatePill { Text = "Active", Tone = "Ok" };
            using var host = new OffscreenHost(new StackPanel { Children = { pill } }, 300, 100);
            host.Relayout();

            var outer = VisualTree.Descendants<Border>(pill).First();
            Assert.Equal((CornerRadius)Application.Current.FindResource("DcRadiusS"), outer.CornerRadius);
            Assert.True(outer.CornerRadius.TopLeft < outer.ActualHeight / 2, $"radius {outer.CornerRadius.TopLeft} on a pill {outer.ActualHeight} high is a capsule");
        });
    }

    [Fact]
    public void The_shared_badge_radius_is_small_in_every_style()
    {
        var styles = Directory.EnumerateFiles(Path.Combine(AppSource.ProjectDirectory, "DesignSystem", "Themes", "Styles"), "*.xaml").ToList();
        Assert.NotEmpty(styles);
        foreach (var file in styles)
        {
            var radius = XDocument.Load(file).Descendants(Presentation + "CornerRadius")
                .Single(e => (string?)e.Attribute(Xaml + "Key") == "DcRadiusS");
            var value = double.Parse(radius.Value.Split(',')[0], CultureInfo.InvariantCulture);
            Assert.True(value <= MaxBadgeRadius, $"{Path.GetFileName(file)}: DcRadiusS is {value}");
        }
    }

    [Fact]
    public void No_element_that_holds_text_takes_the_round_dot_radius()
    {
        var offenders = new List<string>();
        foreach (var file in AppSource.Xaml())
        {
            var document = XDocument.Load(file);
            foreach (var attribute in document.Descendants().Attributes().Where(a => a.Name != Xaml + "Key" && a.Value.Contains("DcDotRadius", StringComparison.Ordinal)))
            {
                var element = attribute.Parent!;
                if (element.Name == Presentation + "Setter")
                {
                    // The radius token inside a style: only the dot style may set it.
                    var style = element.Ancestors(Presentation + "Style").FirstOrDefault();
                    if ((string?)style?.Attribute(Xaml + "Key") != "DcToneDot")
                    {
                        offenders.Add($"{Path.GetFileName(file)}: style {(string?)style?.Attribute(Xaml + "Key")}");
                    }

                    continue;
                }

                var width = (string?)element.Attribute("Width");
                var narrow = width is not null && double.TryParse(width, NumberStyles.Float, CultureInfo.InvariantCulture, out var w) && w <= 12;
                if (!narrow || element.Descendants().Any())
                {
                    offenders.Add($"{Path.GetFileName(file)}: {element.Name.LocalName} {(string?)element.Attribute(Xaml + "Name")}");
                }
            }
        }

        Assert.Empty(offenders);
    }
}
