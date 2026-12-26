using Vega.Contracts.Modules;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

/// <summary>Plugin-owned, world-local FakeProvider-style tile and visibility capabilities.</summary>
public interface IPluginFakeProvider
{
    /// <summary>Reports whether this world can host plugin-owned tile overlays.</summary>
    bool IsAvailable { get; }
    /// <summary>Reports whether providers can register virtual chests.</summary>
    bool SupportsVirtualChests { get; }
    /// <summary>Reports whether items can be transferred between a virtual chest and native inventory.</summary>
    bool SupportsVirtualChestTransfers { get; }
    /// <summary>Reports whether the host can manage the stock chest interface for virtual chests.</summary>
    bool SupportsManagedVirtualChestGui { get; }
    /// <summary>Reports whether the host can coordinate player inventory transfers for virtual displays.</summary>
    bool SupportsManagedDisplayInteractions { get; }
    /// <summary>Reports whether providers can create virtual signs.</summary>
    bool SupportsVirtualSigns { get; }
    /// <summary>Reports whether virtual signs can receive edit requests.</summary>
    bool SupportsVirtualSignEdits { get; }
    /// <summary>Reports whether the host can open the native sign interface for a virtual sign.</summary>
    bool SupportsVirtualSignUi { get; }
    /// <summary>Reports whether providers can register virtual item frames.</summary>
    bool SupportsVirtualItemFrames { get; }
    /// <summary>Reports whether providers can register virtual equipment displays.</summary>
    bool SupportsVirtualDisplays { get; }
    /// <summary>Reports whether overlays can receive switch presses at registered tiles.</summary>
    bool SupportsVirtualButtons { get; }
    /// <summary>Reports whether overlays can receive drag gestures in registered rectangles.</summary>
    bool SupportsVirtualGestures { get; }
    /// <summary>Creates a tile overlay visible to all observers in the hosted world.</summary>
    IPluginTileProvider CreateGlobal(string name, SceneBounds bounds, SceneTileArea tiles, int layer = 0);
    /// <summary>Creates a personal overlay with optional air outside its bounds.</summary>
    IPluginTileProvider CreatePersonal(string name, SceneBounds bounds, SceneTileArea tiles,
        IEnumerable<SceneSessionObserver> observers, int layer = 0, bool fillOutsideWithAir = false);
    /// <summary>Creates a personal overlay for one exact player session.</summary>
    IPluginTileProvider CreatePersonal(string name, SceneBounds bounds, SceneTileArea tiles, PluginPlayer player,
        int layer = 0, bool fillOutsideWithAir = false) =>
        CreatePersonal(name, bounds, tiles, [player.Observer], layer, fillOutsideWithAir);
    /// <summary>Shows a widget layout to one player. Input callbacks run automatically on the game thread.</summary>
    TileUiPanel ShowPersonalPanel(string name, int x, int y, TileUiLayout layout, PluginPlayer player, int layer = 0) =>
        ShowPersonalPanel(name, x, y, layout, [player.Observer], layer);
    /// <summary>Shows a widget layout to the supplied exact sessions.</summary>
    TileUiPanel ShowPersonalPanel(string name, int x, int y, TileUiLayout layout,
        IEnumerable<SceneSessionObserver> observers, int layer = 0);
    /// <summary>Shows a widget layout to all players in this world.</summary>
    TileUiPanel ShowGlobalPanel(string name, int x, int y, TileUiLayout layout, int layer = 0);
    /// <summary>Creates a layer that restricts assigned entities to the supplied observer sessions.</summary>
    IPluginVisibilityLayer CreateVisibilityLayer(string name, IEnumerable<SceneSessionObserver> observers);
}

