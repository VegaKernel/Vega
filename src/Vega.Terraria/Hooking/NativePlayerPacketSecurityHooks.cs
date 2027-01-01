using static Vega.Contracts.Localization.VegaText;
using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using TerrariaRuntime;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;

namespace Vega.Terraria.Hooking;

/// <summary>
/// Owns Vega-native inbound packet security and gameplay policy checks.
/// </summary>
internal sealed class NativePlayerPacketSecurityHooks : IDisposable
{
    private readonly InventoryPreviews? previews;
    private readonly IPacketProcessor<PacketView> packetProcessor;
    private readonly TerrariaConnectionMetadataRegistry connectionMetadata;
    private readonly IOperationsLogger logger;
    private readonly INetworkMetricsRecorder metrics;
    private readonly RejectedContentStateCorrection contentCorrection = new();
    private readonly ISecuritySignalRecorder securitySignals;
    private readonly IPacketProcessor<PacketView>? joinInventoryPolicy;
    private bool attached;

    public NativePlayerPacketSecurityHooks(
        IPacketProcessor<PacketView> packetProcessor,
        TerrariaConnectionMetadataRegistry connectionMetadata,
        IOperationsLogger logger,
        INetworkMetricsRecorder metrics,
        ISecuritySignalRecorder securitySignals,
        IPacketProcessor<PacketView>? joinInventoryPolicy = null,
        InventoryPreviews? previews = null)
    {
        this.packetProcessor = packetProcessor ??
            throw new ArgumentNullException(nameof(packetProcessor));
        this.connectionMetadata = connectionMetadata ??
            throw new ArgumentNullException(nameof(connectionMetadata));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        this.securitySignals = securitySignals ??
            throw new ArgumentNullException(nameof(securitySignals));
        this.joinInventoryPolicy = joinInventoryPolicy;
        this.previews = previews;
    }

    public void Attach()
    {
        if (attached)
        {
            return;
        }

        Hooks.MessageBuffer.GetData += OnReceiveData;
        attached = true;
    }

    public void Dispose()
    {
        if (!attached)
        {
            return;
        }

        Hooks.MessageBuffer.GetData -= OnReceiveData;
        attached = false;
    }

