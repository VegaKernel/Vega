# First Vega plugin

See the [post-RC23 TShock port review](ru/plugin-portability-after-rc23.md) for the tested package and remaining gaps. The new calls described there require a build after RC23. Rebuild assemblies that directly use `ChatDelivery`, which is now a readonly record struct.

## Command permissions

Declare the required permission when registering a command. For a subcommand or an optional action, use `cmd.HasPermission(...)`. A linked Telegram account uses its verified group even when the player is offline. In this example, listing names requires an extra permission.

```csharp
Commands.Register("roster", "roster.count", cmd =>
{
    if (cmd.Arguments.Count == 0) return cmd.Reply($"Online: {Players.Snapshots.Count}");
    if (cmd.Arguments is not ["names"]) return cmd.Usage();
    if (!cmd.HasPermission("roster.names")) return cmd.Error("Access denied.");
    return cmd.Reply(string.Join(", ", Players.Snapshots.Select(p => p.Name)));
}, syntax: "roster [names]");
```

Use `cmd.IsServer` for server-only actions. Both the console and an external account have a null `cmd.Player`. Use `cmd.Player` when the action needs an in-game session, such as teleporting the caller. `player.HasPermission(...)` checks that specific authenticated player.

## Finding a player

Use `Players.FindByNameOrSlot(query)` for an online target in the same world. Reject ambiguous results. An ordinary number can match both a slot and a name prefix. Use `tsi:7` for slot 7 only or `tsn:Alice` for an exact name.

In `Chat.OnPublicChatAccepted`, resolve the speaker and each member of `Recipients` by session. Call `viewer.ShowCombatText(text, speaker, color)` to show one line above the speaker for that viewer only. Use `ShowCombatTextAsync` to observe delivery status. The host checks both sessions and visibility at delivery. See the opt-in [ChatAboveHeads example](../samples/Vega.PluginSamples/UsabilityPlugin.cs).

An ordinary plugin needs one NuGet package, one base class and no knowledge of Terraria, TerrariaRuntime, packet buffers, worker lanes or collectible load contexts.

For typed cross-plugin endpoints, authorized services, provider-neutral economy and durable SQLite/MySQL/PostgreSQL documents, see [Services and persistent data](plugin-services-data.md). A runnable read-only [economy provider and consumer sample](../samples/Vega.EconomyProviderSample/README.md) demonstrates the access boundary.
For extending the authenticated loopback operator API without a separate HTTP server, see [Plugin REST operations](plugin-rest.md).

For account lifecycle and delegated group assignments see [Identity](plugin-identity-sdk.md). Region APIs, committed bounded player tile-cell differences and exact tile editing/undo are documented in [Region SDK](plugin-region-sdk.md) and [World editing](plugin-world-edit-sdk.md). `World.Events.OnHardmodeChanged` observes the before/after native hardmode flag after a tick; loading an already-hardmode world establishes a baseline rather than firing a new progression event.

## Inbound packet rates