/// <summary>A provider lease; disposal restores canonical tiles and is automatic on plugin unload.</summary>
public interface IPluginTileProvider : IDisposable
{
    /// <summary>Gets the identifier of this tile overlay.</summary>
    OverlayId Id { get; }
    /// <summary>Requested provider definition; disconnected observers never match the live runtime.</summary>
    SceneOverlayDefinition Definition { get; }
    /// <summary>Moves the overlay by the specified horizontal and vertical tile offsets.</summary>
    void Move(int dx, int dy);
    /// <summary>Replaces the overlay bounds and tile contents together.</summary>
    void Replace(SceneBounds bounds, SceneTileArea tiles);
    /// <summary>Changes the overlay's stacking order.</summary>
    void SetLayer(int layer);
    /// <summary>Raises the overlay above the other layers.</summary>
    void SetTop();
    /// <summary>Shows or hides the overlay while retaining its definition.</summary>
    void SetEnabled(bool enabled);
    /// <summary>Controls whether personal observers see air outside the overlay.</summary>
    void SetFillOutsideWithAir(bool enabled);
    /// <summary>Replaces the set of player sessions observing this provider.</summary>
    void SetObservers(IEnumerable<SceneSessionObserver> observers);
    /// <summary>Requests a redraw of the provider's current tile contents.</summary>
    void Draw();
    /// <summary>Creates a virtual chest at provider-local tile coordinates with the supplied name and contents.</summary>
    IPluginVirtualChest CreateVirtualChest(int localX, int localY, string name = "Chest", IReadOnlyList<ChestItemSnapshot>? items = null);
    /// <summary>Creates a virtual sign, read-only unless edits are explicitly enabled.</summary>
    IPluginVirtualSign CreateVirtualSign(int localX, int localY, string text, bool allowEdits = false);
    /// <summary>Creates a virtual item frame at provider-local tile coordinates with the given item, stack and prefix.</summary>
    IPluginVirtualItemFrame CreateVirtualItemFrame(int localX, int localY, int itemType, int stack = 1, byte prefix = 0);
    /// <summary>Creates a virtual equipment display at provider-local tile coordinates with item and dye slots.</summary>
    IPluginVirtualDisplay CreateVirtualDisplay(SceneVirtualDisplayKind kind, int localX, int localY,
        IReadOnlyList<SceneDisplayItem> items, IReadOnlyList<SceneDisplayItem>? dyes = null);
    /// <summary>Opt in to stock switch clicks at provider-local active tiles. Empty targets disable input.</summary>
    void SetButtonTargets(IReadOnlyList<SceneButtonTarget> targets);
    /// <summary>Consume a current exact-session click; use on the game thread, as with other virtual intents.</summary>
    bool TryTakeButtonPress(out SceneButtonPress? press);
    /// <summary>Rectangles accepting stock WireKite drag gestures. Empty targets disable input.</summary>
    void SetGestureTargets(IReadOnlyList<SceneGestureTarget> targets);
    /// <summary>Consumes begin/move/end/cancel input; intermediate movement may be coalesced.</summary>
    bool TryTakeGesture(out SceneGestureEvent? input);
}

/// <summary>Logical container owned by its provider. Explicit transfers use native inventory on the game thread.</summary>
public interface IPluginVirtualChest : IDisposable
{
    /// <summary>Gets the identifier of this virtual chest.</summary>
    VirtualChestId Id { get; }
    /// <summary>Gets the current chest contents and revision.</summary>
    SceneVirtualChestDefinition Definition { get; }
    /// <summary>Replaces the chest name and contents if its revision matches.</summary>
    bool TryReplace(long expectedRevision, string name, IReadOnlyList<ChestItemSnapshot> items);
    /// <summary>Consumes the next available request to open this chest.</summary>
    bool TryTakeOpenRequest(out SceneVirtualChestOpenRequest? request);
    /// <summary>Requires a current interaction and the native inventory revision. Invoke on the game thread (Tasks.Post).</summary>
    SceneVirtualChestTransferResult Transfer(SceneVirtualChestTransferRequest request);
    /// <summary>Opt an exact session into server-managed inventory until disconnect and present its stock chest GUI.</summary>
    bool TryPresentManagedGui(SceneVirtualChestOpenRequest open);
    /// <summary>Consumes a pending inventory transfer from the managed chest interface.</summary>
    bool TryTakeManagedGuiTransfer(out SceneVirtualChestGuiTransferIntent? intent);
    /// <summary>Attempts to commit a pending transfer from the managed chest interface.</summary>
    SceneVirtualChestTransferResult AcceptManagedGuiTransfer(SceneVirtualChestGuiTransferIntent intent);
    /// <summary>Rejects a pending transfer from the managed chest interface.</summary>
    bool RejectManagedGuiTransfer(SceneVirtualChestGuiTransferIntent intent);
    /// <summary>Attempts to close this chest's managed interface for the specified observer session.</summary>
    bool TryCloseManagedGui(SceneSessionObserver observer);
}

