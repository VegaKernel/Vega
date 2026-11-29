using System.Diagnostics;
using System.Text.Json;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Core.Scenes;
using Vega.Modules.Scenes;

if (args.Contains("--gestures"))
{
    var scenes = new SceneRuntime();
    using var scene = scenes.CreateScene(WorldId.Primary, "panel", "benchmark");
    var overlay = scene.AddOverlay(new(default, "panel", new(100, 100, 4, 4), 1, SceneObserverScope.Global,
        new SceneTileArea(4, 4, new SceneTile[16])));
    var opened = new PlayerSessionOpened(PlayerSessionId.New(), new(1), "viewer", DateTimeOffset.UtcNow);
    scenes.OpenSession(WorldId.Primary, opened);
    var player = new PlayerSnapshot(opened.PlayerId, opened.PlayerName, false, 100, 100, 20, 20, new(1600, 1600), false, 0)
        { WorldId = WorldId.Primary, SessionId = opened.SessionId };
    SceneGestureTarget[] targets = [new("drag", new(0, 0, 4, 4))];
    scenes.SetGestureTargets(scene.Id, overlay, targets);
    var origin = new WorldTilePosition(100, 100);
    var end = new WorldTilePosition(101, 100);
    int key = 0;
    void Drag()
    {
        var now = DateTimeOffset.UtcNow;
        key++;
        if (!scenes.ObserveGesturePosition(player, 1, key, origin, now) ||
            !scenes.ObserveGesturePosition(player, 1, key, end, now) ||
            !scenes.TryCompleteGesture(player, origin, end, true, now))
            throw new InvalidOperationException("Gesture capture failed.");
        Take(SceneGesturePhase.Begin);
        Take(SceneGesturePhase.Move);
        Take(SceneGesturePhase.End);
    }
    void Take(SceneGesturePhase phase)
    {
        if (!scenes.TryTakeGesture(scene.Id, overlay, out var input) || input?.Phase != phase || !scenes.IsCurrentGesture(player, input))
            throw new InvalidOperationException("Unexpected gesture event.");
    }
    Measure("warmup", 50_000, Drag);
    Console.WriteLine(JsonSerializer.Serialize(Measure("complete_drag", 500_000, Drag)));
    return;
}

const int overlayCount = 64;
const int lookupCount = 250_000;
var runtime = new SceneRuntime();
var leases = new List<ISceneLease>();
var tile = new SceneTile(1, Flags: SceneTileFlags.Active);
var area = new SceneTileArea(32, 32, Enumerable.Repeat(tile, 32 * 32).ToArray());
for (var index = 0; index < overlayCount; index++)
{
    ISceneLease lease = runtime.CreateScene(WorldId.Primary, $"scene-{index}", "benchmark");
    lease.AddOverlay(new SceneOverlayDefinition(
        default,
        $"overlay-{index}",
        new SceneBounds((index % 8) * 32, (index / 8) * 32, 32, 32),
        index,
        SceneObserverScope.Global,
        area));
    leases.Add(lease);
}

var observer = new PlayerId(1);
int lookupIndex = 0;
void Lookup()
{
    int value = lookupIndex++;
    int x = value & 255;
    int y = value >> 8 & 255;
    if (!runtime.TryResolveTile(WorldId.Primary, observer, x, y, out SceneTile resolved, out _) || resolved != tile)
        throw new InvalidOperationException("Overlay lookup mismatch.");
}
if (args.Contains("--lookup", StringComparer.Ordinal))
{
    Measure("warmup", 500_000, Lookup);
    Console.WriteLine(JsonSerializer.Serialize(Measure("overlay_lookup_64", 8_000_000, Lookup)));
    return;
}
Measure("warmup", 10_000, Lookup);
lookupIndex = 0;
Measurement lookup = Measure("overlay_lookup_64", lookupCount, Lookup);
int sectionIndex = 0;
void SectionLookup()
{
    int value = sectionIndex++;
    int x = value & 63;
    int y = value >> 6 & 63;
    if (!runtime.TryResolveTile(WorldId.Primary, observer, x, y, out SceneTile resolved, out _) || resolved != tile)
        throw new InvalidOperationException("Section lookup mismatch.");
}
Measure("section_warmup", 32 * 64 * 64, SectionLookup);
sectionIndex = 0;
Measurement section = Measure("compose_64x64", 256 * 64 * 64, SectionLookup);

