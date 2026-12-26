using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Vega.Contracts.Cluster;

namespace Vega.Cluster.Transport;

/// <summary>One bounded local lane per direction. The OS restricts both ends to the same user.</summary>
internal sealed class ClusterPipeLink : IDisposable
{
    private const PipeOptions Options = PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous;
    private enum Frame : byte { Hello = 1, Message, Result }

    private const int TagSize = HMACSHA256.HashSizeInBytes;
    private readonly NamedPipeServerStream receiver;
    private readonly string destination;
    private readonly byte[] sendKey;
    private readonly byte[] receiveKey;
    private readonly SemaphoreSlim sending = new(1);

    internal ClusterPipeLink(ServerId local, ServerId peer, byte[] sendSecret, byte[] receiveSecret)
    {
        sendKey = DirectionKey(sendSecret, local, peer);
        receiveKey = DirectionKey(receiveSecret, peer, local);
        destination = Name(sendKey);
        receiver = new NamedPipeServerStream(Name(receiveKey), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, Options);
    }

    private static byte[] DirectionKey(byte[] secret, ServerId from, ServerId to) =>
        HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes($"vega/cluster/v1/{from.Value}/{to.Value}"));

    private static string Name(byte[] key) =>
        "vega-cluster-" + Convert.ToHexString(HMACSHA256.HashData(key, "pipe"u8).AsSpan(0, 16));

    // Fresh challenges authenticate the receiver before any chat is sent and bind both
    // the single request and its acknowledgement to this connection. No bearer token crosses the pipe.
    internal async ValueTask<ClusterDeliveryResult> SendAsync(byte[] body, CancellationToken token)
    {
        await sending.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var pipe = new NamedPipeClientStream(".", destination, PipeDirection.InOut, Options,
                TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(250, token).ConfigureAwait(false);
            var challenge = RandomNumberGenerator.GetBytes(TagSize);
            await pipe.WriteAsync(challenge, token).ConfigureAwait(false);
            byte[] nonce = await ReadAsync(pipe, Frame.Hello, sendKey, challenge, TagSize, token).ConfigureAwait(false);
            await WriteAsync(pipe, Frame.Message, sendKey, nonce, body, token).ConfigureAwait(false);
            var reply = await ReadAsync(pipe, Frame.Result, sendKey, nonce, 1, token).ConfigureAwait(false);
            var status = (ClusterDeliveryStatus)reply[0];
            return new(Enum.IsDefined(status) ? status : ClusterDeliveryStatus.Failed);
        }
        finally { sending.Release(); }
    }

    internal async Task ListenAsync(Func<byte[], CancellationToken, ValueTask<ClusterDeliveryResult>> deliver,
        CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            bool accepted = false;
            try
            {
                await receiver.WaitForConnectionAsync(stopping).ConfigureAwait(false);
                accepted = true;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                deadline.CancelAfter(AuthenticatedClusterTransport.Deadline);
                var token = deadline.Token;
                byte[] challenge = new byte[TagSize];
                await receiver.ReadExactlyAsync(challenge, token).ConfigureAwait(false);
                byte[] nonce = RandomNumberGenerator.GetBytes(TagSize);
                await WriteAsync(receiver, Frame.Hello, receiveKey, challenge, nonce, token).ConfigureAwait(false);
                var body = await ReadAsync(receiver, Frame.Message, receiveKey, nonce, null, token).ConfigureAwait(false);
                ClusterDeliveryResult result = await deliver(body, token).ConfigureAwait(false);
                await WriteAsync(receiver, Frame.Result, receiveKey, nonce, [(byte)result.Status], token).ConfigureAwait(false);
                // DisconnectNamedPipe can discard unread bytes. Wait for the client's close, bounded by the same deadline.
                await receiver.ReadAsync(challenge.AsMemory(0, 1), token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or UnauthorizedAccessException)
            {
                // A failed exchange must not retire a peer's listener.
            }
            finally
            {
                if (accepted)
                {
                    try { receiver.Disconnect(); }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
                }
            }
        }
    }

    private static async ValueTask WriteAsync(Stream stream, Frame kind, byte[] key, byte[] nonce, byte[] payload, CancellationToken token)
    {
        var buffer = new byte[sizeof(int) + TagSize + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, payload.Length);
        var mac = Sign(kind, key, nonce, payload);
        mac.CopyTo(buffer, sizeof(int));
        payload.CopyTo(buffer, sizeof(int) + TagSize);
        await stream.WriteAsync(buffer, token).ConfigureAwait(false);
    }

    private static async ValueTask<byte[]> ReadAsync(Stream stream, Frame kind, byte[] key, byte[] nonce, int? expectedLength, CancellationToken token)
    {
        byte[] header = new byte[sizeof(int) + TagSize];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > AuthenticatedClusterTransport.MaximumWireBytes ||
            (expectedLength.HasValue && length != expectedLength))
            throw new InvalidDataException("Invalid cluster pipe frame length.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(header.AsSpan(sizeof(int)), Sign(kind, key, nonce, payload)))
            throw new InvalidDataException("Invalid cluster pipe frame.");
        return payload;
    }

    private static byte[] Sign(Frame kind, byte[] key, byte[] nonce, byte[] payload)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hmac.AppendData([(byte)kind]);
        hmac.AppendData(nonce);
        hmac.AppendData(payload);
        return hmac.GetHashAndReset();
    }

    public void Dispose() => receiver.Dispose();
}
