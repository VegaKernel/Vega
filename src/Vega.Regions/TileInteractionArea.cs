using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Vega.Contracts.Worlds;

namespace Vega.Regions;

internal readonly record struct TileInteractionArea(WorldTilePosition Start, WorldTilePosition End, TileInteractionAccess Access)
{
    private static TileInteractionArea At(WorldTilePosition tile, TileInteractionAccess access) => new(tile, tile, access);

    internal static TileInteractionArea? FromPacket(PacketView packet, IWorldInteractionState? world)
    {
        switch (packet.PacketType)
        {
            case PacketTypes.TileSendSquare:
                var square = packet.AsTileSendSquareView();
                return new(new(square.TileX, square.TileY),
                    new(square.TileX + square.Width - 1, square.TileY + square.Height - 1), TileInteractionAccess.Build);
            case PacketTypes.ChestItem:
                return FindChest(world, packet.AsChestItemView().ChestId);
            case PacketTypes.SyncChestSize:
                return FindChest(world, packet.AsSyncChestSizeView().ChestId);
            case PacketTypes.RequestTileEntityInteraction:
                return FindTileEntity(world, packet.AsRequestTileEntityInteractionView().TileEntityId);
            case PacketTypes.TileEntityDisplayDollItemSync:
                return FindTileEntity(world, packet.AsTileEntityDisplayDollItemSyncView().TileEntityId);
            case PacketTypes.TileEntityHatRackItemSync:
                return FindTileEntity(world, packet.AsTileEntityHatRackItemSyncView().TileEntityId);
            case PacketTypes.ChestOpen:
                var open = packet.AsChestOpenView();
                return At(new(open.ChestX, open.ChestY), TileInteractionAccess.Use);
            case PacketTypes.Tile:
                var tile = packet.AsTileView();
                return At(new(tile.TileX, tile.TileY), TileInteractionAccess.Build);
            case PacketTypes.PlaceObject:
                var placeObject = packet.AsPlaceObjectView();
                return At(new(placeObject.X, placeObject.Y), TileInteractionAccess.Build);
            case PacketTypes.DoorUse:
                var doorUse = packet.AsDoorUseView();
                return At(new(doorUse.TileX, doorUse.TileY), TileInteractionAccess.Use);
            case PacketTypes.HitSwitch:
                var hit = packet.AsHitSwitchView();
                return At(new(hit.X, hit.Y), TileInteractionAccess.Use);
            case PacketTypes.PaintTile:
                var paintTile = packet.AsPaintTileView();
                return At(new(paintTile.X, paintTile.Y), TileInteractionAccess.Build);
            case PacketTypes.PaintWall:
                var paintWall = packet.AsPaintWallView();
                return At(new(paintWall.X, paintWall.Y), TileInteractionAccess.Build);
            case PacketTypes.SignRead:
                var signRead = packet.AsSignReadView();
                return At(new(signRead.X, signRead.Y), TileInteractionAccess.Use);
            case PacketTypes.SignNew:
                var signNew = packet.AsSignNewView();
                return At(new(signNew.X, signNew.Y), TileInteractionAccess.Build);
            case PacketTypes.PlaceChest:
                var placeChest = packet.AsPlaceChestView();
                return At(new(placeChest.TileX, placeChest.TileY), TileInteractionAccess.Build);
            case PacketTypes.ChestGetContents:
                var chestGetContents = packet.AsChestGetContentsView();
                return At(new(chestGetContents.TileX, chestGetContents.TileY), TileInteractionAccess.Use);
            case PacketTypes.ChestName:
                var chestName = packet.AsChestNameView();
                return At(new(chestName.ChestX, chestName.ChestY), TileInteractionAccess.Use);
            case PacketTypes.PlaceItemFrame:
                var placeItemFrame = packet.AsPlaceItemFrameView();
                return At(new(placeItemFrame.X, placeItemFrame.Y), TileInteractionAccess.Build);
            case PacketTypes.ChestUnlock:
                var chestUnlock = packet.AsChestUnlockView();
                return At(new(chestUnlock.X, chestUnlock.Y), TileInteractionAccess.Use);
            case PacketTypes.LiquidSet:
                var liquidSet = packet.AsLiquidSetView();
                return At(new(liquidSet.X, liquidSet.Y), TileInteractionAccess.Build);
            case PacketTypes.PlaceTileEntity:
                var placeTileEntity = packet.AsPlaceTileEntityView();
                return At(new(placeTileEntity.X, placeTileEntity.Y), TileInteractionAccess.Build);
            case PacketTypes.GemLockToggle:
                var gemLockToggle = packet.AsGemLockToggleView();
                return At(new(gemLockToggle.X, gemLockToggle.Y), TileInteractionAccess.Build);
            case PacketTypes.MassWireOperation:
                var wire = packet.AsMassWireOperationView();
                return new(new(wire.StartX, wire.StartY), new(wire.EndX, wire.EndY), TileInteractionAccess.Build);
            case PacketTypes.FoodPlatterTryPlacing:
                var foodPlatter = packet.AsFoodPlatterTryPlacingView();
                return At(new(foodPlatter.TileX, foodPlatter.TileY), TileInteractionAccess.Build);
            case PacketTypes.TEDeadCellsDisplayJar:
                var displayJar = packet.AsTEDeadCellsDisplayJarView();
                return At(new(displayJar.TileX, displayJar.TileY), TileInteractionAccess.Build);
            case PacketTypes.TELeashedEntityAnchorPlaceItem:
                var leashedEntity = packet.AsTELeashedEntityAnchorPlaceItemView();
                return At(new(leashedEntity.TileX, leashedEntity.TileY), TileInteractionAccess.Build);
            default:
                return null;
        }
    }

    private static TileInteractionArea? FindChest(IWorldInteractionState? world, int id) =>
        world is not null && world.TryGetChestPosition(id, out var tile) ? At(tile, TileInteractionAccess.Use) : null;

    private static TileInteractionArea? FindTileEntity(IWorldInteractionState? world, int id) =>
        world is not null && world.TryGetTileEntityPosition(id, out var tile) ? At(tile, TileInteractionAccess.Build) : null;
}
