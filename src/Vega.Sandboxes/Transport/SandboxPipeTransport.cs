using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using Vega.Contracts.Cluster;
using Vega.Contracts.Operations;
using Vega.Contracts.Runtime;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.Sandboxes.Transport;

/// <summary>
/// Local, bounded TRPC endpoint. Each exchange has one reader/writer and a fresh authenticated handshake.
/// No game packets or arbitrary executable commands pass through this transport.
/// </summary>
public sealed class SandboxPipeTransport : IClusterNotificationSender, IDisposable
{
    private readonly WorldId world;
    private readonly Guid instance;
    private readonly byte[] key;
    private readonly ISandboxDirectory directory;
    private readonly IClusterEventHandler<PluginClusterNotification> handler;
    private readonly IOperationsLogger logger;
    private readonly Func<SandboxBackendHeartbeat>? status;
    private readonly IServerControl? control;
    private readonly Func<SandboxPlayerPresence, WorldId, CancellationToken, ValueTask<SandboxPlayerTransferResult>>? movePlayer;
    private readonly Func<SandboxInspectionRequest, SandboxInspectionSnapshot?>? inspect;
    private readonly Action<SandboxPersistenceChange>? persistenceChanged;
    private readonly Func<WorldId, ServerRoster[]>? rosters;
    private readonly SandboxTransferAdmissionService? admissions;
    private readonly CancellationTokenSource stopping = new();
    private readonly CancellationToken lifetime;
    private readonly SandboxPipeQuotas quotas = new();
    private readonly Task[] listeners;
    private int disposed;

    public SandboxPipeTransport(string baseDirectory, SandboxBackendLaunchOptions launch, ISandboxDirectory directory,
        IClusterEventHandler<PluginClusterNotification> handler, IOperationsLogger logger,
        Func<SandboxBackendHeartbeat>? status = null, IServerControl? control = null,
        Func<SandboxPlayerPresence, WorldId, CancellationToken, ValueTask<SandboxPlayerTransferResult>>? movePlayer = null,
        Func<SandboxInspectionRequest, SandboxInspectionSnapshot?>? inspect = null,
        Action<SandboxPersistenceChange>? persistenceChanged = null,
        Func<WorldId, ServerRoster[]>? rosters = null,
        SandboxTransferAdmissionService? admissions = null)
    {
        world = launch.IsBackend ? launch.WorldId : WorldId.Primary;
        instance = launch.IsBackend ? launch.InstanceId : Guid.Empty;
        key = launch.IsBackend ? launch.AuthenticationKey : SandboxKeyFile.LoadOrCreate(Path.Combine(baseDirectory, "data", "sandboxes", "control.key"));
        this.directory = directory;
        this.handler = handler;
        this.logger = logger;
        this.status = status;
        this.control = launch.IsBackend ? control : null;
        this.movePlayer = launch.IsBackend ? movePlayer : null;
        this.inspect = launch.IsBackend ? inspect : null;
        this.persistenceChanged = persistenceChanged;
        this.rosters = launch.IsBackend ? null : rosters;
        this.admissions = admissions;
        lifetime = stopping.Token;
        // Long-running handoffs must not delay status probes or server shutdown.
        listeners = [ListenAsync(SandboxPipeOperation.Status, lifetime),
            .. (admissions is null ? Array.Empty<Task>() : [ListenAsync(SandboxPipeOperation.Arrival, lifetime)]),
            .. Enumerable.Range(0, 4).Select(_ => ListenAsync(SandboxPipeOperation.Notification, lifetime)),
            .. (persistenceChanged is null ? Array.Empty<Task>() : [ListenAsync(SandboxPipeOperation.PersistenceChange, lifetime)]),
            .. (this.movePlayer is null ? Array.Empty<Task>() : [ListenAsync(SandboxPipeOperation.MovePlayer, lifetime)]),
            .. (this.inspect is null ? Array.Empty<Task>() : [ListenAsync(SandboxPipeOperation.Inspect, lifetime)])];
    }

    public bool IsAvailable => !lifetime.IsCancellationRequested;
    public ServerId LocalServerId => new(world.Value);
    public IReadOnlyList<ServerId> Peers
    {
        get
        {
            if (!IsAvailable) return [];
            var peers = directory.Snapshot().Where(s => s.State == SandboxLifecycleState.Ready && s.Descriptor.WorldId != world)
                .Select(s => new ServerId(s.Descriptor.WorldId.Value)).ToList();
            if (world != WorldId.Primary) peers.Add(new(WorldId.Primary.Value));
            return peers.AsReadOnly();
        }
    }

