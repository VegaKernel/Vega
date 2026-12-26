# Plugin world-edit SDK

Read `World.Materials` after world readiness. Test `IsAvailable` before use. `Tiles` and `Walls` are indexed by numeric type. `Items` is a filtered list of placement and paint items. Use symbolic names for persistent rules and localized display names for output.

For one atomic edit, pass a section-local list of up to 1,024 `WorldTilePlacement` values to `ReplaceSectionAsync`. Each center must be empty in the proposed image and have a one-cell border inside it. The receipt includes native frames. Use a fresh receipt from `ReverseSectionAsync` for each subsequent undo or redo.

```csharp
var area = await World.Tiles.CaptureSectionAsync(bounds, token);
if (area is null) return;
var result = await World.Tiles.ReplaceSectionAsync(player.Snapshot, area, area.Image, token,
    placements: [new(1, 1, platformType), new(2, 1, platformType)]);
if (result.Status != WorldTileMutationStatus.Applied) return;
```

Use `ReplaceSectionAsServerAsync` only for an authorized console or plugin operation. A missing player session must terminate a player command. `RepairObjectsAsync` checks the complete footprint in at most 16,384 cells. It can register missing objects or remove empty orphan registrations. Busy, nonempty, ambiguous and partial objects are protected. `RepairObjectsAsServerAsync` has the same data checks under server authority. `World.Schematics.ImportWorldEditAsync` converts supported version 3 and 4 WorldEdit clipboards to portable schematic bytes.

`World.Tiles.PlaceStyledTileAsync(editor, observed3x3, tileType, style)` covers the three
frame-important types used by WorldEdit's `BlockPlaceID`: platforms, vines and minecart
tracks. Capture a 3×3 area centered on an empty cell. The server checks the editor's
session and building rights for all nine cells, compares the original snapshot and
calls native placement with framing on the world thread. Positive styles must match
a native placement item. Ordinary dirt, grass, jungle grass, mud, stone, vines,
platforms and tracks are supported as active neighbors. The operation declines unsafe
framing around furniture, falling blocks or a tile that would need to break.
Check the returned result and use its receipt with the normal tile undo path.

### Live clipboard with chests, signs and tile entities

`CaptureSectionAsync` captures a rectangle of up to 65,536 tiles and up to 4 MiB of encoded registrations. It returns a detached image with object coordinates relative to the selection. Include the whole footprint of every registered object in the selection. An incomplete footprint, orphaned registration or training dummy tied to a live NPC makes capture unavailable. After a verified edit, sections without objects send only changed chunks to clients observing them. A registration change can affect an object without changing its tiles, so sections with objects retain full synchronization.

```csharp
var tiles = context.World.Tiles;
var source = await tiles.CaptureSectionAsync(selection, token);
var destination = await tiles.CaptureSectionAsync(target, token);
if (source is null || destination is null) return;
var edit = await tiles.ReplaceSectionAsync(editor, destination, source.Image, token);
if (edit.Status == WorldTileMutationStatus.Applied)
{
    // Retain these snapshots in the editor's bounded history.
    var undo = await tiles.ReplaceSectionAsync(editor, edit.After!, edit.Before!.Image, token);
}
```

The editor must be online in the target world. Vega checks global and spawn protection, the highest-priority region at each affected coordinate and plugin tile policies on the world thread. The tile policy receives one rectangle with action `WorldEdit`. Pasting requires matching dimensions, revision, world instance and expected tile and registration contents. A chest open in another player's UI or an occupied entity prevents the edit. Native registry slots are allocated in the destination. Failure restores the previous objects and tiles before observer synchronization. A committed result with `world.sections.broadcast_failed` requires refreshing the observer view. Capture a fresh destination after reloading a world. For cutting, replace the source with an empty tile area of matching dimensions and an empty registration list.

### Full schematic copy and paste with NPCs

```csharp
var copy = await context.World.Schematics.CaptureAsync(selection, token);
if (copy.Status == WorldSchematicCaptureStatus.Captured)
{
    var paste = await context.World.Schematics.PlaceAsync(editor, copy.Data, target.X, target.Y, token);
    if (paste.Status == WorldSchematicPlacementStatus.Applied)
    {
        // paste.NpcsPlaced counts the newly created native NPCs.
        // paste.Error can describe a client notification failure after commit.
    }
}
```

Full paste is available in the primary world and sandboxes. The editor overload
shares the world-section authorization policy and checks the destination before
creating native objects. The destination must be free of overlapping registered
objects; ordinary terrain and overlapping NPCs/dropped items can be replaced.
Failed placement restores the original displaced entities. Unlike the static
section API, the portable schematic includes NPCs and dropped items, and full paste
does not return an undo receipt. See [schematics](schematics.md).

The SDK supports bounded real tile edits for WorldEdit-style plugins without replacing `Main.tile` or retaining native objects. Prepare selection transforms from detached snapshots on a background worker; apply once on the world thread with an exact optimistic compare-and-replace.

