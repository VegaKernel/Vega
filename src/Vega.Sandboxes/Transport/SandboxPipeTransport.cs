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
    private readonly CancellationTokenSource stopping = new();
    private readonly CancellationToken lifetime;
    private readonly SemaphoreSlim outbound = new(8, 8);
    private readonly Task[] listeners;
    private int disposed;

    public SandboxPipeTransport(string baseDirectory, SandboxBackendLaunchOptions launch, ISandboxDirectory directory,
        IClusterEventHandler<PluginClusterNotification> handler, IOperationsLogger logger,
        Func<SandboxBackendHeartbeat>? status = null, IServerControl? control = null)
    {
        world = launch.IsBackend ? launch.WorldId : WorldId.Primary;
        instance = launch.IsBackend ? launch.InstanceId : Guid.Empty;
        key = launch.IsBackend ? launch.AuthenticationKey : SandboxKeyFile.LoadOrCreate(Path.Combine(baseDirectory, "data", "sandboxes", "control.key"));
        this.directory = directory;
        this.handler = handler;
        this.logger = logger;
        this.status = status;
        this.control = launch.IsBackend ? control : null;
        lifetime = stopping.Token;
        // One reserved control worker and four bounded plugin-notification workers.
        listeners = [ListenAsync(true, lifetime), .. Enumerable.Range(0, 4).Select(_ => ListenAsync(false, lifetime))];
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
        if (!IsAvailable || !outbound.Wait(0)) return ClusterDeliveryResult.Unavailable("sandbox.message_busy");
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
        { return new(ClusterDeliveryStatus.TimedOut); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        { return ClusterDeliveryResult.Unavailable("sandbox.message_unavailable"); }
        finally { outbound.Release(); }
    }

    public async ValueTask<IReadOnlyList<ClusterPeerDelivery>> BroadcastAsync(PluginClusterNotification notification, CancellationToken token = default)
    {
        var peers = Peers;
        var results = new List<ClusterPeerDelivery>(peers.Count);
        foreach (var peer in peers)
            results.Add(new(peer, await SendAsync(peer, notification, token).ConfigureAwait(false)));
        return results.AsReadOnly();
    }

    private async Task ListenAsync(bool controlPlane, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(SandboxPipeProtocol.PipeName(world, instance, key, controlPlane),
                    PipeDirection.InOut, controlPlane ? 1 : 4, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                await HandleAsync(pipe, controlPlane, deadline.Token).ConfigureAwait(false);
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

    private async Task HandleAsync(Stream pipe, bool controlPlane, CancellationToken token)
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

        var response = new PipeResponse(ClusterDeliveryStatus.Rejected);
        var operation = (SandboxPipeOperation)frame.Header.MessageType;
        if (controlPlane && request.Source == WorldId.Primary.Value && request.SourceInstance == Guid.Empty &&
            world != WorldId.Primary && request.Notification is null)
        {
            if (operation == SandboxPipeOperation.Status && status is not null)
                response = new(ClusterDeliveryStatus.Delivered, status());
            else if (operation == SandboxPipeOperation.Stop && control is not null)
            {
                await control.ShutdownAsync("Sandbox control-plane stop", token).ConfigureAwait(false);
                response = new(ClusterDeliveryStatus.Delivered);
            }
        }
        else if (!controlPlane && operation == SandboxPipeOperation.Notification && request.Notification is { IsValid: true } message &&
            IsCurrentSender(request))
        {
            try
            {
                var metadata = new ClusterMessageMetadata(new(frame.Header.CorrelationId), null, new(request.Source),
                    request.SentAt, message.Schema, message.SchemaVersion);
                await handler.HandleAsync(new(metadata, message), token).ConfigureAwait(false);
                response = new(ClusterDeliveryStatus.Delivered);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            { response = new(ClusterDeliveryStatus.Rejected); }
        }
        await SandboxPipeProtocol.WriteSignedAsync(pipe, key, nonce, MessageKind.Response, frame.Header.MessageType,
            frame.Header.CorrelationId, JsonSerializer.SerializeToUtf8Bytes(response, SandboxPipeJson.Default.PipeResponse), token).ConfigureAwait(false);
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
        stopping.Dispose();
    }
}
