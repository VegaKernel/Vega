using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using TerrariaRuntime;
using Vega.Contracts.Authorization;
using Vega.Contracts.Commands;
using Vega.Contracts.Players;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Vega.Terraria.Worlds;
using Native = global::Terraria;

namespace Vega.Terraria.Hooking;

/// <summary>Additional per-world PvP restrictions. Only runs after ordinary packet and session checks.</summary>
internal sealed class NativePvpRestrictions(WorldPvpRestrictions rules, TerrariaPlayerBoundary players,
    IPlayerAuthorizationService authorization)
{
    private readonly Dictionary<int, PvpWeaponRule> weapons = rules.Weapons.ToDictionary(w => w.Type);
    private readonly Dictionary<int, PvpProjectileRule> projectiles = rules.Projectiles.ToDictionary(p => p.Type);
    private readonly HashSet<int> bannedBuffs = [.. rules.Buffs];
    private readonly HashSet<string> deniedCommands = new(rules.BlockedCommands, StringComparer.OrdinalIgnoreCase);
    private readonly uint[] lastEquipmentCheck = new uint[256];
    private readonly uint[] lastSolarEffect = new uint[256];
    private readonly RejectedContentStateCorrection correction = new();

    internal bool BlocksWeapon(int item, int prefix, bool use) =>
        weapons.TryGetValue(item, out var rule) && (!use || rule.BlockUse) &&
        (rule.AllowedPrefix == 0 || rule.AllowedPrefix != prefix);

    internal bool BlocksProjectile(int type, bool spawn) =>
        rules.BlockPortals && type is 601 or 602 ||
        projectiles.TryGetValue(type, out var rule) && (!spawn || rule.BlockSpawn);

    internal CommandPolicyDecision CheckCommand(PlayerCommandPolicyContext context)
    {
        if ((!deniedCommands.Contains(context.CommandName) && !deniedCommands.Contains(context.InvokedName)) ||
            !players.TryGet(context.PlayerId, out var live) || live is not { IsHostile: true } ||
            live.SessionId != context.SessionId || live.WorldId != context.WorldId ||
            Bypass(context.PlayerId.Slot) || authorization.HasPermission(context.PlayerId, "pvpchecks.commands.bypass"))
            return CommandPolicyDecision.Allow;
        return CommandPolicyDecision.Reject();
    }

    private bool Bypass(int slot) => authorization.HasPermission(new PlayerId(slot), "pvpchecks.ignore");

    internal bool PrepareToggle(int slot, Native.Player player, bool enabled)
    {
        if (enabled && InvalidGear(player) && !Bypass(slot)) return false;
        if (rules.ClearProjectilesOnToggle) ClearOwnedProjectiles(slot);
        lastEquipmentCheck[slot] = Native.Main.GameUpdateCount - 30;
        lastSolarEffect[slot] = Native.Main.GameUpdateCount - 180;
        return true;
    }

    internal void Check(Hooks.MessageBuffer.GetDataEventArgs args, PacketTypes type, int slot, Native.Player player)
    {
        if (type == PacketTypes.TogglePvp)
        {
            if (!Parse(args, out var toggle)) return;
            var request = toggle.AsTogglePvpView();
            if (request.PlayerId != slot || request.PvpEnabled == player.hostile) return;
            if (!PrepareToggle(slot, player, request.PvpEnabled))
            {
                args.Result = HookResult.Cancel;
                Native.NetMessage.TrySendData((int)PacketTypes.TogglePvp, slot, -1, null, slot);
            }
            return;
        }

        if (type == PacketTypes.PlayerHurtV2)
        {
            if (!Parse(args, out var packet)) return;
            var hit = packet.AsPlayerHurtV2View();
            if (hit.PlayerId == slot || hit.PlayerId >= Native.Main.maxPlayers) return;
            if (BlocksWeapon(hit.FromItemType, hit.FromItemPrefix, false) ||
                BlocksProjectile(hit.FromProjectileType, false) ||
                player.hostile && InvalidGear(player) && !Bypass(slot))
            {
                args.Result = HookResult.Cancel;
                Native.NetMessage.TrySendData((int)PacketTypes.PlayerHp, slot, -1, null, hit.PlayerId);
                Native.NetMessage.TrySendData((int)PacketTypes.PlayerUpdate, slot, -1, null, hit.PlayerId);
            }
            return;
        }

        if (!player.hostile) return;
        switch (type)
        {
            case PacketTypes.PlayerUpdate:
                uint tick = Native.Main.GameUpdateCount;
                if (tick - lastEquipmentCheck[slot] >= 30)
                {
                    lastEquipmentCheck[slot] = tick;
                    if (InvalidGear(player) && !Bypass(slot))
                    {
                        DisablePvp(player);
                        return;
                    }
                    if (rules.SolarArmorDebuff && tick - lastSolarEffect[slot] >= 180 &&
                        player.armor[0].type == 2763 && player.armor[1].type == 2764 && player.armor[2].type == 2765 &&
                        !Bypass(slot))
                    {
                        lastSolarEffect[slot] = tick;
                        Native.NetMessage.TrySendData((int)PacketTypes.PlayerAddBuff, slot, -1, null, slot, 69, 360);
                    }
                }
                if (weapons.Count == 0 || !Parse(args, out var controls)) return;
                var update = controls.AsPlayerUpdateView();
                if ((update.ControlFlags & UpdatePlayerControlFlags.ControlUseItem) != 0 &&
                    update.SelectedItem < player.inventory.Length &&
                    player.inventory[update.SelectedItem] is { } held &&
                    BlocksWeapon(held.type, held.prefix, true) && !Bypass(slot))
                {
                    args.Result = HookResult.Cancel;
                    players.SuppressItemUse(new(slot), update.SelectedItem);
                }
                return;
            case PacketTypes.ProjectileNew:
                if (!Parse(args, out var projectile)) return;
                if ((BlocksProjectile(projectile.AsProjectileNewView().Type, true) ||
                    BlocksWeapon(player.HeldItem.type, player.HeldItem.prefix, true)) && !Bypass(slot))
                {
                    args.Result = HookResult.Cancel;
                    correction.Restore(projectile, slot, "restriction.projectile");
                }
                return;
            case PacketTypes.SyncLoadout when rules.DisableOnLoadoutChange:
                DisablePvp(player);
                return;
            case PacketTypes.PlayerSlot:
            case PacketTypes.PlayerBuff:
                lastEquipmentCheck[slot] = Native.Main.GameUpdateCount - 30;
                return;
            // Without its acknowledgement a teleport made by the server leaves the player frozen at the destination.
            case PacketTypes.Teleport when rules.BlockTeleport && !IsTeleportAcknowledgement(args):
            case PacketTypes.PlayerTeleportPortal when rules.BlockPortals:
                if (Bypass(slot)) return;
                args.Result = HookResult.Cancel;
                DisablePvp(player);
                Native.NetMessage.TrySendData((int)PacketTypes.PlayerUpdate, slot, -1, null, slot);
                return;
        }
    }

    private static bool IsTeleportAcknowledgement(Hooks.MessageBuffer.GetDataEventArgs args) =>
        args.GetPayloadLength() > 0 && (args.Instance.readBuffer[args.ReadOffset] & 3) == (int)TeleportOperation.Acknowledge;

    private static bool Parse(Hooks.MessageBuffer.GetDataEventArgs args, out PacketView packet)
    {
        if (MultiplicityPacketProcessing.TryParseInboundPayload(args.PacketId, args.Instance.readBuffer,
            args.ReadOffset, args.GetPayloadLength(), out packet)) return true;
        args.Result = HookResult.Cancel;
        return false;
    }

    private bool InvalidGear(Native.Player player)
    {
        for (int i = 0; i < player.armor.Length; i++)
        {
            int type = player.armor[i].type;
            if (type == 0) continue;
            if (i < 3 ? rules.Armor.Contains(type) : i < 10 && rules.Accessories.Contains(type)) return true;
            if (rules.DisallowDuplicateEquipment)
                for (int j = 0; j < i; j++)
                    if (type == player.armor[j].type) return true;
        }
        if (bannedBuffs.Count > 0)
            foreach (int type in player.buffType)
                if (type != 0 && bannedBuffs.Contains(type)) return true;
        return false;
    }

    private static void DisablePvp(Native.Player player)
    {
        player.hostile = false;
        Native.NetMessage.TrySendData((int)PacketTypes.TogglePvp, -1, -1, null, player.whoAmI);
    }

    private static void ClearOwnedProjectiles(int slot)
    {
        foreach (var projectile in Native.Main.projectile)
        {
            if (projectile is not { active: true } || projectile.owner != slot) continue;
            int key = (int)projectile.key;
            projectile.Despawn();
            Native.NetMessage.TrySendData((int)PacketTypes.ProjectileDestroy, -1, -1, null, key, float.NaN, float.NaN);
        }
    }
}
