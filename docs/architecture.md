# Vega architecture

Vega is an independent modern server framework/runtime for Terraria. It is not a compatibility-preserving TShock rewrite.

TShock remains an important source of production behavior, requirements, security lessons and regression scenarios. Its public shapes are not architectural constraints.

## Dependency direction

```text
Terraria -> TerrariaRuntime -> Vega.Terraria -> Vega.Contracts
                         ^                  ^
                         |                  |
Vega.Runtime ------------+------------------+
     |                    |                  ^
     +-> Vega.TerminalUI -> Vega.Operations-+
     +-> Vega.Cluster -----------------------+
     +-> Vega.Sandboxes ---------------------+
     +-> Vega.Backups -----------------------+
     +-> Vega.Core --------------------------+
     +-> Vega.Regions -----------------------+
     `-> Vega.Modules -----------------------+
```

Project names may evolve, but these boundaries are normative.

### Vega.Terraria

Owns Terraria and TerrariaRuntime integration:

- instrumentation/patch entrypoints;
- translation between Terraria objects and Vega contracts;
- game-thread scheduling;
- network/runtime integration that necessarily knows Terraria;
- world loading integration.

Terraria and TerrariaRuntime types stop here.

### Vega.Runtime

Owns process-level hosting:

- bootstrap and shutdown;
- composition root;
- module discovery/registration/lifecycle;
- readiness state machine;
- startup telemetry and performance budgets;
- operational hosting concerns that are not Core behavior.

`Program.cs` is the bootstrap only: it installs the runtime assembly resolver before entering `RuntimeHost.Run`. The explicit composition root has typed stages, in this order: launch/world preparation, process foundation, admission and sandboxes, world services and restartable modules, identity, character persistence and packet policies, administration, operations, plugins, dashboard, and native host execution. Stage outputs are private typed records, not a general service locator. Each successful disposable registration is retained by the startup resource scope and released in reverse construction order on an early return, failure or normal shutdown. Native tile storage still encloses the entire host lifetime. See [runtime decomposition audit](code-complexity-metrics-runtime-2026-11-27.md).

### Vega.Contracts

Contains implementation-independent contracts, identifiers, DTOs, snapshots, events and capability interfaces.

It must not reference Terraria or TerrariaRuntime.

### Vega.PluginSdk

Contains the thin external-plugin entry point and five curated capability facades over Contracts. It must not reference Core, Runtime, Terraria, TerrariaRuntime, UI, packet-worker internals or a universal service locator. Core implements the host side; plugin behavior still uses the same authoritative Contracts services.

### Vega.Core

Owns server/application behavior independent of the Terraria implementation boundary.

Core must not know about:

```text
Terraria.Main
Terraria.Player
TerrariaRuntime
reflection-based compatibility bridges
mutable integration globals
```

World/player state enters Core through explicit contracts, immutable snapshots and scheduled capabilities.

### Vega.Regions

Owns the complete region application slice above persistence: the authorized command surface and hot-path packet ACL decisions. It depends on `Vega.Contracts` and typed Multiplicity packet views, not Core, SQL, Terraria, Operations or UI. `Vega.Persistence` retains relational storage and baseline-schema ownership; `Vega.Terraria` retains chest/tile-entity position adapters; Operations consumes immutable region contracts directly.

### Vega.Operations

Owns toolkit-independent operational projections, bounded structured logging, cheap sampled metrics and safe action routing. It consumes stable Contracts/application services and never owns authoritative Terraria state.

### Vega.TerminalUI

Owns the optional XenoAtom.Terminal.UI host, rendering and view state. XenoAtom.Terminal.UI types are contained to this project. The UI consumes immutable operations snapshots and routes commands through the normal application boundary; it does not reference Terraria or TerrariaRuntime.

### Vega.Cluster

Owns optional cluster dispatch, duplicate detection, observability, reference transport infrastructure and scenario adapters. Typed message contracts live in `Vega.Contracts`; concrete transports do not. A standalone runtime composes an unavailable client and keeps local operation independent from remote availability. See ADR 0019 and [`docs/cluster.md`](cluster.md).

### Vega.Sandboxes

Owns the primary-process catalog, immutable template materialization, lifecycle supervisor, authenticated TRPC local pipe endpoints, signed discovery heartbeat and transfer-ticket routing for isolated worlds. Each active sandbox runs a complete `Vega.Server` backend with its own Terraria state and game thread. Typed control requests (including a dedicated, bounded operator transfer lane), sampled immutable status with a signed world-scoped player roster, and bounded versioned plugin notifications cross process boundaries; gameplay uses either direct local socket handoff or trusted Dimensions proxy routing. A backend never creates another control plane. See [`docs/sandboxes.md`](sandboxes.md).

### Vega.Backups

Owns scheduled/manual deployment archive orchestration, atomic publication, retention and redaction. It depends only on backup/world-save/database snapshot contracts; `Vega.Terraria` implements the world consistency barrier and each `Vega.Persistence` provider owns its database capture. Backup policy does not belong to Core. See [`docs/backups.md`](backups.md).

### Vega modules

Modules consume Vega-native contracts and lifecycle APIs. Existing TerraZ plugins are ported deliberately; neither binary nor source-level TShock compatibility is a target requirement.

`Vega.Modules.Pvp` consumes packet, player-combat and session-state capabilities for ordered PvP policy. Custom item recipes are activation-owned in the Plugin SDK; `Vega.Terraria` performs exact-session native item delivery, including bounded transient world-item stats. Temporary PvP state follows `PlayerSessionId` lifecycle and is disposed on disconnect; it is not attached as a universal bag to player/domain models. See [`docs/extension-state.md`](extension-state.md).

TShockAPI, TSAPI and their hook/command/plugin compatibility surfaces are not present in the executable path, solution or active source tree. The completed migration ledger and superseded compatibility scaffolding have been removed; architecture tests prevent those runtime dependencies from returning.

## TerrariaRuntime

TerrariaRuntime remains the low-level instrumentation/patching layer directly above Terraria. It is intentionally isolated from Core and Contracts.

## World model

World-specific APIs use explicit `IWorldContext`/`WorldId`-style boundaries. Core does not assume one global `Terraria.Main` world.

This preserves the option to change world loading, metadata, indexes, sandbox hosting or runtime integration without redesigning Core.

## Threading

Mutable Terraria state is game-thread-only.

SQL, HTTP, file I/O, serialization and pure computation may run away from the game thread. Results that change Terraria state are scheduled back to the relevant game thread. Large mutations should use time slicing where practical.

Concurrency is used only where work is genuinely independent and safe.

## Startup and readiness

Startup performance is an architectural invariant defined by ADR 0017.

Canonical stages:

```text
ProcessStart
  -> Bootstrap
  -> RuntimeReady
  -> ModulesRegistered
  -> WorldLoading
  -> WorldReady
  -> NetworkReady
  -> BackgroundWarmup
  -> FullyWarmed
