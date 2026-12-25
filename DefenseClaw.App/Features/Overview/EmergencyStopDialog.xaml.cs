using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using DefenseClaw.App.ViewModels;

namespace DefenseClaw.App.Views.Panels;

/// <summary>
/// The Emergency Stop dialog over its <see cref="EmergencyStopViewModel"/>. All state lives in the view-model. Esc closes the review first and then the
/// dialog; focus goes into the dialog when it opens.
/// </summary>
public partial class EmergencyStopDialog : System.Windows.Controls.UserControl
{
    public EmergencyStopDialog()
    {
        InitializeComponent();
        PreviewKeyDown += OnPreviewKeyDown;
        Scrim.IsVisibleChanged += OnScrimVisibleChanged;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is EmergencyStopViewModel viewModel && viewModel.HandleEscape())
        {
            e.Handled = true;
        }
    }

    /// <summary>When the dialog opens, the first control in it takes the focus.</summary>
    private void OnScrimVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            _ = Dispatcher.BeginInvoke(
                DispatcherPriority.Input,
                new Action(() => Scrim.MoveFocus(new TraversalRequest(FocusNavigationDirection.First))));
        }
    }
}
