using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Terraria.ID;
using Vega.Contracts.Authorization;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;

namespace Vega.Terraria.Networking;

/// <summary>Authorizes item-driven summons before Terraria consumes the request on the game thread.</summary>
public sealed class NpcSummonPolicy(IPlayerAuthorizationService authorization) : IPacketProcessor<PacketView>
{
    private const string Boss = "vega.npc.summonboss";

    public PacketProcessingDecision Process(scoped in PacketProcessingContext<PacketView> context)
    {
        if (context.Direction != PacketDirection.Inbound) return PacketProcessingDecision.Allow;
        string? permission;
        switch (context.Packet.PacketType)
        {
            case PacketTypes.SpawnBossorInvasion:
                var summon = context.Packet.CreatePayloadReader();
                if (summon.RemainingCount != 4) return Invalid();
                if (summon.ReadInt16() != context.ConnectionId.Slot)
                    return PacketProcessingDecision.Violation("packet.player_identity_mismatch");
                int type = summon.ReadInt16();
                permission = type switch
                {
                    > 0 when type < NPCID.Count && NPCID.Sets.MPAllowedEnemies[type] => Boss,
                    -16 => Boss,
                    -1 or -2 or -3 or -4 or -5 or -6 or -7 or -8 or -10 or -19 => "vega.npc.startinvasion",
                    -12 or -13 or -14 or -15 => "vega.npc.spawnpets",
                    -11 or -17 or -18 => "vega.world.worldupgrades",
                    _ => null
                };
                if (permission is null) return Invalid();
                break;
            case PacketTypes.NpcSpecial:
                var special = context.Packet.CreatePayloadReader();
                if (special.RemainingCount != 2) return Invalid();
                special.ReadByte(); // Terraria uses the connection slot as the actor.
                if (special.ReadByte() != (byte)NpcSpecialType.SpawnSkeletron) return PacketProcessingDecision.Allow;
                permission = Boss;
                break;
            case PacketTypes.FishOutNPC:
                var fish = context.Packet.CreatePayloadReader();
                if (fish.RemainingCount != 6) return Invalid();
                fish.ReadInt16();
                fish.ReadInt16();
                switch (fish.ReadInt16())
                {
                    case NPCID.DukeFishron: permission = Boss; break;
                    case NPCID.EyeballFlyingFish or NPCID.ZombieMerman or NPCID.GoblinShark or
                        NPCID.BloodEelHead or NPCID.BloodEelBody or NPCID.BloodEelTail or
                        NPCID.BloodNautilus or NPCID.TownSlimeRed:
                        return PacketProcessingDecision.Allow;
                    default: return Invalid();
                }
                break;
            case PacketTypes.CrystalInvasionStart:
                permission = "vega.npc.startdd2";
                break;
            default: return PacketProcessingDecision.Allow;
        }

        return context.PlayerId is PlayerId player && player.Slot == context.ConnectionId.Slot &&
            authorization.HasPermission(player, permission)
                ? PacketProcessingDecision.Allow
                : PacketProcessingDecision.Reject("packet.summon.permission");
    }

    private static PacketProcessingDecision Invalid() => PacketProcessingDecision.Violation("packet.summon.invalid");
}