```

`NetworkReady` is the user-visible readiness point. `FullyWarmed` must not normally block the server from appearing online.

Terraria world load time is measured separately from Vega startup overhead.

## Module lifecycle

Registration is synchronous and cheap. It declares services, commands, handlers and startup work; it does not perform blocking I/O or warmup.

Startup work declares the readiness barrier it blocks:

- `RuntimeBarrier`;
- `WorldBarrier`;
- `NetworkBarrier`;
- `Background`;
- `Lazy`.

The runtime times each stage/module and warns when configured budgets are exceeded.

## Protocol and validation

`TZ.Multiplicity` remains the typed Terraria wire-protocol dependency where applicable. Protocol parsing and pure validation should remain separable from enforcement and mutable game state.

## RC1 runtime boundaries

The game-thread dispatcher keeps ordinary posts and cooperative steps in their original FIFO. An independent host control lane reserves up to 32 additional entries (one per 16 normal entries, minimum one). Ban enforcement rechecks the target session and any account binding when its control action executes. With both lanes backlogged the scheduler serves one control action for every three ordinary steps, including across ticks. Both lanes share the existing step and time budget. A running callback must return cooperatively. The scheduler endpoint exposes pending work, capacity and the age of the oldest queued entry in each lane. [Dispatcher](../src/Vega.Terraria/Threading/TerrariaRuntimeGameThreadDispatcher.cs)

The server injects world, inventory and sandbox capabilities into each plugin activation. Retirement closes admission, cancels the activation and drains accepted work before releasing registrations. A facade retained across hot reload still refers to its original activation. The host shares one task budget among all activations in its process. Plugins can use `TryRunIo` and `TryRunCpu` to respond to backpressure. A worker holds its admission slot through game-thread application. Retirement detaches pending callbacks and their payloads. Timer ticks coalesce while the previous tick is queued. [SDK task contract](../src/Vega.PluginSdk/PluginContext.cs) · [Task implementation](../src/Vega.Core/Modules/HotModuleRegistrationScope.Tasks.cs)

| Resource | Per activation | Per server process |
|---|---:|---:|
| Admitted I/O operations | 8 | 64 |
| Admitted CPU operations | 4 | 32 |
| Queued plugin callbacks | 32 | 256 |
| Repeating timers | 16 | 128 |

A delayed sandbox admission holds only its own handshake while the ticket and SSC transaction complete. The result can enter the native pipeline only if the connection still owns the slot and the admission policy is current.

New sandbox configurations use the selected database for SSC. SQLite, MySQL and PostgreSQL persist character payloads by account and world. The database transaction couples revision checks, lease consumption and changes to both ends of a transfer. Identical checkpoints avoid the shared revision counter. Existing JSON installations retain their backend until an explicit offline migration. [SSC migration and operational details](sandboxes.md)

A permission check uses a single published snapshot of online memberships, group inheritance and temporary roles. A dedicated worker reads all three in one transaction. Polls start 450 ms apart on MySQL and PostgreSQL, 650 ms on SQLite, with at least 50 ms between slow polls. A successful poll postpones a one-shot timer. If the last database observation reaches 750 ms, the timer can start one independent read using the known account IDs, even if the session observer is blocked. That read recomputes membership, group rules and leases in one new transaction. It cannot replace a concurrently published or invalidated snapshot. Permission checks only read the published view. Privilege checks fail closed once the observed snapshot is one second old. Lease expiry is also checked against the time of the individual decision. The `Vega.Authorization` meter exposes `vega.authorization.snapshot.age` in seconds, `vega.authorization.refresh.failures` and successful fallback reads in `vega.authorization.refresh.recoveries`, plus `vega.authorization.refresh.duration` in milliseconds. During a temporary outage only the chat style can survive for up to 10 seconds from observation. A session can hold one command for up to 1.5 seconds. The server checks the session, world and authentication epoch before dispatching it under fresh permissions. An explicit invalidation discards the old snapshot immediately. [Authorization refresh](../src/Vega.Persistence/Relational/AuthorizationSnapshotRefresh.cs)

SceneRuntime serializes visible overlay selection and virtual container mutations under the world scene lock. Gesture state and entity visibility already have dedicated owners. Virtual sign sessions own pending reads, edits and client index reservations. Removing a provider releases its active presentation while the old client index stays reserved until a canonical sign read confirms reuse or the player disconnects. [Sign sessions](../src/Vega.Core/Scenes/SceneSignSessions.cs)

### Comparative measurements

Windows Release measurements used the same driver, warmed-up code and alternating baseline/candidate runs. Each comparison below measures its named operation. The SSC comparison uses the same two processes, eight writers per process, 2,048-byte payloads and full readback with each backend.

| Operation | Baseline | RC1 candidate |
|---|---:|---:|
| Control action with 4,095 ordinary actions ahead, 64 steps per tick | 64 ticks | 1 tick |
| Post and drain an empty ordinary callback, median | 38.54 ns | 41.48 ns |
| I/O accepted from one plugin while 2,048 requests wait on a closed gate | 2,048 | 8, all 8 applied |
| SDK world and inventory facade access, median | 43.46 ns | 22.37 ns |
| Native inventory capture of a connected player, median | 2.619 µs | 2.638 µs |
| SDK call into an empty inventory backend, median | 25.63 ns | 66.73 ns |
| Permission check for a logged-in account, median | 159.55 ns | 151.65 ns |
| Same check with a temporary role, median | 164.20 ns | 154.75 ns |
| Changed SSC checkpoints, 32 players, median of slower process | 24.20 ms (JSON) | 20.33 ms (SQLite) |
| Changed SSC checkpoints, 255 players, same statistic | 454.61 ms (JSON) | 145.64 ms (SQLite) |
| Unchanged SSC checkpoints, 255 players, same statistic | 82.86 ms (JSON) | 11.54 ms (SQLite) |

The ordinary dispatcher callback cost 2.94 ns more in the isolated single-producer run, with zero measured managed allocations on either build. A second series using four simultaneous producers ranged from 162–229 ns per callback on the baseline and 166–245 ns on the candidate. That series includes thread synchronization and showed substantial run-to-run variation. Native inventory capture allocated 1,824 bytes per snapshot in both builds. The activation lifetime check adds about 41 ns on the empty backend. Both permission checks allocated zero managed bytes per call in both builds. On the delayed UUID admission regression, the baseline blocked the independent session for the test's three-second deadline. The candidate completed both slot-isolation cases in 29 ms combined.

In the full native world A–B–B–A comparison both builds ran 255 synthetic players on the same world with the production ordered TCP transport. Each run covered 600 verified updates after 300 warmup ticks, 25,500 movements, 5,100 boss hits and 1,275 chat messages. The harness verified payload hashes for all 255 connections on each run. The mean of the two run-level p95 busy times per build was 17.42 → 17.28 ms and p99 was 19.60 → 19.59 ms. Busy ticks over 16.67 ms totaled 112 → 86 out of 1,200 per build. Variation across runs exceeded the difference in percentiles. Sustained 60 TPS on this workload remains an open target. [Mixed-gameplay benchmark](../scripts/Measure-MixedGameplay.ps1)

Reproduce the pressure scenarios with Release builds of the benchmark projects and these arguments.

- Run the plugin task burst with `Vega.PluginSdk.Benchmarks --task-pressure`. [Driver](../benchmarks/Vega.PluginSdk.Benchmarks/PluginTaskPressure.cs)
- Measure dispatcher backlog with `Vega.PacketPipeline.Benchmarks --dispatcher`. [Driver](../benchmarks/Vega.PacketPipeline.Benchmarks/DispatcherBenchmark.cs)
- Exercise SSC checkpoints with `Vega.Sandbox.Benchmarks --ssc-checkpoints <json|sqlite> <32|255>`. [Driver](../benchmarks/Vega.Sandbox.Benchmarks/SscCheckpointBenchmark.cs)

## Architectural history

ADRs before 0016 record the TShockNG migration era. They remain useful history, but ADR 0016 supersedes those assumptions and phases 9–10 completed their physical removal.


### Ownership during reload, projection updates and reconnect

`HotModuleRegistrationScope` composes a single SDK activation. Its resource ledger owns reverse-order cleanup. Its work tracker owns cancellation sources, accepted operations and drain signals. Admission and retirement share the activation gate. Concurrent disposal callers join the same completion. `LoadedServerPlugin` owns the collectible context from startup through release. The host serializes replacements and publishes the catalog. Directory watcher status has its own synchronization.

`SceneRuntime` publishes an immutable spatial index per world after a mutation. Tile, gesture and virtual-object hit testing share the same priority and observer rules. Exact-session validation, pending container intents and transfer authorization remain under the scene mutation lock. NPC motion owns detached intent and patrol progress. The actor service retains native slot identity, generation checks and game-thread authority.

SSC reserves the final checkpoint position for an account before capturing the departing character. Other accounts can restore independently. The transfer receipt commits with the character revision, so retry after a write failure or a lost response can resume the original transfer. [Residual SRP audit](rc1-ownership-audit.md)