// Native tile-square interception normally probes a small region; many probes
// miss every overlay. Include both outcomes and cross-bucket rectangles.
int regionIndex = 0;
void QueryRegion()
{
    int value = regionIndex++;
    int x = (value * 17 & 1023) - 32;
    int y = (value * 31 >> 4 & 1023) - 32;
    var bounds = new SceneBounds(x, y, 5, 5);
    bool expected = x < 256 && x + 5 > 0 && y < 256 && y + 5 > 0;
    if (runtime.HasOverlayInRegion(WorldId.Primary, bounds, observer) != expected)
        throw new InvalidOperationException("Overlay region query mismatch.");
}
Measure("region_warmup", 50_000, QueryRegion);
regionIndex = 0;
Measurement regionQueries = Measure("region_intersection_64_mixed", 1_000_000, QueryRegion);

var nativeSection = new SceneBounds(32, 32, 200, 150);
int expectedSection = runtime.SnapshotScenes().SelectMany(scene => scene.Overlays)
    .Count(overlay => overlay.Enabled && overlay.Bounds.Intersects(nativeSection));
void SectionSnapshot()
{
    int count = runtime.SnapshotScenes().Where(scene => scene.WorldId == WorldId.Primary)
        .SelectMany(static scene => scene.Overlays).Count(overlay => overlay.Enabled && overlay.Bounds.Intersects(nativeSection));
    if (count != expectedSection) throw new InvalidOperationException("Section snapshot mismatch.");
}
void SectionProjection()
{
    if (runtime.EnumerateOverlaysInRegion(WorldId.Primary, nativeSection).Count() != expectedSection)
        throw new InvalidOperationException("Section projection mismatch.");
}
Measure("section_snapshot_warmup", 1000, SectionSnapshot);
Measure("section_projection_warmup", 1000, SectionProjection);
Measurement sectionSnapshot = Measure("section_snapshot_64", 10_000, SectionSnapshot);
Measurement sectionProjection = Measure("section_projection_64", 10_000, SectionProjection);

var sparseRuntime = new SceneRuntime();
using var sparseScene = sparseRuntime.CreateScene(WorldId.Primary, "sparse", "benchmark");
for (int i = 0; i < 1024; i++)
    sparseScene.AddOverlay(new SceneOverlayDefinition(default, $"sparse-{i}", new SceneBounds(i % 32 * 64, i / 32 * 64, 32, 32),
        i, SceneObserverScope.Global, area));
SceneOverlayDefinition[] flat = sparseRuntime.SnapshotScenes().Single().Overlays.Reverse().ToArray();
var queries = Enumerable.Range(0, 4096).Select(i => new SceneBounds((i * 173 & 8191) - 64, (i * 3571 & 8191) - 64, 5, 5)).ToArray();
bool[] expectedQueries = queries.Select(bounds => flat.Any(overlay => overlay.Bounds.Intersects(bounds))).ToArray();
int sparseIndex = 0;
void SparseFlat()
{
    int index = sparseIndex++ & (queries.Length - 1);
    bool found = false;
    foreach (var overlay in flat)
        if (overlay.Bounds.Intersects(queries[index]) && overlay.Observers.Contains(observer)) { found = true; break; }
    if (found != expectedQueries[index]) throw new InvalidOperationException("Flat query mismatch.");
}
void SparseIndexed()
{
    int index = sparseIndex++ & (queries.Length - 1);
    if (sparseRuntime.HasOverlayInRegion(WorldId.Primary, queries[index], observer) != expectedQueries[index])
        throw new InvalidOperationException("Sparse indexed query mismatch.");
}
Measure("sparse_flat_warmup", 10_000, SparseFlat);
Measure("sparse_indexed_warmup", 10_000, SparseIndexed);
sparseIndex = 0;
Measurement sparseFlat = Measure("region_flat_1024_mixed", 200_000, SparseFlat);
sparseIndex = 0;
Measurement sparseIndexed = Measure("region_indexed_1024_mixed", 200_000, SparseIndexed);

