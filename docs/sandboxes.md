# Isolated sandbox worlds

Vega runs each active sandbox as a supervised `Vega.Server` process. Terraria globals,
the game thread, entities and world mutation remain process-local; the primary process
only manages descriptors, files, lifecycle and sampled immutable status. A backend
never starts another control plane.

## Configuration and storage

`config/sandboxes.json` defines admission and failure budgets. The defaults allow eight
active backends, serialize starts, require signed readiness within 60 seconds, consider
a heartbeat stale after 15 seconds and allow 15 seconds for graceful shutdown. CPU, working-set and world
image sizes have explicit limits. Temporary worlds default to a 30-minute idle TTL.

Descriptors are atomically stored in `data/sandboxes/catalog.json`. The generated
256-bit `data/sandboxes/control.key` authenticates backend heartbeats and transfer
tickets and must be protected as a secret. Managed instances live at
`data/sandboxes/instances/<WorldId>/world.wld`. Creation and reset copy an immutable
`.wld` template to a staging file, flush it, and atomically promote it; the template is
never modified. A failed reset retains the previous instance and its `.previous`
backup. `external` worlds are never reset or deleted by Vega.

Descriptors record `WorldId`, display name, source and instance paths, temporary,
persistent or external ownership, capacity, public/permission/allow-list access, idle
TTL, SSC policy, build protection, enabled bundled modules, listener port, revision and template hash.
An empty enabled-module set selects the standard bundled modules. Wipe requires explicit selection. Backend command and region
contexts carry the sandbox `WorldId`; accounts, bans and baseline authorization use the
same configured database, while regions and module policy remain world-scoped.

### Level 2 module loading

The primary sends one signed module plan on the parent lifetime pipe, bound to the world and process generation. This happens before world and plugin initialization. Both processes must run matching builds. Only names travel through IPC. The backend uses files already installed in its server directory.

`EnabledModules` selects built-ins by short or full name. `ServerPlugins` selects external DLLs by file stem. A missing or null plugin list inherits normal server discovery. An empty list disables external plugins. An explicit list also limits manual reload and file watching. If plugin loading is disabled globally or a requested DLL is missing, ambiguous or fails to activate, the launch fails. Include required protection plugins explicitly. Each list accepts up to 128 case-insensitively unique ASCII names of up to 100 characters, using letters, digits, underscores, hyphens or internal dots. Paths and the `.dll` suffix are rejected. This controls activation, not the permissions of loaded assemblies.

Sandbox transfer SSC modes are explicit. `Inherit` uses the shared primary account scope,
`CopyOnEnter` seeds a world-local copy and preserves the primary baseline on return,
`Isolated` keeps a world-local character scope, and `Disabled` leaves character authority
to the client. The configured SSC store owns character revisions and short-lived transfer leases;
Terraria capture/apply persists inventory, armor/dyes, banks, trash, loadouts, life/mana,
spawn, appearance and permanent character flags. Conflicting revisions fail closed rather
than overwriting newer state. Periodic and transfer captures are bound to the original
connection session. A final capture is taken synchronously before the native slot reset;
a reconnect for the same account waits for that final write. Other accounts can restore concurrently.
When the hook cannot capture a retiring character, the subsequent login uses the last persisted checkpoint.

On fresh installations `useDatabaseForSsc: true` in `config/sandboxes.json` places characters and transfer leases in the configured SQLite, MySQL or PostgreSQL database. The primary host and its supervised backends share that database. Each account and world has an indexed character row. An unchanged periodic checkpoint reads its row. A changed checkpoint or transfer holds a transaction until the global revision and affected rows are committed.

Existing configurations without this setting continue using `data/sandboxes/ssc.json`. To migrate, stop the primary server and its backends, then run `Vega.Server --vega-migrate-ssc-to-database` against the destination configured in `config/database.json`. The importer preserves every character, timestamp and revision, including the global sequence. Active leases and conflicting destination data block the import. After commit the source becomes `ssc.json.before-database`. Set `useDatabaseForSsc` to `true` before restarting. Both startup and TShock character import check the backend selection.

