using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vega.Contracts.Cluster;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.Sandboxes.Transport;

// TRPC framing is reused from TerraRuntime.Transport. The Vega message families
// intentionally own their own schemas (not a general remote command interpreter).
internal enum SandboxPipeOperation : uint { Status = 1, Stop = 2, Notification = 3, MovePlayer = 4, Inspect = 5, PersistenceChange = 6, Roster = 7, Arrival = 8 }

internal sealed record PipeHello(string World, Guid Instance, byte[] Nonce);
internal sealed record SandboxMoveRequest(PlayerId Player, PlayerSessionId Session, WorldId Target);
internal sealed record PipeRequest(string Source, Guid SourceInstance, Guid TargetInstance, DateTimeOffset SentAt,
    PluginClusterNotification? Notification = null, SandboxMoveRequest? Move = null, SandboxInspectionRequest? Inspection = null, SandboxPersistenceChange PersistenceChange = SandboxPersistenceChange.None,
    Guid? ArrivalId = null);
internal sealed record PipeResponse(ClusterDeliveryStatus Status, SandboxBackendHeartbeat? Heartbeat = null, SandboxPlayerTransferResult? Transfer = null,
    SandboxInspectionSnapshot? Inspection = null, ServerRoster[]? Rosters = null);

[JsonSerializable(typeof(PipeHello))]
[JsonSerializable(typeof(SandboxModulePlan))]
[JsonSerializable(typeof(PipeRequest))]
[JsonSerializable(typeof(PipeResponse))]
internal sealed partial class SandboxPipeJson : JsonSerializerContext;

internal static class SandboxPipeProtocol
{
    internal const int MaximumFrameBytes = 32 * 1024;
    private const int SignatureBytes = 32;
    private const int MaximumStatusBytes = 256 * 1024; // Bounded roster of up to 255 Unicode character names.
    private const int MaximumInspectionBytes = 256 * 1024;

