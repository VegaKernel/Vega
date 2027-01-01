using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Players;
using Vega.Contracts.Runtime;
using Vega.Contracts.Scenes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Core.Scenes;
using Vega.Modules.Scenes;
using Vega.TerminalUI;
using Native = Terraria.Main;

namespace Vega.Runtime;

// A language change rebuilds the dashboard. Its reservations belong to the server instance.
internal sealed class OperatorRooms(WorldId world, SceneVisibilityRuntime visibility, SchematicSnapshotService schematics,
    IGameThreadDispatcher dispatcher, IPlayerNavigation navigation, IRuntimeLifecycle lifecycle) : IDisposable
{
    private readonly Guid owner = Guid.NewGuid();
    private readonly CancellationTokenSource lifetime = new();

    public void Dispose()
    {
        lifetime.Cancel();
        visibility.ReleaseSandboxes(owner);
        lifetime.Dispose();
    }

    internal async ValueTask<string> CreateAsync(OperatorRoomRequest request, CancellationToken token)
    {
        if (request.Schematic != null || request.Template != null)
        {
            WorldSchematicPlacementResult result;
            if (request.Template is { } id)
            {
                if (visibility.RoomArea(world, id) is not { } area) return GetText("Room not found.");
                result = await schematics.CopyRoomAsync(area, request.Bounds.X, request.Bounds.Y, Reserve, token);
            }
            else
            {
                if (request.Schematic is not { } path || !path.EndsWith(".trschem", StringComparison.OrdinalIgnoreCase))
                    return GetText("Select a .trschem file.");
                result = await schematics.PlaceRoomAsync(path, request.Bounds.X, request.Bounds.Y, Reserve, token);
            }
            if (result.Status != WorldSchematicPlacementStatus.Applied)
                return result.Error ?? GetText(result.Status.ToString());
            return GetText("Room created.");
        }
        return await Dispatch(() => { Reserve(request.Bounds); return ValueTask.FromResult(GetText("Room created.")); }, token);

        ISandboxScene Reserve(SceneBounds bounds)
        {
            dispatcher.AssertGameThread();
            token.ThrowIfCancellationRequested();
            if (request.Template is { } id && visibility.RoomArea(world, id) == null)
                throw new InvalidOperationException(GetText("Room not found."));
            if (lifecycle.CurrentStage is < RuntimeLifecycleStage.WorldReady or >= RuntimeLifecycleStage.Stopping ||
                Native.gameMenu || Native.tile == null || bounds.Width < 4 || bounds.Height < 5 ||
                bounds.X < 40 || bounds.Y < 40 || bounds.Width > Native.maxTilesX - 40 - bounds.X ||
                bounds.Height > Native.maxTilesY - 40 - bounds.Y)
                throw new InvalidOperationException(GetText("Choose a playable area at least 4 × 5 tiles, 40 tiles from the map edges."));
            if (bounds.Intersects(new(Native.spawnTileX - 2, Native.spawnTileY - 4, 5, 6)) ||
                Native.player.Any(p => p is { active: true } && p.position.X < bounds.Right * 16 &&
                    p.position.X + p.width > bounds.X * 16 && p.position.Y < bounds.Bottom * 16 && p.position.Y + p.height > bounds.Y * 16))
                throw new InvalidOperationException(GetText("The area contains players or the world spawn."));
            return visibility.CreateSandbox(world, request.Name, "Vega.TUI", owner, bounds, request.Capacity, lifetime.Token);
        }
    }

    internal ValueTask<string> CloseAsync(VisibilityLayerId id, CancellationToken token) =>
        Dispatch(() => ValueTask.FromResult(visibility.CloseEmptyRoom(id, owner) ? GetText("Room closed. Tiles are unchanged.") :
            GetText("Only empty operator rooms can be closed.")), token);

    internal ValueTask<string> MoveAsync(PlayerSnapshot player, VisibilityLayerId? from, VisibilityLayerId? to,
        CancellationToken token) => Dispatch(async () =>
        {
            if (player.WorldId != world || player.SessionId is null) return FormatError("sandbox.transfer.player_not_found");
            var old = from is { } source ? visibility.OwnedRoom(source, owner) : null;
            if (from != null && old == null) return GetText("This room is managed by a plugin.");
            if (to is not { } destination)
            {
                if (old == null) return GetText("Room not found.");
                var spawn = new PlayerPosition(Native.spawnTileX * 16f - 10, Native.spawnTileY * 16f - 42);
                return Feedback(await navigation.ToSceneAsync(player, spawn, new(0, 0, Native.maxTilesX, Native.maxTilesY),
                    () => old.Leave(SceneSessionObserver.From(player)), token));
            }
            if (visibility.OwnedRoom(destination, owner) is not { } room) return GetText("This room is managed by a plugin.");
            var area = room.Bounds;
            int centerX = (area.X + area.Width / 2) * 16 - 10;
            int centerY = (area.Y + area.Height / 2) * 16 - 21;
            for (int i = 0; i < Math.Min(64, area.Height); i++)
            {
                int y = centerY + (i % 2 == 0 ? i / 2 : -(i + 1) / 2) * 16;
                if (y < area.Y * 16 || y + 42 > area.Bottom * 16 ||
                    global::Terraria.Collision.SolidCollision(new(centerX, y), 20, 42) ||
                    global::Terraria.Collision.LavaCollision(new(centerX, y), 20, 42)) continue;
                return Feedback(await visibility.EnterAsync(room, owner, player, new(centerX, y), navigation, token, from ?? default(VisibilityLayerId)));
            }
            return GetText("No free space near the room centre.");
        }, token);

    private static string Feedback(PlayerOperationResult result) =>
        result.IsSuccess ? GetText("Player transferred.") : FormatError(result.ErrorCode ?? "sandbox.transfer.failed");

    private ValueTask<string> Dispatch(Func<ValueTask<string>> action, CancellationToken token)
    {
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.IsGameThreadKnown || !dispatcher.TryPost("tui.room", () => _ = ExecuteAsync()))
            return ValueTask.FromResult(GetText("Game thread unavailable."));
        return new(completion.Task.WaitAsync(token));

        async Task ExecuteAsync()
        {
            try
            {
                token.ThrowIfCancellationRequested();
                lifetime.Token.ThrowIfCancellationRequested();
                completion.TrySetResult(await action().ConfigureAwait(false));
            }
            catch (Exception ex) { completion.TrySetException(ex); }
        }
    }
}
