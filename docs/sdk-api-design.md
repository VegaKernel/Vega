# Plugin SDK contract redesign (post-RC7)

## Public design

* The normal plugin is one class deriving from `VegaPlugin` and overriding
  parameterless `Configure`. Common capabilities are protected properties;
  explicit module identity and dependencies are retained because they are
  deployment metadata, not inferred from reflection.
* `PluginPlayer` is an immutable, activation-bound session observation.
  Lookup and world entry return it; ordinary player actions no longer require
  the player parameter or an exposed actions registry. `Snapshot` remains
  the explicit advanced read model, and `Refresh` does not follow slot reuse.
  `Players.Snapshots` is the native detached bulk-read path. A published
  online list is reused rather than rematerialized repeatedly.
* Delegate registration uses the existing command dispatcher and execution
  guard. The readonly command context carries the exact caller where available,
  plus arguments, syntax and localized reply helpers. Console callers have
  no player. Explicit low-level handlers remain for advanced command integration.
* Chat, authentication, commands, players, NPCs, regions and tiles expose
  separate event surfaces. These are interfaces of the same existing scoped
  subscription owners, not independently scheduled event buses. Notification
  and restrictive policy semantics are unchanged.
* Configuration and durable collection metadata is bound when opening them;
  service metadata is bound to the address and schema version. Calls resolve
  the current provider, not another plugin's object. Atomic conditional document
  commits remain the mechanism for multi-record writes.
* The host still owns timers, queue limits, cancellation and worker results.
  A task label is optional, and the throwing fire-and-forget I/O variant is
  removed from the public contract. Readiness and non-overlapping periodic I/O
  are host-owned lifecycle operations.
* World editing shortcuts compose the existing world capabilities, preserving
  the expected-snapshot compare-and-apply boundary. Section receipts are used
  for undo and redo. Selection intercepts one validated single-cell interaction;
  journal projection avoids duplicate object-footprint edits. No new mutable
  native state or alternate mutation path is exposed.

## JSON and hot reload (original RC8 design)

