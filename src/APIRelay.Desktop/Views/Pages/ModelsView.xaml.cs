using System.Windows;
using System.Windows.Controls;
using APIRelay.Desktop.ViewModels;

namespace APIRelay.Desktop.Views.Pages;

public partial class ModelsView : UserControl
{
    public ModelsView() => InitializeComponent();
    private void Discover_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ShellViewModel shell) return;
        using var discovery = shell.CreateDiscovery();
        new ModelDiscoveryWindow { Owner = Window.GetWindow(this), DataContext = discovery }.ShowDialog();
    }
}
