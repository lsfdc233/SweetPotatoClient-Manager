using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
namespace SweetPotatoManager.Views;
public sealed partial class UpdaterPage : Page
{
    public UpdaterPage() => InitializeComponent();
    private void OpenUpdates(object sender, RoutedEventArgs args) => AppServices.Navigate("client");
}
