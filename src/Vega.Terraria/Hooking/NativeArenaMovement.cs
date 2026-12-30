using Microsoft.Xna.Framework;
using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using TerrariaRuntime;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Native = global::Terraria;

namespace Vega.Terraria.Hooking;

/// <summary>Enforces the physical L1 boundary on the game thread, including native movement between packets.</summary>
internal sealed class NativeArenaMovement(ISceneVisibilityRuntime rooms, TerrariaPlayerBoundary players, WorldId world) : IDisposable
{
    private readonly record struct Anchor(long Admission, Vector2 Position);
    private Anchor?[]? anchors;
    private bool attached;

    internal void Attach()
    {
        if (attached) return;
        players.Opened += OnOpened;
        Hooks.MessageBuffer.GetData += Receive;
        Hooks.Main.DedicatedTickCompleted += Reconcile;
        attached = true;
    }

    public void Dispose()
    {
        if (!attached) return;
        players.Opened -= OnOpened;
        Hooks.MessageBuffer.GetData -= Receive;
        Hooks.Main.DedicatedTickCompleted -= Reconcile;
        anchors = null;
        attached = false;
    }

    private void OnOpened(PlayerSessionOpened session)
    {
        if (anchors is { } positions && (uint)session.PlayerId.Slot < positions.Length)
            positions[session.PlayerId.Slot] = null;
    }

    private void Receive(object? sender, Hooks.MessageBuffer.GetDataEventArgs args)
    {
        if (args.Result == HookResult.Cancel || !rooms.HasArenas ||
            (PacketTypes)args.PacketId is not (PacketTypes.PlayerUpdate or PacketTypes.Teleport or
                PacketTypes.PlayerTeleportPortal or PacketTypes.TeleportationPotion)) return;
        int slot = args.Instance.whoAmI;
        if (!players.IsGameThread || !NativeGameplayReadinessHooks.IsFullyConnected(slot) ||
            Native.Main.player[slot] is not { active: true, dead: false } player) return;
        if (!MultiplicityPacketProcessing.TryParseInboundPayload(args.PacketId, args.Instance.readBuffer,
            args.ReadOffset, args.GetPayloadLength(), out var packet))
        {
            args.Result = HookResult.Cancel;
            return;
        }
        switch (packet.PacketType)
        {
            case PacketTypes.PlayerUpdate:
                var move = packet.AsPlayerUpdateView();
                if (Fits(player, move.PositionX, move.PositionY)) return;
                break;
            case PacketTypes.PlayerTeleportPortal:
                var portal = packet.AsPlayerTeleportPortalView();
                if (Fits(player, portal.NewPositionX, portal.NewPositionY)) return;
                break;
            case PacketTypes.Teleport:
                var jump = packet.AsTeleportView();
                if (jump.Operation == TeleportOperation.Acknowledge) return;
                if (jump.Operation == TeleportOperation.Npc)
                {
                    args.Result = HookResult.Cancel;
                    return;
                }
                var destination = jump.UseCurrentEntityPosition ? player.position : new Vector2(jump.X, jump.Y);
                if (Fits(player, destination.X, destination.Y)) return;
                break;
            case PacketTypes.TeleportationPotion:
                // Vanilla chooses a destination anywhere in the world, including for conches.
                if (rooms.GetArenaAdmission(world, new(slot)) == 0) return;
                break;
        }
        args.Result = HookResult.Cancel;
        // Native packet 65 increments the expected acknowledgement count. Old movement
        // arriving during an arena transfer must not keep adding to that count.
        if (player.unacknowledgedTeleports <= 0 && Fits(player, player.position.X, player.position.Y))
        {
            player.velocity = Vector2.Zero;
            Native.NetMessage.TrySendData((int)PacketTypes.Teleport, slot, -1, null, 0, slot, player.position.X, player.position.Y, 1);
        }
    }

    private bool Fits(Native.Player player, float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y) || x < 0 || y < 0 ||
            x > Native.Main.rightWorld || y > Native.Main.bottomWorld) return false;
        int left = (int)(x / 16), top = (int)(y / 16);
        int right = (int)MathF.Ceiling((x + player.width) / 16);
        int bottom = (int)MathF.Ceiling((y + player.height) / 16);
        return rooms.CanAccessArea(world, new(player.whoAmI), new(left, top, right - left, bottom - top));
    }

    private void Reconcile(TimeSpan elapsed)
    {
        if (!rooms.HasArenas) { anchors = null; return; }
        if (!players.IsGameThread) return;
        var positions = anchors ??= new Anchor?[Native.Main.maxPlayers];
        for (int slot = 0; slot < positions.Length && slot < Native.Main.player.Length; slot++)
        {
            ref var saved = ref positions[slot];
            if (Native.Main.player[slot] is not { active: true, dead: false } player ||
                !NativeGameplayReadinessHooks.IsFullyConnected(slot))
            {
                saved = null;
                continue;
            }
            long admission = rooms.GetArenaAdmission(world, new(slot));
            if (Fits(player, player.position.X, player.position.Y))
            {
                saved = new Anchor(admission, player.position);
                continue;
            }
            // A newly joined or respawned character may still be waiting for plugin admission.
            // Never move it to an old room, a previous slot occupant's position or an invented spawn.
            if (saved is not { } anchor || anchor.Admission != admission || !Fits(player, anchor.Position.X, anchor.Position.Y))
            {
                saved = null;
                continue;
            }
            // Reject the simulation step. Player.Teleport would also process pressure
            // plates at the invalid origin and grant environmental immunity.
            player.position = player.oldPosition = anchor.Position;
            player.velocity = Vector2.Zero;
            if (player.unacknowledgedTeleports <= 0)
                Native.NetMessage.TrySendData((int)PacketTypes.Teleport, -1, -1, null, 0, slot, anchor.Position.X, anchor.Position.Y, 1);
        }
    }
}
