using System.Runtime.CompilerServices;

namespace Vega.PluginSdk;

// Check at registration/admission, not inside the game tick callback.
internal static class SynchronousCallback
{
    internal static void Validate(Delegate callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        foreach (var method in Delegate.EnumerateInvocationList(callback))
            if (method.Method.IsDefined(typeof(AsyncStateMachineAttribute), inherit: false) &&
                method.Method.ReturnType == typeof(void))
                throw new ArgumentException("Async void callbacks are not supported. Use an asynchronous SDK registration or bounded background work.", nameof(callback));
    }
}
