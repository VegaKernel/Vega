using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Items;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    private sealed class PluginPlayerActions(HotModuleRegistrationScope owner, IPlayerDirectory? directory,
        WorldId? worldId, IPlayerOperations? operations) : IPluginPlayerActions, IPluginCustomItems
    {
        private readonly IPlayerVitalOperations? vitals = operations as IPlayerVitalOperations;
        private readonly IPlayerItemDelivery? items = operations as IPlayerItemDelivery;
        private readonly IPlayerTileRefresh? tileRefresh = operations as IPlayerTileRefresh;
        private readonly Dictionary<string, CustomItemRecipe> recipes = new(StringComparer.OrdinalIgnoreCase);
        public bool VitalsAvailable => directory is not null && vitals is not null;
        public bool ItemDeliveryAvailable => directory is not null && items is not null;
        public bool TileRefreshAvailable => directory is not null && tileRefresh is not null;
        public IPluginCustomItems CustomItems => this;
        bool IPluginCustomItems.IsAvailable => ItemDeliveryAvailable && owner.executionGuard.AcceptsCallbacks && !owner.stopping.IsCancellationRequested;
        bool IPluginCustomItems.SupportsWorldItemStats => ItemDeliveryAvailable && items is IPlayerCustomWorldItemDelivery &&
            owner.executionGuard.AcceptsCallbacks && !owner.stopping.IsCancellationRequested;
        IPluginCustomItemInstances IPluginCustomItems.Instances => owner.itemInstances;

        void IPluginCustomItems.Register(CustomItemRecipe recipe)
        {
            ArgumentNullException.ThrowIfNull(recipe);
            if (!ValidItemRecipe(recipe))
                throw new ArgumentException(GetText("A valid named native item recipe is required."), nameof(recipe));
            recipe = recipe with { Name = recipe.Name.Trim() };
            lock (owner.sync)
            {
                ObjectDisposedException.ThrowIf(owner.disposed || owner.stopping.IsCancellationRequested || !owner.executionGuard.AcceptsCallbacks, owner);
                if (!ItemDeliveryAvailable) throw new NotSupportedException(GetText("Item delivery is unavailable in this host."));
                if (recipe.WorldStats is not null && items is not IPlayerCustomWorldItemDelivery)
                    throw new NotSupportedException(GetText("Native world-item stats are unavailable in this host."));
                if (recipes.Count == 0) owner.RegisterCleanup(() => { lock (owner.sync) recipes.Clear(); });
                if (!recipes.TryAdd(recipe.Name, recipe)) throw new ArgumentException(GetText("An item recipe by this name is already registered in this activation."), nameof(recipe));
            }
        }

        IReadOnlyList<CustomItemRecipe> IPluginCustomItems.Snapshot()
        {
            lock (owner.sync)
                return owner.disposed || owner.stopping.IsCancellationRequested || !owner.executionGuard.AcceptsCallbacks ? [] :
                    Array.AsReadOnly(recipes.Values.OrderBy(static recipe => recipe.Name, StringComparer.OrdinalIgnoreCase).ToArray());
        }

        ValueTask<PlayerOperationResult> IPluginCustomItems.GiveAsync(PlayerSnapshot player, string name, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(player);
            CustomItemRecipe? recipe;
            lock (owner.sync)
            {
                if (owner.disposed || owner.stopping.IsCancellationRequested || !owner.executionGuard.AcceptsCallbacks || cancellationToken.IsCancellationRequested)
                    return ValueTask.FromResult(PlayerOperationResult.Cancelled());
                if (!ItemDeliveryAvailable) return ValueTask.FromResult(PlayerOperationResult.DispatcherUnavailable());
                if (string.IsNullOrWhiteSpace(name) || !recipes.TryGetValue(name.Trim(), out recipe))
                    return ValueTask.FromResult(PlayerOperationResult.Failed("custom_item.recipe_not_found"));
            }
            if (recipe.WorldStats is { } stats)
                return InvokeAsync(player, items is IPlayerCustomWorldItemDelivery,
                    token => ((IPlayerCustomWorldItemDelivery)items!).GiveWorldItemAsync(player, recipe.ItemType, recipe.Stack, recipe.Prefix, stats, token), cancellationToken);
            return GiveAsync(player, recipe.ItemType.ToString(System.Globalization.CultureInfo.InvariantCulture), recipe.Stack,
                recipe.Prefix, cancellationToken);
        }

        public ValueTask<PlayerOperationResult> TogglePvpAsync(PlayerSnapshot player, CancellationToken cancellationToken) =>
            InvokeAsync(player, directory is not null && operations is IPlayerPvpOperations,
                token => ((IPlayerPvpOperations)operations!).TogglePvpAsync(player, token), cancellationToken);
        public ValueTask<PlayerOperationResult> SetPvpAsync(PlayerSnapshot player, bool enabled, CancellationToken cancellationToken) =>
            InvokeAsync(player, directory is not null && operations is IPlayerPvpOperations,
                token => ((IPlayerPvpOperations)operations!).SetPvpAsync(player, enabled, token), cancellationToken);
        public ValueTask<PlayerOperationResult> HealAsync(PlayerSnapshot player, int amount, CancellationToken cancellationToken = default) =>
            InvokeAsync(player, VitalsAvailable, token => vitals!.HealAsync(player, amount, token), cancellationToken);
        public ValueTask<PlayerOperationResult> BuffAsync(PlayerSnapshot player, string buff, int seconds, CancellationToken cancellationToken = default) =>
            InvokeAsync(player, VitalsAvailable, token => vitals!.BuffAsync(player, buff, seconds, token), cancellationToken);
        public ValueTask<PlayerOperationResult> KillAsync(PlayerSnapshot player, CancellationToken cancellationToken = default) =>
            InvokeAsync(player, VitalsAvailable, token => vitals!.KillAsync(player, token), cancellationToken);
        public ValueTask<PlayerOperationResult> SlapAsync(PlayerSnapshot player, int damage, CancellationToken cancellationToken = default) =>
            InvokeAsync(player, VitalsAvailable, token => vitals!.SlapAsync(player, damage, token), cancellationToken);
        public ValueTask<PlayerOperationResult> RespawnAsync(PlayerSnapshot player, CancellationToken cancellationToken = default) =>
            InvokeAsync(player, VitalsAvailable, token => vitals!.RespawnAsync(player, token), cancellationToken);
        public ValueTask<PlayerOperationResult> RefreshTileAsync(PlayerSnapshot player, int x, int y, CancellationToken cancellationToken = default) =>
            InvokeAsync(player, TileRefreshAvailable, token => tileRefresh!.RefreshTileAsync(player, x, y, token), cancellationToken);
        public ValueTask<PlayerOperationResult> GiveAsync(PlayerSnapshot player, string item, int stack = 1, int prefix = 0,
            CancellationToken cancellationToken = default) =>
            InvokeAsync(player, ItemDeliveryAvailable, token => items!.GiveAsync(player, item, stack, prefix, token), cancellationToken);

        private async ValueTask<PlayerOperationResult> InvokeAsync(PlayerSnapshot player, bool supported,
            Func<CancellationToken, ValueTask<PlayerOperationResult>> action, CancellationToken callerToken)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (!owner.executionGuard.AcceptsCallbacks || callerToken.IsCancellationRequested)
                return PlayerOperationResult.Cancelled();
            if (!supported) return PlayerOperationResult.DispatcherUnavailable();
            if (player.SessionId is not { } session || (worldId is { } hosted && player.WorldId != hosted) ||
                !directory!.TryGet(player.Id, out var current) || current is null ||
                current.SessionId != session || current.WorldId != player.WorldId)
                return PlayerOperationResult.NotFound();

            try
            {
                return await owner.work.RunTrackedOperationAsync(action, callerToken, offload: false,
                    discardAfterRetirement: false).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return PlayerOperationResult.Cancelled(); }
            catch (PluginScopeBusyException) { return PlayerOperationResult.DispatcherUnavailable(); }
            catch (Exception ex)
            {
                try { owner.logger.Log(OperationsLogLevel.Error, owner.logSource, ServerText("Player action failed."), ex); }
                catch (Exception) { /* Diagnostics must not change the operation result. */ }
                return PlayerOperationResult.Failed("player.action_failed");
            }
        }
    }
}
