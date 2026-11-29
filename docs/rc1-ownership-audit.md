# RC1 ownership audit

Baseline `061ec04d`, Release, Windows x64, .NET 11. The review followed mutable state from admission through mutation and cleanup. The Roslyn scan groups partial declarations by their enclosing type and counts nested facades and callbacks. The maximum score identifies methods for inspection. It cannot establish whether two operations need the same owner or lock.

| Candidate | State owner after the audit | Atomic boundary retained |
|---|---|---|
| `HotModuleRegistrationScope` | `PluginActivationResources` owns registrations and reverse-order cleanup. `PluginActivationWork` owns task tracking, bounded operations, cancellation and drain. The scope composes SDK facades for one activation. | Resource admission, work admission and closing use one gate. All callers of disposal await the same completion. Work and already-executing callbacks settle before resources are released. |
| `SceneRuntime` | `SceneSpatialIndex` owns a published world's ordered overlays, sparse cells and observer air masks. It serves both tile and virtual-object queries. Gesture tracking, sign sessions and visibility already have state owners. | Scene edits invalidate the projection under the same lock that protects exact sessions and pending interactions. A transfer/open must still validate the visible provider against the current session. Splitting these checks across locks would permit stale clicks. |
| `SandboxSscSessionCoordinator` | `SscJoinSnapshots` owns the capture used by initial import. `SscDisconnectCheckpoints` orders final writes by account. | The closing session reserves its account's write before native capture. The next login waits for that account. Checkpoints, restore and administrative saves share the authoritative session binding and revision checks. |
| `ServerPluginHotReloadHost` | `LoadedServerPlugin` owns an activation and its collectible load context from startup through release. `PluginDirectoryStatus` owns watcher diagnostics. | The host serializes catalog mutations and replacement. A timed-out retirement and its retry share one release task. Persisted diagnostics copy the plugin error text and stack without retaining its exception object. |
| `TerrariaNpcActorService` | `NpcActorMotion` owns validated intent, a private copy of the patrol route and its cursor. Dialogue and quest views remain in `NpcActorInteractionState`. Shop state already has an owner. | The game thread owns native slots and actor generations. The AI callback revalidates the actor and player before applying motion. |
| `TerrariaPlayerBoundary` | `TerrariaPlayerSoundEffects` owns the repeating sound and its session-specific cancellation. Directory, inventory and combat state already have dedicated owners. | The boundary stays the SDK/native adapter. Session closure, world stop and disposal retire effects. A callback queued by a previous effect cannot remove its replacement. |

## Reproduce

Run `scripts/audit-code-complexity.ps1` and inspect the RC1 ownership table. Apply the same analyzer to the baseline source for comparison. Each row covers the owner's entire implementation, including nested types. Extracted owners have separate rows in the report. The direct source project-reference graph is checked in the same run.

For the performance comparison, use identical benchmark drivers with Release assemblies compiled from each revision, alternating A/B/B/A. The scene and SDK microbenchmarks use the same JIT configuration on both sides. `--lookup` runs eight million warmed tile resolutions per process. The scene benchmark also exercises section composition, partial and sparse region hits, virtual chest/sign access and observer churn. The SDK benchmark exposes `--task-pressure` and `--result-delivery`. The latter rejects the first post for each request. Its dispatcher is a controlled fixture.

The final Release solution build completed with one test-project warning about MonoMod target-runtime checking. The full solution run passed **1,107/1,107** tests, with zero skips, using SQLite and local MySQL 8.4.5 and PostgreSQL 17 processes. Targeted fixtures cover close during callback execution, queued result retirement, cross-cell overlay precedence, disconnect ordering and the provider ABI.

### Roslyn results

| Type | Bodies, before / after | Total score, before / after | Peak, before / after | Highest-scoring body after |
|---|---:|---:|---:|---|
| `HotModuleRegistrationScope` | 422 / 411 | 896 / 853 | 17 / 17 | `HotModuleRegistrationScope.PluginActivity.PublishPublicChatAsync` |
| `SceneRuntime` | 163 / 158 | 999 / 940 | 31 / 31 | `SceneRuntime.FreezeVirtualObjects` |
| `SandboxSscSessionCoordinator` | 44 / 41 | 274 / 255 | 30 / 29 | `SandboxSscSessionCoordinator.RunAsync` |
| `ServerPluginHotReloadHost` | 42 / 36 | 141 / 109 | 14 / 14 | `ServerPluginHotReloadHost.StartCore` |
| `TerrariaNpcActorService` | 130 / 127 | 433 / 404 | 32 / 32 | `TerrariaNpcActorService.Create` |
| `TerrariaPlayerBoundary` | 102 / 101 | 324 / 313 | 24 / 24 | `TerrariaPlayerBoundary.lambda` |

The extracted resource/work owners scored at most 5 and 6 per body. The scene index peaked at 13. Both scans reported zero syntax errors and an acyclic source project-reference graph. The largest remaining decisions in scene freezing and actor creation validate a complete definition before publishing it. The SSC poll loop still coordinates restore, checkpoint and close for an exact session. Changing any of these paths requires a state-transition test.

### Measurements

Warmed Release microbenchmarks used one logical processor, disabled ReadyToRun and disabled tiered compilation on both sides. Values are the two-run median per revision. The SDK paths in the table allocated zero measured bytes.

