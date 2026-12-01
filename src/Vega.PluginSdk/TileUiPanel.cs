using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

/// <summary>Lease-scoped drag input with provider-local coordinates and the exact observing session.</summary>
/// <param name="Player">The exact originating session.</param>
/// <param name="Input">Gesture observed by the host.</param>
/// <param name="LocalOrigin">Tile where this gesture began, relative to the provider.</param>
/// <param name="LocalPosition">Current tile relative to the provider.</param>
public sealed record TileUiDragEvent(PluginPlayer Player, SceneGestureEvent Input, WorldTilePosition LocalOrigin, WorldTilePosition LocalPosition)
{
    /// <summary>Gets the player session that originated the drag.</summary>
    public SceneSessionObserver Observer => Input.Observer;
    /// <summary>Gets the current phase of the drag gesture.</summary>
    public SceneGesturePhase Phase => Input.Phase;
    /// <summary>Gets the identifier shared by events from this drag.</summary>
    public Guid GestureId => Input.GestureId;
    /// <summary>Gets the signed horizontal displacement from the drag origin in tiles.</summary>
    public int DeltaX => LocalPosition.X - LocalOrigin.X;
    /// <summary>Gets the signed vertical displacement from the drag origin in tiles.</summary>
    public int DeltaY => LocalPosition.Y - LocalOrigin.Y;
}

/// <summary>
/// A bound widget layout. Input is dispatched automatically on the guarded game thread; there is
/// no additional scheduler, native hook or provider authority. Creation transfers ownership to the plugin scope.
/// </summary>
public sealed class TileUiPanel : IDisposable
{
    private readonly object sync = new();
    private readonly WorldId world;
    private readonly IPluginPlayers players;
    private readonly Action<TileUiPanel> onDispose;
    private TileUiLayout? layout;
    private readonly SceneButtonTarget[] buttons;
    private readonly SceneGestureTarget[] gestures;
    private readonly Dictionary<string, Action<PluginPlayer>> buttonHandlers;
    private readonly Dictionary<string, Action<TileUiDragEvent>> dragHandlers;
    private bool disposed;
    private bool dispatching;
    private bool preferDrag;

    internal TileUiPanel(TileUiLayout layout, IPluginTileProvider provider, WorldId world, IPluginPlayers players, Action<TileUiPanel> onDispose, SceneButtonTarget[] buttons, SceneGestureTarget[] gestures,
        Dictionary<string, Action<PluginPlayer>> buttonHandlers, Dictionary<string, Action<TileUiDragEvent>> dragHandlers)
    {
        this.world = world;
        this.players = players;
        this.onDispose = onDispose;
        this.layout = layout;
        Provider = provider;
        this.buttons = buttons;
        this.gestures = gestures;
        this.buttonHandlers = buttonHandlers;
        this.dragHandlers = dragHandlers;
    }

    internal bool HasInput => buttons.Length != 0 || gestures.Length != 0;

    /// <summary>Gets the underlying tile provider owned by this panel.</summary>
    public IPluginTileProvider Provider { get; }

    /// <summary>Redraw the original mutable canvas without resetting control registrations or active gestures.</summary>
    public void Redraw()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!layout!.HasControlGeometry(buttons, gestures))
                throw new InvalidOperationException("Control geometry changed; create a new panel for a different control layout.");
            layout.Redraw(Provider);
        }
    }

    /// <summary>
    /// Consume at most maxEvents current host-validated inputs. Button and drag lanes are alternated.
    /// Exceptions from widget callbacks propagate to the caller's existing plugin execution guard.
    /// </summary>
    internal int Dispatch(int maxEvents = 32)
    {
        if (maxEvents is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(maxEvents));
        lock (sync) return DispatchLocked(maxEvents);
    }

    private int DispatchLocked(int maxEvents)
    {
        if (disposed || dispatching || !HasInput) return 0;
        dispatching = true;
        int consumed = 0;
        try
        {
            while (!disposed && consumed < maxEvents)
            {
                if (preferDrag ? !(DispatchDrag() || DispatchButton()) : !(DispatchButton() || DispatchDrag())) break;
                consumed++;
            }
            return consumed;
        }
        finally { dispatching = false; }
    }

    private bool DispatchButton()
    {
        SceneButtonPress? press;
        try { if (!Provider.TryTakeButtonPress(out press) || press is null) return false; }
        catch (ObjectDisposedException) { Dispose(); return false; }
        preferDrag = true;
        if (buttonHandlers.TryGetValue(press.Target.Key, out var onClick) &&
            players.TryGetSession(press.Observer.Player, press.Observer.Session, world, out var player)) onClick(player);
        return true;
    }

    private bool DispatchDrag()
    {
        SceneGestureEvent? gesture;
        try { if (!Provider.TryTakeGesture(out gesture) || gesture is null) return false; }
        catch (ObjectDisposedException) { Dispose(); return false; }
        preferDrag = false;
        if (dragHandlers.TryGetValue(gesture.Target.Key, out var onDrag) &&
            players.TryGetSession(gesture.Observer.Player, gesture.Observer.Session, world, out var player))
        {
            var bounds = Provider.Definition.Bounds;
            onDrag(new(player, gesture, new(gesture.Origin.X - bounds.X, gesture.Origin.Y - bounds.Y),
                new(gesture.Position.X - bounds.X, gesture.Position.Y - bounds.Y)));
        }
        return true;
    }

    /// <summary>Releases the panel's provider and its input registrations.</summary>
    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            layout = null;
            buttonHandlers.Clear();
            dragHandlers.Clear();
            try { Provider.Dispose(); }
            finally { onDispose(this); }
        }
    }
}