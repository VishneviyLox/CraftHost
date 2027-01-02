using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using CraftHost.Infrastructure;
using CraftHost.Models;

namespace CraftHost.Controls;

/// <summary>
/// Строка консоли с подсветкой: сообщения сервера — розовые, команды из вывода help — жёлтые
/// (сама команда) с обычным описанием, остальные строки — по уровню лога.
/// </summary>
public sealed class LogMessageTextBlock : TextBlock
{
    public static readonly DependencyProperty EntryProperty = DependencyProperty.Register(
        nameof(Entry), typeof(LogEntry), typeof(LogMessageTextBlock),
        new PropertyMetadata(null, OnEntryChanged));

    public LogEntry? Entry
    {
        get => (LogEntry?)GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }

    private static void OnEntryChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((LogMessageTextBlock)d).Rebuild();
    }

    private void Rebuild()
    {
        Inlines.Clear();
        LogEntry? entry = Entry;
        if (entry == null) return;

        if (entry.IsHelpCommand)
        {
            Inlines.Add(new Run(entry.HelpCommand)
            {
                Foreground = BrushLookup.Get("HelpCommandBrush", Brushes.Gold),
                FontWeight = FontWeights.SemiBold
            });
            if (!string.IsNullOrWhiteSpace(entry.HelpDescription))
            {
                Inlines.Add(new Run("  " + entry.HelpDescription)
                {
                    Foreground = BrushLookup.Get("ConsoleTextBrush", Brushes.LightGray)
                });
            }
            return;
        }

        string? msg = entry.Message;
        string key;
        if (entry.Level == LogLevel.Info && msg != null && msg.Contains("joined the game", StringComparison.OrdinalIgnoreCase))
            key = "AccentBrush"; // вход игрока — зелёный маркер
        else if (entry.Level == LogLevel.Info && msg != null && msg.Contains("left the game", StringComparison.OrdinalIgnoreCase))
            key = "WarningBrush"; // выход игрока — янтарный
        else
            key = entry.Level switch
            {
                LogLevel.Warn => "WarningBrush",
                LogLevel.Error => "DangerBrush",
                LogLevel.Command => "AccentBrush",
                LogLevel.System => "SkyBrush",
                LogLevel.ServerMessage => "ServerMessageBrush",
                _ => "ConsoleTextBrush"
            };
        Inlines.Add(new Run(entry.Message) { Foreground = BrushLookup.Get(key, Brushes.LightGray) });
    }
}
