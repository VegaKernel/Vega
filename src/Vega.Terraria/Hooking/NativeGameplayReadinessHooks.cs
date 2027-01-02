using static Vega.Contracts.Localization.VegaText;
using System.Buffers.Binary;
using Multiplicity.Packets;
using TerrariaRuntime;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Native = global::Terraria;

namespace Vega.Terraria.Hooking;

/// <summary>Opt-in direct gameplay admission, distinct from malformed-packet security and native synchronization.</summary>
internal sealed class NativeGameplayReadinessHooks(
    TerrariaPlayerBoundary players,
    Func<PlayerSnapshot, bool>? readiness,
    IOperationsLogger logger,
    bool authoritativeCharacters, ISceneVisibilityRuntime rooms, WorldId world) : IDisposable
{
    private bool attached;
    private int failureLogged;
    private Native.Player[]? candidates;
    private const int ItemsPerTick = 4;
    private const uint ReleaseRetryTicks = 200;
    private readonly PendingRelease[] releases = new PendingRelease[Native.Main.maxItems];
    private int nextItem;
    private uint tick;
    private readonly long[] nextLifeCorrection = new long[Native.Main.maxPlayers];

    private readonly record struct PendingRelease(Native.WorldItem Item, PlayerSessionId Session, uint SentAt,
        bool ClientReleased = false, int? Stock = null);

    // Only compare matching stacks at assignment and on a timed-out release.
    private static int Stock(int slot, Native.WorldItem drop)
    {
        var player = Native.Main.player[slot];
        int count = 0;
        foreach (var item in player.inventory)
            if (item.type == drop.type) count += item.stack;
        foreach (var item in player.bank4.item)
            if (item.type == drop.type) count += item.stack;
        return count;
    }

    public void Attach()
    {
        if (attached) return;
        Hooks.MessageBuffer.GetData += OnReceiveData;
        Hooks.NetMessage.SendData += OnReservation;
        Hooks.Main.DedicatedTickCompleted += RecheckReservations;
        attached = true;
    }

    public void Dispose()
    {
        if (!attached) return;
        Hooks.MessageBuffer.GetData -= OnReceiveData;
        Hooks.NetMessage.SendData -= OnReservation;
        Hooks.Main.DedicatedTickCompleted -= RecheckReservations;
        Array.Clear(releases);
        attached = false;
    }

    private void OnReceiveData(object? sender, Hooks.MessageBuffer.GetDataEventArgs args)
    {
        int slot = args.Instance.whoAmI;
        if (args.Result == HookResult.Cancel)
        {
            if ((PacketTypes)args.PacketId is PacketTypes.RemoveItemOwner or PacketTypes.SyncItemDespawn && players.IsGameThread)
                ObserveRejectedReply(args, slot);
            return;
        }
        if (readiness is null || (uint)slot >= (uint)global::Terraria.Netplay.Clients.Length) return;
        var state = (TerrariaConnectionState)(global::Terraria.Netplay.Clients[slot]?.State ?? 0);
        var packet = (PacketTypes)args.PacketId;
        if (!ShouldApply(state, packet) && !(authoritativeCharacters && ShouldApplyPendingCharacterSync(state, packet))) return;
        if (IsReady(slot))
        {
            if (authoritativeCharacters && packet == PacketTypes.PlayerHp && players.IsGameThread &&
                Native.Main.player[slot] is { active: true } live && IsStaleLife(live.statLifeMax, args.Instance.readBuffer,
                    args.ReadOffset, args.GetPayloadLength()))
            {
                args.Result = HookResult.Cancel;
                long now = Environment.TickCount64;
                if (now >= nextLifeCorrection[slot])
                {
                    nextLifeCorrection[slot] = now + 1000;
                    NetworkDeliveryMetrics.LifeCorrections.Add(1);
                    Native.NetMessage.TrySendData((int)PacketTypes.PlayerHp, slot, -1, null, slot);
                    logger.Log(OperationsLogLevel.Warning, "ssc", $"Rejected stale max HP for slot {slot}. Server max HP {live.statLifeMax}.");
                }
            }
            return;
        }
        if ((packet is PacketTypes.RemoveItemOwner or PacketTypes.SyncItemDespawn &&
            players.IsGameThread && AllowItemRelease(args, slot))) return;
        args.Result = HookResult.Cancel;
    }

    // PlayerHp contains the permanent life maximum, not the buff-adjusted statLifeMax2.
    // Damage, death and life crystals remain valid. A server reset changes live.statLifeMax first.
    internal static bool IsStaleLife(int current, byte[] packet, int offset, int length) =>
        length == 5 && (uint)offset <= (uint)packet.Length && packet.Length - offset >= length &&
        System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(packet.AsSpan(offset + 3)) < current;

    private static ReadOnlySpan<byte> ItemReply(Hooks.MessageBuffer.GetDataEventArgs args, int slot)
    {
        var buffer = args.Instance.readBuffer;
        int offset = args.ReadOffset, length = args.GetPayloadLength();
        if ((uint)offset > (uint)buffer.Length || (uint)length > (uint)(buffer.Length - offset)) return default;
        var payload = buffer.AsSpan(offset, length);
        return TerrariaInboundPacketRates.IsWorldItemAcknowledgement(args.PacketId, slot, payload) ? payload : default;
    }

    private static bool AllowItemRelease(Hooks.MessageBuffer.GetDataEventArgs args, int slot)
    {
        var payload = ItemReply(args, slot);
        if (payload.IsEmpty) return false;
        // The character may have logged out while the server was waiting for this
        // one-shot release. Continue through packet policies and vanilla ownership.
        if (args.PacketId == (byte)PacketTypes.RemoveItemOwner) return true;
        // A pickup crossed the readiness transition. The client has already cleared its
        // local copy, so it cannot reply to a later release request. Deny consumption,
        // return the reservation to the server and correct the predicting client.
        RejectedContentStateCorrection.ReturnPickup(slot, payload);
        return false;
    }

    private bool IsReady(int slot)
    {
        if (readiness is null) return true;
        try
        {
            return players.TryGet(new PlayerId(slot), out var player) && player is not null && readiness(player);
        }
        catch (Exception ex)
        {
            // A readiness check must not strand vanilla handshake or spam the log
            // with ordinary denied gameplay traffic while the character is loading.
            if (Interlocked.Exchange(ref failureLogged, 1) == 0)
                logger.Log(OperationsLogLevel.Error, "character-readiness", ServerText("Gameplay readiness check failed; direct gameplay remains blocked."), ex);
        }
        return false;
    }

    // Only the owning client can complete a pickup. Ghosts skip GrabItems and
    // server actors have no client to acknowledge a reservation.
    private bool Eligible(int slot, Native.WorldItem item) =>
        Native.Main.player[slot] is { active: true, dead: false, ghost: false } &&
        IsFullyConnected(slot) && !ServerPlayerActors.IsActorSlot(slot) && IsReady(slot) && CanSeeItem(slot, item);

    private bool CanSeeItem(int slot, Native.WorldItem item) =>
        !rooms.HasArenas || rooms.CanAccessArea(world, new(slot),
            new((int)(item.position.X / 16), (int)(item.position.Y / 16), 1, 1));

    private void ObserveRejectedReply(Hooks.MessageBuffer.GetDataEventArgs args, int slot)
    {
        var payload = ItemReply(args, slot);
        if (payload.IsEmpty) return;
        int index = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        ref var pending = ref releases[index];
        var item = Native.Main.item[index];
        if (item.instanced || !players.TryGet(new(slot), out var player) || player?.SessionId is not { } session) return;
        bool released = args.PacketId == (byte)PacketTypes.RemoveItemOwner;
        // A voluntary release can precede the first server request.
        if (released && item.timeSinceTheItemHasBeenReservedForSomeone > 0)
            pending = new(item, session, tick, ClientReleased: true);
        else if (pending.Item == item && pending.Session == session)
            pending = pending with { ClientReleased = released };
    }

    // Native ownership is only reconsidered every 300 ticks. Once it requests a release,
    // the counter is frozen at -1 until the owner's reply, even if that request was lost.
    private void RecheckReservations(TimeSpan elapsed)
    {
        if (!players.IsGameThread || Native.Main.netMode != 2) return;
        tick++;
        for (int n = 0; n < ItemsPerTick; n++)
        {
            int index = nextItem++;
            if (nextItem == releases.Length) nextItem = 0;
            ref var pending = ref releases[index];
            if (Native.Main.item[index] is not { active: true, instanced: false } item || item.whoAmI != index ||
                (uint)item.playerIndexTheItemIsReservedFor >= Native.Main.maxPlayers ||
                !IsFullyConnected(item.playerIndexTheItemIsReservedFor) ||
                Native.Main.player[item.playerIndexTheItemIsReservedFor] is not { active: true })
            {
                pending = default;
                continue;
            }
            int owner = item.playerIndexTheItemIsReservedFor;
            if (Native.Main.timeItemSlotCannotBeReusedFor[index] > 0 || item.timeToKeepReservation > 0 ||
                ServerPlayerActors.IsActorSlot(owner)) continue;
            if (item.timeSinceTheItemHasBeenReservedForSomeone >= 0)
            {
                // A player can log out of SSC without leaving the server or moving away.
                if (!Eligible(owner, item)) item.FindOwner(forceAssignToServer: true);
                else
                {
                    if (pending.ClientReleased && pending.Item == item &&
                        players.TryGet(new(owner), out var current) && current?.SessionId == pending.Session)
                        Native.NetMessage.TrySendData((int)PacketTypes.ItemOwner, owner, -1, null, index);
                    if (pending.ClientReleased) pending = pending with { ClientReleased = false };
                }
                continue;
            }
            if (pending.Item != item || unchecked(tick - pending.SentAt) < ReleaseRetryTicks ||
                !players.TryGet(new(owner), out var player) || player?.SessionId != pending.Session) continue;

            // A client clears its owner before sending 39 and ignores a bare retry.
            // Replay only metadata to that same owner. Never spawn an item or transfer
            // it on timeout. A matching inventory gain could be a pickup missing 151.
            if (!CanSeeItem(owner, item)) continue;
            if (pending.ClientReleased || pending.Stock is int stock && Eligible(owner, item) && Stock(owner, item) == stock)
            {
                pending = pending with { ClientReleased = false };
                Native.NetMessage.TrySendData((int)PacketTypes.ItemOwner, owner, -1, null, index);
            }
            Native.NetMessage.TrySendData((int)PacketTypes.RemoveItemOwner, owner, -1, null, index);
        }
    }

    // Vanilla sees a fully connected player before SSC has admitted their character.
    // Reconsider a new broadcast reservation before a pending client can pick it up locally.
    private void OnReservation(object? sender, Hooks.NetMessage.SendDataEventArgs args)
    {
        if (args.MsgType == (int)PacketTypes.RemoveItemOwner && args.Event == HookEvent.Before && players.IsGameThread &&
            (uint)args.RemoteClient < Native.Main.maxPlayers && (uint)args.Number < Native.Main.maxItems &&
            Native.Main.item[args.Number] is { active: true, instanced: false } drop &&
            drop.timeSinceTheItemHasBeenReservedForSomeone == -1 && args.RemoteClient == drop.playerIndexTheItemIsReservedFor &&
            players.TryGet(new(args.RemoteClient), out var recipient) && recipient?.SessionId is { } session)
        {
            ref var pending = ref releases[args.Number];
            pending = pending.Item == drop && pending.Session == session
                ? pending with { SentAt = tick }
                : new(drop, session, tick);
            return;
        }
        if (args.MsgType != (int)PacketTypes.ItemOwner || args.Event != HookEvent.Before ||
            args.Result == HookResult.Cancel || args.RemoteClient != -1 || args.IgnoreClient != -1 ||
            !players.IsGameThread || (uint)args.Number >= Native.Main.maxItems ||
            Native.Main.item[args.Number] is not { active: true, instanced: false } item || item.whoAmI != args.Number) return;
        releases[args.Number] = default;
        int owner = item.playerIndexTheItemIsReservedFor;
        if ((uint)owner >= Native.Main.maxPlayers) return;
        if (Eligible(owner, item))
        {
            RememberOwner(owner, item);
            return;
        }

        // Use the original slot numbers and Terraria's distance, inventory and magnet rules.
        // This fallback runs only when the original winner is ineligible.
        candidates ??= new Native.Player[Native.Main.maxPlayers];
        try
        {
            for (int i = 0; i < candidates.Length; i++)
                if (i != owner && Eligible(i, item))
                    candidates[i] = Native.Main.player[i];
            int next = item.FindOwnerCandidate(candidates, Native.NPC.sWidth);
            if (next != Native.Main.maxPlayers)
            {
                var player = candidates[next];
                int range = player.GetItemGrabRange(item);
                var reach = player.Hitbox;
                reach.Inflate(range, range);
                if (!reach.Intersects(item.Hitbox) && Native.Wiring.IsHopperInRangeOf(item)) next = Native.Main.maxPlayers;
            }
            item.playerIndexTheItemIsReservedFor = next;
            if (next != Native.Main.maxPlayers) RememberOwner(next, item);
            if (next == Native.Main.maxPlayers)
            {
                // Avoid trying the same unready recipient every five ticks.
                item.timeToKeepReservation = 30;
                args.Number2 = 0;
            }
        }
        finally { Array.Clear(candidates); }
    }

    private void RememberOwner(int owner, Native.WorldItem drop)
    {
        if (players.TryGet(new(owner), out var player) && player?.SessionId is { } session)
            releases[drop.whoAmI] = new(drop, session, tick, Stock: Stock(owner, drop));
    }

    internal static bool IsFullyConnected(int slot) => (uint)slot < (uint)global::Terraria.Netplay.Clients.Length &&
        global::Terraria.Netplay.Clients[slot]?.State == (int)TerrariaConnectionState.FullyConnected;

    internal static bool ShouldApplyPendingCharacterSync(TerrariaConnectionState state, PacketTypes packetType) =>
        state >= TerrariaConnectionState.WorldRequested && state <= TerrariaConnectionState.FullyConnected &&
        packetType is PacketTypes.PlayerSlot or PacketTypes.SyncLoadout or PacketTypes.PlayerHp or PacketTypes.PlayerMana or
            PacketTypes.PlayerInfo or PacketTypes.PlayerBuff or PacketTypes.NumberOfAnglerQuestsCompleted;

    internal static bool ShouldApply(TerrariaConnectionState state, PacketTypes packetType)
    {
        if (state != TerrariaConnectionState.FullyConnected) return false;

        // These synchronize native movement, character values, inventory and UI
        // rather than establish complete server-side character authority here.
        // Preserve inventory/health/respawn sync and chat for the vanilla client.
        if (packetType is PacketTypes.SyncPlayerChestIndex or PacketTypes.ChestOpen) return false;
        PacketFamily family = PacketPipelineClassification.Get(packetType).Family;
        if (family is PacketFamily.Item or PacketFamily.Projectile or PacketFamily.WorldInteraction or PacketFamily.Chest or PacketFamily.TileEntity)
            return true;

        return packetType is PacketTypes.NpcStrike or PacketTypes.NpcItemStrike or PacketTypes.NpcTalk or PacketTypes.NpcSpecial or
            PacketTypes.CatchNPC or PacketTypes.ReleaseNPC or PacketTypes.CompleteAnglerQuest or PacketTypes.NpcShopItem or
            PacketTypes.SpawnBossorInvasion or PacketTypes.CrystalInvasionStart or PacketTypes.ToggleParty or
            PacketTypes.WiredCannonShot or PacketTypes.ItemOwner or PacketTypes.TogglePvp or
            PacketTypes.PlayerTeam or PacketTypes.TeamChangeFromUI or PacketTypes.TeleportationPotion or PacketTypes.PlayerTeleportPortal or
            PacketTypes.PlayerHealOther;
    }
}
