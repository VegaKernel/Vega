using static Vega.Contracts.Localization.VegaText;
using Multiplicity.Packets;
using TerrariaRuntime;
using Vega.Contracts.Authorization;
using Vega.Contracts.Accounts;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Localization;
using Vega.Contracts.Players;
using Vega.Contracts.Operations;
using Vega.Contracts.Moderation;
using Vega.Contracts.Worlds;
using Vega.Contracts.Threading;
using Vega.Terraria.Worlds;

namespace Vega.Terraria.Hooking;

/// <summary>
/// Routes Vega-owned player chat commands through the command dispatcher.
/// Unrecognized command input is private. Native commands outside Vega pass through to Terraria.
/// </summary>
internal sealed class NativePlayerCommandHooks : IDisposable
{
    private readonly ICommandDispatcher dispatcher;
    private readonly IPlayerAuthorizationService authorization;
    private readonly IPlayerDirectory players;
    private readonly IPlayerMessenger messenger;
    private readonly IOperationsLogger logger;
    private readonly ILocalizationService localization;
    private readonly IPlayerCultureService cultures;
    private readonly IPlayerSessionLifecycle sessions;
    private readonly IPlayerAccountSessionService accountSessions;
    private readonly IChatPipeline chat;
    private readonly Func<PlayerSnapshot, bool>? gameplayReadiness;
    private readonly PlayerCommandNames? commandNames;
    private readonly IGameThreadDispatcher gameThread;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<PlayerSessionId, byte> waiting = new();
    private bool attached;

    public NativePlayerCommandHooks(
        ICommandDispatcher dispatcher,
        IPlayerAuthorizationService authorization,
        IPlayerDirectory players,
        IPlayerMessenger messenger,
        IOperationsLogger logger,
        ILocalizationService localization,
        IPlayerCultureService cultures,
        IPlayerSessionLifecycle sessions,
        IPlayerAccountSessionService accountSessions,
        IChatPipeline chat,
        IGameThreadDispatcher gameThread,
        Func<PlayerSnapshot, bool>? gameplayReadiness = null,
        WorldGameplayRules? rules = null)
    {
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.authorization = authorization ?? throw new ArgumentNullException(nameof(authorization));
        this.players = players ?? throw new ArgumentNullException(nameof(players));
        this.messenger = messenger ?? throw new ArgumentNullException(nameof(messenger));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.localization = localization ?? throw new ArgumentNullException(nameof(localization));
        this.cultures = cultures ?? throw new ArgumentNullException(nameof(cultures));
        this.sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        this.accountSessions = accountSessions ?? throw new ArgumentNullException(nameof(accountSessions));
        this.chat = chat ?? throw new ArgumentNullException(nameof(chat));
        this.gameThread = gameThread;
        this.gameplayReadiness = gameplayReadiness;
        if (rules is { FixRussianCommandLayout: true } or { CommandAliases.Count: > 0 })
            commandNames = new(rules);
    }

    public void Attach()
    {
        if (attached)
        {
            return;
        }

        Hooks.MessageBuffer.GetData += OnReceiveData;
        sessions.Closed += OnSessionClosed;
        attached = true;
    }

    public void Dispose()
    {
        if (!attached)
        {
            return;
        }

        Hooks.MessageBuffer.GetData -= OnReceiveData;
        sessions.Closed -= OnSessionClosed;
        attached = false;
    }

