# Operations API and Terminal UI

Vega exposes operational state through immutable contracts in `Vega.Contracts` and implementations in `Vega.Operations`. `Vega.TerminalUI` is an optional consumer of that API. Neither project reads or mutates Terraria globals; `Vega.Terraria` samples world and tick state on the game thread and publishes an immutable snapshot.

## Runtime modes

Once the world is ready, the console title shows the server name, online players, capacity and listening port, for example `Vega | Fun | 3/235 | Port 1001`. Watchdog passes its configured name through `VEGA_SERVER_NAME`. Standalone servers use the current world name unless that variable is set. Vega uses UTF-8 for an attached Windows console and restores its previous output encoding on exit. Redirected streams keep their original encoding.

New installations use Russian for server and player messages. Vega includes English, Russian, German, French and Spanish. Set `defaultCulture` in `config/server.json`
to `en-US`, `ru-RU`, `de-DE`, `fr-FR` or `es-ES` to select the language of Vega diagnostics.
Open **Settings → Language** to change the terminal interface immediately. Vega saves the choice in `config/tui.json`.
**Use server language** restores the default from the server configuration.
Players select their own language with `/lang en`, `/lang ru`, `/lang de`, `/lang fr` or `/lang es`.
Command names, permissions and structured diagnostic fields keep their original spelling.

In `config/server.json`, `chatFormat` sets the public chat layout after restart. The shipped TShock format is `{1}{2}{3}: {4}`. The fields are effective group name (`{0}`), group prefix (`{1}`), player name (`{2}`), group suffix (`{3}`) and message (`{4}`). Use `{{` and `}}` for literal braces. Omit the setting or set it to `null` to use the existing Terraria delivery for undecorated chat. Whispers, team chat and emotes keep their own layouts.

In `config/server.json`, `mentionsEnabled` controls public chat mention decoration and notifications.
Set it to `false` and restart the server to disable both. `mentions.player` allows `@Nick`, a unique name prefix, a slot, or `@"Player Name"`.
`mentions.group` allows `@!group` and `mentions.everyone` allows `@!everyone`. Matching uses the current world's audience.
Each eligible target receives at most one effect every five seconds.

`uuidLoginEnabled` enables TSExt-compatible reconnects by default on the primary server. A returning character must match the account login name,
the exact client UUID and a known IP address. A successful password login enrolls the address. Changing the password clears reconnect credentials.
Set the option to `false` to require password login. Sandbox transfers authenticate through the existing transfer ticket.

Select the operations mode with `--vega-ui`:

```text
--vega-ui=auto       Use TUI for an interactive terminal, otherwise plain mode.
--vega-ui=tui        Request the XenoAtom.Terminal.UI dashboard.
--vega-ui=plain      Keep normal console input/output for scripts and SSH.
--vega-ui=headless   Start without an interactive UI or operations stdout sink.
```

The Vega option is removed before arguments are passed to Terraria. TUI initialization is best-effort on a background thread. A missing or incompatible terminal never blocks server startup; structured file logging and normal server execution continue.

## Player login and starter characters

Vega reads `config/authentication.json` at startup. `guestGroup` (default `guest`) applies on connection and logout. `registrationGroup` (default `default`) applies when a player registers. Both groups must exist in the configured database. Create custom groups before selecting them.

`maximumLoginAttempts` defaults to 3 and `loginCooldownSeconds` to 60. The password login budget is per server process, effective peer IP and requested account name. Switching slots or reconnecting does not reset it. Players sharing an IP have independent budgets for different accounts. The cooldown runs from the last failed verification. A successful password check clears the budget. Trusted Dimensions forwarding supplies the effective IP when configured.

In `config/primary-character-persistence.json`, `starter.health` (1–500), `starter.mana` (0–200) and `starter.inventory` define a newly provisioned primary SSC character. The default is 100 HP, 20 mana and the three copper tools. Each item has a unique ordinary inventory `slot` (0–57), `itemId`, `stack` and `prefix`. An empty array starts the character without items. Editing this profile affects future characters. Existing characters and inherited transfers use their saved revision. With `keepPlayerAppearance` enabled, SSC restores gameplay state while preserving the player's current hair, colors, skin and voice.

