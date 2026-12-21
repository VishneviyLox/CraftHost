using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CraftHost.ViewModels;

namespace CraftHost.Views;

public partial class PlayersView : UserControl
{
    private PlayersViewModel? _viewModel;
    private InventorySlotViewModel? _hoveredSlot;
    private Point _dragStartPoint;
    private InventorySlotViewModel? _dragSlot;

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
        else if (e.PropertyName == nameof(PlayersViewModel.IsInventoryOpen))
        {
            if (_viewModel?.IsInventoryOpen == true) AnimateInventory();
            else HideHoverCardImmediately();
        }
    }

    private InventorySlotViewModel? SlotFromSender(object sender) => (sender as FrameworkElement)?.DataContext as InventorySlotViewModel;

    private void OnSlotMouseEnter(object sender, MouseEventArgs e)
    {
        if (_viewModel == null || SlotFromSender(sender) is not { } slot || !slot.HasItem) return;
        _hoveredSlot = slot;
        ItemHoverCard.DataContext = slot;
        Point pos = e.GetPosition(InventoryOverlay);
        double width = InventoryOverlay.ActualWidth > 0 ? InventoryOverlay.ActualWidth : 1000;
        double height = InventoryOverlay.ActualHeight > 0 ? InventoryOverlay.ActualHeight : 700;
        double x = Math.Min(pos.X + 20, Math.Max(8, width - 316));
        double y = Math.Min(pos.Y + 18, Math.Max(8, height - 170));
        ItemHoverCard.Margin = new Thickness(x, y, 0, 0);
        ItemHoverCard.Visibility = Visibility.Visible;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ItemHoverCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        HoverCardTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
    }

    private void OnSlotMouseLeave(object sender, MouseEventArgs e)
    {
        if (_hoveredSlot == null) return;
        _hoveredSlot = null;
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(120));
        fade.Completed += (_, _) =>
        {
            if (_hoveredSlot == null) ItemHoverCard.Visibility = Visibility.Collapsed;
        };
        ItemHoverCard.BeginAnimation(OpacityProperty, fade);
    }

    private void HideHoverCardImmediately()
    {
        _hoveredSlot = null;
        ItemHoverCard.Visibility = Visibility.Collapsed;
        ItemHoverCard.BeginAnimation(OpacityProperty, null);
    }

    private void OnSlotPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(this);
        _dragSlot = SlotFromSender(sender);
    }

    private void OnSlotPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragSlot == null || !_dragSlot.HasItem) return;
        Point pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        InventorySlotViewModel source = _dragSlot;
        _dragSlot = null;
        HideHoverCardImmediately();
        if (sender is DependencyObject dep) DragDrop.DoDragDrop(dep, new DataObject(typeof(InventorySlotViewModel), source), DragDropEffects.Move);
    }

    private void OnSlotDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(InventorySlotViewModel)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnSlotDrop(object sender, DragEventArgs e)
    {
        if (_viewModel == null || SlotFromSender(sender) is not { } target) return;
        if (e.Data.GetData(typeof(InventorySlotViewModel)) is not InventorySlotViewModel source) return;
        e.Handled = true;
        _viewModel.SwapSlots(source, target);
    }

    private void OnSlotRightClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel == null || SlotFromSender(sender) is not { } slot) return;
        e.Handled = true;
        _viewModel.SelectSlotForEdit(slot);

        var menu = new ContextMenu
        {
            Background = TryFindResource("SurfaceBrush") as Brush ?? Brushes.Black,
            Foreground = TryFindResource("TextBrush") as Brush ?? Brushes.White,
            BorderBrush = TryFindResource("BorderLightBrush") as Brush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4)
        };

        MenuItem MakeItem(string header, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled, Foreground = TryFindResource("TextBrush") as Brush ?? Brushes.White };
            item.Click += (_, _) => action();
            return item;
        }

        menu.Items.Add(MakeItem("✏️ Изменить предмет", () => _viewModel.SelectSlotForEdit(slot)));
        menu.Items.Add(MakeItem("🗑 Удалить предмет", () => _viewModel.ClearSlotItem(slot), slot.HasItem));
        menu.Items.Add(MakeItem("📋 Копировать ID", () => _viewModel.CopyItemId(slot), slot.HasItem));
        menu.Items.Add(MakeItem("➕ Добавить такой же в свободный слот", () =>
        {
            _viewModel.EditItemId = slot.ItemId;
            _viewModel.EditItemCount = slot.Count.ToString();
            if (_viewModel.AddToFreeSlotCommand.CanExecute(null)) _viewModel.AddToFreeSlotCommand.Execute(null);
        }, slot.HasItem));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeItem("✖ Закрыть меню", () => { }));

        menu.PlacementTarget = sender as UIElement;
        menu.IsOpen = true;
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
