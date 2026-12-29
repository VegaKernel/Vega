using static Vega.Contracts.Localization.VegaText;
using System.Buffers;
using System.Net;
using System.Net.Sockets;
using Terraria.Net;
using Terraria.Net.Sockets;
using TerrariaRuntime;

namespace Vega.Terraria.Networking;

/// <summary>
/// An accepted TCP socket. Native sends use one owned FIFO; native receives preserve their one-request
/// callback contract. No worker invokes a send callback or reads Terraria world state.
/// </summary>
internal sealed class NativeTcpConnection : ISocket, IBorrowedPacketSocket
{
    private readonly object readGate = new();
    private readonly Socket socket;
    private readonly TransferableSocketReactor.Registration? transferable;
    private readonly TcpAddress address;
    private readonly NativeOutboundQueue outbound;
    private readonly Action? afterEnqueue;
    private readonly Func<bool>? shouldDeferWake;
    private readonly Action<long, NativeOutboundEnqueueResult>? onSendRejected;
    private readonly Action<long, string, Exception>? onFault;
    private readonly ArrayPool<byte> readPool;
    private readonly int maxReceiveBytes;
    private readonly TaskCompletionSource readsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ReadOperation? pendingRead;
    private int readOperations;
    private int closed;
    private int faultReported;
    private bool receivedData;
    private bool receivePaused;
    private int deferredWakeBound;
    private long socketWriteCalls;
    private bool closeCompleted;

    public NativeTcpConnection(Socket socket, long generation, NativeTcpTransportOptions options,
        NativeOutboundBudget budget, ArrayPool<byte>? readPool = null, Action? afterEnqueue = null,
        Action<long, NativeOutboundEnqueueResult>? onSendRejected = null, Func<bool>? shouldDeferWake = null,
        TransferableSocketReactor? reactor = null, Action<long, string, Exception>? onFault = null)
    {
        this.socket = socket ?? throw new ArgumentNullException(nameof(socket));
        if (socket.RemoteEndPoint is not IPEndPoint remote) throw new ArgumentException(GetText("An accepted TCP socket is required."), nameof(socket));
        address = new TcpAddress(remote.Address, remote.Port);
        Generation = generation;
        this.afterEnqueue = afterEnqueue;
        this.shouldDeferWake = shouldDeferWake;
        this.onSendRejected = onSendRejected;
        this.onFault = onFault;
        socket.NoDelay = true;
        ConfigureKeepAlive(socket);
        transferable = reactor?.Register(socket);
        maxReceiveBytes = options.MaxReceiveBytes;
        this.readPool = readPool ?? ArrayPool<byte>.Shared;
        outbound = new(options.MaxOutstandingPerConnection, options.MaxRetainedBytesPerConnection,
            options.MaxSendBytes, sharedBudget: budget, maxBatchRequests: options.MaxBatchRequests,
            edgeTriggeredWake: options.EdgeTriggeredWake, measureAge: options.MeasureQueueAge,
            singleCancellationWake: options.SingleCancellationWake, skipEmptyCompletionGate: options.SkipEmptyCompletionGate,
            producerBatching: options.ProducerBatching);
        // The queue always observes cancellation between writes. In the dispose-only experiment,
        // the owner interrupts an in-flight send via Close/Dispose rather than registering the
        // queue token with every OS operation. Overflow also closes this exact socket.
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<int>> writeSome = transferable is not null
            ? transferable.SendAsync : options.CancelPendingSocketSend
            ? (data, token) => socket.SendAsync(data, SocketFlags.None, token)
            : (data, _) => socket.SendAsync(data, SocketFlags.None);
        if (options.MeasureQueueAge)
        {
            var nativeWrite = writeSome;
            writeSome = (data, token) =>
            {
                Interlocked.Increment(ref socketWriteCalls);
                return nativeWrite(data, token);
            };
        }
        Completion = ObserveWriterAsync(outbound.RunWriterAsync(writeSome));
    }

    public long Generation { get; }
    public bool IsClosed => Volatile.Read(ref closed) != 0;
    public Task<NativeOutboundWriterResult> Completion { get; }
    public NativeOutboundQueueSnapshot OutboundSnapshot => outbound.Snapshot;
    public NativeOutboundQueueAge ReadQueueAge() => outbound.ReadAge();
    internal long SocketWriteCalls => Interlocked.Read(ref socketWriteCalls);

    public bool IsConnected() => !IsClosed;
    internal bool CanStartReceive => !IsClosed && !Volatile.Read(ref receivePaused);

    public bool IsDataAvailable()
    {
        if (!CanStartReceive) return false;
        try { return socket.Poll(0, SelectMode.SelectRead); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            ReportFault("read-readiness", ex);
            Close();
            return false;
        }
    }

    public RemoteAddress GetRemoteAddress() => address;