Use [inbound packet rules](#filtering-one-inbound-message-id) in `Configure` to drop excess movement frames per connection. Read both counters with `Packets.Read(new ConnectionId(slot), packetId)` from `Vega.Contracts.Networking`. An idle window reads zero, a closed slot returns null, and reconnecting starts fresh.

## Operator windows

Register a page during plugin startup. Its title appears under **Details**. Call `SetText` from any thread when the data changes, with one filterable row per line.

```csharp
var page = plugin.Windows.Register("round", "Round",
    new Vega.Contracts.Operations.OperatorPageCommand("Status", "arena status"));
page.SetText("Round 1\nPlayers in arena: 4");
```

Buttons are optional. Clicking one executes its command as the server console. Unloading the plugin removes its menu entries and closes its active page.

## Create and build

From a Vega checkout, install the maintained template and create a project:

```powershell
$sdkVersion = "1.0.0-dev.$([DateTime]::UtcNow.Ticks)"
dotnet pack packaging/Vega.Package/Vega.Package.csproj -c Release -p:PackageVersion=$sdkVersion -o artifacts/plugin-feed
dotnet new install ./templates/vega-plugin
dotnet new vegaplugin --name MyPlugin --sdkVersion $sdkVersion
dotnet restore MyPlugin/MyPlugin.csproj "-p:RestoreAdditionalProjectSources=$PWD/artifacts/plugin-feed"
dotnet build MyPlugin/MyPlugin.csproj --configuration Release --no-restore
```

Copy only `MyPlugin.dll` to the server's top-level `ServerPlugins/` directory. Set `enabled` to `true` in `config/modules.json` and restart the server to apply this setting. The loader then activates plugins at startup and watches the directory for changes.

### SDK compatibility declaration

Declare the required API version directly on the concrete plugin class using the attribute from `Vega.PluginSdk`.

```csharp
using Vega.PluginSdk;

[ApiVersion(1, 0)]
public sealed class MyPlugin : VegaPlugin
{
    // ...
}
```

Every dynamic plugin must declare API 1.0. An absent declaration or any other major/minor pair is rejected before the constructor and before retirement of the active plugin. Keep the plugin descriptor version independent. Use the exact NuGet package supplied with the server release and pass its version to the template with `--sdkVersion`.

## Golden path

Derive one public type from `VegaPlugin`, declare its descriptor and override `Configure`:

```csharp
[ApiVersion(1, 0)]
public sealed class HelloPlugin : VegaPlugin
{
    public override VegaModuleDescriptor Descriptor { get; } =
        new("MyPlugin", "1.0.0", ["Vega.PluginSdk"]);

    protected override void Configure()
    {
        Commands.Register("hello", "myplugin.hello",
            command => command.Success($"Hello, {command.Principal.Name}!"), aliases: ["hi"]);
        Players.OnEnteredWorld(player => player.SendMessage("Hello from MyPlugin!"));
        Log.Info("MyPlugin configured.");
    }
}
```

The fixed context exposes these discoverable facets:

- `Commands` registers typed handlers and synchronous or asynchronous delegates. Use `cmd.HasPermission(...)` for additional checks and `cmd.Reply`, `cmd.Success`, `cmd.Error` or `cmd.Usage()` for standard responses.
- `Players` provides immutable online snapshots, lookup, messaging, kick/teleport operations, session lifecycle hooks and optimistic inventory access.
- `World` exposes the active world through immutable environment, tile, chest and NPC snapshots plus plugin-owned scenes;
- `World.Events`, `World.Tiles.Events`, `World.Npcs.Events`, `World.Regions.Events` and `Players.Events` group gameplay notifications and restrictive policies;
- `Authentication`, `Chat` and `Commands.Events` observe exact authentication tenures, accepted ordinary public chat and completed authorized commands, including deny/transform policies, without obtaining credentials or command arguments;
- `Identity` provides minimal account identity, group snapshots, effective permission queries, committed changes and explicitly delegated group assignments;
- `Services`, `Data`, `Rest`, `Cluster` and `NpcEconomy` provide isolated typed service calls, durable documents, authenticated operator routes, peer notifications and NPC wallet providers, respectively; `Economy` binds generic financial providers independently of NPC shops;
- `Statistics.ReadPlaytimeAsync(player)` reads authenticated entered-world playtime for the exact current player; unavailable or replaced sessions cannot expose another account's data;
- `Warps` reads public navigation points in the hosted persistent world, not hidden warps or other worlds;
- `Tasks` posts to the game thread, schedules repeating game-thread work and runs async I/O with a game-thread apply callback;
- `Resources` owns explicitly transferred disposable or asynchronous resources and cleanup actions for this activation;
- `Configuration` owns typed, validated and reloadable operator settings under `config/plugins/<plugin-name>/`;
- `Storage` stores arbitrary plugin-owned JSON beneath `data/plugins/<plugin-name>/`;
- `Log` writes structured records under the plugin's own source name;
- `Sandboxes` discovers managed worlds and, on the control-plane process, exposes sandbox lifecycle operations;
- `Debug` is a separately gated process-internal diagnostic surface for explicitly trusted tooling plugins.

Open a typed collection using `Data.Collection<T>(name)`, then call `ReadAsync`, `ListAsync`, `TrySetAsync` or `TryDeleteAsync` on the collection. Multi-document operations still use `CommitAsync`. The activation owns its serializer and no source-generated metadata is required. These helpers do not create a second task scheduler or command registry.

The host owns every command, event subscription, repeating task and async operation created through these facets. Command tokens include activation cancellation. Unload closes admission and drains callbacks and work, invokes OnStoppingAsync (local synchronous Storage/config saves remain available), then releases registrations and resources before disposing the plugin and collectible context. Do not start new gameplay or background work during OnStoppingAsync. Ordinary plugins do not keep registration leases or reverse-registration lists.

`Players.OnEnteredWorld` emits the native game-thread world-entry snapshot with its exact session ID.
`Players.OnClosing` runs on the game thread before Vega retires the session.
The network worker may already have cleared or reassigned the slot. Identify the
old player by `SessionId`. Vega captures the retiring SSC character internally.
`OnLeft` signals session removal. Neither event can cancel a disconnect. The host
isolates callback errors and detaches handlers when the plugin unloads.

`Players.TryGetConnectionSummary(observedPlayer, out summary)` returns a detached,
non-sensitive summary only when its world and session ID still match; it includes
the client-reported platform, connection timestamp and optional login phase, not
endpoints, UUID, platform account names or credentials. `summary.ConnectionAge(now)`
is wall-clock connection age, not authenticated or active game time.
`Players.SnapshotPlatformCounts(worldId)` returns read-only online counts per
reported platform, including `Unknown`. Neither API attests the device or OS.

For IP-based moderation, `player.GetIpAddress()` reads the **current** effective
address of that exact session, without the port. It works independently of
GeoIP databases, normalizes IPv4-mapped IPv6 to IPv4, uses forwarded addresses
only from trusted forwarders, and returns null for an unavailable address,
stale session, different world or retired activation. This is sensitive
metadata for trusted server plugins; do not expose it in chat or logs without
appropriate authorization. An IP is not a unique player identity.

```csharp
string? ip = player.GetIpAddress();
```

GeoIP uses the same locally configured country and ASN databases as `/ui`:

```csharp
var metadata = player.GetGeoIp();           // current effective IP of this exact session
var country = metadata?.CountryCode;
var provider = GeoIp.Lookup("81.2.69.160"); // explicit IPv4/IPv6 literal
```

`GeoIp.IsAvailable` indicates that at least one database is available to this
activation. `IpMetadata` has `Country`, `CountryCode`, `Continent`, `Asn` and
`Organization`; any field may be null. A lookup returns null when the address
is invalid, data is absent or the activation has retired. Player lookup also
returns null for a stale session or world and uses the validated forwarded
address where applicable. It is a synchronous local MMDB lookup, not a DNS or
HTTP request; it does not open another database or expose an IP address in its
result. Avoid repeated lookups per packet or tick. Plugins displaying metadata
to players should enforce their own command permissions just as `/ui` does.

A `PluginPlayer` provides native session-bound actions: `HealAsync`, `BuffAsync`,
`KillAsync`, `SlapAsync`, `RespawnAsync`, `GiveAsync`, `TeleportAsync` and
`KickAsync`. Every operation checks the exact session and owning activation.
Use `player.Snapshot` for immutable state and advanced edit receipts, or
`player.Refresh()` to request a new observation of the same connection.
`Players.Snapshots` is the allocation-free directory view for bulk read-only jobs.
Use `player.CaptureInventoryAsync()` to inspect the 59 main slots. Use
`player.ReplaceInventorySlotsAsync(expected, changes)` for one atomic batch or
`player.ReplaceInventorySlotAsync(expected, replacement)` for a single slot.
Duplicate slots, invalid items and stale revisions reject the batch. Request
`scope: InventoryScope.Character` for 350 logical slots, including private banks,
trash and loadouts. Use `CharacterInventorySlots` offsets. Equipment in use lives in
`Armor` and `Dye`, and the buffer corresponding to `CurrentLoadoutIndex` stays empty.
Bank and trash updates go to the owner. Check `IsServerAuthoritative` for exchanges.

For a private SSC inspection, check both login bindings and the viewer’s permission.
Call `await viewer.PreviewInventoryAsync(snapshot.Items, loadout, editable, token)`
with the ordered items and `CurrentLoadoutIndex` from a full character snapshot.
The cursor starts empty. A chest or item on the viewer’s cursor prevents opening
and the call returns `null`. Chat stays available while gameplay pauses.

Keep the returned `IInventoryPreview` for the inspection. The default view is
read-only. Enable editing only after checking permission. `ReadChanges()` returns
the complete untrusted delta relative to the original slots, including equipment
after the viewer switches tabs. Call `ReadChanges(finish: true)` before saving.
Discard a closed view (`null`). If `CursorOccupied` is true, let the viewer finish
the drag and retry. Otherwise the view closes atomically with the read. Recheck
permissions and login bindings before applying the changes in one revision-checked
operation against the original snapshot. A different hotbar selection alone only
invalidates Main revisions. Changing the active loadout invalidates Character revisions.

Dispose the view on cancellation, logout or permission loss. It also closes on
death, plugin retirement or ten minutes of inactivity. Vega restores the viewer’s
current inventory and waits for acknowledgement before resuming gameplay.
A missing restore acknowledgement after ten seconds requires a reconnect.

For both scopes, authoritative SSC must finish loading the character for the
current login. Until then, capture returns `null` and edits return
`ssc.authenticated_session_not_ready`. Login or logout invalidates earlier revisions,
even when the same account logs in again on the same connection. Discard the draft
on `inventory.authentication_changed`. No new inventory is returned. An ordinary
`inventory.revision_conflict` can include an updated snapshot for the same login.
Recheck the editor's permissions before submitting an edit.

An applied mutation already changed the live character even if synchronization failed.
Persistence runs separately. [Offline edits](plugin-identity-sdk.md#editing-stored-items)
require explicit delegation and primary SSC.
Native validation and restrictions remain authoritative. An applied death or
respawn request is not acknowledgement of a client transition.
`plugin.CustomItems` is the activation-local registry for **named
native item recipes**. Check `CustomItems.IsAvailable`
before registering. A `CustomItemRecipe` sets the native item type, stack and
native prefix; definitions are case-insensitively unique within one activation,
are not shared with other plugins, and are released on unload. `Snapshot()` is
detached. The native delivery path still checks actual item/prefix IDs, maximum
stack, currently bound player session, and content restrictions. Pending delivery
is canceled and drained on retirement; a reconnect reusing the slot does
not redirect an existing request to the new session.

```csharp
if (plugin.CustomItems.IsAvailable)
{
    plugin.CustomItems.Register(new CustomItemRecipe("starter-torches", 8, 20));
    PlayerOperationResult result = await player.GiveCustomAsync("starter-torches", cancellationToken);
}
```

`CustomItems.SupportsWorldItemStats` additionally indicates native, transient
world-item stat delivery. For example:

```csharp
if (plugin.CustomItems.SupportsWorldItemStats)
{
    plugin.CustomItems.Register(new CustomItemRecipe("custom-sword", 24)
    {
        WorldStats = new CustomWorldItemStats { Damage = 40, UseTime = 20 }
    });
    await player.GiveCustomAsync("custom-sword", cancellationToken);
}
```

Supported fields are color, damage, knockback, use animation/time, existing
projectile speed, and scale; native template and finite-range validation apply.
Gameplay overrides require a single nonstackable native item. Projectile and
ammo identity, geometry, and arbitrary packet overrides are not exposed.
Delivery uses the native world item plus native `NetMessage` sync/tweak, not a
direct socket sender. Stock inventory/SSC, trading, death and reconnect have no
durable identity for arbitrary custom stats; these are **transient world-item
stats**, not promises of permanent or authoritative per-weapon combat stats.
Persist recipe definitions in plugin configuration and register them again on
activation when needed.

For persistent, versioned virtual custom items with exact account ownership,
atomic transfer and permanent revocation, use [Custom item instances](plugin-custom-item-instances.md).
This deliberately does not attach arbitrary persistent stats to physical Terraria items.

### Player activity, command/chat policy and regions

Check `plugin.Authentication.AuthenticationAvailable`, `PublicChatAvailable` and
`CommandCompletionAvailable` before subscribing on hosts that omit these services.
`OnAuthenticationEstablished` reports an account ID, player/session ID and exact
authentication tenure ID; use `TryGetAuthentication(playerSnapshot, out binding)`
to check the current tenure. `OnAuthenticationEnded` reports that same historical
tenure with `Logout`, `Disconnected` or `SessionReplaced`. Neither exposes credentials.
Obsolete queued establishments are dropped. An ended tenure must never be treated as
authentication for a newer connection on the same slot.

`plugin.Authentication.BeforeAuthentication` can veto password login, a remembered UUID reconnect, trusted transfer or the login following registration before the account is bound. Check `AuthenticationPolicyAvailable` first. `OnUserInfo` adds a localized message to the authorized viewer's `/ui` or `/userinfo` response. `BeforeUserCommand` and `OnUserCommandCompleted` expose the typed `/user` operation and its outcome, including policy rejections. Availability is reported by `UserInfoAvailable` and `UserCommandsAvailable`. [SDK examples](ru/plugin-account-events.md)

`OnPublicChatAccepted` reports common transformed text, exact sender session,
world and audience count after the chat pipeline accepts an ordinary public
message, before recipient-specific rendering/delivery is confirmed. It excludes
rejected messages and slash/dot command-like input. `OnCommandCompleted` reports
the canonical command name, world, exact player session (or server console) and
returned status, not arguments, output, or credential data. Dispatch-level
rejections, exceptions and commands lacking an exact player session are omitted.
Both are historical observations rather than authorization grants or delivery
receipts. The events queue bounded game-thread work; under queue saturation
observations can be dropped. All subscriptions are guarded and detached on unload.

`plugin.Commands.CatalogAvailable` / `Snapshot()` provides detached command
descriptors (canonical names, aliases, permissions, server-availability and syntax)
including dynamic plugin registrations. Discovery does not grant dispatch permission.

`plugin.Commands.Events.PlayerCommandPolicyAvailable` and `PublicChatPolicyAvailable`
enable two synchronous, world-local policy hooks. `BeforePlayerCommand` runs
only for an exact live player session after ordinary dispatch permission checks:
return `CommandPolicyDecision.Allow` or `CommandPolicyDecision.Reject(reason)`.
The context includes canonical and invoked command names, but never arguments,
credentials, the executing principal, or the output handle. No console or REST
operator commands are intercepted. Rejection is final and is not a completed
execution observation.

`BeforePublicChat` receives ordinary public text, exact player/session/world and
audience count. Return `ChatTextPolicyDecision.Allow`, `Replace(content)` or
`Reject(reason)`. Replacements must be non-empty ordinary text of at most 1024
characters, without control characters or command prefixes. The next subscriber
sees the previous replacement, and all replacements still pass through the
server's existing transforms and moderation (including mutes). Policies cannot
change the sender/recipients or approve a message rejected by built-in policy.
Private messages and slash/dot command-like input are not public chat.

Policies run inline on the originating command/chat thread; keep them short and
thread-safe, use cached data, never wait for game-thread work or external I/O.
Use the existing deferred observations for analytics or background work. Callback
exceptions (including invalid replacements) are isolated and counted by the plugin
fault breaker; that callback's decision is ignored, never bypassing server checks.
Retirement detaches policies and drains in-flight guarded callbacks.

```csharp
if (plugin.Commands.Events.PlayerCommandPolicyAvailable)
    plugin.Commands.Events.BeforePlayerCommand(ctx =>
        ctx.CommandName.Equals("spawn", StringComparison.OrdinalIgnoreCase) && !CanSpawn(ctx.Player.Id)
            ? CommandPolicyDecision.Reject("Spawn is unavailable during this event.")
            : CommandPolicyDecision.Allow);

if (plugin.Chat.PublicChatPolicyAvailable)
    plugin.Chat.BeforePublicChat(ctx =>
        ctx.Content.Contains("example", StringComparison.OrdinalIgnoreCase)
            ? ChatTextPolicyDecision.Replace(ctx.Content.Replace("example", "sample", StringComparison.OrdinalIgnoreCase))
            : ChatTextPolicyDecision.Allow);
```

`plugin.World.Regions.IsAvailable` indicates read-only region support.
`Snapshot()` returns detached regions of the current world; `FindTop(tileX, tileY)`
uses the host's existing region priority/ranking. ACL members, groups and flags
are copied into immutable collections. Region mutation and change notifications
are intentionally not exposed by this read-only snapshot capability.

`plugin.Identity` exposes credential-free `FindAccountAsync(name)` (account ID,
name and stored group only), `TryGetAuthenticatedAccount(player, out account)`
and detached group snapshots via `SnapshotGroupsAsync` and `FindGroupAsync`.
Check availability before calling. `GroupHasPermissionAsync` uses the existing
inherited group authorization evaluator; `TryHasAuthenticatedPermission` uses
the exact current authentication tenure and effective player permission service,
including temporary group leases. A failed `Try` means no exact current authenticated
binding, distinct from a valid lookup returning `allowed = false`. These reads
are observations, not authorization leases for later mutation. Account identity
does not expose passwords, credential hashes, IP addresses, culture or last seen.
Group/account I/O is dispatched off the game thread and pending reads are tracked
and cancelled at activation retirement.

`plugin.Warps.SnapshotAsync()` returns an immutable public catalog and persistent
world-file identity, or `null` when the world has no current persistent identity.
`IsAvailable` indicates host support. Hidden warps are omitted. The reader uses
the same bounded warp store as the navigation module and rechecks the persistent
world identity after asynchronous file I/O; no arbitrary world ID, mutation or
teleport override is available through this facet.

For extra resources created by a plugin, register ownership once with `plugin.Resources.Own(resource)`
(`IDisposable`), `OwnAsync(resource)` (`IAsyncDisposable`) or `OnCleanup(action)`. The host drains callbacks
and lifetime work first, then retires resources in reverse registration order together with existing
registrations. Cleanup runs on the retirement path rather than the game thread; failures are reported as
incomplete retirement, but do not skip the remaining resources. Awaitable disposal participates in the
unload timeout. Do not register the same resource twice or rely on an unbounded background task to stop.

## World capabilities

`plugin.World` is the ordinary gameplay boundary. It never returns `Terraria.Main`, `Terraria.NPC`, `Terraria.Chest` or mutable tile references. Read operations return immutable snapshots; mutations are dispatched by the host to the authoritative game thread.

### Native gameplay events

```csharp
plugin.World.Npcs.Events.OnNpcKilled(e =>
    plugin.Log.Write(OperationsLogLevel.Information,
        $"NPC {e.Npc.Type} generation {e.Npc.Generation} died in {e.Npc.WorldId}."));
plugin.World.Events.OnTickCompleted(e => RecordTickDuration(e.Duration));
plugin.World.Events.OnSaveCompleted(e => RecordSaveResult(e.Succeeded, e.FailureType));
plugin.World.Npcs.Events.AllowNpcTransform(e => e.RequestedType != restrictedType);
plugin.World.Npcs.Events.AllowNpcLoot(e => e.Stack <= configuredStackLimit);
```

The other notifications are `OnNpcCreating` (native allocation request, not
confirmation), `OnNpcTransforming` (approved prospective transformation),
`OnNpcLootDropped` (actual allocated world item), `OnProjectileSynchronized`
and `OnProjectileRemoved` (native ingress notifications, not a complete
projectile lifetime census). `OnNpcStrikeCompleted` runs only after native
`StrikeNPC` returns a positive damage result and its finally block has completed;
it reports requested damage, native returned damage, critical flag and a detached
post-strike NPC snapshot. Returned damage is not necessarily the life decrement
for shared-life/immortal NPCs. It is neither a cancellation policy nor an
attacker/session identity grant. All carry detached values and the current world
identity. NPC native generation is distinct from the optimistic mutation
revision in `NpcHandle`; capture a current handle through `World.Npcs` before
requesting a later mutation.

`OnNpcStrikeCompletedWithSource` adds detached observational caller context to
the same completion result (`e.Strike`). `e.Source.Kind` distinguishes player,
projectile, other and unknown contexts. `PlayerId` and `SessionId` are present
together only when a player reference is resolved to the exact active local
native session, including the current socket. A projectile snapshot carries
its observed key, slot, type, owner and position. `Owner` is a reusable player
slot. Use `OwnerSessionId` when available. Vega records a network allocation,
verifies its sender and rechecks the projectile and session in the current
world. A missing observation, a new occupant, a recycled projectile or an
unverified secondary effect can leave the field null. Never infer a session
from a slot alone. This observation does not validate damage or authenticate
an account. Subscribe to just one strike event to avoid counting a hit twice.

Notifications and decisions run synchronously at the native world-thread
boundary, only when subscribed. Keep callbacks short and post follow-up
mutations through `Tasks.Post` rather than re-entering an in-progress native
operation. A policy returning `false` vetoes the requested operation; a faulting
policy is isolated and does not veto. The existing per-plugin circuit breaker
and automatic registration cleanup cover these delegate surfaces.

`OnTickCompleted` reports elapsed native update work before the server tick's
pacing sleep; it is not a scheduler deadline or an invitation to perform expensive
work each tick. `OnSaveCompleted` reports the native save result, with only an
exception type name when available. Neither notification can cancel the completed
operation. Both are world-local and execute on the owning game thread.
Worker-thread save completions are posted to the existing bounded dispatcher;
notifications can be dropped when it is full or the adapter is stopping. Subscribers
are resolved when that queued notification is delivered, and retired registrations
cannot be invoked. With no subscribers, no event snapshot or queued dispatch is
created. Startup-ready and stopping callbacks are not exposed by this facade yet.

### Player state observations

`OnPlayerHurtCompleted` observes each positive return from the native `Player.Hurt` method, in addition to net post-tick vital changes. The victim is identified by exact local session and the event includes native damage return, before/after life, and native PvP/critical arguments. Native melee execution can provide an exact matching local attacking player session. For a matching native projectile, check its optional `OwnerSessionId` as described above. Other calls are explicitly `Unverified` (including client-reported damage processed by Terraria). `DeclaredPlayerSlot` is only the death reason's source claim. Never promote it to attacker identity or use it for authoritative rewards. `NativeDamage` may differ from the actual life change, especially when the native result represents client synchronization. No cancellation, damage rewriting or arbitrary packet access is provided. Native HookGen availability is verified by the host and a hook installation failure leaves vanilla combat intact with a diagnostic.

For session statistics and role-play, the world event facade additionally exposes
`OnPlayerVitalsChanged`, `OnPlayerDeathObserved`, `OnPlayerRespawnObserved`,
`OnPlayerDeathCountersChanged`, `OnPlayerPvpChanged`, and `OnPlayerBuffsChanged`.
They sample live native state on the game thread after dedicated tick completion,
only while a relevant observer is registered. Each observation includes the
world, player slot, exact current connection session ID, timestamp, and detached
state (life/max life, mana/max mana, dead/hostile/team and native death counters).
The first sample for a connection is a baseline; disconnects, incomplete joins,
slot reuse or skipped sessions never compare two different tenures.

```csharp
plugin.Players.Events.OnPlayerVitalsChanged(change =>
    RecordLifeDelta(change.After.PlayerId, change.After.SessionId, change.LifeDelta));

plugin.Players.Events.OnPlayerDeathObserved(death =>
    RecordDeath(death.After.PlayerId, death.After.SessionId, death.Kind));

plugin.Players.Events.OnPlayerBuffsChanged(change =>
    RecordBuffMembership(change.Player.PlayerId, change.After));
```

Vital deltas are net changes between observed ticks, not individual combat hits
or verified healing. Death/respawn report native dead-state transitions (not a
requested kill or respawn); `Kind` is `Pve`/`Pvp` only if the corresponding native
counter increases and the other does not change in the same sample, otherwise
`Unknown`. Counter changes are also separately observable. Terraria synchronizes
some of this state from clients; do not treat the observations as proof of damage,
killer identity, PvP authorization, or entitlement to rewards. Use them together
with exact authentication tenures and the existing native NPC strike observations
for analytics. Buff changes describe sorted sets of native buff types; countdown,
refresh and slot reordering do not generate membership changes. No mutable native
arrays, raw packets or damage override interfaces are exposed. All callbacks use
the same guarded, lifetime-managed world event subscriptions.

### Portable schematics

```csharp
var result = await plugin.World.Schematics.CaptureAsync(new SceneBounds(100, 200, 80, 60), cancellationToken);
if (result.Status == WorldSchematicCaptureStatus.Captured)
{
    // result.Data is a detached .trschem document; use SchematicBinary from the bundled codec.
    await File.WriteAllBytesAsync(Path.Combine(plugin.Storage.DataDirectory, "arena.trschem"),
        result.Data.ToArray(), cancellationToken);
}
```

Use a host-owned async task for long-lived background operations. The SDK shares
the world process's bounded schematic lane with operator commands and returns
`Busy` rather than admitting unlimited snapshots. `PlaceAsync` materializes
tiles, NPCs, supported native containers/signs, typed tile entities and ephemeral
dropped world items in a ready primary world or sandbox, including with connected
clients. It requires an area free of overlapping native registered objects.
Existing NPCs and dropped items overlapping the destination are replaced; the old
entities are restored on placement failure and outside entities remain untouched.
`NpcsRemoved` and `WorldItemsRemoved` report the committed replacement counts.
Use `PlaceAsync(editor, data, x, y, token)` for player-triggered
edits with the same session, build protection, region and plugin-policy checks
as `Tiles.ReplaceSectionAsync`. The overload without an editor remains a trusted
plugin operation. An `Applied` result can contain a client
synchronization warning. Unsupported records are refused;
keep the supplied encoded memory unchanged until completion.
See [schematics](schematics.md) for exact placement constraints and support.

`World.Map.CaptureAsync(bounds, token)` samples up to 65,536 RGB24 pixels per request using the native map palette at full brightness. The operation yields between bounded game-thread slices and checks world identity; it does not allocate a complete native exploration map (neutral cave background). Assemble regions sequentially, use `WorldFileId` to detect world changes, and encode PNG/WebP on a background CPU task. These are live samples, not a frozen full-world snapshot.

### Custom NPC actors

`plugin.World.Npcs.CreateActorAsync` produces a tracked native NPC actor lease.
Its reusable definition selects a vanilla presentation, name, friendliness,
immortality, movement mode and optional shop, dialogue and item-quest catalogs.
Read-only guarded actor events and bounded patrol intents provide programmatic
behavior without replacing native motion. See
[custom NPCs and shops](custom-npcs.md) for actor commands, conversation events,
stock shop presentation and explicit server inventory purchases.

```csharp
WorldEnvironmentSnapshot? state = await plugin.World.Environment.CaptureAsync();
IReadOnlyList<NpcSnapshot> npcs = await plugin.World.Npcs.SnapshotAsync();
WorldTileAreaSnapshot? tiles = await plugin.World.Tiles.CaptureAsync(
    new SceneBounds(100, 200, 20, 10));
ChestSnapshot? chest = await plugin.World.Chests.CaptureAsync(120, 220);
```

Mutable resources use optimistic revisions. A plugin changes the exact snapshot it observed; if Terraria or another plugin changed the resource first, Vega returns a revision conflict instead of applying a stale mutation.

```csharp
if (chest is not null)
{
    ChestMutationResult result = await plugin.World.Chests.ReplaceAsync(
        chest,
        chest.Items,
        "Event rewards");
}

PlayerInventorySnapshot? inventory = await player.CaptureInventoryAsync();
if (inventory is not null)
{
    InventoryMutationResult result = await player.ReplaceInventorySlotAsync(
        inventory,
        new InventorySlotReplacement(0, ItemType: 1, Stack: 100));
}
```

`World.Environment` exposes dimensions, spawn, day/night time, moon phase, blood moon, eclipse, rain, wind and hardmode state. Its validated patch surface can change time and weather/event flags but deliberately does not make hardmode a generic boolean assignment.

`World.Npcs` supports snapshot, guarded capture, spawn, teleport and despawn. NPC handles carry world, slot, type and revision so a stale slot cannot accidentally mutate a different NPC after Terraria reuses it.

`World.Tiles` captures bounded `SceneTileArea` values and atomically replaces an observed area. `World.Chests` uses the same snapshot/revision model. `World.Scenes.Create` returns an `ISceneLease` owned by the plugin lifetime; the host automatically disposes the lease during unload.

`ChestSnapshot.TileType` and `Style` identify the registered container appearance and participate in its revision. Both are null if the top-left frame cannot be identified. Dressers support appearance inspection only. Placement supports conventional two-tile-wide chests.

### Regenerating native chests

`FindAtAsync(x, y)` finds the registered chest covering any of its four tiles and returns its canonical top-left coordinates. `SearchAsync(new ChestSearchQuery(...))` filters by chest name, area and contained item type, returning up to 256 lightweight descriptors per page. Use `NextOffset` for subsequent pages; a changing world is not a frozen search snapshot.

```csharp
using Vega.Contracts.Worlds;

// Use saved top-left tile coordinates; type 8 is a torch.
ChestItemSnapshot[] loot = [new(0, 8, 25, 0)];
var chests = plugin.World.Chests;
var existing = await chests.CaptureAsync(x, y);
var result = existing is null
    ? await chests.PlaceAsync(new(x, y, Name: "Rewards", Items: loot))
    : await chests.ReplaceAsync(existing, loot, "Rewards");
// Check result.IsSuccess and ErrorCode; retry revision conflicts only after recapturing.
```

Placement creates the real chest, including its tiles, native registration and initial contents, on the game thread. It needs a free 2×2 footprint, valid support and a supported native chest style. It does not destroy other objects. Replacement takes a revision and replaces all contents (omitted slots become empty). Both operate in the plugin's hosted world; virtual chests use FakeProvider instead. Keep schedules bounded and do not run a full-world search every tick.

`World.Npcs.FindTypesAsync(query)` resolves native NPC types; `GetBossDamageHistoryAsync()` returns recent native boss encounter records. Targeted spawns use a `PlayerSnapshot` rather than a reusable slot ID.

### Player messages and status text

```csharp
await player.SendMessageAsync(plugin.Localization.GetString($"Hello, {player.Name}!"));
await player.SetStatusTextAsync("Rewards ready");
await player.SetStatusTextAsync(""); // Clear
```

For a named server behind Dimensions, call `await player.RedirectToDimensionAsync("fun", cancellationToken)`.
The server key accepts 1–64 ASCII letters, digits, underscores or hyphens. Vega rechecks the session, socket,
completed handshake and trusted proxy before sending. Success means the proxy request was sent. The proxy
controls admission. Use sandbox transfers for Vega worlds that require SSC handoff.

Switch activations reach `World.Tiles.Events.AllowTileInteraction` after built-in checks.
Match `Kind == TileInteractionKind.Wiring`, `Access == TileInteractionAccess.Use` and
`Details.Action == "HitSwitch"`. The switch position is `Start`. Public switches in
protected regions require the region's `use` flag. Return false to suppress native wiring.

`await player.SetGhostModeAsync()` toggles ghost mode for a living player with PvP disabled.
Pass `true` to enable it or `false` to disable it. Check `Result.IsSuccess` before using `Mode`.
With SSC, `PlayerGhostMode.Native` lets the player control a ghost. This requires a TerrariaRuntime
build that includes the SSC flag in `WorldInfo` (d733617). Limit this capability to trusted users.
Without SSC the result is `Appearance`. Disabling returns `Off`. The effect belongs to one
plugin activation and is revoked when the plugin unloads.

`await player.SetGhostAppearanceAsync()` toggles a ghost appearance for other observers.
Pass `true` or `false` for an explicit state. The returned tuple includes `Result` and `Enabled`.
This is cosmetic. Movement, damage and the player's inventory are unchanged. The effect ends on
plugin retirement, death, PvP activation, disconnect or world change. Vega never flips SSC for this effect.

`SendMessageAsync` accepts text or a localized descriptor and an optional `ChatColor`. Localized descriptors automatically use their `MessageSeverity` color (info pale yellow, success green, warning amber, error red). Plain text stays white unless a custom `ChatColor` or `MessageSeverity` is supplied. Command replies use the same palette; use `PluginReply.Warning` for a non-fatal warning. An explicit color always overrides the severity. Normal player chat keeps its configured group color and presentation. `SetStatusTextAsync` also accepts a localized descriptor and an optional `shadows` flag. Status is shared client UI, not chat: the most recent update wins and the plugin is responsible for clearing its text. Only the captured, fully connected session receives it; the host bounds the encoded payload and does not change world transfer progress. Raw status-packet construction is unnecessary.

Personal chat styles can be implemented with `Chat.OnChatPresentation`. Its synchronous callback receives the sender, effective group name, current `GroupChatPresentation` and whether this is a chat command. Return `ChatPresentationDecision.Keep` or `Replace(new GroupChatPresentation(prefix, suffix, "FF822E"))`. This changes only presentation after moderation, preserving the configured formatter, permissions and audience. For an account-specific style, resolve `Identity.TryGetAuthenticatedAccount(chat.Sender, out var account)`, keep the current presentation if the effective group differs from the account's base group, and consult a thread-safe in-memory cache. Store styles in the plugin's scoped relational `Data`, not by replacing permission groups. Callbacks detach on unload; no group restoration is necessary. Never access a database synchronously from the presentation callback.

`ChatText.StripTags(text, preserveItemIcons: true)` strips balanced nested native text tags while retaining the inner text and ordinary brackets such as `[VIP]`. Item/glyph icons can be retained independently; the default removes both. Unknown, escaped and incomplete markup is preserved. This is a text utility, not the native renderer or a complete input validation policy.

`Chat.BeforeChatMessage` explicitly includes public chat and resolved `/whisper`, `/reply`, `/party`, and `/me` message bodies, identified by `ChatMessageKind`. It never receives arbitrary command arguments or credentials. Return `ChatTextPolicyDecision.Allow`, `Replace(text)` or `Reject(reason)`; built-in moderation still applies. `BeforePublicChat` remains public-only. `Authentication.BeforeCharacterName` is a reject-only admission policy on the proposed native name after whitelist/ban checks, before world data; it cannot rename a character. Keep the callback short and thread-safe. Packet rate samples include `ConnectionGeneration` and a monotonic `Timestamp`, with units obtained from `Packets.TimestampFrequency`, so defensive timing observations do not merge reused slots.

The active `WorldId` follows the process. A primary process exposes `WorldId.Primary`; a sandbox backend exposes its own world id. Cross-world lifecycle belongs to `plugin.Sandboxes`, not to the live world facade.

## Managed configuration

Every plugin can create its own configuration without DEBUG privileges. Vega owns the conventional location:

```text
config/plugins/<PluginName>/
```

Use `Configuration.Use<T>` to register a typed settings file:

```csharp
public sealed record Settings(
    bool Enabled = true,
    int IntervalSeconds = 30);

private IPluginConfig<Settings>? settings;

protected override void Configure()
{
        var plugin = Context;
    settings = plugin.Configuration.Use(
        "settings.json",
        static () => new Settings(),
        static value => value.IntervalSeconds > 0
            ? null
            : "IntervalSeconds must be positive.");

    Settings current = settings.Current;
}
```

If the file is missing, Vega validates and writes the default value. `Reload()` re-reads and validates the file. `Save(value)` validates the supplied value and atomically replaces the file; `Save()` persists the current value.

Configuration paths are relative to the plugin configuration directory and cannot escape it. Nested relative files are allowed.

Use `Storage` for arbitrary plugin data. Use `Configuration` for operator-editable settings that need defaults, validation and reload semantics.

Trusted DEBUG tooling can enumerate registered plugin configurations and read, merge-patch, replace or reload them. DEBUG writes require the `StateMutation` capability and still pass through the owning plugin's typed deserializer and validator before an atomic save.

## Sandboxes

For a temporary Level 1 room, reserve a rectangle in the current world and retain the lease for the match.

```csharp
var room = Sandboxes.CreateScene("arena-3", new SceneBounds(900, 400, 80, 50), capacity: 8);
var result = await room.EnterAsync(player, new PlayerPosition(910 * 16, 410 * 16), ct);
if (result.IsSuccess)
    player.SendMessage("You joined the arena.");
```

Room bounds use tiles. The spawn position uses pixels at the player's top left. Admission reserves space until the game thread validates the live hitbox and moves the session. Full rooms, failed moves, retired sessions and conflicting owners leave the old membership intact. Wait for success before updating a match. Use `room.TryEnter(player.Observer)` for membership alone if the player is already in place. Use `room.Leave(player.Observer)` on exit and `room.Dispose()` at the end of the match. Unload releases remaining leases. Physics, native entities and the world file are shared. Capture reusable templates with `World.Schematics.CaptureStaticAsync(bounds)` to exclude NPCs and dropped items.

Level 2 process management uses the sandbox directory.

Use `var move = await Sandboxes.TransferAsync(player, targetWorldId, ct);` to enter a running world. Update match membership on `move.Applied`. Through Dimensions, this requires the player to join and any required character restore to finish. If `move.IsPending`, check the destination roster before attempting another move or granting a reward. Use `move.ErrorCode` to diagnose a rejection.

Set `SandboxCreateRequest.EnabledModules` to select bundled modules. To activate only installed plugins named by file stem, set `ServerPlugins = new HashSet<string> { "ArenaRules" }` in the request initializer. Omit the property to inherit the server selection or set an empty set to disable external plugins. Include all required protection plugins when selecting explicitly. See [sandbox module loading](sandboxes.md#level-2-module-loading).

```csharp
IReadOnlyList<SandboxStatus> worlds = plugin.Sandboxes.Snapshot();

if (plugin.Sandboxes.CanControl)
{
    await plugin.Sandboxes.RestartAsync(new WorldId("event-world"));
}
```

The facade exposes `Snapshot`, `CreateAsync`, `StartAsync`, `StopAsync`, `RestartAsync`, `ResetAsync` and `DestroyAsync`.

`CanControl` reports whether the current process owns the sandbox control plane. Plugin code should use that capability instead of inferring authority from process role or filesystem layout.

## Async I/O

Use `Tasks.RunIoAsync` only for genuine database, HTTP or file I/O. The operation runs on a background worker. An optional `apply` callback is posted to the authoritative game thread only when explicitly supplied. SDK world/player methods already dispatch their own authoritative operations.

The host admits 8 I/O operations per activation and 64 across plugins. Use `Tasks.TryRunIo(operation, apply, name: name)` when load can exceed those limits. A `false` result lets the caller defer or report the request. A queued result holds admission until the game thread handles it. Each activation can queue 32 callbacks and own 16 recurring timers. The server limits are 256 callbacks and 128 timers.

Use `await plugin.Tasks.RunIoAsync(...)` or `RunCpuAsync(...)` when the caller needs the final outcome. `NotAdmitted` means the worker never started. `Completed` means background-only work finished; `Applied` means the game-thread callback completed. After a queue rejection the host retries posting the same result after 16, 32 and 64 ms. Persistent rejection returns `DeliveryUnavailable`. Retirement returns `Retired`, and a worker or apply exception returns `Failed`. A worker may already have committed external changes in all three cases. Reconcile those changes before retrying. Await asynchronously so the game thread can run the callback.


```csharp
plugin.Tasks.TryRunIo(async token =>
{
    var motd = await File.ReadAllTextAsync(path, token);
    plugin.Log.Write(OperationsLogLevel.Information, motd);
});
```

For player entry with background I/O, use `Players.OnEnteredWorldAsync(async (player, token) => ...)`.
The callback uses the same bounded worker budget; if saturated, entry notifications are skipped and logged.
Do not pass async lambdas to synchronous events, buttons, cleanup or apply callbacks:
direct async-void delegates are rejected at registration/admission. Cancellable policies stay synchronous.
For required immediate bookkeeping, use the synchronous event. A plugin must still await its own work and
must not hide asynchronous work in an ordinary synchronous wrapper.

Managed configuration handles offer `await config.ReloadAsync(token)` and `await config.SaveAsync(value, token)`.
These use a bounded worker and keep validation and atomic file replacement. During OnStoppingAsync,
use synchronous local configuration/storage saves; no new scoped operations are admitted.
Service/data/player operations share a limit of 64 per activation and 256 per host; hot world operations
without caller cancellation retain their separate cheap bounded path.

Do not capture mutable Terraria state in the I/O callback. Its synchronous prefix also runs on a worker, not the caller's game thread. Cancellation, exception logging and unload joining belong to the host.

For pure CPU work on detached snapshots, use `Tasks.TryRunCpu(name, compute, apply)`. It returns `false` rather than building an unbounded backlog. At most four admitted jobs per plugin and 32 per world process share up to four CPU lanes (one CPU reserved where possible). Results are posted through the bounded game-thread dispatcher; retirement cancels waiting work, suppresses late results and joins cooperative active work. Capture immutable data on the owning thread before calling and respect cancellation inside the computation. This is not an authorization to run native simulation in parallel.

## DEBUG boundary

`Debug` is not required for ordinary gameplay plugins. The host always supplies a debug context, but its capabilities are `None` unless the plugin is explicitly trusted in `config/debug-api.json`.

DEBUG is intended for diagnostic tooling such as `VegaToolsMCP`. It includes process/runtime inspection, bounded packet tracing and privileged state operations described in [debug-api.md](debug-api.md).

## Advanced boundary and migration

Low-level `IPacketProcessor<T>` and packet-security contracts remain separate from ordinary gameplay APIs. They require explicit pure/concurrent/buffer-lifetime reasoning and are not registered by the normal convenience facade. Dynamic lifecycle specialists may implement `IHotReloadableVegaModule` directly, but then own the extra ceremony intentionally.

Generic cancellable gameplay hooks are not fabricated by the SDK. They are added only where Vega owns an authoritative event pipeline with deterministic plugin registration and unload semantics. Player join/leave already use that rule; low-level packet processing remains the advanced boundary.

`samples/Vega.AdvancedPacketPlugin` shows the separate typed validator shape and states its concurrency/buffer rules in code. It is deliberately not referenced by the ordinary template or usability sample.

#### Filtering one inbound message ID

An activation can register a restrictive policy for a single wire message ID. For example, a server that chooses a limit of 120 movement attempts per connection per fixed one-second window can use:

```csharp
if (!Packets.TryGetId("PlayerUpdate", out byte movement))
    throw new InvalidOperationException("Unknown packet name.");
Packets.AllowInbound(movement, frame => frame.Rate.TypeCount <= 120);
```

Resolve names once when loading settings. `Packets.TryGetId` accepts a single protocol name, ignoring case, and rejects numeric strings and combinations. `Packets.GetName(id)` returns null for an unknown ID. Use `Packets.AllowInbound(rate => ...)` to cover all IDs including unknown ones.

For `TileSendSquare`, `frame.IsPurification` identifies a single-cell green solution conversion near a player holding the Clentaminator or Terraformer. A block and its wall can arrive in separate frames. Use a bounded per-session budget for these updates. Exclude this ID from the general filter when charging in the ID-specific filter, since both run. The flag grants no permissions and does not skip region or tile restrictions.

For `RemoveItemOwner` (39) and `SyncItemDespawn` (151), use `frame.IsWorldItemAcknowledgement` to preserve one-shot responses when a positive rate limit is exhausted. On the game thread Vega checks that the item is active and reserved for the sender. A client can release an established reservation voluntarily or answer a server request. Immediate replays after reassignment, other senders and pickups during the slot reuse cooldown use the ordinary quota. Charge these IDs only in their per-ID handlers when using this flag. Native and plugin checks still run.

`frame.PayloadLength` counts bytes after the message ID. `frame.Rate` contains the connection slot, message ID and both per-type and total attempt counts, including this frame. The callback may run before login and concurrently for different clients. A slot can be reused after disconnect. Each world indexes subscriptions by message ID. An earlier veto remains effective, and returning true continues normal handling and validation. Retirement detaches the callback. Keep synchronous decisions short and in memory. Submit independent computation to the activation's bounded task API.

#### Low-level extension priorities

Comparison baseline: TerraZ-Team/TShock checkout `81175b93`, its TSAPI checkout `cb3fec2` and the referenced `OTAPI.Upcoming` 3.3.12. TSAPI publishes server lifecycle and network hooks in `HookManager`. TShock adds parsed message events in `GetDataHandlers` (including player controls and inventory slots). The OTAPI 3.3.12 assemblies expose Hooks.MessageBuffer.GetData, Hooks.NetMessage.SendData, On.Terraria and IL.Terraria entry points. The TShock integration also uses named hooks for the TCP listener and player announcements.

| Use case | Vega today | Proposed next addition |
|---|---|---|
| Custom movement rules and gameplay telemetry | Per-ID ingress decisions, packet counters and a separate host-side typed validator example | P1: selective typed observations of player controls. Expose validated fields, world and session identity, and distinguish a decoded request from a native state change. Reuse the protocol decoder. |
| Inspect outbound traffic by recipient | Host transport metrics and gated diagnostic traces | P1: opt-in outbound metadata for selected message IDs and sessions. Distinguish queued data from completed writes. Batch observations off the writer, cap queues per activation, count dropped observations and exclude payloads by default. |
| Custom projectiles and entities | World-local NPC policies, custom actor behavior, projectile sync and removal events | P1: type-filtered spawn and pre/post-AI observations for requested entities, with slot generation. Route writes through existing game-thread ownership and validate generation again when applying them. |
| Tick-sensitive mechanics | Post-tick events, game-thread posting, bounded I/O and CPU work | Add a pre-simulation phase when a mechanic needs ordering before native simulation. Define its relationship to idle frames and measure callback cost per activation. |
| Arbitrary native detours and IL edits | The host owns the native hooks and typed boundaries | Keep arbitrary method replacement in a separately versioned trusted integration. In-process plugin code can block a thread indefinitely. A callback timeout reports a stall but cannot preempt it safely. Use a separate process for code that needs a hard failure boundary. |

Before expanding synchronous hooks, expose sampled callback duration and over-budget counts per activation. Repeated overruns can suppress future calls. The existing fault guard handles exceptions, while a currently blocked callback still requires cooperative return. For new high-frequency hooks, test two worlds, reconnecting players, slot reuse, exceptions and retirement with a callback in flight. Benchmark unopened hooks, unrelated subscriptions, matching subscriptions and an overloaded consumer before enabling them by default.

Typical TShock patterns map by behavior, not API shape:

| TShock-style intent | Vega golden path |
| --- | --- |
| plugin base plus `Initialize` | `VegaPlugin` plus `Configure` |
| add/remove chat command | `plugin.Commands.Register`; host removes it |
| player greet hook | `plugin.Players.OnJoined` plus `Message` |
| `TSPlayer` lookup/mutation | immutable snapshot lookup plus narrow player operation |
| player inventory edit | `player.CaptureInventoryAsync()` + `player.ReplaceInventorySlotAsync()` |
| world/NPC/chest edit | `plugin.World` immutable snapshots + guarded mutations |
| timer and manual dispose | `plugin.Tasks.Every`; host cancels it |
| background I/O then main-thread callback | `plugin.Tasks.RunIoAsync` |
| plugin configuration | `plugin.Configuration.Use<T>` |
| arbitrary plugin data | scoped `plugin.Storage` JSON |
| managed world lifecycle | `plugin.Sandboxes` |

There is no source or binary compatibility with TShock. The mapping preserves the behavior while keeping Terraria globals and runtime internals out of ordinary plugin code.

Ordinary managed exceptions from commands, player lifecycle callbacks, posted game-thread actions and asynchronous SDK I/O are attributed to the owning plugin, logged with the original exception, and isolated from the shared dispatcher. A per-activation breaker defaults to five faults within 60 seconds (`faultThreshold`, `faultWindowSeconds` in `config/modules.json`). Automatic and explicit retirement both stop new guarded callbacks, cancel owned work and wait for already running callbacks/tasks within `unloadTimeoutMilliseconds`. The host also bounds waiting for stop/disposal, tracks the outstanding cleanup rather than starting it twice, and prevents another generation of the same plugin from activating until retirement and collectible context reclamation are verified. Timeout produces a degraded plugin and `restart required`; unrelated plugin management remains available. An operator can retry retirement after outstanding work completes, but the restart warning remains conservative. Operations/TUI exposes the fault count and latest operation/failure. The fixture `ServerPluginHotReloadHostTests` verifies independent real collectible assemblies across 32 fault retirements, 160 exceptions, 64 synthetic reconnects and continuing periodic work, as well as bounded non-cooperative retirement. This is lifecycle isolation, not a hostile-code security sandbox; a stuck arbitrary plugin or finalizer, fatal CLR/native failures and corrupted authoritative state still require process supervision and last-known-good persistence.

## Plugin-facing FakeProvider

`context.World.FakeProvider` is a first-class SDK capability. It accepts immutable `SceneTileArea` data, creates global/personal `IPluginTileProvider` leases, and exposes `Move`, `Replace`, `SetLayer`, `SetTop`, `SetEnabled`, `SetObservers`, `Draw`, and `Dispose`. Personal providers accept `SceneSessionObserver.From(playerSnapshot)` or `.From(playerSessionOpened)` so previous connections cannot reappear on a reused slot. A single tracked owner releases all active providers and visibility layers on hot unload/reload; early disposal releases transient previews immediately. Names are descriptive, not cross-plugin lookup keys. `CreateVisibilityLayer` binds player observers and assignments to active sessions. NPC/projectile slots are native IDs and callers must remove assignments when their entity despawns. This is scene visibility, not full independent simulation or automatic entity resync. `CreatePersonal(..., fillOutsideWithAir: true)` and `SetFillOutsideWithAir(true)` enable a personal air background with cooperative refresh of loaded sections. This is visual only: canonical section data is still transmitted. Provider-owned logical chests are available through `SupportsVirtualChests` and `IPluginTileProvider.CreateVirtualChest(localX, localY, name, items)`. The handle supports revision-checked replacement, disposal and bounded exact-session `TryTakeOpenRequest`. `SupportsVirtualChestTransfers` and `Transfer(SceneVirtualChestTransferRequest)` allow explicit native inventory stack exchange on the game thread with authoritative SSC, exact-session/reach/visibility/revision checks and native item validation. `SupportsManagedVirtualChestGui` / `TryPresentManagedGui` provide an opt-in stock chest display with exact-session server-managed inventory until disconnect. Balanced one-slot native GUI movements become explicit `TryTakeManagedGuiTransfer` / `AcceptManagedGuiTransfer` intents; unsupported operations close and resynchronize. This constrained mode is for plugin-controlled minigame inventory, not unrestricted vanilla inventory. Graphical interaction qualification remains open. Logical signs use `SupportsVirtualSigns`, `IPluginTileProvider.CreateVirtualSign(localX, localY, text)`, `TrySetText` with a revision and `TryTakeReadRequest`. `SupportsVirtualSignEdits` and `CreateVirtualSign(..., allowEdits: true)` opt into edit requests after a current exact-session read; the plugin explicitly accepts via `TryTakeEditRequest` and `TryAcceptEdit` with revalidation. Provider lifetime, world/session visibility and footprint limits apply to both object types. When responding to an intent, use `playerSnapshot.SendMessage(text)` or `SendMessageAsync(playerSnapshot, text)`; the host rechecks the session and refuses unsupported exact delivery instead of using a numeric slot. `SupportsVirtualItemFrames`, `CreateVirtualItemFrame` and `TryReplace` provide read-only item-frame metadata rendered to exact sessions without canonical registration. `SupportsVirtualSignUi` and `TryPresentRead` send the stock opening response without canonical storage; `TryRefreshEdit` refreshes text without reopening, with a bounded exact-session index binding. `SupportsVirtualDisplays` and `CreateVirtualDisplay` provide read-only weapon racks, mannequins, hat racks and food platters through native metadata. `SupportsManagedDisplayInteractions` and `TryArmManagedInteraction` provide opt-in managed-SSC placement into an empty item frame or weapon rack. `TryTakeManagedTransfer` / `AcceptManagedTransfer` atomically commit a balanced inventory decrease and the exact display revision; rejection/cancellation resynchronizes. The managed scope lasts until disconnect. Unrestricted native chest UI, automatic display withdrawal, mannequin/hat-rack inventory interactions and graphical-client qualification remain open. See [scene contracts](scenes.md) and `samples/Vega.PluginSamples/VirtualChestPreviewCommand.cs`. Existing `World.Scenes.Create` remains available. See the Russian SDK guide for a region-copy preview example.
## Local sandbox messaging

`Sandboxes.Messages` exposes the same typed Topic operations as `Cluster`, over local
TRPC pipes rather than the external HTTP/HTTPS cluster. Use `new ServerId("primary")`
or a sandbox's world ID. A topic is scoped to the plugin name, topic and schema version.
Use `Peers` for local world discovery; external role-based presence and route selection
are not supplied by the local transport.
Serialization is automatic; receive callbacks are lifecycle-bound
background operations. Use ordinary session/world APIs to request game-thread changes.
See [local sandbox transport](sandboxes.md#local-process-transport).

## Porting TShock plugins

For per-player command replies, call `cmd.Reply(GetString($"Hello, {cmd.Principal.Name}!"))` in a `VegaPlugin`.
Vega's NuGet build props embed the project's `i18n/<culture>.po` files in the plugin DLL. The host reads those resources
from the module's own assembly at activation. Use the English template as the singular PO `msgid`, e.g. `Hello, {0}!`.
Translations may reorder placeholders. Empty and fuzzy translations fall back. Plural and context-specific
PO entries are outside the singular `GetString` API. Reload the plugin DLL to update its translations.
The [localized greeting sample](../samples/Vega.LocalizedGreeting/GreetingPlugin.cs) ships Russian, German, French and Spanish.
Other plugin classes can call `context.Localization.GetString(...)`. Code-defined catalogs remain available through
`context.Localization.Register(culture, templates)`. Matching embedded entries take precedence in the same locale.
To format an unsolicited
notification, use `context.Localization.Format(recipient, descriptor)` and send it to that same session.
The host retires the catalogs with the plugin. Registered languages appear in `/lang list`.
Public-chat publication, the recipient list, WorldEdit clipboard conversion and SurvivalStages policies are described
in the [migration guide](ru/plugin-migration-translator-worldedit-stages.md).

### JSON configuration, documents and hot reload

Declare an ordinary C# settings class with defaults:

```csharp
public sealed class Settings
{
    public bool Enabled { get; set; } = true;
    public int Cooldown { get; set; } = 30;
}

var config = Configuration.Use<Settings>(validate: value =>
    value.Cooldown >= 0 ? null : "Cooldown must be nonnegative.");
await config.SaveAsync(config.Current, token);
```

The default file is config.json. Vega uses camel-case JSON, case-insensitive reading,
indented output and standard System.Text.Json attributes declared in the plugin.
The plugin can also use `Data.Collection<Settings>("settings")`,
`Storage.SaveJson("state.json", state)` and `Storage.LoadJson("state.json", () => new State())`.
No source generator or JSON type metadata argument is necessary. Typed services,
REST operations and cluster/sandbox topics use the same activation-owned serializer.
Keep a stable wire version when changing transport DTOs.

The serializer is loaded in the collectible plugin assembly context; its caches
are released with the activation. JSON strings or UTF-8 bytes cross the boundary,
not serializer-specific types. Malformed JSON is reported as InvalidDataException.
This SDK guarantee does not cover arbitrary third-party serialization libraries.
Rebuild plugins previously compiled against the experimental metadata-based API.

`Tasks.WhenReady(operation)` waits for network/persistence readiness, including hot load.
`Tasks.EveryAsync(interval, operation)` runs bounded, non-overlapping periodic I/O. Specify `runImmediately: true` to perform the initial ready-time execution before starting the timer, without a separate readiness handler.
Task names are diagnostic and optional. Actual game-state changes remain on the game thread.

The world-editing shortcuts are `World.Tiles.CopyAsync(bounds)`,
`PasteSectionAsync(player, x, y, image)`, `FillAsync(player, bounds, tile)`,
`ClearAsync(player, bounds)` and `ReverseSectionAsync(player, receipt)`.
Fill and clear explicitly remove registered static objects; all commits enforce exact editor,
revision, world identity and region rules. Keep the returned reverse receipt for redo.
`World.Tiles.Events.SelectNextTile(player, callback)` consumes one validated
single-cell build interaction for the owning plugin, without applying the predicted edit.


### Advanced capability ergonomics

`World.FakeProvider.CreatePersonal(name, bounds, tiles, player)` targets a
single exact session. For a group, use `player.Observer` or detached observer
identities. A widget layout with a default stock button can be displayed with
`World.FakeProvider.ShowPersonalPanel(name, x, y, layout, player)`; there is no
plugin timer or manual input dispatch. See the [widget guide](plugin-fakeprovider-gestures.md).

NPC actors expose `IPluginNpcActor`, with `MoveToAsync`, `FollowAsync(player)`,
`StopAsync` and session-bound shop, dialogue and quest actions.
Custom item definitions are under `CustomItems`, separate from the player
directory. `player.GiveCustomAsync(name)` still delivers the native recipe;
`CustomItems.Instances` issues and transfers virtual ownership with exact
sessions, revisions and stable issuance IDs.

`Cluster.Topic<T>(name, version)` binds a notification schema once.
Its `Subscribe`, `SendAsync` and `BroadcastAsync` methods do not repeat the topic
or JSON metadata. `Rest.RegisterQuery` and `RegisterAction` infer serialization from the typed callback.

`Sandboxes.CreateAsync(worldId, access, sourceWorldPath: null, playerCapacity: 16)`
defines a temporary sandbox with inherited SSC and the configured default modules.
Access is intentionally explicit; creation does not start the sandbox. Use the
full request when a display name, custom modules, schematic or other settings
are necessary. For native generation, set `SandboxCreateRequest.Generation` and leave
`SourceWorldPath` null. `CreateAsync` only persists the plan; `StartAsync` generates
in the sandbox's own persistent backend process. A normal restart loads its saved
`.wld`; reset without a replacement file prepares a new generation from the same plan.

The operator's terminal page API remains `Windows.Register` and `SetText`;
diagnostics remain explicitly privileged and separate from ordinary plugin APIs.

### Native server bots (MVP)

`World.Bots.CreateAsync(name, position)` creates a server-owned player without
a TCP connection; omit `position` to use the world spawn. Use `MoveAsync(position)`, `FollowAsync(player)`, `StopAsync()`
and `CaptureAsync()` on the returned bot. Dispose it to retire its native slot;
the plugin activation also owns and retires it automatically. The current
movement implementation is bounded native obstacle/gap traversal, not full pathfinding. `CaptureAsync()` reports the actor health and current behavior, including `Blocked` when progress is impossible.

The current capacity is 32 bots per native world and at most two creations per native tick.
A creation can return null when either limit is exhausted; spread larger groups
across ticks instead of creating them in one callback.

The bot inventory is independent of SSC and human sessions. Equip a hotbar slot with an item (native item ID), then choose a goal:

```csharp
var bot = await World.Bots.CreateAsync("Miner");
if (bot is null) return;
await bot.EquipAsync(new(0, 3509, 1)); // Copper pickaxe
await bot.MineAsync(new BotMiningArea(100, 200, 16, 16, OreType: 7));
var inventory = await bot.InventoryAsync();
```

Use `GuardAsync(player, BotWeaponPolicy.Automatic)` for native hostile-NPC defense, `CollectAsync()` to gather nearby items, and `ReturnAsync(player)` for exact-session return. The supported weapon set is basic broadswords, bows with wooden arrows, and the musket, flintlock pistol and handgun with musket balls; ordinary potion healing uses native cooldown and inventory. A finite starter loadout is assigned at creation, without automatic replenishment. `SetGodModeAsync(true)` grants native invulnerability only for the bot lifetime. Mining is restricted to exposed ore inside the specified region (at most 64 x 64 tiles), respects world and region protection and content bans, and collects nearby drops. Bots do not gain a human account or SSC privileges. PvP requires an explicit scoped duel.


### Bot flight and recovery

```csharp
await bot.EquipAsync(new(62, 761, 1)); // Fairy Wings, first accessory slot
await bot.EquipAsync(new(5, 50, 1));   // Magic Mirror in the hotbar
await bot.MoveAsync(new(1600, 1600));
```

Active armor slots are 59–61; slots 62–66 accept wings (only one pair).
The native wing time limits ascent. Clearing the slot disables assisted
flight. A blocked movement intention can recall to the current world's
safe spawn only with an allowed mirror in the hotbar and only when
recall materially improves progress. It is rate limited; it never
teleports directly to the followed player. Route recovery searches
a bounded local graph rather than scanning the entire world.


### Native bot duels

```csharp
var a = await World.Bots.CreateAsync("DuelA", new(2000, 1000));
var b = await World.Bots.CreateAsync("DuelB", new(2023, 1000));
if (a is not null && b is not null)
    await a.DuelAsync(b, BotWeaponPolicy.Melee);

World.Events.OnBotHurtCompleted(hit =>
{
    // NativeAttacker is the verified bot GUID, not a network player slot.
    if (hit.NativeAttacker is { } source)
        Log.Write(OperationsLogLevel.Information, $"Bot {source} damaged {hit.Victim}");
});
```

Both bots must belong to the same current plugin activation and world.
Stopping either actor or changing its goal cancels the reciprocal duel;
old projectiles are bound to the retired duel generation. Native actor-to-actor duels do not enable human network PvP, do not create a player session,
and cannot hit bystanders. The supported equipment includes simple wood
and metal swords/bows, cactus sword, musket, flintlock pistol, handgun,
The Undertaker and revolver with ordinary arrows or musket balls.


The supported ranged list additionally includes Phoenix Blaster, Shotgun,
Boomstick and Tactical Shotgun with qualified bullet ammunition. Scatter
weapons consume ammo once per trigger and use bounded native projectile
creation for each pellet.

### Experimental sparring with a connected player

```csharp
if (Players.TryFindExact("Alice", out var player))
    await bot.DuelAsync(player, BotWeaponPolicy.Bow);
```

The player must already have enabled PvP, be alive and be in the same world.
The weapon policy applies to the bot. Native bot melee and qualified
projectile attacks target the exact current player session; the player's
server-computed melee attacks can damage the bot. Client-reported damage
and player projectile damage against the bot are not accepted. The duel ends when either participant
leaves, dies, disables PvP or the actor changes its goal. No human session
is fabricated for the actor, and client-reported damage against an actor
is not accepted. Use supported melee, ranged or magic equipment on the bot. The operator bot window
also exposes this action. Bot-to-player events provide `NativeBotAttacker`;
player-to-bot events provide `NativePlayerAttacker` and
`NativePlayerAttackerSession` when native provenance is verified.
The native remote-player fixture exercises both melee directions, bot-to-player
projectile damage, and retirement of old duel projectiles. Ordinary-client
visual replication, prediction reconciliation and player-to-bot ranged
damage remain unqualified.

### Native summons and ammunition effects

```csharp
await bot.EquipAsync(new(0, 1309, 1)); // Slime Staff
await bot.GuardAsync(weapon: BotWeaponPolicy.Summon);
```

Slime Staff, Finch Staff and Flinx Staff create one persistent native
contact minion per bot. Its exact projectile generation and equipped
staff are checked before damage; a new mode, changed equipment,
retirement or a restriction dismisses it. Summons cannot participate in
duels. Meteor Shot, Chlorophyte, Cursed, Ichor and Venom bullets are
qualified with native projectile behavior. Multi-minion weapons and
arbitrary chains of secondary projectiles remain unqualified.

### Magic and ammunition

```csharp
await bot.EquipAsync(new(6, 739, 1)); // Amethyst Staff
await bot.EquipAsync(new(7, 110, 4)); // Lesser Mana Potion
await bot.GuardAsync(weapon: BotWeaponPolicy.Magic);
```

The native actor resolves the exact projectile/ammunition pair and checks
the current restriction policy before use. Supported bows accept wooden,
flaming, frostburn, unholy and jester arrows; basic guns accept musket balls,
silver and tungsten bullets. Supported gem staves use native mana payment.
If the first native-selected ammunition is restricted, the bot does not
fire that shot. Change its inventory or remove the restriction. Bot snapshots
include current/max mana. Extended route searches are sliced across native
ticks, share a world-local cyclic budget, and can explore beyond the local
window without a world-sized allocation.
