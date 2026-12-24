using System.Windows.Controls;
using System.Windows;
using APIRelay.Desktop.ViewModels;
namespace APIRelay.Desktop.Views.Pages;
public partial class ProvidersView : UserControl
{
    public ProvidersView() => InitializeComponent();
    private void AddProvider_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ShellViewModel vm || !vm.CanAddProvider) return;
        var dialog = new NewProviderWindow { Owner = Window.GetWindow(this), DataContext = vm };
        if (dialog.ShowDialog() != true) return;
        try
        {
            vm.AddProvider(dialog.ProviderName.Text, (ApiRouteKind)dialog.Protocol.SelectedValue);
            ProviderList.ScrollIntoView(vm.SelectedProvider);
            Details.ScrollToTop();
        }
        catch (Exception ex) { vm.ShowError(ex); }
    }

    private bool updatingKey;
    private void KeyBox_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        updatingKey = true;
        try { ((PasswordBox)sender).Password = (e.NewValue as ProviderDraft)?.ApiKey ?? ""; }
        finally { updatingKey = false; }
    }
    private void KeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!updatingKey && sender is PasswordBox { DataContext: ProviderDraft draft } box) draft.ApiKey = box.Password;
    }
}
