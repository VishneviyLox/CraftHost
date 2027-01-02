using System.Windows;
using System.Windows.Controls;
using CraftHost.ViewModels;

namespace CraftHost.Views;

public partial class ServersView : UserControl
{
    public ServersView() => InitializeComponent();

    private void OnAvatarClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ServerCardViewModel card } && DataContext is ServersViewModel vm)
        {
            vm.ChangeAvatar(card.Id);
            e.Handled = true;
        }
    }

    private void OnHomeTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tab } && DataContext is ServersViewModel vm)
        {
            vm.SelectHomeTab(tab);
            SyncTabButtons(vm.SelectedHomeTab);
        }
    }

    public void SyncTabButtons(string active)
    {
        HomeTabServersBtn.Style = (Style)FindResource(active == "servers" ? "PrimaryButton" : "SecondaryButton");
        HomeTabTelegramBtn.Style = (Style)FindResource(active == "telegram" ? "PrimaryButton" : "SecondaryButton");
        HomeTabAppBtn.Style = (Style)FindResource(active == "app" ? "PrimaryButton" : "SecondaryButton");
    }

    private void OnAddCardBackground(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is Button) return;
        if (DataContext is ServersViewModel vm) _ = vm.CreateServerAsync();
    }

    private async void OnToggleCard(object sender, RoutedEventArgs e) { if (sender is FrameworkElement { Tag: string id } && DataContext is ServersViewModel vm) await vm.ToggleServerAsyncPublic(id); }
    private async void OnDeleteCard(object sender, RoutedEventArgs e) { if (sender is FrameworkElement { Tag: string id } && DataContext is ServersViewModel vm) await vm.DeleteServerAsyncPublic(id); }
    private void OnOpenCard(object sender, RoutedEventArgs e) { if (sender is FrameworkElement { Tag: string id } && DataContext is ServersViewModel vm) vm.OpenServer(id); }
    private void OnCopyInvite(object sender, RoutedEventArgs e) { if (sender is FrameworkElement { Tag: string id } && DataContext is ServersViewModel vm) vm.CopyInvitePublic(id); }
    private void OnOpenMods(object sender, RoutedEventArgs e) { if (sender is FrameworkElement { Tag: string id } && DataContext is ServersViewModel vm) vm.OpenModsPublic(id); }
}