    private void OnReceiveData(object? sender, Hooks.MessageBuffer.GetDataEventArgs args)
    {
        if (args.Result == HookResult.Cancel || args.PacketId != (byte)PacketTypes.LoadNetModule)
        {
            return;
        }

        if (!TryGetPlayerCommand(args, out string messageText) || messageText.Length == 0)
        {
            return;
        }

        var playerId = new PlayerId(args.Instance.whoAmI);
        players.TryGet(playerId, out PlayerSnapshot? player);
        if (IsCommandInput(messageText))
        {
            args.Result = HookResult.Cancel;
            if (player?.SessionId is null) return;
            if (commandNames is not null) messageText = commandNames.NormalizeInput(messageText);
            if (CommandTextParser.TryParse(messageText, out var command))
            {
                if (commandNames is not null) command = commandNames.Resolve(command, dispatcher);
                if (dispatcher.CanDispatch(command.Name))
                {
                    var session = player.SessionId.Value;
                    if (!IsPublicDiscoveryCommand(command.Name) &&
                        (waiting.ContainsKey(session) || authorization.IsAwaitingRefresh(playerId, session)))
                        DeferUntilRefresh(player, session, command);
                    else
                        _ = ExecuteAsync(player, command);
                    return;
                }
            }
            LogRejected(player, command, "Unknown");
            using var unknownLanguage = VegaText.Use(localization, cultures.ServerCulture, cultures.Resolve(CultureSubject(playerId)));
            _ = messenger.SendChatMessageAsync(player, GetText("Unknown command."), ChatColor.ForSeverity(MessageSeverity.Error));
            return;
        }

        if (player is null) return;
        var audience = players.SnapshotOnlinePlayers().Where(recipient => recipient.WorldId == player.WorldId).ToArray();
        bool literal = IsLiteralCommandText(messageText);
        var chatContext = new ChatMessageContext(
            player.WorldId,
            player,
            messageText,
            audience) { PreserveContent = literal };
        using var chatLanguage = VegaText.Use(localization, cultures.ServerCulture, cultures.Resolve(CultureSubject(playerId)));
        ChatPipelineResult chatResult = chat.Process(chatContext);
        if (!chatResult.Allowed)
        {
            args.Result = HookResult.Cancel;
            _ = messenger.SendChatMessageAsync(player, chatResult.RejectionReason ?? GetText("Chat message rejected."), ChatColor.ForSeverity(MessageSeverity.Warning));
            logger.Log(
                OperationsLogLevel.Information,
                "moderation",
                ServerText($"Chat rejected for {player.Name}: {chatResult.RejectionReason}"),
                correlationId: player.SessionId?.ToString());
            return;
        }

        if (!chatResult.RequiresCustomDelivery && literal)
            chatResult = chatResult with { RequiresCustomDelivery = true };
        if (chatResult.RequiresCustomDelivery)
        {
            args.Result = HookResult.Cancel;
            _ = DeliverChatAsync(chatResult.Deliveries, audience);
        }

        if (chat is IPublicChatObservationSink observationSink)
            observationSink.ObserveAccepted(chatContext, chatResult);
    }

    private static bool TryGetPlayerCommand(
        Hooks.MessageBuffer.GetDataEventArgs args,
        out string commandText)
    {
        return TryDecodeInboundChat(args.Instance.readBuffer, args.ReadOffset, args.GetPayloadLength(), out commandText);
    }

    internal static bool TryDecodeInboundChat(byte[] buffer, int offset, int length, out string text)
    {
        text = string.Empty;
        if (offset < 0 || length < sizeof(ushort) || offset > buffer.Length || length > buffer.Length - offset) return false;
        // NetTextModule has different encodings in the two directions. This hook is
        // inbound: decode the client command and exact text, never infer direction.
        try
        {
            using var stream = new MemoryStream(buffer, offset, length, writable: false);
            using var reader = new BinaryReader(stream);
            if (reader.ReadUInt16() != (ushort)NetworkModuleTypes.NetTextModule) return false;
            string command = reader.ReadString();
            string body = reader.ReadString();
            if (stream.Position != stream.Length) return false;
            text = DecodeChatInput(command, body);
            return true;
        }
        catch (Exception ex) when (ex is IOException or FormatException or ArgumentException) { return false; }
    }

    internal static bool IsCommandInput(string text) => text.AsSpan() is [('/' or '.'), ..];

    // Preserve a leading whitespace escape even when Terraria would otherwise format the chat.
    internal static bool IsLiteralCommandText(string text) =>
        !IsCommandInput(text) && text.AsSpan().TrimStart() is [('/' or '.'), ..];

    // Stock clients send the localized native command as its stable wire ID and strip
    // the prefix from the argument text. Server-defined commands arrive as ordinary Say.
    internal static string DecodeChatInput(string nativeCommand, string text)
    {
        string? name = nativeCommand switch
        {
            "Help" => "help",
            "Playing" => "playing",
            "Party" => "party",
            "Emote" => "me",
            "BossDamage" => "bossdamage",
            "Death" => "death",
            "PVPDeath" => "pvpdeath",
            "AllDeath" => "alldeath",
            "AllPVPDeath" => "allpvpdeath",
            _ => null
        };
        if (name is not null) return text.Length == 0 ? "/" + name : "/" + name + " " + text;
        // Terraria routes unrecognized IDs to Say. Apply the same chat and moderation rules there.
        return nativeCommand is "Roll" or "RPS" or "Emoji" ? string.Empty : text;
    }

    // Only skip the wait. The dispatcher still checks the active handler's permissions and policies.
    internal static bool IsPublicDiscoveryCommand(string name) =>
        name.Equals("help", StringComparison.OrdinalIgnoreCase) || name.Equals("aliases", StringComparison.OrdinalIgnoreCase);

