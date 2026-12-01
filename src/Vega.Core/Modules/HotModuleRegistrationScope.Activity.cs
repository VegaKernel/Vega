using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Accounts;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    private sealed partial class PluginActivity(HotModuleRegistrationScope owner, WorldId? worldId,
        IPlayerDirectory? players, IPlayerMessenger? messenger, IGameThreadDispatcher? gameThread,
        IPlayerAccountSessionService? authentication, IPublicChatObservations? publicChat,
        ICommandCompletionObservations? commands, ICommandPolicyEvents? commandPolicy,
        ServerPluginHostServices.IdentityServices identityServices) : IPluginActivity
    {
        public bool AuthenticationAvailable => worldId.HasValue && players is not null && gameThread is not null && authentication is not null;
        public bool AuthenticationPolicyAvailable => worldId.HasValue && authentication is IAuthenticationPolicyEvents;
        public bool CharacterNamePolicyAvailable => worldId.HasValue && identityServices.CharacterNames is not null;
        public void BeforeCharacterName(Func<string, CharacterNameDecision> policy)
        {
            Ensure(CharacterNamePolicyAvailable);
            var events = identityServices.CharacterNames!;
            SubscribePolicy("before-character-name", policy, callback => events.BeforeCharacterName += callback,
                callback => events.BeforeCharacterName -= callback, static _ => true);
        }
        public void BeforeAdmission(Func<PlayerAdmissionRequest, AdmissionDecision> policy)
        {
            Ensure(CharacterNamePolicyAvailable);
            var events = identityServices.CharacterNames!;
            SubscribePolicy("before-admission", policy, callback => events.BeforeAdmission += callback,
                callback => events.BeforeAdmission -= callback, static _ => true);
        }
        public bool UserInfoAvailable => worldId.HasValue && players is not null && identityServices.UserInfo is not null;

        public void OnUserInfo(Func<UserInfoQuery, MessageDescriptor?> contribute)
        {
            ArgumentNullException.ThrowIfNull(contribute);
            Ensure(UserInfoAvailable);
            SubscribePolicy<UserInfoQuery, UserInfoLine>("userinfo", query => SnapshotLine(contribute(query)),
                handler => identityServices.UserInfo!.CollectLine += handler,
                handler => identityServices.UserInfo!.CollectLine -= handler,
                query => IsCurrentSession(query.WorldId, query.TargetId, query.TargetSession));
        }

        // Formatting happens after the callback. Materialize plugin-owned arguments while the guard is active.
        private static UserInfoLine SnapshotLine(MessageDescriptor? message)
        {
            if (message is null) return default;
            ArgumentException.ThrowIfNullOrWhiteSpace(message.Key);
            ArgumentException.ThrowIfNullOrWhiteSpace(message.Source);
            var arguments = message.Arguments.ToArray();
            for (int i = 0; i < arguments.Length; i++)
            {
                if (arguments[i] is null or string or bool or char or byte or sbyte or short or ushort or int or uint or
                    long or ulong or float or double or decimal or DateTime or DateTimeOffset or TimeSpan or Guid) continue;
                arguments[i] = Convert.ToString(arguments[i], System.Globalization.CultureInfo.InvariantCulture);
            }
            return new(message with { Arguments = arguments });
        }

        public bool PublicChatAvailable => worldId.HasValue && gameThread is not null && publicChat is not null;
        public bool CommandCompletionAvailable => worldId.HasValue && gameThread is not null && commands is not null;
        public bool PlayerCommandPolicyAvailable => worldId.HasValue && players is not null && commandPolicy is not null;
        public bool PublicChatPolicyAvailable => worldId.HasValue && players is not null && publicChat is IPublicChatPolicyEvents;
        public bool ChatMessagePolicyAvailable => worldId.HasValue && players is not null && publicChat is IChatMessagePolicyEvents;

        public void BeforeChatMessage(Func<PlayerChatContext, ChatTextPolicyDecision> policy)
        {
            ArgumentNullException.ThrowIfNull(policy);
            Ensure(ChatMessagePolicyAvailable);
            var events = (IChatMessagePolicyEvents)publicChat!;
            SubscribePolicy<ChatMessagePolicyContext, ChatTextPolicyDecision>("before-chat-message", value =>
            {
                if (!TryCurrentPlayer(value.WorldId, value.PlayerId, value.SessionId, out var player)) return default;
                var decision = policy(new(new PluginPlayer(player!, owner.Players, owner.Identity), value.Kind, value.Content, value.RecipientCount));
                if (!decision.Rejected && decision.Replacement is { } replacement &&
                    !Messaging.ChatPipeline.IsValidMessageReplacement(replacement, value.Kind))
                    throw new ArgumentException(GetText("Chat replacement does not satisfy the message type's text limits."));
                return decision;
            }, callback => events.BeforeChatMessage += callback, callback => events.BeforeChatMessage -= callback,
                static _ => true);
        }
        public bool ChatPresentationAvailable => worldId.HasValue && players is not null && publicChat is IChatPresentationEvents;

        public void OnChatPresentation(Func<ChatPresentationContext, ChatPresentationDecision> resolve)
        {
            Ensure(ChatPresentationAvailable);
            var events = (IChatPresentationEvents)publicChat!;
            SubscribePolicy("chat-presentation", resolve,
                callback => events.ResolveChatPresentation += callback,
                callback => events.ResolveChatPresentation -= callback,
                value => value.Sender.SessionId is { } session && IsCurrentSession(value.Sender.WorldId, value.Sender.Id, session),
                decision =>
                {
                    if (decision.Presentation is { IsValid: false }) throw new ArgumentException("Invalid chat presentation.");
                });
        }

        public async ValueTask<PlayerOperationResult> PublishPublicChatAsync(PlayerSnapshot sender, string text, CancellationToken cancellationToken = default)
        {
            if (gameThread?.IsGameThread != true || players is null || messenger?.SupportsSessionBoundMessages != true ||
                publicChat is not IChatPipeline pipeline || publicChat is not IPublicChatObservationSink observations)
                return PlayerOperationResult.DispatcherUnavailable();
            if (owner.stopping.IsCancellationRequested || cancellationToken.IsCancellationRequested) return PlayerOperationResult.Cancelled();
            if (!Messaging.ChatPipeline.IsValidReplacement(text)) return PlayerOperationResult.Failed("chat.invalid_text");
            if (sender.WorldId != worldId || sender.SessionId is null || !players.TryGet(sender.Id, out var current) ||
                current?.SessionId != sender.SessionId || current.WorldId != worldId) return PlayerOperationResult.NotFound();
            var audience = players.SnapshotOnlinePlayers().Where(p => p.WorldId == worldId && p.SessionId.HasValue).ToArray();
            var context = new ChatMessageContext(current.WorldId, current, text, audience);
            var result = pipeline.Process(context);
            if (!result.Allowed) return PlayerOperationResult.Failed("chat.rejected");
            if (!IsCurrentSession(current.WorldId, current.Id, sender.SessionId.Value)) return PlayerOperationResult.NotFound();
            observations.ObserveAccepted(context, result);
            var recipients = audience.ToDictionary(p => p.Id);
            foreach (var delivery in result.Deliveries)
                await messenger.SendChatMessageAsync(recipients[delivery.RecipientId], delivery.Content, delivery.Color, cancellationToken).ConfigureAwait(false);
            return PlayerOperationResult.Applied();
        }

        public bool TryGetAuthentication(PlayerSnapshot player, out PlayerAccountBinding binding)
        {
            binding = default;
            return !owner.stopping.IsCancellationRequested && AuthenticationAvailable && player.WorldId == worldId &&
                player.SessionId is { } session && players!.TryGet(player.Id, out PlayerSnapshot? current) &&
                current is not null && current.WorldId == worldId && current.SessionId == session &&
                authentication!.TryGetBinding(current, out binding);
        }

        public void OnAuthenticationEstablished(Action<PlayerAccountBinding> handler)
        {
            Ensure(AuthenticationAvailable);
            Subscribe("authentication-established", handler,
                callback => authentication!.BindingEstablished += callback,
                callback => authentication!.BindingEstablished -= callback,
                // Authentication may commit before the native player enters the world. Validate
                // tenure directly; the host-local account service belongs to this world.
                binding => authentication!.TryRunWithBinding(binding, static () => true, out bool active) && active);
        }

        public void OnAuthenticationEnded(Action<PlayerAuthenticationEnded> handler)
        {
            Ensure(AuthenticationAvailable);
            Subscribe("authentication-ended", handler,
                callback => authentication!.AuthenticationEnded += callback,
                callback => authentication!.AuthenticationEnded -= callback);
        }

        public void BeforeAuthentication(Func<PlayerAuthenticationAttempt, AuthenticationPolicyDecision> policy)
        {
            Ensure(AuthenticationPolicyAvailable);
            var events = (IAuthenticationPolicyEvents)authentication!;
            // The account service belongs to this world and verifies the session before and after policies.
            // A trusted transfer may arrive before the native player directory exposes the player.
            SubscribePolicy("before-authentication", policy,
                callback => events.BeforeAuthentication += callback,
                callback => events.BeforeAuthentication -= callback,
                static _ => true);
        }

        public void OnPublicChatAccepted(Action<PublicChatAcceptedObservation> handler)
        {
            Ensure(PublicChatAvailable);
            Subscribe("public-chat-accepted", handler,
                callback => publicChat!.Accepted += callback,
                callback => publicChat!.Accepted -= callback,
                value => value.WorldId == worldId);
        }

        public void OnCommandCompleted(Action<CommandCompletedObservation> handler)
        {
            Ensure(CommandCompletionAvailable);
            Subscribe("command-completed", handler,
                callback => commands!.Completed += callback,
                callback => commands!.Completed -= callback,
                value => value.WorldId == worldId);
        }

        public void BeforePlayerCommand(Func<PlayerCommandContext, CommandPolicyDecision> policy)
        {
            ArgumentNullException.ThrowIfNull(policy);
            Ensure(PlayerCommandPolicyAvailable);
            SubscribePolicy<PlayerCommandPolicyContext, CommandPolicyDecision>("before-player-command", value =>
                TryCurrentPlayer(value.WorldId, value.PlayerId, value.SessionId, out var player)
                    ? policy(new(new PluginPlayer(player!, owner.Players, owner.Identity), value.CommandName, value.InvokedName)) : default,
                callback => commandPolicy!.BeforePlayerCommand += callback,
                callback => commandPolicy!.BeforePlayerCommand -= callback,
                static _ => true);
        }

        public void BeforePublicChat(Func<PlayerChatContext, ChatTextPolicyDecision> policy)
        {
            ArgumentNullException.ThrowIfNull(policy);
            Ensure(PublicChatPolicyAvailable);
            var events = (IPublicChatPolicyEvents)publicChat!;
            SubscribePolicy<PublicChatPolicyContext, ChatTextPolicyDecision>("before-public-chat", value =>
                TryCurrentPlayer(value.WorldId, value.PlayerId, value.SessionId, out var player)
                    ? policy(new(new PluginPlayer(player!, owner.Players, owner.Identity), ChatMessageKind.Public, value.Content, value.RecipientCount)) : default,
                callback => events.BeforePublicChat += callback,
                callback => events.BeforePublicChat -= callback,
                static _ => true,
                decision =>
                {
                    if (!decision.Rejected && decision.Replacement is { } replacement && !Messaging.ChatPipeline.IsValidReplacement(replacement))
                        throw new ArgumentException(GetText("Public chat replacement must be ordinary non-empty text of at most 1024 characters, without control characters."));
                });
        }

        /// <summary>Backs Players.OnReady. Without an account service, world entry is already the settled state.</summary>
        internal bool TryOnEntrySettled(Action<PluginPlayer> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            if (!AuthenticationAvailable) return false;
            Subscribe<PlayerSnapshot>("players.ready", entered =>
                {
                    if (entered.SessionId is { } session && TryCurrentPlayer(entered.WorldId, entered.Id, session, out var current))
                        handler(new PluginPlayer(current!, owner.Players, owner.Identity));
                },
                callback => authentication!.EntryAuthenticationSettled += callback,
                callback => authentication!.EntryAuthenticationSettled -= callback);
            return true;
        }

        private bool IsCurrentSession(WorldId world, PlayerId player, PlayerSessionId session) =>
            TryCurrentPlayer(world, player, session, out _);

        private bool TryCurrentPlayer(WorldId world, PlayerId id, PlayerSessionId session, out PlayerSnapshot? player)
        {
            player = null;
            if (world != worldId || players is null || !players.TryGet(id, out var current) || current is null ||
                current.WorldId != world || current.SessionId != session) return false;
            player = current;
            return true;
        }

        // Decisions must run inline at the existing command/chat boundary; they never wait for
        // the game-thread queue. A fault, retirement, or stale session leaves built-in policy intact.
        private void SubscribePolicy<T, TResult>(string operation, Func<T, TResult> policy,
            Action<Func<T, TResult>> attach, Action<Func<T, TResult>> detach, Func<T, bool> accept,
            Action<TResult>? validate = null) where TResult : struct
        {
            ArgumentNullException.ThrowIfNull(policy);
            Func<T, TResult>? activeHandler = value =>
            {
                TResult candidate = policy(value);
                validate?.Invoke(candidate);
                return candidate;
            };
            TResult Guarded(T value)
            {
                if (owner.stopping.IsCancellationRequested || !owner.executionGuard.AcceptsCallbacks || !accept(value)) return default;
                return Volatile.Read(ref activeHandler) is { } live ? owner.executionGuard.InvokePolicy(operation, live, value) : default;
            }
            owner.Subscribe(() => attach(Guarded), () =>
            {
                Interlocked.Exchange(ref activeHandler, null);
                detach(Guarded);
            });
        }

        private void Subscribe<T>(string operation, Action<T> handler, Action<Action<T>> attach,
            Action<Action<T>> detach, Func<T, bool>? accept = null)
        {
            ArgumentNullException.ThrowIfNull(handler);
            Action<T>? activeHandler = handler;
            void Guarded(T value)
            {
                if (owner.stopping.IsCancellationRequested || !owner.executionGuard.AcceptsCallbacks) return;
                // Always defer, including a publication from the game thread, so a plugin cannot
                // hold an account/command/native hook's stack while observing a completed operation.
                gameThread!.TryPost(operation, () =>
                {
                    if (!owner.stopping.IsCancellationRequested && Volatile.Read(ref activeHandler) is { } liveHandler &&
                        (accept is null || accept(value)))
                        owner.executionGuard.TryInvoke(operation, liveHandler, value);
                });
            }
            owner.Subscribe(() => attach(Guarded), () =>
            {
                Interlocked.Exchange(ref activeHandler, null);
                detach(Guarded);
            });
        }

        private static void Ensure(bool supported)
        {
            if (!supported) throw new NotSupportedException(GetText("This activity observation is unavailable in the current host."));
        }
    }
}
