using Vega.Contracts.Authorization;
using Vega.Core.Commands.Administration;
using static Vega.Contracts.Localization.VegaText;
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
        // The world-entry hook sends the localized, permission-filtered version to this audience.
        if (record.Source == "terraria-console" && record.Text.EndsWith(" has joined.", StringComparison.Ordinal)) return;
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

    public void OnJoined(PlayerSnapshot entered)
    {
        if (!active || entered.SessionId is null) return;
        KeyValuePair<PlayerId, PlayerSessionId>[] audience;
        lock (gate) audience = subscriptions.ToArray();
        dispatcher.TryPost("logs.join", () =>
        {
            if (!players.TryGet(entered.Id, out var joined) || joined?.SessionId != entered.SessionId) return;
            Send(audience, string.Empty, joined);
        });
    }

    private void Send(KeyValuePair<PlayerId, PlayerSessionId>[] audience, string line, PlayerSnapshot? joined = null)
    {
        foreach (var (id, session) in audience)
        {
            var valid = players.TryGet(id, out var player) && player?.SessionId == session &&
                permissions.HasPermission(id, "vega.operations.logs");
            if (!valid && permissions.IsAwaitingRefresh(id, session)) continue;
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
            if (joined is not null)
            {
                var name = DisplayLogsCommand.SingleLine(joined.Name).Replace('[', '［').Replace(']', '］');
                line = (permissions.HasPermission(id, "vega.players.sensitive") || permissions.HasPermission(id, "vega.admin.userinfo.ip")) &&
                    BanCommand.TryGetIpAddress(joined.Connection?.EffectiveEndpoint ?? joined.RemoteEndpoint, out var ip)
                    ? ForPlayer(id, $"{name} has joined. IP: {ip}")
                    : ForPlayer(id, $"{name} has joined.");
            }
            _ = chat.SendMessageAsync(player!, line);
        }
    }
}
