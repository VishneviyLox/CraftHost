namespace CraftHost.Services;

/// <summary>
/// Серверный KubeJS-скрипт для команды <c>/admin send &lt;сообщение&gt;</c>.
/// Игрок пишет сообщение, скрипт печатает в консоль маркер, а CraftHost пересылает его администраторам в Telegram.
/// Устанавливается автоматически при запуске сервера, если в папке сервера есть KubeJS.
/// </summary>
public static class AdminCommandScript
{
    public const string RelativePath = "kubejs/server_scripts/crafthost_admin.js";
    public const string BlockedRelativePath = "crafthost/admin-send-blocked.txt";

    public const string Source = """
// CraftHost: команда /admin send <сообщение> — отправить сообщение администраторам в Telegram.
// Файл устанавливается приложением CraftHost автоматически; изменения могут быть перезаписаны.
ServerEvents.commandRegistry(event => {
  const { commands: Commands, arguments: Arguments } = event
  const Files = Java.loadClass('java.nio.file.Files')
  const Paths = Java.loadClass('java.nio.file.Paths')
  event.register(
    Commands.literal('admin')
      .then(Commands.literal('send')
        .then(Commands.argument('message', Arguments.GREEDY_STRING.create(event))
          .executes(ctx => {
            const player = ctx.source.player
            if (!player) {
              return 0
            }
            const name = String(player.username)
            // Игрокам из списка crafthost/admin-send-blocked.txt (галочка в CraftHost) /admin send запрещён.
            try {
              const blockedPath = Paths.get('crafthost/admin-send-blocked.txt')
              if (Files.exists(blockedPath)) {
                const lines = String(Files.readString(blockedPath)).split('\n')
                for (let i = 0; i < lines.length; i++) {
                  if (String(lines[i]).trim().toLowerCase() === name.toLowerCase()) {
                    player.tell('§cВам запрещено писать администраторам через /admin send.')
                    return 0
                  }
                }
              }
            } catch (e) {
              // если файл недоступен — не блокируем команду
            }
            const message = String(Arguments.GREEDY_STRING.getResult(ctx, 'message')).trim()
            if (!message) {
              player.tell('§cИспользование: /admin send <сообщение>')
              return 0
            }
            console.info('[CraftHost:AdminMessage] ' + name + '|' + message.replace(/[\r\n]+/g, ' '))
            player.tell('§a[CraftHost] Сообщение отправлено администраторам.')
            return 1
          })))
  )
})
""";

    /// <summary>Игроки, которым запрещено писать через /admin send (антиспам).</summary>
    public static IReadOnlyList<string> GetBlocked(string serverDirectory)
    {
        if (string.IsNullOrWhiteSpace(serverDirectory)) return Array.Empty<string>();
        try
        {
            string path = Path.Combine(serverDirectory, BlockedRelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) return Array.Empty<string>();
            return File.ReadAllLines(path)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public static bool IsBlocked(string serverDirectory, string name) =>
        GetBlocked(serverDirectory).Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));

    public static void SetBlocked(string serverDirectory, string name, bool blocked)
    {
        if (string.IsNullOrWhiteSpace(serverDirectory) || string.IsNullOrWhiteSpace(name)) return;
        try
        {
            var list = GetBlocked(serverDirectory).ToList();
            list.RemoveAll(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            if (blocked) list.Add(name.Trim());
            string path = Path.Combine(serverDirectory, BlockedRelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (list.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path, list.OrderBy(n => n, StringComparer.OrdinalIgnoreCase), new System.Text.UTF8Encoding(false));
        }
        catch { /* ignore */ }
    }

    /// <summary>Устанавливает скрипт, если в папке сервера используется KubeJS. Возвращает true, если файл записан.</summary>
    public static bool EnsureInstalled(string serverDirectory)
    {
        if (string.IsNullOrWhiteSpace(serverDirectory)) return false;
        try
        {
            string kubejsDir = Path.Combine(serverDirectory, "kubejs");
            if (!Directory.Exists(kubejsDir)) return false;
            string target = Path.Combine(serverDirectory, RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(target) && string.Equals(File.ReadAllText(target), Source, StringComparison.Ordinal)) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, Source, new System.Text.UTF8Encoding(false));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
