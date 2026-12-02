using Terraria.Net.Sockets;

namespace Vega.Terraria.Networking;

/// <summary>Let the native read state machine arm an asynchronous receive without a redundant readiness poll.</summary>
internal sealed class NativeReceiveReadiness : IDisposable
{
    private readonly Func<ISocket, bool>? previous;
    private readonly Func<ISocket, bool> installed = CanStartRead;

    public NativeReceiveReadiness()
    {
        previous = global::TerrariaRuntime.Hooks.Netplay.ServerCanStartReceive;
        global::TerrariaRuntime.Hooks.Netplay.ServerCanStartReceive = installed;
    }

    public void Dispose()
    {
        if (ReferenceEquals(global::TerrariaRuntime.Hooks.Netplay.ServerCanStartReceive, installed))
            global::TerrariaRuntime.Hooks.Netplay.ServerCanStartReceive = previous;
    }

    private static bool CanStartRead(ISocket socket) =>
        socket is NativeTcpConnection connection ? connection.CanStartReceive : socket.IsDataAvailable();
}