    // Never authorize a command against expired rules. Keep at most one pending command per session.
    private void DeferUntilRefresh(PlayerSnapshot player, PlayerSessionId session, ParsedCommandText command)
    {
        var epoch = accountSessions.GetAuthenticationEpoch(player);
        if (epoch.HasValue && waiting.TryAdd(session, 0))
        {
            long deadline = Environment.TickCount64 + 1500;
            if (gameThread.TrySchedule("command.permissions", () =>
            {
                bool expired = Environment.TickCount64 >= deadline;
                if (attached && !expired && authorization.IsAwaitingRefresh(player.Id, session)) return false;
                waiting.TryRemove(session, out _);
                if (!attached || accountSessions.GetAuthenticationEpoch(player) != epoch)
                {
                    LogRejected(player, command, "SessionChanged");
                    return true;
                }
                if (expired) RefreshWarning(player, command);
                else _ = ExecuteAsync(player, command);
                return true;
            })) return;
            waiting.TryRemove(session, out _);
        }
        RefreshWarning(player, command);
    }

    // Only rejections before dispatch are logged here. The dispatcher records
    // all other outcomes, including permission and policy denials.
    private void LogRejected(PlayerSnapshot player, ParsedCommandText command, string reason)
    {
        string name = command.Name is { Length: > 0 and <= 64 } input &&
            !input.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)) ? input : "?";
        logger.Log(OperationsLogLevel.Information, "commands",
            $"{player.Name} [{player.Id.Slot}] {(command.Silent ? '.' : '/')}{name}: {reason}",
            correlationId: player.SessionId?.ToString());
    }

    private void RefreshWarning(PlayerSnapshot player, ParsedCommandText command)
    {
        LogRejected(player, command, "PermissionsRefreshing");
        using var language = VegaText.Use(localization, cultures.ServerCulture, cultures.Resolve(CultureSubject(player.Id)));
        _ = messenger.SendChatMessageAsync(player, GetText("Permissions are refreshing. Please retry your command."), ChatColor.ForSeverity(MessageSeverity.Warning));
    }

    private async Task ExecuteAsync(
        PlayerSnapshot player,
        ParsedCommandText command)
    {
        PlayerId playerId = player.Id;
        try
        {
            if (!players.TryGet(playerId, out var current) || current is null || current.SessionId != player.SessionId || current.WorldId != player.WorldId)
            {
                LogRejected(player, command, "SessionChanged");
                return;
            }
            using var language = VegaText.Use(localization, cultures.ServerCulture, cultures.Resolve(CultureSubject(playerId)));
            var output = new PlayerCommandOutput(messenger, player);
            if (gameplayReadiness is not null && !IsAllowedBeforeReadiness(command.Name) && !gameplayReadiness(current))
            {
                LogRejected(player, command, "NotReady");
                await output.WarningAsync(GetText("Please authenticate and wait for your character to be ready before using gameplay commands.")).ConfigureAwait(false);
                return;
            }
            accountSessions.TryGetAccount(playerId, out AccountSnapshot? account);
            var invocation = new CommandInvocation(
                command.Name,
                command.Arguments,
                new PlayerCommandPrincipal(player, players, authorization, account, accountSessions, gameplayReadiness),
                output,
                command.Silent)
            {
                WorldId = player.WorldId
            };

            CommandExecutionResult result = await dispatcher
                .DispatchAsync(invocation)
                .ConfigureAwait(false);

            await WriteResultAsync(output, result, playerId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                ServerText($"Vega player command '{command.Name}' failed for slot {playerId.Slot}: {ex}"));
        }
    }

    private async ValueTask WriteResultAsync(
        ICommandOutput output,
        CommandExecutionResult result,
        PlayerId playerId)
    {
        if (result.Messages is { Count: > 0 })
        {
            foreach (MessageDescriptor message in result.Messages)
            {
                string text = localization.Format(message, cultures.Resolve(CultureSubject(playerId)));
                switch (message.Severity)
                {
                    case MessageSeverity.Success:
                        await output.SuccessAsync(text).ConfigureAwait(false);
                        break;
                    case MessageSeverity.Warning:
                        await output.WarningAsync(text).ConfigureAwait(false);
                        break;
                    case MessageSeverity.Error:
                        await output.ErrorAsync(text).ConfigureAwait(false);
                        break;
                    default:
                        await output.InfoAsync(text).ConfigureAwait(false);
                        break;
                }
            }

            return;
        }

        if (result.Status != CommandExecutionStatus.Success && !string.IsNullOrWhiteSpace(result.ErrorCode))
        {
            await output.ErrorAsync(localization.FormatError(result.ErrorCode, cultures.Resolve(CultureSubject(playerId)))).ConfigureAwait(false);
        }
    }

    private async Task DeliverChatAsync(IReadOnlyList<ChatDelivery> deliveries, IReadOnlyList<PlayerSnapshot> audience)
    {
        for (int i = 0; i < deliveries.Count; i++)
        {
            try
            {
                var delivery = deliveries[i];
                if (delivery.ResolveRecipient(audience, i) is not { } recipient) continue;
                _ = await messenger.SendChatMessageAsync(recipient, delivery.Content, delivery.Color)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.Log(OperationsLogLevel.Warning, "chat", ServerText("Unable to deliver transformed chat."), ex);
            }
        }
    }

    private void OnSessionClosed(PlayerSessionClosed closed) =>
        cultures.RemoveSession(CultureSubject(closed.PlayerId));

    private static string CultureSubject(PlayerId playerId) => $"player:{playerId.Slot}";

    private static readonly HashSet<string> CommandsBeforeReadiness = new(StringComparer.OrdinalIgnoreCase)
    {
        "login", "register", "logout", "password", "lang", "language", "help", "aliases",
        "playing", "who", "online", "version", "rules", "motd", "whisper", "w", "tell", "pm", "dm", "reply", "r", "wallow", "wa", "party", "p", "me"
    };

    internal static bool IsAllowedBeforeReadiness(string command) => CommandsBeforeReadiness.Contains(command);

    private sealed class PlayerCommandPrincipal : IPlayerCommandPrincipal
    {
        private readonly IPlayerAuthorizationService authorization;
        private readonly IPlayerDirectory players;
        private readonly WorldId world;
        private readonly Func<PlayerSnapshot, bool>? gameplayReadiness;
        private readonly IPlayerAccountSessionService sessions;
        private readonly long? authenticationEpoch;

        public PlayerCommandPrincipal(
            PlayerSnapshot player,
            IPlayerDirectory players,
            IPlayerAuthorizationService authorization,
            AccountSnapshot? account,
            IPlayerAccountSessionService sessions,
            Func<PlayerSnapshot, bool>? gameplayReadiness)
        {
            PlayerName = player.Name;
            PlayerId = player.Id;
            SessionId = player.SessionId;
            world = player.WorldId;
            this.players = players;
            this.authorization = authorization;
            this.gameplayReadiness = gameplayReadiness;
            this.sessions = sessions;
            authenticationEpoch = account is null ? null : sessions.GetAuthenticationEpoch(player);
            Name = account?.Name ?? player.Name;
            AccountName = account?.Name;
            CultureSubjectId = CultureSubject(player.Id);
        }

        public string Name { get; }

        public bool IsServer => false;

        public string CultureSubjectId { get; }

        public PlayerId PlayerId { get; }

        public PlayerSessionId? SessionId { get; }

        public string PlayerName { get; }

        public string? AccountName { get; }

        public bool CanDeferCommands => authenticationEpoch.HasValue && SessionId is not null &&
            players.TryGet(PlayerId, out var current) && current is not null && current.SessionId == SessionId &&
            current.WorldId == world && sessions.GetAuthenticationEpoch(current) == authenticationEpoch &&
            (gameplayReadiness is null || gameplayReadiness(current));

        public bool HasPermission(string permission) =>
            players.TryGet(PlayerId, out var current) && current is not null && current.SessionId == SessionId && current.WorldId == world &&
            authorization.HasPermission(PlayerId, permission);
    }

    internal sealed class PlayerCommandOutput(
        IPlayerMessenger messenger,
        PlayerSnapshot player) : ICommandOutput
    {
        public ValueTask InfoAsync(
            string message,
            CancellationToken cancellationToken = default) =>
            SendAsync(message, MessageSeverity.Info, cancellationToken);

        public ValueTask SuccessAsync(
            string message,
            CancellationToken cancellationToken = default) =>
            SendAsync(message, MessageSeverity.Success, cancellationToken);

        public ValueTask WarningAsync(
            string message,
            CancellationToken cancellationToken = default) =>
            SendAsync(message, MessageSeverity.Warning, cancellationToken);

        public ValueTask ErrorAsync(
            string message,
            CancellationToken cancellationToken = default) =>
            SendAsync(message, MessageSeverity.Error, cancellationToken);

        private async ValueTask SendAsync(
            string message,
            MessageSeverity severity,
            CancellationToken cancellationToken)
        {
            _ = await messenger
                .SendChatMessageAsync(player, message, ChatColor.ForSeverity(severity), cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
