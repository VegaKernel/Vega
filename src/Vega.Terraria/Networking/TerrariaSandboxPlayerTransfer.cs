using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Accounts;
using Multiplicity.Packets;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Threading;
using Vega.Terraria.Players;

namespace Vega.Terraria.Networking;

public sealed class TerrariaSandboxPlayerTransfer(
    IGameThreadDispatcher dispatcher,
    TerrariaConnectionMetadataRegistry connections,
    ISandboxTransferAdmissionService admissions,
    ISandboxSscStore sscStore,
    ISandboxSscCharacterAdapter characterAdapter,
    TerrariaPlayerBoundary players,
    IPlayerAccountSessionService accounts,
    Func<SandboxTransferTicket, CancellationToken, ValueTask<SandboxPlayerTransferResult>> waitForArrival,
    Func<PlayerSnapshot, CancellationToken, ValueTask<bool>>? canDirect = null,
    Func<PlayerSnapshot, SandboxTransferTicket, CancellationToken, ValueTask<SandboxPlayerTransferResult>>? directTransfer = null) : ISandboxPlayerTransferBoundary
{
    public async ValueTask<bool> CanTransferAsync(PlayerSnapshot player, CancellationToken cancellationToken)
    {
        if (!dispatcher.IsGameThreadKnown) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await OnGameThreadAsync(() => ReadIdentity(player) is not null, deadline.Token).ConfigureAwait(false) ||
                canDirect is not null && await canDirect(player, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
        catch (IOException) { return false; }
    }

    public ValueTask<SandboxPlayerTransferResult> TransferAsync(
        PlayerId playerId,
        SandboxEndpoint endpoint,
        SandboxTransferTicket ticket,
        CancellationToken cancellationToken = default)
    {
        if (!players.TryGet(playerId, out var player) || player is null)
            return ValueTask.FromResult(new SandboxPlayerTransferResult(false, "sandbox.transfer.player_not_found"));
        return TransferAsync(player, endpoint, ticket, cancellationToken);
    }

    public async ValueTask<SandboxPlayerTransferResult> TransferAsync(PlayerSnapshot player, SandboxEndpoint endpoint, SandboxTransferTicket ticket, CancellationToken cancellationToken = default)
    {
        if (!dispatcher.IsGameThreadKnown) return new(false, "sandbox.transfer.dispatcher_unavailable");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        bool registered = false;
        try
        {
            var identity = await OnGameThreadAsync(() => ReadIdentity(player), token).ConfigureAwait(false);
            if (identity is null) return directTransfer is not null
                ? await directTransfer(player, ticket, token).ConfigureAwait(false) : new(false, "sandbox.transfer.not_eligible");
            string liveAccount = identity.Value.Binding?.AccountId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? $"guest:{player.Name}";
            if (liveAccount != ticket.AccountId) return new(false, "sandbox.transfer.account_changed");

            if (ticket.SscLeaseId is Guid lease)
            {
                var capture = await characterAdapter.CaptureAsync(player, token).ConfigureAwait(false);
                if (!capture.Succeeded || capture.Payload is null) return new(false, capture.ErrorCode ?? "sandbox.ssc.capture_failed");
                var staged = await Task.Run(() => sscStore.StageTransferState(lease, ticket.AccountId, capture.Payload,
                    DateTimeOffset.UtcNow), token).ConfigureAwait(false);
                if (!staged.Accepted) return new(false, staged.ErrorCode);
            }

            byte[] packet = DimensionsTransferPacket.Create(endpoint);
            var admission = await Task.Run(() => admissions.Register(ticket, identity.Value.Endpoint,
                identity.Value.Uuid, DateTimeOffset.UtcNow), token).ConfigureAwait(false);
            if (!admission.Accepted) return new(false, admission.ErrorCode);
            registered = true;
            bool sent = await OnGameThreadAsync(() =>
            {
                if (ReadIdentity(player) != identity) return false;
                global::Terraria.Netplay.Clients[player.Id.Slot].Socket.AsyncSend(packet, 0, packet.Length, static _ => { });
                return true;
            }, token).ConfigureAwait(false);
            if (!sent) return new(false, "sandbox.transfer.player_not_found");
            // The proxy now owns the switch. A lost acknowledgement cannot undo a committed character.
            registered = false;
            return await waitForArrival(ticket, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new(false, "sandbox.transfer.cancelled"); }
        catch (IOException) { return new(false, "sandbox.transfer.io_failed"); }
        finally
        {
            if (registered) await Task.Run(() => admissions.Withdraw(ticket.TicketId)).ConfigureAwait(false);
        }
    }

    private (string Endpoint, string Uuid, PlayerAccountBinding? Binding)? ReadIdentity(PlayerSnapshot player)
    {
        if (!players.TryGetSessionPlayer(player, out _) ||
            global::Terraria.Netplay.Clients[player.Id.Slot] is not { IsActive: true } client) return null;
        var metadata = connections.Snapshot(player.Id.Slot, client.Socket.GetRemoteAddress().GetIdentifier(),
            TerrariaConnectionState.FullyConnected);
        return metadata.ForwardingProvenance == ConnectionForwardingProvenance.TrustedForwarder &&
            !string.IsNullOrWhiteSpace(metadata.EffectiveEndpoint) && !string.IsNullOrWhiteSpace(metadata.ClientUuid)
            ? (metadata.EffectiveEndpoint, metadata.ClientUuid, accounts.TryGetBinding(player, out var binding) ? binding : null) : null;
    }

    private async Task<T> OnGameThreadAsync<T>(Func<T> operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (dispatcher.IsGameThread) return operation();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        int claimed = 0;
        using var registration = token.Register(() =>
        {
            if (Interlocked.Exchange(ref claimed, 1) == 0) completion.TrySetCanceled(token);
        });
        if (!dispatcher.TryPost("sandbox.transfer", () =>
        {
            if (Interlocked.Exchange(ref claimed, 1) != 0) return;
            try { completion.TrySetResult(operation()); }
            catch (Exception ex) { completion.TrySetException(ex); }
        })) throw new IOException(GetText("Game-thread transfer queue unavailable."));
        return await completion.Task.ConfigureAwait(false);
    }
}

public static class DimensionsTransferPacket
{
    internal static byte[]? TryCreateNamed(string? serverName)
    {
        if (serverName is not { Length: >= 1 and <= 64 }) return null;
        foreach (char c in serverName)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) return null;

        // Subtype 2 uses BinaryWriter's length-prefixed UTF-8 string. A bounded ASCII key has a one-byte prefix.
        byte[] packet = new byte[6 + serverName.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(packet, (ushort)packet.Length);
        packet[2] = (byte)PacketTypes.Placeholder;
        packet[3] = 2;
        packet[5] = (byte)serverName.Length;
        System.Text.Encoding.ASCII.GetBytes(serverName, packet.AsSpan(6));
        return packet;
    }

    public static byte[] Create(SandboxEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (string.IsNullOrWhiteSpace(endpoint.Host) || endpoint.Port is < 1 or > 65535)
        {
            throw new ArgumentException(GetText("Dimensions transfer endpoint is invalid."), nameof(endpoint));
        }

        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            stream.Position = 2;
            writer.Write((byte)PacketTypes.Placeholder);
            writer.Write((short)3);
            writer.Write(endpoint.Host);
            writer.Write(checked((ushort)endpoint.Port));
            long length = stream.Position;
            stream.Position = 0;
            writer.Write(checked((short)length));
            return stream.ToArray();
        }
    }
}
