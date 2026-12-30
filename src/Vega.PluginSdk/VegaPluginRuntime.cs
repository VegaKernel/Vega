using System.Runtime.CompilerServices;
using System.Collections.Frozen;
using Vega.Contracts.Modules;
using Vega.Contracts.Players;
using Vega.Contracts.Regions;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

internal sealed record VegaPluginRuntimeServices(
    WorldId WorldId,
    IWorldEnvironmentService? Environment,
    IWorldTileService? Tiles,
    IChestService? Chests,
    IWorldNpcService? Npcs,
    ISceneRuntime? Scenes,
    IPlayerInventoryService? Inventory,
    ISceneVisibilityRuntime? Visibility = null,
    IWorldSchematicService? Schematics = null,
    IWorldNpcActorService? NpcActors = null,
    IRegionService? Regions = null,
    IBossDamageHistory? BossDamage = null,
    IWorldMapColors? Map = null,
    IWorldBotService? Bots = null,
    Func<IWorldScenePresentation>? CreatePresentation = null,
    Func<WorldId, Span<WorldProjectileSnapshot>, int>? CopyProjectiles = null,
    Func<IRegionEnvironment>? CreateRegionEnvironment = null,
    IWorldEntityActions? EntityActions = null)
{
    public static VegaPluginRuntimeServices Empty { get; } = new(
        WorldId.Primary,
        null,
        null,
        null,
        null,
        null,
        null);
}

internal interface IPluginWorldContext : IVegaPluginContext, IHotModuleContext
{
    bool IsActive { get; }
    CancellationToken ActivationStopping { get; }
    string PluginName { get; }
    VegaPluginRuntimeServices WorldServices { get; }
    ValueTask<T> RunWorldOperation<TState, T>(TState state, Func<TState, CancellationToken, ValueTask<T>> operation, CancellationToken caller);
    ValueTask<T> RunWorldOperation<T>(Func<CancellationToken, ValueTask<T>> operation, CancellationToken caller) =>
        RunWorldOperation(operation, static (call, token) => call(token), caller);
}

internal static partial class VegaPluginRuntime
{
    internal static IPluginWorld CreateWorld(IPluginWorldContext context) => new PluginWorld(context);
    internal static IPluginPlayerInventory CreateInventory(IPluginWorldContext context) => new PluginPlayerInventory(context);

    private static string Actor(IPluginWorldContext context)
    {
        string directory = context.Configuration.Directory.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(directory);
        return string.IsNullOrWhiteSpace(name) ? "plugin" : name;
    }

    private sealed class PluginWorld(IPluginWorldContext context) : IPluginWorld
    {
        public IPluginWorldEvents Events => context.WorldEvents;
        public int CopyProjectiles(Span<WorldProjectileSnapshot> destination)
        {
            ObjectDisposedException.ThrowIf(!context.IsActive, context);
            var current = context.WorldServices;
            return current.CopyProjectiles?.Invoke(current.WorldId, destination)
                ?? throw new NotSupportedException("Projectile snapshots are unavailable in this host.");
        }

        private IWorldEntityActions Actions
        {
            get
            {
                ObjectDisposedException.ThrowIf(!context.IsActive, context);
                return context.WorldServices.EntityActions ?? throw new NotSupportedException("World entity actions unavailable.");
            }
        }
        public bool SpawnProjectile(int type, PlayerPosition position, WorldVelocity velocity, int damage, float knockback) =>
            Actions.SpawnProjectile(Current, type, position, velocity, damage, knockback);
        public bool DropItem(PlayerPosition position, int type, int stack, int prefix, Vega.Contracts.Items.CustomWorldItemStats? stats) =>
            Actions.DropItem(Current, position, type, stack, prefix, stats);
        public bool ResetSections(PluginPlayer player, SceneBounds area) => Actions.ResetSections(Current, player.Snapshot, area);

        public WorldId Current { get; } = context.WorldServices.WorldId;
        public IPluginWorldEnvironment Environment { get; } = new PluginEnvironment(context);
        public WorldMaterialCatalog Materials => context.WorldServices.Tiles?.Materials ?? WorldMaterialCatalog.Unavailable;
        public IPluginWorldTiles Tiles { get; } = new PluginTiles(context);
        public IPluginWorldMap Map { get; } = new PluginMap(context);
        public IPluginWorldChests Chests { get; } = new PluginChests(context);
        public IPluginWorldNpcs Npcs { get; } = new PluginNpcs(context);
        public IPluginWorldBots Bots { get; } = new PluginBots(context);
        public IPluginWorldScenes Scenes { get; } = new PluginScenes(context);
        public IPluginWorldSchematics Schematics { get; } = new PluginSchematics(context);
        public IPluginFakeProvider FakeProvider { get; } = new PluginFakeProvider(context);
        public IPluginRegions Regions { get; } = new PluginRegions(context);
    }

