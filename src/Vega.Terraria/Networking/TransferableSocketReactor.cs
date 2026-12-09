using System.Net;
using System.Net.Sockets;

namespace Vega.Terraria.Networking;

/// <summary>
/// Optional readiness-driven data plane. Accepted sockets never use OS asynchronous
/// I/O, so their kernel connection remains eligible for Windows process handoff.
/// The reactor owns one worker and at most one read and write per connection.
/// </summary>
internal sealed class TransferableSocketReactor : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<Socket, Registration> registrations = [];
    private readonly Socket wakeReader;
    private readonly Socket wakeWriter;
    private readonly byte[] wakeByte = [1];
    private readonly Task worker;
    private bool wakePending;
    private volatile bool disposed;

    public TransferableSocketReactor()
    {
        wakeReader = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        wakeWriter = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            wakeReader.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            wakeReader.Blocking = false;
            wakeWriter.Connect(wakeReader.LocalEndPoint!);
            wakeWriter.Blocking = false;
            worker = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch
        {
            wakeReader.Dispose();
            wakeWriter.Dispose();
            throw;
        }
    }

    public Registration Register(Socket socket)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            socket.Blocking = false;
            var registration = new Registration(this, socket);
            registrations.Add(socket, registration);
            return registration;
        }
    }

    private ValueTask<int> SubmitReceive(Registration registration, Memory<byte> read)
    {
        lock (gate)
        {
            if (disposed || registration.Closed) return ValueTask.FromException<int>(new ObjectDisposedException(nameof(Registration)));
            if (registration.Read is not null) return ValueTask.FromException<int>(new InvalidOperationException("A socket operation is already pending."));
            var operation = new Operation(read, default, default);
            registration.Read = operation;
            WakeLocked();
            return new(operation.Completion.Task);
        }
    }

    private ValueTask<int> SubmitWrite(Registration registration, ReadOnlyMemory<byte> write, CancellationToken token)
    {
        if (token.IsCancellationRequested) return ValueTask.FromCanceled<int>(token);
        // Independent writable sockets need not serialize their nonblocking
        // system calls behind the readiness registry. Closing/detaching a socket
        // still serializes against that socket's current write.
        lock (registration.WriteGate)
        {
            if (disposed || registration.Closed) return ValueTask.FromException<int>(new ObjectDisposedException(nameof(Registration)));
            if (registration.Write is not null || registration.ReservingWrite)
                return ValueTask.FromException<int>(new InvalidOperationException("A socket operation is already pending."));
            try { return ValueTask.FromResult(registration.Socket.Send(write.Span, SocketFlags.None)); }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock) { registration.ReservingWrite = true; }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return ValueTask.FromException<int>(ex); }
        }

        // Never acquire the registry gate while holding WriteGate. Reserve the
        // pending write across this lock transition so detach or another writer
        // cannot overtake a backpressured submission.
        lock (gate)
        lock (registration.WriteGate)
        {
            registration.ReservingWrite = false;
            if (disposed || registration.Closed) return ValueTask.FromException<int>(new ObjectDisposedException(nameof(Registration)));
            if (token.IsCancellationRequested) return ValueTask.FromCanceled<int>(token);
            var operation = new Operation(default, write, token);
            registration.Write = operation;
            WakeLocked();
            return new(operation.Completion.Task);
        }
    }

    private void WakeLocked()
    {
        if (wakePending) return;
        wakePending = true;
        // A bounded Select timeout also recovers from an unavailable wake datagram.
        try { wakeWriter.Send(wakeByte); }
        catch (SocketException) { }
    }

    private void Run()
    {
        var read = new List<Socket>(513);
        var write = new List<Socket>(512);
        try
        {
            while (true)
            {
                lock (gate)
                {
                    if (disposed) return;
                    DrainWakeLocked();
                    read.Clear();
                    write.Clear();
                    read.Add(wakeReader);
                    foreach (var registration in registrations.Values)
                    {
                        CancelIfRequested(ref registration.Read);
                        if (registration.Write is { Token.IsCancellationRequested: true })
                            lock (registration.WriteGate) CancelIfRequested(ref registration.Write);
                        if (registration.Read is not null) read.Add(registration.Socket);
                        if (registration.Write is not null) write.Add(registration.Socket);
                    }
                }
                try { Socket.Select(read, write, null, 100_000); }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    // Close can invalidate a readiness snapshot outside the gate. Rebuild it.
                    continue;
                }
                foreach (Socket socket in read)
                    if (!ReferenceEquals(socket, wakeReader)) CompleteReady(socket, writing: false);
                foreach (Socket socket in write) CompleteReady(socket, writing: true);
            }
        }
        finally
        {
            lock (gate)
            {
                disposed = true;
                foreach (var registration in registrations.Values) CloseLocked(registration);
                registrations.Clear();
            }
        }
    }

    private void DrainWakeLocked()
    {
        if (!wakePending) return;
        try
        {
            // Only one datagram is outstanding while the flag is set.
            if (wakeReader.Poll(0, SelectMode.SelectRead)) wakeReader.Receive(wakeByte);
        }
        catch (SocketException) { }
        wakePending = false;
    }

    private void CompleteReady(Socket socket, bool writing)
    {
        lock (gate)
        {
            if (disposed || !registrations.TryGetValue(socket, out var registration) || registration.Closed) return;
            if (writing)
            {
                lock (registration.WriteGate) CompleteReadyLocked(socket, ref registration.Write, writing: true);
            }
            else CompleteReadyLocked(socket, ref registration.Read, writing: false);
        }
    }

    private static void CompleteReadyLocked(Socket socket, ref Operation? pending, bool writing)
    {
        if (pending is not { } operation) return;
        if (operation.Token.IsCancellationRequested)
        {
            pending = null;
            operation.Completion.TrySetCanceled(operation.Token);
            return;
        }
        try
        {
            int count = writing
                ? socket.Send(operation.Write.Span, SocketFlags.None)
                : socket.Receive(operation.Read.Span, SocketFlags.None);
            pending = null;
            operation.Completion.TrySetResult(count);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock) { }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            pending = null;
            operation.Completion.TrySetException(ex);
        }
    }

    private static void CancelIfRequested(ref Operation? pending)
    {
        if (pending is not { Token.IsCancellationRequested: true } operation) return;
        pending = null;
        operation.Completion.TrySetCanceled(operation.Token);
    }

    private bool CancelPendingReceive(Registration registration)
    {
        lock (gate)
        {
            if (disposed || registration.Closed || registration.Read is not { } operation) return false;
            registration.Read = null;
            operation.Completion.TrySetCanceled();
            WakeLocked();
            return true;
        }
    }
    private Socket? TryDetach(Registration registration)
    {
        lock (gate)
        lock (registration.WriteGate)
        {
            if (disposed || registration.Closed || registration.Read is not null || registration.Write is not null || registration.ReservingWrite)
                return null;
            registrations.Remove(registration.Socket);
            registration.Closed = true;
            WakeLocked();
            return registration.Socket;
        }
    }

    private void Close(Registration registration)
    {
        lock (gate)
        {
            if (registration.Closed) return;
            registrations.Remove(registration.Socket);
            CloseLocked(registration);
            if (!disposed) WakeLocked();
        }
    }

    private static void CloseLocked(Registration registration)
    {
        lock (registration.WriteGate)
        {
            registration.Closed = true;
            registration.Socket.Dispose();
            var failure = new ObjectDisposedException(nameof(Registration));
            registration.Read?.Completion.TrySetException(failure);
            registration.Write?.Completion.TrySetException(failure);
            registration.Read = registration.Write = null;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (!disposed) { disposed = true; WakeLocked(); }
        }
        try { worker.GetAwaiter().GetResult(); }
        finally { wakeReader.Dispose(); wakeWriter.Dispose(); }
    }

    internal sealed class Registration(TransferableSocketReactor owner, Socket socket) : IDisposable
    {
        internal readonly Socket Socket = socket;
        internal readonly object WriteGate = new();
        internal bool Closed;
        internal bool ReservingWrite;
        internal Operation? Read;
        internal Operation? Write;
        internal bool CancelPendingReceive() => owner.CancelPendingReceive(this);
        public ValueTask<int> ReceiveAsync(Memory<byte> bytes) => owner.SubmitReceive(this, bytes);
        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) =>
            owner.SubmitWrite(this, bytes, token);
        /// <summary>Relinquish a quiescent socket without disposing it; the caller becomes its owner.</summary>
        internal Socket? TryDetach() => owner.TryDetach(this);
        public void Dispose() => owner.Close(this);
    }

    internal sealed record Operation(Memory<byte> Read, ReadOnlyMemory<byte> Write, CancellationToken Token)
    {
        public TaskCompletionSource<int> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