## Dashboard

Open **Actions → Modules** (Alt+A, M) and right-click a module to reload or unload it. These actions are available for hot-loadable server plugins when hot reload is enabled. The configuration editor lists only existing JSON files and their folders.

Open **Configs → Edit configurations** (Alt+C, E) to edit JSON files. The tree groups server files under **Server** and SDK configurations from `config/plugins/<plugin>/` under **Plugins**. Select a file, then edit it in the right pane. **Save** checks JSON syntax and reports the line and byte position of an error. **Cancel edits** reloads the disk version. Saving updates the file. Apply it through the owning module's reload command or restart, according to that setting.

The console keeps up to 2,000 lines. Command replies remain in the local console history. The text file `logs/<date-time>.log` includes native stdout and stderr during server startup and plain operation, accepted public chat, and the name and result of dispatched commands. Command arguments are omitted from completion records. Sandbox processes write under `logs/sandboxes/<world>/`.

To move the primary TCP listener to a new port during a session, open **Settings → Runtime settings → Apply port now**.
Existing player connections continue on their accepted sockets. Vega binds
the new port before closing the old listener and updates the return address
used by running sandbox worlds. **Save for restart** stores the startup
defaults in `config/server.json`. CLI and environment overrides take
precedence at the next launch.

The default dashboard places the console on the left (54%), with worlds and players above two traffic charts on the right. Previously saved layouts stay in place. Use **Console → View → Reset layout** or `:layout reset` to apply the new geometry. Double-click a title to maximize the panel and press Esc to restore it.

| Key | Action |
| --- | --- |
| F1 | Show keyboard help |
| F2 | Reserve a local L1 room |
| F3 | Create a stopped L2 world |
| F4 | Show the player list |
| F5 | Pause or resume the log feed |
| F6 or Ctrl+P | Focus the local command line |
| F7 | Filter the log |
| F10 | Open the main menu |

Select **All** to see the local operations feed including any forwarded sandbox records. Select the primary world to exclude forwarded records. A running L2 process has a separate, read-only log tab. **Clear view** clears the visible buffer without deleting log files. **+ Bot** opens local bot management.

Use **Worlds → Details** for inspection pages, **Settings** for the listener, configuration editor and language, and **Console → View** to toggle panels. Right-click a world or player for actions. World names may be shortened on narrow screens. Select a row and open **Details** for the full name.

