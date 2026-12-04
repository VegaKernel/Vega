# Level-1 sandbox: native entity presentation boundaries (2026-12-02)

The existing scene layer system can restrict outbound entity packets and
resolve virtual tiles/chests/signs, but until this change a visibility
transition merely filtered future packets. A player already visible to an
observer could remain as a stale client entity after entering a private
layer; a previously hidden player did not necessarily receive a full native
resynchronization when revealed.

## Implemented

- The world-scoped visibility runtime publishes a monotonic revision when
  assignments, observers or player sessions change. No-op updates do not
  create revisions. The connected player can always observe its own state.
- A game-thread-owned `PlayerVisibilityReconciler` computes per-observer
  player hide/reveal transitions at the existing completed-native-tick
  boundary. It retains delivery state for both exact session generations in
  a bounded 255-slot bit matrix. Reusing either slot discards old delivery
  state. Observer changes coalesce to the latest policy.
- Native hide sends targeted `PlayerActive(false)` (packet 14). It does not
  deactivate the server's player object, change its inventory/collision state,
  or disconnect the peer. Native removal packets are always permitted through
  visibility filtering because a recipient may still have seen that slot.
- Reveal reuses the existing **targeted** native `NetMessage.SyncOnePlayer`
  method, restoring the current player profile, movement, enrollment state
  and item appearance to the specific observer without invoking the ordinary
  join announcement/broadcast path. No hidden-state payload is fabricated
  from client data.
- Player slot/equipment (packet 5), platform, loadout, chest-index, projectile
  tracker and dead-player updates now use the same visibility decision as
  the existing player updates. The reveal itself remains subject to normal
  visibility and send policies.
- The planner caps each tick at 256 hide attempts and 4 full reveal attempts.
  Deferred transitions remain bounded by the player-slot matrix. Temporarily
  unready peers retry on later ticks; a new revision recalculates pending
  work. Both current sessions and current visibility are checked immediately
  before applying a transition. Unrestricted/unchanged worlds avoid
  player-directory and layer snapshots in this path.

### NPC and projectile lifetimes

A separate game-thread-owned entity projection now extends the same
revision/recipient policy to native NPCs and projectiles. Its allocated
delivery state is limited to the 200 NPC and 1,000 projectile slots, with
255 observer session slots. It stores native lifetime data separately from
layer ownership; queued indices do not carry mutable snapshots. It plans
only on a visibility revision and uses the same immutable player/layer
snapshots as player reconciliation.

- NPC identity is the native NPC object reference **and** its byte
  generation. Even if the byte wraps, the new object is a different
  lifetime. Targeted removal is a neutral packet 23 with the exact
  generation, life zero and no location or real NPC metadata; no server NPC
  fields are changed. Reveal uses the native targeted NPC synchronization
  and buff state, plus name/home metadata for town NPCs.
- Projectile identity is the full packed native key (spawner, local index,
  generation), pooled native object reference, and monotonically
  increasing allocation epoch while assignments or retained delivery state exist. The epoch protects even key reuse. The ordinary unlayered path needs no epoch increment. Hide
  uses the same silent despawn convention as native Projectile.Despawn;
  reveal uses the native packet 27 for the exact live server slot. A
  client-spawned projectile is never hidden from or replayed to its own
  spawner, which already owns local simulation.
- Existing generated NPC and projectile allocation hook boundaries retire the
  previous scene assignment when a native slot is recycled, before the
  newly allocated entity returns to the spawning caller. Assign a new
  NPC/projectile after its spawn operation returns. Death cleanup retains
  the old assignment until reuse or explicit removal so subsequent old
  deactivation packets are still filtered.
- Packet 29 routing no longer interprets the packet's packed key or its
  spawner-local Index as a native server slot. It resolves the full key
  through the current native lookup. For a restricted finite projectile
  removal, observers who cannot see it receive only a silent key cleanup;
  native silent cleanup itself is not suppressed. A hidden inactive NPC
  update similarly sends a neutral removal to an exact current observer
  rather than exposing its native position/type.
- Ordinary inbound NPC interactions (talk, catch, buff add/removal and
  name/home identity) now use the same scene visibility policy. Closing
  a conversation remains allowed. Player-owned projectile destruction
  retains the ordinary ownership/structural policy instead of comparing
  a client-local key index to a server-native slot.
- Entity reconciliation is independent of player reconciliation and
  limits sends to 128 hide attempts and 32 reveal attempts per tick;
  player budgets remain unchanged. Both the owner exclusion and exact native
  lifetime/session identities are checked immediately before a send.
  Neutral removal bytes are encoded once per native wire identity and reused immutably across recipients (a bounded, lazy slot cache). Temporarily unready recipients retry in subsequent ticks, stale
  entity rows are discarded, and replan drops superseded queues.
  The unrestricted outbound path now avoids the old visibility locks by
  reading a published assignment count; allocation hooks still have
  a small fixed overhead and need measured A/B qualification.

This is normal per-recipient game presentation, not a transfer between
physical worlds or a change to the SSC/handoff path.

## Verification

```powershell
dotnet test tests/Vega.Runtime.Tests -c Release --filter "FullyQualifiedName~PlayerVisibilityReconciliationTests|FullyQualifiedName~SceneRuntimeTests|FullyQualifiedName~SceneWorldAuthorityTests|FullyQualifiedName~NativeEntityVisibilityReconciliationTests|FullyQualifiedName~ProjectileSpawnSanityPolicyTests"
```

