# События аутентификации, /ui и /user

Регистрируйте обработчики через `plugin.Authentication` и `plugin.Commands.Events` в методе запуска плагина. Каждая подписка принадлежит текущей активации модуля в конкретном мире. Vega снимает её при выгрузке. В облегчённых хостах можно проверить `UserInfoAvailable`, `AuthenticationPolicyAvailable`, `AuthenticationAvailable` и `UserCommandsAvailable` перед регистрацией.

## Дополнительная строка в /ui

`OnUserInfo` вызывается для `/ui` и `/userinfo` после проверки прав команды и разрешения цели в конкретную сессию. Получатель — тот, кто вызвал команду. Верните `MessageDescriptor`, чтобы добавить строку после встроенной информации о платформе, или `null`, чтобы пропустить её. Несколько подписок могут добавить несколько строк. Запрос содержит мир, ID, имя и сессию цели. Через `Viewer.HasPermission` проверяйте право на просмотр собственных данных плагина. Перевод для возвращённого дескриптора выбирается при доставке ответа.

```csharp
plugin.Commands.Events.OnUserInfo(query =>
    query.Viewer.HasPermission("arena.inspect") && ratings.TryGetValue(query.TargetName, out int rating)
        ? plugin.Localization.GetString("Arena rating: {0}", rating)
        : null);
```

В примере `ratings` — уже загруженный словарь плагина. Обработчик работает синхронно в пути выполнения команды.

## До и после аутентификации

`BeforeAuthentication` получает `PlayerId`, `SessionId`, `AccountId`, `AccountName` и `Method`. Возможные пути входа — `Password`, `UuidReconnect`, `TrustedTransfer`, `Registration`. На момент вызова Vega уже проверила основание для входа и бан. Отказ прерывает попытку до записи сведений о последнем входе, привязки аккаунта к сессии и выдачи прав. Для `Registration` это именно вход вслед за созданием аккаунта: созданная запись аккаунта сохраняется.

Обработчик получает постоянную группу `GroupName` и версию записи `AccountRevision`. Для дополнительной проверки доступны три признака без передачи IP и UUID плагину.

| Поле | Значение |
| --- | --- |
| `HasConnectionIdentity` | У сервера есть адрес клиента и корректный UUID. |
| `MatchesLastConnection` | Оба значения совпадают с данными последнего входа. |
| `MatchesKnownIpv4Network` | UUID совпадает с сохранённым для автовхода, первые два числа IPv4 совпадают хотя бы с одним из известных адресов этой версии аккаунта. |

Последний признак предназначен для выбора, запрашивать ли дополнительное подтверждение после основной проверки. Политика не расширяет автовход по UUID. Для него по-прежнему требуется совпадение полного адреса. После смены пароля Vega очищает историю автовхода.

```csharp
using Vega.Contracts.Accounts;

// Политика этого сервера разрешает менеджерам вход только с паролем.
plugin.Authentication.BeforeAuthentication(attempt =>
    attempt.Method == PlayerAuthenticationMethod.UuidReconnect && managers.Contains(attempt.AccountId)
        ? AuthenticationPolicyDecision.Reject
        : AuthenticationPolicyDecision.Allow);

plugin.Authentication.OnAuthenticationEstablished(binding =>
    RecordLogin(binding.AccountId, binding.SessionId, binding.AuthenticationId));
```

`managers` и `RecordLogin` принадлежат плагину. Обработчику предварительной проверки недоступны пароль и UUID. После успешной привязки `OnAuthenticationEstablished` получает идентификатор именно этого периода авторизации. Отложенное наблюдение доставляется через очередь игрового потока; устаревшие уведомления о входе отбрасываются. Для действий позднее сверяйте текущую привязку через `TryGetAuthentication`. Завершение периода можно наблюдать через `OnAuthenticationEnded`.

Для отказа политике нужно явно вернуть `Reject`. Если обработчик выбросит исключение, Vega зарегистрирует сбой плагина и продолжит штатные проверки и вызов остальных политик. Предварительный обработчик работает синхронно; необходимые данные лучше подготовить до попытки входа.

## Субкоманды /user

`BeforeUserCommand` получает типизированную операцию после разбора запроса и проверки разрешения на команду. Возможные значения `Action` — `Help`, `Add`, `Delete`, `Password`, `Group`. Запрос содержит мир, имя инициатора, признак серверной консоли, идентификаторы игрока и сессии при наличии, целевой аккаунт и целевую группу для операций добавления и изменения группы. Пароли и исходный массив аргументов в событие не попадают.

```csharp
using Vega.Contracts.Commands;

plugin.Commands.Events.BeforeUserCommand(request =>
    request.Action == UserCommandAction.Delete && protectedAccounts.Contains(request.TargetAccount!)
        ? CommandPolicyDecision.Reject("This account is protected.")
        : CommandPolicyDecision.Allow);

plugin.Commands.Events.OnUserCommandCompleted(result =>
    RecordUserAction(result.Command.ActorName, result.Command.Action, result.Status, result.ErrorCode));
```

Возвращайте `Reject`, чтобы остановить операцию до изменения аккаунта. Разрешение продолжить сохраняет остальные штатные проверки. После обработанной операции `OnUserCommandCompleted` сообщает фактический результат, включая отказ политики или ошибку сервиса. Неверный синтаксис и отказ при первичной проверке разрешений не запускают эту пару событий. Обработчик результата использует ограниченную очередь, поэтому под перегрузкой уведомление может быть пропущено. Для обязательного решения о допуске используйте синхронную предварительную проверку.

[Контракты аутентификации](../../src/Vega.Contracts/Accounts/AuthenticationPolicy.cs) · [Контракт /ui](../../src/Vega.Contracts/Commands/UserInfoQuery.cs) · [Контракт /user](../../src/Vega.Contracts/Commands/UserCommands.Events.cs)
