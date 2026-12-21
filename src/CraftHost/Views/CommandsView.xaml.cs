using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CraftHost.ViewModels;

namespace CraftHost.Views;

public partial class CommandsView : UserControl
{
    private bool _suppress;

    public CommandsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is CommandsViewModel vm) vm.UpdateActionSuggestions(vm.EditAction);
        };
    }

    private CommandsViewModel? Vm => DataContext as CommandsViewModel;

    private void OnActionTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppress) return;
        CommandsViewModel? vm = Vm;
        if (vm == null) return;
        string text = ActionTextBox.Text ?? "";
        if (vm.EditAction != text) vm.EditAction = text;
        vm.UpdateActionSuggestions(text);
        if (ActionTextBox.IsKeyboardFocused) OpenPopup();
    }

    private void OnActionGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        CommandsViewModel? vm = Vm;
        if (vm == null) return;
        vm.UpdateActionSuggestions(ActionTextBox.Text);
        OpenPopup();
    }

    private void OnActionLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Закрываем с задержкой, чтобы клик по элементу списка успел обработаться.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!ActionTextBox.IsKeyboardFocused && !ActionListBox.IsMouseOver && !ActionPopup.IsMouseOver)
                ClosePopup();
        }), DispatcherPriority.Input);
    }

    private void OpenPopup()
    {
        if (Vm == null || ActionListBox.Items.Count == 0)
        {
            ClosePopup();
            return;
        }
        if (!ActionPopup.IsOpen)
        {
            ActionListBox.SelectedIndex = -1;
            ActionPopup.IsOpen = true;
        }
    }

    private void ClosePopup()
    {
        ActionPopup.IsOpen = false;
        ActionListBox.SelectedIndex = -1;
    }

    private void OnActionKeyDown(object sender, KeyEventArgs e)
    {
        int count = ActionListBox.Items.Count;
        if (e.Key == Key.Down)
        {
            if (!ActionPopup.IsOpen) OpenPopup();
            else if (count > 0)
            {
                ActionListBox.SelectedIndex = Math.Min(count - 1, ActionListBox.SelectedIndex + 1);
                ActionListBox.ScrollIntoView(ActionListBox.SelectedItem);
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            if (ActionPopup.IsOpen && count > 0)
            {
                ActionListBox.SelectedIndex = Math.Max(0, ActionListBox.SelectedIndex - 1);
                ActionListBox.ScrollIntoView(ActionListBox.SelectedItem);
                e.Handled = true;
            }
        }
        else if (e.Key is Key.Enter or Key.Tab)
        {
            if (ActionPopup.IsOpen && ActionListBox.SelectedItem is ActionSuggestion selected)
            {
                Accept(selected);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && ActionPopup.IsOpen && count > 0 && ActionListBox.Items[0] is ActionSuggestion first)
            {
                Accept(first);
                e.Handled = true;
            }
            else
            {
                ClosePopup();
            }
        }
        else if (e.Key == Key.Escape)
        {
            if (ActionPopup.IsOpen)
            {
                ClosePopup();
                e.Handled = true;
            }
        }
    }

    private void OnActionListMouseDown(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? d = e.OriginalSource as DependencyObject;
        while (d != null && d is not ListBoxItem) d = VisualTreeHelper.GetParent(d);
        if (d is ListBoxItem item && item.DataContext is ActionSuggestion suggestion)
        {
            Accept(suggestion);
            e.Handled = true;
        }
    }

    private void Accept(ActionSuggestion suggestion)
    {
        _suppress = true;
        try
        {
            ActionTextBox.Text = suggestion.Value;
            if (Vm is CommandsViewModel vm)
            {
                vm.EditAction = suggestion.Value;
                vm.UpdateActionSuggestions(suggestion.Value);
            }
            ActionTextBox.CaretIndex = ActionTextBox.Text.Length;
        }
        finally
        {
            _suppress = false;
        }
        ClosePopup();
        ActionTextBox.Focus();
    }
}
