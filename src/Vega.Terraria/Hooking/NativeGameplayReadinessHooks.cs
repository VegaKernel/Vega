using static Vega.Contracts.Localization.VegaText;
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

    public void Attach()
    {
        if (attached) return;
        if (readiness is not null) Hooks.MessageBuffer.GetData += OnReceiveData;
        Hooks.NetMessage.SendData += OnReservation;
        attached = true;
    }

    public void Dispose()
    {
        if (!attached) return;
        if (readiness is not null) Hooks.MessageBuffer.GetData -= OnReceiveData;
        Hooks.NetMessage.SendData -= OnReservation;
        attached = false;
    }

    private void OnReceiveData(object? sender, Hooks.MessageBuffer.GetDataEventArgs args)
    {
        int slot = args.Instance.whoAmI;
        if (args.Result == HookResult.Cancel || (uint)slot >= (uint)global::Terraria.Netplay.Clients.Length) return;
        var state = (TerrariaConnectionState)(global::Terraria.Netplay.Clients[slot]?.State ?? 0);
        var packet = (PacketTypes)args.PacketId;
        if (!ShouldApply(state, packet) && !(authoritativeCharacters && ShouldApplyPendingCharacterSync(state, packet))) return;
        if (IsReady(slot) || (packet is PacketTypes.RemoveItemOwner or PacketTypes.SyncItemDespawn &&
            players.IsGameThread && AllowItemRelease(args, slot))) return;
        args.Result = HookResult.Cancel;
    }

    private static bool AllowItemRelease(Hooks.MessageBuffer.GetDataEventArgs args, int slot)
    {
        var buffer = args.Instance.readBuffer;
        int offset = args.ReadOffset, length = args.GetPayloadLength();
        if ((uint)offset > (uint)buffer.Length || (uint)length > (uint)(buffer.Length - offset)) return false;
        var payload = buffer.AsSpan(offset, length);
        if (!TerrariaInboundPacketRates.IsWorldItemAcknowledgement(args.PacketId, slot, payload)) return false;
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

    private bool Eligible(int slot, Native.WorldItem item) =>
        (ServerPlayerActors.IsActorSlot(slot) || IsReady(slot)) &&
        (!rooms.HasArenas || rooms.CanAccessArea(world, new(slot),
            new((int)(item.position.X / 16), (int)(item.position.Y / 16), 1, 1)));

    // Vanilla sees a fully connected player before SSC has admitted their character.
    // Reconsider a new broadcast reservation before a pending client can pick it up locally.
    private void OnReservation(object? sender, Hooks.NetMessage.SendDataEventArgs args)
    {
        if (args.MsgType != (int)PacketTypes.ItemOwner || args.Event != HookEvent.Before ||
            args.Result == HookResult.Cancel || args.RemoteClient != -1 || args.IgnoreClient != -1 ||
            !players.IsGameThread || (uint)args.Number >= Native.Main.maxItems ||
            Native.Main.item[args.Number] is not { active: true, instanced: false } item) return;
        int owner = item.playerIndexTheItemIsReservedFor;
        if ((uint)owner >= Native.Main.maxPlayers || Eligible(owner, item)) return;

        // Use the original slot numbers and Terraria's distance, inventory and magnet rules.
        // This fallback runs only when the original winner is ineligible.
        candidates ??= new Native.Player[Native.Main.maxPlayers];
        try
        {
            for (int i = 0; i < candidates.Length; i++)
                if (i != owner && Native.Main.player[i] is { active: true, dead: false } player &&
                    Eligible(i, item))
                    candidates[i] = player;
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
            if (next == Native.Main.maxPlayers)
            {
                // Avoid trying the same unready recipient every five ticks.
                item.timeToKeepReservation = 30;
                args.Number2 = 0;
            }
        }
        finally { Array.Clear(candidates); }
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
