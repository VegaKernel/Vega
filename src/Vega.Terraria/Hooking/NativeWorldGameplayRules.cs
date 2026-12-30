using System.Buffers.Binary;
using System.Diagnostics;
using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Net.Sockets;
using TerrariaRuntime;
using Vega.Contracts.Authorization;
using Vega.Contracts.Commands;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Terraria.Networking;
using Vega.Terraria.Worlds;
using Vega.Terraria.Players;
using Native = global::Terraria;
using PlayerHooks = On.Terraria.Player;

namespace Vega.Terraria.Hooking;

internal sealed class NativeWorldGameplayRules(WorldGameplayRules rules, TerrariaPlayerBoundary players,
    IPlayerAuthorizationService authorization, ICommandDispatcher commands, Func<PlayerSnapshot, bool>? gameplayReady,
    IWorldGameplayEvents? events) : IDisposable
{
    private readonly NativePvpRestrictions? restrictions = rules.PvpRestrictions is { } pvp
        ? new(pvp, players, authorization) : null;
    private readonly Dictionary<int, (ISocket Socket, long Deadline)> respawns = [];
    private readonly RejectedContentStateCorrection? tombstones = rules.DisableTombstones ? new() : null;
    // Attackers whose client predicted a different result. Used only on the game thread.
    private readonly HashSet<(int Attacker, int Victim)> adjustedHits = [];
    private bool ControlsRespawn => rules.RespawnSeconds != 0 || rules.RespawnBossSeconds != 0;

    public void Attach()
    {
        if (rules.PvpMode != WorldPvpMode.Normal || rules.ForceSoftcore) Hooks.Netplay.ServerPlayerEnteringWorld += OnEnter;
        if (restrictions is not null && commands is ICommandPolicyEvents policies)
            policies.BeforePlayerCommand += restrictions.CheckCommand;
        if (ControlsRespawn || rules.DisableTombstones) PlayerHooks.KillMe += OnKill;
        if (ControlsRespawn)
        {
            players.RespawnRequested += OnAdminRespawn;
            Hooks.Main.DedicatedTickCompleted += OnTick;
        }
        players.PvpChange = ChangePvp;
        if (rules.PvpMode != WorldPvpMode.Normal || ControlsRespawn || rules.DisableSpectate || rules.ForceSoftcore ||
            rules.SupportJourneyClients || rules.DisableTombstones || restrictions is not null || rules.TeleportByPing || events is not null)
            Hooks.MessageBuffer.GetData += OnPacket;
        if (events is not null) Hooks.Main.DedicatedTickCompleted += SyncAdjustedHits;
    }

    public void Dispose()
    {
        players.PvpChange = null;
        Hooks.Main.DedicatedTickCompleted -= SyncAdjustedHits;
        Hooks.MessageBuffer.GetData -= OnPacket;
        if (rules.PvpMode != WorldPvpMode.Normal || rules.ForceSoftcore) Hooks.Netplay.ServerPlayerEnteringWorld -= OnEnter;
        if (restrictions is not null && commands is ICommandPolicyEvents policies)
            policies.BeforePlayerCommand -= restrictions.CheckCommand;
        if (ControlsRespawn || rules.DisableTombstones) PlayerHooks.KillMe -= OnKill;
        if (ControlsRespawn)
        {
            players.RespawnRequested -= OnAdminRespawn;
            Hooks.Main.DedicatedTickCompleted -= OnTick;
        }
    }

    /// <summary>Sets the requested state, or toggles it when no state is given.</summary>
    private PlayerOperationResult ChangePvp(PlayerSnapshot target, bool? requested)
    {
        if (rules.PvpMode != WorldPvpMode.Normal) return PlayerOperationResult.Failed("pvp.forced_mode");
        int slot = target.Id.Slot;
        if (target.SessionId is not { } session || !NativeGameplayReadinessHooks.IsFullyConnected(slot) ||
            !players.TryGetSessionPlayer(target, out var live) || live.dead || live.ghost || gameplayReady?.Invoke(target) == false)
            return PlayerOperationResult.NotFound();
        bool enabled = requested ?? !live.hostile;
        if (enabled == live.hostile) return PlayerOperationResult.Applied();
        if (events is not null)
        {
            var intent = new PlayerPvpChangeRequestedEvent(target.WorldId, target.Id, session,
                new(live.position.X, live.position.Y), PlayerPvpChangeKind.Hostility, live.hostile, live.team, enabled);
            events.Publish(intent);
            if (!events.Allows(intent)) return PlayerOperationResult.Failed("pvp.denied");
            // Callbacks may have changed the session, stance or position covered by their decision.
            if (!players.TryGetSessionPlayer(target, out var current) || current != live || live.hostile == enabled ||
                live.team != intent.Team || live.position.X != intent.Position.X || live.position.Y != intent.Position.Y ||
                live.dead || live.ghost || gameplayReady?.Invoke(target) == false)
                return PlayerOperationResult.Failed("pvp.state_changed");
        }
        if (restrictions?.PrepareToggle(slot, live, enabled) == false)
            return PlayerOperationResult.Failed("pvp.invalid_gear");
        live.hostile = enabled;
        Native.NetMessage.TrySendData((int)PacketTypes.TogglePvp, -1, -1, null, slot);
        return PlayerOperationResult.Applied();
    }

    private void OnEnter(int slot, ISocket socket)
    {
        var player = Native.Main.player[slot];
        if (rules.ForceSoftcore && player.difficulty is 1 or 2 &&
            !authorization.HasPermission(new(slot), "stateguard.bypass"))
        {
            player.difficulty = 0;
            Native.NetMessage.TrySendData((int)PacketTypes.PlayerInfo, -1, -1, null, slot);
        }
        if (rules.PvpMode == WorldPvpMode.Normal) return;
        player.hostile = rules.PvpMode != WorldPvpMode.Disabled;
        Native.NetMessage.TrySendData((int)PacketTypes.TogglePvp, slot, -1, null, slot);
        if (rules.PvpMode == WorldPvpMode.PvpWithNoTeam)
        {
            player.team = 0;
            Native.NetMessage.TrySendData((int)PacketTypes.PlayerTeam, slot, -1, null, slot);
        }
    }

    internal static bool TryMatchJourneyMode(Span<byte> payload, bool journeyWorld)
    {
        // The player name is variable-length. Validate the entire PlayerInfo layout first.
        // The difficulty byte is followed by the torch/cart and consumable unlock flags.
        PlayerDifficultyFlags flags;
        try { flags = PlayerInfoView.FromPayload(payload).DifficultyFlags; }
        catch (InvalidDataException) { return false; }
        payload[^3] = (byte)(journeyWorld
            ? flags | PlayerDifficultyFlags.Creative
            : flags & ~PlayerDifficultyFlags.Creative);
        return true;
    }

    private void OnPacket(object? sender, Hooks.MessageBuffer.GetDataEventArgs args)
    {
        if (args.Result == HookResult.Cancel) return;
        var type = (PacketTypes)args.PacketId;
        if (type == PacketTypes.PlayerInfo && rules.SupportJourneyClients)
        {
            // Vanilla checks the mode on every PlayerInfo, before ServerPlayerEnteringWorld.
            if (!TryMatchJourneyMode(args.Instance.readBuffer.AsSpan(args.ReadOffset, args.GetPayloadLength()), Native.Main.IsJourneyMode))
                args.Result = HookResult.Cancel;
            return;
        }
        if (tombstones is not null && type == PacketTypes.ProjectileNew &&
            MultiplicityPacketProcessing.TryParseInboundPayload(args.PacketId, args.Instance.readBuffer,
                args.ReadOffset, args.GetPayloadLength(), out var spawn) && IsTombstone(spawn.AsProjectileNewView().Type))
        {
            args.Result = HookResult.Cancel;
            if ((uint)args.Instance.whoAmI < Native.Main.maxPlayers)
                tombstones.Restore(spawn, args.Instance.whoAmI, "restriction.projectile");
            return;
        }
        if (restrictions is not null || rules.DisableSpectate)
        {
            int source = args.Instance.whoAmI;
            if ((uint)source >= Native.Main.maxPlayers || Native.Netplay.Clients[source] is not { State: 10 }) return;
            if (rules.DisableSpectate && type == PacketTypes.SpectatePlayer &&
                !authorization.HasPermission(new(source), "stateguard.bypass") &&
                (!MultiplicityPacketProcessing.TryParseInboundPayload(args.PacketId, args.Instance.readBuffer,
                    args.ReadOffset, args.GetPayloadLength(), out var packet) || packet.AsSpectatePlayerView().TargetPlayerId >= 0))
            {
                args.Result = HookResult.Cancel;
                return;
            }
            restrictions?.Check(args, type, source, Native.Main.player[source]);
            if (args.Result == HookResult.Cancel) return;
        }
        if (type == PacketTypes.PlayerHurtV2)
        {
            if (events?.PlayerHitPolicy is { } policy) AdjustHit(args, policy);
            return;
        }
        if (rules.TeleportByPing && type == PacketTypes.LoadNetModule)
        {
            TeleportToPing(args);
            return;
        }
        if (type is not (PacketTypes.PlayerSpawn or PacketTypes.TogglePvp or PacketTypes.PlayerTeam or PacketTypes.TeamChangeFromUI)) return;
        int slot = args.Instance.whoAmI;
        if ((uint)slot >= Native.Main.maxPlayers || Native.Netplay.Clients[slot] is not { } client) return;
        if (type == PacketTypes.PlayerSpawn)
        {
            if (client.State == 10 && respawns.TryGetValue(slot, out var pending) &&
                ReferenceEquals(pending.Socket, client.Socket) && Stopwatch.GetTimestamp() < pending.Deadline)
            {
                args.Result = HookResult.Cancel;
                return;
            }
            if (rules.PvpMode == WorldPvpMode.PvpWithNoTeam)
            {
                // PlayerSpawn carries the team after the two death counters.
                if (args.GetPayloadLength() != 15) args.Result = HookResult.Cancel;
                else args.Instance.readBuffer[args.ReadOffset + 13] = 0;
            }
            return;
        }
        if (client.State != 10) return;
        if (type == PacketTypes.TogglePvp && rules.PvpMode != WorldPvpMode.Normal)
        {
            Native.Main.player[slot].hostile = rules.PvpMode != WorldPvpMode.Disabled;
            Native.NetMessage.TrySendData((int)PacketTypes.TogglePvp, slot, -1, null, slot);
            args.Result = HookResult.Cancel;
        }
        else if (type != PacketTypes.TogglePvp && rules.PvpMode == WorldPvpMode.PvpWithNoTeam)
        {
            Native.Main.player[slot].team = 0;
            Native.NetMessage.TrySendData((int)PacketTypes.PlayerTeam, slot, -1, null, slot);
            args.Result = HookResult.Cancel;
        }
    }

    private void AdjustHit(Hooks.MessageBuffer.GetDataEventArgs args, Func<PlayerHitRequest, PlayerHitAdjustment> policy)
    {
        int slot = args.Instance.whoAmI, length = args.GetPayloadLength();
        if ((uint)slot >= Native.Main.maxPlayers || Native.Netplay.Clients[slot] is not { State: 10 }) return;
        if (!MultiplicityPacketProcessing.TryParseInboundPayload(args.PacketId, args.Instance.readBuffer, args.ReadOffset, length, out var packet))
        {
            args.Result = HookResult.Cancel;
            return;
        }
        var hit = packet.AsPlayerHurtV2View();
        // Terraria discards hits unless both players are hostile.
        if (hit.PlayerId == slot || hit.PlayerId >= Native.Main.maxPlayers ||
            !players.TryGet(new(slot), out var attacker) || attacker is not { SessionId: { } attackerSession, IsHostile: true } ||
            !players.TryGet(new(hit.PlayerId), out var victim) || victim is not { SessionId: { } victimSession, IsHostile: true }) return;
        // The death reason has a variable length. Damage (int16), direction, flags and cooldown always end the packet.
        var payload = args.Instance.readBuffer.AsSpan(args.ReadOffset, length);
        var damage = payload[^5..^3];
        ref byte flags = ref payload[^2];
        int claimed = BinaryPrimitives.ReadInt16LittleEndian(damage);
        bool critical = (flags & 1) != 0;
        var change = policy(new(attacker.WorldId, attacker.Id, attackerSession, victim.Id, victimSession,
            hit.FromItemType, hit.FromItemPrefix, hit.FromProjectileType, claimed, critical));
        int applied = Math.Clamp(change.Damage ?? claimed, 0, short.MaxValue);
        if (change.Reject) args.Result = HookResult.Cancel;
        else if (applied == claimed && (change.Critical ?? critical) == critical) return;
        BinaryPrimitives.WriteInt16LittleEndian(damage, (short)applied);
        flags = (byte)(flags & ~1 | (change.Critical ?? critical ? 1 : 0));
        adjustedHits.Add((slot, hit.PlayerId));
    }

    // The attacker's client has already applied its own prediction and is excluded from the native broadcast.
    private void SyncAdjustedHits(TimeSpan duration)
    {
        if (adjustedHits.Count == 0) return;
        foreach (var (attacker, victim) in adjustedHits)
            if (Native.Netplay.Clients[attacker] is { State: 10 } && Native.Main.player[victim] is { active: true })
                Native.NetMessage.TrySendData((int)PacketTypes.PlayerHp, attacker, -1, null, victim);
        adjustedHits.Clear();
    }

    private void TeleportToPing(Hooks.MessageBuffer.GetDataEventArgs args)
    {
        int slot = args.Instance.whoAmI;
        if (!players.IsGameThread || !TryReadPing(args.Instance.readBuffer, args.ReadOffset, args.GetPayloadLength(), out var destination)
            || !NativeGameplayReadinessHooks.IsFullyConnected(slot) || !authorization.HasPermission(new(slot), "teleport-by-ping")
            || !players.TryGet(new(slot), out var snapshot) || snapshot?.SessionId is null || gameplayReady?.Invoke(snapshot) == false
            || !players.TryGetSessionPlayer(snapshot, out var live) || live.dead || live.ghost) return;

        // Preserve the ordinary map ping. Only the sender can move.
        TerrariaPlayerBoundary.ApplyPositionTeleport(live, destination);
    }

    internal static bool TryReadPing(byte[] buffer, int offset, int length, out PlayerPosition position)
    {
        position = default;
        if (length != sizeof(ushort) + sizeof(float) * 2 || offset < 0 || offset > buffer.Length - length) return false;
        var payload = buffer.AsSpan(offset, length);
        if (BinaryPrimitives.ReadUInt16LittleEndian(payload) != (ushort)NetworkModuleTypes.NetPingModule) return false;
        var ping = new NetPingModuleView(payload[sizeof(ushort)..]);
        position = new(ping.PositionX * 16f, ping.PositionY * 16f);
        return float.IsFinite(position.X) && float.IsFinite(position.Y);
    }

    private void OnAdminRespawn(int slot)
    {
        if (respawns.Remove(slot)) Native.Main.player[slot].respawnTimer = 0;
    }

    internal static bool IsTombstone(int type) => type is ProjectileID.Tombstone
        or >= ProjectileID.GraveMarker and <= ProjectileID.Obelisk
        or >= ProjectileID.RichGravestone1 and <= ProjectileID.RichGravestone5;

    private void OnKill(PlayerHooks.orig_KillMe orig, Native.Player player, PlayerDeathReason reason,
        double damage, int direction, bool pvp)
    {
        bool wasDead = player.dead;
        orig(player, reason, damage, direction, pvp);
        if (wasDead || !player.dead) return;
        if (rules.DisableTombstones)
        {
            // Vanilla creates the projectile on the server during KillMe. Despawn it
            // before its first AI update. Kill() would place the grave in the world.
            foreach (var projectile in Native.Main.projectile)
            {
                if (projectile is not { active: true } || !IsTombstone(projectile.type) ||
                    projectile.owner != Native.Main.myPlayer) continue;
                int key = (int)projectile.key;
                projectile.Despawn();
                Native.NetMessage.TrySendData((int)PacketTypes.ProjectileDestroy, -1, -1, null, key, float.NaN, float.NaN);
            }
        }
        if (!ControlsRespawn || player.difficulty == 2 || (uint)player.whoAmI >= Native.Main.maxPlayers ||
            Native.Netplay.Clients[player.whoAmI] is not { State: 10 } client) return;
        int seconds = rules.RespawnSeconds;
        if (seconds != rules.RespawnBossSeconds)
        {
            foreach (var npc in Native.Main.npc)
                if (npc is { active: true } && (npc.boss || npc.type is 13 or 14 or 15) &&
                    Math.Abs(player.Center.X - npc.Center.X) + Math.Abs(player.Center.Y - npc.Center.Y) < 4000f)
                {
                    seconds = rules.RespawnBossSeconds;
                    break;
                }
        }
        if (seconds > 0)
            respawns[player.whoAmI] = (client.Socket, Stopwatch.GetTimestamp() + seconds * Stopwatch.Frequency);
    }

    private void OnTick(TimeSpan duration)
    {
        if (respawns.Count == 0) return;
        long now = Stopwatch.GetTimestamp();
        foreach (var (slot, pending) in respawns)
        {
            var client = Native.Netplay.Clients[slot];
            bool connected = client?.State == 10 && ReferenceEquals(client.Socket, pending.Socket);
            if (connected && Native.Main.player[slot].dead && now < pending.Deadline) continue;
            respawns.Remove(slot);
            if (connected && Native.Main.player[slot].dead && !Native.Main.player[slot].ghost)
            {
                Native.Main.player[slot].respawnTimer = 0;
                Native.NetMessage.TrySendData((int)PacketTypes.PlayerSpawn, slot, -1, null, slot,
                    (int)Native.PlayerSpawnContext.ReviveFromDeath);
            }
        }
    }
}