The `config/primary-character-persistence.json` option (`enabled: false` by default) restores and saves authenticated primary sessions. Both primary persistence modes use the shared primary character scope; opt-in authority sets the native SSC flag, keeps a blank server-owned pending character and checks readiness before gameplay. Non-disabled sandbox SSC modes set the native flag as well. Initial data is server-created rather than implicitly imported from the client inventory. The server-side lifecycle and synthetic migration are tested; stock-client login, restore and cross-world transfer remain qualification gates.

The [stock-client SSC qualification fixture](stock-client-ssc-qualification.md) prepares separate local cases for the actual 1.4.6.1 client, both authority settings and both password modes. Server readiness passes are recorded separately from manual client behavior.

## Lifecycle and commands

The authorized `sandbox` command supports:

```text
sandbox list
sandbox status <id>
sandbox create <id> <name> <template.wld> <temporary|persistent|external> <capacity> [disabled|inherit|copyonenter|isolated] [port] [--antibuild] [--spawn-radius=N]
sandbox create-schematic <id> <name> [base.wld] <file.trschem> <x> <y> <temporary|persistent> <capacity> [ssc-mode] [port] [--antibuild] [--spawn-radius=N]
sandbox stop <id>
sandbox reset <id> [replacement.wld] confirm
sandbox destroy <id> confirm
worldtransfer <exact-player> <target-world>
```

Create/start/stop retries are idempotent. Reset and destroy are explicit, confirmed
operations. Shutdown first sends a typed TRPC graceful-save/stop request; stdin remains a
fallback for an owned backend whose control channel is unavailable. Readiness and two-second
supervisor status polls use a local authenticated pipe. Signed heartbeat files remain
for discovery and restart reconciliation. Stale heartbeats, process
exits, resource pressure and version mismatches are degraded/failed states, not silent
reroutes. Parent restart adopts a live signed PID; orphan instance directories are
reported and preserved for manual recovery.

### Local process transport

Vega reuses the 32-byte TRPC framing from TerraRuntime.Transport over asynchronous
`System.IO.Pipes`, with current-user-only access, fresh mutual HMAC challenges and
instance-specific addresses. Control and plugin notifications are separate endpoints.
Each message uses a bounded request/response exchange: 32 KiB frame cap, 16 KiB plugin
payload, four notification receivers and eight outbound operations per process, finite
timeouts, no automatic retry on ambiguous delivery. No gameplay traffic or arbitrary
command execution is routed through IPC. This is a same-user trusted deployment, not
an adversarial plugin isolation boundary.

Plugins can use `Sandboxes.Messages.Topic<T>()` with the existing typed Topic API.
Send to a `ServerId` containing the world ID (including `primary`); the receiving plugin
must subscribe to the same name/topic/schema version. Callbacks run on the existing
tracked plugin worker scope; no new game-thread mutation path is exposed.
External HTTP/HTTPS cluster peers and Dimensions gameplay routing remain independent.

