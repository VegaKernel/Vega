# Первый плагин Vega

Обычному плагину нужны один NuGet-пакет, один базовый класс и никакие знания о Terraria, TerrariaRuntime, packet buffers, worker lanes или collectible load contexts.

Для расширения чат-команды `/ui`, ограничения входа и обработки субкоманд `/user` см. [события учётных записей и карточки игрока](plugin-account-events.md).

Для переноса с TShock см. [проверку плагинов после RC23](plugin-portability-after-rc23.md). Новые методы ниже доступны в текущих исходниках. Опубликованный RC23 их ещё не содержит.

## Как проверить права автора команды

Укажите основное право при регистрации команды. Для подкоманды или дополнительного действия используйте `cmd.HasPermission(...)`. При вызове через Telegram Vega проверяет права группы привязанного аккаунта, даже если игрок не зашёл в игру. В этом примере для просмотра имён нужно дополнительное право.

```csharp
Commands.Register("roster", "roster.count", cmd =>
{
    if (cmd.Arguments.Count == 0) return cmd.Reply($"В игре {Players.Snapshots.Count}");
    if (cmd.Arguments is not ["names"]) return cmd.Usage();
    if (!cmd.HasPermission("roster.names")) return cmd.Error("Недостаточно прав.");
    return cmd.Reply(string.Join(", ", Players.Snapshots.Select(p => p.Name)));
}, syntax: "roster [names]");
```

Для серверных действий проверяйте `cmd.IsServer`. И у консоли, и у внешнего аккаунта `cmd.Player` равен `null`. Обращайтесь к `cmd.Player`, когда нужна игровая сессия, например для телепортации автора команды. Метод `player.HasPermission(...)` проверяет права конкретного авторизованного игрока.

## Как найти игрока для команды

Для поиска другого игрока в этом мире используйте `Players.FindByNameOrSlot`. Поиск учитывает начало имени без учёта регистра. Число может совпасть и со слотом, и с именем другого игрока.

```csharp
if (cmd.Arguments.Count != 1) return cmd.Usage();
var matches = Players.FindByNameOrSlot(cmd.Arguments[0]);
if (matches.Count == 0) return cmd.Error("Player not found.");
if (matches.Count > 1) return cmd.Error("Use tsn:<name> or tsi:<slot>.");
matches[0].SendMessage("Welcome!");
return cmd.Success("Welcome message sent.");
```

Проверьте число аргументов до поиска. Для строгого выбора укажите `tsn:Alice` или `tsi:7`. Сохранённый `PluginPlayer` привязан к сессии. Если игрок вышел и его слот занял другой человек, отложенная операция не перейдёт новому владельцу слота.

## Окна в консоли сервера

В методе запуска плагина зарегистрируйте окно и обновляйте его текст при изменении данных. Оператор открывает окно в меню `Details`. Фильтр ищет по строкам, кнопка запускает указанную команду от имени серверной консоли.

```csharp
var page = plugin.Windows.Register("round", "Раунд",
    new Vega.Contracts.Operations.OperatorPageCommand("Статус", "arena status"));
page.SetText("Раунд 1\nИгроков на арене: 4");
```

Кнопки необязательны. `SetText` доступен из любого потока. При выгрузке плагина Vega удаляет окно из меню и возвращает оператора на основной экран, если окно было открыто.

## Создание и сборка

Из checkout Vega установите поддерживаемый шаблон и создайте проект:

```powershell
$sdkVersion = "1.0.0-dev.$([DateTime]::UtcNow.Ticks)"
dotnet pack packaging/Vega.Package/Vega.Package.csproj -c Release -p:PackageVersion=$sdkVersion -o artifacts/plugin-feed
dotnet new install ./templates/vega-plugin
dotnet new vegaplugin --name MyPlugin --sdkVersion $sdkVersion
dotnet restore MyPlugin/MyPlugin.csproj "-p:RestoreAdditionalProjectSources=$PWD/artifacts/plugin-feed"
dotnet build MyPlugin/MyPlugin.csproj --configuration Release --no-restore
```

Созданный проект ссылается на единственный пакет `Vega`. Скопируйте только `MyPlugin.dll` в верхнеуровневый каталог сервера `ServerPlugins/`. Установите `enabled` в `true` в `config/modules.json` и перезапустите сервер для применения настройки. Загрузчик подключит плагины при старте и будет отслеживать изменения в каталоге.

### Совместимость SDK

Укажите версию API над конкретным классом плагина. Атрибут находится в пространстве имён `Vega.PluginSdk`.

```csharp
using Vega.PluginSdk;

[ApiVersion(1, 0)]
public sealed class MyPlugin : VegaPlugin
{
    // ...
}
```

Каждый динамический плагин должен объявлять API 1.0. Загрузчик отклоняет отсутствие атрибута и несовпадение любой части версии до вызова конструктора и остановки работающего плагина. Версия в descriptor относится к самому плагину. Для сборки выберите пакет своего выпуска сервера и передайте его версию шаблону через `--sdkVersion`.

## Основной путь

Унаследуйте один публичный тип от `VegaPlugin`, объявите descriptor и переопределите `Configure`:

```csharp
[ApiVersion(1, 0)]
public sealed class HelloPlugin : VegaPlugin
{
    public override VegaModuleDescriptor Descriptor { get; } =
        new("MyPlugin", "1.0.0", ["Vega.PluginSdk"]);

    protected override void Configure()
    {
        Commands.Register("hello", "myplugin.hello",
            command => command.Success($"Привет, {command.Principal.Name}!"), aliases: ["hi"]);
        Players.OnEnteredWorld(player => player.SendMessage("Привет от MyPlugin!"));
    }
}
```

Фиксированный context предоставляет понятные фасады:

- `Commands.Register` принимает обычный или асинхронный метод. Для дополнительных проверок прав используйте `cmd.HasPermission(...)`. Методы `cmd.Reply`, `cmd.Success`, `cmd.Error`, `cmd.Usage()` возвращают стандартные ответы.
- `Players` возвращает сессионные объекты с неизменяемым `Snapshot`, поддерживает поиск, сообщения, игровые действия и события; инвентарь доступен через методы самого игрока.
- `World` даёт безопасный доступ к текущему миру: environment, tiles, chests, NPC и plugin-owned scenes;
- `Tasks` возвращает работу на game thread, планирует повторяющиеся действия и связывает async I/O с game-thread apply;
- `Configuration` создаёт типизированные, валидируемые и перезагружаемые настройки под `config/plugins/<plugin-name>/`;
- `Storage` хранит произвольные данные плагина под `data/plugins/<plugin-name>/`;
- `Log` пишет структурные записи с собственным source плагина;
- `Sandboxes` показывает управляемые миры и на control-plane процессе даёт lifecycle-операции;
- `Identity` позволяет читать данные аккаунтов и групп и проверять права текущей сессии. Перед выводом имён проверьте права вызывающего. Метод `await Identity.ReadGroupMembersAsync(groupName, page)` возвращает имена постоянных участников, включая игроков вне сети, и их общее число. Страницы нумеруются с 1, по умолчанию в них 20 имён, максимум 100.
- `Statistics.ReadPlaytimeAsync(player)` читает игровое время точной текущей авторизованной сессии в мире; старый или чужой snapshot не перенаправляется к другому аккаунту;
- `Warps` возвращает неизменяемый список публичных точек телепортации текущего постоянного мира (скрытые варпы не выдаются);
- `Debug` является отдельным привилегированным диагностическим API для явно доверенных tooling-плагинов.

Восстановление аккаунта доступно только в основном мире плагинам из `accountRecoveryPlugins` в `config/modules.json`. Сначала проверьте `Identity.AccountRecoveryAvailable` и подтвердите владение аккаунтом по независимому каналу. Передавайте снимок аккаунта, для которого получено подтверждение. Если его ревизия изменилась, запросите подтверждение заново. `ResetPasswordAsync` сбрасывает сохранённые данные автовхода. Пароль нельзя записывать в журнал. `ToggleSelfBanAsync` управляет только блокировкой, которую сам плагин установил по просьбе владельца. Баны модераторов остаются в силе.

Host владеет командами, подписками, repeating tasks, scene leases и async-операциями, созданными через эти фасады. При unload он отменяет и дожидается background work, снимает регистрации и освобождает collectible context.

### Отложенная команда игрока

Если игрок передал вложенную команду, вызовите `cmd.PrepareDeferredCommand(индекс)` прямо в обработчике. Индекс отсчитывается от нуля в `cmd.Arguments`. Например, после `/timecmd 10s /playing` значение `1` указывает на `/playing`. Метод сохраняет границы аргументов, включая имена в кавычках.

