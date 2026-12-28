using System.Buffers.Binary;
using Multiplicity.Packets;
using Vega.Contracts.Players;
using static Vega.Contracts.Localization.VegaText;
using Slots = Vega.Contracts.Players.CharacterInventorySlots;
using Native = Terraria;

namespace Vega.Terraria.Players;

/// <summary>Private SSC packet projection. Only the game thread touches the table or the native player.</summary>
internal sealed class InventoryPreviews
{
    private readonly Preview?[] entries = new Preview[Native.Main.maxPlayers];
    private int count;
    internal bool Active => count != 0;

    private sealed class Preview(PlayerSnapshot player, TerrariaPlayerBoundary directory, CancellationToken activation,
        Func<bool> authenticated) : IDisposable
    {
        internal readonly PlayerSnapshot Player = player;
        internal readonly TerrariaPlayerBoundary Directory = directory;
        private readonly long until = Environment.TickCount64 + 60_000;
        private volatile bool closed;
        internal long RestoringAt;
        internal bool Failed;
        internal bool Closing => closed || activation.IsCancellationRequested || Environment.TickCount64 >= until || !authenticated();
        public void Dispose() => closed = true;
    }

    internal IDisposable? Begin(PlayerSnapshot viewer, TerrariaPlayerBoundary players, CancellationToken activation, Func<bool> authenticated)
    {
        int slot = viewer.Id.Slot;
        if (entries[slot] is not null || activation.IsCancellationRequested || !authenticated()) return null;
        var entry = new Preview(viewer, players, activation, authenticated);
        entries[slot] = entry;
        count++;
        return entry;
    }

    internal void Remove(int slot, PlayerSessionId session)
    {
        if ((uint)slot >= (uint)entries.Length || entries[slot]?.Player.SessionId != session) return;
        entries[slot] = null;
        count--;
    }

    // Client slot echoes, drops, item uses, crafting and container operations must not publish preview items.
    internal bool Blocks(int slot, PacketTypes type, ReadOnlySpan<byte> payload) =>
        (uint)slot < (uint)entries.Length && entries[slot] is { } view &&
        view.Directory.TryGetSessionPlayer(view.Player, out _) && !Allowed(slot, type, payload);

    internal static bool Allowed(int slot, PacketTypes type, ReadOnlySpan<byte> payload) => type switch
    {
        PacketTypes.Ping => true,
        PacketTypes.PlayerDeathV2 or PacketTypes.PlayerHurtV2 or PacketTypes.PlayerHp =>
            !payload.IsEmpty && payload[0] == slot,
        PacketTypes.Teleport => !payload.IsEmpty && (payload[0] & 3) == (int)TeleportOperation.Acknowledge,
        PacketTypes.LoadNetModule => payload.Length >= 2 &&
            BinaryPrimitives.ReadUInt16LittleEndian(payload) == (ushort)NetworkModuleTypes.NetTextModule,
        _ => false
    };

    internal void Update()
    {
        if (!Active) return;
        for (int slot = 0; slot < entries.Length; slot++)
        {
            if (entries[slot] is not { } view || view.Player.SessionId is not { } session) continue;
            if (!view.Directory.TryGetSessionPlayer(view.Player, out var live))
            {
                Remove(slot, session);
                continue;
            }
            if (view.RestoringAt != 0)
            {
                if (!view.Failed && live.unacknowledgedTeleports == 0) Remove(slot, session);
                else if (Environment.TickCount64 - view.RestoringAt >= 10_000) Disconnect(view);
                continue;
            }
            if (!live.dead && !view.Closing) continue;
            try
            {
                // The client can move a preview item to equipment, the mouse or a bank. Restore ALL slots
                // from the current character, then wait for an ordered client acknowledgement before unlocking.
                TerrariaSandboxSscCharacterAdapter.SyncInventory(live, broadcast: false);
                int before = live.unacknowledgedTeleports;
                Native.NetMessage.SendData((int)PacketTypes.Teleport, slot, -1, null, 0, slot, live.position.X, live.position.Y, 1);
                if (live.unacknowledgedTeleports <= before) Disconnect(view);
                else view.RestoringAt = Environment.TickCount64;
            }
            catch (Exception) { Disconnect(view); }
        }
    }

    private static void Disconnect(Preview view)
    {
        view.Failed = true;
        view.RestoringAt = Environment.TickCount64;
        _ = view.Directory.KickAsync(view.Player, ForPlayer(view.Player.Id, "Inventory sync failed. Please reconnect."));
    }
}

public sealed partial class TerrariaPlayerInventoryService
{
    public ValueTask<IDisposable?> PreviewBackpackAsync(PlayerSnapshot viewer, IReadOnlyList<InventorySlotReplacement> items,
        CancellationToken activation, CancellationToken cancellationToken)
    {
        if (items.Count != Slots.MainCount - 1 || viewer.SessionId is null || Epoch(viewer) is not { } epoch)
            return ValueTask.FromResult<IDisposable?>(null);
        var snapshot = new InventorySlotReplacement[Slots.MainCount - 1];
        for (int i = 0; i < snapshot.Length; i++) snapshot[i] = items[i];
        return DispatchAsync<IDisposable?>("inventory.preview", () =>
        {
            if (!Native.Main.ServerSideCharacter || !players.TryGetSessionPlayer(viewer, out var live) ||
                live.dead || live.chest != -1 || live.unacknowledgedTeleports != 0 ||
                !live.inventory[Slots.MainCount - 1].IsAir || characterReady?.Invoke(viewer) == false) return null;
            for (int i = 0; i < snapshot.Length; i++)
                if (snapshot[i].Slot != i || !TryPrepareReplacement(snapshot[i], out _)) return null;
            var bytes = EncodePreview(viewer.Id.Slot, snapshot);
            var lease = players.Previews.Begin(viewer, players, activation, () => Epoch(viewer) == epoch);
            if (lease is null) return null;
            try
            {
                if (TrySendGuiBytes(viewer, bytes)) return lease;
                lease.Dispose();
                return null;
            }
            catch { lease.Dispose(); throw; }
        }, cancellationToken);
    }

    internal static byte[] EncodePreview(int recipient, InventorySlotReplacement[] items)
    {
        using var stream = new MemoryStream(items.Length * 12);
        var packet = new PlayerSlot { PlayerId = checked((byte)recipient) };
        foreach (var item in items)
        {
            packet.SlotId = checked((short)item.Slot);
            packet.Stack = checked((short)item.Stack);
            packet.ItemNetId = checked((short)item.ItemType);
            packet.Prefix = item.Prefix;
            packet.ItemFlags = item.Favorited ? (byte)1 : (byte)0;
            packet.ToStream(stream);
        }
        return stream.ToArray();
    }
}
