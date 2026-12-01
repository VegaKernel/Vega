# Virtual TUI gestures

Vega FakeProvider exposes provider-local rectangles for stock WireKite inputs.
The host observes accepted native projectile updates from the exact session
while that player is holding the native tool. No plugin receives packet access.

A widget layout is a mutable tile canvas. Show it through the FakeProvider
capability; the host attaches callbacks on the game thread automatically.

```csharp
var layout = new TileUiLayout(12, 6)
    .Label(new(0, 0, 10, 2), "READY")
    .Button("confirm", 10, 4, player => player.SendMessage("Confirmed!"));

var panel = World.FakeProvider.ShowPersonalPanel("dialog", x, y, layout, player);
```

Use `ShowGlobalPanel` for a global overlay, or supply exact observer sessions
for a group. A button uses a stock switch by default; pass a custom active
switch tile only when needed. Button handlers receive a `PluginPlayer`.

## Reusable controls

Containers use local coordinates and enforce their rectangle. Controls retain
provider-wide stable keys, but all share one tile provider.

```csharp
var layout = new TileUiLayout(16, 8, background);
TileUiPanel? panel = null;
layout.Container(new(1, 1, 14, 6), ui => ui
    .Label(new(0, 0, 10, 2), "READY", background: background)
    .Button("confirm", 12, 1, player => player.SendMessage("Confirmed"))
    .Drag("slider", new(0, 3, 12, 2), drag =>
    {
        if (drag.Phase == SceneGesturePhase.Move)
        {
            int offset = Math.Clamp(drag.DeltaX + 5, 0, 11);
            layout.Paint(new(1, 5, 12, 1), background)
                .Paint(new(1 + offset, 5, 1, 1), selectedTile);
            panel!.Redraw();
        }
        if (drag.Phase == SceneGesturePhase.End)
            drag.Player.SendMessage($"Committed {drag.DeltaX}");
        // Cancel should discard that gesture's transient preview.
    }));
panel = World.FakeProvider.ShowPersonalPanel("dialog", x, y, layout, player);
```

`Label` paints 2×2 native alphabet statue frames (`A–Z`, `0–9`, spaces and line
breaks, case-insensitive) with left/center/right alignment, paint color and a
caller-chosen background. It rejects unsupported characters and non-fitting text
before changing tiles. It is not a Unicode font renderer. Redraw replaces the
label rectangle so shorter texts remove previous characters.

The panel is automatically owned by the plugin activation. A single guarded
world-tick subscription is attached lazily for interactive panels, not a timer
per panel. Each tick inspects at most 32 panels and dispatches at most 32 inputs,
with a maximum of four inputs per visited panel. The cursor rotates across
panels; button and drag lanes alternate within each panel. The dispatch loop
performs no per-tick snapshot allocation. Manual disposal removes the panel and
its callbacks. Unload detaches the subscription and retires all providers.
Callback faults use the existing plugin fault boundary. No explicit call to a
dispatch method is necessary. Use the raw provider's input targets and polling
only for advanced custom interaction handling.

`Redraw()` checks that input geometry still matches the initial layout; it can
change pixels and label text without resetting active gestures. Create a new
panel to change control geometry. Do not mix direct `SetButtonTargets` or
`SetGestureTargets` calls with a managed panel. Keep mutable per-player preview
state keyed by the exact `SceneSessionObserver` (or use one personal panel per
session); a provider may be observed by multiple sessions. This is a reusable
rectangular widget layer, not an implementation of every legacy TUI widget
(scrolling, item tags, animations, localization and full font support remain
application-level work).

```csharp
if (plugin.World.FakeProvider.SupportsVirtualGestures)
    provider.SetGestureTargets([new SceneGestureTarget("drag-handle", new(0, 0, 4, 3))]);

// Poll from a plugin-owned game-thread task, like the existing virtual buttons.
while (provider.TryTakeGesture(out var gesture))
{
    if (gesture!.Phase == SceneGesturePhase.Move)
    {
        int dx = gesture.Position.X - gesture.Origin.X;
        int dy = gesture.Position.Y - gesture.Origin.Y;
        // Update the widget preview within a fixed provider canvas.
    }
    // Commit only End; Cancel is terminal and must clear any preview.
}
```

For a movable clipboard preview, opt into outside capture with
`layout.Drag("move", bounds, onDrag, captureOutside: true)` or a
`SceneGestureTarget` with `CaptureOutside: true`. The drag starts on that
target. Moves and release may leave the overlay while in the player's reach.
Use the terminal event's world coordinates to move the preview. Moving or
hiding the source retires pending UI input and consumes its outstanding wire release.

Each provider registers up to 256 nonoverlapping, uniquely keyed rectangles.
By default the input must remain within the same registered target, in reach and visible
to the exact session. Begin, latest Move and terminal End/Cancel are bounded per
session; intermediate movement is coalesced, not a guaranteed input history.
Idle input expires after five seconds; a capture lasts at most twenty seconds.
Release is consumed only by the host and does not execute canonical wiring.
Ordinary native wiring outside visible overlays remains unchanged. Multi-cell
wiring intersecting an overlay is conservatively rejected, even without a
gesture target, to avoid changing canonical tiles behind virtual UI.

Moving, hiding, replacing the input geometry, removing a provider or ending a
session invalidates its old input. A redraw with unchanged provider geometry can
update the widget preview while a gesture is active. Disposed/covered targets
do not deliver stale terminal actions. Plugins should clear preview state when
the provider is replaced or disabled.

This is a stock-client input layer, not a complete port of the old TUI widget
library or its control-permission/wire-color semantics. The native tool remains
the normal vanilla tool; no modified client is required. Real client timing is
not verified by the unit tests (they exercise the typed host capture and release
boundaries). The shared SDK virtual buttons, managed chests and signs remain
available for widgets that do not use drag interactions.