При отказе метод вернёт `null`. При успехе храните полученный делегат `DeferredPlayerCommand` только до срока выполнения или отмены. Вызывайте его на игровом потоке из `Tasks.Every` и проверяйте результат асинхронно. При повторе дождитесь завершения предыдущего вызова. Прекращайте повторы при любом результате, кроме `CommandExecutionStatus.Success`. Ограничьте число таймеров на сессию и весь модуль, удаляйте их при выходе и окончании авторизации. Пример реализации есть в `EssentialsPlus/vega/TimedCommands.cs`.

Команда вызывается от имени авторизованного игрока, который передал её в чат. При каждом запуске ядро проверяет исходную сессию, авторизацию, группу, права, регистрацию обработчика и правила сервера. Отложить вход, смену пароля, повышение прав, изменение аккаунта, перезагрузку модуля и остановку сервера нельзя. Если обработчик заменили при горячей перезагрузке, старый таймер не вызовет новую версию.

## Мир, NPC, сундуки и инвентарь

`await player.TogglePvpAsync(token)` переключает PvP у конкретной сессии на игровом потоке. В обработчике команды проверьте право вызывающего игрока на изменение собственного или чужого PvP. Ядро дополнительно проверит режим мира, готовность персонажа, экипировку и запреты `AllowPlayerPvpChange`. Поле `player.IsHostile` отражает состояние на момент получения снимка.

Для смены хода времени используйте `await World.Environment.PatchAsync(new() { ToggleTimeFreeze = true }, token)`. Передавайте эту операцию отдельно от других изменений. Результат `Snapshot.IsTimeFrozen` показывает новое состояние общей заморозки Terraria. Ядро синхронизирует его с клиентами и откладывает коррекцию часов на время паузы.

В `OnRegionChanged` поле `Actor` указывает инициатора сохранённого изменения, если источник его передал. Для истории используйте ID мира, ID региона и ревизию. Строка `Actor` предназначена для журнала и не подтверждает права.

Для пополнения выбранной стопки получите обычный снимок через `await player.CaptureInventoryAsync()` и передайте его в `await player.RefillInventoryAsync(snapshot)`. С `all: true` сервер пропустит монеты и запрещённые предметы. Для одной стопки запрет вернёт отказ. Сервер проверяет сессию и ревизию, определяет предел стопки по текущему предмету и сохраняет его свойства. При смене выбранного слота запросите свежий снимок. Перед вызовом проверьте право на выдачу предметов в обработчике команды.

`plugin.World` является обычной игровой границей. Он никогда не выдаёт `Terraria.Main`, `Terraria.NPC`, `Terraria.Chest` или живые mutable tiles. Чтение возвращает immutable snapshots, а изменения выполняются host'ом на авторитетном game thread.

```csharp
WorldEnvironmentSnapshot? state = await plugin.World.Environment.CaptureAsync();
IReadOnlyList<NpcSnapshot> npcs = await plugin.World.Npcs.SnapshotAsync();
WorldTileAreaSnapshot? tiles = await plugin.World.Tiles.CaptureAsync(
    new SceneBounds(100, 200, 20, 10));
ChestSnapshot? chest = await plugin.World.Chests.CaptureAsync(120, 220);
```

Изменяемые ресурсы используют optimistic revision. Плагин меняет ровно тот snapshot, который видел. Если Terraria или другой плагин успел изменить объект раньше, Vega возвращает revision conflict вместо применения устаревшего состояния.

```csharp
if (chest is not null)
{
    ChestMutationResult result = await plugin.World.Chests.ReplaceAsync(
        chest,
        chest.Items,
        "Event rewards");
}

PlayerInventorySnapshot? inventory = await player.CaptureInventoryAsync();
if (inventory is not null)
{
    InventoryMutationResult result = await player.ReplaceInventorySlotAsync(
        inventory,
        new InventorySlotReplacement(0, ItemType: 1, Stack: 100));
}
```

`World.Environment.CaptureAsync()` возвращает размеры мира, точку появления, время, фазу луны, погоду, события и признак хардмода. В `OreTiers` находятся ID семи видов руды, выбранных для текущего мира. Например, `OreTiers.Value.Copper` может быть медью или оловом. Сначала проверьте, что снимок и `OreTiers` доступны. Отрицательный ID означает, что вид руды ещё не определён. При восстановлении шахты такую клетку можно оставить без изменений.

Через `WorldEnvironmentPatch` можно менять время, погоду и события. Переход к хардмоду запускается отдельной операцией.

Для приватных домов и заявок используйте `World.Regions.CreateExclusiveAsync(...)`. Проверка пересечения с другими регионами этого же мира и сохранение выполняются в одной транзакции. При изменении размеров передайте `new RegionUpdate(Width: width, Height: height) { RequireVacant = true }`. Границы прямоугольников могут соприкасаться. При наложении хотя бы одной клетки операция вернёт `region.overlap`. При конфликте ревизии получите свежий снимок и повторите проверку прав. Обычный `CreateAsync` по-прежнему допускает наложение административных регионов.

В событии `PlayerTileInteractionEvent` для `Details.Action == "PlaceTileEntity"` поле `ContentType` содержит тип объекта. Для `"TELeashedEntityAnchorPlaceItem"` это ID вставляемого предмета. Проверка в плагине может отклонить операцию. Само событие не подтверждает, что объект установлен.

`World.Npcs` поддерживает snapshot, guarded capture, spawn, teleport и despawn. `NpcHandle` содержит world, slot, type и revision, поэтому устаревший slot не сможет внезапно изменить другого NPC после переиспользования Terraria.

`World.Tiles` читает ограниченную `SceneTileArea` и атомарно заменяет ранее снятую область. `World.Chests` использует ту же модель snapshot + revision. `World.Scenes.Create` создаёт `ISceneLease`, которым владеет lifetime плагина, поэтому host автоматически снимает сцену при unload.

### Несколько предметов за одну операцию

Обычный снимок содержит 59 ячеек, включая монеты, боеприпасы и предмет под курсором. Для доступа к экипировке, красителям, четырём личным хранилищам, корзине и комплектам экипировки передайте `scope: InventoryScope.Character`. В полном снимке 350 ячеек. Обращайтесь к ним через `CharacterInventorySlots`. Индексы сетевых пакетов могут отличаться.

```csharp
var snapshot = await player.CaptureInventoryAsync(token, InventoryScope.Character);
if (snapshot is not { IsServerAuthoritative: true }) return;

// Пример перемещения стопки в пустую ячейку сейфа.
var item = snapshot.Items[0];
int target = CharacterInventorySlots.Safe;
if (item.ItemType == 0 || snapshot.Items[target].ItemType != 0) return;
var result = await player.ReplaceInventorySlotsAsync(snapshot,
    [new(0, 0, 0), new(target, item.ItemType, item.Stack, item.Prefix, item.Favorited)], token);
if (!result.IsSuccess) return;
```

Vega сверяет сессию, мир и ревизию, проверяет всю партию и применяет её за один вызов на игровом потоке. При отказе ни одна ячейка не меняется. Если запись прошла, а отправка клиенту дала ошибку, повторять выдачу нельзя. Для хранилищ и корзины обновления получает только владелец. В активном комплекте используйте `Armor` и `Dye`. Буфер этого комплекта должен оставаться пустым. Поле `CurrentLoadoutIndex` показывает, какой комплект активен.

Чтобы открыть личный просмотр на сервере с SSC, проверьте права и привязки обеих сессий. Вызовите `await viewer.PreviewInventoryAsync(snapshot.Items, loadout, editable, token)`, где `loadout` содержит `CurrentLoadoutIndex` полного снимка. По умолчанию доступен только просмотр. При открытом сундуке или предмете на курсоре метод вернёт `null`. Сохраните полученный `IInventoryPreview` до завершения просмотра. При отмене, выходе или отзыве прав вызовите `Dispose()`.

В режиме редактирования `ReadChanges()` возвращает все отличия от исходного снимка. При смене вкладки экипировки у наблюдателя Vega пересчитывает индексы автоматически. Для сохранения вызовите `ReadChanges(finish: true)`. Если вернулся `null`, просмотр уже закрыт. Если `CursorOccupied` равен `true`, дайте игроку закончить перенос вещи и повторите чтение. В остальных случаях чтение одновременно закрывает просмотр. Повторно проверьте права и сессии, затем передайте изменения одной операцией с исходной ревизией. Смена выбранной ячейки панели быстрого доступа влияет только на ревизию `Main`. Смена активного комплекта владельцем меняет ревизию `Character`.