```csharp
using Vega.Contracts.Scenes;

var tiles = context.World.Tiles;
var before = await tiles.CaptureAsync(new SceneBounds(100, 120, 20, 20), token);
if (before is null) return;

// Compute the desired image outside the world thread if it is expensive.
var replacement = SceneTileArea.Fill(before.Bounds.Width, before.Bounds.Height,
    new SceneTile(1, Flags: SceneTileFlags.Active));
var edit = await tiles.ReplaceAsync(before, replacement, token);
if (!edit.IsSuccess) return; // refresh the selection rather than forcing an edit

// Keep successful receipts in the plugin's own bounded per-user history.
var undo = await tiles.UndoAsync(edit, token);
if (undo.IsSuccess)
{
    // The undo is itself a regular committed edit; inverting it performs redo.
    var redo = await tiles.UndoAsync(undo, token);
}
```

`ReplaceAsync` compares the selection's **exact tile contents**, observed revision, current world and loaded-world instance in the same game-thread operation before writing. The revision and instance ID are opaque. A matching hash/revision is not sufficient to override the exact image. If another edit happened in the selection, the operation returns `RevisionConflict` with the current snapshot without changing any tile; if an old revision has expired or the world has reloaded, capture again. Undo/redo use the same operation, so they cannot force an overwrite of another observed edit.

Every successful result includes `Before` and `After`. Receipts are deliberately not retained in Vega automatically: plugins choose their own history length and persistence. They are valid only for the currently loaded world instance and can expire after selection-cache eviction (4096 remembered shapes). The bounded cache stores only fingerprints/revision metadata, not historical tile images. A new world reload or grid replacement invalidates old receipts; do not serialize native revision tokens for use across a process restart.

The operation supports at most `WorldTileOperationLimits.MaximumTiles` tiles in one rectangle. The world thread validates tile encoding before applying changes, writes changed tiles, then verifies the resulting image. A native application error attempts rollback before any tile broadcasts; if a native provider refuses to restore the image, the operation reports a consistency failure instead of falsely claiming success. Native synchronization uses bounded tile-square chunks. If synchronization throws after a committed edit, success remains authoritative and `ErrorCode` is `world.tiles.broadcast_failed` (the caller should arrange a fresh view rather than blindly reapplying the edit).

Each transaction covers one area. For a durable journal, subscribe to `World.Tiles.Events.OnPlayerTileChangesCommitted` and retain the event's world context, `WorldFileId` and detached changes. Timestamp the entry and resolve the authenticated account against the event's exact session while handling the callback. Queue database writes on a worker.

### Porting the TShock History plugin

| History feature | Vega support |
| --- | --- |
| Inspection by hit | Register the original aliases and permissions. Use `World.Tiles.Events.SelectNextTile(player, callback)`: the host binds the selection to the exact session, intercepts one validated single-cell build click and refreshes the predicted cell. Built-in protections run first. |
| Action labels | `Intent.Details` identifies the exact native action, including chest/dresser variants, paint target, color, coating, placement style and wiring tool flags when applicable. `Changes` describes the cells that actually changed. |
| Mass wiring | Normal observation includes a small margin. When the padded area exceeds 4,096 cells, a mass-wire action uses its inclusive requested rectangle up to 16,384 cells. A larger request produces no committed observation. Frame and simulation effects outside the sampled bounds require their own observation. |
| Falling blocks | `World.Tiles.Events.OnFallingBlockLanded` reports the server-observed landing and an optional changed support cell. `SourceInteraction` is available when the game allocated that projectile during an observed accepted player interaction and the source session still matches. Keep unknown sources unattributed. |
| Objects | `ObjectChanges` contains the footprint and native registration before and after. This includes changes to registration alone, for example a sign text edit. Persist the whole `WorldObjectEdit` including its opaque registration. `ObjectCaptureComplete` reports whether all encountered footprints and registrations fit the observation. Treat an incomplete observation as partial history. |
| MySQL/PostgreSQL archives | The environment snapshot exposes the legacy numeric `NativeWorldId` and persistent `FileIdentity` together. Map the archive to the intended file and world context and verify account identities during import. History's original binary blobs require decoding with the tile metadata of the source Terraria version. New object journal payloads carry the native content version. |

For ordinary cells store a `WorldTileJournalEdit` with the event's world, file GUID, observed bounds and changes outside object footprints. A transaction can contain up to 16,384 cells. For undo, replay entries in reverse order. For redo, replay in forward order. A changed cell, a different world file or an object currently in use can produce a conflict. Record each result before deleting any journal entry. Independent cell batches and object footprints commit separately.

```csharp
var cellResult = await context.World.Tiles.ReplayTilesAsync(savedCells, undo: true, token);
var objectResult = await context.World.Tiles.ReplayObjectAsync(savedObject, undo: true, token);
```

Both calls validate current native state on the world thread. Cell replay preserves intervening edits outside its change list. Object replay compares the registered contents and footprint together and refreshes clients with the affected area. Use the same saved record with `undo: false` for redo. The History plugin owns its commands, indexed queries, migration and durable storage.
