using Multiplicity.Packets;
using TerrariaRuntime;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Terraria.Players;

namespace Vega.Terraria.Hooking;

internal sealed class NativeSceneVisibilityHooks : IDisposable
{
    [ThreadStatic]
    private static bool forwarding;
    private readonly ISceneVisibilityRuntime visibility;
    private readonly IPlayerDirectory players;
    private readonly WorldId worldId;
    private readonly PlayerVisibilityReconciler playerVisibility = new();
    private readonly NativeEntityVisibilityProjection entityVisibility;
    private readonly NativeArenaCombat combat;
    private long combatRevision = -1;
    private bool reportedReconciliationFailure;
    private bool attached;

    internal NativeSceneVisibilityHooks(ISceneVisibilityRuntime visibility, IPlayerDirectory players, WorldId worldId)
    {
        this.visibility = visibility;
        this.players = players;
        this.worldId = worldId;
        combat = new(visibility, worldId);
        entityVisibility = new(visibility, players, worldId, combat);
    }

    public void Attach()
    {
        if (attached)
        {
            return;
        }

        entityVisibility.Attach();
        if (players is TerrariaPlayerBoundary) On.Terraria.Player.Hurt += combat.Hurt;
        Hooks.NetMessage.SendData += OnSendData;
        Hooks.Main.DedicatedTickCompleted += OnTickCompleted;
        attached = true;
    }

    public void Dispose()
    {
        if (!attached)
        {
            return;
        }

        Hooks.NetMessage.SendData -= OnSendData;
        if (players is TerrariaPlayerBoundary) On.Terraria.Player.Hurt -= combat.Hurt;
        Hooks.Main.DedicatedTickCompleted -= OnTickCompleted;
        entityVisibility.Dispose();
        attached = false;
    }

    private void OnTickCompleted(TimeSpan duration)
    {
        // This hook is emitted by the native dedicated loop after its update.
        // We require the native session boundary before touching live state.
        if (players is not TerrariaPlayerBoundary { IsGameThread: true } boundary) return;
        long revision = visibility.Revision;
        if (revision != combatRevision || visibility.HasArenas)
        {
            combat.Reconcile(revision != combatRevision);
            combatRevision = revision;
        }
        bool planPlayers = playerVisibility.NeedsPlan(revision);
        bool planEntities = entityVisibility.NeedsPlan(revision);
        if (planPlayers || planEntities)
        {
            if (!visibility.HasAssignments)
            {
                if (planPlayers && !playerVisibility.HasHidden)
                {
                    playerVisibility.ResetUnrestricted(revision);
                    planPlayers = false;
                }
                if (planEntities && !entityVisibility.HasHistory)
                {
                    entityVisibility.ResetUnrestricted(revision);
                    planEntities = false;
                }
            }
            if (planPlayers || planEntities)
            {
                var online = players.SnapshotOnlinePlayers();
                var layers = visibility.SnapshotLayers();
                if (planPlayers) playerVisibility.Plan(revision, worldId, online, layers);
                if (planEntities) entityVisibility.Plan(revision, online, layers);
            }
        }
        if (playerVisibility.HasPending)
            playerVisibility.Drain(transition => TryApplyTransition(boundary, transition));
        if (entityVisibility.HasPending) entityVisibility.Drain();
    }

    private bool TryApplyTransition(TerrariaPlayerBoundary boundary, PlayerVisibilityTransition transition)
    {
        var entity = new SceneEntity(SceneEntityKind.Player, transition.Subject.Player.Slot);
        // A visibility mutation or session retirement may supersede the
        // planned transition; never reveal a stale/disallowed player.
        if (visibility.CanObserve(worldId, transition.Observer.Player, entity) != transition.Visible ||
            !IsCurrent(boundary, transition.Subject) || !IsCurrent(boundary, transition.Observer))
            return false;
        try
        {
            if (transition.Visible)
            {
                // Reuse the native targeted join synchronization, not the
                // broadcast/announcement path. This also sends all owned projectiles once.
                // Other visibility filters remain active.
                global::Terraria.NetMessage.SyncOnePlayer(entity.Id, transition.Observer.Player.Slot, -1);
            }
            else
            {
                // PlayerActive(false) is an intentional presentation-only removal.
                // It does not mutate Main.player[slot] or close its connection.
                entityVisibility.HidePlayerProjectiles(transition);
                global::Terraria.NetMessage.SendData((int)PacketTypes.PlayerActive,
                    transition.Observer.Player.Slot, -1, null, entity.Id, 0);
            }
            return true;
        }
        catch (Exception ex)
        {
            // A closing peer or a third-party send observer must not terminate
            // the dedicated game loop. The next visibility revision replans.
            if (!reportedReconciliationFailure)
            {
                reportedReconciliationFailure = true;
                Console.Error.WriteLine($"Scene player visibility reconciliation failed ({ex.GetType().Name}).");
            }
            return false;
        }
    }