/// <summary>Scoped entity visibility lease. NPC/projectile IDs remain native slot identities.</summary>
public interface IPluginVisibilityLayer : IDisposable
{
    /// <summary>Gets the identifier of this entity visibility layer.</summary>
    VisibilityLayerId Id { get; }
    /// <summary>Replaces the sessions that may see entities assigned to this layer.</summary>
    void SetObservers(IEnumerable<SceneSessionObserver> observers);
    /// <summary>Assigns a current player session, replacing any existing layer assignment.</summary>
    bool AssignPlayer(SceneSessionObserver player);
    /// <summary>Assigns the current player session only if free or already in this layer.
    /// Returns false for a retired session, another layer's player or an unsupported host.</summary>
    bool TryAssignPlayerIfUnassigned(SceneSessionObserver player) => false;
    /// <summary>Removes the specified player session from the layer if present.</summary>
    bool RemovePlayer(SceneSessionObserver player);
    /// <summary>Assigns the NPC in the specified slot to the visibility layer.</summary>
    void AssignNpc(int slot);
    /// <summary>Assigns the projectile in the specified slot to the visibility layer.</summary>
    void AssignProjectile(int slot);
    /// <summary>Removes the NPC slot from this layer if present.</summary>
    bool RemoveNpc(int slot);
    /// <summary>Removes the projectile slot from this layer if present.</summary>
    bool RemoveProjectile(int slot);
}

internal static partial class VegaPluginRuntime
{
    // One tracked owner per plugin generation, not one tracked registration per temporary preview.
    private sealed partial class PluginFakeProvider(IPluginWorldContext context) : IPluginFakeProvider, IDisposable
    {
        private bool IsActive => context.IsActive;
        private VegaPluginRuntimeServices WorldServices => context.WorldServices;
        private readonly object sync = new();
        private readonly HashSet<OwnedLease> active = [];
        private bool tracked;
        private TileUiPanel[] panels = [];
        private bool panelPumpAttached;
        private int panelCursor;
        private bool disposed;

        public bool IsAvailable { get { lock (sync) return !disposed && WorldServices.Scenes is not null; } }
        public bool SupportsVirtualChests { get { lock (sync) return !disposed && WorldServices.Scenes?.SupportsVirtualChests == true; } }
        public bool SupportsVirtualChestTransfers { get { lock (sync) return !disposed && WorldServices.Scenes is IVirtualChestTransferAuthority && WorldServices.Inventory is IVirtualChestInventoryTransfer; } }
        public bool SupportsManagedVirtualChestGui { get { lock (sync) return !disposed && WorldServices.Scenes is IVirtualChestGuiAuthority && WorldServices.Inventory is IVirtualChestGuiHost; } }
        public bool SupportsManagedDisplayInteractions { get { lock (sync) return !disposed && WorldServices.Scenes is IManagedDisplayAuthority && WorldServices.Inventory is IManagedDisplayInventoryHost; } }
        public bool SupportsVirtualSigns { get { lock (sync) return !disposed && WorldServices.Scenes?.SupportsVirtualSigns == true; } }
        public bool SupportsVirtualSignEdits { get { lock (sync) return !disposed && WorldServices.Scenes?.SupportsVirtualSignEdits == true; } }
        public bool SupportsVirtualSignUi { get { lock (sync) return !disposed && WorldServices.Scenes?.SupportsVirtualSignUi == true; } }
        public bool SupportsVirtualItemFrames { get { lock (sync) return !disposed && WorldServices.Scenes?.SupportsVirtualItemFrames == true; } }
        public bool SupportsVirtualDisplays { get { lock (sync) return !disposed && WorldServices.Scenes?.SupportsVirtualDisplays == true; } }

        public IPluginTileProvider CreateGlobal(string name, SceneBounds bounds, SceneTileArea tiles, int layer = 0) =>
            Create(name, bounds, tiles, SceneObserverScope.Global, layer);

        public IPluginTileProvider CreatePersonal(string name, SceneBounds bounds, SceneTileArea tiles,
            IEnumerable<SceneSessionObserver> observers, int layer = 0, bool fillOutsideWithAir = false) =>
            Create(name, bounds, tiles, SceneObserverScope.PersonalSessions(observers), layer, fillOutsideWithAir);