Under **Worlds → Details**, select **NPCs**, **Projectiles**, **Dropped items** or **World** to inspect the local simulation. The selected page takes a game-thread snapshot up to once per second. Projectiles are grouped by type and owner, and dropped items by type. Type in **Filter** to narrow the rows. Use **Back** to return to the dashboard, or switch pages directly from **Details**. Plugins can add pages to this menu through the [operator window API](plugin-sdk.md#operator-windows).

Vega samples telemetry every 250 ms by default, with at most one background capture in flight. The XenoAtom event loop handles keyboard and mouse input on the UI thread. A completed capture posts its snapshot to that loop and wakes it immediately. Hidden panels skip formatting their rows and logs.

Use **Worlds / Players → + World L2 → Browse** to select an existing `.wld`. After creation, close the dialog, right-click the sandbox row and choose **Start**. Once the sandbox is ready, drag a connected player onto its row. Direct TCP handoff does not require Dimensions. Both worlds must have matching character ownership (authoritative SSC or client-owned characters) and equal world dimensions. Guests can transfer between client-owned worlds when login is not required; otherwise a signed-in player is required. A guest handoff preserves guest permissions and does not automatically authenticate the connection. Alternatively, a connection through a trusted Dimensions proxy can use proxy routing. The roster also lists players in running Level 2 sandboxes. Drag a player from a sandbox to another ready sandbox or to the primary world; the primary sends a typed operator request to the source backend, and that backend performs the same authenticated transfer. If the roster changes while the mouse is down, the drag retains the original world, slot and player session. Stale sessions cannot be moved. Remote rows do not open primary-world moderation or player-detail dialogs.

### Connecting through a local Dimensions proxy

Give Dimensions and Vega separate ports. For example, bind Vega to `127.0.0.1:7778`, set the Dimensions listener's `listenPort` to `7777`, and configure its route with `serverIP: "127.0.0.1"`, `serverPort: 7778` and `isVanilla: false`. Players connect to port 7777.

In Vega's `config/security.json`, set `"dimensionsTrustedProxies": ["127.0.0.1"]` for this IPv4 route. The default empty list disables forwarding. When upgrading an existing configuration, clear any prefilled loopback addresses if forwarding was previously disabled. Restart Vega to apply these settings. For a remote proxy, use its backend-facing address and restrict access to the backend port to that proxy.

If direct login succeeds and the backend logs `Invalid operation at this state` during proxied login, check these settings. Dimensions sends packet 67 with the player's address during admission. Verify the complete path by joining the world through the proxy and exchanging chat with a second player.

### Window layout

Opening an additional panel uses its free saved position or divides an existing tile instead of covering other panels. If the terminal is too small, the new panel temporarily occupies the entire workspace; double-click its title to return to the tiled desktop without changing the saved layout. Closing a panel expands an adjacent tile when their edges permit it. Panel and dialog backgrounds are opaque, including for older overlapping layouts.

The desktop stays tiled: drag a shared border to grow one window while shrinking its adjacent window or windows, and drag a title over another tile to exchange their places. A rejected resize restores the prior geometry rather than overlapping panels; every tile keeps a usable minimum size. Double-click a title to maximize or restore that tile. With a panel focused, Ctrl+F5 enters keyboard arrangement. Arrows swap neighbouring panels, Shift+arrows resize a shared edge, Enter accepts and Escape restores the previous layout. The following local palette commands manage the desktop:

```text
:windows                 List available windows and visibility.
:show performance        Show a window.
:hide logs               Hide a window.
:layout save             Persist current positions, sizes and visibility.
:layout reset            Restore and persist the default desktop.
```

Layout is loaded from `config/tui.json`. `refreshIntervalMilliseconds` is clamped to 250–5000 ms, `historySamples` to 20–600, and unsafe window geometry is normalized. A missing or malformed file falls back to the built-in layout and produces a structured warning instead of preventing startup. The file is included in development and published server layouts.

On Windows, hiding or minimizing the classic console or a recognized Windows Terminal window pauses periodic dashboard snapshots. Restoring the window refreshes the dashboard on its next configured interval. Visible background windows keep refreshing. Other terminal hosts retain normal sampling when their window visibility is unavailable.

The network window displays incoming and outgoing throughput (KiB/s) in separate, filled charts with a common time window and individually labelled vertical scales. Each graph preserves peak values when compressing a long history. Its footer shows packet rate and, when space permits, the ceiling in KiB/s. The title shows the elapsed time between the first and last samples.

The current network window intentionally exposes only counters that exist in the operations contract. Packet-type, handler-latency and security-action breakdowns will be added with the packet observability work in Phase 13; the TUI does not fabricate them from unavailable data.

The `tps` command (alias `tpsstats`, permission `tickrate.check`) reports the same immutable tick statistics outside the TUI. Below 15 TPS, the operations snapshot carries a critical warning. Tick statistics start at `NetworkReady`, so world-loading stalls do not corrupt the serving lifetime's extrema. Vega intentionally does not expose the legacy plugin's global reset/toggle switches because they could hide diagnostic history or alerts from other operations consumers.

Vega monitors top-level `ServerPlugins/*.dll` deployment changes. Administrative hot reload is disabled by default in `config/modules.json`:

```json
{
  "enabled": false,
  "debounceMilliseconds": 750,
  "unloadTimeoutMilliseconds": 5000
}
```

With the switch off, a DLL change produces a visible `restart required` state. With it on, create/change automatically loads or replaces a conforming plugin, delete unloads it, and rename is handled as an unload/load transition. An assembly is hot-loadable only when it directly exports exactly one public, parameterless `IHotReloadableVegaModule`. Use `plugin list`, `plugin reload <name-or-dll>` or `plugin unload <name-or-dll>` for explicit administration; the permission is `server.plugins.manage`.

If a replacement fails during Configure after the old version has stopped, the Modules window and operator log show the cause and the stopped version. Restore the working DLL and its configuration, then use Reload in the Modules window. When cleanup requires a process restart, follow the restart diagnostic.

Every dynamic plugin must declare `[ApiVersion(1, 0)]`. A rejected API declaration preserves the running activation. See the [SDK compatibility policy](plugin-sdk.md#sdk-compatibility-declaration).

An unloadable plugin must register commands through `IHotModuleContext.RegisterCommand` and every hook/resource through `Track` or `RegisterCleanup`. Vega closes the guarded callback boundary, cancels and drains SDK lifetime work, removes tracked registrations in reverse order, calls `StopAsync` and `DisposeAsync`, requests unload of the collectible context and verifies that it was collected. The configured unload deadline bounds waiting for callbacks, cancellation and plugin cleanup; a non-cooperative activation stays degraded and blocks a replacement until retired, but another plugin can still be managed. A static reference or failed cleanup produces `restart required`; Vega does not report a false successful unload. Explicit unload can retry a timed-out activation after its outstanding work finishes. Bundled modules created as `IVegaModule` remain restart-only.

Structured operational events are written independently to the bounded in-memory store, stdout outside headless mode, and `logs/<date-time>.log` when the file sink is available.

Line formatting and file writes run on a single background worker. It flushes available records in batches of up to 128, without waiting for a full batch. The file queue holds up to 16,384 records; if full, new records of any level are dropped from the file only, without waiting on the producer. A file write failure disables that sink for the rest of the process. The sink reports overflow or failure to stderr and reports the total dropped or unconfirmed records on shutdown. On orderly shutdown it stops accepting records and waits up to five seconds to drain; a forced exit or stalled disk can leave records unwritten. The in-memory history and console output are separate; this does not change console logging or add file rotation.

Optional TPS-independent world time is configured in `config/world-clock.json`. It is disabled by default. When enabled, the primary Terraria world is corrected from a monotonic per-world clock only on the game thread; drift above `correctionThresholdSeconds` is corrected and broadcast, while drift above `reanchorThresholdSeconds` is treated as an explicit time change. The overview exposes phase, predicted time, drift, correction count and re-anchor count.

## Command palette and logs

Enter a Vega command such as `serverinfo` or `kick <player> <reason>` in the palette to execute it through the normal `ICommandDispatcher` authorization and application boundary. Commands not owned by Vega are queued to Terraria's native server-console parser, so built-in operations such as `save`, `say`, `help` and `exit` remain available without a second thread reading terminal input.

While the TUI owns the terminal, stdout and stderr emitted by Terraria/native commands are captured line-by-line in the bounded Operations log under source `terraria-console` (stderr is Warning). Individual unterminated lines are capped at 8192 characters. Plain mode continues writing directly to the traditional console.

Local palette actions control only the view:

```text
:pause
:follow
:level warning
:level all
:source lifecycle
:find budget
:clear
:windows
:show <overview|performance|memory|network|players|regions|moderation|modules|logs|chat>
:hide <overview|performance|memory|network|players|regions|moderation|modules|logs|chat>
:layout save
:layout reset
```

Log retention is bounded and filtering supports minimum level, source and text. Pausing freezes the displayed immutable snapshot; it never pauses server execution or log ingestion.
# Local scoped REST

An optional primary-world operations listener binds `127.0.0.1` only (`VEGA_REST_PORT`, `VEGA_REST_TOKEN_SHA256`). Clients send a randomly generated bearer token in the Authorization header; the process retains only its SHA-256 fingerprint. `GET /v1/status`, `/v1/players`, `/v1/network`, `/v1/metrics`, `/v1/scheduler`, and `/v1/world` expose bounded immutable snapshots without endpoints or account secrets. Metrics include CPU time, working set and private memory, total allocations, GC collections and pause duration, plus game-thread pending/dropped work, capacity and scheduling budget. A distinct maintenance token (`VEGA_REST_MAINTENANCE_TOKEN_SHA256`) authorizes typed world and player operations, never arbitrary commands. `rest status`, `rest listusers`, `rest destroytokens` are permission checked; token revocation lasts until restart. The default is disabled, and sandbox processes do not open this listener. See the [project guide](en/project-guide.md).

| Route | Scope | Contract |
| --- | --- | --- |
| `GET /v1/players` | Read or maintenance | Online players include `platform` (reported kind) and `platformReported`; no device/OS verification or endpoint/UUID disclosure. |
| `GET /v1/platforms` | Read or maintenance | Current-world counts by client-reported platform, retaining unknown and unrecognized categories. |
| `GET /v1/world` | Read or maintenance | Current world dimensions, spawn, time, moon, weather, mode and hardmode; no world file identity, seed or file paths. |
| `POST /v1/world/save` | Maintenance | Empty body; existing typed native save operation. |
| `POST /v1/world/time` | Maintenance | JSON `{"isDaytime":true,"timeTicks":12000}`; both fields required, native day/night tick range. |
| `POST /v1/world/weather` | Maintenance | JSON containing one or more of `raining` (Boolean), `rainIntensity` (0–1), `windSpeed` (-1–1). |
| `POST /v1/players/message` | Maintenance | JSON with `slot`, `sessionId`, `message` (1–512 characters). Sends to the observed session only. |
| `POST /v1/players/kick` | Maintenance | JSON with `slot`, `sessionId`, `reason` (1–256 characters). Disconnects the observed session only. |

World and player changes operate only on the listener's owned ready world and return 204 on
success. JSON mutations require `application/json` with a nonempty, known length
of at most 4096 bytes; unknown or duplicate fields and out-of-range values are
rejected. A read token cannot mutate. World snapshot/body reads have a five-second
deadline; native mutations have a 30-second deadline. Unavailable world or
dispatcher returns 503; cancelled/timed-out work returns 504. The native game
thread remains the mutation authority. Each invoked maintenance action is audited
by world, action and outcome without logging credentials or raw request bodies.
World read/time/weather and audit are exercised by the clean deployment smoke.

For player operations, copy `id` (as `slot`, 0–254) and non-null `sessionId` (32 hexadecimal characters)
from the latest `GET /v1/players`. A stale session, reused slot or player in another world returns 404;
the native game-thread operation revalidates the same session at delivery. Messages and reasons cannot
contain control characters. Neither the session selector nor text is copied into the REST outcome audit.

## Typed administration

All `/v1/admin/...` routes require a separately configured **administration token**
(`VEGA_REST_ADMIN_TOKEN_SHA256`), even for reads. It must be distinct from read and maintenance
token fingerprints. Existing maintenance token privileges are unchanged; only the explicitly
configured administration token can access account identities, authorization, moderation or
sandbox administration. The administration token also permits ordinary read/maintenance actions.
`GET /v1/admin/{accounts|groups|regions|bans|mutes|sandboxes|sandboxTemplates}` returns the first page; append `/0`,
`/1`, etc. for a page of up to 100 records with `page`, `nextPage` (or `null`) and `items`.
Account records never include passwords or password hashes. Sandbox records exclude source/instance
file paths and private endpoints. Regions are local to the listener's world; accounts, bans and mutes
use the existing shared persistence services. Catalogs are live snapshots, not stable export cursors.

Typed JSON `POST` routes (prefix `/v1/admin/`):

| Route | Required JSON fields |
| --- | --- |
| `accounts/create` | `name`, `password`, `group` |
| `accounts/delete` | `name`, `revision` |
| `accounts/group` | `name`, `revision`, `group` |
| `accounts/password` | `name`, `revision`, `password` |
| `accounts/culture` | `name`, `revision`, `culture` (nullable) |
| `groups/create` | `name`, `parent` (nullable) |
| `groups/delete` | `name`, `revision` |
| `groups/parent` | `name`, `revision`, `parent` (nullable) |
| `groups/permission` | `name`, `revision`, `permission`, `effect` (`grant`, `deny`, `revoke`) |
| `regions/create` | `name`, `x`, `y`, `width`, `height`, `priority`, `owner` (nullable) |
| `regions/delete` | `name`, `revision` |
| `regions/resize` | `name`, `revision`, `x`, `y`, `width`, `height` |
| `regions/priority` | `name`, `revision`, `priority` |
| `regions/owner` | `name`, `revision`, `owner` (nullable) |
| `regions/flag` | `name`, `revision`, `flag`, `enabled` |
| `regions/access` | `name`, `revision`, `kind` (`member`, `group`), `subject`, `enabled` |
| `bans/add` | `kind` (`name`, `account`, `uuid`, `ip`, `cidr`), `value`, `reason`, `durationSeconds` (`null` for permanent) |
| `bans/revoke` | `id` (GUID), `revision` |
| `mutes/add` | `kind` (`name`, `account`), `value`, `reason`, `durationSeconds` |
| `mutes/revoke` | `id` (GUID), `revision` |
| `sandboxes/stop` | `worldId` |
| `sandboxes/create` | `worldId`, `name`, `template`, `persistence` (`temporary`, `persistent`), `capacity`, `sscMode` (`inherit`, `copyOnEnter`, `isolated`, `disabled`), optional `buildProtection` |
| `sandboxes/reset` | `worldId`, `revision`, `createdAt`, `confirm` (`true`), `template` (nullable) |
| `sandboxes/destroy` | `worldId`, `revision`, `createdAt`, `confirm` (`true`) |

Revisions come from the latest catalog; stale writes return 409. Finite moderation durations
must be between one second and 366 days. Unknown/duplicate fields, wrong types, missing fields and
invalid values are rejected; all mutated records use the fixed actor `rest:administration` and normal
domain validation/audit. Success returns 204, missing targets 404, invalid input 400, conflicts 409,
unavailable worlds 503 and timeout/cancellation 504. Sandbox operations use their existing typed
lifecycle authority and a 120-second operation deadline. Supply a `.wld` leaf filename listed in the
`sandboxTemplates` catalog, from the operator-curated `data/sandboxes/rest-templates/` directory.
Arbitrary source paths and reparse points are not accepted. REST creates managed public-access worlds
with the normal automatic port and module defaults; external ownership and schematic-specific creation
remain explicit console operations. Reset and destruction require confirmation against the current
descriptor `revision` and `createdAt`, validated together under the lifecycle operation gate; this
also prevents stale requests after destroying and recreating a world ID. Reset with `template: null`
uses the existing retained template; replacement sources are limited to the curated catalog. Confirmed
REST destruction rejects external worlds. The HTTP body, account
passwords, ban identities and moderation reasons are not copied into the REST outcome log.

`scripts/Measure-LiveVegaServer.ps1` samples readiness, actual connected-player count, p50/p95/p99 tick duration, GC/process/network counters and scheduler depth into a timestamped CSV through the local read API. Supply the read bearer token in `VEGA_REST_READ_TOKEN` in the measurement process. Its `-MinimumPlayers` gate fails qualification if any measured sample falls below the requested connected-player count; loopback transport peers alone do not count as in-game players.

## NPC spawns and world events

Set `defaultSpawnRate` (0–60000, default 600) and `defaultMaximumSpawns` (0–200, default 5) in `config/server.json`. Each world process applies both values when its world is ready. `/reload` rereads them. `/spawnrate` and `/maxspawns` display or change the live values. The argument `default` restores 600 or 5 for the current run. Save persistent choices in the configuration file. A lower spawn-rate denominator increases the frequency of native NPC spawn attempts. Set the maximum to zero to suppress ordinary spawns.

`/worldevent fullmoon` starts a full-moon night. `/worldevent bloodmoon` toggles the blood moon. `/worldevent meteor` attempts native meteor placement and reports a refusal if Terraria cannot place one. The stock client consumes `/bloodmoon` as emote 18 before it sends chat to the server. `/worldevent invasion frostmoon 5` starts a moon event at wave five. `/worldevent invasion` stops an active conventional invasion or the Old One's Army. A conventional invasion start follows Terraria's eligible-player requirement.

`/hardmode` toggles native hardmode. Turning it off keeps tiles already converted by Terraria. Set `disableHardmode` to `true` in `config/server.json` to prevent native hardmode starts when the server loads the world.

## Command lookup and global bans

Use `/help [page]` for the commands available to the current player. `/help who` opens help for `/playing`. `/aliases who` shows the other names of `/playing`. The server console accepts these commands without the leading slash.

`/who` (also `/online` and `/playing`) groups players by server. The current server comes first, followed by directly connected peers whose worlds are ready. Each server includes its active sandboxes. Use `/who 2` for the next page. With `vega.admin.seeplayerids`, `/who -i` shows slot numbers only for players in your current world. A dash means nobody is online, and an ellipsis means only the count is available.

`/ban add Alice "spawn griefing" 2h` bans the connected player's available account, UUID and IP identifiers. Each identifier gets its own numeric ticket. Add `-n` to select the character name explicitly, or use `/ban add name:Alice "spawn griefing" 2h -e` for an exact identifier. Other exact prefixes are `acc:`, `ip:` and `uuid:`. Read a ticket with `/ban details 1` and revoke it with `/ban del 1`. Sandbox processes sharing the same database see the same tickets. Replication between independent databases uses the original global ban ID and assigns an administrative number in each database.

Use `/bt addrange 100.100.100.* "chat spam" 1h` to ban a range for an hour. Check a matching address with `/bt info 100.100.100.42` and remove the range with `/bt delrange 100.100.100.0/24`. Omitting the duration makes a range ban permanent. See [IP range bans](terraz-administration-compatibility.md#ip-range-bans) for masks and permissions.

## GeoIP in player inspection

Place a MaxMind country database at `config/GeoIP/GeoLite2-Country.mmdb` and optionally an ASN database at
`config/GeoIP/GeoLite2-ASN.mmdb`, relative to the server executable. Restart the process after installing
or replacing the files. The server opens the available files using memory mapping. The `/ui <player>`
command resolves the effective client address and includes the country and ASN when present. These fields
follow the same permission check as the IP address. Lookup runs locally.

## World gameplay and admission

Edit `config/world-rules.json` and restart the affected world process. The key is `primary` or the sandbox's world ID. A `*` entry supplies a complete profile for worlds without their own entry. Omitted fields take their built-in defaults.

| Setting | Default | Effect |
| --- | --- | --- |
| `pvpMode` | `normal` | `normal` gives players control, `disabled` turns PvP off, `always` forces PvP on, and `pvpwithnoteam` also disables teams. |
| `respawnSeconds` | 0 | Ordinary deaths. Zero uses the vanilla timer. |
| `respawnBossSeconds` | 0 | Deaths within 4,000 pixels of an active boss, measured as the sum of horizontal and vertical distance. Zero uses the vanilla timer. Hardcore characters retain their own death rules. |
| `reservedSlots` | 0 | Number of slots within the world's configured maximum reserved for verified accounts with `vega.reservedslot`. |

With `maximumPlayers: 16` and `reservedSlots: 2`, the first 14 players can enter normally. To enter once those places are occupied, a returning player needs an established login for their character name, UUID and effective IP with UUID login enabled, or a server-verified sandbox transfer. First-time players need an open public slot to authenticate. The physical limit remains 16.

## Gameplay action budgets

`config/security.json` contains `actionLimits`. Each positive value sets a per-connection budget for one second. Zero disables that budget. The budgets also apply when the optional distance and spectate checks under `enabled` are disabled.

| Budget | Default | Charged action |
| --- | ---: | --- |
| `chestGetContents`, `placeChest`, `spectatePlayer`, `playerDeathV2` | 2, 3, 2, 2 | Individual packet of the corresponding type |
| `liquidSet`, `massWireOperation` | 60 each | Liquid change or mass wiring request |
| `tileBreak`, `tilePlace` | 0 | Tile and wall removal share one budget. Tile and wall placement, replacement and object placement share another. |
| `tilePaint` | 0 | Tile or wall paint request |
| `tileSquareCells` | 0 | Width × height of each tile update rectangle |
| `projectileUpdates`, `healOther` | 0 | Projectile creation/update or player healing request |

An over-budget packet is dropped. Set `disconnectOnLimit` to `true` to disconnect the sender as well. This switch also applies to the six budgets enabled by default.

## Sandbox lifecycle and player policy

Use the world row’s context menu in the TUI or an authorized Plugin SDK sandbox controller to start and restart a sandbox. Creating a sandbox, loading the catalog and resetting a world leave stopped worlds offline. A verified live backend can be reattached after a supervisor crash. An exited backend waits for an explicit start. Sandbox creation accepts `buildProtection` with `globalDisabled`, `spawnProtected` and `spawnRadius` (1–1000 tiles). Subsequent build commands persist their settings in the catalog. The primary world uses its entry in `config/world-rules.json`.

In `authentication.json`, `allowRegisterAnyUsername` defaults to false and `allowLoginAnyUsername` defaults to true. Each setting enables the two-argument form of its respective command. The one-argument form uses the character name.

In `security.json`, `maxDamage` and `maxProjDamage` default to 20000. NPC strikes at the limit and PvP hits against other players or projectile damage above the limit are dropped. The damage bypass is `vega.ignore.damage`. With `preventDeadModification` enabled (default), dead players’ building, painting and wiring requests are dropped.

## Per-launch file logs

Every launch opens a new UTF-8 text file named `yyyy-MM-dd_HH-mm-ss.fff.log`. A numeric suffix prevents collisions. Sandbox worlds use their own log directories. Lines use server local time, severity, source and message. Line breaks and control characters are replaced with spaces. Critical events are also persisted synchronously to `*.critical.log`.

The join record contains the client IP resolved by the connection boundary. Only trusted forwarding peers may supply that address. Anyone with access to the file or a download can read it. Restrict filesystem access and grant `vega.operations.logs` only to trusted administrators. The Telegram bot sends the original bytes in a private conversation. Legacy JSONL files remain readable.

## Survival character readiness

Set `holdGuestsAtSpawn` in `config/primary-character-persistence.json` only on a server with SSC enabled. The default is false. Ordinary unbound connections on that server remain at spawn with temporary immunity and no NPC targeting until login and character delivery. Chat and authentication stay available. Account logout restores the hold.

Authoritative SSC uses the client echo of CustomServerAck (165) after synchronizing the character. The marker belongs to a specific connection, character and authentication session. An unanswered marker triggers one resync after five seconds and a disconnect after ten seconds. A stale initial character cannot overwrite a saved character while the acknowledgement is pending. The echo only confirms packet delivery. It does not validate item ownership or prove that a client is trustworthy.

Inventory updates reach native validation and the game thread. Vega suppresses only a consecutive, identical broadcast of an inventory slot in the same tick, after the previous broadcast completed. Direct corrections, different clients and changed values are delivered. Distant player updates keep their existing interest filter.