    private void OnReceiveData(object? sender, Hooks.MessageBuffer.GetDataEventArgs args)
    {
        if (args.Result == HookResult.Cancel)
        {
            // Rate and character-readiness hooks run before this handler.
            AcknowledgeCancelledHit(args);
            return;
        }

        int slot = args.Instance.whoAmI;
        TerrariaConnectionState connectionState = GetConnectionState(slot);
        int payloadLength = args.GetPayloadLength();
        if (connectionState == TerrariaConnectionState.FullyConnected && previews is { Active: true } &&
            ((uint)args.ReadOffset > (uint)args.Instance.readBuffer.Length ||
             (uint)payloadLength > (uint)(args.Instance.readBuffer.Length - args.ReadOffset) ||
             previews.Blocks(slot, (PacketTypes)args.PacketId, args.Instance.readBuffer.AsSpan(args.ReadOffset, payloadLength))))
        {
            args.Result = HookResult.Cancel;
            AcknowledgeCancelledHit(args);
            return;
        }
        try
        {
            // Old-world traffic can arrive even before Dimensions forwards the player's IP.
            // Drop it without executing commands or replaying edits in the destination world.
            ReadOnlySpan<byte> payload = args.Instance.readBuffer.AsSpan(args.ReadOffset, payloadLength);
            if (IsJoiningPing(connectionState, args.PacketId, payloadLength) ||
                (IsInFlightGameplay(connectionState, (PacketTypes)args.PacketId, payload) &&
                 connectionMetadata.IsDimensionsTransport(TryGetRemoteEndpoint(args))))
            {
                args.Result = HookResult.Cancel;
                return;
            }
            ConnectionMetadataObservation metadata = connectionMetadata.ObserveInboundDetailed(
                args.PacketId,
                payload,
                slot,
                connectionState,
                // The registry only needs a transport endpoint when interpreting
                // a forwarding-metadata packet. Ordinary gameplay never formats
                // the socket address; admission/rejection still resolve it explicitly.
                args.PacketId == (byte)PacketTypes.Placeholder ? TryGetRemoteEndpoint(args) : null);
            if (metadata.Decision.Kind != PacketDecisionKind.Allow)
            {
                RecordRejection(args, slot, metadata.Decision);
                return;
            }

            if (metadata.Consumed)
            {
                args.Result = HookResult.Cancel;
                return;
            }

            if (ShouldApplyAdmission(connectionState, args.PacketId))
            {
                PacketProcessingDecision decision = connectionMetadata.ValidateWorldAdmission(slot);
                if (decision.Kind != PacketDecisionKind.Allow)
                {
                    RecordRejection(args, slot, decision);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            logger.Log(
                OperationsLogLevel.Error,
                "connection-metadata",
                ServerText($"Connection metadata parsing failed for packet {args.PacketId}, slot {slot}; packet rejected."),
                ex);
            RecordRejection(
                args,
                slot,
                new PacketProcessingDecision(
                    PacketDecisionKind.Reject,
                    "connection_metadata.parse_failed"));
            return;
        }

        bool preWorldInventory = ShouldApplyPreWorldInventory(connectionState, args.PacketId);
        var processor = ShouldApplySecurity(connectionState, args.PacketId) ? packetProcessor
            : preWorldInventory ? joinInventoryPolicy : null;
        if (processor is null)
        {
            return;
        }

        try
        {
            if (args.PacketId == (byte)PacketTypes.PlayerBuff &&
                connectionMetadata.CanRedirectToDimension(slot, TryGetRemoteEndpoint(args)))
                payloadLength = CompactForwardedBuffs(args.Instance.readBuffer.AsSpan(args.ReadOffset, payloadLength),
                    TerrariaPacketSecurityLimits.BuffSlotCount);
            PacketProcessingDecision decision = MultiplicityPacketProcessing.ProcessInboundPayload(
                args.PacketId,
                args.Instance.readBuffer,
                args.ReadOffset,
                payloadLength,
                new ConnectionId(slot),
                new PlayerId(slot),
                processor,
                DateTimeOffset.UtcNow);

            // Vanilla copies this bit back to Player.ghost. A movement packet already in flight
            // must neither undo an SSC toggle nor revive a ghost mode the server just revoked.
            if (decision.Kind == PacketDecisionKind.Allow && args.PacketId == (byte)PacketTypes.PlayerUpdate &&
                payloadLength >= 3 && global::Terraria.Main.ServerSideCharacter &&
                (uint)slot < (uint)global::Terraria.Main.player.Length &&
                global::Terraria.Main.player[slot] is { active: true, dead: false } live)
            {
                ref byte flags = ref args.Instance.readBuffer[args.ReadOffset + 2];
                const byte ghost = (byte)UpdatePlayerMovementFlags.IsGhost;
                flags = (byte)((flags & ~ghost) | (live.ghost ? ghost : 0));
            }
            if (decision.Kind == PacketDecisionKind.Handled)
            {
                args.Result = HookResult.Cancel;
                AcknowledgeCancelledHit(args);
            }
            else if (decision.Kind != PacketDecisionKind.Allow)
            {
                RecordRejection(args, slot, decision);
            }
            else
            {
                metrics.RecordSecurityDecision(decision);
            }
        }
        catch (Exception ex)
        {
            if (preWorldInventory || (PacketTypes)args.PacketId is PacketTypes.PlayerSlot or PacketTypes.SyncLoadout)
            {
                logger.Log(OperationsLogLevel.Error, "packet-security", ServerText("Initial character synchronization could not be validated."), ex);
                RecordRejection(args, slot, PacketProcessingDecision.Reject("packet.inventory.validation_failed"));
                return;
            }
            if (PacketPipelineClassification.Get(args.PacketId).Family is PacketFamily.WorldInteraction or PacketFamily.Chest or PacketFamily.TileEntity)
            {
                RecordRejection(args, slot, PacketProcessingDecision.Reject("packet.world.validation_failed"));
                logger.Log(OperationsLogLevel.Error, "packet-security", ServerText($"World interaction {args.PacketId} could not be validated."), ex);
                return;
            }
            // Packet policy is an additional Vega guard, not the Terraria connection state machine.
            // A policy bug must not strand a client or tear down MessageBuffer.GetData.
            logger.Log(
                OperationsLogLevel.Error,
                "packet-security",
                ServerText($"Inbound packet security failed for packet {args.PacketId}, slot {slot}, state {connectionState}; vanilla processing continues."),
                ex);
        }
    }

    private static void AcknowledgeCancelledHit(Hooks.MessageBuffer.GetDataEventArgs args)
    {
        if (args.PacketId == (byte)PacketTypes.NpcStrike && args.GetPayloadLength() == 10 &&
            NativeGameplayReadinessHooks.IsFullyConnected(args.Instance.whoAmI))
            global::Terraria.NetMessage.TrySendData((int)PacketTypes.DamageNPCAck, args.Instance.whoAmI);
    }

    private void RecordRejection(
        Hooks.MessageBuffer.GetDataEventArgs args,
        int slot,
        PacketProcessingDecision decision)
    {
        args.Result = HookResult.Cancel;
        TerrariaConnectionState connectionState = GetConnectionState(slot);
        metrics.RecordSecurityDecision(decision);
        if (connectionState == TerrariaConnectionState.FullyConnected &&
            RejectedContentStateCorrection.ShouldRestore((PacketTypes)args.PacketId, decision.Reason))
        {
            try
            {
                if (MultiplicityPacketProcessing.TryParseInboundPayload(args.PacketId, args.Instance.readBuffer,
                    args.ReadOffset, args.GetPayloadLength(), out var rejected))
                    contentCorrection.Restore(rejected, slot, decision.Reason);
            }
            catch (Exception ex)
            {
                logger.Log(OperationsLogLevel.Warning, "packet-security", ServerText($"Client state correction failed for slot {slot}; the prohibited action remains rejected."), ex);
            }
        }
        ConnectionMetadataSnapshot connection = connectionMetadata.Snapshot(
            slot,
            TryGetRemoteEndpoint(args),
            connectionState);
        securitySignals.Record(new SecuritySignal(
            DateTimeOffset.UtcNow,
            new ConnectionId(slot),
            args.PacketId,
            decision.Kind,
            decision.Reason ?? "packet.unspecified",
            connection.TransportEndpoint,
            connection.EffectiveEndpoint,
            connection.ForwardingProvenance));
        logger.Log(
            decision.Kind == PacketDecisionKind.Violation
                ? OperationsLogLevel.Warning
                : OperationsLogLevel.Debug,
            "packet-security",
            ServerText($"Inbound packet {args.PacketId} from slot {slot}: {decision.Kind} ({decision.Reason ?? "no-reason"})."));
        if (decision.Disconnect || ShouldTerminateConnection(connectionState, decision.Kind))
        {
            TerminateConnection(slot, decision.Reason);
        }
    }

    private void TerminateConnection(int slot, string? reason)
    {
        if ((uint)slot >= (uint)global::Terraria.Netplay.Clients.Length)
        {
            return;
        }

        global::Terraria.RemoteClient? client = global::Terraria.Netplay.Clients[slot];
        if (client is null || !client.IsConnected())
        {
            return;
        }

        try
        {
            global::Terraria.NetMessage.BootPlayer(
                slot,
                global::Terraria.Localization.NetworkText.FromLiteral(reason switch
                {
                    string limit when limit.StartsWith("packet.rate_limit.", StringComparison.Ordinal) => GetText("Gameplay action rate limit exceeded."),
                    "admission.whitelist" => GetText("This server requires a whitelisted IP address."),
                    "admission.whitelist_unavailable" => GetText("The shared whitelist is temporarily unavailable. Contact the server operator."),
                    _ => GetText("Invalid connection handshake.")
                }));
        }
        catch (Exception ex)
        {
            client.RequestTermination(GetText("Connection rejected"));
            logger.Log(
                OperationsLogLevel.Warning,
                "packet-security",
                ServerText($"Could not send the disconnect packet to slot {slot}. Closing the connection."),
                ex);
        }
    }

    private static string? TryGetRemoteEndpoint(Hooks.MessageBuffer.GetDataEventArgs args) =>
        (uint)args.Instance.whoAmI < (uint)global::Terraria.Netplay.Clients.Length
            ? GetRemoteEndpoint(global::Terraria.Netplay.Clients[args.Instance.whoAmI]?.Socket) : null;

    internal static string? GetRemoteEndpoint(global::Terraria.Net.Sockets.ISocket? socket)
    {
        try
        {
            return socket?.GetRemoteAddress()?.GetIdentifier();
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static bool ShouldApplySecurity(TerrariaConnectionState connectionState, byte packetId) =>
        connectionState >= TerrariaConnectionState.FullyConnected && IsProcessedPacket(packetId);

    internal static bool ShouldApplyPreWorldInventory(TerrariaConnectionState connectionState, byte packetId) =>
        connectionState >= TerrariaConnectionState.ProtocolAccepted && connectionState < TerrariaConnectionState.FullyConnected &&
        (PacketTypes)packetId is PacketTypes.PlayerSlot or PacketTypes.SyncLoadout;

    internal static bool IsInFlightGameplay(TerrariaConnectionState state, PacketTypes type, ReadOnlySpan<byte> payload)
    {
        if (state is < TerrariaConnectionState.ProtocolAccepted or >= TerrariaConnectionState.FullyConnected)
            return false;

        // Preserve vanilla join packets, including player state that is also sent during play.
        if ((byte)type <= (byte)PacketTypes.PlayerSpawn || type is
            PacketTypes.PlayerHp or PacketTypes.PlayerMana or PacketTypes.PlayerBuff or PacketTypes.SyncLoadout or
            PacketTypes.PasswordSend or PacketTypes.Placeholder or PacketTypes.ClientUUID or PacketTypes.SocialHandshake or
            PacketTypes.HostToken or PacketTypes.PlayerPlatformInfo)
            return false;

        if (type == PacketTypes.LoadNetModule)
            return payload.Length >= 2 &&
                System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(payload) == (ushort)NetworkModuleTypes.NetTextModule;

        // The client sends this empty marker after synchronizing inventory changes in the old world.
        if (type == PacketTypes.ClientSyncedInventory) return payload.IsEmpty;
        return IsProcessedPacket((byte)type) || type is
            PacketTypes.CustomServerAck or PacketTypes.UpdateMinionTarget or PacketTypes.MinionAttackTargetUpdate or
            PacketTypes.EffectHeal or PacketTypes.EffectMana or PacketTypes.PlayerAddBuff or PacketTypes.PlayerDodge or
            PacketTypes.NpcHurtByDebuff or PacketTypes.ItemUseSound or PacketTypes.RequestSection;
    }

    internal static bool IsJoiningPing(TerrariaConnectionState state, byte packetId, int payloadLength) =>
        packetId == (byte)PacketTypes.Ping && payloadLength == 0 &&
        state is >= TerrariaConnectionState.ProtocolAccepted and < TerrariaConnectionState.FullyConnected;

    internal static bool ShouldApplyAdmission(TerrariaConnectionState connectionState, byte packetId) =>
        connectionState < TerrariaConnectionState.FullyConnected && packetId == global::Terraria.ID.MessageID.RequestWorldData;

    internal static bool ShouldTerminateConnection(
        TerrariaConnectionState connectionState,
        PacketDecisionKind decisionKind) =>
        connectionState < TerrariaConnectionState.FullyConnected &&
        decisionKind is PacketDecisionKind.Reject or PacketDecisionKind.Violation;

    private static TerrariaConnectionState GetConnectionState(int slot)
    {
        if ((uint)slot >= (uint)global::Terraria.Netplay.Clients.Length)
        {
            return TerrariaConnectionState.PasswordChallenge;
        }

        int state = global::Terraria.Netplay.Clients[slot]?.State ??
            (int)TerrariaConnectionState.PasswordChallenge;
        return (TerrariaConnectionState)state;
    }

    private static bool IsProcessedPacket(byte packetId) =>
        PacketPipelineClassification.Get(packetId).SecurityProcessed;
    // Dimensions blockInvis replaces an entry with zero, which Terraria treats as the end of the list.
    // Keep the final terminator and validate the compacted IDs through the normal packet policy.
    internal static int CompactForwardedBuffs(Span<byte> payload, int capacity)
    {
        if (payload.Length < 5 || (payload.Length & 1) == 0 || payload.Length / 2 > capacity + 1 ||
            payload[^1] != 0 || payload[^2] != 0) return payload.Length;
        int next = 1;
        for (int i = 1; i < payload.Length - 2; i += 2)
        {
            if ((payload[i] | payload[i + 1]) == 0) continue;
            if (next != i)
            {
                payload[next] = payload[i];
                payload[next + 1] = payload[i + 1];
            }
            next += 2;
        }
        if (next != payload.Length - 2) payload[next..].Clear();
        return next + 2;
    }

}