    public void AsyncSend(byte[] data, int offset, int size, SocketSendCallback callback, object? state = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        SendBorrowed(data.AsSpan(offset, size), callback, state);
    }

    public void SendBorrowed(ReadOnlySpan<byte> packet, SocketSendCallback callback, object? state)
    {
        bool deferWake = Volatile.Read(ref deferredWakeBound) != 0 && shouldDeferWake?.Invoke() == true;
        NativeOutboundEnqueueResult result = outbound.TryEnqueue(packet, Generation, callback, state, deferWake);
        // Unbinding can race publication of a deferred request. Either the unbind
        // flush or this post-publication recheck must release that writer.
        if (deferWake && Volatile.Read(ref deferredWakeBound) == 0) outbound.FlushDeferredWake();
        if (result == NativeOutboundEnqueueResult.Accepted)
        {
            afterEnqueue?.Invoke();
        }
        else
        {
            Close();
            if (result != NativeOutboundEnqueueResult.Closed) onSendRejected?.Invoke(Generation, result);
        }
    }

    internal void SetDeferredWakeBound(bool bound)
    {
        Volatile.Write(ref deferredWakeBound, bound ? 1 : 0);
        if (!bound) outbound.FlushDeferredWake();
    }

    internal void FlushDeferredWake() => outbound.FlushDeferredWake();

    public bool TryReadCompletion(out NativeSendCompletion completion) => outbound.TryReadCompletion(out completion);
    internal int ReadCompletions(Span<NativeSendCompletion> destination) => outbound.ReadCompletions(destination);

    public void AsyncReceive(byte[] data, int offset, int size, SocketReceiveCallback callback, object? state = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(callback);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        _ = data.AsMemory(offset, size);
        ReadOperation? request = null;
        lock (readGate)
        {
            if (!IsClosed && receivePaused)
            {
                // RemoteClient.Update can have passed its readiness check just
                // before the pause. Do not report EOF or strand its read flag.
                ReleaseNativeReadFlag(callback);
                return;
            }
            if (!IsClosed && size <= maxReceiveBytes)
            {
                if (pendingRead is not null) throw new InvalidOperationException(GetText("Only one native read may be pending."));
                byte[] scratch = readPool.Rent(size);
                if (scratch.Length <= maxReceiveBytes)
                {
                    request = new ReadOperation(data, offset, size, scratch, callback, state);
                    pendingRead = request;
                    readOperations++;
                }
                else readPool.Return(scratch);
            }
        }

        if (request is not null)
            _ = ReadAsync(request);
        else
        {
            // Native RemoteClient.Update marks _isReading before calling AsyncReceive.
            // Even a read rejected by close must release that native pending-read flag.
            InvokeReceive(callback, state, 0);
            Close();
        }
    }

    // Only the game-thread owner may pause/resume a live connection. This
    // suspends receive without reporting native EOF (which means termination).
    // The owner must clear native _isReading after ReadQuiescent is true.
    internal bool TryPauseForHandoff()
    {
        lock (readGate)
        {
            if (IsClosed || transferable is null || receivePaused) return false;
            Volatile.Write(ref receivePaused, true);
            transferable.CancelPendingReceive();
            return true;
        }
    }

    internal bool ReadQuiescent
    {
        get { lock (readGate) return receivePaused && !IsClosed && readOperations == 0; }
    }

    internal Socket? GetPausedSocket()
    {
        lock (readGate) return receivePaused && !IsClosed && readOperations == 0 ? socket : null;
    }

    internal bool ResumeAfterHandoffAbort()
    {
        lock (readGate)
        {
            if (IsClosed || !receivePaused || readOperations != 0) return false;
            Volatile.Write(ref receivePaused, false);
            return true;
        }
    }

