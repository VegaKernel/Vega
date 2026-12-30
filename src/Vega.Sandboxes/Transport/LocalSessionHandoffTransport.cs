using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.Sandboxes.Transport;

/// <summary>Server-owned offer, never received from a Terraria client or exposed via the plugin SDK.</summary>
public sealed record LocalSessionOffer(SandboxTransferTicket Ticket, string PlayerName, byte Slot,
    string ClientUuid, ClientPlatformInfo Platform, string Endpoint, int WorldWidth, int WorldHeight);

/// <summary>Owns the imported descriptor before the source relinquishes I/O. Commit is called only
/// after the source has retired its exact connection. Disposal aborts an uncommitted reservation.</summary>
public interface ILocalSessionReservation : IAsyncDisposable
{
    ValueTask<bool> CommitAsync(CancellationToken token);
}

/// <summary>Dedicated authenticated process-local channel, independent of ordinary TRPC traffic.
/// A Windows pipe grants a duplicate by PID; a Linux Unix socket carries SCM_RIGHTS on the same
/// authenticated stream. No client bytes are read by the destination before source commit.</summary>
public sealed class LocalSessionHandoffTransport : IDisposable
{
    private const uint OfferType = 1, DescriptorType = 2, CommitType = 3;
    private readonly WorldId world;
    private readonly Guid instance;
    private readonly byte[] key;
    private readonly ISandboxDirectory directory;
    private readonly Func<LocalSessionOffer, Socket, CancellationToken, ValueTask<ILocalSessionReservation?>> prepare;
    private readonly IOperationsLogger logger;
    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim outgoing = new(2, 2);
    private readonly Task listener;
    private int disposed;
    private sealed record Hello(string World, Guid Instance, int ProcessId, byte[] Nonce);
    private sealed record Request(Guid SourceInstance, LocalSessionOffer Offer);

    public LocalSessionHandoffTransport(string baseDirectory, SandboxBackendLaunchOptions launch, ISandboxDirectory directory,
        Func<LocalSessionOffer, Socket, CancellationToken, ValueTask<ILocalSessionReservation?>> prepare, IOperationsLogger logger)
    {
        world = launch.IsBackend ? launch.WorldId : WorldId.Primary;
        instance = launch.IsBackend ? launch.InstanceId : Guid.Empty;
        key = launch.IsBackend ? launch.AuthenticationKey : SandboxKeyFile.LoadOrCreate(Path.Combine(baseDirectory, "data", "sandboxes", "control.key"));
        this.directory = directory;
        this.prepare = prepare;
        this.logger = logger;
        listener = ListenAsync(stopping.Token);
    }

    private string Name(WorldId target, Guid generation) => SandboxPipeProtocol.PipeName(target, generation, key, true) + "-handoff";

