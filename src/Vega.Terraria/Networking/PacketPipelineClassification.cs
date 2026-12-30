using Multiplicity.Packets;

namespace Vega.Terraria.Networking;

internal enum PacketPreparationClass
{
    GameThreadOnly,
    PartiallyOffloadable,
    PureBeforeApply
}

internal enum PacketFamily
{
    Other,
    PlayerState,
    Item,
    Projectile,
    WorldInteraction,
    Chest,
    TileEntity,
    CharacterInventory
}

internal readonly record struct PacketPipelineProfile(
    PacketFamily Family,
    PacketPreparationClass Preparation,
    bool SecurityProcessed,
    bool OrderSensitive,
    bool WorldStateSensitive,
    bool LatencySensitive,
    bool SafelyCoalescable);

internal static class PacketPipelineClassification
{
    // Packet IDs on the wire occupy one byte. Compute the security and routing flags once.
    private static readonly PacketPipelineProfile[] Profiles = BuildProfiles();

    public static PacketPipelineProfile Get(byte packetId) => Profiles[packetId];

    public static PacketPipelineProfile Get(PacketTypes packetType) => Profiles[(byte)packetType];

    private static PacketPipelineProfile[] BuildProfiles()
    {
        var profiles = new PacketPipelineProfile[byte.MaxValue + 1];
        for (int id = 0; id < profiles.Length; id++)
            profiles[id] = Classify((PacketTypes)id);
        return profiles;
    }

    private static PacketPipelineProfile Classify(PacketTypes packetType)
    {
        PacketFamily family = packetType switch
        {
            PacketTypes.PlayerSlot or PacketTypes.SyncLoadout => PacketFamily.CharacterInventory,
            PacketTypes.PlayerUpdate or
            PacketTypes.PlayerInfo or
            PacketTypes.PlayerAnimation or
            PacketTypes.Zones or
            PacketTypes.Emoji or
            PacketTypes.PlayerBuff or
            PacketTypes.NumberOfAnglerQuestsCompleted or
            PacketTypes.PlayerHealOther or
            PacketTypes.PlayerHp or
            PacketTypes.PlayerMana or
            PacketTypes.PlayerTeam or
            PacketTypes.TeamChangeFromUI or
            PacketTypes.TogglePvp or
            PacketTypes.SpectatePlayer or
            PacketTypes.PlayerTeleportPortal or
            PacketTypes.PlayerHurtV2 or
            PacketTypes.PlayerDeathV2 => PacketFamily.PlayerState,

            PacketTypes.ItemDrop or
            PacketTypes.UpdateItemDrop or
            PacketTypes.RemoveItemOwner or
            PacketTypes.SyncItemsWithShimmerDeprecated or
            PacketTypes.SyncItemCannotBeTakenByEnemiesDeprecated or
            PacketTypes.SyncItemDespawn or
            PacketTypes.SyncItemPosition or
            PacketTypes.ForceItemIntoNearestChest or
            PacketTypes.FoodPlatterTryPlacing => PacketFamily.Item,

            PacketTypes.ProjectileNew or
            PacketTypes.ProjectileDestroy or
            PacketTypes.SyncProjectileTrackers => PacketFamily.Projectile,

            PacketTypes.Tile or PacketTypes.TileSendSquare or
            PacketTypes.DoorUse or
            PacketTypes.PaintTile or
            PacketTypes.PaintWall or
            PacketTypes.SignRead or
            PacketTypes.SignNew or
            PacketTypes.PlaceObject or
            PacketTypes.PlaceItemFrame or
            PacketTypes.WeaponsRackTryPlacing or
            PacketTypes.HitSwitch or
            PacketTypes.LiquidSet or
            PacketTypes.GemLockToggle or
            PacketTypes.SpawnBossorInvasion or PacketTypes.NpcSpecial or
            PacketTypes.CrystalInvasionStart or PacketTypes.FishOutNPC or
            PacketTypes.MassWireOperation => PacketFamily.WorldInteraction,

            PacketTypes.ChestGetContents or
            PacketTypes.ChestItem or
            PacketTypes.ChestOpen or
            PacketTypes.PlaceChest or
            PacketTypes.SyncChestSize or
            PacketTypes.ChestName or
            PacketTypes.ChestUnlock or
            PacketTypes.SyncPlayerChestIndex => PacketFamily.Chest,

            PacketTypes.PlaceTileEntity or
            PacketTypes.TEDeadCellsDisplayJar or
            PacketTypes.TileEntityDisplayDollItemSync or
            PacketTypes.RequestTileEntityInteraction or
            PacketTypes.TileEntityHatRackItemSync or
            PacketTypes.SyncTilePicking or
            PacketTypes.TELeashedEntityAnchorPlaceItem => PacketFamily.TileEntity,

            _ => PacketFamily.Other
        };

        bool processed = family != PacketFamily.Other || packetType is PacketTypes.SyncExtraValue or
            PacketTypes.NpcStrike or PacketTypes.NpcAddBuff or
            PacketTypes.NpcTalk or PacketTypes.CatchNPC or PacketTypes.RequestNPCBuffRemoval or
            PacketTypes.UpdateNPCName or PacketTypes.UpdateNPCHome;
        if (!processed)
        {
            return new PacketPipelineProfile(
                PacketFamily.Other,
                PacketPreparationClass.GameThreadOnly,
                false,
                true,
                true,
                false,
                false);
        }

        bool latencySensitive = family is PacketFamily.PlayerState or PacketFamily.Projectile;
        return new PacketPipelineProfile(
            family,
            PacketPreparationClass.PartiallyOffloadable,
            true,
            true,
            true,
            latencySensitive,
            false);
    }
}
