using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using System.Text;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Regions;
using Vega.Contracts.Bans;
using Vega.Contracts.Moderation;
using Vega.Contracts.Worlds;

namespace Vega.TerminalUI;

internal sealed partial class OperationsDashboardView
{
    private PlayerListRow[] BuildPlayerRows(OperationsSnapshot snapshot)
    {
        var rows = new List<PlayerListRow>();
        var knownWorlds = new HashSet<WorldId>();
        IEnumerable<WorldContextSnapshot> contexts = snapshot.WorldContexts
            .OrderBy(static context => context.Kind == WorldContextKind.Primary ? 0 : 1)
            .ThenBy(static context => context.DisplayName, StringComparer.OrdinalIgnoreCase);

        var playersByWorld = snapshot.Players.OrderBy(static p => p.Name, StringComparer.OrdinalIgnoreCase).ToLookup(static p => p.WorldId);
        foreach (WorldContextSnapshot context in contexts)
        {
            knownWorlds.Add(context.Id);
            var members = playersByWorld[context.Id];
            rows.Add(new PlayerListRow(
                (collapsedWorlds.Contains(context.Id) ? "▶ " : "▼ ") +
                    RenderWorldHeader(context, context.Sandbox?.OnlinePlayers ?? members.Count(), snapshot.Server.TickRate.Current),
                null,
                context));
            if (collapsedWorlds.Contains(context.Id)) continue;
            rows.AddRange(members.Select(player => new PlayerListRow($"  {RenderPlayer(player)}", player, null)));
            if (context.Sandbox is { State: SandboxLifecycleState.Ready } sandbox)
                rows.AddRange(sandbox.Players.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(p => new PlayerListRow($"  [{p.Id.Slot,3}] {p.Name}", null, null, p)));
        }

        foreach (var unknown in playersByWorld.Where(group => !knownWorlds.Contains(group.Key)))
        {
            var members = unknown;
            rows.Add(new PlayerListRow(GetText($"◆ {unknown.Key} [UNKNOWN] · {members.Count()}p"), null, null));
            rows.AddRange(members.Select(player => new PlayerListRow($"  {RenderPlayer(player)}", player, null)));
        }

        return rows.ToArray();
    }

    private static string RenderWorldHeader(WorldContextSnapshot context, int playerCount, double localTps)
    {
        string kind = context.Kind == WorldContextKind.Primary ? GetText("PRIMARY") : GetText("SANDBOX");
        string ttl = context.Kind == WorldContextKind.Sandbox && context.TimeToLiveRemaining > TimeSpan.Zero
            ? GetText($" · ttl {FormatDuration(context.TimeToLiveRemaining)}")
            : string.Empty;
        string tps = playerCount == 0 ? "—" : $"{context.Sandbox?.TicksPerSecond ?? localTps:F1}";
        string backend = context.Sandbox is { } sandbox
            ? GetText($" · {GetText(sandbox.State.ToString())} · :{sandbox.Descriptor.ListenerPort} · {tps} TPS · {sandbox.Resources.WorkingSetBytes / 1024 / 1024} MiB")
            : context.Kind == WorldContextKind.Primary ? GetText($" · {tps} TPS") : string.Empty;
        return $"{context.DisplayName} [{kind}] · {playerCount}p · {GetText(context.SimulationState.ToString())}{backend}{ttl}";
    }

    private static string RenderRegion(RegionSnapshot region)
    {
        string owner = region.Owner ?? GetText("none");
        string access = $"m{region.Members.Count}/g{region.Groups.Count}/f{region.Flags.Count}";
        return $"{region.WorldId} · {region.Name} · ({region.X},{region.Y}) {region.Width}x{region.Height} · p{region.Priority} · {owner} · {access} · r{region.Revision}";
    }

