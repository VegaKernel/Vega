using static Vega.Contracts.Localization.VegaText;
using System.Diagnostics.CodeAnalysis;
using Vega.Contracts.Messaging;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    private sealed class PluginPlayers(
        HotModuleRegistrationScope owner,
        IPlayerDirectory? directory,
        IPlayerMessenger? messenger,
        IPlayerOperations? operations,
        IPlayerSessionLifecycle? lifecycle, WorldId? worldId) : IPluginPlayers
    {
        public IReadOnlyList<PlayerSnapshot> Snapshots => owner.executionGuard.AcceptsCallbacks && directory is not null ? directory.SnapshotOnlinePlayers() : [];
        public IPluginPlayerEvents Events => owner.WorldEvents;
        public IpMetadata? LookupGeoIp(PlayerSnapshot player) => owner.geoIp.LookupPlayer(player);
        public string? LookupIpAddress(PlayerSnapshot player)
        {
            if (!owner.executionGuard.AcceptsCallbacks) return null;
            string? result = null;
            owner.executionGuard.TryInvoke("players.ip-address", () =>
            {
                var address = CurrentPlayerIpAddress(directory, worldId, player);
                if (address is not null && CurrentPlayerIpAddress(directory, worldId, player) == address)
                    result = address;
            });
            return owner.executionGuard.AcceptsCallbacks ? result : null;
        }
        public IPluginPlayerInventory Inventory { get; } = VegaPluginRuntime.CreateInventory(owner);
        public IPluginPlayerActions Actions { get; } = new PluginPlayerActions(owner, directory, worldId, operations);

        private readonly object onlineSync = new();
        private IReadOnlyList<PlayerSnapshot>? cachedSource;
        private IReadOnlyList<PluginPlayer> cachedPlayers = [];
        private PluginPlayer Wrap(PlayerSnapshot snapshot) => new(snapshot, this, owner.Identity);

        public IReadOnlyList<PluginPlayer> Online
        {
            get
            {
                var source = Snapshots;
                if (source.Count == 0) return [];
                lock (onlineSync)
                {
                    if (!ReferenceEquals(source, cachedSource))
                    {
                        cachedPlayers = Array.AsReadOnly(source.Select(Wrap).ToArray());
                        cachedSource = source;
                    }
                    return cachedPlayers;
                }
            }
        }
        public bool TryGet(PlayerId id, [NotNullWhen(true)] out PluginPlayer? player)
        {
            player = TryGetSnapshot(id, out var snapshot) ? Wrap(snapshot) : null;
            return player is not null;
        }

        public bool TryFindExact(string name, [NotNullWhen(true)] out PluginPlayer? player)
        {
            player = TryFindSnapshot(name, out var snapshot) ? Wrap(snapshot) : null;
            return player is not null;
        }

        public IReadOnlyList<PluginPlayer> FindByNameOrSlot(string search)
        {
            ArgumentNullException.ThrowIfNull(search);
            if (!owner.executionGuard.AcceptsCallbacks || directory is null || worldId is not { } world) return [];
            var matches = PlayerTargetLookup.FindByNameOrSlot(directory, world, search);
            if (matches.Count == 0) return [];
            var result = new List<PluginPlayer>(matches.Count);
            for (int i = 0; i < matches.Count; i++)
                if (matches[i].SessionId is { } session && session != default) result.Add(Wrap(matches[i]));
            return result;
        }

        public bool TryGetSnapshot(PlayerId id, [NotNullWhen(true)] out PlayerSnapshot? player)
        {
            if (owner.executionGuard.AcceptsCallbacks && directory is not null)
            {
                return directory.TryGet(id, out player) && player is not null;
            }

            player = null;
            return false;
        }

        private bool TryFindSnapshot(string name, [NotNullWhen(true)] out PlayerSnapshot? player)
        {
            ArgumentNullException.ThrowIfNull(name);
            if (owner.executionGuard.AcceptsCallbacks && directory is not null)
            {
                return directory.TryFindExact(name, out player) && player is not null;
            }

            player = null;
            return false;
        }

        public void SendMessage(PlayerSnapshot player, string message, ChatColor? color = null)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(message);
            owner.TrackTask(() => ObserveMessageAsync(SendMessageAsync(player, message, color, owner.stopping)));
        }

        public void SendMessage(PlayerSnapshot player, MessageDescriptor message, ChatColor? color = null)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(message);
            owner.TrackTask(() => ObserveMessageAsync(SendMessageAsync(player, message, color, owner.stopping)));
        }

        public ValueTask<PlayerOperationResult> SendMessageAsync(PlayerSnapshot player, string message, ChatColor? color = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(message);
            return RunExactAsync(player, messenger?.SupportsSessionBoundMessages == true,
                token => SendRenderedAsync(player, message, color, token), cancellationToken);
        }

        public ValueTask<PlayerOperationResult> SendMessageAsync(PlayerSnapshot player, MessageDescriptor message, ChatColor? color = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(message);
            return RunExactAsync(player, messenger?.SupportsSessionBoundMessages == true,
                token => owner.Localization.Format(player, message) is { } text
                    ? SendRenderedAsync(player, text, color ?? ChatColor.ForSeverity(message.Severity), token)
                    : ValueTask.FromResult(PlayerOperationResult.DispatcherUnavailable()), cancellationToken);
        }

        private ValueTask<PlayerOperationResult> SendRenderedAsync(PlayerSnapshot player, string message, ChatColor? color,
            CancellationToken token) => color is { } rgb
            ? messenger!.SendChatMessageAsync(player, message, rgb, token)
            : messenger!.SendMessageAsync(player, message, token);

        public ValueTask<PlayerOperationResult> SetStatusTextAsync(PlayerSnapshot player, string text, bool shadows = true,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(text);
            return RunExactAsync(player, operations is IPlayerStatusText,
                token => ((IPlayerStatusText)operations!).SetStatusTextAsync(player, text, shadows, token), cancellationToken);
        }

        public ValueTask<PlayerOperationResult> SetStatusTextAsync(PlayerSnapshot player, MessageDescriptor text, bool shadows = true,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(text);
            return RunExactAsync(player, operations is IPlayerStatusText, token =>
                owner.Localization.Format(player, text) is { } rendered
                    ? ((IPlayerStatusText)operations!).SetStatusTextAsync(player, rendered, shadows, token)
                    : ValueTask.FromResult(PlayerOperationResult.DispatcherUnavailable()), cancellationToken);
        }

        public void ShowCombatText(PlayerSnapshot recipient, string text, PlayerSnapshot subject, ChatColor color) =>
            owner.TrackTask(() => ObserveMessageAsync(ShowCombatTextAsync(recipient, text, subject, color, owner.stopping), skipHidden: true));

        public ValueTask<PlayerOperationResult> ShowCombatTextAsync(PlayerSnapshot recipient, string text, PlayerSnapshot subject,
            ChatColor color, CancellationToken cancellationToken = default)
        {
            var visibility = ((IPluginWorldContext)owner).WorldServices.Visibility;
            return RunExactAsync(recipient, operations is IPlayerVisualOperations && visibility is not null,
                token => ((IPlayerVisualOperations)operations!).ShowCombatTextAsync(recipient, text, subject, color, visibility!, token), cancellationToken);
        }

        private async Task ObserveMessageAsync(ValueTask<PlayerOperationResult> send, bool skipHidden = false)
        {
            try
            {
                PlayerOperationResult result = await send.ConfigureAwait(false);
                if (!result.IsSuccess && !(skipHidden && result.Status == PlayerOperationStatus.PlayerNotFound))
                {
                    owner.logger.Log(OperationsLogLevel.Warning, owner.logSource,
                        ServerText($"Player message was not applied: {result.ErrorCode ?? result.Status.ToString()}."));
                }
            }
            catch (OperationCanceledException) when (owner.stopping.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                owner.logger.Log(OperationsLogLevel.Error, owner.logSource,
                    ServerText("Player message failed."), ex);
            }
        }

        public ValueTask<PlayerOperationResult> KickAsync(PlayerSnapshot player, string reason, CancellationToken cancellationToken = default) =>
            RunExactAsync(player, operations?.SupportsSessionBoundKicks == true, token => operations!.KickAsync(player, reason, token), cancellationToken);

        public ValueTask<PlayerOperationResult> TeleportAsync(PlayerSnapshot player, PlayerPosition destination, CancellationToken cancellationToken = default) =>
            RunExactAsync(player, operations is IPlayerNavigation, token => ((IPlayerNavigation)operations!).ToPositionAsync(player, destination, token), cancellationToken);

        public ValueTask<PlayerOperationResult> EnterSceneAsync(PlayerSnapshot player, Vega.Contracts.Scenes.ISandboxScene room,
            PlayerPosition spawn, CancellationToken cancellationToken)
        {
            if (operations is not IPlayerNavigation navigation || owner.worldServices.Visibility is not Vega.Core.Scenes.SceneVisibilityRuntime scenes)
                return ValueTask.FromResult(PlayerOperationResult.DispatcherUnavailable());
            return RunExactAsync(player, true, token => scenes.EnterAsync(room, owner.ActivationId, player, spawn, navigation, token),
                cancellationToken);
        }

        public ValueTask<PlayerOperationResult> RedirectToDimensionAsync(PlayerSnapshot player, string serverName, CancellationToken cancellationToken) =>
            RunExactAsync(player, operations is not null, token => operations!.RedirectToDimensionAsync(player, serverName, token), cancellationToken);

        public async ValueTask<(PlayerOperationResult Result, PlayerGhostMode Mode)> SetGhostModeAsync(PlayerSnapshot player,
            bool? enabled, bool allowNative, CancellationToken cancellationToken)
        {
            if (operations is not IPlayerGhostAppearance effects) return (PlayerOperationResult.DispatcherUnavailable(), PlayerGhostMode.Off);
            var next = PlayerGhostMode.Off;
            var result = await RunExactAsync(player, true, async token =>
            {
                var applied = await effects.SetGhostModeAsync(player, enabled, allowNative, owner.stopping, token).ConfigureAwait(false);
                next = applied.Mode;
                return applied.Result;
            }, cancellationToken).ConfigureAwait(false);
            return (result, next);
        }

        private async ValueTask<PlayerOperationResult> RunExactAsync(PlayerSnapshot player, bool supported,
            Func<CancellationToken, ValueTask<PlayerOperationResult>> operation, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (!supported) return PlayerOperationResult.DispatcherUnavailable();
            if (player.SessionId is not { } session || (worldId is { } hosted && player.WorldId != hosted) ||
                directory is null || !directory.TryGet(player.Id, out var current) || current is null || current.SessionId != session || current.WorldId != player.WorldId)
                return PlayerOperationResult.NotFound();
            return await RunAsync(operation, token).ConfigureAwait(false);
        }

        private async ValueTask<PlayerOperationResult> RunAsync(Func<CancellationToken, ValueTask<PlayerOperationResult>> operation, CancellationToken token)
        {
            try { return await owner.work.RunTrackedOperationAsync(operation, token, offload: false, discardAfterRetirement: false).ConfigureAwait(false); }
            catch (OperationCanceledException) { return PlayerOperationResult.Cancelled(); }
            catch (PluginScopeBusyException) { return PlayerOperationResult.DispatcherUnavailable(); }
        }

        public void OnJoined(Action<PlayerSessionOpened> handler)
        {
            SynchronousCallback.Validate(handler);
            if (lifecycle is null)
            {
                return;
            }

            Action<PlayerSessionOpened> guarded = opened =>
                owner.executionGuard.TryInvoke("players.joined", handler, opened);
            owner.Subscribe(() => lifecycle.Opened += guarded, () => lifecycle.Opened -= guarded);
        }

        public void OnLeft(Action<PlayerSessionClosed> handler)
        {
            SynchronousCallback.Validate(handler);
            if (lifecycle is null)
            {
                return;
            }

            Action<PlayerSessionClosed> guarded = closed =>
                owner.executionGuard.TryInvoke("players.left", handler, closed);
            owner.Subscribe(() => lifecycle.Closed += guarded, () => lifecycle.Closed -= guarded);
        }

        public void OnEnteredWorld(Action<PluginPlayer> handler)
        {
            SynchronousCallback.Validate(handler);
            if (lifecycle is not IPlayerSessionEnteredWorld entering) return;
            Action<PlayerSnapshot> guarded = player => owner.executionGuard.TryInvoke("players.entered-world", handler, Wrap(player));
            owner.Subscribe(() => entering.EnteredWorld += guarded, () => entering.EnteredWorld -= guarded);
        }

        public void OnEnteredWorldAsync(Func<PluginPlayer, CancellationToken, ValueTask> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            OnEnteredWorld(player =>
            {
                if (!owner.Tasks.TryRunIo(token => handler(player, token), name: "players.entered-world"))
                    owner.logger.Log(OperationsLogLevel.Warning, owner.logSource, GetText("Async player entry notification was not admitted."));
            });
        }

        public void OnClosing(Action<PlayerSessionClosed> handler)
        {
            SynchronousCallback.Validate(handler);
            if (lifecycle is not IPlayerSessionClosing closing) return;
            Action<PlayerSessionClosed> guarded = player => owner.executionGuard.TryInvoke("players.closing", handler, player);
            owner.Subscribe(() => closing.Closing += guarded, () => closing.Closing -= guarded);
        }
    }
}
