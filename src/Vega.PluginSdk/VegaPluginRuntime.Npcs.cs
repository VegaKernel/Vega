using System.Runtime.CompilerServices;
using System.Collections.Frozen;
using Vega.Contracts.Modules;
using Vega.Contracts.Players;
using Vega.Contracts.Regions;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

internal static partial class VegaPluginRuntime
{
    private sealed class PluginNpcs(IPluginWorldContext context) : IPluginWorldNpcs, IDisposable
    {
        public IPluginNpcEvents Events => context.WorldEvents;

        private IPluginWorldContext Context => context;
        private readonly object actorSync = new();
        private readonly HashSet<OwnedActor> actors = [];
        private bool tracked;
        private bool disposed;

        public ValueTask<IReadOnlyList<NpcTypeDefinition>> FindTypesAsync(string query, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(query);
            return context.WorldServices.Npcs is IWorldNpcCatalog catalog
                ? context.RunWorldOperation((catalog, query), static (state, token) => state.catalog.FindTypesAsync(state.query, token), cancellationToken)
                : ValueTask.FromResult<IReadOnlyList<NpcTypeDefinition>>([]);
        }

        public ValueTask<BossDamageHistorySnapshot?> GetBossDamageHistoryAsync(CancellationToken cancellationToken = default)
        {
            var current = context.WorldServices;
            return current.BossDamage is { } history
                ? context.RunWorldOperation((history, current.WorldId), static (state, token) => state.history.RecentAsync(state.WorldId, token), cancellationToken)
                : ValueTask.FromResult<BossDamageHistorySnapshot?>(null);
        }

        public async ValueTask<PluginNpcActorResult> CreateActorAsync(NpcActorDefinition definition, PlayerPosition position,
            CancellationToken cancellationToken = default)
        {
            VegaPluginRuntimeServices current = context.WorldServices;
            if (current.NpcActors is null)
                return new(NpcOperationStatus.DispatcherUnavailable, ErrorCode: "npc.actors_unavailable");
            ArgumentNullException.ThrowIfNull(definition);
            var ownedDefinition = definition with { OwnerPlugin = context.PluginName };
            var result = await context.RunWorldOperation(bound => current.NpcActors.CreateAsync(current.WorldId, ownedDefinition, position, bound), cancellationToken).ConfigureAwait(false);
            if (result.Actor is { } actor)
            {
                try
                {
                    lock (actorSync)
                    {
                        ObjectDisposedException.ThrowIf(disposed, this);
                        // One aggregate registration per plugin, not one retained registration per retired NPC.
                        if (!tracked) { context.Track(this); tracked = true; }
                        actors.RemoveWhere(static lease => lease.IsRetired);
                        var lease = new OwnedActor(this, actor);
                        actors.Add(lease);
                        return new(result.Status, lease, result.ErrorCode);
                    }
                }
                catch { actor.Dispose(); throw; }
            }
            return new(result.Status, ErrorCode: result.ErrorCode);
        }

        public void Dispose()
        {
            OwnedActor[] owned;
            lock (actorSync)
            {
                if (disposed) return;
                disposed = true;
                owned = actors.ToArray();
                actors.Clear();
            }
            foreach (var actor in owned) actor.Dispose();
        }

        private sealed class OwnedActor(PluginNpcs owner, INpcActor actor) : IPluginNpcActor
        {
            private INpcActor? inner = actor;
            public NpcActorId Id { get; } = actor.Id;
            private INpcActor? Current => owner.Context.IsActive ? Volatile.Read(ref inner) : null;
            public bool IsRetired => Current?.IsRetired != false;
            private ValueTask<T> Run<T>(Func<INpcActor, CancellationToken, ValueTask<T>> action, CancellationToken token, T unavailable) =>
                Current is { } live ? owner.Context.RunWorldOperation(bound => action(live, bound), token) : ValueTask.FromResult(unavailable);


