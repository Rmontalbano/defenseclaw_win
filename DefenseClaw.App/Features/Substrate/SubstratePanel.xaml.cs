using System.Windows.Controls;

namespace DefenseClaw.App.Views.Panels;

/// <summary>
/// View for the Agent Substrate page (CUST-477). Paired with <see cref="ViewModels.SubstratePanelViewModel"/>; the shell binds the two together in
/// <see cref="Services.PanelCatalog"/>. It explains and copies; it runs nothing.
/// </summary>
public partial class SubstratePanel : UserControl
{
    public SubstratePanel()
    {
        InitializeComponent();
    }
}
