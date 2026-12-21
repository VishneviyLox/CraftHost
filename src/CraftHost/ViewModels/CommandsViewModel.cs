using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CraftHost.Infrastructure;
using CraftHost.Models;
using CraftHost.Services;

namespace CraftHost.ViewModels;

public sealed record ActionSuggestion(string Value, string Description, bool IsCustom = false)
{
    public string Display => $"{Value}  —  {Description}";
    public string Badge => IsCustom ? "своё" : "";
    public override string ToString() => Display;
}

public sealed record CommandTemplateOption(string Key, string Label)
{
    public override string ToString() => Label;
}

public sealed class CustomCommandItemViewModel : ObservableObject
{
    private readonly CustomCommandService _service;
    private bool _enabled;

    public Guid Id { get; init; }
    public string CommandText { get; init; } = "";
    public string Description { get; init; } = "";
    public string ActionText { get; init; } = "";
    public bool IsAppAction { get; init; }
    public bool IsScript { get; init; }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (SetProperty(ref _enabled, value)) _service.SetEnabled(Id, value);
        }
    }

    public CustomCommandItemViewModel(CustomCommandService service, CustomCommandDef def)
    {
        _service = service;
        Id = def.Id;
        _enabled = def.Enabled;
        CommandText = def.CommandText;
        Description = string.IsNullOrWhiteSpace(def.Description) ? "Без описания" : def.Description;
        IsAppAction = def.Action.StartsWith("APP:", StringComparison.OrdinalIgnoreCase);
        IsScript = def.Action.StartsWith("SCRIPT:", StringComparison.OrdinalIgnoreCase);
        ActionText = IsScript ? "KubeJS-скрипт из файла" : IsAppAction ? FriendlyAction(def.Action) : "Консоль: " + def.Action;
    }

    /// <summary>Понятные имена действий: APP:STOP → stopServer, APP:SHUTDOWN:60 → shutdownServer, APP:RESTART:60 → restartServer.</summary>
    public static string FriendlyAction(string action)
    {
        string[] p = action.Split(':');
        string delay = p.Length >= 3 ? " (" + p[2] + " с)" : "";
        if (action.StartsWith("APP:STOP", StringComparison.OrdinalIgnoreCase)) return "stopServer";
        if (action.StartsWith("APP:SHUTDOWN", StringComparison.OrdinalIgnoreCase)) return "shutdownServer" + delay;
        if (action.StartsWith("APP:RESTART", StringComparison.OrdinalIgnoreCase)) return "restartServer" + delay;
        return action;
    }
}