            public ValueTask<NpcActorSnapshot?> CaptureAsync(CancellationToken cancellationToken = default) =>
                Run((live, bound) => live.CaptureAsync(bound), cancellationToken, null);
            public ValueTask<bool> RenameAsync(string name, CancellationToken cancellationToken = default) =>
                Run((live, bound) => live.RenameAsync(name, bound), cancellationToken, false);
            public ValueTask<bool> TeleportAsync(PlayerPosition position, CancellationToken cancellationToken = default) =>
                Run((live, bound) => live.TeleportAsync(position, bound), cancellationToken, false);
            public ValueTask<bool> SetIntentAsync(NpcActorIntent intent, CancellationToken cancellationToken = default) =>
                Run((live, bound) => live.SetIntentAsync(intent, bound), cancellationToken, false);
            public ValueTask<bool> SetShopAsync(NpcShopCatalog? shop, CancellationToken cancellationToken = default) =>
                Run((live, bound) => live.SetShopAsync(shop, bound), cancellationToken, false);
            public ValueTask<NpcShopPresentationStatus> PresentShopAsync(PluginPlayer player, CancellationToken cancellationToken = default) =>
                Run((live, bound) => live.PresentShopAsync(player.Snapshot, bound), cancellationToken, NpcShopPresentationStatus.ActorGone);
            public ValueTask<NpcShopPurchaseResult> PurchaseAsync(PluginPlayer player, string offerId, long expectedShopRevision, CancellationToken cancellationToken = default) =>
                Run((live, bound) => live.PurchaseAsync(player.Snapshot, offerId, expectedShopRevision, bound), cancellationToken, new NpcShopPurchaseResult(NpcShopPurchaseStatus.ActorGone));
            public ValueTask<NpcShopPurchaseResult> PurchaseCurrencyAsync(PluginPlayer player, string offerId, long expectedShopRevision,
                Guid operationId, CancellationToken cancellationToken = default) => Run((live, bound) => live.PurchaseCurrencyAsync(player.Snapshot, offerId,
                    expectedShopRevision, operationId, bound), cancellationToken, new NpcShopPurchaseResult(NpcShopPurchaseStatus.ActorGone));
            public ValueTask<bool> SetDialogueAsync(NpcDialogueDefinition? dialogue, CancellationToken cancellationToken = default) =>
                Run((live, bound) => live.SetDialogueAsync(dialogue, bound), cancellationToken, false);
            public ValueTask<NpcDialogueResult> BeginDialogueAsync(PluginPlayer player, CancellationToken cancellationToken = default) =>
                Run((live, bound) => live.BeginDialogueAsync(player.Snapshot, bound), cancellationToken, new NpcDialogueResult(NpcDialogueStatus.ActorGone));
            public ValueTask<NpcDialogueResult> ChooseDialogueAsync(PluginPlayer player, long expectedViewRevision, string choiceId, CancellationToken cancellationToken = default) =>
                Run((live, bound) => live.ChooseDialogueAsync(player.Snapshot, expectedViewRevision, choiceId, bound), cancellationToken, new NpcDialogueResult(NpcDialogueStatus.ActorGone));
            public ValueTask<bool> SetQuestsAsync(NpcQuestCatalog? quests, CancellationToken cancellationToken = default) =>
                Run((live, bound) => live.SetQuestsAsync(quests, bound), cancellationToken, false);
            public ValueTask<IReadOnlyList<NpcQuestView>> GetQuestsAsync(PluginPlayer player, CancellationToken cancellationToken = default) =>
                Run((live, bound) => live.GetQuestsAsync(player.Snapshot, bound), cancellationToken, []);
            public ValueTask<NpcQuestResult> AcceptQuestAsync(PluginPlayer player, string questId, long expectedCatalogRevision, CancellationToken cancellationToken = default) =>
                Run((live, bound) => live.AcceptQuestAsync(player.Snapshot, questId, expectedCatalogRevision, bound), cancellationToken, new NpcQuestResult(NpcQuestStatus.ActorGone));
            public ValueTask<NpcQuestResult> TurnInQuestAsync(PluginPlayer player, string questId, long expectedCatalogRevision, CancellationToken cancellationToken = default) =>
                Run((live, bound) => live.TurnInQuestAsync(player.Snapshot, questId, expectedCatalogRevision, bound), cancellationToken, new NpcQuestResult(NpcQuestStatus.ActorGone));
            public ValueTask<NpcEconomyBalanceResult> GetCurrencyBalanceAsync(PluginPlayer player, string currencyId, CancellationToken cancellationToken = default) =>
                Run((live, bound) => live.GetCurrencyBalanceAsync(player.Snapshot, currencyId, bound), cancellationToken, new NpcEconomyBalanceResult(NpcEconomyStatus.Unavailable));
            public ValueTask<NpcEconomyBalanceResult> CreditCurrencyAsync(PluginPlayer player, NpcEconomyPrice amount, Guid operationId,
                CancellationToken cancellationToken = default) => Run((live, bound) => live.CreditCurrencyAsync(player.Snapshot, amount, operationId, bound), cancellationToken, new NpcEconomyBalanceResult(NpcEconomyStatus.Unavailable));
            public void Dispose()
            {
                INpcActor? current = Interlocked.Exchange(ref inner, null);
                if (current is null) return;
                lock (owner.actorSync) owner.actors.Remove(this);
                current.Dispose();
            }
        }

