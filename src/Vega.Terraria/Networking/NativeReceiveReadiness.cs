using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria.Net.Sockets;

namespace Vega.Terraria.Networking;

/// <summary>Let the native read state machine arm an asynchronous receive without a redundant readiness poll.</summary>
internal sealed class NativeReceiveReadiness : IDisposable
{
    public NativeReceiveReadiness() => global::IL.Terraria.RemoteClient.terraria_runtime_hook_Update += Rewrite;

    public void Dispose() => global::IL.Terraria.RemoteClient.terraria_runtime_hook_Update -= Rewrite;

    private static void Rewrite(ILContext il)
    {
        var calls = il.Body.Instructions.Where(i => i.OpCode == OpCodes.Callvirt &&
            i.Operand is MethodReference m && m.DeclaringType.FullName == typeof(ISocket).FullName &&
            m.Name == nameof(ISocket.IsDataAvailable) && !m.HasParameters).ToArray();
        // Keep the native pending-read and receive-buffer guards. Unknown native
        // control flow retains the ordinary socket readiness check.
        if (calls.Length != 1 || calls[0].Previous?.Operand is not MethodReference { Name: "get_Socket" } ||
            calls[0].Next?.OpCode.Code is not (Code.Brfalse or Code.Brfalse_S) ||
            calls[0].Next.Next?.OpCode.Code != Code.Ldarg_0 ||
            calls[0].Next.Next.Next?.Operand is not MethodReference { Name: "get_ReadBufferFull" } ||
            !il.Body.Instructions.TakeWhile(i => i != calls[0]).Any(i =>
                i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference { Name: "_isReading" })) return;
        calls[0].OpCode = OpCodes.Call;
        calls[0].Operand = il.Import(typeof(NativeReceiveReadiness).GetMethod(nameof(CanStartRead),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!);
    }

    private static bool CanStartRead(ISocket socket) =>
        socket is NativeTcpConnection connection ? connection.IsConnected() : socket.IsDataAvailable();
}