public sealed class CommandsViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly CustomCommandService _service;
    private readonly SettingsService _settings;
    private readonly IDialogService _dialogs;

    private CommandTemplateOption? _selectedTemplate;
    private bool _isEditorOpen;
    private Guid _editingId = Guid.Empty;
    private string _editName = "";
    private string _editArg1 = "";
    private string _editArg2 = "";
    private bool _showArg1;
    private bool _showArg2;
    private string _editDescription = "";
    private bool _editEnabled = true;
    private string _editAction = "";
    private string _uploadedFileName = "";
    private string _validationText = "";
    private string _statusText = "";
    private bool _isRestartTemplate;

    public ObservableCollection<CustomCommandItemViewModel> Commands { get; } = new();
    public bool HasCommands => Commands.Count > 0;
    public bool HasNoCommands => Commands.Count == 0;
    public bool HasValidation => !string.IsNullOrWhiteSpace(ValidationText);
    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusText);
    public bool HasUploadedFile => !string.IsNullOrWhiteSpace(UploadedFileName);
    public string HeaderText => $"ПОЛЬЗОВАТЕЛЬСКИЕ КОМАНДЫ ({Commands.Count})";

    public IReadOnlyList<CommandTemplateOption> Templates { get; } =
    [
        new("stop", "Выключить сервер (только OP)"),
        new("shutdown", "Выключить сервер с задержкой (только OP)"),
        new("restart", "Перезапустить сервер с задержкой (только OP)"),
        new("custom", "Другое — своя команда или скрипт")
    ];

    public ObservableCollection<ActionSuggestion> ActionSuggestions { get; } = new();

    public IReadOnlyList<ActionSuggestion> AllActionSuggestions => BuildAllSuggestions();

    private List<ActionSuggestion> BuildAllSuggestions()
    {
        var list = new List<ActionSuggestion>(BuiltinActionSuggestions);
        foreach (CustomActionPreset c in _service.GetCustomActions())
        {
            if (!list.Any(s => string.Equals(s.Value, c.Value, StringComparison.OrdinalIgnoreCase)))
                list.Add(new ActionSuggestion(c.Value, c.Description, IsCustom: true));
        }
        return list;
    }

    private static readonly IReadOnlyList<ActionSuggestion> BuiltinActionSuggestions =
    [
        new("stopServer", "выключить сервер"),
        new("shutdownServer", "выключить сервер с задержкой (60 с)"),
        new("restartServer", "перезапустить сервер с задержкой (60 с)"),
        new("shutdownServer 15", "выключить сервер через 15 секунд"),
        new("shutdownServer 30", "выключить сервер через 30 секунд"),
        new("shutdownServer 300", "выключить сервер через 5 минут"),
        new("restartServer 15", "перезапустить сервер через 15 секунд"),
        new("restartServer 30", "перезапустить сервер через 30 секунд"),
        new("restartServer 300", "перезапустить сервер через 5 минут"),
        new("CMD:say Привет", "сообщение в чат от имени сервера"),
        new("CMD:say §aПривет", "цветное сообщение в чат (§ — цветовой код)"),
        new("CMD:tellraw @a {\"text\":\"Привет\"}", "сообщение в чат в формате JSON"),
        new("CMD:time set day", "установить день"),
        new("CMD:time set night", "установить ночь"),
        new("CMD:weather clear", "ясная погода"),
        new("CMD:weather rain", "дождь"),
        new("CMD:weather thunder", "гроза"),
        new("CMD:save-all", "сохранить мир"),
        new("CMD:save-off", "выключить автосохранение"),
        new("CMD:save-on", "включить автосохранение"),
        new("CMD:whitelist reload", "перечитать whitelist"),
        new("CMD:whitelist add Игрок", "добавить игрока в whitelist"),
        new("CMD:whitelist remove Игрок", "убрать игрока из whitelist"),
        new("CMD:list", "список игроков онлайн"),
        new("CMD:seed", "показать сид мира"),
        new("CMD:difficulty normal", "обычная сложность"),
        new("CMD:difficulty hard", "сложная сложность"),
        new("CMD:gamemode survival Игрок", "режим выживания игроку"),
        new("CMD:gamemode creative Игрок", "творческий режим игроку"),
        new("CMD:gamemode adventure Игрок", "режим приключения игроку"),
        new("CMD:gamemode spectator Игрок", "режим наблюдателя игроку"),
        new("CMD:give Игрок minecraft:diamond 1", "выдать предмет игроку"),
        new("CMD:clear Игрок", "очистить инвентарь игроку"),
        new("CMD:tp Игрок 0 100 0", "телепортировать игрока"),
        new("CMD:effect give Игрок speed 60 1", "выдать эффект игроку"),
        new("CMD:effect clear Игрок", "снять эффекты с игрока"),
        new("CMD:xp add Игрок 100", "выдать опыт игроку"),
        new("CMD:enchant Игрок minecraft:sharpness 5", "зачаровать предмет в руке"),
        new("CMD:summon minecraft:lightning_bolt", "вызвать молнию"),
        new("CMD:kill Игрок", "убить игрока"),
        new("CMD:title Игрок title {\"text\":\"Привет\"}", "показать заголовок на экране"),
        new("CMD:playsound minecraft:entity.player.levelup master Игрок", "проиграть звук игроку"),
        new("CMD:particle minecraft:flame ~ ~ ~ 0 0 0 0 1", "создать частицы"),
        new("CMD:spawnpoint Игрок", "установить точку возрождения"),
        new("CMD:setworldspawn", "установить спавн мира"),
        new("CMD:kick Игрок причина", "кикнуть игрока"),
        new("CMD:ban Игрок причина", "забанить игрока"),
        new("CMD:pardon Игрок", "разбанить игрока"),
        new("CMD:op Игрок", "выдать права оператора"),
        new("CMD:deop Игрок", "снять права оператора"),
        new("CMD:reload", "перезагрузить датапаки"),
        new("SCRIPT:", "KubeJS-скрипт (или загрузите файл кнопкой)")
    ];

    /// <summary>Понятная запись APP-действия для поля ввода: APP:RESTART:30 → «restartServer 30».</summary>
    public static string FriendlyActionInput(string action)
    {
        if (action.StartsWith("APP:STOP", StringComparison.OrdinalIgnoreCase)) return "stopServer";
        string[] p = action.Split(':');
        string delay = p.Length >= 3 && p[2].Length > 0 ? " " + p[2] : "";
        if (action.StartsWith("APP:SHUTDOWN", StringComparison.OrdinalIgnoreCase)) return "shutdownServer" + delay;
        if (action.StartsWith("APP:RESTART", StringComparison.OrdinalIgnoreCase)) return "restartServer" + delay;
        return action;
    }

    public IReadOnlyList<ActionSuggestion> FilterActions(string? text)
    {
        string q = (text ?? "").Trim().ToLowerInvariant();
        List<ActionSuggestion> all = BuildAllSuggestions();
        if (q.Length == 0) return all;
        var starts = new List<ActionSuggestion>();
        var contains = new List<ActionSuggestion>();
        foreach (ActionSuggestion s in all)
        {
            string v = s.Value.ToLowerInvariant();
            if (v.StartsWith(q, StringComparison.Ordinal)) starts.Add(s);
            else if (v.Contains(q, StringComparison.Ordinal) || s.Description.ToLowerInvariant().Contains(q, StringComparison.Ordinal)) contains.Add(s);
        }
        var result = new List<ActionSuggestion>();
        // Если пользователь ввёл APP-действие (например, APP:rESTART) — подсказываем понятное имя restartServer.
        if (q.StartsWith("app:", StringComparison.Ordinal))
        {
            string normalized = CustomCommandService.NormalizeAction(q);
            string friendly = FriendlyActionInput(normalized);
            result.Add(new ActionSuggestion(friendly, "из APP-действия " + normalized));
        }
        foreach (ActionSuggestion s in starts.Concat(contains))
            if (!result.Any(r => string.Equals(r.Value, s.Value, StringComparison.OrdinalIgnoreCase))) result.Add(s);
        return result;
    }

    /// <summary>Обновляет список подсказок для всплывающего окна автозаполнения.</summary>
    public void UpdateActionSuggestions(string? text)
    {
        IReadOnlyList<ActionSuggestion> filtered = FilterActions(text);
        ActionSuggestions.Clear();
        foreach (ActionSuggestion s in filtered) ActionSuggestions.Add(s);
        OnPropertyChanged(nameof(HasCustomAction));
        DeleteCustomActionCommand?.RaiseCanExecuteChanged();
    }

    public bool HasCustomAction => _service.GetCustomActions().Any(a => a.Value.Equals((EditAction ?? "").Trim(), StringComparison.OrdinalIgnoreCase));

    public CommandTemplateOption? SelectedTemplate
    {
        get => _selectedTemplate;
        set
        {
            if (!SetProperty(ref _selectedTemplate, value)) return;
            if (value != null) ApplyTemplate(value.Key);
        }
    }

    public bool IsEditorOpen { get => _isEditorOpen; private set => SetProperty(ref _isEditorOpen, value); }
    public string EditName { get => _editName; set { if (SetProperty(ref _editName, value)) ValidationText = ""; } }
    public string EditArg1 { get => _editArg1; set { if (SetProperty(ref _editArg1, value)) ValidationText = ""; } }
    public string EditArg2 { get => _editArg2; set { if (SetProperty(ref _editArg2, value)) ValidationText = ""; } }
    public bool ShowArg1 { get => _showArg1; private set { if (SetProperty(ref _showArg1, value)) { OnPropertyChanged(nameof(CanAddArg)); OnPropertyChanged(nameof(CanRemoveArg)); AddArgCommand?.RaiseCanExecuteChanged(); RemoveArgCommand?.RaiseCanExecuteChanged(); } } }
    public bool ShowArg2 { get => _showArg2; private set { if (SetProperty(ref _showArg2, value)) { OnPropertyChanged(nameof(CanAddArg)); OnPropertyChanged(nameof(CanRemoveArg)); AddArgCommand?.RaiseCanExecuteChanged(); RemoveArgCommand?.RaiseCanExecuteChanged(); } } }
    public bool CanAddArg => !ShowArg2;
    public bool CanRemoveArg => ShowArg1 || ShowArg2;
    public string EditDescription { get => _editDescription; set { if (SetProperty(ref _editDescription, value)) { OnPropertyChanged(nameof(DescriptionLengthText)); ValidationText = ""; } } }
    public string DescriptionLengthText => $"{(_editDescription ?? "").Length}/50";
    public bool EditEnabled { get => _editEnabled; set => SetProperty(ref _editEnabled, value); }
    public string EditAction { get => _editAction; set { if (SetProperty(ref _editAction, value)) { ValidationText = ""; OnPropertyChanged(nameof(HasCustomAction)); DeleteCustomActionCommand?.RaiseCanExecuteChanged(); } } }
    public string UploadedFileName { get => _uploadedFileName; private set { if (SetProperty(ref _uploadedFileName, value)) OnPropertyChanged(nameof(HasUploadedFile)); } }
    public string ValidationText { get => _validationText; private set { if (SetProperty(ref _validationText, value)) OnPropertyChanged(nameof(HasValidation)); } }
    public string StatusText { get => _statusText; private set { if (SetProperty(ref _statusText, value)) OnPropertyChanged(nameof(HasStatus)); } }
    public string EditorTitle => _editingId == Guid.Empty ? "Новая команда" : "Редактирование команды";

    public RelayCommand OpenNewCommand { get; }
    public RelayCommand AddArgCommand { get; }
    public RelayCommand RemoveArgCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand UploadScriptCommand { get; }
    public RelayCommand SaveCustomActionCommand { get; }
    public RelayCommand DeleteCustomActionCommand { get; }
    public RelayCommand<CustomCommandItemViewModel> EditCommand { get; }
    public RelayCommand<CustomCommandItemViewModel> DeleteCommand { get; }
    public RelayCommand RefreshCommand { get; }

    public CommandsViewModel(MainViewModel main, CustomCommandService service, SettingsService settings, IDialogService dialogs)
    {
        _main = main;
        _service = service;
        _settings = settings;
        _dialogs = dialogs;
        OpenNewCommand = new RelayCommand(OpenNew);
        AddArgCommand = new RelayCommand(AddArg, () => CanAddArg);
        RemoveArgCommand = new RelayCommand(RemoveArg, () => CanRemoveArg);
        SaveCommand = new RelayCommand(Save);
        CancelCommand = new RelayCommand(CloseEditor);
        UploadScriptCommand = new RelayCommand(UploadScript);
        SaveCustomActionCommand = new RelayCommand(SaveCustomAction);
        DeleteCustomActionCommand = new RelayCommand(DeleteCustomAction, () => HasCustomAction);
        EditCommand = new RelayCommand<CustomCommandItemViewModel>(item => { if (item != null) OpenEdit(item.Id); });
        DeleteCommand = new RelayCommand<CustomCommandItemViewModel>(item => { if (item != null) _ = DeleteAsync(item); });
        RefreshCommand = new RelayCommand(Refresh);
        _service.CommandsChanged += OnChanged;
        Refresh();
    }

    private void OnChanged() => Application.Current?.Dispatcher.BeginInvoke(Refresh);

    public void Refresh()
    {
        IReadOnlyList<CustomCommandDef> list = _service.GetCommands();
        Commands.Clear();
        foreach (CustomCommandDef c in list) Commands.Add(new CustomCommandItemViewModel(_service, c));
        OnPropertyChanged(nameof(HasCommands));
        OnPropertyChanged(nameof(HasNoCommands));
        OnPropertyChanged(nameof(HeaderText));
        UpdateActionSuggestions(EditAction);
    }

    private void OpenNew()
    {
        _editingId = Guid.Empty;
        _selectedTemplate = Templates.FirstOrDefault(t => t.Key == "custom");
        OnPropertyChanged(nameof(SelectedTemplate));
        ApplyTemplate("custom");
    }

    private void ApplyTemplate(string key)
    {
        _editingId = Guid.Empty;
        UploadedFileName = "";
        ValidationText = "";
        EditEnabled = true;
        _isRestartTemplate = key == "restart";
        if (key == "stop")
        {
            EditName = "server"; EditArg1 = "stop"; EditArg2 = ""; ShowArg1 = true; ShowArg2 = false;
            EditDescription = "Выключить сервер"; EditAction = "stopServer";
        }
        else if (key == "shutdown")
        {
            EditName = "server"; EditArg1 = "shutdown"; EditArg2 = "60"; ShowArg1 = true; ShowArg2 = true;
            EditDescription = "Выключить сервер с задержкой"; EditAction = "shutdownServer 60";
        }
        else if (key == "restart")
        {
            EditName = "server"; EditArg1 = "restart"; EditArg2 = "60"; ShowArg1 = true; ShowArg2 = true;
            EditDescription = "Перезапустить сервер с задержкой"; EditAction = "restartServer 60";
        }
        else
        {
            EditName = ""; EditArg1 = ""; EditArg2 = ""; ShowArg1 = false; ShowArg2 = false;
            EditDescription = ""; EditAction = "";
        }
        OnPropertyChanged(nameof(EditorTitle));
        OnPropertyChanged(nameof(CanAddArg));
        AddArgCommand.RaiseCanExecuteChanged();
        UpdateActionSuggestions(EditAction);
        IsEditorOpen = true;
    }

    private void AddArg()
    {
        if (!ShowArg1) ShowArg1 = true;
        else if (!ShowArg2) ShowArg2 = true;
        AddArgCommand.RaiseCanExecuteChanged();
        RemoveArgCommand.RaiseCanExecuteChanged();
    }

    private void RemoveArg()
    {
        if (ShowArg2)
        {
            EditArg2 = "";
            ShowArg2 = false;
        }
        else if (ShowArg1)
        {
            EditArg1 = "";
            ShowArg1 = false;
        }
        AddArgCommand.RaiseCanExecuteChanged();
        RemoveArgCommand.RaiseCanExecuteChanged();
    }

    private void UploadScript()
    {
        string? file = _dialogs.PickFile("Выбрать скрипт KubeJS (*.js) или текстовый файл", "Скрипты (*.js;*.txt)|*.js;*.txt|Все файлы (*.*)|*.*");
        if (file == null) return;
        try
        {
            string content = File.ReadAllText(file);
            EditAction = "SCRIPT:" + content;
            UploadedFileName = Path.GetFileName(file);
        }
        catch (Exception ex)
        {
            ValidationText = "Не удалось прочитать файл: " + ex.Message;
        }
    }

    private void Save()
    {
        string name = (EditName ?? "").Trim().TrimStart('/');
        if (name.Length == 0) { ValidationText = "Укажите имя команды — первое поле после «/»."; return; }
        if (name.Any(char.IsWhiteSpace)) { ValidationText = "Имя команды не должно содержать пробелы — добавьте аргументы кнопкой «+»."; return; }
        var args = new List<string>();
        if (ShowArg1 && !string.IsNullOrWhiteSpace(EditArg1)) args.Add(EditArg1.Trim());
        if (ShowArg2 && !string.IsNullOrWhiteSpace(EditArg2)) args.Add(EditArg2.Trim());
        string action = (EditAction ?? "").Trim();
        if (SelectedTemplate?.Key == "stop") action = "APP:STOP";
        else if (SelectedTemplate?.Key == "shutdown")
        {
            if (!int.TryParse(EditArg2, out int delay) || delay is < 0 or > 3600) { ValidationText = "Задержка выключения — целое число секунд от 0 до 3600."; return; }
            action = "APP:SHUTDOWN:" + delay;
        }
        else if (SelectedTemplate?.Key == "restart")
        {
            if (!int.TryParse(EditArg2, out int delay) || delay is < 0 or > 3600) { ValidationText = "Задержка перезапуска — целое число секунд от 0 до 3600."; return; }
            action = "APP:RESTART:" + delay;
        }
        else
        {
            action = CustomCommandService.NormalizeAction(action);
        }
        if (action.Length == 0)
        {
            ValidationText = "Для команды «Другое» укажите действие: команду консоли (например, say Привет), алиас из словаря (shutdown, restart, shutdown_delay) или загрузите KubeJS-скрипт.";
            return;
        }
        if (action.Length > 0 && !action.StartsWith("APP:", StringComparison.OrdinalIgnoreCase) && !action.StartsWith("SCRIPT:", StringComparison.OrdinalIgnoreCase) && action.Length > 256)
        {
            ValidationText = "Команда консоли слишком длинная (до 256 символов).";
            return;
        }
        string desc = (EditDescription ?? "").Trim();
        if (desc.Length > 50) desc = desc[..50];
        try
        {
            CustomCommandDef def = new()
            {
                Id = _editingId == Guid.Empty ? Guid.NewGuid() : _editingId,
                Name = name,
                Args = args,
                Description = desc,
                Enabled = EditEnabled,
                Action = action
            };
            if (_editingId != Guid.Empty)
            {
                CustomCommandDef? old = _service.GetCommands().FirstOrDefault(c => c.Id == _editingId);
                if (old != null) def.CreatedAt = old.CreatedAt;
            }
            CustomCommandDef saved = _service.Save(def);
            StatusText = $"Команда {saved.CommandText} сохранена. KubeJS-скрипт обновлён; если сервер запущен, перезапустите его или выполните /reload (KubeJS).";
            _main.Notify($"Команда {saved.CommandText} сохранена.", SnackbarKind.Success);
            CloseEditor();
            Refresh();
        }
        catch (Exception ex)
        {
            ValidationText = ex.Message;
        }
    }

    private void OpenEdit(Guid id)
    {
        CustomCommandDef? def = _service.GetCommands().FirstOrDefault(c => c.Id == id);
        if (def == null) return;
        _editingId = id;
        _selectedTemplate = Templates.FirstOrDefault(t => t.Key == "custom");
        OnPropertyChanged(nameof(SelectedTemplate));
        _isRestartTemplate = def.Action.StartsWith("APP:RESTART", StringComparison.OrdinalIgnoreCase);
        EditName = def.Name;
        ShowArg1 = def.Args.Count >= 1;
        ShowArg2 = def.Args.Count >= 2;
        EditArg1 = def.Args.Count >= 1 ? def.Args[0] : "";
        EditArg2 = def.Args.Count >= 2 ? def.Args[1] : "";
        EditDescription = def.Description;
        EditEnabled = def.Enabled;
        if (def.Action.StartsWith("SCRIPT:", StringComparison.OrdinalIgnoreCase))
        {
            EditAction = def.Action;
            UploadedFileName = "загруженный скрипт";
        }
        else if (def.Action.StartsWith("APP:", StringComparison.OrdinalIgnoreCase))
        {
            EditAction = FriendlyActionInput(def.Action);
            UploadedFileName = "";
        }
        else
        {
            EditAction = def.Action;
            UploadedFileName = "";
        }
        ValidationText = "";
        OnPropertyChanged(nameof(EditorTitle));
        OnPropertyChanged(nameof(CanAddArg));
        AddArgCommand.RaiseCanExecuteChanged();
        UpdateActionSuggestions(EditAction);
        IsEditorOpen = true;
    }

    private void SaveCustomAction()
    {
        string value = (EditAction ?? "").Trim();
        if (value.Length == 0) { ValidationText = "Введите действие, чтобы сохранить его в словарь."; return; }
        if (value.StartsWith("SCRIPT:", StringComparison.OrdinalIgnoreCase)) { ValidationText = "Скрипт не нужно сохранять в словарь — он хранится вместе с командой."; return; }
        try
        {
            CustomActionPreset saved = _service.AddCustomAction(value, "своё действие");
            ValidationText = "";
            StatusText = $"Действие «{saved.Value}» сохранено в словаре подсказок.";
            UpdateActionSuggestions(value);
        }
        catch (Exception ex) { ValidationText = ex.Message; }
    }

    private void DeleteCustomAction()
    {
        string value = (EditAction ?? "").Trim();
        if (!_service.RemoveCustomAction(value)) return;
        StatusText = $"Действие «{value}» удалено из словаря подсказок.";
        UpdateActionSuggestions(EditAction);
        OnPropertyChanged(nameof(HasCustomAction));
        DeleteCustomActionCommand.RaiseCanExecuteChanged();
    }

    private void CloseEditor()
    {
        IsEditorOpen = false;
        ValidationText = "";
        _editingId = Guid.Empty;
        _selectedTemplate = null;
        OnPropertyChanged(nameof(SelectedTemplate));
    }

    private async Task DeleteAsync(CustomCommandItemViewModel item)
    {
        bool ok = await _dialogs.ConfirmAsync("Удалить команду?", $"Удалить команду {item.CommandText}? Она исчезнет из игры после перезапуска сервера (или /reload KubeJS).", "Удалить", "Отмена");
        if (!ok) return;
        _service.Delete(item.Id);
        StatusText = $"Команда {item.CommandText} удалена.";
        Refresh();
    }

    public void OnNavigatedTo() => Refresh();

    public void Dispose()
    {
        _service.CommandsChanged -= OnChanged;
    }
}