using var virtualScene = runtime.CreateScene(WorldId.Primary, "virtual chest", "benchmark");
var virtualChest = new SceneVirtualChestDefinition(VirtualChestId.New(), 0, 0, "treasure", 1, [new(0, 1, 10, 0)]);
var virtualSign = new SceneVirtualSignDefinition(VirtualSignId.New(), 2, 0, "Welcome", 1);
var virtualOverlay = virtualScene.AddOverlay(new SceneOverlayDefinition(default, "mixed objects", new(500, 500, 4, 2), 1,
    SceneObserverScope.Global, SceneTileArea.Fill(4, 2, new SceneTile(21, Flags: SceneTileFlags.Active)))
    { VirtualChests = [virtualChest], VirtualSigns = [virtualSign] });
var virtualPlayers = Enumerable.Range(0, 200).Select(slot =>
{
    var opened = new PlayerSessionOpened(PlayerSessionId.New(), new(slot), $"viewer-{slot}", DateTimeOffset.UtcNow);
    runtime.OpenSession(WorldId.Primary, opened);
    return new PlayerSnapshot(opened.PlayerId, opened.PlayerName, false, 100, 100, 20, 20, new(8000, 8000), false, 0)
        { SessionId = opened.SessionId, WorldId = WorldId.Primary };
}).ToArray();
int virtualIndex = 0;
void ResolveVirtual()
{
    var player = virtualPlayers[virtualIndex++ % virtualPlayers.Length];
    if (!runtime.TryResolveVirtualChest(WorldId.Primary, SceneSessionObserver.From(player), 500, 500, out var resolved) ||
        resolved?.Definition.Id != virtualChest.Id) throw new InvalidOperationException("Virtual chest lookup mismatch.");
}
void VirtualOpenBatch()
{
    foreach (var player in virtualPlayers)
        if (!runtime.TryRequestVirtualChestOpen(player, 500, 500)) throw new InvalidOperationException("Virtual chest request missing.");
    for (int i = 0; i < virtualPlayers.Length; i++)
        if (!runtime.TryTakeVirtualChestOpen(virtualScene.Id, virtualOverlay, virtualChest.Id, out var request) || request is null)
            throw new InvalidOperationException("Virtual chest intent missing.");
    if (runtime.TryTakeVirtualChestOpen(virtualScene.Id, virtualOverlay, virtualChest.Id, out _))
        throw new InvalidOperationException("Duplicate virtual chest intent.");
}
Measure("virtual_chest_warmup", 10_000, ResolveVirtual);
Measure("virtual_open_warmup", 20, VirtualOpenBatch);
Measurement virtualResolve = Measure("virtual_chest_resolve_200_observers", 200_000, ResolveVirtual);
Measurement virtualOpen = Measure("virtual_chest_open_batch_200_observers", 1_000, VirtualOpenBatch);

void ResolveSign()
{
    var player = virtualPlayers[virtualIndex++ % virtualPlayers.Length];
    if (!runtime.TryResolveVirtualSign(WorldId.Primary, SceneSessionObserver.From(player), 502, 500, out var resolved) ||
        resolved?.Definition.Id != virtualSign.Id) throw new InvalidOperationException("Virtual sign lookup mismatch.");
}
void SignReadBatch()
{
    foreach (var player in virtualPlayers)
        if (!runtime.TryRequestVirtualSignRead(player, 502, 500)) throw new InvalidOperationException("Virtual sign request missing.");
    for (int i = 0; i < virtualPlayers.Length; i++)
        if (!runtime.TryTakeVirtualSignRead(virtualScene.Id, virtualOverlay, virtualSign.Id, out var request) || request is null)
            throw new InvalidOperationException("Virtual sign intent missing.");
    if (runtime.TryTakeVirtualSignRead(virtualScene.Id, virtualOverlay, virtualSign.Id, out _))
        throw new InvalidOperationException("Duplicate virtual sign intent.");
}
Measure("virtual_sign_warmup", 10_000, ResolveSign);
Measure("virtual_sign_read_warmup", 20, SignReadBatch);
Measurement signResolve = Measure("virtual_sign_resolve_200_observers", 200_000, ResolveSign);
Measurement signRead = Measure("virtual_sign_read_batch_200_observers", 1_000, SignReadBatch);

