using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Vega.Sandboxes.Transport;

/// <summary>Transfers a TCP descriptor over an authenticated, dedicated Unix domain
/// socket. The source retains ownership until the receiver acknowledges import.
/// A successful transfer does not authorize simultaneous reads or writes.</summary>
[SupportedOSPlatform("linux")]
public static unsafe class LinuxSocketHandoff
{
    private const int SolSocket = 1, ScmRights = 1;
    private const int DontWait = 0x40, NoSignal = 0x4000, CmsgCloexec = 0x40000000;
    private const int Truncated = 0x20 | 0x8;
    private const int Interrupted = 4, Again = 11;
    private const byte Marker = 0x56;
    private const int ReceiveControlSize = 1024;

    public static bool TrySend(Socket channel, Socket source)
    {
        ValidateChannel(channel);
        ValidateTcp(source);
        int headerSize = Align(sizeof(ControlHeader));
        int controlSize = headerSize + Align(sizeof(int));
        byte* control = stackalloc byte[controlSize];
        new Span<byte>(control, controlSize).Clear();
        var header = (ControlHeader*)control;
        header->Length = (nuint)(headerSize + sizeof(int));
        header->Level = SolSocket;
        header->Type = ScmRights;

        byte marker = Marker;
        var vector = new IoVector { Base = &marker, Length = 1 };
        var message = new Message { Iov = &vector, IovLength = 1, Control = control, ControlLength = (nuint)controlSize };

        var handle = source.SafeHandle;
        bool retained = false;
        try
        {
            handle.DangerousAddRef(ref retained);
            *(int*)(control + headerSize) = checked((int)handle.DangerousGetHandle());
            nint result = sendmsg(channel.SafeHandle, &message, DontWait | NoSignal);
            if (result == 1) return true;
            if (result == -1) return RetryOrThrow("sendmsg");
            throw new IOException("Incomplete socket descriptor message.");
        }
        finally { if (retained) handle.DangerousRelease(); }
    }

    public static bool TryReceive(Socket channel, out Socket? socket)
    {
        ValidateChannel(channel);
        socket = null;
        byte marker = 0;
        byte* control = stackalloc byte[ReceiveControlSize];
        new Span<byte>(control, ReceiveControlSize).Clear();
        var vector = new IoVector { Base = &marker, Length = 1 };
        var message = new Message { Iov = &vector, IovLength = 1, Control = control, ControlLength = ReceiveControlSize };

        nint result = recvmsg(channel.SafeHandle, &message, DontWait | CmsgCloexec);
        if (result == -1) return RetryOrThrow("recvmsg");
        if (result == 0) throw new EndOfStreamException();

        int descriptor = -1;
        bool valid = result == 1 && marker == Marker && (message.Flags & Truncated) == 0;
        int headerSize = Align(sizeof(ControlHeader));
        int length = checked((int)message.ControlLength);
        try
        {
            for (int offset = 0; offset + headerSize <= length;)
            {
                var header = (ControlHeader*)(control + offset);
                if (header->Length < (nuint)headerSize || header->Length > (nuint)(length - offset))
                {
                    valid = false;
                    break;
                }
                int bytes = (int)header->Length - headerSize;
                if (header->Level == SolSocket && header->Type == ScmRights)
                {
                    if (bytes != sizeof(int)) valid = false;
                    for (int index = 0; index + sizeof(int) <= bytes; index += sizeof(int))
                    {
                        int received = *(int*)(control + offset + headerSize + index);
                        if (descriptor < 0) descriptor = received;
                        else { close(received); valid = false; }
                    }
                }
                else valid = false;
                offset += Align((int)header->Length);
            }

            if (!valid || descriptor < 0) throw new InvalidDataException("Expected exactly one TCP descriptor.");
            var handle = new SafeSocketHandle((nint)descriptor, ownsHandle: true);
            descriptor = -1;
            Socket? imported = null;
            try
            {
                imported = new Socket(handle);
                imported.Blocking = false;
                ValidateTcp(imported);
                socket = imported;
                return true;
            }
            catch
            {
                if (imported is not null) imported.Dispose();
                else handle.Dispose();
                throw;
            }
        }
        finally { if (descriptor >= 0) close(descriptor); }
    }

    private static void ValidateChannel(Socket channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (channel.AddressFamily != AddressFamily.Unix || channel.SocketType != SocketType.Stream || !channel.Connected)
            throw new ArgumentException("Expected a connected Unix domain stream socket.", nameof(channel));
    }

    private static void ValidateTcp(Socket source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.Connected || source.SocketType != SocketType.Stream || source.Blocking ||
            source.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new ArgumentException("Expected a connected, nonblocking TCP socket.", nameof(source));
    }

    private static int Align(int length) => (length + sizeof(nuint) - 1) & ~(sizeof(nuint) - 1);

    private static bool RetryOrThrow(string operation)
    {
        int error = Marshal.GetLastPInvokeError();
        if (error is Interrupted or Again) return false;
        throw new IOException($"{operation} failed (errno {error}).");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoVector { public void* Base; public nuint Length; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public void* Name;
        public uint NameLength;
        public IoVector* Iov;
        public nuint IovLength;
        public void* Control;
        public nuint ControlLength;
        public int Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ControlHeader { public nuint Length; public int Level; public int Type; }

    [DllImport("libc", SetLastError = true)]
    private static extern nint sendmsg(SafeSocketHandle socket, Message* message, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern nint recvmsg(SafeSocketHandle socket, Message* message, int flags);

    [DllImport("libc")]
    private static extern int close(int descriptor);
}