    private bool IsCurrent(TerrariaPlayerBoundary boundary, SceneSessionObserver session) =>
        players.TryGet(session.Player, out var snapshot) &&
        snapshot is { } current && current.WorldId == worldId && current.SessionId == session.Session &&
        boundary.TryGetSessionPlayer(current, out _) &&
        (uint)session.Player.Slot < (uint)global::Terraria.Netplay.Clients.Length &&
        global::Terraria.Netplay.Clients[session.Player.Slot] is { State: 10 };

    private void OnSendData(object? sender, Hooks.NetMessage.SendDataEventArgs args)
    {
        if (forwarding || args.Event != HookEvent.Before || args.Result == HookResult.Cancel) return;

        PacketTypes packet = (PacketTypes)args.MsgType;
        // SyncOnePlayer can run before the next tick, including just after the last room closed.
        if (packet == PacketTypes.ProjectileNew && combat.IsStale(args.Number))
        {
            args.Result = HookResult.Cancel;
            return;
        }
        if (!visibility.HasAssignments && !visibility.HasArenas) return;
        SceneEntity entity;
        bool projectileRemoval = packet == PacketTypes.ProjectileDestroy;
        if (projectileRemoval)
        {
            // Native silent despawn carries no actual position and must reach
            // clients which may still have the old exact key.
            if (!float.IsFinite(args.Number2) || !float.IsFinite(args.Number3) ||
                !NativeEntityVisibilityProjection.TryResolveProjectile(args.Number, out entity)) return;
        }
        else if (packet == PacketTypes.Teleport)
        {
            // Packet 65 carries flags in number and the subject slot in number2.
            var operation = (TeleportOperation)(args.Number & 3);
            if (operation == TeleportOperation.Acknowledge) return;
            entity = new(operation == TeleportOperation.Npc ? SceneEntityKind.Npc : SceneEntityKind.Player, (int)args.Number2);
        }
        else
        {
            if (!TryResolve(packet, out SceneEntityKind kind)) return;
            entity = new(kind, args.Number);
        }
        // Removal must reach observers that may still have seen this slot.
        // Hiding it must not suppress native disconnect/deactivation cleanup.
        if (packet == PacketTypes.PlayerActive && args.Number2 == 0 ||
            !entityVisibility.MayRestrict(entity)) return;
        bool npcRemoval = packet == PacketTypes.NpcUpdate && NativeEntityVisibilityProjection.IsNpcRemoval(entity);
        if (args.RemoteClient >= 0)
        {
            var observer = new PlayerId(args.RemoteClient);
            if (entityVisibility.CanObserve(observer, entity)) return;
            if (projectileRemoval)
                args.Number2 = args.Number3 = float.NaN; // removal only, do not reveal the hidden position
            else
            {
                args.Result = HookResult.Cancel;
                if (npcRemoval && players.TryGet(observer, out var recipient) && recipient is not null)
                    entityVisibility.TrySendNpcRemoval(recipient, entity);
            }
            return;
        }

        if (npcRemoval || projectileRemoval) ForwardRestrictedRemoval(args, entity, projectileRemoval);
        else ForwardRestrictedBroadcast(args, entity);
    }

