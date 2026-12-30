using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using NUnit.Framework;
using Terraria.Net.Sockets;
using TerrariaRuntime;
using Vega.Contracts.Operations;
using Vega.Terraria.Networking;

namespace Vega.Runtime.Tests;

[TestFixture]
public sealed class NativeTcpTransportTests
{
    private sealed class FaultRecorder : IOperationsLogger
    {
        public List<Exception?> Errors { get; } = new();
        public void Log(OperationsLogLevel level, string source, string text, Exception? exception = null,
            string? correlationId = null) => Errors.Add(exception);
    }

    [Test]
    public void ReceiveResetsAreSummarizedButSocketAndCallbackFailuresStayVisible()
    {
        var recorder = new FaultRecorder();
        var reset = new SocketException((int)SocketError.ConnectionReset);
        var timeout = new SocketException((int)SocketError.TimedOut);
        using (var log = new TcpFaultLog(recorder))
        {
            log.Report(1, "first-receive", reset);
            log.Report(2, "receive", reset);
            log.Report(3, "first-receive", reset);
            log.Report(4, "receive", timeout);
            log.Report(5, "send", reset);
            log.Report(6, "receive-callback", reset);
            Assert.That(recorder.Errors, Is.EqualTo(new Exception?[] { null, timeout, reset, reset }));
        }
        Assert.That(recorder.Errors, Has.Count.EqualTo(5));
        Assert.That(recorder.Errors.Last(), Is.Null);
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Test]
    public async Task IndependentReactorWritesPreservePayloadsAndPermitQuiescentDetach()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var reactor = new TransferableSocketReactor();
        using var deadline = new CancellationTokenSource(Timeout);
        async Task CheckPeer(TcpClient peer, Socket raw, int index)
        {
            using var registration = reactor.Register(raw);
            byte[] expected = new byte[64 * 1024];
            new Random(index).NextBytes(expected);
            byte[] received = new byte[expected.Length];
            var read = peer.GetStream().ReadExactlyAsync(received, deadline.Token);
            for (int offset = 0; offset < expected.Length;)
            {
                int length = Math.Min(257, expected.Length - offset);
                int written = await registration.SendAsync(expected.AsMemory(offset, length), deadline.Token);
                Assert.That(written, Is.GreaterThan(0));
                offset += written;
            }
            await read;
            Assert.That(received, Is.EqualTo(expected));
            Assert.That(registration.TryDetach(), Is.SameAs(raw));
            Assert.That(raw.Connected, Is.True);
        }
        var pairs = new List<(TcpClient Peer, Socket Socket)>();
        try
        {
            for (int i = 0; i < 8; i++)
            {
                var peer = new TcpClient();
                try
                {
                    await peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, deadline.Token);
                    pairs.Add((peer, await listener.AcceptSocketAsync(deadline.Token)));
                }
                catch { peer.Dispose(); throw; }
            }
            await Task.WhenAll(pairs.Select((pair, i) => Task.Run(() => CheckPeer(pair.Peer, pair.Socket, i)))).WaitAsync(Timeout);
        }
        finally
        {
            foreach (var pair in pairs) { pair.Peer.Dispose(); pair.Socket.Dispose(); }
        }
    }

    [Test]
    public async Task HandoffCancelsIdleReadWithoutEofRollsBackAndCommitsOnlyAfterSendCompletions()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = new TcpClient();
        await peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var raw = await listener.AcceptSocketAsync();
        using var reactor = new TransferableSocketReactor();
        var options = new NativeTcpTransportOptions { UseTransferableTcp = true };
        var budget = new NativeOutboundBudget(options.MaxOutstandingPerWorld, options.MaxRetainedBytesPerWorld);
        var connection = new NativeTcpConnection(raw, 1, options, budget, reactor: reactor);
        try
        {
            Assert.That(raw.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive), Is.EqualTo(1));
            int receiveCallbacks = 0;
            byte[] received = new byte[1];
            connection.AsyncReceive(received, 0, 1, (_, _) => Interlocked.Increment(ref receiveCallbacks));
            Assert.That(connection.TryPauseForHandoff(), Is.True);
            await UntilAsync(() => connection.ReadQuiescent);
            Assert.That(connection.CanStartReceive, Is.False);
            Assert.That(receiveCallbacks, Is.Zero);
            Assert.That(connection.ResumeAfterHandoffAbort(), Is.True);
            connection.AsyncReceive(received, 0, 1, (_, count) => Interlocked.Add(ref receiveCallbacks, count));
            await peer.GetStream().WriteAsync(new byte[] { 4 });
            await UntilAsync(() => Volatile.Read(ref receiveCallbacks) == 1);
            Assert.That(received[0], Is.EqualTo(4));

            Assert.That(connection.TryPauseForHandoff(), Is.True);
            await UntilAsync(() => connection.ReadQuiescent);
            connection.AsyncSend(new byte[] { 5 }, 0, 1, _ => { });
            await peer.GetStream().ReadExactlyAsync(received).AsTask().WaitAsync(Timeout);
            await UntilAsync(() => connection.OutboundSnapshot.PendingCompletions == 1);
            Assert.That(connection.TryCommitHandoff(), Is.Null, "Accepted callbacks cannot be discarded.");
            Assert.That(connection.TryReadCompletion(out _), Is.True);
            using var detached = connection.TryCommitHandoff();
            Assert.That(detached, Is.SameAs(raw));
            await connection.Completion.WaitAsync(Timeout);
            Assert.That(connection.IsClosed, Is.True);
            Assert.That(budget.Snapshot, Is.EqualTo((0, 0L)));
            Assert.That(detached!.Send(new byte[] { 6 }), Is.EqualTo(1));
            await peer.GetStream().ReadExactlyAsync(received).AsTask().WaitAsync(Timeout);
            Assert.That(received[0], Is.EqualTo(6));
        }
        finally { connection.Close(); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CallbackFailureIsReportedOnceAndReplacementConnectionRemainsUsable(bool transferable)
    {
        var faults = new ConcurrentQueue<(long Generation, string Stage, Exception Error)>();
        await using var fixture = new Fixture(new NativeTcpTransportOptions { UseTransferableTcp = transferable },
            onFault: (generation, stage, error) => faults.Enqueue((generation, stage, error)));
        var (peer, first) = await fixture.ConnectAsync();
        using (peer)
        {
            fixture.Bind(1, first);
            first.AsyncReceive(new byte[1], 0, 1, (_, _) => throw new InvalidOperationException("fixture callback failure"));
            await peer.GetStream().WriteAsync(new byte[] { 42 });
            await first.Completion.WaitAsync(Timeout);
            Assert.That(faults.Count, Is.EqualTo(1));
            Assert.That(faults.Single().Generation, Is.EqualTo(first.Generation));
            Assert.That(faults.Single().Stage, Is.EqualTo("receive-callback"));
        }
        var (replacementPeer, replacement) = await fixture.ConnectAsync();
        using (replacementPeer)
        {
            fixture.Bind(1, replacement);
            var received = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            byte[] buffer = new byte[1];
            replacement.AsyncReceive(buffer, 0, 1, (_, count) => received.TrySetResult(count));
            await replacementPeer.GetStream().WriteAsync(new byte[] { 17 });
            Assert.That(await received.Task.WaitAsync(Timeout), Is.EqualTo(1));
            Assert.That(buffer[0], Is.EqualTo(17));
            Assert.That(replacement.Generation, Is.Not.EqualTo(first.Generation));
            Assert.That(faults.Count, Is.EqualTo(1));
        }
    }
    [Test]
    public async Task TransferableReactorRelinquishesOnlyQuiescentSocketAndRetainsConnection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = new TcpClient();
        await peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var raw = await listener.AcceptSocketAsync();
        using var original = new TransferableSocketReactor();
        using var replacement = new TransferableSocketReactor();
        using var registration = original.Register(raw);
        byte[] received = new byte[1];
        var pending = registration.ReceiveAsync(received).AsTask();
        Assert.That(registration.TryDetach(), Is.Null);
        await peer.GetStream().WriteAsync(new byte[] { 7 });
        Assert.That(await pending.WaitAsync(Timeout), Is.EqualTo(1));
        Assert.That(received[0], Is.EqualTo(7));
        Socket? detached = registration.TryDetach();
        Assert.That(detached, Is.SameAs(raw));
        registration.Dispose();
        using var adopted = replacement.Register(detached!);
        Assert.That(await adopted.SendAsync(new byte[] { 8 }, default).AsTask().WaitAsync(Timeout), Is.EqualTo(1));
        await peer.GetStream().ReadExactlyAsync(received).AsTask().WaitAsync(Timeout);
        Assert.That(received[0], Is.EqualTo(8));
        Assert.That(registration.TryDetach(), Is.Null);
    }

    [Test]
    public async Task LivePortChangeKeepsOldPeersAndFailedBindsLeaveTheListenerRunning()
    {
        await using var fixture = new Fixture();
        NativeTcpListener listener = fixture.Host.Listener;
        int original = listener.LocalEndPoint!.Port;
        var (peer, connection) = await fixture.ConnectAsync();
        using var existing = peer;
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int target = ((IPEndPoint)reservation.LocalEndpoint).Port;
        int published = original;
        Assert.Throws<SocketException>(() => listener.ChangePort(target, port => published = port));
        Assert.That(listener.LocalEndPoint.Port, Is.EqualTo(original));
        Assert.That(published, Is.EqualTo(original));
        reservation.Stop();
        Assert.Throws<IOException>(() => listener.ChangePort(target, _ => throw new IOException("route publish failed")));
        listener.ChangePort(target, port => published = port);
        Assert.That(published, Is.EqualTo(target));
        var (newPeer, _) = await fixture.ConnectAsync();
        using var replacement = newPeer;
        using var oldPort = new TcpClient();
        await Assert.ThrowsAsync<SocketException>(async () => await oldPort.ConnectAsync(IPAddress.Loopback, original).WaitAsync(Timeout));
        fixture.Bind(0, connection);
        connection.AsyncSend([42], 0, 1, _ => { }, null);
        byte[] received = new byte[1];
        await existing.GetStream().ReadExactlyAsync(received).AsTask().WaitAsync(Timeout);
        Assert.That(received[0], Is.EqualTo(42));
    }

    [Test]
    public async Task CompletionBurstPreservesPeerFifoFairnessCountAndRetirement()
    {
        await using var fixture = new Fixture(new NativeTcpTransportOptions
        {
            CompletionDrainBatch = 4, MaxCallbacksPerPass = 5, CallbackBudget = TimeSpan.FromSeconds(1)
        });
        var (firstPeer, first) = await fixture.ConnectAsync();
        var (secondPeer, second) = await fixture.ConnectAsync();
        using (firstPeer)
        using (secondPeer)
        {
            fixture.Bind(1, first);
            fixture.Bind(2, second);
            List<int> delivered = [];
            for (int i = 0; i < 6; i++)
                first.AsyncSend([1], 0, 1, state => delivered.Add((int)state!), i);
            second.AsyncSend([2], 0, 1, _ => { delivered.Add(10); second.Close(); });
            second.AsyncSend([2], 0, 1, _ => delivered.Add(11));
            await UntilAsync(() => first.OutboundSnapshot.PendingCompletions == 6 && second.OutboundSnapshot.PendingCompletions == 2);

            Assert.That(fixture.Host.DrainCompletions(), Is.EqualTo(5));
            Assert.That(delivered, Is.EqualTo(new[] { 0, 1, 2, 3, 10 }));
            Assert.That(second.IsClosed, Is.True);
            Assert.That(fixture.Host.DrainCompletions(), Is.EqualTo(2));
            Assert.That(delivered, Is.EqualTo(new[] { 0, 1, 2, 3, 10, 4, 5 }));
            Assert.That(fixture.Host.Retained, Is.EqualTo((0, 0L)));
        }
    }

    [Test]
    public async Task HandoffDrainsOnlyThePausedSocketAndRetainsTheCallbackBudget()
    {
        await using var fixture = new Fixture(new NativeTcpTransportOptions
        {
            UseTransferableTcp = true, CompletionDrainBatch = 2, MaxCallbacksPerPass = 3, CallbackBudget = TimeSpan.FromSeconds(1)
        });
        var (peer, moving) = await fixture.ConnectAsync();
        var (otherPeer, other) = await fixture.ConnectAsync();
        using (peer)
        using (otherPeer)
        {
            fixture.Bind(1, moving);
            fixture.Bind(2, other);
            List<int> delivered = [];
            for (int i = 0; i < 4; i++) moving.AsyncSend([1], 0, 1, state => delivered.Add((int)state!), i);
            other.AsyncSend([1], 0, 1, _ => delivered.Add(9));
            await UntilAsync(() => moving.OutboundSnapshot.PendingCompletions == 4 && other.OutboundSnapshot.PendingCompletions == 1);
            fixture.Host.DrainHandoffCompletions(1, moving);
            Assert.That(delivered, Is.Empty);
            Assert.That(moving.TryPauseForHandoff(), Is.True);
            fixture.Host.DrainHandoffCompletions(2, moving);
            Assert.That(delivered, Is.Empty);
            fixture.Host.DrainHandoffCompletions(1, moving);
            Assert.That(delivered, Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(moving.TryCommitHandoff(), Is.Null);
            fixture.Host.DrainHandoffCompletions(1, moving);
            Assert.That(delivered, Is.EqualTo(new[] { 0, 1, 2, 3 }));
            using var socket = moving.TryCommitHandoff();
            Assert.That(socket, Is.Not.Null);
            Assert.That(fixture.Host.DrainCompletions(), Is.EqualTo(1));
            Assert.That(delivered, Is.EqualTo(new[] { 0, 1, 2, 3, 9 }));
        }
    }

    [Test]
    public async Task CompletionBurstSkipsAlreadyDequeuedCallbacksAfterPeerClose()
    {
        await using var fixture = new Fixture(new NativeTcpTransportOptions
        {
            CompletionDrainBatch = 4, CallbackBudget = TimeSpan.FromSeconds(1)
        });
        var (peer, connection) = await fixture.ConnectAsync();
        using (peer)
        {
            fixture.Bind(1, connection);
            int callbacks = 0;
            connection.AsyncSend([1], 0, 1, _ => { callbacks++; connection.Close(); });
            for (int i = 0; i < 3; i++) connection.AsyncSend([1], 0, 1, _ => callbacks++);
            await UntilAsync(() => connection.OutboundSnapshot.PendingCompletions == 4);
            Assert.That(fixture.Host.DrainCompletions(), Is.EqualTo(4));
            Assert.That(callbacks, Is.EqualTo(1));
            Assert.That(fixture.Host.Retained, Is.EqualTo((0, 0L)));
        }
    }

    [Test]
    [NonParallelizable]
    public void ExplicitAttachSelectsCandidateFactoryAndDisposeRestoresPreviousFactory()
    {
        var previous = Hooks.Netplay.ServerTcpListenerFactory;
        bool previousUpnp = global::Terraria.Netplay.UseUPNP;
        using var host = new NativeTcpTransportHost(new NativeTcpTransportOptions());
        host.Attach();
        try
        {
            global::Terraria.Netplay.UseUPNP = true;
            Assert.That(Hooks.Netplay.InvokeCreateServerTcpListener(), Is.SameAs(host.Listener));
            Assert.That(global::Terraria.Netplay.UseUPNP, Is.False);
        }
        finally
        {
            global::Terraria.Netplay.UseUPNP = previousUpnp;
            host.Dispose();
        }
        Assert.That(ReferenceEquals(Hooks.Netplay.ServerTcpListenerFactory, previous), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LoopbackSendsKeepOrderOwnedSliceAndWorldThreadCompletion(bool transferable)
    {
        await using var fixture = new Fixture(new NativeTcpTransportOptions { UseTransferableTcp = transferable, CallbackBudget = TimeSpan.FromSeconds(1) });
        var (peer, connection) = await fixture.ConnectAsync();
        using (peer)
        {
            fixture.Bind(4, connection);
            ISocket native = connection;
            byte[] buffer = [99, 1, 2, 3, 99];
            var callbacks = new List<object?>();
            object first = new(), second = new();
            native.AsyncSend(buffer, 1, 3, state => callbacks.Add(state), first);
            Array.Fill(buffer, (byte)88);
            native.AsyncSend([4, 5], 0, 2, state => callbacks.Add(state), second);
            byte[] received = new byte[5];
            await peer.GetStream().ReadExactlyAsync(received).AsTask().WaitAsync(Timeout);
            await UntilAsync(() => connection.OutboundSnapshot.PendingCompletions == 2);
            Assert.Multiple(() =>
            {
                Assert.That(received, Is.EqualTo(new byte[] { 1, 2, 3, 4, 5 }));
                Assert.That(callbacks, Is.Empty);
                Assert.That(native.GetRemoteAddress().GetIdentifier(), Is.EqualTo("127.0.0.1"));
                Assert.That(fixture.Host.Retained, Is.EqualTo((2, 0L)), "Completion credits remain charged until delivery.");
            });
            Assert.That(fixture.Host.DrainCompletions(), Is.EqualTo(2));
            Assert.That(callbacks, Is.EqualTo(new[] { first, second }));
            Assert.That(fixture.Host.Retained, Is.EqualTo((0, 0L)));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReadUsesExactReceiveWindowAndCloseClaimsPendingCallbackOnce(bool transferable)
    {
        await using var fixture = new Fixture(new NativeTcpTransportOptions { UseTransferableTcp = transferable });
        var (peer, connection) = await fixture.ConnectAsync();
        using (peer)
        {
            ISocket native = connection;
            byte[] destination = [9, 9, 9, 9];
            object state = new();
            var read = new TaskCompletionSource<(object?, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
            native.AsyncReceive(destination, 2, 1, (current, count) => read.TrySetResult((current, count)), state);
            await peer.GetStream().WriteAsync(new byte[] { 42 });
            Assert.That(await read.Task.WaitAsync(Timeout), Is.EqualTo((state, 1)));
            Assert.That(destination, Is.EqualTo(new byte[] { 9, 9, 42, 9 }));

            int closeCallbacks = 0;
            var closed = new TaskCompletionSource<(object?, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
            native.AsyncReceive(destination, 0, 1, (current, count) =>
            {
                Interlocked.Increment(ref closeCallbacks);
                closed.TrySetResult((current, count));
            }, state);
            native.Close();
            native.Close();
            Assert.That(await closed.Task.WaitAsync(Timeout), Is.EqualTo((state, 0)));
            await connection.Completion.WaitAsync(Timeout);
            Assert.Multiple(() =>
            {
                Assert.That(closeCallbacks, Is.EqualTo(1));
                Assert.That(destination, Is.EqualTo(new byte[] { 9, 9, 42, 9 }));
                Assert.That(native.IsConnected(), Is.False);
            });
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReceiveReadinessSignalsPeerFinAfterBufferedBytes(bool transferable)
    {
        await using var fixture = new Fixture(new NativeTcpTransportOptions { UseTransferableTcp = transferable });
        var (peer, connection) = await fixture.ConnectAsync();
        using (peer)
        {
            Assert.That(connection.IsDataAvailable(), Is.False);
            await peer.GetStream().WriteAsync(new byte[] { 42 });
            peer.Client.Shutdown(SocketShutdown.Send);
            await UntilAsync(connection.IsDataAvailable);

            byte[] destination = new byte[1];
            var payload = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.AsyncReceive(destination, 0, 1, (_, count) => payload.TrySetResult(count));
            Assert.That(await payload.Task.WaitAsync(Timeout), Is.EqualTo(1));
            Assert.That(destination[0], Is.EqualTo(42));

            await UntilAsync(connection.IsDataAvailable);
            var eof = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.AsyncReceive(destination, 0, 1, (_, count) => eof.TrySetResult(count));
            Assert.That(await eof.Task.WaitAsync(Timeout), Is.Zero);
            await connection.Completion.WaitAsync(Timeout);
            Assert.That(connection.IsConnected(), Is.False);
        }
    }

    [Test, NonParallelizable]
    public async Task NativeUpdateArmsIdleReceiveWithoutChangingPublicReadinessOrBackpressure()
    {
        await using var fixture = new Fixture();
        var (peer, connection) = await fixture.ConnectAsync();
        using var clientSocket = peer;
        const int slot = 255;
        var buffers = global::Terraria.NetMessage.buffer;
        var previousBuffer = buffers[slot];
        bool disconnect = global::Terraria.Netplay.Disconnect;
        var buffer = new global::Terraria.MessageBuffer { whoAmI = slot };
        var remote = new global::Terraria.RemoteClient
        {
            Id = slot, State = 10, ReadBuffer = new byte[1024]
        };
        remote.Activate(connection);
        try
        {
            buffers[slot] = buffer;
            global::Terraria.Netplay.Disconnect = false;
            remote.Update();
            Assert.That(remote._isReading, Is.False, "Unpatched idle sockets are polled.");
            using (new NativeReceiveReadiness())
            {
                buffer.totalData = buffer.readBuffer.Length;
                remote.Update();
                Assert.That(remote._isReading, Is.False, "Native backpressure must remain authoritative.");
                buffer.totalData = 0;
                remote.Update();
                Assert.That(remote._isReading, Is.True);
                Assert.That(connection.IsDataAvailable(), Is.False, "Public readiness still reports available data.");
                remote.Update(); // the native pending flag prevents a second overlapping receive
                await peer.GetStream().WriteAsync(new byte[] { 42 });
                await UntilAsync(() => !remote._isReading);
                Assert.That(buffer.totalData, Is.EqualTo(1));
                Assert.That(buffer.readBuffer[0], Is.EqualTo(42));
                remote.Update();
                Assert.That(remote._isReading, Is.True);
                await Task.Run(remote.Reset).WaitAsync(Timeout);
                await UntilAsync(() => !remote._isReading);
                await connection.Completion.WaitAsync(Timeout);
                Assert.That(remote.Socket, Is.Null);
            }
        }
        finally
        {
            connection.Close();
            await connection.Completion.WaitAsync(Timeout);
            buffers[slot] = previousBuffer;
            global::Terraria.Netplay.Disconnect = disconnect;
        }
    }

    [Test]
    public async Task ReplacementSocketCannotReceiveAnOldGenerationCompletion()
    {
        await using var fixture = new Fixture();
        var (oldPeer, previous) = await fixture.ConnectAsync();
        var (freshPeer, replacement) = await fixture.ConnectAsync();
        using (oldPeer)
        using (freshPeer)
        {
            fixture.Bind(3, previous);
            int oldCallbacks = 0, freshCallbacks = 0;
            previous.AsyncSend([1], 0, 1, _ => oldCallbacks++);
            await UntilAsync(() => previous.OutboundSnapshot.PendingCompletions == 1);
            // Simulate native slot identity changing before a stale callback is drained.
            fixture.NativeSlots[3] = replacement;
            Assert.That(fixture.Host.DrainCompletions(), Is.EqualTo(1));
            Assert.That(oldCallbacks, Is.Zero);
            fixture.Bind(3, replacement);
            fixture.Host.UnbindClosed(3, previous); // A late closed notification must not detach the replacement.
            replacement.AsyncSend([2], 0, 1, _ => freshCallbacks++);
            await UntilAsync(() => replacement.OutboundSnapshot.PendingCompletions == 1);
            Assert.That(fixture.Host.DrainCompletions(), Is.EqualTo(1));
            Assert.Multiple(() =>
            {
                Assert.That(oldCallbacks, Is.Zero);
                Assert.That(freshCallbacks, Is.EqualTo(1));
                Assert.That(replacement.Generation, Is.GreaterThan(previous.Generation));
            });
        }
    }

    [Test]
    public async Task PerConnectionLimitRetiresOnlyOriginatingSocket()
    {
        await using var fixture = new Fixture(new NativeTcpTransportOptions
        {
            MaxOutstandingPerConnection = 1,
            CallbackBudget = TimeSpan.FromSeconds(1)
        });
        var (firstPeer, first) = await fixture.ConnectAsync();
        var (secondPeer, second) = await fixture.ConnectAsync();
        using (firstPeer)
        using (secondPeer)
        {
            fixture.Bind(1, first);
            fixture.Bind(2, second);
            int firstCallbacks = 0, secondCallbacks = 0;
            first.AsyncSend([1], 0, 1, _ => firstCallbacks++);
            await UntilAsync(() => first.OutboundSnapshot.PendingCompletions == 1);
            first.AsyncSend([2], 0, 1, _ => firstCallbacks++); // Only one unconsumed completion fits.
            second.AsyncSend([3], 0, 1, _ => secondCallbacks++);
            await first.Completion.WaitAsync(Timeout);
            await UntilAsync(() => second.OutboundSnapshot.PendingCompletions == 1);
            Assert.That(fixture.Host.DrainCompletions(), Is.EqualTo(1));
            Assert.Multiple(() =>
            {
                Assert.That(first.IsClosed, Is.True);
                Assert.That(firstCallbacks, Is.Zero);
                Assert.That(second.IsConnected(), Is.True);
                Assert.That(secondCallbacks, Is.EqualTo(1));
                Assert.That(fixture.Host.Retained, Is.EqualTo((0, 0L)));
            });
        }
    }

    [Test]
    public async Task WorldThreadDrainsCompletedSendsDuringBurstBeforeWorldQueueFills()
    {
        await using var fixture = new Fixture(new NativeTcpTransportOptions
        {
            MaxOutstandingPerConnection = 16,
            MaxOutstandingPerWorld = 16,
            MaxCallbacksPerPass = 1,
            CallbackBudget = TimeSpan.FromSeconds(1)
        });
        var (peer, connection) = await fixture.ConnectAsync();
        using (peer)
        {
            fixture.Bind(1, connection);
            int callbacks = 0;
            int worldThread = 0;
            int callbackThread = 0;
            SocketSendCallback callback = _ =>
            {
                callbackThread = Environment.CurrentManagedThreadId;
                callbacks++;
            };
            for (int index = 0; index < 16; index++) connection.AsyncSend([1], 0, 1, callback);
            await UntilAsync(() => connection.OutboundSnapshot.PendingCompletions == 16);

            worldThread = Environment.CurrentManagedThreadId;
            Assert.That(fixture.Host.DrainCompletions(), Is.EqualTo(1));
            for (int index = 0; index < 4; index++) connection.AsyncSend([2], 0, 1, callback);

            Assert.Multiple(() =>
            {
                Assert.That(connection.IsClosed, Is.False);
                Assert.That(callbacks, Is.EqualTo(5));
                Assert.That(callbackThread, Is.EqualTo(worldThread));
            });
        }
    }

    [Test]
    public async Task SharedWorldBudgetCountsCompletedRequestsAcrossConnections()
    {
        await using var fixture = new Fixture(new NativeTcpTransportOptions
        {
            MaxOutstandingPerConnection = 2,
            MaxOutstandingPerWorld = 2,
            CallbackBudget = TimeSpan.FromSeconds(1)
        });
        var (firstPeer, first) = await fixture.ConnectAsync();
        var (secondPeer, second) = await fixture.ConnectAsync();
        using (firstPeer)
        using (secondPeer)
        {
            fixture.Bind(1, first);
            fixture.Bind(2, second);
            int acceptedCallbacks = 0, rejectedCallbacks = 0;
            first.AsyncSend([1], 0, 1, _ => acceptedCallbacks++);
            first.AsyncSend([2], 0, 1, _ => acceptedCallbacks++);
            await UntilAsync(() => first.OutboundSnapshot.PendingCompletions == 2);
            second.AsyncSend([3], 0, 1, _ => rejectedCallbacks++);
            await second.Completion.WaitAsync(Timeout);
            Assert.That(fixture.Host.Retained, Is.EqualTo((2, 0L)));
            Assert.That(fixture.Host.DrainCompletions(), Is.EqualTo(2));
            Assert.Multiple(() =>
            {
                Assert.That(first.IsConnected(), Is.True);
                Assert.That(second.IsClosed, Is.True);
                Assert.That(acceptedCallbacks, Is.EqualTo(2));
                Assert.That(rejectedCallbacks, Is.Zero);
                Assert.That(fixture.Host.Retained, Is.EqualTo((0, 0L)));
            });
        }
    }

    [Test]
    public async Task StoppingListenerDoesNotCloseAcceptedSocketButStoppingHostDoes()
    {
        await using var fixture = new Fixture();
        var (peer, connection) = await fixture.ConnectAsync();
        using (peer)
        {
            fixture.Bind(1, connection);
            fixture.Host.Listener.StopListening();
            fixture.Host.Listener.StopListening();
            await fixture.Host.Listener.Completion.WaitAsync(Timeout);
            Assert.That(connection.IsConnected(), Is.True);
            connection.AsyncSend([9], 0, 1, _ => { });
            byte[] received = new byte[1];
            await peer.GetStream().ReadExactlyAsync(received).AsTask().WaitAsync(Timeout);
            Assert.That(received[0], Is.EqualTo(9));
            using var deadline = new CancellationTokenSource(Timeout);
            await fixture.Host.StopAsync(deadline.Token);
            Assert.That(connection.IsClosed, Is.True);
            Assert.That(fixture.Host.Retained, Is.EqualTo((0, 0L)));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CompletionBudgetMaintainsRoundRobinFairnessAcrossSparseSlots(bool activeSlotSnapshot)
    {
        await using var fixture = new Fixture(new NativeTcpTransportOptions
        {
            MaxCallbacksPerPass = 1,
            CallbackBudget = TimeSpan.FromSeconds(1)
        }, activeSlotSnapshot);
        var (firstPeer, first) = await fixture.ConnectAsync();
        var (secondPeer, second) = await fixture.ConnectAsync();
        using (firstPeer)
        using (secondPeer)
        {
            fixture.Bind(3, first);
            fixture.Bind(219, second);
            var callbacks = new List<int>();
            first.AsyncSend([1], 0, 1, _ => callbacks.Add(1));
            first.AsyncSend([2], 0, 1, _ => callbacks.Add(3));
            second.AsyncSend([4], 0, 1, _ => callbacks.Add(2));
            await UntilAsync(() => first.OutboundSnapshot.PendingCompletions == 2 && second.OutboundSnapshot.PendingCompletions == 1);
            for (int i = 0; i < 3; i++) Assert.That(fixture.Host.DrainCompletions(), Is.EqualTo(1));
            Assert.Multiple(() =>
            {
                Assert.That(callbacks, Is.EqualTo(new[] { 1, 2, 3 }));
                Assert.That(fixture.Host.Retained, Is.EqualTo((0, 0L)));
                Assert.That(fixture.Host.DrainCompletions(), Is.Zero);
            });
        }
    }

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    public async Task CloseReleasesOutstandingSocketWritesWithEitherCancellationMode(bool cancelPendingSocketSend, bool transferable)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = new TcpClient { ReceiveBufferSize = 4096 };
        using var deadline = new CancellationTokenSource(Timeout);
        await peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, deadline.Token);
        using Socket socket = await listener.AcceptSocketAsync(deadline.Token);
        socket.SendBufferSize = 4096;
        using var reactor = transferable ? new TransferableSocketReactor() : null;
        var options = new NativeTcpTransportOptions { CancelPendingSocketSend = cancelPendingSocketSend, UseTransferableTcp = transferable };
        var budget = new NativeOutboundBudget(options.MaxOutstandingPerWorld, options.MaxRetainedBytesPerWorld);
        var connection = new NativeTcpConnection(socket, 1, options, budget, reactor: reactor);
        byte[] payload = new byte[options.MaxSendBytes];
        int callbacks = 0;
        try
        {
            // Ordinary bounded local data with a temporarily paused receiver. The OS may buffer
            // a write completely; in that case its pending callback credit must still be retired.
            for (int i = 0; i < 4; i++)
                connection.AsyncSend(payload, 0, payload.Length, _ => Interlocked.Increment(ref callbacks));
            await UntilAsync(() => connection.OutboundSnapshot is { PendingRequests: < 4, OutstandingRequests: 4 });
        }
        finally { connection.Close(); }
        await connection.Completion.WaitAsync(Timeout);
        Assert.Multiple(() =>
        {
            Assert.That(connection.IsClosed, Is.True);
            Assert.That(connection.OutboundSnapshot.OutstandingRequests, Is.Zero);
            Assert.That(connection.OutboundSnapshot.RetainedBytes, Is.Zero);
            Assert.That(budget.Snapshot, Is.EqualTo((0, 0L)));
            Assert.That(connection.TryReadCompletion(out _), Is.False);
            Assert.That(callbacks, Is.Zero);
        });
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (!condition()) await Task.Delay(1, timeout.Token);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly Channel<NativeTcpConnection> accepted = Channel.CreateUnbounded<NativeTcpConnection>();
        public ConcurrentDictionary<int, ISocket> NativeSlots { get; } = new();
        public NativeTcpTransportHost Host { get; }

        public Fixture(NativeTcpTransportOptions? options = null, bool activeSlotSnapshot = true,
            Action<long, string, Exception>? onFault = null)
        {
            Host = new NativeTcpTransportHost(options ?? new NativeTcpTransportOptions { CallbackBudget = TimeSpan.FromSeconds(1) },
                () => new IPEndPoint(IPAddress.Loopback, 0), slot => NativeSlots.TryGetValue(slot, out ISocket? socket) ? socket : null,
                activeSlotSnapshot, onFault: onFault);
            Assert.That(Host.Listener.StartListening(socket => accepted.Writer.TryWrite((NativeTcpConnection)socket)), Is.True);
        }

        public async Task<(TcpClient, NativeTcpConnection)> ConnectAsync()
        {
            var peer = new TcpClient();
            try
            {
                await peer.ConnectAsync(IPAddress.Loopback, Host.Listener.LocalEndPoint!.Port).WaitAsync(Timeout);
                NativeTcpConnection connection = await accepted.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
                return (peer, connection);
            }
            catch { peer.Dispose(); throw; }
        }

        public void Bind(int slot, NativeTcpConnection connection)
        {
            NativeSlots[slot] = connection;
            Host.BindActivated(slot, connection);
        }

        public async ValueTask DisposeAsync()
        {
            using var timeout = new CancellationTokenSource(Timeout);
            await Host.StopAsync(timeout.Token);
        }
    }
}
