namespace CraftHost.Services;

/// <summary>
/// Серверный KubeJS-скрипт для команды <c>/admin send &lt;сообщение&gt;</c>.
/// Игрок пишет сообщение, скрипт печатает в консоль маркер, а CraftHost пересылает его администраторам в Telegram.
/// Устанавливается автоматически при запуске сервера, если в папке сервера есть KubeJS.
/// </summary>
public static class AdminCommandScript
{
    public const string RelativePath = "kubejs/server_scripts/crafthost_admin.js";

    public const string Source = """
// CraftHost: команда /admin send <сообщение> — отправить сообщение администраторам в Telegram.
// Файл устанавливается приложением CraftHost автоматически; изменения могут быть перезаписаны.
ServerEvents.commandRegistry(event => {
  const { commands: Commands, arguments: Arguments } = event
  event.register(
    Commands.literal('admin')
      .then(Commands.literal('send')
        .then(Commands.argument('message', Arguments.GREEDY_STRING.create(event))
          .executes(ctx => {
            const player = ctx.source.player
            if (!player) {
              return 0
            }
            const message = String(Arguments.GREEDY_STRING.getResult(ctx, 'message')).trim()
            if (!message) {
              player.tell('§cИспользование: /admin send <сообщение>')
              return 0
            }
            const name = String(player.username)
            console.info('[CraftHost:AdminMessage] ' + name + '|' + message.replace(/[\r\n]+/g, ' '))
            player.tell('§a[CraftHost] Сообщение отправлено администраторам.')
            return 1
          })))
  )
})
""";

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
