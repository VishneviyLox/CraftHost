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
