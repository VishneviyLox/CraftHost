using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CraftHost.ViewModels;

namespace CraftHost.Views;

public partial class ConsoleView : UserControl
{
    private ConsoleViewModel? _viewModel;

    public ConsoleView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel != null) _viewModel.Entries.CollectionChanged -= OnEntriesChanged;
        _viewModel = DataContext as ConsoleViewModel;
        if (_viewModel != null) _viewModel.Entries.CollectionChanged += OnEntriesChanged;
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_viewModel == null || !_viewModel.AutoScroll) return;
        if (_viewModel.Entries.Count == 0) return;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_viewModel == null || !_viewModel.AutoScroll || _viewModel.Entries.Count == 0) return;
            LogList.ScrollIntoView(_viewModel.Entries[^1]);
        }));
    }
}
