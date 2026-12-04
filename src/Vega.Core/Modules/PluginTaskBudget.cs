namespace Vega.Core.Modules;

/// <summary>One budget for all activations in the server process. The host supplies it to each scope.</summary>
internal sealed class PluginTaskBudget
{
    internal readonly PluginTaskLimit Scoped = new(256);
    internal readonly PluginTaskLimit Io = new(64);
    internal readonly PluginTaskLimit Cpu = new(32);
    internal readonly PluginTaskLimit Timers = new(128);
    internal readonly PluginTaskLimit Posts = new(256);
    internal readonly SemaphoreSlim CpuLanes = new(Math.Clamp(Environment.ProcessorCount - 1, 1, 4));
}

internal sealed class PluginTaskLimit(int capacity)
{
    private int used;

    private bool TryTake()
    {
        if (Interlocked.Increment(ref used) <= capacity) return true;
        Interlocked.Decrement(ref used);
        return false;
    }

    internal bool TryReserve(PluginTaskLimit shared)
    {
        if (!TryTake()) return false;
        if (shared.TryTake()) return true;
        Interlocked.Decrement(ref used);
        return false;
    }

    internal void Release(PluginTaskLimit shared)
    {
        Interlocked.Decrement(ref shared.used);
        Interlocked.Decrement(ref used);
    }
}
