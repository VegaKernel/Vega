using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Terraria;
using Vega.Terraria.Networking;

// Private loopback sockets only. This measures the native receive state machine, not gameplay TPS.
internal static class ReceiveReadinessBenchmark
{
    public static async Task RunAsync(bool armed, bool mixed)
    {
        const int peers = 255, warmup = 300, ticks = 1200;
        global::Terraria.Program.SavePath = Path.GetTempPath();
        global::Terraria.Netplay.Disconnect = false;
        using var readiness = armed ? new NativeReceiveReadiness() : null;
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(peers);
        var options = new NativeTcpTransportOptions();
        var budget = new NativeOutboundBudget(options.MaxOutstandingPerWorld, options.MaxRetainedBytesPerWorld);
        var clients = new Socket[peers];
        var sockets = new NativeTcpConnection[peers];
        var remotes = new RemoteClient[peers];
        try
        {
            for (int i = 0; i < peers; i++)
            {
                clients[i] = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await clients[i].ConnectAsync(listener.LocalEndPoint!);
                sockets[i] = new NativeTcpConnection(await listener.AcceptAsync(), i + 1, options, budget);
                NetMessage.buffer[i] = new MessageBuffer { whoAmI = i };
                remotes[i] = new RemoteClient { Id = i, State = 10, ReadBuffer = new byte[1024] };
                remotes[i].Activate(sockets[i]);
            }
            using var process = Process.GetCurrentProcess();
            var samples = new double[ticks];
            TimeSpan cpu = default;
            for (int tick = 0; tick < warmup + ticks; tick++)
            {
                if (tick == warmup) cpu = process.TotalProcessorTime;
                long start = Stopwatch.GetTimestamp();
                foreach (var remote in remotes) remote.Update();
                if (tick >= warmup) samples[tick - warmup] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            int pending = remotes.Count(remote => remote._isReading);
            if (pending != (armed ? peers : 0)) throw new InvalidOperationException("Unexpected native pending read count.");
            process.Refresh();
            long privateBytes = process.PrivateMemorySize64;
            // All idle connections then receive one ordinary byte via the native callback.
            for (int i = 0; i < peers; i++) await clients[i].SendAsync(new byte[] { (byte)i }, SocketFlags.None);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (Enumerable.Range(0, peers).Any(i => NetMessage.buffer[i].totalData == 0 || remotes[i]._isReading))
            {
                for (int i = 0; i < peers; i++)
                    if (NetMessage.buffer[i].totalData == 0) remotes[i].Update();
                await Task.Delay(1, deadline.Token);
            }
            for (int i = 0; i < peers; i++)
                if (NetMessage.buffer[i].totalData != 1 || NetMessage.buffer[i].readBuffer[0] != (byte)i)
                    throw new InvalidOperationException("Native receive content mismatch.");
            Array.Sort(samples);
            Console.WriteLine(JsonSerializer.Serialize(new { Mode = armed ? "Armed" : "Poll", peers, ticks, cpuMs,
                MeanMs = samples.Average(), P99Ms = samples[(int)Math.Ceiling(ticks * .99) - 1], privateBytes, pending, Verified = peers }));
            if (mixed) await MeasureTrafficAsync(remotes, clients);
        }
        finally
        {
            foreach (var client in clients) client?.Dispose();
            foreach (var socket in sockets) socket?.Close();
            await Task.WhenAll(sockets.Where(socket => socket is not null).Select(socket => socket.Completion)).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task MeasureTrafficAsync(RemoteClient[] remotes, Socket[] clients)
    {
        const int ticks = 300, sendsPerTick = 32;
        int peers = remotes.Length;
        var sent = new int[peers];
        var received = new int[peers];
        var started = new long[peers];
        var index = new int[peers];
        var latency = new double[ticks * sendsPerTick];
        var updateTimes = new double[ticks];
        // Record when the real native callback starts, before the buffer handoff.
        void Observe(RemoteClient remote, HookEvents.Terraria.RemoteClient.ServerReadCallBackEventArgs args)
        {
            if (args.length <= 0 || !ReferenceEquals(remotes[remote.Id], remote)) return;
            latency[index[remote.Id]] = Stopwatch.GetElapsedTime(Volatile.Read(ref started[remote.Id])).TotalMilliseconds;
            Interlocked.Increment(ref received[remote.Id]);
        }

        HookEvents.Terraria.RemoteClient.ServerReadCallBack += Observe;
        try
        {
            using var process = Process.GetCurrentProcess();
            TimeSpan cpu = process.TotalProcessorTime;
            long clock = Stopwatch.GetTimestamp();
            for (int tick = 0; tick < ticks; tick++)
            {
                long pass = Stopwatch.GetTimestamp();
                foreach (var remote in remotes) remote.Update();
                updateTimes[tick] = Stopwatch.GetElapsedTime(pass).TotalMilliseconds;
                // Traffic arrives between native passes; each peer gets one byte every eight passes.
                for (int i = 0; i < sendsPerTick; i++)
                {
                    int sequence = tick * sendsPerTick + i;
                    int slot = sequence % peers;
                    if (Volatile.Read(ref received[slot]) != sent[slot]) throw new InvalidOperationException("Read lag exceeded the fixture interval.");
                    index[slot] = sequence;
                    byte data = (byte)++sent[slot];
                    Volatile.Write(ref started[slot], Stopwatch.GetTimestamp());
                    await clients[slot].SendAsync(new byte[] { data }, SocketFlags.None);
                }
                double remaining = (tick + 1) * (1000d / 60) - Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
                if (remaining > 0) await Task.Delay(TimeSpan.FromMilliseconds(remaining));
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (received.Sum() < latency.Length)
            {
                foreach (var remote in remotes) if (received[remote.Id] < sent[remote.Id]) remote.Update();
                await Task.Delay(1, timeout.Token);
            }
            for (int i = 0; i < peers; i++)
            {
                var buffer = NetMessage.buffer[i];
                while (buffer.totalData != sent[i] + 1) await Task.Delay(1, timeout.Token);
                lock (buffer)
                    for (int n = 1; n <= sent[i]; n++)
                        if (buffer.readBuffer[n] != (byte)n) throw new InvalidOperationException("Native stream order mismatch.");
            }
            Array.Sort(latency);
            Array.Sort(updateTimes);
            Console.WriteLine(JsonSerializer.Serialize(new { Mixed = true, ticks, Verified = latency.Length,
                CpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds,
                NativeReceivePassMeanMs = updateTimes.Average(), NativeReceivePassP99Ms = updateTimes[(int)Math.Ceiling(ticks * .99) - 1],
                CallbackP50Ms = latency[latency.Length / 2], CallbackP99Ms = latency[(int)Math.Ceiling(latency.Length * .99) - 1],
                CallbackMaxMs = latency[^1] }));
        }
        finally { HookEvents.Terraria.RemoteClient.ServerReadCallBack -= Observe; }
    }
}
