using System.Windows.Controls;

namespace DefenseClaw.App.Views.Panels;

/// <summary>
/// View for the Routing panel. Paired with <see cref="ViewModels.RoutingPanelViewModel"/>; the shell binds the two together in
/// <see cref="Services.PanelCatalog"/>. It shows what the runtime reports and runs nothing that changes state.
/// </summary>
public sealed partial class RoutingPanel : UserControl
{
    public RoutingPanel()
    {
        InitializeComponent();
    }
}
