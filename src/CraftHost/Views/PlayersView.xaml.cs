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
        PreviewMouseLeftButtonDown += OnUserControlPreviewLeftDown;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _viewModel?.IsPlayerStatsDetailOpen == true)
            {
                _viewModel.ClosePlayerStatsDetailCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && SlotActionPopup != null && SlotActionPopup.Visibility == Visibility.Visible)
            {
                CloseSlotActionPopup();
                e.Handled = true;
            }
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
            else { HideHoverCardImmediately(); HideSlotActionPopupImmediately(); }
        }
        else if (e.PropertyName == nameof(PlayersViewModel.IsPlayerStatsDetailOpen) && _viewModel?.IsPlayerStatsDetailOpen == true)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            StatsDetailDialogBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
            StatsDetailTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(20, 0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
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
        bool fromSlot = e.Data.GetDataPresent(typeof(InventorySlotViewModel));
        bool fromPicker = e.Data.GetDataPresent(typeof(ItemPickerEntry));
        e.Effects = fromSlot ? DragDropEffects.Move : fromPicker ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        HideHoverCardImmediately();
    }

    private void OnSlotDrop(object sender, DragEventArgs e)
    {
        if (_viewModel == null || SlotFromSender(sender) is not { } target) return;
        if (e.Data.GetData(typeof(ItemPickerEntry)) is ItemPickerEntry fromList)
        {
            e.Handled = true;
            HideHoverCardImmediately();
            HideSlotActionPopupImmediately();
            PulseSlot(sender as Button);
            _ = _viewModel.PlacePickerItemIntoSlotAsync(fromList, target);
            return;
        }
        if (e.Data.GetData(typeof(InventorySlotViewModel)) is not InventorySlotViewModel source) return;
        e.Handled = true;
        _viewModel.SwapSlots(source, target);
        PulseSlot(sender as Button);
    }

    private static void PulseSlot(Button? button)
    {
        if (button?.Template?.FindName("SlotScale", button) is not ScaleTransform scale) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.18, 1, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.18, 1, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
    }

    private Point _pickerDragStart;
    private ItemPickerEntry? _pickerDragCandidate;

    private void OnPickerPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _pickerDragStart = e.GetPosition(this);
        if (e.ClickCount == 2 && _viewModel?.SelectedPickerItem is { } doubleClicked)
        {
            e.Handled = true;
            _pickerDragCandidate = null;
            // Двойной клик тоже сразу помещает предмет в выбранный/свободный слот и сохраняет в игре.
            _ = _viewModel.PlacePickerItemIntoSlotAsync(doubleClicked, _viewModel.SelectedSlot);
            return;
        }
        _pickerDragCandidate = (e.OriginalSource is DependencyObject dep ? FindPickerEntry(dep) : null) ?? _viewModel?.SelectedPickerItem;
    }

    private void OnPickerPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _pickerDragCandidate == null) return;
        Point pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _pickerDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _pickerDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        ItemPickerEntry entry = _pickerDragCandidate;
        _pickerDragCandidate = null;
        HideHoverCardImmediately();
        HideSlotActionPopupImmediately();
        if (sender is DependencyObject source)
            DragDrop.DoDragDrop(source, new DataObject(typeof(ItemPickerEntry), entry), DragDropEffects.Copy);
    }

    private void OnPickerPreviewMouseUp(object sender, MouseButtonEventArgs e) => _pickerDragCandidate = null;

    private void OnStatsDetailOverlayMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, StatsDetailOverlay) && _viewModel != null)
        {
            _viewModel.ClosePlayerStatsDetailCommand.Execute(null);
            e.Handled = true;
        }
    }

    private static ItemPickerEntry? FindPickerEntry(DependencyObject node)
    {
        DependencyObject? cur = node;
        while (cur != null)
        {
            if (cur is ListBoxItem { DataContext: ItemPickerEntry entry }) return entry;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private int _popupAnimVersion;

    private void OnSlotRightClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel == null || SlotFromSender(sender) is not { } slot) return;
        e.Handled = true;
        HideHoverCardImmediately();
        _viewModel.SelectSlotForEdit(slot);
        Point pos = e.GetPosition(InventoryOverlay);
        ShowSlotActionPopupAt(slot, pos);
    }

    private void ShowSlotActionPopupAt(InventorySlotViewModel slot, Point overlayPos)
    {
        _popupAnimVersion++;
        SlotActionPopup.DataContext = slot;
        double w = InventoryOverlay.ActualWidth > 0 ? InventoryOverlay.ActualWidth : 1150;
        double h = InventoryOverlay.ActualHeight > 0 ? InventoryOverlay.ActualHeight : 780;
        double x = Math.Min(Math.Max(10, overlayPos.X + 14), Math.Max(10, w - 300));
        double y = Math.Min(Math.Max(10, overlayPos.Y + 12), Math.Max(10, h - 340));
        SlotActionPopup.Margin = new Thickness(x, y, 0, 0);
        SlotActionPopup.Visibility = Visibility.Visible;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        SlotActionPopup.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(165)) { EasingFunction = ease });
        ActionPopupTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        ActionPopupScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
        ActionPopupScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
    }

    private void CloseSlotActionPopup()
    {
        if (SlotActionPopup.Visibility != Visibility.Visible) return;
        int version = ++_popupAnimVersion;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(OpacityCurrent(), 0, TimeSpan.FromMilliseconds(125)) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (version == _popupAnimVersion)
            {
                SlotActionPopup.Visibility = Visibility.Collapsed;
                SlotActionPopup.BeginAnimation(OpacityProperty, null);
            }
        };
        SlotActionPopup.BeginAnimation(OpacityProperty, fade);
        ActionPopupTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 5, TimeSpan.FromMilliseconds(125)) { EasingFunction = ease });
    }

    private double OpacityCurrent() => SlotActionPopup.Opacity is > 0.05 and < 0.95 ? SlotActionPopup.Opacity : 1.0;

    private void HideSlotActionPopupImmediately()
    {
        if (SlotActionPopup == null) return;
        _popupAnimVersion++;
        SlotActionPopup.BeginAnimation(OpacityProperty, null);
        SlotActionPopup.Visibility = Visibility.Collapsed;
    }

    private void OnUserControlPreviewLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (SlotActionPopup == null || SlotActionPopup.Visibility != Visibility.Visible) return;
        if (e.OriginalSource is DependencyObject src && IsInside(SlotActionPopup, src)) return;
        CloseSlotActionPopup();
    }

    private static bool IsInside(DependencyObject root, DependencyObject child)
    {
        DependencyObject? cur = child;
        while (cur != null)
        {
            if (ReferenceEquals(cur, root)) return true;
            cur = cur is Visual || cur is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : (cur as FrameworkContentElement)?.Parent;
        }
        return false;
    }

    private InventorySlotViewModel? SlotFromPopupData() => SlotActionPopup.DataContext as InventorySlotViewModel;

    private void OnPopupQuickCount(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null || SlotFromPopupData() is not { } slot || !slot.HasItem) return;
        string n = (sender as FrameworkElement)?.Tag?.ToString() ?? "1";
        _viewModel.SelectSlotForEdit(slot);
        _viewModel.EditItemCount = n;
        if (_viewModel.ApplySlotCommand.CanExecute(null)) _viewModel.ApplySlotCommand.Execute(null);
        CloseSlotActionPopup();
    }

    private void OnPopupEditItem(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null || SlotFromPopupData() is not { } slot) return;
        _viewModel.SelectSlotForEdit(slot);
        CloseSlotActionPopup();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => EditorPanel?.BringIntoView());
    }

    private void OnPopupDuplicate(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null || SlotFromPopupData() is not { HasItem: true } slot) return;
        _viewModel.SelectSlotForEdit(slot);
        _viewModel.EditItemId = slot.ItemId;
        _viewModel.EditItemCount = slot.Count.ToString();
        if (_viewModel.AddToFreeSlotCommand.CanExecute(null)) _viewModel.AddToFreeSlotCommand.Execute(null);
        CloseSlotActionPopup();
    }

    private void OnPopupCopyId(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null || SlotFromPopupData() is not { HasItem: true } slot) return;
        _viewModel.CopyItemId(slot);
        CloseSlotActionPopup();
    }

    private void OnPopupClearSlot(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null || SlotFromPopupData() is not { HasItem: true } slot) return;
        _viewModel.ClearSlotItem(slot);
        CloseSlotActionPopup();
    }

    /// <summary>Для визуального рендер-теста (AppUiCapture): открыть карточку ПКМ в заданной точке без реального клика.</summary>
    public void ShowActionPopupForPreview(InventorySlotViewModel slot)
    {
        HideHoverCardImmediately();
        ShowSlotActionPopupAt(slot, new Point(430, 220));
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