При включённом серверном управлении персонажами (SSC) чтение обоих наборов ячеек возвращает `null`, а запись — `ssc.authenticated_session_not_ready`, пока персонаж не загрузится для текущего входа. Выход из аккаунта и повторный вход даже на том же подключении делают прежние ревизии недействительными. При `inventory.authentication_changed` сбросьте черновик. Новый снимок в этом случае не возвращается. При обычном конфликте `inventory.revision_conflict` ответ может содержать обновлённый снимок того же игрока. Перед отправкой изменений повторно проверьте права редактора.

Для персонажа вне игры в основном мире сначала проверьте права вызывающего администратора и `Identity.OfflineInventoryAvailable`. В `config/modules.json` доступ выдаётся по имени плагина через `offlineInventoryPlugins`. Требуется включённый SSC. Пример очистки корзины для ранее найденного аккаунта выглядит так.

```csharp
var read = await Identity.CaptureOfflineInventoryAsync(account.Id, token, InventoryScope.Character);
if (read.Snapshot is not { } saved) return;
var edit = await Identity.ReplaceOfflineInventorySlotsAsync(saved,
    [new(CharacterInventorySlots.Trash, 0, 0)], token);
```

Проверяйте `edit.Status`. При `AccountBusy` игрок может быть в игре или в процессе переноса. При `RevisionConflict` получите свежий снимок и заново проверьте условия операции. В офлайн-снимке название предмета пустое, используйте `ItemType`. Характеристики персонажа, внешность и неуказанные ячейки остаются прежними. [Согласование доступа между процессами](../plugin-identity-sdk.md#editing-stored-items) работает в пределах одной установки.

### Проверка области перед редактированием

После готовности мира `World.Materials` содержит типы блоков и стен, их названия, свойства и предметы, которыми их ставят. Для копирования используйте `World.Tiles.CopyAsync`, для вставки от игрока — `PasteSectionAsync`. При сложной правке снимите секцию через `CaptureSectionAsync` и передайте её в `ReplaceSectionAsync` вместе с изменённым изображением. Объекты должны целиком попадать внутрь выделения. Лимит одной операции составляет 65 536 клеток. В одной правке можно дополнительно разместить до 1 024 платформ, лиан или рельсов через параметр `placements`. Координаты отсчитываются от левого верхнего угла секции. Для пересчёта кадров оставьте вокруг каждой точки границу в одну клетку. Результат операции подходит для `ReverseSectionAsync`.

Для консоли предусмотрена отдельная операция `ReplaceSectionAsServerAsync`. При отключении игрока прерывайте его команду. `RepairObjectsAsync` восстанавливает отсутствующие регистрации или убирает пустые записи без соответствующих блоков в пределах 16 384 клеток. Операция ремонта не создаёт запись undo. [Подробнее о секциях и старых буферах WorldEdit](../plugin-world-edit-sdk.md).

Внутри прямоугольника может находиться защищённый участок, даже когда все углы доступны. Передайте всю область в `World.Regions.CanBuildAsync`. Для одной клетки есть перегрузка с координатами.

```csharp
var area = new SceneBounds(x, y, image.Tiles.Width, image.Tiles.Height);
if (!await World.Regions.CanBuildAsync(player, area, token)) return;
var result = await World.Tiles.PasteSectionAsync(player, x, y, image, token);
```

Эта предварительная проверка учитывает текущую сессию, мир, полномочия, защиту спавна и регионы. Она не вызывает обработчики изменения тайлов и не резервирует область. При записи от имени игрока сервер проверяет права и ревизию заново, а плагины могут отменить действие. Проверяйте результат записи. Для поиска одного региона используйте `World.Regions.FindByName("arena")`, `FindById(id)` или `FindTop(x, y)`. Все перекрывающиеся регионы возвращает `FindContaining(x, y)`.

### Крафт и быстрое складывание рядом с сундуком

Vega проверяет право `use` в верхнем регионе по координатам левого верхнего угла сундука. Для крафта, Quick Stack и Smart Stack действует то же правило, что и для открытия. Отдельный плагин для защиты региона не нужен. Личные хранилища игрока работают по правилам Terraria.

Если у плагина есть собственные замки, добавьте проверку в `Configure()`. В примере отключены операции из соседних сундуков для одного контейнера в точке (120, 80).

```csharp
World.Tiles.Events.AllowTileInteraction(request =>
{
    if (request.Kind != TileInteractionKind.Container ||
        request.Details.Action is not ("CraftFromChest" or "QuickStack" or "SmartStack"))
        return true;
    return request.Start != new WorldTilePosition(120, 80);
});
```

Пространство имён для типов в примере — `Vega.Contracts.Worlds`. Обработчик вызывается на игровом потоке для каждого прошедшего встроенные проверки сундука. Ответ `false` исключает этот сундук. Остальные остаются доступны. Проверяйте права по данным в памяти. Событие возникает до выбора предметов и не подтверждает их перемещение.

### Регенерация обычных сундуков

Снимок `ChestSnapshot` содержит `TileType` и `Style` вместе с именем, предметами и ревизией. При изменении типа или стиля старая ревизия теряет силу. Если рамку верхнего левого тайла распознать нельзя, оба поля равны `null`. У комода можно прочитать оформление, но `PlaceAsync` размещает только поддерживаемые сундуки шириной в два тайла.

`FindAtAsync(x, y)` находит сундук по любому из четырёх его тайлов и возвращает координаты левого верхнего угла. `SearchAsync(new ChestSearchQuery(...))` ищет по имени, области и типу предмета; до 256 результатов на страницу, `NextOffset` — для следующей страницы. Результаты поиска не являются неизменяемым снимком всего мира.

```csharp
using Vega.Contracts.Worlds;

// x, y — сохранённые координаты левого верхнего угла; 8 — факел.
ChestItemSnapshot[] loot = [new(0, 8, 25, 0)];
var chests = plugin.World.Chests;
var existing = await chests.CaptureAsync(x, y);
var result = existing is null
    ? await chests.PlaceAsync(new(x, y, Name: "Rewards", Items: loot))
    : await chests.ReplaceAsync(existing, loot, "Rewards");
// Проверяйте result.IsSuccess и ErrorCode.
```

`PlaceAsync` восстанавливает настоящий сундук: тайлы, регистрацию, имя и содержимое на игровом потоке. Нужны свободная область 2×2 и подходящая опора; чужие объекты не уничтожаются. `ReplaceAsync` проверяет ревизию, заменяет содержимое целиком, незаданные слоты очищаются. При конфликте требуется заново прочитать сундук. API работает в текущем мире, виртуальные сундуки обслуживает FakeProvider. Не запускайте полный поиск сундуков на каждом тике.

`World.Npcs.FindTypesAsync(query)` ищет типы NPC, `GetBossDamageHistoryAsync()` читает историю урона боссу. Цель при спавне NPC передаётся как `PlayerSnapshot`, а не номер переиспользуемого слота.

### Сообщения и статус клиента

```csharp
await player.SendMessageAsync(plugin.Localization.GetString($"Hello, {player.Name}!"));
await player.SetStatusTextAsync("Rewards ready");
await player.SetStatusTextAsync(""); // Очистить
```

Для перехода на другой сервер через Dimensions вызовите `await player.RedirectToDimensionAsync("fun", cancellationToken)`.
В имени сервера допускаются от 1 до 64 латинских букв, цифр, дефисов и подчёркиваний. Перед отправкой Vega проверит
сессию, сокет, завершение входа и доверие к прокси. Успех означает отправку запроса. Решение о входе принимает
прокси. Для перехода в песочницу Vega с переносом персонажа SSC используйте API песочниц.

После встроенных проверок нажатие переключателя поступает в `World.Tiles.Events.AllowTileInteraction`.
У него `Kind == TileInteractionKind.Wiring`, `Access == TileInteractionAccess.Use`,
`Details.Action == "HitSwitch"`. Координаты находятся в `Start`. Для общедоступных переключателей
в защищённом регионе включите флаг `use`. Возврат `false` блокирует запуск проводки.

`await player.SetGhostModeAsync()` переключает режим призрака у живого игрока с выключенным PvP.
Для явного включения передайте `true`, для отключения — `false`. Сначала проверьте `Result.IsSuccess`.
Значение `Mode` показывает результат. При SSC это `PlayerGhostMode.Native` с управлением призраком.
Без SSC это `Appearance`, при отключении — `Off`. Для первого режима TerrariaRuntime должен передавать
флаг SSC в `WorldInfo` (исправление d733617). Доверяйте управление этим режимом только проверенным игрокам.
При выгрузке плагина Vega снимает его эффект. Одновременно управлять эффектом может только один плагин.

`await player.SetGhostAppearanceAsync()` переключает облик призрака для других игроков.
Значение `true` включает эффект, `false` отключает. Метод возвращает пару `Result` и `Enabled`.
Эффект не меняет движение, получение урона, инвентарь и настройку SSC. Он снимается при выгрузке плагина,
смерти, включении PvP, выходе из игры или смене мира.

Оба метода принимают обычную строку или локализуемый дескриптор. Для чата можно задать `ChatColor`, для статуса — `shadows`. Локализуемые дескрипторы автоматически получают цвет по `MessageSeverity` (информация — светло-жёлтый, успех — зелёный, предупреждение — янтарный, ошибка — красный). У обычной строки цвет остаётся белым, если не указать `ChatColor` или уровень сообщения: `player.SendMessage("...", MessageSeverity.Warning)`. В обработчиках команд `PluginReply.Warning(...)` возвращает предупреждение, не отмечая команду как неудачную. Явно заданный цвет имеет приоритет. Цвета обычного чата игроков сохраняются. Статус является общим полем интерфейса клиента, последнее обновление побеждает; плагин отвечает за очистку. Сообщения адресуются конкретной сессии; статус не меняет прогресс загрузки мира.

### Текст над игроком

В `Chat.OnPublicChatAccepted` доступны текст после модерации, общая окраска `Color` и сессии получателей `Recipients`. Для каждого получателя `viewer` и автора `speaker` из текущей активации вызовите

```csharp
viewer.ShowCombatText(ChatText.StripTags(message.Content), speaker,
    message.Color ?? new ChatColor(255, 255, 255));
```

Текст ограничен одной непустой строкой до 256 кодовых единиц UTF-16 без управляющих символов. В момент отправки сервер проверит обе сессии, мир и видимость автора для получателя. Когда нужен результат, используйте `await viewer.ShowCombatTextAsync(...)`. [Рабочий пример](../../samples/Vega.PluginSamples/UsabilityPlugin.cs) дополнительно проверяет дистанцию и платформу. Для включения установите `ChatAboveHeads` в `true` в настройках примера и перезагрузите модуль.

### Персональный стиль чата (PlayerChatStyle)

### Приоритеты оформления чата

Плагин кланов может задать только префикс. Пример использует потокобезопасный кеш с готовым текстом, включая пробел после тега.

```csharp
Chat.OnChatPresentation(chat =>
    Identity.TryGetAuthenticatedAccount(chat.Sender, out var account) && account != null &&
    clanPrefixes.TryGetValue(account.Id, out var prefix)
        ? new(15, Prefix: prefix)
        : default);
```

Vega выбирает префикс, суффикс и цвет независимо. Поле со значением `null` наследуется. Пустая строка скрывает префикс или суффикс. Цвет задаётся шестью шестнадцатеричными цифрами без `#`. Чем выше приоритет, тем важнее поле. При равенстве выигрывает первое имя плагина по порядковому сравнению строк. Базовое оформление группы имеет приоритет 0, оформление действующей временной роли получает 20. Для голосования рекомендуем 10, для клана 15, для личного оформления 30. Например, личный префикс вытеснит тег клана, но цвет голосования останется.

Каждый обработчик видит одно и то же начальное оформление. Он вызывается после модерации и до применения `chatFormat`. Используйте данные в памяти. Возврат `default` оставляет все поля другим источникам. При выгрузке Vega снимает подписку. Оформление не меняет права.

### Бонусы на время сессии

В `modules.json` разрешите плагину исходные группы и шаблоны. Например, `"sessionBenefitGroups": {"Voter": ["default", "fan", "voter1", "voter2", "voter3"]}`. Для выдачи бонусов доступ к `identityGroupAssignments` не нужен.

```csharp
Authentication.OnAuthenticationEstablished(binding =>
{
    if (Identity.SessionBenefitsAvailable && rewards.TryGetValue(binding.AccountId, out var bonus))
        Identity.TrySetSessionBenefits(binding, bonus.Template, bonus.ExpiresAt, chatPriority: 10);
});
```

Повторный вызов заменяет шаблон и срок только своего плагина, `Identity.TrySetSessionBenefits(binding, null)` снимает бонус. Без `chatPriority` внешний вид не меняется. Обновляйте срок для подключённых игроков после получения свежих данных. Бонус не создаёт записей о назначении роли, не меняет группу аккаунта и признаки `vega.group.*`. Он дополняет недостающие права с учётом наследования шаблона. Запреты основной группы сохраняются. При действующей временной роли бонус приостанавливается. Проверка привязана к конкретному входу игрока и текущему миру. После выхода, истечения срока или выгрузки бонус перестаёт действовать.

Для фильтрации текста используйте `ChatText.StripTags(text, preserveItemIcons: true)` из `Vega.PluginSdk`. Вложенные цветовые теги раскрываются с сохранением текста, обычные скобки (`[VIP]`) остаются. Иконки предметов и глифы по умолчанию удаляются; их можно сохранить отдельными флагами. Неизвестная, экранированная и незакрытая разметка не удаляется. Это текстовая утилита, а не рендерер Terraria и не единственная проверка допустимого пользовательского ввода.

`Chat.BeforeChatMessage` получает только текст обычного сообщения или уже разобранного `/whisper`, `/reply`, `/party`, `/me` с `ChatMessageKind`; он не получает произвольные аргументы команд или пароли. Возвращайте `ChatTextPolicyDecision.Allow`, `Replace(text)` либо `Reject(reason)`. Обработчик `BeforePublicChat` по-прежнему не видит личную переписку. Все изменения проходят штатную модерацию. `Authentication.BeforeCharacterName` — короткая потокобезопасная политика предлагаемого имени на потоке проверки входа до отправки мира: она может отклонить имя с пояснением, не меняя его и не обходя проверку банов/белого списка. Для анализа частоты пакетов `InboundPacketRate.ConnectionGeneration` различает подключения в одном слоте, а `Timestamp` использует частоту `Packets.TimestampFrequency`; содержимое пакетов в этих данных не раскрывается.

`World.Current` соответствует процессу: primary server получает `WorldId.Primary`, sandbox backend получает собственный `WorldId`. Управление жизненным циклом других миров выполняется через `plugin.Sandboxes`, а не через facade живого мира.

## Конфигурация

Любой обычный плагин может создать конфигурацию без DEBUG-прав. Vega использует единый каталог:

```text
config/plugins/<PluginName>/
```

```csharp
public sealed record Settings(
    bool Enabled = true,
    int IntervalSeconds = 30);

private IPluginConfig<Settings>? settings;

protected override void Configure()
{
        var plugin = Context;
    settings = plugin.Configuration.Use(
        "settings.json",
        static () => new Settings(),
        static value => value.IntervalSeconds > 0
            ? null
            : "IntervalSeconds must be positive.");
}
```

Если файла нет, Vega валидирует и записывает default. `Reload()` перечитывает файл, `Save(value)` валидирует и атомарно заменяет его, `Save()` сохраняет текущее значение. Путь не может выйти за каталог конфигурации плагина.

При переносе конфига из TShock `ConfigFile<T>` возьмите содержимое поля `Settings` и поместите его в корень JSON. В модели C# используйте публичные свойства или атрибут `[JsonInclude]` для полей.

`Storage` предназначен для произвольных данных плагина, а `Configuration` для operator-editable settings с defaults, validation и reload semantics.

Привилегированный DEBUG tooling может перечислять зарегистрированные конфиги, читать, merge-patch, replace и reload их. Запись требует `StateMutation` и всё равно проходит через типизированную десериализацию и валидатор владельца.

## Sandboxes

Для временной арены Level 1 создайте комнату в текущем мире. Храните её до конца матча.

```csharp
var room = Sandboxes.CreateScene("arena-3", new SceneBounds(900, 400, 80, 50), capacity: 8);
var result = await room.EnterAsync(player, new PlayerPosition(910 * 16, 410 * 16), ct);
if (result.IsSuccess)
    player.SendMessage("Вы вошли на арену.");
```

Границы комнаты задаются в тайлах, точка входа — в пикселях по верхнему левому углу игрока. `EnterAsync` резервирует место до перемещения. Игровой поток проверяет сессию и размеры игрока. При отказе прежнее членство сохраняется. Для второго одновременного перехода возможен ответ `sandbox.scene.busy`, для заполненной арены — `sandbox.scene.full`. Меняйте состояние матча только после успеха.

Пока игрок на арене, Vega проверяет границы при движении и телепортации. Для перехода между аренами вызывайте `EnterAsync` у новой комнаты. Для возврата в общий мир сначала вызовите `room.Leave(player.Observer)`, затем переместите игрока. Если он уже на месте, `room.TryEnter(player.Observer)` меняет членство без телепортации. При закрытии арены вызовите `room.Dispose()`. Выгрузка плагина освобождает оставшиеся комнаты.

`World.Schematics.CaptureStaticAsync(bounds)` сохраняет схему без NPC и лежащих на земле предметов. Обычный `CaptureAsync` сохраняет их. [Границы изоляции Level 1](sandboxes.md#песочницы-в-одном-процессе).

Для управления процессами Level 2 используйте каталог песочниц.

Переводите игрока в готовый мир через `var move = await Sandboxes.TransferAsync(player, targetWorldId, ct);`. Обновляйте состав матча после `move.Applied`. Через Dimensions результат приходит после входа и восстановления персонажа. Если `move.IsPending`, подтверждение потеряно или не успело прийти. Проверьте присутствие игрока в целевом мире до повторной попытки или выдачи награды. Код отказа доступен через `move.ErrorCode`.

При создании можно явно выбрать встроенные модули и установленные плагины. В примере дочерний процесс загрузит встроенный PvP и внешний плагин из `ServerPlugins/ArenaRules.dll`.

```csharp
var request = new SandboxCreateRequest("cup", "Cup", templatePath,
    SandboxPersistenceMode.Temporary, 16, new(SandboxAccessMode.Public),
    null, SandboxSscMode.Isolated, new HashSet<string> { "Pvp" })
{
    ServerPlugins = new HashSet<string> { "ArenaRules" }
};
var created = await Sandboxes.CreateAsync(request, ct);
if (created.IsSuccess)
    await Sandboxes.StartAsync(new WorldId("cup"), ct);
```

Без `ServerPlugins` действует общая настройка загрузки плагинов. Пустое множество отключает внешние плагины в этом мире. При явном выборе включите в список и обязательные плагины защиты. [Правила запуска и перезагрузки](sandboxes.md#модули-процесса-level-2).

```csharp
IReadOnlyList<SandboxStatus> worlds = plugin.Sandboxes.Snapshot();

if (plugin.Sandboxes.CanControl)
{
    await plugin.Sandboxes.RestartAsync(new WorldId("event-world"));
}
```

Доступны `Snapshot`, `CreateAsync`, `StartAsync`, `StopAsync`, `RestartAsync`, `ResetAsync` и `DestroyAsync`. `CanControl` явно показывает, владеет ли текущий процесс sandbox control plane.

## Асинхронный I/O

Используйте `Tasks.RunIoAsync` только для настоящего database/HTTP/file I/O. Операция выполняется без доступа к Terraria, а callback `apply` отправляется на авторитетный game thread. Синхронная часть I/O до первого `await` также выполняется в рабочем потоке. Cancellation, логирование исключений и ожидание при unload выполняет host.

Хост допускает 8 одновременных I/O-операций на активацию и 64 на сервер. При переменной нагрузке вызывайте `Tasks.TryRunIo(name, operation, apply)`. Если метод вернул `false`, плагин может отложить запрос или сообщить о занятости. `RunIo` при отказе выбрасывает исключение. Место остаётся занятым до обработки результата игровым потоком. У активации может быть до 32 вызовов в очереди и до 16 периодических таймеров. Для сервера пределы составляют 256 и 128 соответственно.

Для чистых вычислений над неизменяемыми снимками используйте `Tasks.TryRunCpu(name, compute, apply)`. При переполнении он возвращает `false`: максимум 4 принятых задания на плагин, 32 на процесс мира и до 4 вычислительных потоков (по возможности один CPU оставлен игровому потоку). Результат отправляется через ограниченную очередь игрового потока, при выгрузке ожидающие задания отменяются, поздние результаты отбрасываются. Не передавайте изменяемые объекты Terraria в фоновые вычисления; учитывайте токен отмены.

## DEBUG и advanced boundary

`Debug` обычному gameplay-плагину не нужен. Его capabilities равны `None`, пока конкретный плагин явно не разрешён в `config/debug-api.json`. DEBUG предназначен для tooling вроде `VegaToolsMCP`: runtime inspection, packet tracing и отдельно разрешаемые опасные операции описаны в `docs/debug-api.md`.

Низкоуровневые `IPacketProcessor<T>` и packet-security contracts отделены от `IVegaPluginContext`. Они требуют явного понимания pure/concurrent/buffer-lifetime правил и остаются advanced API.

Generic cancellable gameplay hooks не имитируются декоративным API. Они добавляются только там, где Vega реально владеет авторитетным event pipeline, deterministic registration и unload semantics. Join/leave уже соответствуют этому правилу; packet-level обработка остаётся advanced boundary.

Типичные TShock-паттерны переводятся по поведению: `Initialize` → `Configure`, ручные add/remove команд → `Commands.Register`, player hooks → `Players.OnJoined`, `TSPlayer` → immutable snapshot + узкая операция, inventory → `player.CaptureInventoryAsync()/ReplaceInventorySlotAsync()`, world/NPC/chests → `World`, timer/dispose → `Tasks.Every`, config → `Configuration.Use<T>`, произвольные данные → `Storage`, lifecycle управляемых миров → `Sandboxes`.

`Players.OnEnteredWorld` сообщает о нативном входе в мир на игровом потоке, с точной сессией.
`Players.OnClosing` вызывается на игровом потоке перед завершением сессии Vega.
Сетевой поток к этому моменту может уже освободить слот или передать его другому игроку.
Привязывайте очистку данных плагина к `SessionId`. Финальный снимок SSC сохраняет ядро.
Событие `OnLeft` сообщает об удалении сессии.
`Players.TryGetConnectionSummary(observedPlayer, out summary)` возвращает неизменяемые,
несекретные сведения о той же сессии и мире: сообщённую клиентом платформу, время подключения
и фазу входа (если она доступна). IP, UUID, аккаунт платформы и учётные данные не возвращаются.
`summary.ConnectionAge(now)` показывает длительность подключения по часам, а не игровое время.
`Players.SnapshotPlatformCounts(worldId)` даёт число текущих сессий по сообщённой платформе,
включая `Unknown`. Эти данные не доказывают тип устройства или ОС.

Для модерации по IP используйте `player.GetIpAddress()`. Метод читает текущий
адрес именно этой сессии без порта, независимо от GeoIP-баз; IPv4-mapped IPv6
приводится к IPv4. Проброшенный адрес используется только от доверенного
прокси. При отсутствии адреса, смене сессии/мира или выгрузке плагина
возвращается `null`. Это чувствительные данные для доверенных серверных
плагинов: не выводите их в чат или журналы без соответствующих полномочий.
IP не является уникальным идентификатором игрока.

```csharp
string? ip = player.GetIpAddress();
```

GeoIP использует те же локальные базы страны и ASN, что и `/ui`:

```csharp
var metadata = player.GetGeoIp();           // текущий IP именно этой сессии
var country = metadata?.CountryCode;
var data = GeoIp.Lookup("81.2.69.160");     // поиск по заданному IPv4/IPv6
```

`GeoIp.IsAvailable` показывает доступность хотя бы одной базы для текущего
поколения плагина. `IpMetadata` содержит `Country`, `CountryCode`, `Continent`,
`Asn`, `Organization`; отдельные поля могут отсутствовать. Поиск возвращает
`null`, если IP некорректен, данных нет или плагин выгружен. Для игрока также
проверяются мир и точная сессия; учитывается подтверждённый исходный IP при
использовании Dimensions. Это локальный синхронный поиск без DNS/HTTP и без
повторного открытия баз. Сам IP в результате не возвращается. Не следует
вызывать поиск на каждом пакете или тике. При выводе данных в чат плагин
должен проверять права своей команды, как это делает `/ui`.
Для ресурсов плагина доступны `Resources.Own(IDisposable)`, `Resources.OwnAsync(IAsyncDisposable)` и
`Resources.OnCleanup(Action)`. Ресурс регистрируется один раз, освобождается в обратном порядке после
остановки callback и фоновой работы. Ошибка освобождения не пропускает остальные ресурсы, но отражается
как неполная выгрузка; асинхронное освобождение входит в таймаут выгрузки.

Исходная и бинарная совместимость с TShock не обещается.

## FakeProvider для плагинов

Обычный плагин получает инструмент напрямую через `context.World.FakeProvider`, не через команды, reflection или ссылку на `Vega.Modules.Scenes`/TShock. Инструмент работает в текущем мире процесса; имена провайдеров разных плагинов не конфликтуют. Владение определяется lease и выполняется host автоматически на unload/hot reload.

Пример персонального превью копирования региона, без изменения `.wld`:

```csharp
using Vega.Contracts.Scenes;
using Vega.PluginSdk;

// context — IVegaPluginContext, player — актуальный PlayerSnapshot.
var captured = await context.World.Tiles.CaptureAsync(new SceneBounds(100, 200, 16, 16));
if (captured is not null && player.SessionId is not null)
{
    IPluginTileProvider preview = context.World.FakeProvider.CreatePersonal(
        "clipboard", new SceneBounds(150, 200, 16, 16), captured.Tiles,
        [SceneSessionObserver.From(player)], layer: 100);
    preview.Move(5, 0);
    preview.SetTop(); // среди провайдеров с тем же layer
    // Храните preview в состоянии плагина, вызовите Dispose() когда превью не нужно.
    // Host сам освободит его при выгрузке/перезагрузке плагина.
}
```

Глобальные панели создаются `CreateGlobal(name, bounds, tiles, layer)`. `SceneTileArea.Fill(width,height,tile)` создаёт неизменяемую заливку без лишней копии исходного массива. `Replace(bounds, tiles)` меняет размер/содержимое с сохранением ID; также доступны `SetEnabled`, `SetLayer`, `SetTop`, `SetObservers`, `Draw`, `Dispose`. Для одного и того же имени можно создавать разные независимые leases; храните соответствующий handle. Персональный scope принимает точные `SceneSessionObserver` (`From(PlayerSnapshot)` или `From(PlayerSessionOpened)`), пустой набор никому не виден; предыдущая сессия не восстанавливается при перемещении слоя и повторном использовании слота.

`CreateVisibilityLayer(name, observers)` создаёт принадлежащий плагину слой видимости. `AssignPlayer`/`RemovePlayer` требуют точную сессию; `AssignNpc`/`AssignProjectile`, `RemoveNpc`/`RemoveProjectile` работают с нативными слотами — плагин должен снять назначение при despawn, до повторного использования ID. Это фильтрация поддерживаемых пакетов и интеракций, не независимая физика и не автоматический spawn/despawn/resync клиента. `CreatePersonal(..., fillOutsideWithAir: true)` и `SetFillOutsideWithAir(true)` включают персональный воздушный фон: глобальные слои скрываются только для выбранных сессий, загруженные секции перерисовываются постепенно. Это визуальный эффект, не конфиденциальность канонических секций и не независимая физика. `SupportsVirtualChests` и `IPluginTileProvider.CreateVirtualChest(localX, localY, name, items)` предоставляют логические сундуки, привязанные к слою: неизменяемое содержимое, `TryReplace` с ревизией, `TryTakeOpenRequest` с точной сессией и автоматическое освобождение. Логические таблички используют `SupportsVirtualSigns`, `IPluginTileProvider.CreateVirtualSign(localX, localY, text)`, `TrySetText` с ревизией и `TryTakeReadRequest`. `SupportsVirtualSignEdits` и `CreateVirtualSign(..., allowEdits: true)` включают ограниченный по времени запрос редактирования после чтения той же таблички; плагин явно подтверждает его через `TryTakeEditRequest` / `TryAcceptEdit` с проверкой текущей сессии, видимости, дистанции и ревизии. Сундуки и таблички имеют общую изоляцию слоя, мира и сессии. Для ответа на интеракцию используйте `playerSnapshot.SendMessage(text)` или `SendMessageAsync(playerSnapshot, text)`: хост проверяет точную сессию и не подменяет её числовым слотом. `SupportsVirtualChestTransfers` и `Transfer(SceneVirtualChestTransferRequest)` позволяют явно переносить стаки между логическим сундуком и нативным инвентарём на игровом потоке при авторитетном SSC. Перенос проверяет актуальность сессии, видимость, дистанцию, ревизии и допустимые стаки/prefix; `SupportsManagedVirtualChestGui` / `TryPresentManagedGui` открывают нативное окно сундука в явном режиме управляемого сервером инвентаря до переподключения. Сбалансированный перенос между одним слотом сундука и одним слотом инвентаря или курсором оформляется через `TryTakeManagedGuiTransfer` и `AcceptManagedGuiTransfer`; неподдерживаемые действия закрывают окно и восстанавливают состояние. Это режим мини-игр с управляемым инвентарём; свободная совместимость с ванильным инвентарём и интерактивные инвентари tile entities ещё не квалифицированы. `SupportsVirtualSignUi` / `TryPresentRead` отправляют ванильный ответ открытия таблички в точную сессию без регистрации канонической таблички; `TryRefreshEdit` обновляет текст без повторного открытия. `SupportsVirtualDisplays` / `CreateVirtualDisplay` предоставляют read-only стойки оружия, манекены, вешалки и блюда с нативной метаинформацией; `SupportsManagedDisplayInteractions` / `TryArmManagedInteraction` включают размещение в пустой предметной рамке или стойке оружия при авторитетном SSC. `TryTakeManagedTransfer` / `AcceptManagedTransfer` атомарно применяют сбалансированное уменьшение инвентаря и новый revision объекта, отказ или отмена восстанавливают состояние. Управляемый режим длится до переподключения; автоматическое извлечение, интерактивные инвентари манекенов/вешалок и графические клиентские испытания остаются открыты. `SupportsVirtualItemFrames`, `CreateVirtualItemFrame` и `TryReplace` предоставляют read-only виртуальные рамки с нативной метаинформацией для точной сессии по завершении перерисовки; канонические реестры не изменяются. Пример — `samples/Vega.PluginSamples/VirtualChestPreviewCommand.cs`. `World.Scenes.Create` остаётся совместимым низкоуровневым API; для новых персональных провайдеров предпочтительна сессионная привязка FakeProvider.
Рабочий пример команды `samplepreview` находится в `samples/Vega.PluginSamples/FakePreviewCommand.cs`: снимок ванильной области, персональное превью, перемещение и очистка.

## Нативные игровые события и схемы

```csharp
context.World.Npcs.Events.OnNpcKilled(e =>
    context.Log.Write(OperationsLogLevel.Information,
        $"NPC {e.Npc.Type} погиб в мире {e.Npc.WorldId}."));
context.World.Npcs.Events.AllowNpcTransform(e => e.RequestedType != blockedType);
context.World.Npcs.Events.AllowNpcLoot(e => e.Stack <= configuredStackLimit);
```

Доступны уведомления `OnNpcCreating`, `OnNpcKilled`, `OnNpcTransforming`,
`OnNpcLootDropped`, `OnProjectileSynchronized`, `OnProjectileRemoved` и `OnNpcStrikeCompleted`. Последнее событие вызывается только после завершённого нативного удара с положительным результатом: содержит запрошенный урон, возвращённый игрой урон, признак критического удара и снимок NPC. Возвращённый урон не обязательно равен изменению здоровья; событие не позволяет отменить удар и не определяет атакующего.

`OnNpcStrikeCompletedWithSource` добавляет к тому же результату (`e.Strike`)
отделённый контекст нативного вызова. `e.Source.Kind` различает игрока,
снаряд, прочий и неизвестный источник. `PlayerId` и `SessionId` присутствуют
вместе только при разрешении ссылки игрока в точную активную сессию текущего
мира, включая проверку сокета. В снимке снаряда `Owner` обозначает слот,
который после выхода может занять другой игрок. Используйте `OwnerSessionId`.
Vega фиксирует сессию при создании сетевого снаряда, сверяет отправителя и
повторно проверяет снаряд, мир и игрока при попадании и удалении. Если
подписка появилась позже, слот занят заново или источник вторичного эффекта
не установлен, поле может быть пустым. В таком случае не подставляйте сессию
по номеру слота. Сведения о сессии сами по себе не подтверждают допустимость
урона и вход в аккаунт. Для одного уведомления подпишитесь на один из двух
вариантов события удара.
Они передают отделённые от Terraria данные текущего мира. Уведомление о
создании NPC относится к запросу выделения слота, а события снарядов — к
нативной входящей синхронизации, не ко всему жизненному циклу. Политики
возвращают `false` для отмены операции. Исключения изолируются, подписки
автоматически удаляются при выгрузке плагина. Обработчики выполняются на
игровом потоке; последующие изменения мира лучше ставить через `Tasks.Post`.

`context.World.Schematics.CaptureAsync(bounds, token)` возвращает закодированный
`.trschem` с тайлами и данными объектов. Сериализация вынесена в фоновый поток.
`PlaceAsync(data, x, y, token)` размещает тайлы, NPC, поддерживаемые сундуки,
таблички, тильные сущности и выпавшие предметы в загруженном основном мире или
песочнице, в том числе при подключённых клиентах. Обычный ландшафт, NPC и выпавшие
предметы, пересекающие область, заменяются; зарегистрированные объекты пока требуют
свободной области. При ошибке предыдущие сущности восстанавливаются; за пределами
области сущности не удаляются. `NpcsRemoved` и `WorldItemsRemoved` сообщают число
заменённых сущностей. Для команды игрока используйте `PlaceAsync(editor, data, x, y, token)`.
Vega проверяет сессию редактора, антибилд, защиту спавна, регионы и правила
плагинов на игровом потоке. Вариант без редактора предназначен для доверенных
операций плагина. Статус `Applied` означает, что изменения уже применены, даже если
`Error` содержит предупреждение о синхронизации. См. [схемы](../schematics.md).

Для плагинов карты используйте `World.Map.CaptureAsync(new SceneBounds(x, y, width, height), token)`. Результат содержит `Rgb24` (три байта на тайл, строки слева направо), границы и UUID файла мира. До 65 536 пикселей за запрос; обработка порциями на игровых тиках, с ограничением времени и отменой при смене мира. Цвета берутся из нативной палитры Terraria на полной яркости, подземный фон нейтральный как у пустой карты исследования. Полная карта собирается запросами областей и не является атомарным снимком: для WebP/PNG-кодирования и записи в БД используйте фоновые задачи, не игровой поток. Отдельная `WorldImage`-таблица или файл остаются ответственностью плагина.

## Кастомные NPC

`context.World.Npcs.CreateActorAsync(definition, position, token)` создаёт
нативного NPC, принадлежащего плагину. Доступны имя, дружественность,
неуязвимость, управление горизонтальным движением, телепортация, каталог и
точно привязанные к сессии взаимодействия. События `OnNpcActorInteracted` и
`OnNpcActorPurchased` поддерживают обработку торговли. Представление каталога
в ванильном окне (`PresentShopAsync`) и явная серверная транзакция
(`PurchaseAsync`) — разные операции. Подробности и пример:
[кастомные NPC и магазины](../custom-npcs.md).

## Частота входящих пакетов

В `Configure` плагин может задать правило для каждого входящего пакета. Например, это правило пропускает первые 90 пакетов движения от каждого соединения за фиксированное секундное окно. Число 90 выбрано для примера.

```csharp
if (!Packets.TryGetId("PlayerUpdate", out byte movement))
    throw new InvalidOperationException("Unknown packet name.");
Packets.AllowInbound(movement, frame => frame.Rate.TypeCount <= 90);
```

`Packets.TryGetId` ищет одно имя протокола без учёта регистра при загрузке настроек. Строки из цифр и списки имён отвергаются. `Packets.GetName(id)` возвращает имя или `null`. Имя движения в этом справочнике — `PlayerUpdate`. Для правила по одному ID доступны `frame.Rate` и размер полезной нагрузки `frame.PayloadLength`. Для всех ID, в том числе неизвестных, используйте `Packets.AllowInbound(rate => ...)`.

Для `TileSendSquare` признак `frame.IsPurification` означает, что изменение одной клетки соответствует очистке зелёным раствором рядом с игроком, который держит очиститель или терраформер. Блок и стена могут прийти двумя пакетами. Для них можно задать отдельный лимит на сессию. Если учитываете этот ID в отдельном обработчике, пропускайте его в общем фильтре, иначе лимит спишется дважды. Защита регионов и запреты на блоки по-прежнему действуют.

Для `RemoveItemOwner` (39) и `SyncItemDespawn` (151) флаг `frame.IsWorldItemAcknowledgement` помогает не потерять одноразовый ответ при исчерпании лимита. Vega проверяет в игровом потоке, что предмет активен и закреплён за отправителем. Клиент может сам снять резерв после назначения или ответить на запрос сервера. Повтор в тот же тик после переназначения, чужой пакет и подбор во время блокировки слота расходуют обычную квоту. Учитывайте эти два ID только в отдельных обработчиках, если используете флаг. Последующие проверки игры и плагинов остаются в силе.

`TypeCount` включает текущий пакет и ранее отброшенные попытки с тем же ID. `TotalCount` учитывает все ID этого соединения. Возврат `false` отбрасывает только текущий пакет до игровой обработки. Возврат `true` передаёт его следующим проверкам. Обработчик вызывается синхронно, в том числе во время входа. Выгрузка плагина снимает его правило.

Счётчики работают и до регистрации правила. В любой момент `plugin.Packets.Read(new ConnectionId(slot), packetId)` возвращает оба счётчика текущего соединения в слоте (`Vega.Contracts.Networking`). После закрытия слота результат равен `null`, а при повторном подключении счёт начинается заново. По истечении окна чтение возвращает нули до следующего пакета. На границе двух окон возможны две последовательные серии до установленного лимита.

## Основной API (новая редакция)

Обычный плагин не хранит контекст и не реализует отдельные классы команд:

```csharp
using Vega.Contracts.Modules;
using Vega.PluginSdk;

[ApiVersion(1, 0)]
public sealed partial class WelcomePlugin : VegaPlugin
{
    public override VegaModuleDescriptor Descriptor { get; } =
        new("Welcome", "1.0.0", []);

    private IPluginConfig<Settings> settings = null!;

    protected override void Configure()
    {
        settings = Configuration.Use<Settings>();
        Players.OnEnteredWorld(player =>
            player.SendMessage(GetString("Welcome, {0}!", player.Name)));
        Commands.Register("healme", "welcome.heal", HealAsync,
            allowServer: false, syntax: "healme");
    }

    private async ValueTask<Vega.Contracts.Commands.CommandExecutionResult> HealAsync(
        PluginCommandContext cmd, CancellationToken token)
    {
        if (cmd.Player is not { } player)
            return cmd.Error(GetString("Player required."));
        var result = await player.HealAsync(settings.Current.HealAmount, token);
        return result.IsSuccess
            ? cmd.Success(GetString("Healed."))
            : cmd.Error(GetString("Healing failed."));
    }

    public sealed class Settings
    {
        public int HealAmount { get; set; } = 100;
    }
}
```

- `Players.Online`, `TryGet` и `TryFindExact` возвращают сессионные объекты `PluginPlayer`. `Snapshot` — неизменяемое состояние на момент наблюдения; `Refresh()` возвращает новый снимок этой же сессии либо null. `Players.Snapshots` предназначен для массового чтения без создания объектов SDK. Не сохраняйте номер слота как идентификатор подключения.
- `player.Account`, `player.HasPermission(permission)`, `player.SendMessage(...)`, `player.GiveAsync(...)`, `player.TeleportAsync(...)`, `player.CaptureInventoryAsync()` и `player.ReplaceInventorySlotAsync(...)` выполняются через исходные защищённые границы ядра.
- Регистрация событий: `Players.Events`, `Chat`, `Authentication`, `Commands.Events`, `World.Events`, `World.Tiles.Events`, `World.Regions.Events`, `World.Npcs.Events`. Уведомления `On...` не отменяют действие, предикаты `Allow...` только ограничивают его.
- `Configuration.Use<Settings>()` загружает config.json, создаёт его по значениям DTO, поддерживает `validate:`, `Current`, `Save`, `Reload`. Метаданные JSON принадлежат конкретной активации. Для своих DTO нужен один source-generated JsonTypeInfo при открытии; для общих типов можно опустить. Это ограничение System.Text.Json для выгружаемых сборок, а не требование архитектуры плагинов.
- `var records = Data.Collection<MyRecord>("records");` привязывает тип и коллекцию один раз. `ReadAsync(key)`, `TrySetAsync(key, revision, value)`, `TryDeleteAsync(key, revision)`; атомарная группа изменений — `Data.CommitAsync([records.Set(...), records.Delete(...)])`. Для собственных DTO передайте один JsonTypeInfo при открытии; повторять его не нужно.
- `var endpoint = Services.Bind<Request, Response>(new("OtherPlugin", "query", 1));` и `await endpoint.CallAsync(request, token)`. Ссылка содержит только адрес и схему, не экземпляр другого плагина.
- `Tasks.WhenReady(async token => ...)` используется для первой загрузки из БД после готовности сервера; `Tasks.EveryAsync(interval, async token => ...)` не допускает наложения запусков. `RunIoAsync`/ `RunCpuAsync` возвращают исход выполнения, `TryRunIo`/ `TryRunCpu` — результат неблокирующего допуска, `Post` — постановка на игровой поток. Имена задач необязательны.
- `World.Tiles.CopyAsync(bounds)`, `PasteSectionAsync(player, x, y, image)`, `FillAsync(player, bounds, tile)`, `ClearAsync(player, bounds)` и `ReverseSectionAsync(player, receipt)` работают с проверкой редактора, мира и ревизии; заполнение/очистка удаляет регистрации объектов в области. Возвращённая квитанция undo используется для redo. `World.Tiles.Events.SelectNextTile(player, callback)` перехватывает один проверенный клик по тайлу для инструментов выделения.

## Дополнительные возможности SDK

Обычная кнопка внутриигрового интерфейса:

```csharp
var layout = new TileUiLayout(12, 6)
    .Label(new(0, 0, 10, 2), "READY")
    .Button("confirm", 10, 4, p => p.SendMessage("Confirmed"));

var panel = World.FakeProvider.ShowPersonalPanel("dialog", x, y, layout, player);
```

Не нужны собственный таймер, опрос `Dispatch`, регистрация обработчика пакетов или ручная проверка слота. Панель принадлежит активации; `Dispose` удаляет её из общей обработки. Для перетаскивания используется `Drag(key, bounds, callback)`, в событии доступны `Player`, `Phase`, `DeltaX` и `DeltaY`. При необходимости разрешите выход за область перетаскивания через `captureOutside: true`.

- `World.FakeProvider.CreatePersonal(name, bounds, tiles, player)` — один игрок; для группы доступен `player.Observer`.
- `IPluginNpcActor` принимает игрока непосредственно в методах магазина, диалога, заданий и валюты. `MoveToAsync(position)`, `FollowAsync(player)` и `StopAsync()` задают обычное поведение NPC.
- `World.Bots.CreateAsync(name, position)` создаёт серверного игрока без TCP-сессии; если позиция не указана, используется спавн. `bot.MoveAsync(position)`, `bot.FollowAsync(player)`, `bot.StopAsync()` управляют движением; `CaptureAsync()` возвращает снимок со статусом, `Dispose()` удаляет бота. При выгрузке плагина бот удаляется автоматически. Поддерживаются бой, добыча, локальный обход препятствий и ограниченный пошаговый поиск дальнего маршрута.
- `CustomItems.Register(recipe)` регистрирует рецепт. `player.GiveCustomAsync(name)` выдаёт предмет. `CustomItems.Instances` хранит виртуальные экземпляры с сохранением ревизий.
- `var topic = Cluster.Topic<int>("status");` связывает имя, версию и тип. Затем `topic.Subscribe(handler)`, `topic.SendAsync(peer, value)`, `topic.BroadcastAsync(value)`. Для собственного DTO передайте source-generated метаданные один раз.
- `Rest.RegisterQuery<T>(name, handler)` и `RegisterAction<TRequest,TResponse>(name, handler)` используют тот же принцип метаданных. Авторизация операций REST не изменена.
- `Sandboxes.CreateAsync(id, access, playerCapacity: 8)` только создаёт определение песочницы; запуск отдельным вызовом. Полный запрос остаётся для схем, SSC, защиты строительства и других параметров. Для генерации укажите `Generation = new SandboxWorldGeneration(size, difficulty, evil, seed)` и `SourceWorldPath: null`. Создание сохраняет план без генерации; первый `StartAsync` генерирует карту непосредственно в процессе песочницы. Перезапуск загружает сохранённую карту, а сброс без файла замены подготовит новую генерацию по сохранённому плану.


### Поведение серверного бота

```csharp
var bot = await World.Bots.CreateAsync("Miner");
if (bot is null) return;
await bot.EquipAsync(new(0, 3509, 1));
await bot.MineAsync(new BotMiningArea(100, 200, 16, 16, OreType: 7));
var inventory = await bot.InventoryAsync();
```

`GuardAsync(player, BotWeaponPolicy.Automatic)` охраняет выбранную сессию;
вместо игрока можно оставить текущую позицию бота.
`CollectAsync()` собирает ближайшие доступные предметы,
`ReturnAsync(player)` возвращается к указанному игроку,
`SetGodModeAsync(true)` включает нативную неуязвимость до удаления бота.
`CaptureAsync()` возвращает здоровье и текущее поведение. Добыча ограничена
заданной областью до 64×64, разрешениями мира, регионами и запретами контента.
Начальный инвентарь конечный, без SSC и автоматического пополнения.
Поддерживаются простые мечи, луки с деревянными стрелами, мушкет и два
простых пистолета с мушкетными пулями. Это не универсальный эмулятор клиента.


### Дуэли серверных ботов

`await bot.DuelAsync(otherBot, BotWeaponPolicy.Melee)` запускает нативный
поединок двух ботов одной активации плагина. Для экспериментального
боя с подключённым игроком:

```csharp
if (Players.TryFindExact("Alice", out var player))
    await bot.DuelAsync(player, BotWeaponPolicy.Bow);
```

Игрок должен находиться в том же мире и включить PvP. При отключении,
смерти, смене сессии или цели бота поединок прекращается.
Бот может применять проверенное стрелковое, магическое или ближнее оружие;
игрок пока наносит боту только нативный серверный ближний урон.
Урон рассчитывается сервером, а не по заявке клиента. SDK передаёт
точный GUID бота или идентификатор актуальной сессии игрока в событиях
урона. Графический клиент и дальние попадания игрока по боту ещё требуют проверки.


### Призывы

```csharp
await bot.EquipAsync(new(0, 1309, 1)); // Slime Staff
await bot.GuardAsync(weapon: BotWeaponPolicy.Summon);
```

Поддерживаются Slime Staff, Finch Staff и Flinx Staff, один нативный
контактный миньон на бота. Запрет контента, смена экипировки, режима
или удаление бота завершают призыв. В дуэлях призывы не используются.


## Универсальная экономика и защищённые сервисы

`Services.RegisterAuthorized<TRequest, TResponse>(name, version, allowedPlugins, handler)` проверяет имя вызывающего плагина на стороне хоста до вызова обработчика. Обработчик получает `PluginServiceCaller` с именем модуля, ID активации и миром. Пустой список запрещает доступ всем; обычный `Register` остаётся открытым. `AccessDenied` отличается от отсутствия сервиса и ошибки обработчика. Это разграничение доверенных плагинов, а не песочница для произвольного кода.

Потребитель зависит только от SDK Vega:

```csharp
var economy = Economy.Bind(new("WalletService"));
var wallet = EconomyWalletRef.ForAccount("global", "gold", accountId);
var result = await economy.GetBalanceAsync(wallet, token);
if (result.Succeeded && result.Value is { Status: EconomyStatus.Applied, Balance: { } balance })
    Log.Info($"Available: {balance.Available}");
```

Поставщик реализует `IPluginEconomyProvider` и регистрирует его через `Economy.Register(1, provider, grants)`. Разрешения Read, Transfer, Execute, Reserve, Settle, Cancel и ReadOperation выдаются отдельно; по умолчанию запрещены. Execute допускает эмиссию/списание и требует отдельного доверия. Провайдер сам отвечает за атомарность, точную десятичную арифметику, изоляцию областей, авторизацию владельцев и устойчивые идентификаторы операций. Используйте имя вызывающего модуля и стабильный ID операции; после неопределённого результата не повторяйте запись с новым ID. Транспортный Success не означает успешную финансовую операцию: проверяйте EconomyStatus. Нет автоматической подмены провайдера, межпроцессного транспорта или миграции базы. NPC Economy остаётся отдельным адаптером.

[Подробный контракт](../plugin-services-data.md) · [Рабочий демонстрационный пример](../../samples/Vega.EconomyProviderSample/README.md). Команда `/samplewallet Vega.Samples.EconomyProvider demo gold` читает фиксированные тестовые данные, не изменяя баланс.

Для внешней экономики NPC используйте `Context.NpcEconomy.RegisterAuthorized` с раздельными разрешениями `Read`, `Credit`, `Debit`. Хост подставляет имя владельца NPC из дескриптора плагина, игнорируя переданное при создании имя. Провайдер получает `NpcAccountScope.CallerPlugin` и дополнительно проверяет область экономики и владельца резерва. Старый `Register` открыт всем и не подходит для общей экономики.