    public async ValueTask<bool> TransferAsync(LocalSessionOffer offer, Socket source,
        Func<CancellationToken, ValueTask<bool>> relinquish, CancellationToken token)
    {
        if (offer.Ticket.OriginWorldId != world || offer.Ticket.TargetWorldId == world ||
            Volatile.Read(ref disposed) != 0 || !outgoing.Wait(0)) return false;
        try
        {
            WorldId target = offer.Ticket.TargetWorldId;
            Guid? targetInstance = target == WorldId.Primary ? Guid.Empty :
                directory.Snapshot().FirstOrDefault(s => s.Descriptor.WorldId == target && s.State == SandboxLifecycleState.Ready)?.InstanceId;
            if (targetInstance is null || targetInstance != offer.Ticket.TargetInstanceId) return false;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, stopping.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            token = deadline.Token;
            // Fail promptly for an old/non-handoff backend rather than leave
            // the player's receive paused for the full transaction deadline.
            using var connectDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            connectDeadline.CancelAfter(TimeSpan.FromSeconds(2));
            using var channel = await ConnectAsync(Name(target, targetInstance.Value), connectDeadline.Token).ConfigureAwait(false);
            Stream stream = channel.Stream;
            Guid id = offer.Ticket.TicketId;
            byte[] challenge = RandomNumberGenerator.GetBytes(32);
            await BoundedControlFrame.WriteAsync(stream, MessageKind.Handshake, 0, id, challenge, 64, token).ConfigureAwait(false);
            var hello = await ReadAsync<Hello>(stream, challenge, MessageKind.Handshake, 0, id, token).ConfigureAwait(false);
            if (hello.World != target.Value || hello.Instance != targetInstance.Value || hello.ProcessId <= 0 || hello.Nonce is not { Length: 32 })
                return false;

            await WriteAsync(stream, hello.Nonce, MessageKind.Request, OfferType, id, new Request(instance, offer), token).ConfigureAwait(false);
            // Source still owns I/O. Importing only prepares a descriptor.
            if (OperatingSystem.IsWindows())
            {
                var info = WindowsSocketHandoff.Prepare(source, hello.ProcessId);
                await WriteAsync(stream, hello.Nonce, MessageKind.Request, DescriptorType, id, info.ProtocolInformation!, token).ConfigureAwait(false);
            }
            else if (OperatingSystem.IsLinux())
            {
                while (!LinuxSocketHandoff.TrySend(channel.Unix!, source)) await Task.Delay(2, token).ConfigureAwait(false);
            }
            else return false;

            if (!await ReadAsync<bool>(stream, hello.Nonce, MessageKind.Response, OfferType, id, token).ConfigureAwait(false)) return false;
            // The sole point at which source execution may be retired. A lost ACK
            // after this callback must NEVER resume the source's game session.
            bool committed = await relinquish(token).ConfigureAwait(false);
            await WriteAsync(stream, hello.Nonce, MessageKind.Request, CommitType, id, committed, token).ConfigureAwait(false);
            if (!committed) return false;
            return await ReadAsync<bool>(stream, hello.Nonce, MessageKind.Response, CommitType, id, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or JsonException or OperationCanceledException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            logger.Log(OperationsLogLevel.Debug, "sandbox-handoff", $"Socket handoff ended ({ex.GetType().Name}).");
            return false;
        }
        finally { outgoing.Release(); }
    }

    private async Task ListenAsync(CancellationToken token)
    {
        Socket? unixListener = null;
        try
        {
            if (OperatingSystem.IsLinux())
            {
                unixListener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                unixListener.Bind(new UnixDomainSocketEndPoint("\0" + Name(world, instance)));
                unixListener.Listen(4);
            }
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var channel = await AcceptAsync(unixListener, token).ConfigureAwait(false);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(12));
                    await ReceiveAsync(channel, deadline.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or JsonException or OperationCanceledException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                {
                    if (!token.IsCancellationRequested)
                        logger.Log(OperationsLogLevel.Debug, "sandbox-handoff", $"Socket handoff receiver ended ({ex.GetType().Name}).");
                }
            }
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            logger.Log(OperationsLogLevel.Warning, "sandbox-handoff", "Local socket handoff endpoint could not be started.", ex);
        }
        finally { unixListener?.Dispose(); }
    }

    private async Task ReceiveAsync(Channel channel, CancellationToken token)
    {
        Stream stream = channel.Stream;
        BoundedControlFrame initial = await BoundedControlFrame.ReadAsync(stream, 64, token).ConfigureAwait(false);
        if (initial.Header.Kind != MessageKind.Handshake || initial.Header.MessageType != 0 || initial.Payload.Length != 32)
            throw new InvalidDataException("Invalid handoff challenge.");
        Guid id = initial.Header.CorrelationId;
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        await WriteAsync(stream, initial.Payload, MessageKind.Handshake, 0, id,
            new Hello(world.Value, instance, Environment.ProcessId, nonce), token).ConfigureAwait(false);
        Request request = await ReadAsync<Request>(stream, nonce, MessageKind.Request, OfferType, id, token).ConfigureAwait(false);
        LocalSessionOffer offer = request.Offer ?? throw new InvalidDataException("Missing handoff offer.");
        if (offer.Ticket is null || offer.Ticket.TicketId != id || offer.Ticket.TargetWorldId != world || offer.Ticket.OriginWorldId == world ||
            offer.Ticket.TargetInstanceId != instance || offer.Ticket.ExpiresAt <= DateTimeOffset.UtcNow ||
            !CurrentSender(offer.Ticket.OriginWorldId, request.SourceInstance))
            throw new InvalidDataException("Unknown handoff sender or target.");

        Socket? socket = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                byte[] descriptor = await ReadAsync<byte[]>(stream, nonce, MessageKind.Request, DescriptorType, id, token).ConfigureAwait(false);
                socket = WindowsSocketHandoff.Import(new SocketInformation
                {
                    ProtocolInformation = descriptor,
                    Options = SocketInformationOptions.Connected | SocketInformationOptions.NonBlocking
                });
            }
            else if (OperatingSystem.IsLinux())
            {
                while (!LinuxSocketHandoff.TryReceive(channel.Unix!, out socket)) await Task.Delay(2, token).ConfigureAwait(false);
            }
            else return;