    private sealed class PluginMap(IPluginWorldContext context) : IPluginWorldMap
    {
        public ValueTask<WorldMapColorSnapshot?> CaptureAsync(SceneBounds bounds, CancellationToken cancellationToken = default)
        {
            var current = context.WorldServices;
            return current.Map is { } map
                ? context.RunWorldOperation((map, current.WorldId, bounds), static (s, token) => s.map.CaptureAsync(s.WorldId, s.bounds, token), cancellationToken)
                : ValueTask.FromResult<WorldMapColorSnapshot?>(null);
        }
    }

    private sealed class PluginScenes(IPluginWorldContext context) : IPluginWorldScenes
    {
        public IWorldScenePresentation CreatePresentation()
        {
            ObjectDisposedException.ThrowIf(!context.IsActive, context);
            var presentation = context.WorldServices.CreatePresentation?.Invoke()
                ?? throw new NotSupportedException("This host does not support per-player world appearances.");
            try { return context.Track(presentation); }
            catch { presentation.Dispose(); throw; }
        }

        public ISceneLease Create(string name)
        {
            ObjectDisposedException.ThrowIf(!context.IsActive, context);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            VegaPluginRuntimeServices current = context.WorldServices;
            if (current.Scenes is null)
            {
                throw new InvalidOperationException("Scene capability is unavailable in this Vega host.");
            }

            ISceneLease lease = current.Scenes.CreateScene(current.WorldId, name, Actor(context));
            try { return context.Track(lease); }
            catch { lease.Dispose(); throw; }
        }
    }

    private sealed class PluginPlayerInventory(IPluginWorldContext context) : IPluginPlayerInventory
    {
        public ValueTask<IInventoryPreview?> PreviewInventoryAsync(PlayerSnapshot viewer, IReadOnlyList<InventoryItemSnapshot> items,
            int currentLoadout, bool editable, CancellationToken cancellationToken)
        {
            var current = context.WorldServices;
            return viewer.SessionId is not null && viewer.WorldId == current.WorldId && current.Inventory is { } inventory
                ? context.RunWorldOperation((inventory, viewer, items, currentLoadout, editable, context.ActivationStopping),
                    static (s, token) => s.inventory.PreviewInventoryAsync(s.viewer, s.items, s.currentLoadout, s.editable,
                        s.ActivationStopping, token), cancellationToken)
                : ValueTask.FromResult<IInventoryPreview?>(null);
        }

        public ValueTask<InventoryMutationResult> RefillAsync(PlayerInventorySnapshot expected, bool all, CancellationToken cancellationToken)
        {
            var current = context.WorldServices;
            if (expected.SessionId is null || expected.WorldId != current.WorldId)
                return ValueTask.FromResult(new InventoryMutationResult(InventoryMutationStatus.RevisionConflict));
            return current.Inventory is { } inventory
                ? context.RunWorldOperation((inventory, expected, all),
                    static (s, token) => s.inventory.RefillAsync(s.expected, s.all, token), cancellationToken)
                : ValueTask.FromResult(new InventoryMutationResult(InventoryMutationStatus.DispatcherUnavailable,
                    ErrorCode: "inventory.unavailable"));
        }

        public ValueTask<PlayerInventorySnapshot?> CaptureAsync(
            PlayerId playerId,
            CancellationToken cancellationToken = default, InventoryScope scope = InventoryScope.Main) =>
            context.WorldServices.Inventory is { } inventory
                ? context.RunWorldOperation((inventory, playerId, scope), static (s, token) => s.inventory.CaptureAsync(s.playerId, token, s.scope), cancellationToken)
                : ValueTask.FromResult<PlayerInventorySnapshot?>(null);

        public ValueTask<PlayerInventorySnapshot?> CaptureAsync(PlayerSnapshot player, CancellationToken cancellationToken = default,
            InventoryScope scope = InventoryScope.Main)
        {
            ArgumentNullException.ThrowIfNull(player);
            var current = context.WorldServices;
            return player.SessionId is not null && player.WorldId == current.WorldId && current.Inventory is not null
                ? context.RunWorldOperation((current.Inventory, player, scope), static (s, token) => s.Inventory.CaptureAsync(s.player, token, s.scope), cancellationToken)
                : ValueTask.FromResult<PlayerInventorySnapshot?>(null);
        }

        public ValueTask<InventoryMutationResult> ReplaceSlotsAsync(
            PlayerInventorySnapshot expected,
            IReadOnlyList<InventorySlotReplacement> replacements,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(expected);
            ArgumentNullException.ThrowIfNull(replacements);
            var current = context.WorldServices;
            if (expected.SessionId is null || expected.WorldId != current.WorldId)
                return ValueTask.FromResult(new InventoryMutationResult(InventoryMutationStatus.RevisionConflict));
            return current.Inventory is { } inventory
                ? context.RunWorldOperation((inventory, expected, replacements),
                    static (s, token) => s.inventory.ReplaceSlotsAsync(s.expected, s.replacements, token), cancellationToken)
                : ValueTask.FromResult(new InventoryMutationResult(
                    InventoryMutationStatus.DispatcherUnavailable,
                    ErrorCode: "inventory.unavailable"));
        }
    }
}