var visibility = new SceneVisibilityRuntime();
using IVisibilityLayerLease layer = visibility.CreateLayer(WorldId.Primary, "cluster", "benchmark", []);
Measurement observerChanges = Measure("observer_change_200", 1_000, () =>
    layer.SetObservers(Enumerable.Range(0, 200).Select(static slot => new PlayerId(slot))));

var personalRuntime = new SceneRuntime();
var personalLeases = new List<ISceneLease>();
Measurement personalOverlays = Measure("personal_overlay_create_16x16", 1_000, () =>
{
    int slot = personalLeases.Count % 200;
    ISceneLease lease = personalRuntime.CreateScene(WorldId.Primary, $"personal-{personalLeases.Count}", "benchmark");
    lease.AddOverlay(new SceneOverlayDefinition(
        default,
        "personal",
        new SceneBounds(0, 0, 32, 32),
        1,
        SceneObserverScope.Personal([new PlayerId(slot)]),
        area));
    personalLeases.Add(lease);
});

var consumerRuntime = new SceneRuntime();
var consumerVisibility = new SceneVisibilityRuntime();
using var worldEdit = new WorldEditPreviewService(consumerRuntime);
using var lobbyVisuals = new LobbyVisualService(consumerRuntime);
using var clustering = new FakeProviderClusteringService(consumerVisibility);
using var lobby = new LobbySceneCompositionService(lobbyVisuals, clustering);
var previewObserver = new PlayerId(17);
var previewMask = new SceneTileArea(32, 32, Enumerable.Repeat(new SceneTile(2, Flags: SceneTileFlags.Active), 32 * 32).ToArray());
worldEdit.Show(previewObserver, "large-copy", new SceneBounds(0, 0, 32, 32), area, previewMask);
int previewMove = 0;
Measurement worldEditMoves = Measure("worldedit_preview_move_with_mask", 10_000, () =>
{
    int x = previewMove++ & 127;
    worldEdit.Move(previewObserver, new SceneBounds(x, 64, 32, 32), area, previewMask);
});

PlayerId[] lobbyObservers = Enumerable.Range(0, 200).Select(static slot => new PlayerId(slot)).ToArray();
var entities = Enumerable.Range(0, 300)
    .Select(static slot => new SceneEntity(SceneEntityKind.Npc, slot))
    .ToArray();
lobby.ShowFrame("spawn", new SceneBounds(96, 96, 32, 32), area, lobbyObservers);
lobby.HidePortal("spawn", new SceneBounds(128, 96, 8, 12), lobbyObservers);
lobby.SetCluster("spawn", lobbyObservers, entities);
int churn = 0;
Measurement lobbyChurn = Measure("lobby_composition_observer_churn_200x300", 2_000, () =>
{
    var removed = new PlayerId(churn++ % 200);
    lobby.RemoveObserver(removed);
    clustering.SetObservers("spawn:cluster", lobbyObservers);
});

Console.WriteLine(JsonSerializer.Serialize(
    new
    {
        Runtime = Environment.Version.ToString(),
        ProcessArchitecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
        OverlayCount = overlayCount,
        Results = new[] { lookup, section, regionQueries, sectionSnapshot, sectionProjection, sparseFlat, sparseIndexed, virtualResolve, virtualOpen, signResolve, signRead,
            observerChanges, personalOverlays, worldEditMoves, lobbyChurn }
    },
    new JsonSerializerOptions { WriteIndented = true }));

foreach (ISceneLease lease in personalLeases) lease.Dispose();
foreach (ISceneLease lease in leases) lease.Dispose();

static Measurement Measure(string name, int operations, Action action)
{
    GC.Collect();
    GC.WaitForPendingFinalizers();
    long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
    long started = Stopwatch.GetTimestamp();
    for (var index = 0; index < operations; index++) action();
    TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
    return new Measurement(
        name,
        operations,
        elapsed.TotalMilliseconds,
        elapsed.TotalMilliseconds * 1_000_000 / operations,
        GC.GetAllocatedBytesForCurrentThread() - allocatedBefore);
}

internal sealed record Measurement(
    string Name,
    int Operations,
    double TotalMilliseconds,
    double NanosecondsPerOperation,
    long AllocatedBytes);
