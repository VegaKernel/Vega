using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Vega.Sandboxes.Transport;

/// <summary>Tests the actual platform implementation across two processes,
/// including abort before commit and subsequent bidirectional commits.</summary>
internal static class OwnershipProbe
{
    private const int Cycles = 8;

    public static async Task<int> RunAsync()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        string pipeName = "vega-handoff-" + Guid.NewGuid().ToString("N");
        string? directory = OperatingSystem.IsLinux() ? Directory.CreateTempSubdirectory("vega-fd-").FullName : null;
        string unixPath = directory is null ? "-" : Path.Combine(directory, "fd.sock");
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(listener.LocalEndPoint!, token);
        Socket current = await listener.AcceptAsync(token);
        current.Blocking = false;
        current.NoDelay = client.NoDelay = true;
        Socket? unixListener = null;
        Socket? channel = null;
        Process? child = null;
        try
        {
            if (directory is not null)
            {
                unixListener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                unixListener.Bind(new UnixDomainSocketEndPoint(unixPath));
                unixListener.Listen(1);
            }
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true
            };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            foreach (string arg in new[] { "--ownership-worker", pipeName, unixPath, Environment.ProcessId.ToString() })
                start.ArgumentList.Add(arg);
            child = Process.Start(start) ?? throw new InvalidOperationException("Worker launch failed.");
            await pipe.WaitForConnectionAsync(token);
            if (unixListener is not null) channel = await unixListener.AcceptAsync(token);
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, leaveOpen: true);
            string endpoint = current.RemoteEndPoint!.ToString()!;

            // Reject the first imported descriptor; the original must remain live.
            await SendDescriptorAsync(current, channel, child.Id, writer, token);
            await ExpectAsync(reader, "aborted", token);
            await EchoAsync(current, client, 1, token);

            var watch = Stopwatch.StartNew();
            for (int cycle = 0; cycle < Cycles; cycle++)
            {
                await SendDescriptorAsync(current, channel, child.Id, writer, token);
                await ExpectAsync(reader, "prepared", token);
                current.Dispose();
                await writer.WriteLineAsync("commit".AsMemory(), token);
                byte value = (byte)(2 * cycle + 2);
                await client.SendAsync(new byte[] { value }, SocketFlags.None, token);
                if (await ReadClientAsync(client, token) != value) throw new InvalidDataException("Worker echo failed.");

                current = await ReceiveDescriptorAsync(channel, reader, token);
                if (current.RemoteEndPoint?.ToString() != endpoint) throw new InvalidDataException("Remote endpoint changed.");
                await writer.WriteLineAsync("prepared".AsMemory(), token);
                await ExpectAsync(reader, "commit", token);
                if (cycle == Cycles - 1) await child.WaitForExitAsync(token);
                await EchoAsync(current, client, (byte)(value + 1), token);
            }
            if (child.ExitCode != 0) throw new InvalidOperationException("Worker failed.");
            Console.WriteLine($"PASS {Environment.OSVersion}: rollback and {Cycles} committed round trips; peer exit; unchanged TCP endpoint; {watch.Elapsed.TotalMilliseconds:F2} ms");
            return 0;
        }
        finally
        {
            current.Dispose();
            channel?.Dispose();
            unixListener?.Dispose();
            if (child is not null)
            {
                if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
                child.Dispose();
            }
            if (directory is not null) Directory.Delete(directory, recursive: true);
        }
    }

    public static async Task<int> WorkerAsync(string pipeName, string unixPath, int parent)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(token);
        using var channel = unixPath == "-" ? null : new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        if (channel is not null) await channel.ConnectAsync(new UnixDomainSocketEndPoint(unixPath), token);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, leaveOpen: true);

        using (var rejected = await ReceiveDescriptorAsync(channel, reader, token)) { }
        await writer.WriteLineAsync("aborted".AsMemory(), token);
        for (int cycle = 0; cycle < Cycles; cycle++)
        {
            using var socket = await ReceiveDescriptorAsync(channel, reader, token);
            await writer.WriteLineAsync("prepared".AsMemory(), token);
            await ExpectAsync(reader, "commit", token);
            byte value = ReadOwner(socket, token);
            if (value != 2 * cycle + 2) throw new InvalidDataException("Unexpected client byte.");
            WriteOwner(socket, value, token);
            await SendDescriptorAsync(socket, channel, parent, writer, token);
            await ExpectAsync(reader, "prepared", token);
            socket.Dispose();
            await writer.WriteLineAsync("commit".AsMemory(), token);
        }
        return 0;
    }

    private static async Task SendDescriptorAsync(Socket source, Socket? channel, int destination, StreamWriter writer, CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = WindowsSocketHandoff.Prepare(source, destination);
            await writer.WriteLineAsync(Convert.ToBase64String(info.ProtocolInformation!).AsMemory(), token);
        }
        else if (OperatingSystem.IsLinux())
        {
            while (!LinuxSocketHandoff.TrySend(channel!, source)) WaitReady(channel!, SelectMode.SelectWrite, token);
        }
        else throw new PlatformNotSupportedException();
    }

    private static async Task<Socket> ReceiveDescriptorAsync(Socket? channel, StreamReader reader, CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            string line = await reader.ReadLineAsync(token) ?? throw new EndOfStreamException();
            return WindowsSocketHandoff.Import(new SocketInformation
            {
                ProtocolInformation = Convert.FromBase64String(line),
                Options = SocketInformationOptions.Connected | SocketInformationOptions.NonBlocking
            });
        }
        if (OperatingSystem.IsLinux())
        {
            while (!token.IsCancellationRequested)
            {
                if (LinuxSocketHandoff.TryReceive(channel!, out var socket)) return socket!;
                WaitReady(channel!, SelectMode.SelectRead, token);
            }
            token.ThrowIfCancellationRequested();
        }
        throw new PlatformNotSupportedException();
    }

    private static async Task ExpectAsync(StreamReader reader, string expected, CancellationToken token)
    {
        if (await reader.ReadLineAsync(token) != expected) throw new InvalidDataException($"Expected {expected}.");
    }

    private static async Task EchoAsync(Socket owner, Socket client, byte value, CancellationToken token)
    {
        if (await client.SendAsync(new byte[] { value }, SocketFlags.None, token) != 1 ||
            ReadOwner(owner, token) != value) throw new InvalidDataException("Owner receive failed.");
        WriteOwner(owner, value, token);
        if (await ReadClientAsync(client, token) != value) throw new InvalidDataException("Owner echo failed.");
    }

    private static async Task<byte> ReadClientAsync(Socket socket, CancellationToken token)
    {
        byte[] data = new byte[1];
        if (await socket.ReceiveAsync(data, SocketFlags.None, token) != 1) throw new EndOfStreamException();
        return data[0];
    }

    private static byte ReadOwner(Socket socket, CancellationToken token)
    {
        WaitReady(socket, SelectMode.SelectRead, token);
        Span<byte> data = stackalloc byte[1];
        if (socket.Receive(data, SocketFlags.None) != 1) throw new EndOfStreamException();
        return data[0];
    }

    private static void WriteOwner(Socket socket, byte value, CancellationToken token)
    {
        WaitReady(socket, SelectMode.SelectWrite, token);
        if (socket.Send(new byte[] { value }, SocketFlags.None) != 1) throw new EndOfStreamException();
    }

    private static void WaitReady(Socket socket, SelectMode direction, CancellationToken token)
    {
        do { token.ThrowIfCancellationRequested(); } while (!socket.Poll(100_000, direction));
    }
}
