using static Vega.Contracts.Localization.VegaText;
using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using TerrariaRuntime;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Vega.Terraria.Worlds;

namespace Vega.Terraria.Hooking;

internal sealed class NativeChestPolicyHooks(
    TerrariaPlayerBoundary players,
    IChestInteractionPolicy policy,
    Func<PlayerSnapshot, WorldTilePosition, string, bool> canUseNearbyChest,
    Func<PlayerSnapshot, bool>? gameplayReady,
    IGameThreadDispatcher dispatcher,
    IOperationsLogger logger,
    WorldId worldId,
    bool sealDressers = false,
    IWorldGameplayEvents? events = null,
    bool authoritativeCharacters = false) : IDisposable
{
    private bool attached;
    private readonly SharedChestLoot shared = new(players, worldId, sealDressers);

    public void Attach()
    {
        if (attached)
        {
            return;
        }

        On.Terraria.WorldGen.Check3x2 += OnCheckFurniture;
        Hooks.NearbyChest.CanUse += OnNearbyChest;
        Hooks.MessageBuffer.GetData += OnReceiveData;
        if (events is not null)
        {
            players.Closed += shared.OnClosed;
            Hooks.Main.DedicatedTickCompleted += OnTickCompleted;
        }
        attached = true;
    }

    public void Dispose()
    {
        if (!attached)
        {
            return;
        }

        Hooks.MessageBuffer.GetData -= OnReceiveData;
        if (events is not null)
        {
            players.Closed -= shared.OnClosed;
            Hooks.Main.DedicatedTickCompleted -= OnTickCompleted;
        }
        Hooks.NearbyChest.CanUse -= OnNearbyChest;
        On.Terraria.WorldGen.Check3x2 -= OnCheckFurniture;
        attached = false;
    }

    private bool OnNearbyChest(int slot, global::Terraria.Chest chest, Hooks.NearbyChest.Operation operation)
    {
        if (events?.SharedChestLootEnabled == true) return false;
        if (!dispatcher.IsGameThread || !NativeGameplayReadinessHooks.IsFullyConnected(slot) ||
            !players.TryGet(new PlayerId(slot), out var player) || player is null || player.WorldId != worldId ||
            !players.TryGetSessionPlayer(player, out var live) || gameplayReady?.Invoke(player) == false ||
            !NativeContainerRegistry.TryResolveSlot(chest.index, out var registered) || !ReferenceEquals(chest, registered))
            return false;

        if (sealDressers && NativeContainerRegistry.IsDresser(chest.x, chest.y)) return false;

        // Quick Stack uses the native spatial search. Crafting supplies client-selected indices.
        if (operation == Hooks.NearbyChest.Operation.Craft &&
            Microsoft.Xna.Framework.Vector2.DistanceSquared(live.position, new(chest.x * 16 + 16, chest.y * 16 + 16)) > 600f * 600f)
            return false;

        string action = operation switch
        {
            Hooks.NearbyChest.Operation.Craft => "CraftFromChest",
            Hooks.NearbyChest.Operation.QuickStack => "QuickStack",
            Hooks.NearbyChest.Operation.SmartStack => "SmartStack",
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        return canUseNearbyChest(player, new(chest.x, chest.y), action) &&
            NativeContainerRegistry.TryResolveSlot(chest.index, out var current) && ReferenceEquals(current, chest);
    }

    private void OnTickCompleted(TimeSpan duration)
    {
        if (dispatcher.IsGameThread && shared.HasReaders && events?.SharedChestLootEnabled != true)
            shared.CloseAll();
    }

    private void OnCheckFurniture(On.Terraria.WorldGen.orig_Check3x2 orig, int x, int y, int type)
    {
        // The general native furniture-framing path does not make the same
        // occupied-container check as CheckChest. Preserve registered contents;
        // empty dressers and every other furniture type keep native behavior.
        if (dispatcher.IsGameThread && !global::Terraria.Main.gameMenu &&
            NativeContainerRegistry.PreserveDresser(x, y, type))
            return;
        orig(x, y, type);
    }

    private void OnReceiveData(object? sender, Hooks.MessageBuffer.GetDataEventArgs args)
    {
        if (args.Result == HookResult.Cancel) return;
        var kind = (PacketTypes)args.PacketId;
        if (events is not null && SharedChestLoot.Handles(kind) &&
            (events.SharedChestLootEnabled || dispatcher.IsGameThread && shared.HasReader(args.Instance.whoAmI)))
        {
            // Packet ownership, regions, item restrictions and tile policies run first.
            // Never let an invalid packet or failed reply fall through to a native write.
            args.Result = HookResult.Cancel;
            if (!dispatcher.IsGameThread || authoritativeCharacters || global::Terraria.Main.ServerSideCharacter ||
                !events.SharedChestLootEnabled) return;
            try { shared.Handle(args, kind, gameplayReady); }
            catch (Exception ex)
            {
                logger.Log(OperationsLogLevel.Warning, "chests", ServerText("Shared chest request failed."), ex);
            }
            return;
        }
        if (kind != PacketTypes.ChestItem &&
            !(sealDressers && kind is PacketTypes.ChestGetContents or PacketTypes.ChestOpen or PacketTypes.ChestName or PacketTypes.SyncChestSize))
            return;
        if (!MultiplicityPacketProcessing.TryParseInboundPayload(
                args.PacketId,
                args.Instance.readBuffer,
                args.ReadOffset,
                args.GetPayloadLength(),
                out PacketView packet))
        {
            return;
        }

        int chestId;
        try
        {
            if (kind == PacketTypes.ChestGetContents)
            {
                var click = packet.AsChestGetContentsView();
                if (!dispatcher.IsGameThread || NativeContainerRegistry.IsDresser(click.TileX, click.TileY))
                    args.Result = HookResult.Cancel;
                return;
            }
            // Unlike ChestOpen, a ChestName request with ID -1 resolves the container by position.
            if (kind == PacketTypes.ChestName)
            {
                var request = packet.AsChestNameView();
                if (request.ChestId == -1)
                {
                    if (!dispatcher.IsGameThread || NativeContainerRegistry.IsDresser(request.ChestX, request.ChestY))
                        args.Result = HookResult.Cancel;
                    return;
                }
                chestId = request.ChestId;
            }
            else
            {
                chestId = kind switch
                {
                    PacketTypes.ChestOpen => packet.AsChestOpenView().ChestId,
                    PacketTypes.SyncChestSize => packet.AsSyncChestSizeView().ChestId,
                    _ => packet.AsChestItemView().ChestId
                };
            }
        }
        catch (Exception)
        {
            return;
        }

        if (chestId < 0) return; // Closing a chest must remain possible.
        if (sealDressers && (!dispatcher.IsGameThread ||
            NativeContainerRegistry.TryResolveSlot(chestId, out var container) && NativeContainerRegistry.IsDresser(container.x, container.y)))
        {
            args.Result = HookResult.Cancel;
            return;
        }
        if (kind != PacketTypes.ChestItem || !players.TryGetChestPosition(chestId, out WorldTilePosition position) ||
            !NativeContainerRegistry.TryResolveSlot(chestId, out var observed))
        {
            return;
        }

        var identity = new ChestIdentity(worldId, position.X, position.Y);
        _ = dispatcher.TryPost("chest-policy.observe", () =>
        {
            if (NativeContainerRegistry.TryResolveSlot(chestId, out var current) && ReferenceEquals(current, observed))
                _ = ObserveSafeAsync(identity);
        });
    }

    private async Task ObserveSafeAsync(ChestIdentity identity)
    {
        try
        {
            await policy.ObserveAsync(identity).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Log(
                OperationsLogLevel.Warning,
                "chests",
                ServerText($"Chest policy failed for {identity}."),
                ex);
        }
    }
}
