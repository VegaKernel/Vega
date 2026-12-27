using System.Net.Sockets;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Runtime;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Sandboxes;
using Vega.Sandboxes.Transport;
using Vega.Terraria.Networking;

namespace Vega.Runtime;

/// <summary>Coordinates trusted local game-session handoff with the existing durable SSC store.
/// Runtime owns process transport; all native slot operations remain on the game thread.</summary>
internal sealed class LocalPlayerSessionTransfers : IDisposable
{
    private readonly IGameThreadDispatcher dispatcher;
    private readonly WorldId world;
    private readonly SandboxTransferAdmissionService admissions;
    private readonly SandboxSscSessionCoordinator ssc;
    private readonly bool authoritative;
    private readonly bool requiresLogin;
    private readonly IRuntimeLifecycle lifecycle;
    private readonly Func<string, ConnectionMetadataSnapshot, CancellationToken, ValueTask<PacketProcessingDecision>> admission;
    private readonly LocalSessionHandoffTransport transport;
    internal NativeLocalSessionHandoff Native { get; }

    internal LocalPlayerSessionTransfers(string baseDirectory, SandboxBackendLaunchOptions launch, ISandboxDirectory directory,
        IGameThreadDispatcher dispatcher, NativeLocalSessionHandoff native, SandboxTransferAdmissionService admissions,
        SandboxSscSessionCoordinator ssc, bool authoritative, bool requiresLogin, IRuntimeLifecycle lifecycle,
        Func<string, ConnectionMetadataSnapshot, CancellationToken, ValueTask<PacketProcessingDecision>> admission,
        IOperationsLogger logger)
    {
        this.dispatcher = dispatcher;
        world = launch.IsBackend ? launch.WorldId : WorldId.Primary;
        Native = native;
        this.admissions = admissions;
        this.ssc = ssc;
        this.authoritative = authoritative;
        this.requiresLogin = requiresLogin;
        this.lifecycle = lifecycle;
        this.admission = admission;
        transport = new(baseDirectory, launch, directory, PrepareAsync, logger);
    }

    private bool Ready => lifecycle.CurrentStage is >= RuntimeLifecycleStage.NetworkReady and < RuntimeLifecycleStage.Stopping;

    internal ValueTask<bool> CanTransferAsync(PlayerSnapshot player, CancellationToken token) =>
        OnGameThreadAsync(() => Ready && Native.CanTransfer(player), token);

