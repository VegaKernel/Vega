using Vega.Contracts.Operations;
using Vega.Contracts.Players;

namespace Vega.Runtime;

/// <summary>Updates the host console independently of dashboard visibility and the game thread.</summary>
internal sealed class ServerConsoleTitle : IDisposable
{
    private readonly Lock gate = new();
    private readonly Timer timer;
    private string? original;
    private bool stopped;

    internal ServerConsoleTitle(IServerRuntimeStateReader state, IPlayerDirectory players)
    {
        (int Online, int Limit, int Port) last = default;
        timer = new Timer(Refresh, null, 500, 500);

        void Refresh(object? _)
        {
            // Skip overlapping callbacks if Windows is busy updating the console.
            if (!gate.TryEnter()) return;
            try
            {
                if (stopped) return;
                var title = NextTitle(state.Read(), players.SnapshotOnlinePlayers().Count, ref last);
                if (title is null) return;
                if (OperatingSystem.IsWindows()) original ??= Console.Title;
                Console.Title = title;
            }
            catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
            {
                // A detached console must not stop the server.
                stopped = true;
            }
            finally { gate.Exit(); }
        }
    }

    internal static string? NextTitle(ServerRuntimeStateSnapshot state, int online, ref (int Online, int Limit, int Port) last)
    {
        if (!state.IsWorldReady || state.ListenerPort <= 0 || state.MaximumPlayers <= 0) return null;
        var current = (online, state.MaximumPlayers, state.ListenerPort);
        if (current == last) return null;
        last = current;
        return $"Vega | {online}/{state.MaximumPlayers} | Port {state.ListenerPort}";
    }

    public void Dispose()
    {
        lock (gate)
        {
            timer.Dispose();
            if (stopped) return;
            stopped = true;
            if (original is null) return;
            try { Console.Title = original; }
            catch (IOException) { }
        }
    }
}
