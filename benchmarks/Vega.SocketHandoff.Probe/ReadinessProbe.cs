using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

// A bounded readiness microbenchmark, not a comparison of real server TPS.
internal static class ReadinessProbe
{
    private const int Peers = 255;
    private const int Warmup = 300;
    private const int Samples = 1200;
    private const int Burst = 16;

    internal static async Task<int> RunAsync()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(Peers);
        Socket[] clients = new Socket[Peers], servers = new Socket[Peers];
        try
        {
            for (int i = 0; i < Peers; i++)
            {
                clients[i] = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await clients[i].ConnectAsync(listener.LocalEndPoint!);
                servers[i] = await listener.AcceptAsync();
                clients[i].NoDelay = true;
                servers[i].Blocking = false;
            }
            foreach (bool mixed in new[] { false, true })
            foreach (bool batch in new[] { false, true, true, false })
                Measure(clients, servers, batch, mixed);
            return 0;
        }
        finally
        {
            foreach (Socket? socket in clients) socket?.Dispose();
            foreach (Socket? socket in servers) socket?.Dispose();
        }
    }

    private static void Measure(Socket[] clients, Socket[] servers, bool batch, bool mixed)
    {
        using var process = Process.GetCurrentProcess();
        var ready = new List<Socket>(Peers);
        var samples = new double[Samples];
        byte[] payload = [42], receive = new byte[1];
        TimeSpan cpu = default;
        long allocated = 0;
        for (int sample = 0; sample < Warmup + Samples; sample++)
        {
            if (sample == Warmup)
            {
                cpu = process.TotalProcessorTime;
                allocated = GC.GetAllocatedBytesForCurrentThread();
            }
            int first = sample % Peers;
            if (mixed)
            {
                for (int n = 0; n < Burst; n++)
                    if (clients[(first + n) % Peers].Send(payload) != 1) throw new InvalidDataException();
                // Both modes observe the same complete ready set; network propagation
                // is excluded from the readiness measurements.
                for (int n = 0; n < Burst; n++)
                    if (!servers[(first + n) % Peers].Poll(1_000_000, SelectMode.SelectRead)) throw new TimeoutException();
            }
            long start = Stopwatch.GetTimestamp();
            ready.Clear();
            if (batch)
            {
                ready.AddRange(servers);
                Socket.Select(ready, null, null, 0);
            }
            else
                foreach (Socket server in servers)
                    if (server.Poll(0, SelectMode.SelectRead)) ready.Add(server);
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            if (sample >= Warmup) samples[sample - Warmup] = elapsed;
            if (ready.Count != (mixed ? Burst : 0)) throw new InvalidDataException("Unexpected readiness count.");
            foreach (Socket server in ready)
                if (server.Receive(receive) != 1 || receive[0] != payload[0]) throw new InvalidDataException("Incorrect payload.");
        }
        double cpuMilliseconds = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Array.Sort(samples);
        Console.WriteLine($"{(mixed ? "16-ready" : "idle"),-8} {(batch ? "Select" : "Poll"),-6}: p50={Percentile(.50):F2} us, p99={Percentile(.99):F2} us, CPU={cpuMilliseconds:F1} ms, allocations={bytes / Samples} B/sample");
        double Percentile(double percentile) => samples[(int)Math.Ceiling(Samples * percentile) - 1];
    }
}