    internal async ValueTask<SandboxPlayerTransferResult> TransferAsync(PlayerSnapshot player, SandboxTransferTicket ticket, CancellationToken token)
    {
        if (!Ready) return new(false, "sandbox.transfer.direct_not_ready");
        bool guest = string.Equals(ticket.AccountId, $"guest:{player.Name}", StringComparison.Ordinal);
        if (guest && (requiresLogin || authoritative || ticket.SscLeaseId.HasValue))
            return new(false, "sandbox.transfer.account_required");
        // Only hand off between worlds using the same character ownership.
        // A client-owned character must never become authoritative by handoff.
        if (ticket.SscLeaseId.HasValue != authoritative || ticket.OriginWorldId != world || ticket.TargetWorldId == world)
            return new(false, "sandbox.transfer.direct_character_mode");
        NativeLocalSessionHandoff.Source? source = null;
        bool retired = false;
        bool accepted = false;
        SandboxSscSessionCoordinator.DirectHandoff? frozen = null;
        try
        {
            if (authoritative)
            {
                if (!await OnGameThreadAsync(() => ssc.IsCharacterReady(player), token).ConfigureAwait(false))
                    return new(false, "sandbox.transfer.direct_not_ready");
                frozen = await OnGameThreadAsync(() => ssc.TryBeginDirectHandoff(player), token).ConfigureAwait(false);
                if (frozen is null) return new(false, "sandbox.transfer.direct_ssc_busy");
            }
            source = await OnGameThreadAsync(() => Native.Pause(player, ticket), token).ConfigureAwait(false);
            if (source is null) return new(false, "sandbox.transfer.direct_not_ready");
            Socket? descriptor = null;
            for (int attempt = 0; attempt < 30 && descriptor is null; attempt++)
            {
                descriptor = await OnGameThreadAsync(() => Native.ReadySocket(source), token).ConfigureAwait(false);
                if (descriptor is null) await Task.Delay(20, token).ConfigureAwait(false);
            }
            if (descriptor is null) return new(false, "sandbox.transfer.direct_not_quiescent");
            var offer = new LocalSessionOffer(ticket, player.Name, checked((byte)player.Id.Slot), source.Uuid, source.Platform,
                descriptor.RemoteEndPoint!.ToString()!, source.Width, source.Height);

            accepted = await transport.TransferAsync(offer, descriptor, async digest =>
            {
                if (frozen is not null && !frozen.IsCurrent) return false;
                string? capture = null;
                if (frozen is not null)
                {
                    capture = await OnGameThreadAsync(() => Native.Capture(source), digest).ConfigureAwait(false);
                    if (capture is null || !await Task.Run(() => frozen.StageCheckpoint(ticket.SscLeaseId!.Value, capture), digest).ConfigureAwait(false))
                        return false;
                }
                NativeLocalSessionHandoff.Released? released = null;
                for (int attempt = 0; attempt < 50 && released is null; attempt++)
                {
                    if (frozen is not null && !frozen.IsCurrent) return false;
                    // The source checkpoint is already durable. If a later
                    // simulation action changed it, abort rather than transfer a
                    // stale snapshot. The original session retains its new revision.
                    released = await OnGameThreadAsync(() => Native.Release(source, capture, () => frozen?.MarkRetired()), digest).ConfigureAwait(false);
                    if (released is null)
                    {
                        if (frozen is not null && !string.Equals(await OnGameThreadAsync(() => Native.Capture(source), digest).ConfigureAwait(false),
                            capture, StringComparison.Ordinal)) return false;
                        await Task.Delay(20, digest).ConfigureAwait(false);
                    }
                }
                if (released is null) return false;
                retired = true;
                using (released.Socket)
                {
                    for (int attempt = 0; attempt < 100; attempt++)
                    {
                        if (await OnGameThreadAsync(() => Native.IsRetired(source), digest).ConfigureAwait(false))
                        {
                            // No destination I/O can begin until the authenticated commit.
                            // Remove source-world projections in FIFO order before that commit.
                            return await SendResetAsync(released.Socket, released.WorldReset, digest).ConfigureAwait(false);
                        }
                        await Task.Delay(20, digest).ConfigureAwait(false);
                    }
                    return false;
                }
            }, token).ConfigureAwait(false);
            return accepted ? new(true) : new(false, retired ? "sandbox.transfer.direct_disconnected" : "sandbox.transfer.direct_rejected");
        }
        catch (OperationCanceledException) { return new(false, "sandbox.transfer.cancelled"); }
        catch (IOException) { return new(false, "sandbox.transfer.io_failed"); }
        finally
        {
            if (source is not null && !retired)
            {
                using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    while (!await OnGameThreadAsync(() => Native.Resume(source), recovery.Token).ConfigureAwait(false))
                        await Task.Delay(20, recovery.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException)
                { source.Connection.Close(); }
            }
            frozen?.Dispose();
        }
    }