        public ValueTask<IReadOnlyList<NpcSnapshot>> SnapshotAsync(CancellationToken cancellationToken = default)
        {
            VegaPluginRuntimeServices current = context.WorldServices;
            return current.Npcs is { } npcs
                ? context.RunWorldOperation(bound => npcs.SnapshotAsync(current.WorldId, bound), cancellationToken) :
                ValueTask.FromResult<IReadOnlyList<NpcSnapshot>>([]);
        }

        public ValueTask<NpcSnapshot?> CaptureAsync(
            NpcHandle handle,
            CancellationToken cancellationToken = default)
        {
            VegaPluginRuntimeServices current = context.WorldServices;
            if (handle.WorldId != current.WorldId)
            {
                return ValueTask.FromResult<NpcSnapshot?>(null);
            }

            return current.Npcs is { } npcs
                ? context.RunWorldOperation(bound => npcs.CaptureAsync(handle, bound), cancellationToken) :
                ValueTask.FromResult<NpcSnapshot?>(null);
        }

        public ValueTask<NpcOperationResult> SpawnAsync(
            int type,
            PlayerPosition position,
            PluginPlayer? target = null,
            CancellationToken cancellationToken = default) => SpawnCore(type, position, target, null, cancellationToken);

        public ValueTask<NpcOperationResult> SpawnAsync(
            int type,
            PlayerPosition position,
            NpcSpawnStats stats,
            CancellationToken cancellationToken = default) => SpawnCore(type, position, null, stats, cancellationToken);

        private ValueTask<NpcOperationResult> SpawnCore(int type, PlayerPosition position, PluginPlayer? target,
            NpcSpawnStats? stats, CancellationToken cancellationToken)
        {
            VegaPluginRuntimeServices current = context.WorldServices;
            if (target is not null && (target.SessionId is null || target.WorldId != current.WorldId))
                return ValueTask.FromResult(new NpcOperationResult(NpcOperationStatus.Invalid, ErrorCode: "npc.target_unavailable"));
            return current.Npcs is { } npcs
                ? context.RunWorldOperation(bound => npcs.SpawnAsync(
                new NpcSpawnRequest(current.WorldId, type, position, Actor(context)) { TargetPlayer = target?.Snapshot, Stats = stats },
                bound), cancellationToken) : Unavailable();
        }

        public ValueTask<NpcOperationResult> TeleportAsync(
            NpcHandle expected,
            PlayerPosition position,
            CancellationToken cancellationToken = default)
        {
            VegaPluginRuntimeServices current = context.WorldServices;
            if (expected.WorldId != current.WorldId)
            {
                return ValueTask.FromResult(new NpcOperationResult(
                    NpcOperationStatus.Invalid,
                    ErrorCode: "npc.wrong_world"));
            }

            return current.Npcs is { } npcs
                ? context.RunWorldOperation(bound => npcs.TeleportAsync(
                new NpcTeleportRequest(expected, position, Actor(context)),
                bound), cancellationToken) : Unavailable();
        }

        public ValueTask<NpcOperationResult> DespawnAsync(
            NpcHandle expected,
            CancellationToken cancellationToken = default)
        {
            VegaPluginRuntimeServices current = context.WorldServices;
            if (expected.WorldId != current.WorldId)
            {
                return ValueTask.FromResult(new NpcOperationResult(
                    NpcOperationStatus.Invalid,
                    ErrorCode: "npc.wrong_world"));
            }

            return current.Npcs is { } npcs
                ? context.RunWorldOperation(bound => npcs.DespawnAsync(
                new NpcDespawnRequest(expected, Actor(context)),
                bound), cancellationToken) : Unavailable();
        }

        private static ValueTask<NpcOperationResult> Unavailable() => ValueTask.FromResult(
            new NpcOperationResult(
                NpcOperationStatus.DispatcherUnavailable,
                ErrorCode: "npc.unavailable"));
    }
}
