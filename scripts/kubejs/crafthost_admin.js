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
            const name = String(player.username)
            // Игрокам из списка crafthost/admin-send-blocked.txt (галочка в CraftHost) /admin send запрещён.
            try {
              const text = JsonIO.readString('crafthost/admin-send-blocked.txt')
              if (text) {
                const lines = String(text).split('\n')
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