    private static async ValueTask<bool> SendResetAsync(Socket socket, byte[] reset, CancellationToken token)
    {
        int offset = 0;
        while (offset < reset.Length)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                int count = socket.Send(reset.AsSpan(offset), SocketFlags.None);
                if (count <= 0) return false;
                offset += count;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock)
            {
                await Task.Delay(2, token).ConfigureAwait(false);
            }
        }
        return true;
    }

    private async ValueTask<ILocalSessionReservation?> PrepareAsync(LocalSessionOffer offer, Socket socket, CancellationToken token)
    {
        bool guest = !string.IsNullOrWhiteSpace(offer.PlayerName) &&
            string.Equals(offer.Ticket.AccountId, $"guest:{offer.PlayerName}", StringComparison.Ordinal);
        bool account = int.TryParse(offer.Ticket.AccountId, System.Globalization.NumberStyles.AllowLeadingSign,
            System.Globalization.CultureInfo.InvariantCulture, out int accountId) && accountId != 0;
        if (!Ready || offer.Ticket.TargetWorldId != world || offer.Ticket.SscLeaseId.HasValue != authoritative ||
            !ClientUuidToken.IsValid(offer.ClientUuid) || offer.Slot >= byte.MaxValue ||
            !(account || guest && !authoritative && !requiresLogin) ||
            !admissions.ValidateDirect(offer.Ticket, world, DateTimeOffset.UtcNow)) return null;

        string endpoint = socket.RemoteEndPoint!.ToString()!;
        var identity = new ConnectionMetadataSnapshot(new(offer.Slot), endpoint, endpoint, ConnectionForwardingProvenance.Direct,
            offer.Platform, offer.ClientUuid, ConnectionLoginPhase.ProtocolAccepted) { TrustedTransferAccountId = offer.Ticket.AccountId };
        if ((await admission(offer.PlayerName, identity, token).ConfigureAwait(false)).Kind != PacketDecisionKind.Allow) return null;
        var reservation = await OnGameThreadAsync(() => Ready ? Native.Reserve(socket, offer.Slot, offer.PlayerName, offer.ClientUuid,
            offer.Ticket.AccountId, offer.WorldWidth, offer.WorldHeight) : null, token).ConfigureAwait(false);
        return reservation is null ? null : new Reservation(this, offer, reservation);
    }

    private sealed class Reservation(LocalPlayerSessionTransfers owner, LocalSessionOffer offer, NativeLocalSessionHandoff.Target target)
        : ILocalSessionReservation
    {
        private bool committed;
        public async ValueTask<bool> CommitAsync(CancellationToken token)
        {
            if (!owner.Ready) return false;
            var consumed = await Task.Run(() => owner.admissions.ConsumeDirect(offer.Ticket, owner.world, DateTimeOffset.UtcNow), token).ConfigureAwait(false);
            if (!consumed.Accepted) return false;
            if (!await owner.OnGameThreadAsync(() => owner.Ready && owner.Native.Activate(target, offer.Platform), token).ConfigureAwait(false)) return false;
            // A successful result means native join with the exact guest identity (or
            // restored account binding and SSC), not just adoption of the TCP socket.
            for (int attempt = 0; attempt < 120 && !target.Connection.IsClosed; attempt++)
            {
                committed = await owner.OnGameThreadAsync(() => owner.Native.JoinedPlayer(target) is { } joined &&
                    (!owner.authoritative || owner.ssc.IsCharacterReady(joined)), token).ConfigureAwait(false);
                if (committed) return true;
                await Task.Delay(50, token).ConfigureAwait(false);
            }
            return false;
        }
        public async ValueTask DisposeAsync()
        {
            if (committed) return;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await owner.OnGameThreadAsync(() => { owner.Native.Abort(target); target.Connection.Close(); return true; }, deadline.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException) { target.Connection.Close(); }
        }
    }

    private async ValueTask<T> OnGameThreadAsync<T>(Func<T> work, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (dispatcher.IsGameThread) return work();
        if (!dispatcher.IsGameThreadKnown) throw new IOException("Game thread unavailable.");
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        int claimed = 0;
        using var cancellation = token.Register(() =>
        {
            if (Interlocked.Exchange(ref claimed, 1) == 0) completion.TrySetCanceled(token);
        });
        if (!dispatcher.TryPost("sandbox.direct-transfer", () =>
        {
            if (Interlocked.Exchange(ref claimed, 1) != 0) return;
            try { completion.TrySetResult(work()); }
            catch (Exception ex) { completion.TrySetException(ex); }
        })) throw new IOException("Game-thread transfer queue unavailable.");
        return await completion.Task.ConfigureAwait(false);
    }

    public void Dispose() => transport.Dispose();
}
