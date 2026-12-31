# Команды Vega и права доступа

В чате вводите имя с `/`, в серверной консоли — без него. На своём сервере используйте `/help [страница]` для списка доступных команд, `/help <команда>` для справки и `/aliases <имя>` для поиска алиасов. Загруженные плагины могут добавлять свои команды.

Для снятия мута используйте `/unmute <ник>`, номер слота, имя аккаунта вне игры или UUID самой записи мута. При выдаче запрещённого предмета команда `/give` проверяет исключения для получателя.

У `/re` доступны сокращения `d`, `del`, `n`, `rn`, `l`, `rs`, `exp`, `mv`, `a`, `r`, `ag`, `rg`, `i`, `p`, `so`, `cm`. Например, `/re mv town 5 r` сдвинет регион вправо, `/re cm town` удалит индивидуальные разрешения, сохранив группы и владельца. С RegionExt.Core команда `/re fr town` создаёт регион по двум ударам, `/re frb` отменяет выбор. Модуль RegionExt.Requests обслуживает `/re lr`, `/re ri`, `/re ra` и `/re rd`.

После RC23 встроенная проверка инвентаря вызывается через `/inventory`. Обновите скрипты, которые использовали `/invsee`. Это имя теперь принадлежит отдельному плагину InvSee. Плагин требует входа в аккаунт и SSC. Для просмотра нужно право `invsee`, для сохранения дополнительно `invsee.save`. Доступ к персонажам вне игры включается отдельно в [настройках модулей](config-operations.md).

