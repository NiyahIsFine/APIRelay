using System.Windows;
using Wpf.Ui.Controls;

namespace APIRelay.Desktop.Views;

public partial class NewProviderWindow : FluentWindow
{
    public NewProviderWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => ProviderName.Focus();
    }
    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ProviderName.Text)) { ProviderName.Focus(); return; }
        if (Protocol.SelectedValue is ApiRouteKind) DialogResult = true;
    }
}
