using System.Diagnostics;
using Terraria.ID;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;

namespace Vega.Terraria.Players;

/// <summary>Schedules the repeated /annoy sound on the native thread for one live player session.</summary>
internal sealed class TerrariaPlayerSoundEffects(IGameThreadDispatcher dispatcher, TerrariaPlayerDirectory directory)
{
    // Only game-thread callbacks mutate a dictionary. Disposal may replace it off-thread.
    private Dictionary<PlayerSessionId, long> active = new();
    private long nextEffect;

    internal void Stop(PlayerSessionId session) => Volatile.Read(ref active).Remove(session);
    internal void StopAll() => Interlocked.Exchange(ref active, new());

    internal PlayerOperationResult Start(PlayerSnapshot player, int seconds)
    {
        if (seconds is < 1 or > 30) return PlayerOperationResult.Failed("annoy.duration");
        if (!directory.TryGetSessionPlayer(player, out _) || player.SessionId is not { } session) return PlayerOperationResult.NotFound();
        var sessions = Volatile.Read(ref active);
        long effect = ++nextEffect;
        if (!sessions.TryAdd(session, effect)) return PlayerOperationResult.Failed("annoy.already_active");

        long started = Stopwatch.GetTimestamp(), nextSound = started;
        bool Step()
        {
            var currentSessions = Volatile.Read(ref active);
            if (!currentSessions.TryGetValue(session, out var current) || current != effect) return true;
            long now = Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(started, now).TotalSeconds >= seconds || !directory.TryGetSessionPlayer(player, out var live))
            {
                currentSessions.Remove(session);
                return true;
            }
            if (now < nextSound) return false;
            try
            {
                // Vanilla MiscDataSync 2 plays Item1 for the addressed client.
                global::Terraria.NetMessage.SendData(MessageID.MiscDataSync, live.whoAmI, -1, null, live.whoAmI, 2f);
                nextSound = now + Stopwatch.Frequency / 4;
                return false;
            }
            catch
            {
                currentSessions.Remove(session);
                throw;
            }
        }

        if (dispatcher.TrySchedule("player.annoy.effect", Step)) return PlayerOperationResult.Applied();
        sessions.Remove(session);
        return PlayerOperationResult.DispatcherUnavailable();
    }
}
