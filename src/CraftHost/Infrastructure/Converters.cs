using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using CraftHost.Models;

namespace CraftHost.Infrastructure;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool flag = value is true;
        if (parameter is string s && s.Equals("Invert", StringComparison.OrdinalIgnoreCase)) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is Visibility.Visible;
    }
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        bool hasValue = value is string s ? !string.IsNullOrWhiteSpace(s) : value != null;
        if (parameter is string p && p.Equals("Invert", StringComparison.OrdinalIgnoreCase)) hasValue = !hasValue;
        return hasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class CountToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool hasItems = value is int count && count > 0;
        if (parameter is string p && p.Equals("Invert", StringComparison.OrdinalIgnoreCase)) hasItems = !hasItems;
        return hasItems ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public static class BrushLookup
{
    public static Brush Get(string key, Brush fallback)
    {
        return Application.Current?.TryFindResource(key) as Brush ?? fallback;
    }

    public static Brush FromHex(string hex)
    {
        try
        {
            return (Brush)new BrushConverter().ConvertFromString(hex)!;
        }
        catch
        {
            return Brushes.White;
        }
    }
}

public sealed class StatusToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        ServerStatus status = value is ServerStatus s ? s : ServerStatus.Stopped;
        bool background = parameter is string p && p.Equals("Background", StringComparison.OrdinalIgnoreCase);
        string key = status switch
        {
            ServerStatus.Running => background ? "AccentSoftBrush" : "AccentBrush",
            ServerStatus.Starting or ServerStatus.Stopping => background ? "WarningSoftBrush" : "WarningBrush",
            ServerStatus.Crashed => background ? "DangerSoftBrush" : "DangerBrush",
            _ => background ? "NeutralSoftBrush" : "TextSecondaryBrush"
        };
        return BrushLookup.Get(key, Brushes.Gray);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class StatusToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is ServerStatus status ? status switch
        {
            ServerStatus.Running => "Работает",
            ServerStatus.Starting => "Запускается…",
            ServerStatus.Stopping => "Останавливается…",
            ServerStatus.Crashed => "Аварийное завершение",
            _ => "Остановлен"
        } : "Остановлен";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class LogLevelToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        LogLevel level = value is LogLevel l ? l : LogLevel.Info;
        string key = level switch
        {
            LogLevel.Warn => "WarningBrush",
            LogLevel.Error => "DangerBrush",
            LogLevel.Command => "AccentBrush",
            LogLevel.System => "SkyBrush",
            LogLevel.ServerMessage => "ServerMessageBrush",
            _ => "ConsoleTextBrush"
        };
        return BrushLookup.Get(key, Brushes.LightGray);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class BotStatusToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is BotStatus status ? status switch
        {
            BotStatus.Running => "Бот работает",
            BotStatus.Connecting => "Подключение…",
            BotStatus.Error => "Ошибка подключения",
            _ => "Бот выключен"
        } : "Бот выключен";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class BotStatusToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        BotStatus status = value is BotStatus s ? s : BotStatus.Disabled;
        bool background = parameter is string p && p.Equals("Background", StringComparison.OrdinalIgnoreCase);
        string key = status switch
        {
            BotStatus.Running => background ? "AccentSoftBrush" : "AccentBrush",
            BotStatus.Connecting => background ? "WarningSoftBrush" : "WarningBrush",
            BotStatus.Error => background ? "DangerSoftBrush" : "DangerBrush",
            _ => background ? "NeutralSoftBrush" : "TextSecondaryBrush"
        };
        return BrushLookup.Get(key, Brushes.Gray);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