    /// <summary>Irreversibly retires this wrapper, not the shared TCP connection.
    /// The caller receives sole ownership of the local descriptor.</summary>
    internal Socket? TryCommitHandoff()
    {
        lock (readGate)
        {
            if (IsClosed || transferable is null || !receivePaused || readOperations != 0 || !outbound.TrySealEmpty())
                return null;
            Socket? detached = transferable.TryDetach();
            if (detached is null)
            {
                // A sealed empty writer cannot own a pending send. Fail closed if
                // that invariant is ever violated rather than share ambiguous I/O.
                Close();
                return null;
            }
            Volatile.Write(ref closed, 1);
            closeCompleted = true;
            SignalReadDrain();
            return detached;
        }
    }
    public void Close()
    {
        ReadOperation? read;
        lock (readGate)
        {
            if (IsClosed) return;
            Volatile.Write(ref closed, 1);
            read = pendingRead;
            pendingRead = null; // Close claims this request; only the worker owns/returns the scratch.
        }
        outbound.Abort();
        try { if (transferable is not null) transferable.Dispose(); else socket.Dispose(); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        try
        {
            if (read is not null) InvokeReceive(read.Callback, read.State, 0);
        }
        finally
        {
            lock (readGate)
            {
                closeCompleted = true;
                SignalReadDrain();
            }
        }
    }

    public bool StartListening(SocketConnectionAccepted callback) => throw new NotSupportedException(GetText("An accepted socket cannot listen."));
    public void StopListening() => throw new NotSupportedException(GetText("An accepted socket cannot listen."));
    public void Connect(RemoteAddress remoteAddress) => throw new NotSupportedException(GetText("This socket is already accepted."));

    private async Task ReadAsync(ReadOperation request)
    {
        int count = 0;
        bool failed = false;
        bool cancelledForTransfer = false;
        try
        {
            Memory<byte> buffer = request.Scratch.AsMemory(0, request.Size);
            ValueTask<int> receive;
            if (transferable is null) receive = socket.ReceiveAsync(buffer, SocketFlags.None);
            else lock (readGate)
            {
                // Pause and submission must linearize: otherwise a read can arm after
                // the transfer has cancelled the previous reactor operation.
                if (receivePaused) throw new OperationCanceledException();
                receive = transferable.ReceiveAsync(buffer);
            }
            count = await receive.ConfigureAwait(false);
            failed = count == 0;
            if (!failed) receivedData = true;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref receivePaused)) { cancelledForTransfer = true; }
        catch (Exception ex) { failed = true; ReportFault(receivedData ? "receive" : "first-receive", ex); }

        try
        {
            bool claimed;
            lock (readGate)
            {
                claimed = ReferenceEquals(pendingRead, request);
                try
                {
                    if (claimed && count > 0)
                        request.Scratch.AsSpan(0, count).CopyTo(request.Destination.AsSpan(request.Offset, count));
                }
                finally
                {
                    // Return before the callback can allow the next native read. If Close won the claim,
                    // this operation never touched the native buffer after its zero callback.
                    readPool.Return(request.Scratch);
                    if (claimed) pendingRead = null;
                }
            }
            if (claimed && cancelledForTransfer) ReleaseNativeReadFlag(request.Callback);
            else if (claimed) InvokeReceive(request.Callback, request.State, count);
        }
        finally
        {
            if (failed) Close();
            lock (readGate)
            {
                readOperations--;
                SignalReadDrain();
            }
        }
    }

    private void ReleaseNativeReadFlag(SocketReceiveCallback callback)
    {
        if (callback.Target is global::Terraria.RemoteClient client && ReferenceEquals(client.Socket, this) &&
            callback.Method.Name == nameof(global::Terraria.RemoteClient.ServerReadCallBack))
            client._isReading = false;
    }
    private void InvokeReceive(SocketReceiveCallback callback, object? state, int count)
    {
        try { callback(state, count); }
        catch (Exception ex)
        {
            ReportFault("receive-callback", ex);
            // Vanilla TcpSocket also retries the native read callback with zero after a callback
            // exception, allowing its _isReading flag to clear. Do not retry arbitrary callbacks.
            if (count > 0 && callback.Target is global::Terraria.RemoteClient &&
                callback.Method.Name == nameof(global::Terraria.RemoteClient.ServerReadCallBack))
            {
                try { callback(state, 0); } catch (Exception) { }
            }
            Close();
        }
    }

    private async Task<NativeOutboundWriterResult> ObserveWriterAsync(Task<NativeOutboundWriterResult> writer)
    {
        NativeOutboundWriterResult result = await writer.ConfigureAwait(false);
        if (result.Status == NativeOutboundWriterStatus.Faulted && result.Error is { } error)
            ReportFault("send", error);
        Close();
        await readsDrained.Task.ConfigureAwait(false);
        return result;
    }

    // Report only the first unexpected failure. Normal EOF, close and handoff
    // cancellation are not errors. Logging must never prevent socket cleanup.
    internal void ReportFault(string stage, Exception error)
    {
        if (IsClosed || onFault is null || Interlocked.Exchange(ref faultReported, 1) != 0) return;
        try { onFault(Generation, stage, error); } catch (Exception) { }
    }

    private static void ConfigureKeepAlive(Socket connection)
    {
        // Detect half-open mobile/NAT links without polling every connection
        // on the game thread. Unsupported OS options leave the native defaults.
        TrySet(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, 1);
        TrySet(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 60);
        TrySet(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 15);
        TrySet(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 4);

        void TrySet(SocketOptionLevel level, SocketOptionName option, int value)
        {
            try { connection.SetSocketOption(level, option, value); }
            catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException) { }
        }
    }

    private void SignalReadDrain()
    {
        if (closeCompleted && readOperations == 0) readsDrained.TrySetResult();
    }

    private sealed record ReadOperation(byte[] Destination, int Offset, int Size, byte[] Scratch, SocketReceiveCallback Callback, object? State);
}
