using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Vega.Sandboxes.Transport;

/// <summary>Prepares a duplicate without relinquishing the quiescent original socket.
/// Only the authenticated destination process may import it. Neither side may
/// perform I/O until transport ownership has been resolved.</summary>
[SupportedOSPlatform("windows")]
public static class WindowsSocketHandoff
{
    private const int ProtocolInfoSize = 628; // WSAPROTOCOL_INFOW

    public static SocketInformation Prepare(Socket source, int destinationProcessId)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(destinationProcessId);
        if (!source.Connected || source.SocketType != SocketType.Stream || source.Blocking ||
            source.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new ArgumentException("Expected a connected, nonblocking TCP socket.", nameof(source));

        byte[] protocol = new byte[ProtocolInfoSize];
        if (WSADuplicateSocketW(source.SafeHandle, (uint)destinationProcessId, protocol) != 0)
            throw new SocketException(WSAGetLastError());

        return new SocketInformation
        {
            ProtocolInformation = protocol,
            Options = SocketInformationOptions.Connected | SocketInformationOptions.NonBlocking
        };
    }

    public static Socket Import(SocketInformation information)
    {
        if (information.ProtocolInformation?.Length != ProtocolInfoSize ||
            information.Options != (SocketInformationOptions.Connected | SocketInformationOptions.NonBlocking))
            throw new InvalidDataException("Invalid socket descriptor.");
        return new Socket(information);
    }

    [DllImport("ws2_32.dll", ExactSpelling = true)]
    private static extern int WSADuplicateSocketW(SafeSocketHandle socket, uint processId, [Out] byte[] protocolInfo);

    [DllImport("ws2_32.dll", ExactSpelling = true)]
    private static extern int WSAGetLastError();
}
