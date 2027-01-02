using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CraftHost.ViewModels;
using Microsoft.Win32;

namespace CraftHost.Views.Dialogs;

public partial class ServerWizardDialog : Window
{
    public ServerWizardViewModel ViewModel { get; }
    public (Models.ServerProfile Profile, Services.ProvisioningOptions Options)? Result { get; private set; }

    public ServerWizardDialog(ServerWizardViewModel viewModel)
    {
        InitializeComponent();
        ViewModel = viewModel;
        DataContext = viewModel;
        SourceModeSync();
    }

    private void OnDrag(object sender, MouseButtonEventArgs e) { if (e.LeftButton == MouseButtonState.Pressed) DragMove(); }
    private void OnPreviewKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) OnCancel(sender, e); }

    private void OnSourceClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag }) ViewModel.SourceKind = tag;
        SourceModeSync();
    }

    private void SourceModeSync()
    {
        SetSegmentStyle(SrcCoreBtn, ViewModel.SourceKind == "Core");
        SetSegmentStyle(SrcGitHubBtn, ViewModel.SourceKind == "GitHub");
        SetSegmentStyle(SrcZipBtn, ViewModel.SourceKind == "LocalZip");
        SetSegmentStyle(SrcExistingBtn, ViewModel.SourceKind == "Existing");
    }

    private void SetSegmentStyle(Button button, bool active) =>
        button.Style = (Style)FindResource(active ? "PrimaryButton" : "SecondaryButton");

    private void OnRamPreset(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: int gb }) ViewModel.MaxMemoryGb = gb;
    }

    private void OnIconClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MahApps.Metro.IconPacks.PackIconMaterialKind icon }) ViewModel.SelectedIconKind = icon;
    }

    private void OnWorldMode(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string mode }) ViewModel.WorldMode = mode;
    }

    private void OnNetworkClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string mode }) ViewModel.NetworkMode = mode;
    }

    private void OnBrowsePackZip(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Сборки Minecraft (*.zip;*.mrpack)|*.zip;*.mrpack|ZIP (*.zip)|*.zip|Modrinth (*.mrpack)|*.mrpack" };
        if (dlg.ShowDialog(this) == true) ViewModel.LocalArchivePath = dlg.FileName;
    }

    private void OnBrowseServerFolder(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Папка для нового сервера" };
        if (dlg.ShowDialog(this) == true) ViewModel.ServerDirectory = Path.Combine(dlg.FolderName, SanitizeFolder(ViewModel.ServerName));
    }

    private static string SanitizeFolder(string name)
    {
        var clean = new string((name ?? "Server").Where(c => !Path.GetInvalidFileNameChars().Contains(c)).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(clean) ? "Server" : clean;
    }

    private void OnBrowseJava(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Java (java.exe)|java.exe;javaw.exe|Все файлы (*.*)|*.*" };
        if (dlg.ShowDialog(this) == true) ViewModel.JavaPath = dlg.FileName;
    }

    private void OnBrowseAvatar(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Изображения (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp|PNG (*.png)|*.png" };
        if (dlg.ShowDialog(this) == true) ViewModel.AvatarSourcePath = dlg.FileName;
    }

    private void OnClearAvatar(object sender, RoutedEventArgs e) => ViewModel.AvatarSourcePath = "";

    private void OnBrowseWorld(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsArchiveWorld)
        {
            var dlg = new OpenFileDialog { Filter = "Архив мира (*.zip)|*.zip" };
            if (dlg.ShowDialog(this) == true) ViewModel.WorldSourcePath = dlg.FileName;
        }
        else
        {
            var dlg = new OpenFolderDialog { Title = "Папка мира (с файлом level.dat)" };
            if (dlg.ShowDialog(this) == true)
            {
                ViewModel.WorldSourcePath = dlg.FolderName;
            }
        }
    }

    private void OnBack(object sender, RoutedEventArgs e) => ViewModel.Back();

    private void OnNext(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Step < ViewModel.StepTitles.Count - 1)
        {
            if (!ViewModel.TryNext(out string error)) ShowValidation(error);
            return;
        }

        for (int step = 0; step <= 4; step++)
        {
            if (!ViewModel.ValidateStep(step, out string error))
            {
                while (ViewModel.Step > step) ViewModel.Back();
                ShowValidation(error);
                return;
            }
        }
        Result = ViewModel.BuildResult();
        DialogResult = true;
        Close();
    }

    private void ShowValidation(string message) => MessageBox.Show(this, message, "Проверьте параметры", MessageBoxButton.OK, MessageBoxImage.Information);

    private void OnCancel(object sender, RoutedEventArgs e) { DialogResult = false; Close(); }
}