    private void ForwardRestrictedBroadcast(Hooks.NetMessage.SendDataEventArgs args, SceneEntity entity)
    {
        var online = players.SnapshotOnlinePlayers();
        Span<PlayerId> recipients = online.Count <= byte.MaxValue
            ? stackalloc PlayerId[online.Count] : new PlayerId[online.Count];
        int count = 0;
        for (int i = 0; i < online.Count; i++)
        {
            var player = online[i];
            if (player.WorldId == worldId && player.Id.Slot != args.IgnoreClient)
                recipients[count++] = player.Id;
        }

        int allowed;
        if (entity.Kind == SceneEntityKind.Projectile)
        {
            allowed = 0;
            foreach (PlayerId recipient in recipients[..count])
                if (entityVisibility.CanObserve(recipient, entity)) recipients[allowed++] = recipient;
        }
        else allowed = visibility.FilterObservers(worldId, entity, recipients[..count]);
        if (allowed == count) return;

        args.Result = HookResult.Cancel;
        forwarding = true;
        try
        {
            foreach (PlayerId recipient in recipients[..allowed])
                Forward(args, recipient.Slot);
        }
        finally
        {
            forwarding = false;
        }
    }

    private void ForwardRestrictedRemoval(Hooks.NetMessage.SendDataEventArgs args, SceneEntity entity, bool projectile)
    {
        var online = players.SnapshotOnlinePlayers();
        bool restricted = false;
        foreach (var player in online)
            if (player.WorldId == worldId && player.Id.Slot != args.IgnoreClient &&
                !entityVisibility.CanObserve(player.Id, entity)) { restricted = true; break; }
        if (!restricted) return;

        args.Result = HookResult.Cancel;
        forwarding = true;
        try
        {
            foreach (var player in online)
            {
                if (player.WorldId != worldId || player.Id.Slot == args.IgnoreClient) continue;
                if (entityVisibility.CanObserve(player.Id, entity)) Forward(args, player.Id.Slot);
                else if (projectile) Forward(args, player.Id.Slot, silentProjectile: true);
                else entityVisibility.TrySendNpcRemoval(player, entity);
            }
        }
        finally { forwarding = false; }
    }

    private static void Forward(Hooks.NetMessage.SendDataEventArgs args, int recipient, bool silentProjectile = false)
    {
        // Terraria counts a player teleport as awaiting an ACK unless the subject
        // is the ignored client. Only the subject's own copy can produce that ACK.
        int ignored = args.MsgType == (int)PacketTypes.Teleport && args.Number == 0 && recipient != (int)args.Number2
            ? (int)args.Number2 : -1;
        global::Terraria.NetMessage.SendData(args.MsgType, recipient, ignored, args.Text, args.Number,
            silentProjectile ? float.NaN : args.Number2, silentProjectile ? float.NaN : args.Number3,
            args.Number4, args.Number5, args.Number6, args.Number7);
    }

    private static bool TryResolve(PacketTypes packet, out SceneEntityKind kind)
    {
        switch (packet)
        {
            case PacketTypes.PlayerInfo:
            case PacketTypes.PlayerSlot:
            case PacketTypes.PlayerPlatformInfo:
            case PacketTypes.PlayerSpawn:
            case PacketTypes.PlayerUpdate:
            case PacketTypes.PlayerActive:
            case PacketTypes.PlayerHp:
            case PacketTypes.PlayerAnimation:
            case PacketTypes.PlayerMana:
            case PacketTypes.PlayerTeam:
            case PacketTypes.PlayerBuff:
            case PacketTypes.PlayerHealOther:
            case PacketTypes.PlayerDodge:
            case PacketTypes.PlayerStealth:
            case PacketTypes.TogglePvp:
            case PacketTypes.PlayerHurtV2:
            case PacketTypes.PlayerDeathV2:
            case PacketTypes.DeadPlayer:
            case PacketTypes.SyncPlayerChestIndex:
            case PacketTypes.SyncProjectileTrackers:
            case PacketTypes.SyncLoadout:
                kind = SceneEntityKind.Player;
                return true;
            case PacketTypes.NpcUpdate:
            case PacketTypes.NpcItemStrike:
            case PacketTypes.NpcStrike:
            case PacketTypes.NpcAddBuff:
            case PacketTypes.NpcUpdateBuff:
            case PacketTypes.UpdateNPCName:
            case PacketTypes.UpdateNPCHome:
            case PacketTypes.NpcTeleportPortal:
            case PacketTypes.NpcHurtByDebuff:
                kind = SceneEntityKind.Npc;
                return true;
            case PacketTypes.ProjectileNew:
                kind = SceneEntityKind.Projectile;
                return true;
            default:
                kind = default;
                return false;
        }
    }
}