The [typed REST administration surface](operations.md#typed-administration) additionally supports managed create, stop, reset and destroy through a separately configured administration token. Source selections are limited to the operator-curated REST template directory; reset/destroy require the exact observed revision and creation time plus confirmation, checked under the operation gate. No external world ownership or arbitrary source path is accepted by REST.

`create-schematic` builds a template for a new managed world ID. In the TUI,
open `+ Sandbox`, choose `Browse schematic` and enter the destination tile
coordinates. Leave `Source .wld` empty to generate native terrain, or select
a base world to place the region on a copy of that world. Automatic generation
uses the smallest vanilla world size that fits the specified rectangle.
Choose a destination free of registered objects and active entities.
The supervisor runs a separate native child in a fresh template directory
with a private loopback listener and a random password. It places the
schematic and saves the staged world. Only a
successful child exit and native save completion marker permit descriptor and
instance publication. Failed children and uncommitted instance/template files
are cleaned up after the child exits; if a failed child cannot be terminated,
its incomplete directory is retained for recovery. Existing world IDs and
orphaned instance directories are refused.

Generated native `.wld` templates are retained under
`data/sandboxes/templates/<id>-<unique-id>/world.wld` as the immutable source of
the new managed instance. Normal `start` loads the instance without replaying
the schematic. Normal `reset <id> confirm` copies the generated template, not
the original base. The source base and `.trschem` file are unchanged. Destroy
removes only the instance; generated templates remain available for reset of
other instances or operator recovery. Native `.wld` saves do not persist
dropped world items, so `create-schematic` refuses such input; they can be
materialized separately into a ready idle sandbox. See [schematics](schematics.md)
for supported object types and placement constraints.

For a generated sandbox (`SandboxCreateRequest.Generation`, or **Generate world** in the TUI), creation saves only its descriptor and native generation plan. No template or world file is created until the first explicit `StartAsync`. The ordinary sandbox backend generates and saves the `.wld` in its own process, then keeps running the world. Subsequent starts/restarts load the existing instance unchanged. Reset without a replacement file stops the instance, preserves the previous world as `world.wld.previous`, and leaves it offline; its next start generates again using the original plan (a blank seed and random evil are selected anew). A replacement `.wld` instead switches the sandbox to the file-based workflow. First generation has a 15-minute startup deadline; normal loads retain `startTimeoutSeconds`.

Temporary backends stop after their idle TTL. Persistent instance files are retained;
controller shutdown stops processes and retains world data. Start or restart a world from its TUI context menu or through the Plugin SDK. Loading the catalog, creating a sandbox and resetting one leave the world offline. The supervisor can reattach to an existing authenticated process. A crashed backend awaits an explicit start.

## Routing and security

Transfer admission checks target readiness, capacity and access policy before issuing a
30-second HMAC ticket bound to account, origin, target, nonce and ticket ID. Because
Dimensions packet 67/type 3 carries only host and port, Vega does not expose the ticket
to the client. The source instead writes a short-lived shared rendezvous bound to the
trusted forwarded client IP and exact bounded opaque Terraria UUID; the receiving sandbox must atomically
consume that rendezvous after trusted type-0 forwarding and packet 68. Acceptance is
target-bound and single-use; replay, expiry, wrong target and backend loss fail closed. Shared identity/bans remain server-wide. SSC and world-local region/rule
policy are named in the descriptor rather than inferred from the process.

For competing Dimensions transfers, grant registration reserves a vacancy for that backend
generation before telling the proxy to switch. The reservation covers the gap between
consuming the ticket and reporting the new player count. It expires with the ticket.

For Dimensions transfers, the destination confirms the same session over the authenticated
local pipe after the client has joined and character restoration has completed. A lost reply
only repeats the receipt lookup. If the ticket expires or the caller stops waiting after the
switch, `IsPending` means that the outcome is unknown. Do not retry the move or grant rewards.
The short-lived arrival receipt belongs to the destination process and is separate from the
durable character transaction.

The `Vega.Sandboxes` meter exposes `vega.sandbox.ipc.active`, `vega.sandbox.ipc.busy` and
`vega.sandbox.ipc.timeouts` for outbound requests with quotas. The `operation` tag is
`notification`, `inspect`, `roster`, `move` or `arrival`. Caller cancellation is excluded
from timeout counts. There are six query slots (three per target) and two slots for
operator moves and arrival lookups.

The SSC destination commits both character revisions and a receipt bound to the signed ticket
in one transaction. Until the ticket and lease expire, a matching reconnect can finish admission
after a rollback or a lost commit acknowledgement. Reading a receipt never reapplies the character.
The rendezvous grants one connection, even if two receivers race. Once granted, an ordinary disconnect
requires a freshly issued transfer. Custom ticket services implementing only `ISandboxTransferTicketService`
keep their original single call to `ValidateAndConsume` at admission. Custom stores implementing the
four-argument `CommitTransfer` retain their original commit semantics. Recovery after a lost acknowledgement
requires a non-consuming `ISandboxTransferTicketVerifier` and `ISandboxSscAdmissionStore` for idempotent ticket-bound commits.
Offline migration must wait for unexpired receipts as well as leases.

Dimensions compatibility is disabled by default in `config/security.json`. When
enabled, packet 67/type 0 forwarding is accepted only from an exact
`dimensionsTrustedProxies` IP. Vega preserves both the transport peer and effective
client IP, consumes the metadata packet before Terraria, and rejects spoofing or
malformed addresses. `worldtransfer` sends Dimensions packet 67/type 3 only when the
player connection has trusted-forwarder provenance; a direct client is never told to
switch through this privileged path.

List the immediate TCP proxy addresses in `dimensionsTrustedProxies` on each receiving Vega process and set `isVanilla: false` for the Vega routing server in Dimensions. Apply these settings at startup. The native hook accepts the type-0 address during the handshake after ContinueConnecting and binds it to that connection. The two processes communicate directly through this protocol without a server plugin. A two-client IPv4 loopback test with Dimensions 7.0.0-alpha.3 verified world-data admission and denial by the effective IP allowlist.

Run the parallel checkpoint workload with
`dotnet run -c Release --project benchmarks/Vega.Sandbox.Benchmarks -- --ssc-checkpoints <provider> 255`.
The driver creates two child world processes, runs up to eight workers per process and verifies both
unchanged and changed payloads, final contents, and one winner for a shared expected revision. Use
`json`, `sqlite`, `mysql` or `postgresql`. For external providers use a disposable database in
`VEGA_BENCH_SSC_MYSQL` or `VEGA_BENCH_SSC_POSTGRESQL`. The fixture initializes the schema and writes
run-specific account rows. The time for the first pass includes connection pool warm-up.
Use `--ssc-admissions <provider> <players>` to pre-stage and register a burst of signed SSC transfers
and measure the destination's sequential end-to-end claims, including the durable store commit.

## Operations and capacity baseline

Operations/TUI shows every descriptor and lifecycle state together with endpoint, PID,
players, uptime timestamps, TPS, CPU, working set, instance bytes, restart count,
template revision and TTL. Each backend owns a separate JSONL journal under `logs/sandboxes/<WorldId>/` and a separate live TUI console tab. The supervisor drains redirected streams without copying ordinary backend output into the primary journal, retaining only a bounded pre-readiness stderr diagnostic on startup failure. The selected backend provides read-only player, world, NPC, projectile and dropped-item inspection.

Every backend generation connects to a primary-owned lifetime pipe before loading the world. Abrupt primary exit (including closing the terminal) closes the lease; the backend invokes its normal world-saving shutdown and terminates itself after 30 seconds if shutdown is stuck. No PID-reuse-sensitive polling is required. Normal stop and restart retain their existing behavior.

Each backend launches in `data/sandboxes/instances/<WorldId>/runtime/` with a private `saves/` directory. Mutable plugin configuration/data, chest templates, warps and restrictions live in that runtime's `data/` directory. The executable and read-only deployment config remain shared; account/ban database and authenticated transfer state are intentionally shared control-plane services. Native socket activation/close owns connection metadata lifetime and the dedicated stopping hook withdraws readiness. The native console input encoding is set explicitly for graceful Windows/Linux backend shutdown. Sandbox TCP listeners bind to `127.0.0.1` by default (`backendBindAddress`); change the address only when the trusted proxy deployment requires it.

Whitelist and bans are deployment-wide, including already running backends. The sole whitelist is `data/whitelist.json` next to `data/whitelist.json.lock` at deployment root, not the worker runtime directory. The store serializes updates across processes, and new admissions read the latest committed policy. Existing clients are not kicked merely because the whitelist changes. Active bans use the shared account/ban database and periodic session-bound enforcement. Regions, build protection, warps, restrictions and plugin state remain world-local.

Run `dotnet run --project benchmarks/Vega.Sandbox.Benchmarks -c Release -- 32 4` for
the process-control regression harness. On the x64 .NET 10.0.11 development host, four
fake ready backends with 32 MiB template images measured:

| Workload | Result |
| --- | ---: |
| atomic materialization | 113.2 ms/world |
| signed process readiness | 269.8 ms/process |
| sampled four-world Operations snapshot | 206 us/snapshot |
| graceful process shutdown | 23.3 ms/process |

The harness is the automated control-plane regression gate. A separate published-layout
smoke run used a generated 4200x1200 Terraria 1.4.5.7 world: the real supervised backend
reached `WorldReady` in 3.804 seconds (`Terraria world load` 2.062 seconds), listened on
its assigned port, reported 536 MiB working set through `sandbox status`, and completed
the graceful stop handshake. CI also covers simultaneous-start admission, crash-loop
budgeting, full capacity, low disk, control-plane restart reconciliation and backend loss
while routing. Real-player/NPC soak remains deployment qualification before increasing
budgets; it is not simulated by the implementation benchmark. Snapshots are sampled and
bounded, with no per-tick IPC or world serialization. Single-process multi-world
virtualization remains a deferred research backend and is not a compatibility promise.