            // Exact connection identity, not a client-reported endpoint.
            if (socket?.RemoteEndPoint is not IPEndPoint peer || !IPEndPoint.TryParse(offer.Endpoint, out var expected) || !peer.Equals(expected))
                throw new InvalidDataException("Handoff peer mismatch.");
            ILocalSessionReservation? reservation = await prepare(offer, socket, token).ConfigureAwait(false);
            if (reservation is null)
            {
                await WriteAsync(stream, nonce, MessageKind.Response, OfferType, id, false, token).ConfigureAwait(false);
                return;
            }

            socket = null; // reservation now owns the descriptor
            await using (reservation)
            {
                await WriteAsync(stream, nonce, MessageKind.Response, OfferType, id, true, token).ConfigureAwait(false);
                if (!await ReadAsync<bool>(stream, nonce, MessageKind.Request, CommitType, id, token).ConfigureAwait(false)) return;
                bool accepted = await reservation.CommitAsync(token).ConfigureAwait(false);
                await WriteAsync(stream, nonce, MessageKind.Response, CommitType, id, accepted, token).ConfigureAwait(false);
            }
        }
        finally { socket?.Dispose(); }
    }

    private bool CurrentSender(WorldId source, Guid generation) =>
        source == WorldId.Primary ? generation == Guid.Empty :
        generation != Guid.Empty && directory.Snapshot().Any(s => s.State == SandboxLifecycleState.Ready &&
            s.Descriptor.WorldId == source && s.InstanceId == generation);

    private async ValueTask<Channel> AcceptAsync(Socket? unixListener, CancellationToken token)
    {
        if (unixListener is not null)
        {
            var socket = await unixListener.AcceptAsync(token).ConfigureAwait(false);
            return new(new NetworkStream(socket, ownsSocket: true), socket);
        }
        var pipe = new NamedPipeServerStream(Name(world, instance), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.WaitForConnectionAsync(token).ConfigureAwait(false); return new(pipe, null); }
        catch { pipe.Dispose(); throw; }
    }

    private static async ValueTask<Channel> ConnectAsync(string name, CancellationToken token)
    {
        if (OperatingSystem.IsLinux())
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint("\0" + name), token).ConfigureAwait(false);
                return new(new NetworkStream(socket, ownsSocket: true), socket);
            }
            catch { socket.Dispose(); throw; }
        }
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(token).ConfigureAwait(false); return new(pipe, null); }
        catch { pipe.Dispose(); throw; }
    }

    private ValueTask WriteAsync<T>(Stream stream, byte[] nonce, MessageKind kind, uint type, Guid id, T value, CancellationToken token) =>
        SandboxPipeProtocol.WriteSignedAsync(stream, key, nonce, kind, type, id, JsonSerializer.SerializeToUtf8Bytes(value), token);

    private async ValueTask<T> ReadAsync<T>(Stream stream, byte[] nonce, MessageKind kind, uint type, Guid id, CancellationToken token)
    {
        var frame = await SandboxPipeProtocol.ReadSignedAsync(stream, key, nonce, token).ConfigureAwait(false);
        if (frame.Header.Kind != kind || frame.Header.MessageType != type || frame.Header.CorrelationId != id)
            throw new InvalidDataException("Invalid handoff frame.");
        return JsonSerializer.Deserialize<T>(frame.Payload) ?? throw new InvalidDataException("Invalid handoff payload.");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stopping.Cancel();
        try { listener.WaitAsync(TimeSpan.FromSeconds(13)).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        catch (TimeoutException) { }
        // In-flight outgoing exchanges observe stopping; do not dispose their semaphore.
    }

    private sealed record Channel(Stream Stream, Socket? Unix) : IDisposable
    {
        public void Dispose() => Stream.Dispose();
    }
}