        private IPluginTileProvider Create(string name, SceneBounds bounds, SceneTileArea tiles, SceneObserverScope scope, int layer,
            bool fillOutsideWithAir = false)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(tiles);
            lock (sync)
            {
                EnsureTracked();
                var current = WorldServices;
                var runtime = current.Scenes ?? throw new InvalidOperationException("FakeProvider tile capability is unavailable in this host.");
                ISceneLease lease = runtime.CreateScene(current.WorldId, name, Actor(context));
                try
                {
                    var definition = new SceneOverlayDefinition(default, name, bounds, layer, scope, tiles,
                        FillOutsideWithAir: fillOutsideWithAir);
                    var id = lease.AddOverlay(definition);
                    var provider = new TileProvider(this, lease, runtime, definition with { Id = id });
                    active.Add(provider);
                    return provider;
                }
                catch { lease.Dispose(); throw; }
            }
        }

        public IPluginVisibilityLayer CreateVisibilityLayer(string name, IEnumerable<SceneSessionObserver> observers)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            // Materialize external enumeration before entering the host/scene lock.
            var selected = observers.ToArray();
            lock (sync)
            {
                EnsureTracked();
                var current = WorldServices;
                var runtime = current.Visibility ?? throw new InvalidOperationException("FakeProvider visibility capability is unavailable in this host.");
                var lease = runtime.CreateSessionLayer(current.WorldId, name, Actor(context), selected);
                var layer = new VisibilityLayer(this, lease);
                active.Add(layer);
                return layer;
            }
        }

        public TileUiPanel ShowPersonalPanel(string name, int x, int y, TileUiLayout layout,
            IEnumerable<SceneSessionObserver> observers, int layer = 0)
        {
            ArgumentNullException.ThrowIfNull(layout);
            return BindPanel(layout, layout.CreatePersonal(this, name, x, y, observers, layer));
        }

        public TileUiPanel ShowGlobalPanel(string name, int x, int y, TileUiLayout layout, int layer = 0)
        {
            ArgumentNullException.ThrowIfNull(layout);
            return BindPanel(layout, layout.CreateGlobal(this, name, x, y, layer));
        }

        private TileUiPanel BindPanel(TileUiLayout layout, IPluginTileProvider provider)
        {
            var panel = layout.BindPanel(context.World.Current, context.Players, provider, RemovePanel);
            try
            {
                lock (sync)
                {
                    EnsureTracked();
                    if (panel.HasInput && !panelPumpAttached)
                    {
                        context.WorldEvents.OnTickCompleted(_ => DispatchPanels());
                        panelPumpAttached = true;
                    }
                    Volatile.Write(ref panels, [.. panels, panel]);
                }
                return panel;
            }
            catch { panel.Dispose(); throw; }
        }

        private void RemovePanel(TileUiPanel panel)
        {
            lock (sync) Volatile.Write(ref panels, panels.Where(candidate => !ReferenceEquals(candidate, panel)).ToArray());
        }

        // One bounded, round-robin pass per activation, independent of the number of registered controls.
        private void DispatchPanels()
        {
            TileUiPanel[] current = Volatile.Read(ref panels);
            if (current.Length == 0) return;
            int remaining = 32;
            for (int visited = 0; visited < Math.Min(current.Length, 32) && remaining > 0; visited++)
            {
                if ((uint)panelCursor >= (uint)current.Length) panelCursor = 0;
                remaining -= current[panelCursor++].Dispatch(Math.Min(4, remaining));
            }
        }
        private void EnsureTracked()
        {
            ObjectDisposedException.ThrowIf(disposed || !IsActive, this);
            if (tracked) return;
            // Track before creating any scene or layer. A concurrently disposed scope cannot leak one.
            context.Track(this);
            tracked = true;
        }

        public void Dispose()
        {
            TileUiPanel[] ownedPanels;
            OwnedLease[] owned;
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
                ownedPanels = panels;
                Volatile.Write(ref panels, []);
                owned = active.ToArray();
            }
            List<Exception>? failures = null;
            foreach (var panel in ownedPanels)
            {
                try { panel.Dispose(); }
                catch (Exception ex) { (failures ??= []).Add(ex); }
            }
            foreach (var lease in owned)
            {
                try { lease.Dispose(); }
                catch (Exception ex) { (failures ??= []).Add(ex); }
            }
            if (failures is not null) throw new AggregateException("FakeProvider cleanup failed.", failures);
        }
        private abstract class OwnedLease(PluginFakeProvider owner, IDisposable lease) : IDisposable
        {
            protected PluginFakeProvider Owner { get; } = owner;
            protected IDisposable Lease { get; } = lease;
            private bool disposed;
            protected T Read<T>(Func<T> action)
            {
                lock (Owner.sync)
                {
                    AssertAlive();
                    return action();
                }
            }
            protected void AssertAlive() => ObjectDisposedException.ThrowIf(disposed || Owner.disposed || !Owner.IsActive, this);
            protected void Mutate(Action action) => Read(() => { action(); return true; });
            public void Dispose()
            {
                lock (Owner.sync)
                {
                    if (disposed) return;
                    disposed = true;
                    Owner.active.Remove(this);
                    Lease.Dispose();
                }
            }
        }

        private sealed partial class TileProvider(PluginFakeProvider owner, ISceneLease lease, ISceneRuntime runtime, SceneOverlayDefinition initial)
            : OwnedLease(owner, lease), IPluginTileProvider
        {
            private SceneOverlayDefinition definition = initial;
            private readonly ISceneRuntime sceneRuntime = runtime;
            private ISceneLease Scene => (ISceneLease)Lease;
            public OverlayId Id => definition.Id;
            public SceneOverlayDefinition Definition => Read(() => definition);

            public void Move(int dx, int dy) => Update(current => current with
            {
                Bounds = current.Bounds with { X = checked(current.Bounds.X + dx), Y = checked(current.Bounds.Y + dy) }
            });
            public void Replace(SceneBounds bounds, SceneTileArea tiles) => Update(current => current with { Bounds = bounds, Tiles = tiles });
            public void SetLayer(int layer) => Update(current => current with { Order = layer });
            public void SetEnabled(bool enabled) => Update(current => current with { Enabled = enabled });
            public void SetFillOutsideWithAir(bool enabled) => Update(current => current with { FillOutsideWithAir = enabled });
            public void SetObservers(IEnumerable<SceneSessionObserver> observers)
            {
                var scope = SceneObserverScope.PersonalSessions(observers);
                Update(current => current.Observers.IsGlobal
                    ? throw new InvalidOperationException("A global provider cannot change into a personal provider.")
                    : current with { Observers = scope });
            }
            public void SetTop() => Mutate(() => Require(Scene.BringToFront(Id)));
            public void Draw() => Mutate(() => Require(Scene.Redraw(Id)));

            public IPluginVirtualChest CreateVirtualChest(int localX, int localY, string name = "Chest", IReadOnlyList<ChestItemSnapshot>? items = null) => Read(() =>
            {
                if (!sceneRuntime.SupportsVirtualChests) throw new NotSupportedException("Virtual chests are unavailable in this host.");
                var chest = new SceneVirtualChestDefinition(VirtualChestId.New(), localX, localY, name, 1, items ?? []);
                SetChests([.. definition.VirtualChests, chest]);
                return new VirtualChest(this, chest.Id);
            });

            private void SetChests(SceneVirtualChestDefinition[] chests)
            {
                var next = definition with { VirtualChests = chests.Length == 0 ? Array.Empty<SceneVirtualChestDefinition>() : Array.AsReadOnly(chests) };
                Require(Scene.UpdateOverlay(Id, next));
                definition = next;
            }

            private SceneVirtualChestDefinition ReadChest(VirtualChestId id) => Read(() =>
                definition.VirtualChests.FirstOrDefault(chest => chest.Id == id) ??
                    throw new ObjectDisposedException($"Virtual chest {id.Value}"));

            private bool ReplaceChest(VirtualChestId id, long expectedRevision, string name, IReadOnlyList<ChestItemSnapshot> items) => Read(() =>
            {
                var current = definition.VirtualChests.FirstOrDefault(chest => chest.Id == id);
                if (current is null || current.Revision != expectedRevision) return false;
                var next = new SceneVirtualChestDefinition(id, current.LocalX, current.LocalY, name, checked(current.Revision + 1), items);
                SetChests(definition.VirtualChests.Select(chest => chest.Id == id ? next : chest).ToArray());
                return true;
            });

            private void RemoveChest(VirtualChestId id) => Mutate(() =>
            {
                if (definition.VirtualChests.Any(chest => chest.Id == id))
                    SetChests(definition.VirtualChests.Where(chest => chest.Id != id).ToArray());
            });

            private (bool Found, SceneVirtualChestOpenRequest? Request) TakeChestOpen(VirtualChestId id)
            {
                lock (Owner.sync)
                {
                    AssertAlive();
                    var chests = definition.VirtualChests;
                    for (int i = 0; i < chests.Count; i++)
                        if (chests[i].Id == id)
                        {
                            bool found = sceneRuntime.TryTakeVirtualChestOpen(Scene.Id, Id, id, out var request);
                            return (found, request);
                        }
                    return (false, null);
                }
            }

            private sealed partial class VirtualChest(TileProvider provider, VirtualChestId id) : IPluginVirtualChest
            {
                private int disposed;
                public VirtualChestId Id => id;
                public SceneVirtualChestDefinition Definition { get { AssertOpen(); return provider.ReadChest(id); } }
                public bool TryReplace(long expectedRevision, string name, IReadOnlyList<ChestItemSnapshot> items)
                {
                    AssertOpen();
                    return provider.ReplaceChest(id, expectedRevision, name, items);
                }
                public bool TryTakeOpenRequest(out SceneVirtualChestOpenRequest? request)
                {
                    AssertOpen();
                    var result = provider.TakeChestOpen(id);
                    request = result.Request;
                    return result.Found;
                }
                public SceneVirtualChestTransferResult Transfer(SceneVirtualChestTransferRequest request)
                {
                    AssertOpen();
                    return provider.TransferChest(id, request);
                }
                public void Dispose()
                {
                    if (Interlocked.Exchange(ref disposed, 1) != 0) return;
                    try { provider.RemoveChest(id); }
                    catch (ObjectDisposedException) { /* The owning provider was already removed. */ }
                }
                private void AssertOpen() => ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            }

            private SceneVirtualChestTransferResult TransferChest(VirtualChestId id, SceneVirtualChestTransferRequest request) => Read(() =>
            {
                if (request.Open.Chest.SceneId != Scene.Id || request.Open.Chest.OverlayId != Id ||
                    request.Open.Chest.Definition?.Id != id || !definition.VirtualChests.Any(chest => chest.Id == id))
                    return new SceneVirtualChestTransferResult(VirtualChestTransferStatus.StaleInteraction);
                if (Owner.WorldServices.Inventory is not IVirtualChestInventoryTransfer transfer)
                    return new SceneVirtualChestTransferResult(VirtualChestTransferStatus.Unavailable);
                var result = transfer.TransferVirtualChest(sceneRuntime, request);
                ApplyCommittedChestResult(id, result);
                return result;
            });

            private void ApplyCommittedChestResult(VirtualChestId id, SceneVirtualChestTransferResult result)
            {
                if (result.Status == VirtualChestTransferStatus.Applied && result.Chest is { } updated)
                {
                    // The runtime already published this revision as part of the native transaction.
                    var chests = definition.VirtualChests.Select(chest => chest.Id == id ? updated : chest).ToArray();
                    definition = definition with { VirtualChests = Array.AsReadOnly(chests) };
                }
            }

            private void Update(Func<SceneOverlayDefinition, SceneOverlayDefinition> edit) => Mutate(() =>
            {
                var next = edit(definition);
                if (next == definition) return;
                Require(Scene.UpdateOverlay(Id, next));
                definition = next;
            });
            private static void Require(bool success)
            {
                if (!success) throw new InvalidOperationException("The provider overlay no longer exists.");
            }
        }

        private sealed class VisibilityLayer(PluginFakeProvider owner, IVisibilityLayerLease lease)
            : OwnedLease(owner, lease), IPluginVisibilityLayer
        {
            private IVisibilityLayerLease Layer => (IVisibilityLayerLease)Lease;
            public VisibilityLayerId Id => Layer.Id;
            public void SetObservers(IEnumerable<SceneSessionObserver> observers)
            {
                var selected = observers.ToArray();
                Mutate(() => Layer.SetSessionObservers(selected));
            }
            public bool AssignPlayer(SceneSessionObserver player) => Read(() => Layer.AssignPlayerSession(player));
            public bool TryAssignPlayerIfUnassigned(SceneSessionObserver player) => Read(() => Layer.TryAssignPlayerIfUnassigned(player));
            public bool RemovePlayer(SceneSessionObserver player) => Read(() => Layer.RemovePlayerSession(player));
            public void AssignNpc(int slot) => Mutate(() => Layer.Assign(new SceneEntity(SceneEntityKind.Npc, slot)));
            public void AssignProjectile(int slot) => Mutate(() => Layer.Assign(new SceneEntity(SceneEntityKind.Projectile, slot)));
            public bool RemoveNpc(int slot) => Read(() => Layer.Remove(new SceneEntity(SceneEntityKind.Npc, slot)));
            public bool RemoveProjectile(int slot) => Read(() => Layer.Remove(new SceneEntity(SceneEntityKind.Projectile, slot)));
        }
    }
}
