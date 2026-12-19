using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using CraftHost.ViewModels;

namespace CraftHost.Views;

public partial class PlayersView : UserControl
{
    private PlayersViewModel? _viewModel;

    public PlayersView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) =>
        {
            if (_viewModel?.SelectedPlayer != null) AnimateDetail();
            if (_viewModel?.IsInventoryOpen == true) AnimateInventory();
        };
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel != null) _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = DataContext as PlayersViewModel;
        if (_viewModel != null) _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayersViewModel.SelectedPlayer) && _viewModel?.SelectedPlayer != null)
        {
            AnimateDetail();
        }
        else if (e.PropertyName == nameof(PlayersViewModel.IsInventoryOpen) && _viewModel?.IsInventoryOpen == true)
        {
            AnimateInventory();
        }
    }

    private void AnimateDetail()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        DetailPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        DetailTransform.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, new DoubleAnimation(28, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
    }

    private void AnimateInventory()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        InventoryOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        InventoryTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(26, 0, TimeSpan.FromMilliseconds(230)) { EasingFunction = ease });
    }
}
