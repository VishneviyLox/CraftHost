using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CraftHost.ViewModels;

namespace CraftHost.Views;

public partial class ConsoleView : UserControl
{
    private ConsoleViewModel? _viewModel;
    private bool _userScrolledUp;

    public ConsoleView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        LogList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnLogScrollChanged));
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel != null) _viewModel.Entries.CollectionChanged -= OnEntriesChanged;
        _viewModel = DataContext as ConsoleViewModel;
        if (_viewModel != null) _viewModel.Entries.CollectionChanged += OnEntriesChanged;
        _userScrolledUp = false;
    }

    private void OnLogScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange == 0) return;
        _userScrolledUp = e.ExtentHeight - e.VerticalOffset - e.ViewportHeight > 48;
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_viewModel == null || !_viewModel.AutoScroll || _userScrolledUp || _viewModel.Entries.Count == 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_viewModel == null || !_viewModel.AutoScroll || _userScrolledUp || _viewModel.Entries.Count == 0) return;
            LogList.ScrollIntoView(_viewModel.Entries[^1]);
        }));
    }

    private void ScrollBottom_Click(object sender, RoutedEventArgs e)
    {
        // Мгновенный переход в конец и включение автопрокрутки.
        _userScrolledUp = false;
        if (_viewModel != null) _viewModel.AutoScroll = true;
        if (LogList.Items.Count == 0) return;
        object last = LogList.Items[LogList.Items.Count - 1];
        LogList.UpdateLayout();
        LogList.ScrollIntoView(last);
        LogList.UpdateLayout();
        if (LogList.ItemContainerGenerator.ContainerFromItem(last) is ListBoxItem item) item.BringIntoView();
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            LogList.ScrollIntoView(last);
            if (LogList.ItemContainerGenerator.ContainerFromItem(last) is ListBoxItem li) li.BringIntoView();
        }));
    }
}
