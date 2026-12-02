using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;

// An isolated Windows loopback-only qualification of socket ownership. No Terraria
// protocol, game state, production listeners, or externally reachable addresses.
if (args is ["--ownership-worker", string pipe, string unixPath, string owner])
    return await OwnershipProbe.WorkerAsync(pipe, unixPath, int.Parse(owner));
if (args is ["--ownership"]) return await OwnershipProbe.RunAsync();
if (!OperatingSystem.IsWindows())
{
    Console.WriteLine("This probe qualifies Windows Socket.DuplicateAndClose only.");
    return 0;
}
if (args is ["--worker", string name, string parent, string mode, string cycles])
    return await Probe.WorkerAsync(name, int.Parse(parent), mode, int.Parse(cycles));
if (args is ["--readiness"]) return await ReadinessProbe.RunAsync();
return await Probe.RunAsync();

[SupportedOSPlatform("windows")]
internal static class Probe
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    internal static async Task<int> RunAsync()
    {
        bool supportedPathPassed = true;
        foreach (var (source, worker, back) in new[]
        {
            ("fresh", "async", "async"),
            ("poll", "poll", "poll"),
            ("poll", "async", "poll"),
            ("async", "poll", "poll"),
            ("async", "async", "async")
        })
        {
            int repetitions = source == "poll" && worker == "poll" ? 3 : 1;
            int cycles = repetitions > 1 ? 8 : 1;
            for (int i = 0; i < repetitions; i++)
            {
                var watch = Stopwatch.StartNew();
                string result = await RoundTripAsync(source, worker, back, cycles);
                Console.WriteLine($"{source,-5} -> {worker,-5} -> {back,-5}: {result} (process lifetime {watch.Elapsed.TotalMilliseconds:F1} ms)");
                if (source == "poll" && worker == "poll" && !result.StartsWith("PASS", StringComparison.Ordinal))
                    supportedPathPassed = false;
            }
        }
        return supportedPathPassed ? 0 : 1;
    }

    private static async Task<string> RoundTripAsync(string sourceMode, string workerMode, string returnMode, int cycles)
    {
        string pipeName = "vega-handoff-probe-" + Guid.NewGuid().ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(listener.LocalEndPoint!, deadline.Token);
        client.NoDelay = true;
        using Socket source = await listener.AcceptAsync(deadline.Token);
        source.NoDelay = true;
        Socket current = source;
        var endpoint = source.RemoteEndPoint!.ToString();
        string stage = "source exchange";
        Process? child = null;
        try
        {
            if (sourceMode != "fresh")
                await EchoLocalAsync(source, client, sourceMode, 1, deadline.Token);

            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            foreach (string arg in new[] { "--worker", pipeName, Environment.ProcessId.ToString(), workerMode, cycles.ToString() })
                start.ArgumentList.Add(arg);
            child = Process.Start(start) ?? throw new InvalidOperationException("Worker launch failed.");
            var output = child.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = child.StandardError.ReadToEndAsync(deadline.Token);
            await pipe.WaitForConnectionAsync(deadline.Token);
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, leaveOpen: true);

            var timings = new double[cycles];
            for (int cycle = 0; cycle < cycles; cycle++)
            {
                byte value = (byte)(2 + 2 * cycle);
                stage = "source duplication";
                long transferStarted = Stopwatch.GetTimestamp();
                var info = current.DuplicateAndClose(child.Id);
                await WriteAsync(writer, new Transfer(info.ProtocolInformation!, (int)info.Options, endpoint, null), deadline.Token);
                stage = "worker exchange";
                await WriteExactAsync(client, new byte[] { value }, "async", deadline.Token);
                var reply = await ReadAsync(reader, deadline.Token);
                if (reply.Error is not null) return $"FAIL at {stage}: {reply.Error}";
                if (await ReadByteAsync(client, "async", deadline.Token) != value) return "FAIL: incorrect worker echo";
                timings[cycle] = Stopwatch.GetElapsedTime(transferStarted).TotalMilliseconds;
                // The final returning descriptor must remain usable after its previous owner exits.
                if (cycle == cycles - 1) await child.WaitForExitAsync(deadline.Token);
                stage = "return exchange";
                current = new Socket(new SocketInformation { ProtocolInformation = reply.Protocol!, Options = (SocketInformationOptions)reply.Options });
                if (current.RemoteEndPoint?.ToString() != endpoint) return "FAIL: endpoint changed";
                await EchoLocalAsync(current, client, returnMode, (byte)(value + 1), deadline.Token);
            }
            _ = await output;
            _ = await error;
            string warm = timings.Length > 1 ? $"; warm mean {timings.Skip(1).Average():F2} ms" : "";
            return child.ExitCode == 0 ? $"PASS ({cycles} round trips on same TCP connection; first {timings[0]:F2} ms{warm})" : "FAIL: worker exit";
        }
        catch (Exception ex) { return $"FAIL at {stage}: {ex.GetType().Name}"; }
        finally
        {
            current.Dispose();
            if (child is not null)
            {
                try { await child.WaitForExitAsync().WaitAsync(Deadline); }
                catch (TimeoutException) { child.Kill(); await child.WaitForExitAsync(); }
                child.Dispose();
            }
        }
    }

    internal static async Task<int> WorkerAsync(string pipeName, int parent, string mode, int cycles)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(deadline.Token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        try
        {
            for (int cycle = 0; cycle < cycles; cycle++)
            {
                var transfer = await ReadAsync(reader, deadline.Token);
                using var socket = new Socket(new SocketInformation
                {
                    ProtocolInformation = transfer.Protocol!,
                    Options = (SocketInformationOptions)transfer.Options
                });
                if (socket.RemoteEndPoint?.ToString() != transfer.Endpoint) throw new InvalidDataException("Endpoint changed.");
                byte value = await ReadByteAsync(socket, mode, deadline.Token);
                if (value != 2 + 2 * cycle) throw new InvalidDataException("Unexpected fixture byte.");
                await WriteExactAsync(socket, new byte[] { value }, mode, deadline.Token);
                var info = socket.DuplicateAndClose(parent);
                await WriteAsync(writer, new Transfer(info.ProtocolInformation!, (int)info.Options, transfer.Endpoint, null), deadline.Token);
            }
            return 0;
        }
        catch (Exception ex)
        {
            await WriteAsync(writer, new Transfer(null, 0, null, ex.GetType().Name), deadline.Token);
            return 1;
        }
    }

    private static async Task EchoLocalAsync(Socket owner, Socket client, string mode, byte value, CancellationToken token)
    {
        // Make the asynchronous origin genuinely issue a pending receive before data arrives.
        Task<byte>? pending = mode == "async" ? ReadByteAsync(owner, mode, token).AsTask() : null;
        if (pending is not null) await Task.Delay(10, token);
        await WriteExactAsync(client, new byte[] { value }, "async", token);
        byte received = pending is null ? await ReadByteAsync(owner, mode, token) : await pending;
        if (received != value) throw new InvalidDataException("Unexpected fixture byte.");
        await WriteExactAsync(owner, new byte[] { value }, mode, token);
        if (await ReadByteAsync(client, "async", token) != value) throw new InvalidDataException("Incorrect echo.");
    }

    private static async ValueTask<byte> ReadByteAsync(Socket socket, string mode, CancellationToken token)
    {
        byte[] buffer = new byte[1];
        int count;
        if (mode == "async")
            count = await socket.ReceiveAsync(buffer, SocketFlags.None, token);
        else
        {
            socket.Blocking = false;
            WaitReady(socket, SelectMode.SelectRead, token);
            count = socket.Receive(buffer, SocketFlags.None);
        }
        if (count != 1) throw new EndOfStreamException();
        return buffer[0];
    }

    private static async ValueTask WriteExactAsync(Socket socket, byte[] bytes, string mode, CancellationToken token)
    {
        int offset = 0;
        while (offset != bytes.Length)
        {
            int sent;
            if (mode == "async") sent = await socket.SendAsync(bytes.AsMemory(offset), SocketFlags.None, token);
            else
            {
                socket.Blocking = false;
                WaitReady(socket, SelectMode.SelectWrite, token);
                sent = socket.Send(bytes.AsSpan(offset), SocketFlags.None);
            }
            if (sent <= 0) throw new EndOfStreamException();
            offset += sent;
        }
    }

    private static void WaitReady(Socket socket, SelectMode mode, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        while (!socket.Poll(100_000, mode))
        {
            token.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(started) > Deadline) throw new TimeoutException();
        }
    }

    private static async Task<Transfer> ReadAsync(StreamReader reader, CancellationToken token) =>
        JsonSerializer.Deserialize<Transfer>(await reader.ReadLineAsync(token) ?? throw new EndOfStreamException())
        ?? throw new InvalidDataException();
    private static Task WriteAsync(StreamWriter writer, Transfer transfer, CancellationToken token) =>
        writer.WriteLineAsync(JsonSerializer.Serialize(transfer).AsMemory(), token);
    private sealed record Transfer(byte[]? Protocol, int Options, string? Endpoint, string? Error);
}