    private static string RenderOverview(OperationsSnapshot snapshot)
    {
        ServerDashboardSnapshot server = snapshot.Server;
        string tps = server.OnlinePlayers == 0 ? "—"
            : GetText($"{server.TickRate.Current:F1} · avg {server.TickRate.AverageOneMinute:F1}");
        var text = new StringBuilder()
            .Append(server.ServerName).Append(' ').Append(server.Version).AppendLine()
            .Append(server.WorldName ?? GetText("not loaded")).Append(" · :").Append(server.ListenerPort).AppendLine()
            .Append("P ").Append(server.OnlinePlayers).Append('/').Append(server.MaximumPlayers)
            .Append(GetText(" · up ")).Append(FormatDuration(server.Uptime)).AppendLine()
            .Append("TPS ").AppendLine(tps)
            .Append(GetText("Interval p50/95/99 "))
            .Append(server.TickRate.TickDurationP50Milliseconds.ToString("F1", CultureInfo.InvariantCulture)).Append('/')
            .Append(server.TickRate.TickDurationP95Milliseconds.ToString("F1", CultureInfo.InvariantCulture)).Append('/')
            .Append(server.TickRate.TickDurationP99Milliseconds.ToString("F1", CultureInfo.InvariantCulture)).Append(" ms");

        if (server.TickRate.NativeTickWorkSampleCount > 0)
            text.AppendLine().Append(GetText($"Work p99/max {server.TickRate.NativeTickWorkP99Milliseconds:F1}/{server.TickRate.NativeTickWorkMaximumMilliseconds:F1} ms"))
                .Append(GetText($" · late {server.TickRate.NativeTickWorkOverrunCount}/{server.TickRate.NativeTickWorkSampleCount}"));

        if (server.TickRate.GameThreadCpuPercent is double threadCpu)
            text.AppendLine().Append(GetText("Game CPU ")).Append(threadCpu.ToString("F1", CultureInfo.InvariantCulture)).Append('%');

        if (server.Warnings.Count > 0)
        {
            text.AppendLine().Append("! ").Append(string.Join(" | ", server.Warnings));
        }

        if (snapshot.Scenes.Count > 0 || snapshot.VisibilityLayers.Count > 0)
        {
            text.AppendLine()
                .Append(GetText("Scenes ")).Append(snapshot.Scenes.Count)
                .Append(GetText(" · overlays ")).Append(snapshot.Scenes.Sum(static scene => scene.Overlays.Count))
                .Append(GetText(" · conflicts ")).Append(snapshot.Scenes.Sum(static scene => scene.ConflictCount))
                .Append(GetText(" · visibility ")).Append(snapshot.VisibilityLayers.Count);
        }

        text.AppendLine()
            .Append(GetText("Backup ")).Append(GetText(snapshot.Backup.State.ToString()))
            .Append(" · ").Append(snapshot.Backup.CompletedAt?.ToString("u") ?? GetText("never"));

        return text.ToString();
    }

    private static string RenderNetwork(OperationsMetricSample sample, int width)
    {
        string inbound = GetText($"IN {sample.InboundPacketsPerSecond:F0} p/s");
        string outbound = GetText($"OUT {sample.OutboundPacketsPerSecond:F0} p/s");
        string rates = GetText($"{inbound} {sample.InboundKiBPerSecond:F1} KiB/s  {outbound} {sample.OutboundKiBPerSecond:F1} KiB/s");
        if (rates.Length <= width) return rates;
        return $"{GetText("IN")} {NetworkTrafficChartView.FormatScale(sample.InboundPacketsPerSecond)}/s  " +
            $"{GetText("OUT")} {NetworkTrafficChartView.FormatScale(sample.OutboundPacketsPerSecond)}/s";
    }

    private static string RenderPlayer(PlayerSnapshot player)
    {
        string session = player.ConnectedAt is DateTimeOffset connectedAt
            ? FormatDuration(DateTimeOffset.UtcNow - connectedAt)
            : "--";
        return $"[{player.Id.Slot,3}] {player.Name,-14} {player.Life,3}/{player.MaxLife,-3} {session,8}";
    }

    private static string QuoteArgument(string value) =>
        "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static string StateGlyph(ModuleLoadState state) => state switch
    {
        ModuleLoadState.Loaded => "●",
        ModuleLoadState.Registered => "○",
        ModuleLoadState.Degraded => "▲",
        ModuleLoadState.Failed => "✕",
        _ => "−"
    };

    private static string LevelGlyph(OperationsLogLevel level) => level switch
    {
        OperationsLogLevel.Error or OperationsLogLevel.Critical => "ERR",
        OperationsLogLevel.Warning => "WRN",
        OperationsLogLevel.Debug or OperationsLogLevel.Trace => "DBG",
        _ => "INF"
    };

    private static string FormatDuration(TimeSpan value) =>
        value.TotalDays >= 1
            ? $"{(int)value.TotalDays}d {value:hh\\:mm\\:ss}"
            : value.ToString("hh\\:mm\\:ss", CultureInfo.InvariantCulture);

    private static string FormatFailure(string? failure) =>
        string.IsNullOrWhiteSpace(failure) ? string.Empty : $" · {failure}";

    private sealed record PlayerListRow(
        string Text,
        PlayerSnapshot? Player,
        WorldContextSnapshot? Context,
        SandboxPlayerPresence? Remote = null)
    {
        public SandboxPlayerPresence? Source => Remote ?? (Player is { SessionId: { } id } p
            ? new(p.WorldId, p.Id, id, p.Name) : null);
    }

}