Latest local run: **55 passed**, 0 failed. Coverage includes session identity
and slot reuse, reveal after a queued-but-not-yet-emitted hide, bounded
bulk layer changes, retry without a new mutation, no repeated sends after
a stable policy, self visibility, and native targeted hide/reveal send-hook
requests without mutating native player state. The native fixture intercepts
send requests. Additional native entity fixtures capture and deserialize actual neutral NPC removal and silent projectile removal frames, verify full packed-key routing with different local/server slots, native reveal requests, slot retirement, byte/key generation wrap, exact observer reuse and bounded delivery. This is not a full stock-client visual qualification.

## Remaining Level-1 work

Additional RC qualification: the current 55 targeted tests passed again.
One medium-world 255-slot Ordered TCP full-world trial per profile used the
SDK private player layer; all 600 native ticks and payload hashes passed.
The previous packaged Paged profile had busy p99 13.87 ms, two over-budget
ticks and max 19.69 ms. The source SoA 108 profile had p99 12.98 ms, zero
over-budget ticks, max 15.37 ms and 60.04 measured TPS. The Paged scheduler
repaid accumulated tick debt and reported >60 TPS, not a sustained higher
simulation rate. These are two functional load trials, not an ABBA
performance claim or stock-client visual/physical isolation verification.
Local reports: `D:/VegaBuilds/rc9-level1-qualification-0bae09b6`.


- Audit per-recipient native and raw packet paths that do not use SendData,
  all object identity packets, item drops, metadata, initial section sync,
  and the remaining inbound interactions (including PvP and contextual shop operations). Native broadcast replay still uses the existing per-recipient SendData forwarding; a future recipient-stage filter should preserve native NPC broadcast bookkeeping while avoiding repeated serialization.
  Existing scene and chest/sign policies are useful foundations, not a claim
  that every interaction is isolated.
- Independent physical collision, AI, wiring/liquid simulation or different
  canonical state at identical coordinates needs additional game-thread
  simulation boundaries, not merely hidden packets. Keep physically
  independent worlds in Level-2 processes until those invariants are proven.
- Run stock-client visual hide/reveal and scene interaction qualification,
  plus ABBA simulation/queue benchmarks with large layer membership changes.
  The fixed count budgets bound scheduled work; they do not establish a
  measured 60 TPS guarantee under arbitrary transitions. The unrestricted
  path remains unchanged apart from a revision read and hook dispatch.

## Native source prerequisites (2026-12-04)

The next local TerrariaRuntime SoA source candidate adds explicit map and
logical-world-bounds overloads for native solid, lava, wet and movement
collision queries. Each uses the supplied tile owner/rules, and wet/movement
return local collision flags rather than changing the primary world's flags.
Two independent maps at the same coordinates have passed native collision,
neighbor-initialization and shared-state isolation probes. Vega RC15 uses
TerrariaRuntime `2.0.0-rc.2`; these are native prerequisites, not an enabled
in-process sandbox runtime. Existing
Level-1 visibility and FakeProvider contracts are unchanged. A scene's observer
layer is deliberately not treated as its physical simulation identity.

The next native patches extend this boundary to explicit world section
encoding (`WorldSectionSource`), chest/sign object tables, native line of
sight, NPC target selection and projectile homing (`WorldTargetSource`), and
dropped-item owner candidate selection. Isolated native fixtures verify the
actual section object wire records, matching primary serialization, separate
target slots and collision geometry and non-mutating item selection. These
APIs do not yet route a real player's session to a different native world or
isolate all AI, damage, pickup, allocation and tile-entity updates. The
Level 1 creation gate remains unchanged.

The later scoped-source ABBA retained identical primary section bytes and
allocation counts (40 bytes/section), with mean native section encoding of
0.694 → 0.688 ms. A separate 255-player, 600-tick-per-trial medium world ABBA
against the collision-only headless runtime passed all native updates and
payload hashes; mean CPU 27.09 → 26.02 s, TPS 59.98 → 59.73, busy p99
16.80 → 17.37 ms and over-budget ticks 23 → 18 per 1,200. Rare tails remain
unqualified (p99.9 33.53 → 63.87 ms). These tests do not claim independent
physical worlds are ready. Evidence: `D:/VegaBuilds/level1-scopes-f9fd073e`.

## Alternative native AssemblyLoadContext experiment

Two copies of the headless native engine were successfully loaded into two
collectible contexts of a single test process. The native fixture verified
distinct static state at identical slots/coordinates, two game threads,
first-world collection while the other still advances, and independent WLD
save/reload. Against one native context per process, 255 offline synthetic
players per world showed small memory savings and lower aggregate CPU, but
worse p99. This is an offline native prototype only (no live clients, shared
Vega service graph or session transfers). The optional `assemble-vega-soa-hosted`
profile is explicitly excluded from the regular runtime release. Keep the
regular production profile and Level-1 gate unchanged. Local evidence:
`D:/VegaBuilds/alc-probe-69740ca4/qualification`.

The prototype also confirmed that ALC collection is not synonymous with
immediate OS-private-memory reduction: the shared CLR retained committed
heap after both contexts had collected it. An aggressive collection only
after all worlds stopped returned most of it. Do not add forced GC to
normal live-world retirement; qualify repeated lifecycle and real sockets.

The same Vega source was built in a disposable worktree against the local
headless runtime package. A medium-world ABBA (255 synthetic players, 1,200
native ticks per trial, Ordered Transferable TCP) verified all updates and
255 peer payload hashes. Mean CPU per trial fell 52.30 to 47.93 s, mean TPS
59.52 to 59.71, mean busy p99 16.38 to 16.03 ms, and total over-budget ticks
23 to 16 per 2,400. Mean private memory remained about 687 MiB. The p99.9 tail
was worse (34.22 to 53.52 ms averaged over trial percentiles); longer
qualification is still needed. This is a combined runtime-bundle comparison,
not a measurement of multiple independent simulations. Evidence:
`D:/VegaBuilds/level1-headless-2cb5a630/abba`.