Per-activation JSON options alone did not pass the collectible assembly unload
test with reflection-serialized plugin DTOs. The runtime retains reflection
metadata (see [dotnet/runtime#65323](https://github.com/dotnet/runtime/issues/65323)).
Vega therefore requires explicit source-generated type metadata for DTOs
declared in a collectible plugin, rather than using private runtime APIs to
clear global caches. Shared non-collectible types can use implicit metadata.
The metadata is specified once when opening a managed config or typed collection.
On retirement, configuration entries and activation-specific serialization
options are released after tracked operations and diagnostics have drained.

## Migration

This is an intentional experimental SDK breaking change. Recompile RC7 plugins
against the exact new release package. Public action and activity registries
are not maintained as compatibility APIs. The underlying native contracts
remain internal to the host so existing game-thread and world checks are
preserved. See the [SDK guide](plugin-sdk.md) and [Russian guide](ru/plugin-sdk.md).

## Qualification (2026-12-01)

* Release solution build: successful, zero errors; existing MonoMod target warning.
* Full solution tests: 34 architecture and 1,142 runtime tests passed. Ten
  database integration cases skipped because their MySQL/PostgreSQL fixtures
  were not configured. Hot-reload tests include the independent 32-generation
  fault soak and collectible typed configuration/storage metadata.
* Template source compiled against the produced SDK and Contracts assemblies.
* Task pressure: 2,048 requests, eight admitted and eight applied while capacity
  was held. Result-delivery test: 256 admitted, computed and applied.

Ordered ABBA comparison to RC7 commit 708d5f5c, Release, 5,000,000 calls and
100,000 warmup calls per measurement, same SDK benchmark harness including the
new delegate test. Values are the means of two runs per version in ns/call:

| Path | RC7 | Redesigned |
| --- | ---: | ---: |
| Guarded raw command | 60.23 | 59.39 |
| Guarded command delegate | 63.64 | 70.89 |
| Guarded player join | 28.63 | 30.61 |
| World-event empty probe | 9.74 | 9.46 |
| Guarded world notification | 80.80 | 79.50 |
| Guarded world policy | 51.56 | 51.49 |
| Capability access | 25.33 | 25.11 |

All listed measurements allocated zero bytes. The new delegate resolves the
exact caller and constructs a readonly command context, costing about 7.25 ns
in this console no-op benchmark. The player join difference is about 2 ns.
These are SDK microbenchmarks, not evidence of unchanged native 255-player TPS.
The new session handle is materialized only when a plugin requests or receives
one; the immutable bulk snapshot path remains available. A full native load
comparison and external plugin migration are separate release qualification.


## Second pass: advanced capability contracts

* Personal overlays accept an exact `PluginPlayer` directly; group overlays
  use `player.Observer`. Optional air masking and virtual object defaults
  replace duplicate overloads. Read-only signs remain the default.
* The widget API shows panels through the existing FakeProvider owner.
  Button callbacks receive the exact player; drag callbacks retain coordinates
  and player identity. A single lazy guarded tick subscription dispatches
  bounded round-robin work, with no new timer or scheduler. Disposed panels
  are removed from the ownership list rather than retained until unload.
* The existing owned native actor adapter implements the SDK-specific
  `IPluginNpcActor`. Player interactions no longer require raw snapshots.
  Movement conveniences build the existing native intent and preserve
  authoritative NPC identity, collision and transactional revisions.
* Custom recipes belong to a plugin, not the online-player directory.
  `CustomItems.Instances` accepts session handles and retains durable account
  generation checks. No physical/virtual item identity is conflated.
* Cluster topics bind type, version and name once, as with typed services.
  REST registration uses callback-first signatures and activation-scoped
  metadata. Retired hosts report neither cluster availability nor peer data.
* Sandbox creation offers a short entry point with an explicit access policy;
  the full request remains for non-default creation settings. An unused
  public fallback context was removed. Operator pages and privileged debug
  contracts were audited and left explicit: collapsing authority or diagnostic
  distinctions would not improve an ordinary plugin.

### Second-pass qualification

Release solution build and all enabled tests passed: 34 architecture tests,
1,143 runtime tests, zero failures; the same ten external database integration
cases were skipped. The widget regression covers automatic click and drag
dispatch, slot reuse, callback fault isolation, manual disposal, unload, and
an allocation budget of at most 4 KiB over 10,000 idle panel ticks after
warmup. The idle button/gesture polling path no longer constructs captured
delegates per poll. Sandbox creation is checked without invoking Start.

A repeated ABBA comparison with RC7 (same 5-million-call SDK harness) gave:

| Path | RC7 ns | Final SDK ns |
| --- | ---: | ---: |
| Guarded raw command | 61.36 | 60.84 |
| Guarded command delegate | 64.23 | 72.53 |
| Guarded player join | 30.51 | 29.00 |
| World-event empty probe | 9.84 | 9.49 |
| Guarded world notification | 79.58 | 81.10 |
| Guarded world policy | 51.95 | 51.61 |
| Capability access | 25.15 | 27.14 |

All measured paths allocated zero bytes. Task pressure admitted and applied
eight out of 2,048 held-capacity requests and delivered all 256 admitted
results in the separate delivery test. These are SDK measurements; the
native 255-player multiplayer release qualification remains separate.


## RC14 follow-up: asynchronous SDK

The authoritative thread boundary remains unchanged. Synchronous policies cannot
await; direct async-void delegates are rejected when registered/admitted (not
on each event dispatch). This is a runtime guard, not a general-purpose static
analyzer: plugins must still not hide untracked work behind a synchronous wrapper.
Player world-entry notifications can opt into the bounded worker scheduler.
Admission failure is logged, and such notifications are best-effort rather than
mandatory gameplay policy.

Commands receive the activation cancellation token automatically. Retirement
closes callback admission, cancels and joins work, runs the module stop hook,
then releases registrations/resources and disposes the module. Local synchronous
configuration/Storage persistence remains usable in the stop hook; new gameplay
and background work is not admitted.

Background-only I/O now completes without requiring an artificial result or
a game-thread post; result-bearing I/O retains the existing delivery contract.
Periodic I/O can opt into an initial execution at readiness, avoiding separate
ready and periodic tasks that can overlap. Managed configuration saves/reloads
use the tracked worker path. Player actions use the same tracked cancellation
and admission path as other scoped actions (64 per activation, 256 across
the host). The fast world-operation counter remains separate.

### Qualification (2026-12-04)

Release solution tests: 34 architecture and 1,208 runtime tests passed, zero failures;
12 external integration cases skipped. The regression suite checks stop-hook
persistence, command cancellation, direct async-void rejection, background-only
work, async notification retirement, atomic config validation and shared scope admission.

ABBA comparison against RC14 commit 3d1dc703, .NET 11 Release, 5,000,000
calls and 100,000 warmup calls per run. Means of the two runs:

| Path | RC14 ns/call | Updated ns/call |
| --- | ---: | ---: |
| Guarded raw command | 61.60 | 62.78 |
| Guarded delegate command | 74.47 | 72.51 |
| Player join hook | 28.07 | 28.23 |
| Guarded world notification | 79.16 | 79.61 |
| Guarded world policy | 52.67 | 52.13 |
| Capability access | 27.08 | 27.39 |

All measured paths allocated zero bytes. Existing I/O pressure admitted/applied
8 of 2,048 requests; all 256 admitted delivery-test results were applied.

The new `--background-only` benchmark compares the old dummy-result idiom
with the new background-only API in the same executable, in ABBA order.
20,000 sequential immediately-completing jobs per measurement, 1,000 warmup,
inline result dispatcher (a best case for the old delivery path):

| Mean | Dummy result | Background only |
| --- | ---: | ---: |
| Elapsed ms | 51.06 | 30.11 |
| Allocated bytes | 20,960,504 | 13,440,540 |
| Game-thread posts | 20,000 | 0 |

This microbenchmark measures scheduler overhead, not native simulation TPS,
real disk/HTTP latency, or arbitrary plugin code. A representative native
multiplayer workload with async plugins is still an open qualification item.


## Automatic plugin JSON (RC14 follow-up)

A private System.Text.Json instance and a small serializer implementation are loaded
inside the plugin's own collectible ALC on demand. The shared SDK has no public
JsonTypeInfo/JsonElement dependencies: typed values are serialized inside the
activation and wire/storage payloads are strings or UTF-8 bytes. This is why
the public managed config/data/storage/REST/service/topic contracts no longer
take metadata. JSON uses Web defaults and indented output. Standard plugin
attributes resolve against the same private JSON assembly. Six closed
contract types with host-owned JSON attributes (ServerId, ClusterServerRole,
PluginClusterNotification, AccountSnapshot, MuteSnapshot, GlobalBanCreated) use the host's ordinary serializer via explicit
converters; no plugin-owned objects are passed to that serializer.
Plugin configuration retains validation, atomic writes and revision semantics.

The private serializer is lazy, not created for plugins that do not use SDK JSON.
Retirement discards the serializer session and unloads the same owning ALC.
No public serialization abstraction or new external NuGet dependency is needed.
DEBUG JSON arguments and patches use raw JSON text across the SDK boundary.
The RC14 experimental SDK binaries must be rebuilt.

Qualification: default-context System.Text.Json and Newtonsoft.Json both retained
the fixture ALC in a standalone .NET 11 probe. Private System.Text.Json reclaimed
both simple and nested fixtures. The real hot reload regression exercised
unannotated plugin DTOs, nested collections, plugin JsonPropertyName/JsonIgnore,
host ServerId, enum and sensitive-field ignore annotations, managed config/storage, document mutations and
typed service/REST payloads. The 32-generation independent fault soak reclaimed
all 33 retired contexts.


Release qualification: 35 architecture and 1,208 runtime tests passed, none
failed; 12 external integration tests were skipped. The complete soak ran in
8.05 seconds, with 33 reclaimed contexts and no stale callbacks. Local unified
package and server publish both include the small private serializer bridge.

A standalone 16-live-ALC probe (same nested DTO, ABBA, forced full collection,
one serialize/deserialize per context) compared source generation in a basic
collectible ALC to the actual isolated serializer loader. All 16 contexts
were reclaimed in each run. Mean live private-byte delta: 6.52 MB vs 12.65 MB;
managed heap: 0.36 MB vs 1.03 MB. Initialization and round-trip time:
0.85 s vs 3.92 s for 16 contexts. This measures cold startup and approximate
memory cost, not steady-state JSON throughput or native TPS; the isolated path
also includes activation-loader and bridge initialization. The process can
retain allocated heap segments after collectible contexts are reclaimed.


Repeat of the SDK hot-path ABBA after the serialization changes, against
RC14: delegate command 71.62 ? 70.77 ns, player join 28.43 ? 27.14 ns,
world notification 80.23 ? 79.71 ns. No measurable hot-path regression
in this microbenchmark. Native TPS was not measured by these probes.