Таблицы показывают права, которые проверяет диспетчер при входе в команду. Достаточно одного права из ячейки. Графа «Оба» означает, что команду могут вызвать игрок и консоль. Некоторые операции требуют персонажа в мире или дополнительного права. Эти условия перечислены в [проверках отдельных действий](#проверки-отдельных-действий) и [правах на мировые события](#права-на-мировые-события).

В ячейках синтаксиса продолжение с новой строки относится к той же команде. Например, `add <name>` в строке `/warp` вводится как `/warp add <name>`. Угловые скобки обозначают обязательный аргумент, квадратные — необязательный. Имена команд и прав одинаковы для всех языков интерфейса.

## Справка, чат и сведения об игроках

`/who`, `/online` и `/playing` показывают игроков по серверам. Первым идёт текущий сервер, затем те, с которыми он напрямую обменивается данными и которые уже принимают игроков. Песочницы входят в список своего сервера. Прочерк означает, что игроков нет, многоточие — что известно только количество. Следующую страницу можно открыть командой `/who 2`. С правом `vega.admin.seeplayerids` команда `/who -i` показывает номера слотов в текущем мире.

| Команда и алиасы | Синтаксис | Права для вызова (любое из перечисленных) | Откуда |
|---|---|---|---|
| `/help` | `help [command or page]` | Без отдельного права | Оба |
| `/aliases` | `aliases <command or alias>` | Без отдельного права | Оба |
| `/lang`, `/language` | `lang`<br>`lang list`<br>`lang <culture>`<br>`lang reset` | `vega.commands.lang` | Оба |
| `/playing`, `/online`, `/who` | `playing [-i] [page]` | `vega.commands.playing` | Оба |
| `/playtime` | `playtime` | `vega.commands.playtime` | Игрок |
| `/platform` | `platform [player]` | `vega.players.platform.self`<br>`vega.players.platform.others` | Оба |
| `/platforms` | `platforms` | `vega.players.platform.others` | Оба |
| `/accountinfo`, `/ai` | `accountinfo <account>` | `vega.accounts.inspect`<br>`vega.accounts.manage`<br>`vega.accountinfo.check` | Оба |
| `/ai-id`, `/accountinfo-id` | `ai-id <account id>` | `vega.accounts.inspect`<br>`vega.accounts.manage`<br>`vega.accountinfo.check` | Оба |
| `/userinfo`, `/ui` | `userinfo <player>` | `vega.players.inspect`<br>`vega.admin.userinfo` | Оба |
| `/whisper`, `/w`, `/tell`, `/pm`, `/dm` | `whisper <player> <message>` | `vega.whisper`<br>`vega.chat.whisper` | Оба |
| `/reply`, `/r` | `reply <message>` | `vega.whisper`<br>`vega.chat.whisper` | Оба |
| `/wallow`, `/wa` | `wallow` | `vega.whisper`<br>`vega.chat.whisper` | Игрок |
| `/me` | `me <action>` | `vega.thirdperson`<br>`vega.chat.me` | Оба |
| `/party`, `/p` | `party <message>` | `vega.partychat`<br>`vega.chat.party` | Игрок |
| `/broadcast`, `/bc`, `/say` | `broadcast <message>` | `vega.admin.broadcast` | Оба |
| `/motd` | `motd` | `vega.commands.motd` | Оба |
| `/rules` | `rules` | `vega.commands.rules` | Оба |
| `/death` | `death` | `vega.players.deaths.self` | Игрок |
| `/pvpdeath` | `pvpdeath` | `vega.players.deaths.self` | Игрок |
| `/alldeath` | `alldeath [page]` | `vega.players.deaths.others` | Оба |
| `/allpvpdeath` | `allpvpdeath [page]` | `vega.players.deaths.others` | Оба |
| `/bossdamage` | `bossdamage [page]` | `vega.commands.bossdamage` | Оба |

## Аккаунты, группы и модерация

Поиск связанных аккаунтов доступен с правом `multiboxing`. Команда `/mb` использует адрес и UUID текущего подключения, для офлайн-аккаунта берёт последние известные значения. Достаточно совпадения одного признака. В выборке учитывается история IP новой базы Vega. Общий адрес или UUID сам по себе не доказывает, что аккаунтами пользуется один человек.

| Команда и алиасы | Синтаксис | Права для вызова (любое из перечисленных) | Откуда |
|---|---|---|---|
| `/register` | `register <password>`<br>`register <account> <password>` | `vega.account.register` | Игрок |
| `/mb` | `mb <player> [page]` | `multiboxing` | Оба |
| `/mb-ip` | `mb-ip <ip> [page]` | `multiboxing` | Оба |
| `/mb-uuid` | `mb-uuid <uuid> [page]` | `multiboxing` | Оба |
| `/login` | `login <password>`<br>`login <account> <password>` | `vega.account.login` | Игрок |
| `/logout` | `logout` | `vega.account.logout` | Игрок |
| `/password` | `password <current> <new>` | `vega.account.changepassword` | Игрок |
| `/setup` | `setup <registered-account>` | `vega.accounts.manage` | Консоль |
| `/account` | `account list [page]`<br>`show <name>`<br>`create\|add <name> <password> [group]`<br>`delete\|del <name>`<br>`group <name> <group>`<br>`password <name> <new-password>`<br>`temp <name> <group> <duration>`<br>`temp-clear <name>`<br>`temp-list`<br>`temp-info <account>`<br>`help` | `vega.accounts.manage` | Оба |
| `/user` | `user help`<br>`add <name> <password> <group>`<br>`del <name>`<br>`password <name> <password>`<br>`group <name> <group>` | `vega.superadmin.user`<br>`vega.accounts.manage` | Оба |
| `/perm` | `perm <permission> [page]` | `vega.superadmin.user` | Оба |
| `/checkperms` | `checkperms [page]` | `vega.superadmin.user` | Оба |
| `/gu`, `/groupusers` | `gu <group> [page]` | `vega.admin.userinfo` | Оба |
| `/grouptree`, `/grouphierarchy` | `grouptree [page]` | `vega.admin.userinfo` | Оба |
| `/group` | `group help [page]`<br>`list [page]`<br>`show <name>`<br>`listperm <name> [page]`<br>`create <name> [parent]`<br>`add <name> [permissions...]`<br>`delete\|del <name>`<br>`rename <name> <new-name>`<br>`parent <name> [parent\|none]`<br>`grant\|addperm\|deny\|revoke\|delperm <name\|*> <permissions...>`<br>`prefix\|suffix\|color <name> [value\|none]` | `vega.groups.manage`<br>`vega.admin.group` | Оба |
| `/tempg`, `/tg` | `tempg add <account name/id> <group> [duration]`<br>`tempg del <account>`<br>`tempg info <account>`<br>`tempg list [page]`<br>`tempg help`<br>`<account> clear` | `vega.accounts.manage`<br>`vega.admin.tempgroup` | Оба |
| `/tempgroup` | `tempgroup <username> <new group> [time]`<br>`<account> clear`<br>`add\|del\|info\|list\|help` (как у `/tempg`) | `vega.accounts.manage`<br>`vega.admin.tempgroup` | Оба |
| `/tempstatus`, `/temps`, `/ts` | `tempstatus` | `vega.admin.tempgroup.status`<br>`vega.accounts.manage` | Игрок |
| `/su` | `su` | `vega.su` | Игрок |
| `/sudo` | `sudo /command [arguments]` | `vega.su` | Игрок |
| `/kick` | `kick <player> [reason]` | `vega.admin.kick` | Оба |
| `/ban` | `ban add <target> [reason] [duration] [-a] [-u] [-n] [-ip] [-e]`<br>`ban del <id>`<br>`ban list [page]`<br>`ban details <id>`<br>`ban help [topic]` | `vega.admin.ban` | Оба |
| `/bantools`, `/bantool`, `/bt` | `bantools help`<br>`add <player> <reason> [time]`<br>`addip <ip> <reason> [time]`<br>`addrange <range> [reason] [time]`<br>`delrange <range>`<br>`listrange [page]`<br>`info <player/IP>` | `vega.admin.ban` | Оба |
| `/mute`, `/unmute` | `mute <online-player> <duration> [reason]`<br>`mute add <player/account> [time] [reason]`<br>`mute del <player/account>`<br>`mute add <name\|account> <value> <duration> [reason]`<br>`mute list [page]`<br>`mute show <id>`<br>`unmute <player/account/slot/id>` | `vega.admin.mute`<br>`extendedbans.mute` | Оба |
| `/whitelist` | `whitelist list [page]`<br>`on`<br>`off`<br>`add <ip\|cidr>`<br>`del <ip\|cidr>` | `vega.admin.whitelist` | Оба |

Форма с отдельным именем аккаунта доступна, когда в `config/authentication.json` включён соответствующий параметр. По умолчанию `allowRegisterAnyUsername` выключен, а `allowLoginAnyUsername` включён.

### Баны игроков и номера тикетов

`/bt add ExamplePlayer "порча построек" 30m` и `/ban add ExamplePlayer "порча построек" 30m` блокируют авторизованный аккаунт, UUID клиента и IP игрока, если эти данные известны. У гостя нет привязанного аккаунта. Ник персонажа может отличаться от логина. Чтобы заблокировать только ник, укажите `-n` в конце `/ban add`. Для блокировки только аккаунта укажите `-a`. Если игрока нет в сети, `/bt add` ищет аккаунт по логину и использует его последние известные IP и UUID.

Для каждого признака выдаётся отдельный тикет с общим сроком. Игрок видит номер сработавшего тикета, причину, дату окончания в UTC и оставшееся время либо отметку о бессрочном бане. `/bt info <логин>` показывает активные баны, `/ban details <номер>` открывает сведения об одном тикете. `/ban del <номер>` снимает только этот тикет. Для полного разбана проверьте остальные связанные тикеты. Для просмотра IP и UUID требуется право `vega.moderation.sensitive`.

### Блокировка диапазонов IP

В `/bt addrange` и `/bt delrange` можно заменить звёздочкой одну или две последние части IPv4-адреса. Обе границы входят в диапазон.

| Маска | Запись CIDR | Первый адрес | Последний адрес |
|---|---|---|---|
| `100.100.100.*` | `100.100.100.0/24` | `100.100.100.0` | `100.100.100.255` |
| `100.100.*.*` | `100.100.0.0/16` | `100.100.0.0` | `100.100.255.255` |

- `/bt addrange 100.100.100.* "Спам в чате" 1h` блокирует диапазон на час. Причину из нескольких слов заключайте в кавычки.
- `/bt addrange 100.100.100.* 30m` задаёт только срок. Если причина пропущена, Vega подставляет стандартную.
- `/bt addrange 100.100.*.*` блокирует **65 536 адресов бессрочно**. Без срока или со сроком `0` блокировка действует до снятия, даже если указана причина.
- `/bt info 100.100.100.42` показывает в том числе блокировки сетей, в которые входит этот IP. `/bt listrange 2` открывает вторую страницу активных диапазонов. На странице до 10 записей.
- `/bt delrange 100.100.100.*` и `/bt delrange 100.100.100.0/24` снимают одну и ту же блокировку. Если адрес входит ещё и в заблокированную сеть `100.100.*.*`, она продолжит действовать.

Для новых блокировок IPv4 разрешены префиксы от `/16` до `/32`. Старую блокировку более широкой сети можно снять по её CIDR. Для IPv6 используйте CIDR, например `2001:db8::/64`.

## Навигация и регионы

| Команда и алиасы | Синтаксис | Права для вызова (любое из перечисленных) | Откуда |
|---|---|---|---|
| `/spawn` | `spawn` | `vega.navigation.spawn`<br>`vega.tp.spawn` | Игрок |
| `/home` | `home` | `vega.navigation.home`<br>`vega.tp.home` | Игрок |
| `/myhome` | `myhome [home name\|-l]` | `homes.tp`<br>`vega.navigation.homes.tp` | Игрок |
| `/sethome` | `sethome [home name]` | `homes.set`<br>`vega.navigation.homes.set` | Игрок |
| `/delhome` | `delhome [home name]` | `homes.delete`<br>`vega.navigation.homes.delete` | Игрок |
| `/tp` | `tp <player>`<br>`tp <source\|*> <destination>` | `vega.navigation.tp`<br>`vega.tp.self` | Игрок |
| `/tphere` | `tphere <player\|*>` | `vega.navigation.others`<br>`vega.tp.others` | Игрок |
| `/tpallow` | `tpallow` | `vega.navigation.allow`<br>`vega.tp.block` | Игрок |
| `/tppos` | `tppos <tile-x> <tile-y>` | `vega.navigation.tppos`<br>`vega.tp.pos` | Игрок |
| `/rtp` | `rtp` | `randomtp` | Игрок |
| `/pos` | `pos [player]` | `vega.navigation.pos`<br>`vega.tp.getpos` | Игрок |
| `/tpnpc` | `tpnpc <npc-name\|slot:number>` | `vega.navigation.tpnpc`<br>`vega.tp.npc` | Игрок |
| `/warp` | `warp <name>`<br>`list [page]`<br>`add <name>`<br>`del <name>`<br>`hide <name> <true\|false>`<br>`send <player> <name>` | `vega.navigation.warp`<br>`vega.warp` | Оба |
| `/region`, `/re` | `region list [page]`<br>`show <name>`<br>`info <name> [-d] [page]`<br>`create <name> <x> <y> <width> <height> [priority] [owner]`<br>`delete <name>`<br>`rename <name> <new-name>`<br>`resize <name> <x> <y> <width> <height>`<br>`resize\|expand <name> <u/d/l/r> <amount>`<br>`priority\|z <name> <value>`<br>`owner <name> <owner\|none>`<br>`member\|group <name> add\|remove <subject>`<br>`allow\|remove\|allowg\|removeg <subject> <region>`<br>`flag <name> <flag> <true\|false>`<br>`protect <region> <true\|false>`<br>`set <1/2> [x y]`<br>`clear`<br>`define <name>`<br>`name [-u] [-z] [-p]`<br>`name <x> <y>`<br>`tp <name>`<br>`help [page]` | `vega.regions.manage`<br>`vega.admin.region` | Оба |
| `/protectspawn` | `protectspawn [on\|off\|status\|radius <1..1000>]` | `vega.world.protectspawn`<br>`vega.world.editspawn` | Оба |
| `/antibuild` | `antibuild [on\|off\|status]` | `vega.world.antibuild`<br>`vega.admin.antibuild` | Оба |

`/rtp` использует механику зелья телепортации и даёт эффект подсолнуха на минуту. Для перехода по метке на карте нужно отдельное право `teleport-by-ping` и включённая настройка `teleportByPing`.

## Предметы, персонажи и NPC

| Команда и алиасы | Синтаксис | Права для вызова (любое из перечисленных) | Откуда |
|---|---|---|---|
| `/inventory` | `inventory <player> [set <revision> <slot> <item-type> <stack> [prefix]]` | `vega.inventory.inspect` | Оба |
| `/item`, `/i` | `item <item> [stack] [prefix-id\|name]` | `vega.items.self`<br>`vega.item.spawn` | Игрок |
| `/give`, `/g` | `give <item> <player> [stack] [prefix-id\|name]` | `vega.items.give`<br>`vega.item.give` | Оба |
| `/buff` | `buff <buff> [seconds]` | `vega.players.buff` | Игрок |
| `/gbuff`, `/buffplayer` | `gbuff <player> <buff> [seconds]` | `vega.players.buff.others` | Оба |
| `/heal` | `heal [player] [amount]` | `vega.players.heal` | Оба |
| `/kill`, `/slay` | `kill <player>` | `vega.players.kill` | Оба |
| `/slap` | `slap <player> [damage:0..32767]` | `vega.players.slap` | Оба |
| `/respawn` | `respawn [player]` | `vega.players.respawn` | Оба |
| `/sync` | `sync [radius:1..16]`<br>`sync <player> [radius]` | `vega.world.sync` | Оба |
| `/godmode`, `/god` | `godmode [player] [on\|off]` | `vega.players.godmode` | Оба |
| `/annoy` | `annoy <player> <seconds:1..30>` | `vega.players.annoy` | Оба |
| `/firework` | `firework <player> [red\|green\|blue\|yellow\|star\|spiral\|rings\|flower]` | `vega.players.firework` | Оба |
| `/rocket` | `rocket <player>` | `vega.players.rocket` | Оба |
| `/butcher` | `butcher [npc-id\|name]` | `vega.world.butcher` | Оба |
| `/renamenpc` | `renamenpc <npc-id\|name> <new name>` | `vega.world.renamenpc` | Оба |
| `/npc` | `npc [status\|freeze\|godmode\|home\|summon]` | `npc.use` | Оба |
| `/spawnboss`, `/sb` | `spawnboss <boss-id\|name\|all> [count:1..5]` | `vega.world.spawnboss` | Игрок |
| `/spawnmob`, `/sm` | `spawnmob <npc-id\|name> [count:1..20]` | `vega.world.spawnmob` | Игрок |

Команда `/npc` доступна при наличии [настроек `townNpcs`](config-gameplay.md). Без аргументов она выводит подсказку.

- `/npc status` показывает режимы защиты и движения, присутствующих горожан, доступных для призыва и тех, кому ещё не хватает прогресса мира.
- `/npc home` возвращает горожан домой, а бездомных отправляет к точке появления мира.
- `/npc summon` вызывает отсутствующих горожан, для которых выполнены условия появления.
- `/npc freeze` переключает движение, `/npc godmode` переключает неуязвимость. Оба изменения сохраняются в `config/world-rules.json`. После ручной правки этих двух флагов используйте `/reload`.

## Мир, события и ограничения

| Команда и алиасы | Синтаксис | Права для вызова (любое из перечисленных) | Откуда |
|---|---|---|---|
| `/worldinfo` | `worldinfo` | `vega.world.info` | Оба |
| `/worldmode`, `/gamemode` | `worldmode [normal\|expert\|master]` | `vega.world.mode` | Оба |
| `/worldevent` | `worldevent <event> [args]` | `vega.world.events` | Оба |
| `/time` | `time [day\|noon\|night\|midnight\|HH:mm]` | `vega.world.time` | Оба |
| `/wind` | `wind <mph>` | `vega.world.wind` | Оба |
| `/grow` | `grow <tree-type> [tile-x tile-y (console)]`<br>`grow help` | `vega.world.grow` | Оба |
| `/evil` | `evil [crimson\|corruption]` | `vega.world.evil` | Оба |
| `/forcehalloween` | `forcehalloween [on\|off\|status]` | `vega.world.forcehalloween` | Оба |
| `/forcexmas` | `forcexmas [on\|off\|status]` | `vega.world.forcexmas` | Оба |
| `/hardmode` | `hardmode` | `vega.world.hardmode` | Оба |
| `/setspawn` | `setspawn [tile-x tile-y]` | `vega.world.setspawn` | Оба |
| `/setdungeon` | `setdungeon [tile-x tile-y]` | `vega.world.setdungeon` | Оба |
| `/settle` | `settle` | `vega.world.settle` | Оба |
| `/spawnrate` | `spawnrate [default\|0..60000]` | `vega.world.spawnrate`<br>`vega.npc.spawnrate` | Оба |
| `/maxspawns` | `maxspawns [default\|0..200]` | `vega.world.maxspawns`<br>`vega.npc.maxspawns` | Оба |
| `/clear` | `clear <item\|items\|i\|npc\|npcs\|n\|projectile\|projectiles\|proj\|p> [radius] [all]` | `vega.world.clear`; для `all` также `vega.world.clear.all` | Оба |
| `/clearangler` | `clearangler [player-name]` | `vega.world.clearangler` | Оба |
| `/itemban` | `itemban list [page]`<br>`add\|del <id\|name>`<br>`allow\|disallow <id\|name> <group>`<br>`help` | `vega.restrictions.manage`<br>`vega.admin.itemban` | Оба |
| `/projban` | `projban list [page]`<br>`add\|del <id\|name>`<br>`allow\|disallow <id\|name> <group>`<br>`help` | `vega.restrictions.manage`<br>`vega.admin.projectileban` | Оба |
| `/tileban` | `tileban list [page]`<br>`add\|del <id\|name>`<br>`allow\|disallow <id\|name> <group>`<br>`help` | `vega.restrictions.manage`<br>`vega.admin.tileban` | Оба |
| `/dump-reference-data` | `dump-reference-data [item\|npc\|buff\|projectile\|tile\|all]` | `vega.world.reference` | Оба |

У `/clear` радиус задаётся в тайлах, по умолчанию 50. Центр — текущая позиция игрока, для консоли — спавн мира. Граница включена. Ключ `all` включает защищённые категории сущностей в том же радиусе.

## Песочницы, SSC и объекты мира

| Команда и алиасы | Синтаксис | Права для вызова (любое из перечисленных) | Откуда |
|---|---|---|---|
| `/sandbox`, `/worlds` | `sandbox list`<br>`status <id>`<br>`create <id> <name> <source.wld> <temporary\|persistent\|external> <capacity> [ssc-mode] [port] [--antibuild] [--spawn-radius=N]`<br>`create-schematic <id> <name> [base.wld] <file.trschem> <x> <y> <temporary\|persistent> <capacity> [ssc-mode] [port] [--antibuild] [--spawn-radius=N]`<br>`stop <id>`<br>`reset <id> [source.wld] confirm`<br>`destroy <id> confirm`<br>`transfer <account> <origin> <target>` | `vega.sandboxes.manage` | Оба |
| `/worldtransfer`, `/sendworld` | `worldtransfer <player> <target-world>` | `vega.sandboxes.transfer` | Оба |
| `/savessc` | `savessc` | `vega.ssc.save`<br>`vega.admin.savessi` | Оба |
| `/overridessc`, `/ossc` | `overridessc <authenticated-player>` | `vega.ssc.override`<br>`vega.admin.savessi` | Оба |
| `/uploadssc` | `uploadssc [player]` | `vega.ssc.upload` | Оба |
| `/loadssc`, `/restoressc` | `loadssc [player]` | `vega.ssc.override`<br>`vega.admin.savessi` | Оба |
| `/chestpolicy`, `/infchest`, `/chestregen` | `chestpolicy list`<br>`capture <infinite\|regenerate> <x> <y> [delay-seconds]`<br>`restore <x> <y>`<br>`remove <x> <y>` | `vega.chests.manage` | Оба |
| `/scene`, `/regionvision` | `scene <list\|border <player> <x> <y> <width> <height> [tile]\|clear <player>>` | `vega.scenes.manage` | Оба |
| `/schematic` | `schematic inspect <file>`<br>`schematic export <file> <x> <y> <width> <height>`<br>`schematic place <file> <x> <y>` | `vega.scenes.manage` | Оба |
| `/fake` | `fake <list [page]\|info <name>\|create <name> <x> <y> <w> <h> [air\|stone]\|schematic <name> <file> <x> <y>\|move <name> <dx> <dy>\|layer <name> <layer>\|enable\|disable\|remove <name>>` | `vega.scenes.manage` | Оба |
| `/pfake` | `pfake <list [page]\|info <name>\|create <name> <player> <x> <y> <w> <h> [air\|stone]\|schematic <name> <player> <file> <x> <y>\|move <name> <dx> <dy>\|layer <name> <layer>\|air <name> on\|off\|enable\|disable\|remove <name>>` | `vega.scenes.manage` | Оба |

## Управление сервером и модулями

| Команда и алиасы | Синтаксис | Права для вызова (любое из перечисленных) | Откуда |
|---|---|---|---|
| `/serverinfo` | `serverinfo` | `vega.info` | Оба |
| `/version` | `version` | `vega.cfg.maintenance` | Оба |
| `/checkupdates` | `checkupdates` | `vega.cfg.maintenance` | Оба |
| `/tps`, `/tpsstats`, `/tpsalerts`, `/tpsreset`, `/tpsmetrics` | `tps`<br>`tpsstats`<br>`tpsalerts`<br>`tpsreset`<br>`tpsmetrics` | `tickrate.check`<br>`tickrate.admin` | Оба |
| `/config`, `/configuration` | `config show`<br>`config validate`<br>`config reload` | `vega.config.manage` | Оба |
| `/reload` | `reload` | `vega.cfg.reload`, `vega.config.manage` | Оба |
| `/rest` | `rest status`<br>`listusers`<br>`destroytokens` | `vega.operations.rest.manage` | Оба |
| `/plugin`, `/plugins` | `plugin [list]`<br>`plugin reload <name-or-dll>`<br>`plugin unload <name-or-dll>` | `server.plugins.manage` | Оба |
| `/softrestart`, `/restartmodules`, `/modules` | `softrestart confirm`<br>`softrestart <module> [module...]`<br>`modules restart ...` | `vega.server.soft-restart` | Оба |
| `/serverpassword` | `serverpassword <password>`<br>`serverpassword clear`<br>`serverpassword set <password>` | `vega.cfg.password` | Оба |
| `/displaylogs` | `displaylogs [count:1..20] [information\|warning\|error\|critical]` | `vega.operations.logs` | Оба |
| `/save` | `save` | `vega.world.save` | Оба |
| `/backup`, `/backupnow` | `backup`<br>`backup status` | `vega.server.backup` | Оба |
| `/off`, `/exit`, `/stop` | `off [reason]` | `vega.cfg.maintenance` | Оба |
| `/off-nosave`, `/exit-nosave`, `/stop-nosave` | `off-nosave [reason]` | `vega.cfg.maintenance.nosave` | Оба |
| `/wipe`, `/worldreset` | `wipe [size:value] [mode:value] [evil:value] [seed:value]`<br>`wipe confirm`<br>`wipe cancel` | `vega.world.reset` | Оба |
| `/worldclean`, `/cleanworld` | `worldclean [run\|status]` | `vega.cfg.maintenance` | Оба |

## Проверки отдельных действий

Дополнительные права ниже проверяются после допуска к основной команде. Например, чтобы выдать игроку только управление дождём, нужны и право вызова `worldevent`, и право на дождь. При отсутствии отдельной проверки подкоманда использует права основной команды.

| Команда или действие | Что проверяет обработчик |
|---|---|
| `/help <имя>`, `/aliases <имя>` | `/help` фильтрует команды по правам и типу вызывающего. `/aliases` показывает алиасы по точному имени, в том числе для закрытой команды. |
| `/user add`, `del`, `password`, `group` | Для игрока с `vega.superadmin.user` дополнительно требуется соответственно `vega.superadmin.user.add`, `vega.superadmin.user.delete`, `vega.superadmin.user.password` или `vega.superadmin.user.group`. Право `vega.accounts.manage` открывает все четыре действия. `/user help` фильтрует их по тем же правилам. |
| `/group` | При изменении самих групп нельзя передавать права, которых у вас нет. |
| `/account`, `/user`, `/tempg`, `/tempgroup` | Для управления аккаунтом нужны права на команду и подкоманду. Файл `data/ControlGroupOption.json` ограничивает список групп, которыми можно управлять. Без файла можно назначить любую существующую группу, включая `superadmin`. Права назначаемой группы с правами администратора не сравниваются. |
| `/accountinfo`, `/ai-id` | Для ID и группы нужно одно из `vega.accounts.inspect`, `vega.accounts.manage`, `vega.accountinfo.details`. Внутри этого блока для IP дополнительно нужно `vega.players.sensitive` или `vega.accountinfo.details.ip`, для UUID — `vega.players.sensitive` или `vega.accountinfo.details.uuid`. |
| `/userinfo` (`/ui`) | IP и доступные данные GeoIP открывает `vega.players.sensitive` или `vega.admin.userinfo.ip`. Короткий UUID открывает `vega.players.sensitive` или `vega.accountinfo.details.uuid`. Для поля платформы достаточно права вызова. |
| `/playing -i` | Идентификаторы игроков требуют `vega.admin.seeplayerids`. |
| `/platform <player>` | Для явно указанного игрока требуется `vega.players.platform.others`. |
| `/bt addrange`, `/bt delrange`, `/ban del <id>` для диапазона | Для изменения блокировок сетей дополнительно требуется `vega.admin.ban.iprange`. Для `/bt info` и `/bt listrange` достаточно `vega.admin.ban`. Чтобы видеть IP-адреса, сети и UUID в ответах, нужно `vega.moderation.sensitive`. |
| `/kick`, `/mute` | У цели может быть иммунитет к кику из игры `vega.admin.nokick`. Для мута проверяется уровень модератора относительно цели по `extendedbans.mute.<N>`, включая `extendedbans.mute.*`. |
| `/inventory <player> set …` | Изменение слота требует SSC, `vega.inventory.mutate` и актуальной ревизии инвентаря. Для просмотра подойдут имя, однозначное начало имени или номер слота игрока. |
| `/godmode <player>`, `/respawn <player>`, `/sync <player>` | Указание цели требует соответственно `vega.players.godmode.others`, `vega.players.respawn.others` или `vega.world.sync.others`. |
| `/slap`, `/butcher`, `/clear … all` | Урон `slap` выше 15 требует `vega.players.kill`. `butcher` без аргумента поражает враждебных NPC, включая боссов. Мирные NPC остаются. Гибель Стены плоти может перевести мир в Hardmode. `clear npc` удаляет всех NPC в радиусе, включая городских NPC и боссов; для варианта `clear … all` требуется `vega.world.clear.all`. |
| Призыв предметами | Для призыва босса нужно право `vega.npc.summonboss`. Начало вторжения, армии Древних, призыв питомцев и улучшения мира проверяются отдельно по правам `vega.npc.startinvasion`, `vega.npc.startdd2`, `vega.npc.spawnpets` и `vega.world.worldupgrades`. |
| `/itemban`, `/projban`, `/tileban` с `allow` или `disallow` | При изменении разрешения группы игрок должен иметь одновременно `vega.groups.manage` и делегируемое право `vega.restrictions.allow.item.<id>`, `vega.restrictions.allow.projectile.<id>` или `vega.restrictions.allow.tile.<id>`. |
| `/grow <тип>` | При вызове из игры нужны все три права — `vega.regions.bypass`, `vega.world.build.bypass`, `vega.world.spawn.bypass`. Для shadewood, ebonwood, pearlwood, hallowpalm, crimsonpalm и corruptpalm также нужно `vega.world.grow.evil`. Консоль задаёт координаты. |
| `/region create <имя>` | Создаёт регион по двум точкам, выбранным через `/region set 1` и `/region set 2`. Права и результат совпадают с `/region define <имя>`. |
| `/region tp <имя>` | Дополнительно требуется `vega.navigation.tp` или `vega.tp.self`. В игре `/region set 1` и `/region set 2` ожидают взаимодействия с тайлом. |
| `/tp <source> <destination>`, `/warp send` | Перемещение другого игрока требует `vega.navigation.others` или `vega.tp.others`. Для `/tp * <destination>` и `/tphere *` нужны также `vega.navigation.allothers` или `vega.tp.allothers`. Блокировку телепортации можно обойти с `vega.navigation.override` или `vega.tp.override`. `vega.tp.silent` изменяет уведомление об инициаторе. |
| `/warp add`, `del`, `hide` | Дополнительно требуется `vega.navigation.warp.manage` или `vega.admin.warp`. При создании точки берутся координаты живого игрока. |
| `/sethome` | Базовое право позволяет сохранить один дом. Лимит задаётся через `homes.set.<N>`, например `homes.set.5`. Право `homes.set.*` снимает числовое ограничение. Для персональных домов требуется вход в аккаунт. |
| `/uploadssc <player>` | При указании имени требуется `vega.ssc.upload.others`. При вызове SSC-команд из игры проверяется текущая привязка сессии к аккаунту. |
| `/worldtransfer` | Право команды проверяется у инициатора. Право входа, настроенное для целевой песочницы, проверяется у перемещаемого игрока. |
| `/tpsstats`, `/tpsalerts`, `/tpsreset`, `/tpsmetrics` | В игре для этих четырёх вариантов требуется `tickrate.admin`. Для обычной `/tps` достаточно `tickrate.check`. |
| `/su`, `/sudo` | Для повышения полномочий игрок должен войти в аккаунт и обладать `vega.su`. В `sudo` повышение действует на один вложенный вызов. |

## Права на мировые события

Формат вызова — `/worldevent <событие>`. К базовому праву из основной таблицы добавьте любое право из соответствующей строки. Например, для `/worldevent meteor` подойдёт пара `vega.world.events` и `vega.world.events.meteor`.

| Аргументы после `/worldevent` | Права на действие (любое из перечисленных) |
|---|---|
| `meteor` | `vega.world.events.meteor`, `vega.world.events.meteor`, `vega.world.time.dropmeteor` |
| `fullmoon` | `vega.world.events.fullmoon`, `vega.world.events.fullmoon`, `vega.world.time.fullmoon` |
| `bloodmoon` | `vega.world.events.bloodmoon`, `vega.world.events.bloodmoon`, `vega.world.time.bloodmoon` |
| `eclipse` | `vega.world.events.eclipse`, `vega.world.events.eclipse`, `vega.world.time.eclipse` |
| `sandstorm` | `vega.world.events.sandstorm`, `vega.world.events.sandstorm`, `vega.world.sandstorm` |
| `lanterns`, `lanternsnight` | `vega.world.events.lanternnight`, `vega.world.events.lanternsnight` |
| `meteorshower` | `vega.world.events.meteorshower`, `vega.world.events.meteorshower` |
| `rain` | `vega.world.events.rain`, `vega.world.events.rain`, `vega.world.rain` |
| `rain slime` | `vega.world.events.slimerain`, `vega.world.events.rain`, `vega.world.rain` |
| `rain coin` | `vega.world.events.coinrain`, `vega.world.events.rain`, `vega.world.rain` |
| `invade` | `vega.world.events.invasion`, `vega.world.events.invasion`, `vega.npc.invade` |
| `invade goblin` | `vega.world.events.goblinarmy`, `vega.world.events.invasion`, `vega.npc.invade` |
| `invade snowman` | `vega.world.events.snowlegion`, `vega.world.events.invasion`, `vega.npc.invade` |
| `invade pirate` | `vega.world.events.pirateinvasion`, `vega.world.events.invasion`, `vega.npc.invade` |
| `invade martian` | `vega.world.events.martianmadness`, `vega.world.events.invasion`, `vega.npc.invade` |
| `invade pumpkin [wave]` | `vega.world.events.pumpkinmoon`, `vega.world.events.invasion`, `vega.npc.invade` |
| `invade frost [wave]` | `vega.world.events.frostmoon`, `vega.world.events.invasion`, `vega.npc.invade` |

Вместо `invade` можно ввести `invasion`. Обработчик также принимает имена `goblins`, `snowmen`, `pirates`, `martians`, `pumpkinmoon` и `frostmoon`. Вызов `invade` без типа завершает текущее вторжение. Для замены уже идущего вторжения требуется также право на завершение.

## Команды из примеров SDK

Эти команды появляются при установке соответствующей сборки из репозитория. В шаблоне и в примере `Vega.PluginSamples` используется одно имя `hello`. Для совместной установки переименуйте команду или алиас в одном из плагинов.

| Источник | Команда и алиасы | Право |
|---|---|---|
| Vega.PluginSamples | `/welcome`, `/hello` | `vega.samples.welcome` |
| Vega.PluginSamples | `/sampleplayer` | `vega.samples.player` |
| Vega.PluginSamples | `/sampleworldcopy`, `/samplepreview`, `/samplechest`, `/samplesign`, `/samplemerchant` | `vega.samples.world` |
| Vega.PluginSamples | `/samplechestrefill` | `vega.samples.chest` |
| Vega.LocalizedGreeting | `/greet` | `localizedgreeting.use` |
| Шаблон vega-plugin | `/hello`, `/hi` | `vega.plugin-template.hello` |

Для сверки с конкретной установкой вызовите `plugin.Commands.Snapshot()` из обработчика активного плагина после запуска сервера. Каждая запись содержит `Name`, `Aliases`, `Permissions`, `AllowPlayer`, `AllowServer` и `Syntax`. Дополнительные условия зависят от аргументов и проверяются обработчиком команды. [Plugin SDK](plugin-sdk.md)

## SSC и вайп

`/overridessc <player>` сохраняет текущее состояние авторизованного персонажа в выбранное общее хранилище (по умолчанию SQLite). `/savessc` сохраняет всех готовых персонажей. `/uploadssc` как в TShock импортирует снимок инвентаря при первом входе; `/loadssc [player]` восстанавливает последнюю сохранённую серверную ревизию. Для восстановления необходим нативный SSC (`enabled: true` в основном мире или активный SSC-режим песочницы); запись сохранять вручную можно и при выключенном SSC. Команды не сообщают об успешном восстановлении, если клиент не принимает серверное состояние.

Сообщение «SSC в этом мире отключён.» появляется при попытке восстановить
или импортировать с немедленным восстановлением (`/loadssc`, `/uploadssc`),
когда нативный `Main.ServerSideCharacter` отключён. Это не подтверждение
отказа конкретного клиента: сервер знает режим мира, но клиент не отправляет
подтверждение восстановления. Режим SSC передаётся при входе в мир. Для
основного мира он определяется `primary-character-persistence.json`, для
песочницы — режимом именно этой песочницы. Включение SSC требует нового
подключения. В TShock `/savessc` работает только при SSC, `/overridessc`
предназначен для специального сценария неудачного входа по SSC, а
`/uploadssc` сохраняет начальный снимок и вызывает восстановление. Vega
сохраняет ранее согласованную возможность явно сохранить текущий персонаж и
при выключенном SSC, но не обещает успешное применение в client-character mode.

`/wipe` действует только в текущем физическом мире: основной мир или песочница уровня 2 с явно включённым модулем Wipe. Игрок должен оставаться в этой же сессии, мире и сохранять права до подтверждения, генерации и фиксации. Без `seed:` генерируется случайный сид; без `size:` сохраняется размер текущего мира. `evil:0` означает случайный вариант, `evil:1` — багрянец, `evil:2` — искажение. Новый мир генерируется отдельно, старый сохраняется как резервная копия при следующем запуске.

## Поиск аномалий прав

Команды инспектора встроены в Vega. При обновлении уберите старую `PermInspector.dll` из `ServerPlugins`, чтобы избежать повторной регистрации.

- `/checkperms` показывает пустые группы, лишние повторения унаследованных прав, конфликты, действие `*` вне superadmin, запреты `!*` вместе с разрешениями, отсутствующих родителей и ошибки иерархии. Просмотр не изменяет группы. Унаследованная маска может быть намеренной. Прежде чем удалять повтор, проверьте, останется ли право после смены родителя.
- `/perm vega.players.heal` перечисляет подходящие команды, их модули и результат проверки конкретного права по группам. Знак `!` обозначает запрет, `↑` — правило предка. Вывод учитывает прежнее имя `vega.heal`. Временные роли и отдельные проверки целей и подкоманд накладываются при исполнении.
- `/grouptree` показывает наследование, `/gu admin 2` — вторую страницу постоянных участников группы admin, включая офлайн-аккаунты. В списке участников до 20 имён на страницу. В остальных отчётах до 8 строк.
- `/displaylogs` без аргументов в игре включает или выключает вывод журнала в текущем подключении. При высокой нагрузке вывод ограничен пятью записями в секунду. `/displaylogs 10 warning` выводит последние предупреждения и ошибки.

## Перенос разрешений TShock

Сохранение мира требует `vega.world.save`. Остановка с сохранением использует `vega.cfg.maintenance`, без сохранения — отдельное `vega.cfg.maintenance.nosave`. Перечитать настройки можно с `vega.cfg.reload` без доступа к `/config`. Старое право администрирования конфигурации также подходит. Право просмотра IP в `/ui` остаётся отдельным.

Правила из таблицы действуют при проверке нового права, включая наследование и маски. Запрет при проверке любого из двух имён имеет приоритет. Сервер не переписывает строки групп. Плагины должны запрашивать новое имя.

| Импортированное имя | Право Vega |
| --- | --- |
| `vega.admin.viewlogs` | `vega.operations.logs` |
| `vega.annoy` | `vega.players.annoy` |
| `vega.annoy` | `vega.players.rocket` |
| `vega.annoy` | `vega.players.firework` |
| `vega.cfg.whitelist` | `vega.admin.whitelist` |
| `vega.npc.butcher` | `vega.world.butcher` |
| `vega.npc.rename` | `vega.world.renamenpc` |
| `vega.npc.spawnboss` | `vega.world.spawnboss` |
| `vega.npc.spawnmob` | `vega.world.spawnmob` |
| `vega.npc.clearanglerquests` | `vega.world.clearangler` |
| `vega.world.toggleexpert` | `vega.world.mode` |
| `vega.world.sethalloween` | `vega.world.forcehalloween` |
| `vega.world.setxmas` | `vega.world.forcexmas` |
| `vega.world.switchevil` | `vega.world.evil` |
| `vega.world.settleliquids` | `vega.world.settle` |
| `vega.world.time.set` | `vega.world.time` |
| `vega.buff.self` | `vega.players.buff` |
| `vega.clear` | `vega.world.clear` |
| `vega.buff.others` | `vega.players.buff.others` |
| `vega.godmode` | `vega.players.godmode` |
| `vega.heal` | `vega.players.heal` |
| `vega.kill` | `vega.players.kill` |
| `vega.rest.manage` | `vega.operations.rest.manage` |
| `vega.slap` | `vega.players.slap` |
| `vega.cfg.createdumps` | `vega.world.reference` |
| `vega.synclocalarea` | `vega.world.sync` |
| `vega.respawn` | `vega.players.respawn` |
| `vega.godmode.other` | `vega.players.godmode.others` |
| `vega.respawn.other` | `vega.players.respawn.others` |