| Warmed path | Baseline, ns | Candidate, ns |
|---|---:|---:|
| `compose_64x64` | 47.70 | 43.27 |
| `region_indexed_1024_mixed` | 36.71 | 30.24 |
| `virtual_chest_resolve_200_observers` | 898.06 | 889.19 |
| `virtual_sign_resolve_200_observers` | 881.34 | 889.57 |
| SDK world capability | 9.08 | 8.84 |
| SDK player joined | 10.80 | 10.63 |
| SDK world event | 30.92 | 30.74 |

* A/B with a transiently full game-thread queue admitted and computed 256 operations on each version. The baseline applied 0 results. The candidate applied 256. The SDK returns the final outcome through `RunIoAsync` and `RunCpuAsync`. During permanent saturation it stops after three delayed retries. Retry never repeats the worker or its external write.
* Hot reload on 256 generations and 127 live replacements took 24.13 s before and 24.11 s after. Replacement median was 21.34 and 20.68 ms respectively, p95 was 23.28 and 23.56 ms. The separate 1,024-generation soak collected all 1,025 load contexts, terminated 1,024 owned threads and cancelled 1,024 I/O operations. It drove 1,536 simulated session reconnects and 3,072 plugin failures through the real loader. The soak measures managed plugin isolation.
* Sequential admission after queuing 255 SQLite transfers took 1,343.8 ms before and 875.7 ms after in ABBA, with p95 per admission of 7.58 and 4.33 ms. At 32 transfers the totals were 103.5 and 101.0 ms. The candidate reuses a parsed rendezvous only when the bytes read under the cross-process lock still match. External ticket/store implementations retain their original interfaces. Recovery of unacknowledged commits requires both optional verification and receipt capabilities. A separate executable built against the baseline loaded the candidate contracts and ran its original custom providers without recompilation, with one validation and one commit.
* A two-process checkpoint run with 255 participants, 2 KiB payloads and up to eight workers per process produced exactly one successful contested write on both MySQL and PostgreSQL. Median time for the slower process's changed checkpoint pass was 286.8 to 273.4 ms on MySQL and 406.4 to 421.5 ms on PostgreSQL. The PostgreSQL samples overlap widely. These local samples do not establish remote database latency.
* The native patrol fixture invokes `NPC.AI` for 64 custom actors for 200,000 ticks after 100,000 warmup ticks. In ABBAABBA the baseline median was 34.71 ns per AI invocation and the candidate median was 31.11 ns, with 88 allocated bytes per invocation on both. Individual candidate runs ranged from 29.78 to 45.85 ns, including one high outlier. All eight processes reported 122,036 direction reversals and the same movement checksum. The original extraction was slower; embedding motion in the actor and indexing its detached waypoint array removed the regression.
* On the 255-client native mixed workload, 49 of 1,200 control ticks exceeded 16.67 ms. Those ticks averaged 18.18 ms, including 10.02 ms in the native update and hooks and 5.75 ms in movement and fan-out. An experimental outbound lock reduced average busy time but moved p99 from 18.49 to 18.74 ms and increased peak queued writes. The production queue keeps its original lock. An isolated dispatcher experiment measured 41.63 vs 41.32 ns per operation, inside the run-to-run spread. It was also reverted.

## Remaining release work

* Qualify SSC transfer, disconnect and reconnect with an unmodified graphical client through the actual proxy. JSON, SQLite and the two loopback SQL servers cover persistence, conflict, lost acknowledgement and retry behavior.
* Profile the native update and movement during long ticks. The 255-client result still crosses the 60 TPS budget. The subscribed native NPC AI hook allocates an original-method delegate and event arguments. Both sides of the patrol benchmark measured 88 bytes per invocation.

## Follow-up on staging and SSC administration

Plugin construction, the single descriptor read and activation share the configured startup budget. Rejected-image disposal has the unload timeout. On timeout or shutdown the catalog stops waiting. A late worker only releases its candidate. The host reserves that DLL path until cleanup finishes and bounds pending paths to eight per host. At capacity new staging requests are declined; loaded modules can still be unloaded. A plugin that never returns can retain its worker and collectible context until process exit.

SSC command authorization captures the invoking account binding and rechecks it at persistence. Bulk save takes a snapshot of player sessions and their account bindings; each target must still match at write time. The coordinator owns native capture, import, the operation gate and revision updates.


The baseline at `0e3c40c6` exceeded a five-second external deadline in all four controlled cases: constructor on startup, constructor on replacement, descriptor on replacement and disposal of a rejected duplicate. The same test DLL exercises the production loader and two real plugin DLLs. With 500 ms timeouts, the four full regression cases completed in 0.59–0.78 seconds. They verify continued management of the healthy module, preservation of the active revision during a failed replacement, and exactly one disposal of the rejected image. The follow-up Release run passed 1,112/1,112 tests with no skips.

An ABBA soak ran 64 generations per process and measured 31 live replacements per run. Baseline medians were 30.18 and 30.11 ms, candidate medians 29.99 and 29.95 ms. Baseline p95 was 35.33 and 39.77 ms, candidate p95 32.89 and 34.80 ms. Every run reclaimed all 65 collectible contexts.
