using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using System.Text;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Regions;
using Vega.Contracts.Scenes;
using Vega.Contracts.Bans;
using Vega.Contracts.Moderation;
using Vega.Contracts.Worlds;

namespace Vega.TerminalUI;

internal sealed partial class OperationsDashboardView
{
    private PlayerListRow[] BuildPlayerRows(OperationsSnapshot snapshot, int width)
    {
        var result = new List<PlayerListRow>();
        var byWorld = snapshot.Players.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToLookup(p => p.WorldId);
        var worlds = snapshot.WorldContexts.OrderBy(w => w.Kind).ThenBy(w => w.DisplayName, StringComparer.OrdinalIgnoreCase);
        var server = snapshot.Server;
        foreach (var world in worlds)
        {
            var sandbox = world.Sandbox;
            var members = byWorld[world.Id];
            int count = sandbox?.OnlinePlayers ?? members.Count();
            int cap = sandbox?.Descriptor.PlayerCapacity ?? server.MaximumPlayers;
            int port = sandbox?.Descriptor.ListenerPort ?? server.ListenerPort;
            long bytes = sandbox?.Resources.WorkingSetBytes ?? snapshot.Runtime.Host.WorkingSetBytes;
            string tps = count == 0 ? "—" : $"{sandbox?.TicksPerSecond ?? server.TickRate.Current:F1}";
            if (!playersOnly)
            {
                string marker = collapsedWorlds.Contains(world.Id) ? "▸ " : sandbox == null ? "◆ " : "L2 ";
                if (sandbox is { State: not SandboxLifecycleState.Ready }) marker = "○ ";
                result.Add(new(WorldLine(width, marker + world.DisplayName, $"{count}/{cap}", tps,
                    port.ToString(), (bytes / 1048576).ToString()), null, world));
                if (collapsedWorlds.Contains(world.Id)) continue;
            }
            HashSet<PlayerId>? seated = null;
            foreach (var room in snapshot.VisibilityLayers)
            {
                if (room.RoomBounds is null || room.WorldId != world.Id) continue;
                if (!playersOnly)
                    result.Add(new(WorldLine(width, "├ L1 " + room.Name, $"{room.Observers.Count}/{room.RoomCapacity}",
                        "", "", "", "↖ " + world.DisplayName), null, null, Room: room));
                if (room.Observers.Count == 0) continue;
                seated ??= [];
                foreach (var player in members)
                    if (room.Observers.Contains(player.Id) && seated.Add(player.Id))
                        result.Add(new(PlayerLine(player, room.Name, "    └ "), player, null, Room: room));
            }
            foreach (var p in members)
                if (seated?.Contains(p.Id) != true) result.Add(new(PlayerLine(p, world.DisplayName, "  └ "), p, null));
            if (sandbox is { State: SandboxLifecycleState.Ready })
                foreach (var remote in sandbox.Players.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
                    result.Add(new(playersOnly ? $"[{remote.Id.Slot,3}] {remote.Name} · {world.DisplayName}" :
                        $"  └ {remote.Name}  #{remote.Id.Slot}", null, null, remote));
        }
        foreach (var group in byWorld)
        {
            if (snapshot.WorldContexts.Any(w => w.Id == group.Key)) continue;
            if (!playersOnly) result.Add(new(GetText($"◆ {group.Key} [UNKNOWN] · {group.Count()}p"), null, null));
            foreach (var p in group) result.Add(new(PlayerLine(p, group.Key.Value, ""), p, null));
        }
        return result.ToArray();

        string PlayerLine(PlayerSnapshot p, string destination, string prefix) => playersOnly
            ? $"[{p.Id.Slot,3}] {p.Name} · {destination}" : prefix + (width < 46 ? p.Name + $"  #{p.Id.Slot}" : RenderPlayer(p));
    }

    private static string WorldLine(int width, string name, string count, string tps, string port, string memory, string? parent = null)
    {
        // Reserve the list cursor and scrollbar before truncating only the name.
        int numbers = width >= 44 ? 18 : width >= 34 ? 12 : width >= 26 ? 5 : 0;
        int nameWidth = Math.Max(4, width - 3 - 8 - numbers);
        string left = Fit(name, nameWidth).PadRight(nameWidth) + Fit(count, 7).PadLeft(8);
        if (parent != null) return numbers < 10 ? left : left + Fit(parent, numbers - 1).PadLeft(numbers);
        return left + (numbers >= 5 ? Fit(tps, 4).PadLeft(5) : "") +
            (numbers >= 12 ? Fit(port, 6).PadLeft(7) : "") + (numbers >= 18 ? Fit(memory, 5).PadLeft(6) : "");
    }

    private static string Fit(string text, int cells)
    {
        if (cells < 1) return "";
        if (text.Length <= cells) return text;
        int end = char.IsLowSurrogate(text[cells - 1]) ? cells - 2 : cells - 1;
        return text[..Math.Max(0, end)] + "…";
    }

    private string DetailLine(int line)
    {
        _ = rosterRevision.Value;
        if (latest == null || rows.ElementAtOrDefault(players.SelectedIndex) is not { } row) return "";
        return Details(row, line, latest);
    }

    private void ShowDetails(int index)
    {
        if (latest == null || rows.ElementAtOrDefault(index) is not { } row) return;
        if (row.Player != null) PlayerDetailsRequested?.Invoke(row.Player);
        else OperatorWindow.Message(Details(row, 0, latest), Details(row, 1, latest) + "\n" + Details(row, 2, latest));
    }

    private static string Details(PlayerListRow row, int line, OperationsSnapshot snapshot)
    {
        if (row.Source is { } player)
            return line switch
            {
                0 => player.Name,
                1 => $"{GetText("World")} {player.WorldId} · #{player.Id.Slot}",
                _ => row.Player is { } local ? $"{local.Life}/{local.MaxLife} HP · {row.Room?.Name}" : GetText("Drag to another world to transfer.")
            };
        if (row.Room is { RoomBounds: { } area } room)
            return line switch
            {
                0 => "L1 " + room.Name,
                1 => $"{room.Owner} · {room.Observers.Count}/{room.RoomCapacity}",
                _ => $"X {area.X}  Y {area.Y} · {area.Width} × {area.Height}"
            };
        if (row.Context is not { } world) return "";
        var sandbox = world.Sandbox;
        var server = snapshot.Server;
        return line switch
        {
            0 => world.DisplayName,
            1 => $"{GetText("Port")} {sandbox?.Descriptor.ListenerPort ?? server.ListenerPort} · " +
                 $"{(sandbox?.Resources.WorkingSetBytes ?? snapshot.Runtime.Host.WorkingSetBytes) / 1048576} {GetText("MiB")} · " +
                 GetText(sandbox?.State.ToString() ?? world.SimulationState.ToString()),
            _ when sandbox != null => $"{Path.GetFileName(sandbox.Descriptor.InstanceWorldPath)} · SSC {GetText(sandbox.Descriptor.SscMode.ToString())} · {sandbox.OnlinePlayers}/{sandbox.Descriptor.PlayerCapacity}" +
                (world.TimeToLiveRemaining > TimeSpan.Zero ? $" · TTL {FormatDuration(world.TimeToLiveRemaining)}" : ""),
            _ => $"{server.WorldName} · {server.OnlinePlayers}/{server.MaximumPlayers} · {FormatDuration(server.Uptime)}"
        };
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
        SandboxPlayerPresence? Remote = null,
        VisibilityLayerSnapshot? Room = null)
    {
        public SandboxPlayerPresence? Source => Remote ?? (Player is { SessionId: { } id } p
            ? new(p.WorldId, p.Id, id, p.Name) : null);
    }

}