    public async ValueTask<ClusterDeliveryResult> SendAsync(ServerId target, PluginClusterNotification notification, CancellationToken token = default)
    {
        if (!notification.IsValid || !ValidWorld(target.Value) || target == LocalServerId)
            return new(ClusterDeliveryStatus.Rejected, "sandbox.message_invalid");
        if (!IsAvailable || !quotas.TryBegin(SandboxPipeOperation.Notification, target.Value))
            return ClusterDeliveryResult.Unavailable("sandbox.message_busy");
        try
        {
            Guid? targetInstance = target.Value == WorldId.Primary.Value ? Guid.Empty :
                directory.Snapshot().FirstOrDefault(s => s.Descriptor.WorldId.Value == target.Value && s.State == SandboxLifecycleState.Ready)?.InstanceId;
            if (targetInstance is null) return ClusterDeliveryResult.Unavailable("sandbox.peer_not_ready");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var response = await SandboxPipeProtocol.ExchangeAsync(world, instance, new(target.Value), targetInstance.Value, key,
                SandboxPipeOperation.Notification, notification, deadline.Token).ConfigureAwait(false);
            return new(response.Status);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (IsAvailable) quotas.TimedOut(SandboxPipeOperation.Notification);
            return new(ClusterDeliveryStatus.TimedOut);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        { return ClusterDeliveryResult.Unavailable("sandbox.message_unavailable"); }
        finally { quotas.End(SandboxPipeOperation.Notification, target.Value); }
    }

    public async ValueTask<IReadOnlyList<ClusterPeerDelivery>> BroadcastAsync(PluginClusterNotification notification, CancellationToken token = default)
    {
        var peers = Peers;
        var results = new List<ClusterPeerDelivery>(peers.Count);
        foreach (var peer in peers)
            results.Add(new(peer, await SendAsync(peer, notification, token).ConfigureAwait(false)));
        return results.AsReadOnly();
    }

    // One host-owned relay calls this method; a missed hint is recovered by the
    // authoritative background database refresh. The plugin lane is independent.
    public async ValueTask BroadcastPersistenceChangeAsync(SandboxPersistenceChange change, CancellationToken token)
    {
        if (!ValidPersistenceChange(change) || !IsAvailable) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        foreach (var peer in Peers)
        {
            if (deadline.IsCancellationRequested) break;
            Guid? generation = peer.Value == WorldId.Primary.Value ? Guid.Empty :
                directory.Snapshot().FirstOrDefault(s => s.Descriptor.WorldId.Value == peer.Value &&
                    s.State == SandboxLifecycleState.Ready)?.InstanceId;
            if (generation is null) continue;
            using var peerDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            peerDeadline.CancelAfter(TimeSpan.FromMilliseconds(500));
            try
            {
                await SandboxPipeProtocol.ExchangeAsync(world, instance, new(peer.Value), generation.Value, key,
                    SandboxPipeOperation.PersistenceChange, null, peerDeadline.Token, persistenceChange: change).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or OperationCanceledException or UnauthorizedAccessException)
            {
                // Refresh hints are advisory and must not block or fail a committed mutation.
            }
        }
    }

    private static bool ValidPersistenceChange(SandboxPersistenceChange change) => change != SandboxPersistenceChange.None &&
        (change & ~(SandboxPersistenceChange.Authorization | SandboxPersistenceChange.Regions | SandboxPersistenceChange.Bans)) == 0;

    /// <summary>Read the receipt for one switch. Lost replies only repeat the read, never the switch.</summary>
    public async ValueTask<SandboxPlayerTransferResult> WaitForArrivalAsync(SandboxTransferTicket ticket, CancellationToken token)
    {
        if (ticket.OriginWorldId != world || ticket.TargetWorldId == world)
            return new(false, "sandbox.transfer.not_eligible");
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        var remaining = ticket.ExpiresAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return new(false, "sandbox.transfer.unconfirmed");
        wait.CancelAfter(remaining);
        var started = Stopwatch.GetTimestamp();
        try
        {
            for (int delay = 100; ; delay = Math.Min(delay * 2, 500))
            {
                await Task.Delay(delay, wait.Token).ConfigureAwait(false);
                if (!quotas.TryBegin(SandboxPipeOperation.Arrival, ticket.TargetWorldId.Value)) continue;
                try
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(wait.Token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(1));
                    var response = await SandboxPipeProtocol.ExchangeAsync(world, instance, ticket.TargetWorldId,
                        ticket.TargetInstanceId, key, SandboxPipeOperation.Arrival, null, attempt.Token,
                        arrivalId: ticket.TicketId).ConfigureAwait(false);
                    if (response.Status == ClusterDeliveryStatus.Delivered && response.Transfer is { } result)
                    {
                        if (ticket.TargetWorldId != WorldId.Primary && admissions is not null)
                        {
                            try { admissions.ObserveArrival(ticket.TicketId, result.Applied); }
                            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                            {
                                // Failure to release a short-lived seat cannot undo an acknowledged join.
                                logger.Log(OperationsLogLevel.Warning, "sandboxes",
                                    $"Seat update for {ticket.TargetWorldId.Value} deferred until expiry ({ex.GetType().Name}).");
                            }
                        }
                        Record(result.Applied ? "confirmed" : "failed");
                        return result;
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or OperationCanceledException)
                {
                    if (ex is OperationCanceledException && !wait.IsCancellationRequested)
                        quotas.TimedOut(SandboxPipeOperation.Arrival);
                    // A backend may still be finishing its previous exchange. The ticket bounds retries.
                }
                finally { quotas.End(SandboxPipeOperation.Arrival, ticket.TargetWorldId.Value); }
            }
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested)
        {
            Record("unconfirmed");
            return new(false, "sandbox.transfer.unconfirmed");
        }

        void Record(string stage) => logger.Log(stage == "confirmed" ? OperationsLogLevel.Information : OperationsLogLevel.Warning,
            "sandboxes", $"Dimensions {world.Value} -> {ticket.TargetWorldId.Value} {stage} ({Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms).",
            correlationId: ticket.TicketId.ToString("N"));
    }

    /// <summary>Operator-only request to the current owning backend; gameplay remains on that backend.</summary>
    public async ValueTask<SandboxPlayerTransferResult> MovePlayerAsync(SandboxPlayerPresence source, WorldId target, CancellationToken token)
    {
        if (world != WorldId.Primary || source.WorldId == WorldId.Primary || target == source.WorldId || !ValidWorld(target.Value))
            return new(false, "sandbox.transfer.not_eligible");
        if (!IsAvailable) return new(false, "sandbox.transfer.io_failed");
        if (!quotas.TryBegin(SandboxPipeOperation.MovePlayer, source.WorldId.Value)) return new(false, "sandbox.transfer.busy");
        try
        {
            var backend = directory.Snapshot().FirstOrDefault(s => s.Descriptor.WorldId == source.WorldId && s.State == SandboxLifecycleState.Ready);
            if (backend?.InstanceId is not Guid generation) return new(false, "sandbox.transfer.not_ready");
            if (!backend.Players.Any(p => p.WorldId == source.WorldId && p.Id == source.Id && p.SessionId == source.SessionId))
                return new(false, "sandbox.transfer.player_not_found");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
            deadline.CancelAfter(TimeSpan.FromSeconds(35));
            var response = await SandboxPipeProtocol.ExchangeAsync(world, instance, source.WorldId, generation, key,
                SandboxPipeOperation.MovePlayer, null, deadline.Token, new(source.Id, source.SessionId, target)).ConfigureAwait(false);
            return response.Transfer ?? new(false, "sandbox.transfer.direct_rejected");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (IsAvailable) quotas.TimedOut(SandboxPipeOperation.MovePlayer);
            return new(false, "sandbox.transfer.control_timeout");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        { return new(false, "sandbox.transfer.io_failed"); }
        finally { quotas.End(SandboxPipeOperation.MovePlayer, source.WorldId.Value); }
    }

    /// <summary>Read one operator view from the exact backend generation, without executing commands.</summary>
    public async ValueTask<SandboxInspectionSnapshot?> ReadInspectionAsync(WorldId target, Guid generation,
        SandboxInspectionRequest request, CancellationToken token)
    {
        if (world != WorldId.Primary || target == WorldId.Primary || generation == Guid.Empty ||
            !ValidWorld(target.Value) || !request.IsValid || !IsAvailable || !quotas.TryBegin(SandboxPipeOperation.Inspect, target.Value)) return null;
        try
        {
            var backend = directory.Snapshot().FirstOrDefault(s => s.Descriptor.WorldId == target &&
                s.InstanceId == generation && s.ProcessId.HasValue);
            if (backend is null || request.Kind != WorldInspectionKind.Console && backend.State != SandboxLifecycleState.Ready)
                return null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            var response = await SandboxPipeProtocol.ExchangeAsync(world, instance, target, generation, key,
                SandboxPipeOperation.Inspect, null, deadline.Token, inspection: request).ConfigureAwait(false);
            return response.Status == ClusterDeliveryStatus.Delivered && response.Inspection is { } result &&
                result.WorldId == target && result.InstanceId == generation && result.Kind == request.Kind ? result : null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (IsAvailable) quotas.TimedOut(SandboxPipeOperation.Inspect);
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        { return null; }
        finally { quotas.End(SandboxPipeOperation.Inspect, target.Value); }
    }

    /// <summary>The caller supplies its own live players. The primary adds sibling worlds and direct peers.</summary>
    public async ValueTask<ServerRoster[]> ReadRostersAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsAvailable) return [];
        if (world == WorldId.Primary) return rosters?.Invoke(world) ?? [];
        if (!quotas.TryBegin(SandboxPipeOperation.Roster, WorldId.Primary.Value)) return [];
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
            deadline.CancelAfter(TimeSpan.FromSeconds(1));
            var response = await SandboxPipeProtocol.ExchangeAsync(world, instance, WorldId.Primary, Guid.Empty, key,
                SandboxPipeOperation.Roster, null, deadline.Token).ConfigureAwait(false);
            return response.Status == ClusterDeliveryStatus.Delivered ? response.Rosters ?? [] : [];
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (IsAvailable) quotas.TimedOut(SandboxPipeOperation.Roster);
            return [];
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        { return []; }
        finally { quotas.End(SandboxPipeOperation.Roster, WorldId.Primary.Value); }
    }

    private async Task ListenAsync(SandboxPipeOperation lane, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(SandboxPipeProtocol.PipeName(world, instance, key, lane),
                    PipeDirection.InOut, lane == SandboxPipeOperation.Notification ? 4 : 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(lane == SandboxPipeOperation.MovePlayer ? 30 : 5));
                await HandleAsync(pipe, lane, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException)
            {
                if (!token.IsCancellationRequested)
                {
                    // Do not log request data or authentication material.
                    logger.Log(OperationsLogLevel.Debug, "sandbox-transport", $"TRPC exchange ended ({ex.GetType().Name}).");
                    try { await Task.Delay(100, token).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                }
            }
        }
    }

    private async Task HandleAsync(Stream pipe, SandboxPipeOperation lane, CancellationToken token)
    {
        var initial = await BoundedControlFrame.ReadAsync(pipe, 32, token).ConfigureAwait(false);
        if (initial.Header.Kind != MessageKind.Handshake || initial.Header.MessageType != 0 || initial.Payload.Length != 32)
            throw new InvalidDataException("Invalid sandbox transport challenge.");
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        await SandboxPipeProtocol.WriteSignedAsync(pipe, key, initial.Payload, MessageKind.Handshake, 0, initial.Header.CorrelationId,
            JsonSerializer.SerializeToUtf8Bytes(new PipeHello(world.Value, instance, nonce), SandboxPipeJson.Default.PipeHello), token).ConfigureAwait(false);
        var frame = await SandboxPipeProtocol.ReadSignedAsync(pipe, key, nonce, token).ConfigureAwait(false);
        var request = JsonSerializer.Deserialize(frame.Payload, SandboxPipeJson.Default.PipeRequest);
        if (frame.Header.Kind != MessageKind.Request || request is null || request.TargetInstance != instance ||
            !ValidWorld(request.Source) || request.Source == world.Value)
            throw new InvalidDataException("Invalid sandbox transport request.");

        var operation = (SandboxPipeOperation)frame.Header.MessageType;
        if ((operation == SandboxPipeOperation.Arrival) != request.ArrivalId.HasValue)
            throw new InvalidDataException("Invalid arrival query lane.");
        if (operation != SandboxPipeOperation.PersistenceChange && request.PersistenceChange != SandboxPersistenceChange.None)
            throw new InvalidDataException("Invalid persistence hint lane.");

        // Backends accept status and stop here. The primary accepts read-only roster queries.
        var expectedLane = operation is SandboxPipeOperation.Stop or SandboxPipeOperation.Roster
            ? SandboxPipeOperation.Status : operation;
        PipeResponse response = Rejected;
        if (lane == expectedLane)
        {
            try { response = await DispatchAsync(operation, request, frame.Header.CorrelationId, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // A failed callback must not retire the listener or leak request data.
                logger.Log(OperationsLogLevel.Debug, "sandbox-transport", $"TRPC exchange ended ({ex.GetType().Name}).");
            }
        }
        await SandboxPipeProtocol.WriteSignedAsync(pipe, key, nonce, MessageKind.Response, frame.Header.MessageType,
            frame.Header.CorrelationId, JsonSerializer.SerializeToUtf8Bytes(response, SandboxPipeJson.Default.PipeResponse), token).ConfigureAwait(false);
    }

    private static readonly PipeResponse Rejected = new(ClusterDeliveryStatus.Rejected);
    private static readonly PipeResponse Delivered = new(ClusterDeliveryStatus.Delivered);

    private async ValueTask<PipeResponse> DispatchAsync(SandboxPipeOperation operation, PipeRequest request,
        Guid correlationId, CancellationToken token)
    {
        if (operation == SandboxPipeOperation.Arrival)
        {
            if (admissions is null || request.ArrivalId is not Guid id || id == Guid.Empty ||
                request.Move is not null || request.Notification is not null || request.Inspection is not null ||
                !IsCurrentSender(request)) return Rejected;
            return new(ClusterDeliveryStatus.Delivered, Transfer: admissions.ReadArrival(new(request.Source), id));
        }
        if (operation is SandboxPipeOperation.Notification or SandboxPipeOperation.PersistenceChange)
        {
            if (request.Move is not null || request.Inspection is not null || !IsCurrentSender(request)) return Rejected;
            if (operation == SandboxPipeOperation.PersistenceChange)
            {
                if (request.Notification is not null || persistenceChanged is null ||
                    !ValidPersistenceChange(request.PersistenceChange)) return Rejected;
                persistenceChanged(request.PersistenceChange);
            }
            else
            {
                if (request.Notification is not { IsValid: true } message) return Rejected;
                var metadata = new ClusterMessageMetadata(new(correlationId), null, new(request.Source),
                    request.SentAt, message.Schema, message.SchemaVersion);
                await handler.HandleAsync(new(metadata, message), token).ConfigureAwait(false);
            }
            return Delivered;
        }

        if (operation == SandboxPipeOperation.Roster)
        {
            if (rosters is null || request.Notification is not null || request.Move is not null ||
                request.Inspection is not null || !IsCurrentSender(request)) return Rejected;
            return new(ClusterDeliveryStatus.Delivered, Rosters: rosters(new(request.Source)));
        }

        // Only the primary host can issue operator requests to a backend.
        if (world == WorldId.Primary || request.Source != WorldId.Primary.Value ||
            request.SourceInstance != Guid.Empty || request.Notification is not null) return Rejected;

        switch (operation)
        {
            case SandboxPipeOperation.Status when request.Move is null && request.Inspection is null && status is not null:
                return new(ClusterDeliveryStatus.Delivered, status());
            case SandboxPipeOperation.Stop when request.Move is null && request.Inspection is null && control is not null:
                await control.ShutdownAsync("Sandbox control-plane stop", token).ConfigureAwait(false);
                return Delivered;
            case SandboxPipeOperation.Inspect when request.Move is null && request.Inspection is { IsValid: true } inspection:
                return inspect?.Invoke(inspection) is { } snapshot
                    ? new(ClusterDeliveryStatus.Delivered, Inspection: snapshot) : Rejected;
            case SandboxPipeOperation.MovePlayer when request.Inspection is null && request.Move is { } move && movePlayer is not null:
                if (move.Player.Slot is < 0 or >= 255 || move.Session.Value == Guid.Empty ||
                    !ValidWorld(move.Target.Value) || move.Target == world) return Rejected;
                // The runtime checks the exact session against its local directory.
                var result = await movePlayer(new(world, move.Player, move.Session, string.Empty), move.Target, token).ConfigureAwait(false);
                return new(ClusterDeliveryStatus.Delivered, Transfer: result);
            default:
                return Rejected;
        }
    }

    private static bool ValidWorld(string? value) => value is { Length: > 0 and <= 64 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private bool IsCurrentSender(PipeRequest request) => request.Source == WorldId.Primary.Value
        ? request.SourceInstance == Guid.Empty
        : request.SourceInstance != Guid.Empty && directory.Snapshot().Any(s => s.Descriptor.WorldId.Value == request.Source &&
            s.State == SandboxLifecycleState.Ready && s.InstanceId == request.SourceInstance);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stopping.Cancel();
        try { Task.WhenAll(listeners).WaitAsync(TimeSpan.FromSeconds(6)).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        catch (TimeoutException)
        {
            logger.Log(OperationsLogLevel.Warning, "sandbox-transport", "TRPC shutdown timed out waiting for a notification handler.");
        }
        quotas.Dispose();
        stopping.Dispose();
    }
}