    internal static string PipeName(WorldId world, Guid instance, byte[] key, bool control)
    {
        // Separate control from plugin traffic so slow plugin callbacks cannot block readiness/stop.
        var digest = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("vega-trpc:" + world.Value + ":" + instance.ToString("N")));
        return "vega-trpc-" + Convert.ToHexString(digest.AsSpan(0, 16)) + (control ? "-ctl" : "-msg");
    }

    internal static string PipeName(WorldId world, Guid instance, byte[] key, SandboxPipeOperation operation) =>
        PipeName(world, instance, key, operation != SandboxPipeOperation.Notification) +
        (operation == SandboxPipeOperation.MovePlayer ? "-move" : operation == SandboxPipeOperation.Inspect ? "-inspect" :
         operation == SandboxPipeOperation.PersistenceChange ? "-persistence" : operation == SandboxPipeOperation.Arrival ? "-arrival" : "");

    internal static async ValueTask<PipeResponse> ExchangeAsync(WorldId source, Guid sourceInstance, WorldId target, Guid expectedInstance,
        byte[] key, SandboxPipeOperation operation, PluginClusterNotification? notification, CancellationToken token, SandboxMoveRequest? move = null,
        SandboxInspectionRequest? inspection = null, SandboxPersistenceChange persistenceChange = SandboxPersistenceChange.None, Guid? arrivalId = null)
    {
        using var pipe = new NamedPipeClientStream(".", PipeName(target, expectedInstance, key, operation),
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(token).ConfigureAwait(false);
        byte[] clientNonce = RandomNumberGenerator.GetBytes(32);
        Guid helloId = Guid.NewGuid();
        await BoundedControlFrame.WriteAsync(pipe, MessageKind.Handshake, 0, helloId, clientNonce, MaximumFrameBytes, token).ConfigureAwait(false);
        var helloFrame = await ReadSignedAsync(pipe, key, clientNonce, token).ConfigureAwait(false);
        if (helloFrame.Header.Kind != MessageKind.Handshake || helloFrame.Header.MessageType != 0)
            throw new InvalidDataException("Invalid sandbox transport handshake.");
        if (helloFrame.Header.CorrelationId != helloId) throw new InvalidDataException("Invalid sandbox transport handshake.");
        var hello = JsonSerializer.Deserialize(helloFrame.Payload, SandboxPipeJson.Default.PipeHello);
        if (hello is null || hello.World != target.Value || hello.Nonce is not { Length: 32 } ||
            hello.Instance != expectedInstance)
            throw new InvalidDataException("Sandbox transport instance changed.");
        Guid correlation = Guid.NewGuid();
        byte[] request = JsonSerializer.SerializeToUtf8Bytes(new PipeRequest(source.Value, sourceInstance, hello.Instance, DateTimeOffset.UtcNow, notification, move, inspection, persistenceChange, arrivalId),
            SandboxPipeJson.Default.PipeRequest);
        await WriteSignedAsync(pipe, key, hello.Nonce, MessageKind.Request, (uint)operation, correlation, request, token).ConfigureAwait(false);
        var response = await ReadSignedAsync(pipe, key, hello.Nonce, token, ResponseLimit(operation)).ConfigureAwait(false);
        if (response.Header.Kind != MessageKind.Response || response.Header.MessageType != (uint)operation ||
            response.Header.CorrelationId != correlation)
            throw new InvalidDataException("Invalid sandbox transport response.");
        return JsonSerializer.Deserialize(response.Payload, SandboxPipeJson.Default.PipeResponse)
            ?? throw new InvalidDataException("Missing sandbox transport response.");
    }

    internal static async ValueTask WriteSignedAsync(Stream stream, byte[] key, ReadOnlyMemory<byte> nonce,
        MessageKind kind, uint type, Guid correlation, byte[] payload, CancellationToken token)
    {
        int maximum = kind == MessageKind.Response ? ResponseLimit((SandboxPipeOperation)type) : MaximumFrameBytes;
        if (payload.Length > maximum - SignatureBytes) throw new InvalidDataException("Sandbox transport payload too large.");
        byte[] signed = new byte[SignatureBytes + payload.Length];
        Sign(key, nonce.Span, kind, type, correlation, payload).CopyTo(signed, 0);
        payload.CopyTo(signed, SignatureBytes);
        await BoundedControlFrame.WriteAsync(stream, kind, type, correlation, signed, maximum, token).ConfigureAwait(false);
    }

    private static int ResponseLimit(SandboxPipeOperation operation) => operation switch
    {
        SandboxPipeOperation.Status => MaximumStatusBytes,
        SandboxPipeOperation.Inspect => MaximumInspectionBytes,
        // Up to 32 bounded peer announcements plus the local worlds. Only roster responses use this limit.
        SandboxPipeOperation.Roster => 4 * 1024 * 1024,
        _ => MaximumFrameBytes
    };

    internal static async ValueTask<BoundedControlFrame> ReadSignedAsync(Stream stream, byte[] key,
        ReadOnlyMemory<byte> nonce, CancellationToken token, int maximum = MaximumFrameBytes)
    {
        var frame = await BoundedControlFrame.ReadAsync(stream, maximum, token).ConfigureAwait(false);
        if (frame.Payload.Length < SignatureBytes) throw new InvalidDataException("Missing sandbox transport signature.");
        byte[] payload = frame.Payload[SignatureBytes..];
        byte[] expected = Sign(key, nonce.Span, frame.Header.Kind, frame.Header.MessageType, frame.Header.CorrelationId, payload);
        if (!CryptographicOperations.FixedTimeEquals(frame.Payload.AsSpan(0, SignatureBytes), expected))
            throw new InvalidDataException("Invalid sandbox transport signature.");
        return new(frame.Header, payload);
    }

    private static byte[] Sign(byte[] key, ReadOnlySpan<byte> nonce, MessageKind kind, uint type, Guid correlation,
        ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[21];
        header[0] = (byte)kind;
        BinaryPrimitives.WriteUInt32LittleEndian(header[1..], type);
        correlation.TryWriteBytes(header[5..]);
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hash.AppendData(nonce);
        hash.AppendData(header);
        hash.AppendData(payload);
        return hash.GetHashAndReset();
    }
}
