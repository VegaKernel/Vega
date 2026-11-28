using Terraria.Net.Sockets;
using System.Collections.Concurrent;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Terraria.Players;
using Main = Terraria.Main;
using Netplay = Terraria.Netplay;

namespace Vega.Terraria.Scenes;

public sealed partial class TerrariaSceneRenderSink
{
    private readonly ConcurrentDictionary<SceneSessionObserver, (SceneBounds Bounds, long Until)> borders = new();

    public ValueTask<bool> ShowRegionBoundaryAsync(PlayerSnapshot player, SceneBounds bounds, CancellationToken token)
    {
        if (player.WorldId != currentWorld || player.SessionId is not { } session || token.IsCancellationRequested)
            return ValueTask.FromResult(false);
        var observer = new SceneSessionObserver(player.Id, session);
        bool Show()
        {
            if (token.IsCancellationRequested || !HasObserver(observer)) return false;
            if (borders.TryGetValue(observer, out var prior))
                DrawBorder(observer, prior.Bounds, false);
            else if (!dispatcher.TrySchedule("region.preview-expiry", () => ExpireBorder(observer))) return false;
            borders[observer] = (bounds, Environment.TickCount64 + 5000);
            DrawBorder(observer, bounds, true);
            return true;
        }
        if (dispatcher.IsGameThread) return ValueTask.FromResult(Show());
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryPost("region.preview", () =>
        {
            try { completion.TrySetResult(Show()); }
            catch (Exception ex) { completion.TrySetException(ex); }
        })) return ValueTask.FromResult(false);
        return new(completion.Task);
    }

    private bool HasObserver(SceneSessionObserver observer) => scenes is not null &&
        players.TryGet(observer.Player, out var current) && current?.SessionId == observer.Session && current.WorldId == currentWorld &&
        (players is not TerrariaPlayerBoundary boundary || boundary.TryGetSessionPlayer(current, out _));

    private bool ExpireBorder(SceneSessionObserver observer)
    {
        if (!borders.TryGetValue(observer, out var border)) return true;
        bool connected = HasObserver(observer);
        if (connected && Environment.TickCount64 < border.Until) return false;
        borders.TryRemove(observer, out _);
        if (connected) DrawBorder(observer, border.Bounds, false);
        return true;
    }

    private void DrawBorder(SceneSessionObserver observer, SceneBounds bounds, bool show)
    {
        if (Netplay.Clients[observer.Player.Slot] is not { IsActive: true, Socket: { } socket } client) return;
        (PlayerId, ISocket)[] recipients = [(observer.Player, socket)];
        SceneTile Resolve(PlayerId player, int x, int y)
        {
            var tile = ResolveTile(player, x, y);
            return show && (((x - bounds.X + y - bounds.Y) & 1) == 0)
                ? tile with { Flags = tile.Flags | SceneTileFlags.WireRed }
                : tile;
        }
        var edges = new List<SceneBounds>(4) { new(bounds.X, bounds.Y, bounds.Width, 1) };
        if (bounds.Height > 1) edges.Add(new(bounds.X, bounds.Bottom - 1, bounds.Width, 1));
        if (bounds.Height > 2)
        {
            edges.Add(new(bounds.X, bounds.Y + 1, 1, bounds.Height - 2));
            if (bounds.Width > 1) edges.Add(new(bounds.Right - 1, bounds.Y + 1, 1, bounds.Height - 2));
        }
        foreach (var section in EnumerateLoadedSections(client.TileSections, Main.sectionWidth, Main.sectionHeight, Main.maxTilesX, Main.maxTilesY))
        foreach (var edge in edges)
        {
            if (!section.TryIntersect(edge, out var visible)) continue;
            foreach (var batch in EnumerateBatches(visible, 1)) RenderBatch(recipients, batch.Bounds, 0, 1, observer, Resolve);
        }
    }
}
