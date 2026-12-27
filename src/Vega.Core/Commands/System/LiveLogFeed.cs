using Vega.Contracts.Authorization;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;

namespace Vega.Core.Commands.System;

/// <summary>Bounds work independently of log volume. A slot cannot inherit another session's subscription.</summary>
public sealed class LiveLogFeed(IPlayerDirectory players, IPlayerMessenger chat, IPlayerAuthorizationService permissions,
    IGameThreadDispatcher dispatcher) : IOperationsLogSink
{
    private readonly object gate = new();
    private readonly Dictionary<PlayerId, PlayerSessionId> subscriptions = [];
    private volatile bool active;
    private long window;
    private int sent;

    internal bool Toggle(PlayerId player, PlayerSessionId session)
    {
        lock (gate)
        {
            bool enable = !subscriptions.TryGetValue(player, out var old) || old != session;
            if (enable) subscriptions[player] = session;
            else subscriptions.Remove(player);
            active = subscriptions.Count > 0;
            return enable;
        }
    }

    public void Emit(OperationsLogRecord record)
    {
        if (!active || record.Level < OperationsLogLevel.Information) return;
        KeyValuePair<PlayerId, PlayerSessionId>[] audience;
        lock (gate)
        {
            long second = Environment.TickCount64 / 1000;
            if (second != window) { sent = 0; window = second; }
            if (sent >= 5 || !active) return;
            sent++;
            audience = subscriptions.ToArray();
        }
        string line = DisplayLogsCommand.SingleLine($"[{record.Level}] {record.Source}: {record.Text}");
        dispatcher.TryPost("logs.live", () => Send(audience, line));
    }

    private void Send(KeyValuePair<PlayerId, PlayerSessionId>[] audience, string line)
    {
        foreach (var (id, session) in audience)
        {
            var valid = players.TryGet(id, out var player) && player?.SessionId == session &&
                permissions.HasPermission(id, "vega.operations.logs");
            lock (gate)
            {
                if (!subscriptions.TryGetValue(id, out var current) || current != session) continue;
                if (!valid)
                {
                    subscriptions.Remove(id);
                    active = subscriptions.Count > 0;
                    continue;
                }
            }
            _ = chat.SendMessageAsync(player!, line);
        }
    }
}
