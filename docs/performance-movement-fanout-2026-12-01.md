# Movement fan-out audit — December 1, 2026

This experiment used RC3, the shipped Paged tile provider and TerrariaRuntime
1.1.10. The candidate changed only `Vega.Operations.dll`; `Vega.Terraria`, the
native assembly, the benchmark plugin and the input world were identical.
TileData and Compact provider experiments are **not** part of this comparison.

The [November 30 profiling round](performance-255-2026-11-30.md) found that
movement sends accounted for about 6.15 ms of a late game update. On a public
movement broadcast, the synchronous socket enqueue consumed 70.34 µs and the
remaining native dispatch consumed another 43.96 µs. Two possible reductions
were investigated; neither was retained in production.

## Native stream reuse: rejected before deployment

The patched `NetMessage.orig_SendData` IL has a dedicated 28-instruction
PlayerControls broadcast loop. In ascending slot order it checks the ignored
slot, the native broadcast flag and `RemoteClient.IsConnected()` before calling
`SendSerializedPacket`. Each call checks `MemoryStream.TryGetBuffer`, the
serialized length/header and its thread-local borrowed scope. Native
serialization itself is unchanged inside this particular loop.

Hoisting the stream checks and borrowed scope out of the loop would appear
straightforward, but `OnPacketWrite` runs before the recipient loop and exposes
the actual `MemoryStream` and writer. A captured `HookEvents` subscriber may
retain and change the stream between recipients, even after unregistering itself.
An initial guarded prototype tracked the actual static subscriber invocation,
including nested calls, instead of sampling whether a subscriber was still
registered at send time. That still did **not** establish ownership:
`TerrariaRuntime.Hooks` also publishes runtime `On.*`/`IL.*` detours of
`OnPacketWrite`, its preserved original method, the packet writer factory and
serializer methods receiving a writer. These can observe the same stream
without appearing in the static event's subscriber snapshot. Merely checking
active detours after the callback would also miss a detour removed while the
callback was active. Disabling or restricting those low-level SDK capabilities
for a speculative gain is not justified.

The prototype was discarded without deploying or benchmarking it. The native
per-recipient borrowing path remains unchanged. In particular, no packet is
coalesced or dropped at the gameplay layer, no recipient condition is removed,
and mutable handlers keep their existing independent-array semantics.

## Outbound metric counter: measured, then rejected

Ordinary movement broadcasts call the native outbound metrics observer once per
eligible recipient. Each record updates the packet and byte totals with two
atomic read-modify-write operations. Candidate B assigned the first writer a
single-writer shard (release stores); all other threads continued to use atomic
counters. Snapshot reads validated the stability of one monotonic shard around
reading the other, so each individual total was a real total at an instant during
the read. Packet/byte pairs were independently sampled, as in the original.
There was no batching or delayed reporting.

A separate diagnostic build (excluded from all timing comparisons) counted
**5,557,128 owner-thread records and zero fallback records** during a 120-tick
full-world run with 300 warm-up ticks. This confirms the intended hot-path
ownership on this fixture, not a guarantee that the first writer will always
be the world thread on every deployed server.

An isolated executable measured 10 million owner sends after 1 million warm-up
calls. A five-writer stress probe also performed 300,000 records per writer,
checked exact final totals and sampled 5,000 monotonic `Read()` snapshots in
each scenario per process. Snapshot timings include the existing security-rule
dictionary snapshot. The idle-owner scenario places all concurrent writes on
the atomic fallback shard.

| Run | Owner record ns/op | Active owner, snapshot p99 µs | Idle owner, snapshot p99 µs |
| --- | ---: | ---: | ---: |
| A1 | 4.748 | 5.2 | 4.5 |
| B1 | 0.884 | 4.2 | 6.7 |
| B2 | 0.905 | 4.4 | 6.9 |
| A2 | 4.664 | 4.3 | 5.2 |

The microbenchmark saves about 3.8 ns per owner record, or approximately 40 µs
for the 10,795 movement deliveries in a typical measured tick. The sampled
snapshot maxima ranged from 10 to 28 µs; no lost counts or non-monotonic totals
were observed. This does not prove a wait-free snapshot under continuous writes
to both shards, and the idle-owner case was slower than the baseline.

### Clean full-world ABBA

Every process used 255 passive loopback peers, 300 warm-up native world updates
and 600 measured updates. The built-in Ordered transport used its normal
32-request producer-batching and deferred-wake settings. The workload injected
25,500 movements, 5,100 boss hits and 1,275 public chat messages. All four
processes verified the exact bytes and original callbacks for every one of their
255 peer streams. Native background simulation produced slightly different
total outgoing packet counts between runs; the stream hash validation is of
each run's actual outgoing/received bytes, not equality between separate world
simulations.

| Run | Busy p99 ms | Busy p99.9 ms | Cadence p99 ms | Busy updates >16.67 ms | Process CPU s | Movement send mean ms/update | Allocated MiB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| A1 | 19.48 | 24.68 | 19.49 | 83 | 29.48 | 4.95 | 310.8 |
| B1 | 19.25 | 23.94 | 19.26 | 68 | 25.77 | 4.85 | 309.9 |
| B2 | 19.02 | 26.94 | 19.02 | 85 | 30.30 | 5.08 | 312.0 |
| A2 | 20.59 | 22.76 | 20.60 | 111 | 35.75 | 5.27 | 312.8 |

Median busy p99 was 20.03/19.13 ms for A/B; busy overruns totaled 194/153 of
1,200. Median process CPU was 32.62/28.03 seconds. However, the estimated
microbenchmark saving is much smaller than the variation in these full-world
measurements, and B2's longest tick exceeded both baselines (p99.9 is the
maximum at this sample count). The table is not evidence of a guaranteed TPS
improvement or a causal CPU saving of that magnitude.

### Separate write-latency and movement-stage pair

The B/A follow-up used 240 measured updates, 10,200 movements, 2,040 hits and
510 chat messages per run. `MeasureWriteAge` sampled from accepted enqueue to
socket write completion and `MeasureMovementStages` profiled 160 broadcasts.
Peer selection, callback counts, every output byte and all 255 stream hashes
were checked. The extra instrumentation was not enabled in the clean ABBA.

| Metric | B | A |
| --- | ---: | ---: |
| Busy p99, ms | 20.95 | 20.35 |
| Busy overrun count | 71 | 46 |
| Process CPU, s | 12.44 | 17.89 |
| Enqueue-to-write p50/p95, ms | 0.9/1.7 | 0.9/1.7 |
| Enqueue-to-write p99, ms | 2.2 | 2.0 |
| Enqueue-to-write max, ms | 9.71 | 7.52 |
| Before first socket, µs/broadcast | 2.87 | 2.61 |
| Synchronous socket call, µs/broadcast | 89.31 | 84.84 |
| Fixture handoff, µs/broadcast | 12.42 | 12.65 |
| Remaining native dispatch, µs/broadcast | 48.61 | 48.09 |

B did not demonstrate a reduction in synchronous movement stages in this
instrumented pair. Busy and delivery tails were also worse. Although this
single noisy pair cannot establish that the metric implementation caused a
regression, it does not supply the qualification needed to accept extra
sharding/read logic for a very small hot-path saving. The production counter
and its associated experimental tests were restored to the shipped code.
The original HookEmitterSmoke passed against the RC3 runtime, including the
one-million-call allocation-free borrowed-path check. No runtime patch or
transport configuration was changed.

## Reproduction and raw evidence

The six full-world runs used the existing script and the same benchmark plugin:

```powershell
./scripts/Measure-MixedGameplay.ps1 -ServerRoot <clean-server> -WorldFile <medium.wld> `
    -OutputDirectory <new-run> -BenchmarkPlugin <same-plugin.dll> `
    -FullWorld -Modes optimized -TransportModes ordered -ServerTransportDefaults -Ticks 600
```

For the instrumented pair substitute `-Ticks 240 -MeasureWriteAge
-MeasureMovementStages`. The local artifact directory
`D:/VegaBuilds/movement-fanout-1796115651651/` retains the isolated candidate
source, `server-B` deployment, `full-abba-*` and `stage-*` result JSON files,
logs, `owner-diagnostic` process stderr and the counter probe source/results.

Stable 60 TPS at this offered load remains open. Future changes should be
motivated by measured synchronous enqueue/dispatch costs while preserving the
native hook ABI, recipient visibility, per-connection FIFO, callback identity
and existing delivery-latency bounds.

## Follow-up: producer queue metadata and native byte dispatch

A second isolated round investigated the connection-owned queue instead of
changing the native recipient loop or network metrics. These are distinct
prototypes; none was merged into the server. The native packet contents,
selection, hooks and socket ownership remain the same as in the shipped RC3.

### Tail block detachment

The existing producer knows the exact count and length of the open tail block,
but the writer rechecks `Queue<OwnedSend>.TryPeek`, buffer reference identity
and length before each adjacent dequeue. One prototype used the existing tail
metadata when the dequeued head belonged to that tail, leaving the original
detachment loop for earlier blocks. All 45 existing queue regressions passed.
The direct single-threaded detach probe (255 prefilled queues) did not support
retaining the extra branch. With tiering disabled, for example, 32-request
blocks cost 11.08/10.89 ns per request in A and 11.42/11.40 ns in B. Smaller
4-request blocks cost 11.66/12.49 ns in A and 15.48/14.27 ns in B. The ordinary
tiered runs had variable results as the methods warmed up, including regressions
for 1-, 4- and 8-request blocks. This candidate did not proceed to a full-world
benchmark.

### Compact pending metadata

The pending request representation originally stores the full
`NativeSendCompletion` plus the buffer reference. `WrittenAt` is not meaningful
until a write succeeds, and pending FIFO entries are the contiguous suffix of
all accepted sequences. The candidate omitted these two fields in pending
records and reconstructed the completion sequence from `sequence - pending.Count`
under the same payload gate after detaching the first request. The public/native
completion metadata, generation and callback remained unchanged.

`Unsafe.SizeOf<OwnedSend>()` confirmed 64 to 48 bytes (25% smaller pending
records on x64). The direct producer/detach microbenchmark showed a modest
enqueue improvement but essentially no detach improvement at 16 or 32 requests:

| Block size | A enqueue ns/request | B enqueue ns/request | A detach ns/request | B detach ns/request |
| --- | --- | --- | --- | --- |
| 16 | 26.87 / 26.08 | 24.99 / 25.72 | 8.59 / 8.61 | 8.58 / 8.72 |
| 32 | 23.53 / 24.41 | 22.30 / 22.71 | 8.21 / 8.40 | 8.37 / 8.19 |

All 47 isolated queue regressions passed. The additional two cases checked exact
sequence, per-request generation, callback/state reference identity, timestamp
order and partial writes while more requests were enqueued during an in-flight
write, both with producer batching and with writer-side coalescing.

The subsequent medium-world ABBA used the same RC3 fixture, warm-up, 600 measured
updates and passive loopback peers as above. A and B were built locally from the
same source revision/toolchain; only `Vega.Terraria.dll` and its PDB differed
between the two deployments. Neither TileData nor Compact tile storage was used.

| Run | Busy p99 ms | Busy p99.9 ms | Cadence p99 ms | Busy updates >16.67 ms | Process CPU s | Movement send mean ms/update | Allocated MiB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| A1 | 16.88 | 18.82 | 16.89 | 9 | 25.16 | 4.21 | 303.9 |
| B1 | 17.35 | 19.66 | 17.36 | 8 | 28.38 | 4.12 | 302.1 |
| B2 | 18.38 | 22.07 | 18.39 | 19 | 29.55 | 4.22 | 303.4 |
| A2 | 17.62 | 19.41 | 17.63 | 19 | 26.66 | 4.47 | 305.3 |

Median busy p99 rose 17.25 to 17.87 ms; median process CPU rose 25.91 to 28.96 s.
The number of busy overruns was 28/27 across A/B, with the movement send stage
slightly faster in B. The reduction in the relatively small pending metadata
allocation did not offset the CPU/tail results in this series.

A separate B/A 240-update instrumented pair showed the opposite timing trend:

| Metric | B | A |
| --- | ---: | ---: |
| Busy p99, ms | 15.81 | 16.90 |
| Busy overruns | 1 | 4 |
| Process CPU, s | 8.20 | 9.88 |
| Enqueue-to-write p99, ms | 1.9 | 2.0 |
| Enqueue-to-write max, ms | 7.83 | 7.04 |
| Synchronous socket call, µs/broadcast | 60.79 | 77.90 |
| Remaining native dispatch, µs/broadcast | 41.32 | 43.23 |

All six runs verified the 255 byte streams, exact callback cardinality and the
offered movement/combat/chat counts. The instrumented pair was promising, but
it did not reverse the clean ABBA's adverse CPU/p99 results. The compact pending
prototype and its extra tests remain only in the isolated experiment. The
shipped queue is unchanged.

### Thread-local borrowed scope and cold mutable dispatch

Full-optimization JIT disassembly of the existing `SendSerializedPacket`
confirmed that the borrowed byte array and its length reside in distinct GC
and non-GC thread-static bases. Replacing them with one thread-static structure
looked like a way to avoid redundant base lookups while still validating every
recipient's stream and restoring the enclosing scope after nested sends.
An isolated equivalent-scope probe (20 million calls, 1 million warm-up) found
no win. The split-field baseline measured 16.36/16.61 ns per send, versus
17.28/17.16 ns with the readonly structure. A mutable struct through a `ref`
measured 17.47/17.92 ns against 16.47/16.49 ns, and a reused per-thread object
measured 17.58/16.54 ns against 16.57/17.09 ns. Scope restoration/checksums passed.
The extra GC/reference manipulation offset the apparent TLS lookup saving;
this was not a full native-method measurement and no runtime patch was built.

Another isolated probe used the actual runtime context/delegate/socket types
to compare the original `InvokeSendBytes` body with a shorter borrowed/read-only
path and an out-of-line mutable-handler path, keeping the same delegate captures.
It performed 25 million calls per trial (1 million warm-up), with identical
payload, callback and two read-only observer checksums:

| Mode | Original A ns/send | Split B ns/send |
| --- | --- | --- |
| Borrowed, two read-only observers | 16.83 / 18.86 | 18.72 / 18.45 |
| Borrowed, unobserved | 11.93 / 12.66 | 11.92 / 11.71 |
| Owned, two read-only observers | 19.02 / 18.97 | 18.48 / 17.89 |

The common observed borrowed path did not improve. A small win on the less
relevant owned/unobserved paths does not justify duplicating the dispatch
logic. This prototype also did not proceed to a runtime build.

All follow-up source, build/test logs, direct probes, JIT disassembly and six
full-world JSON files remain under
`D:/VegaBuilds/movement-queue-1796120168348/`. `RunQueueAbba.ps1` contains the
exact clean and instrumented invocations. No implementation has been retained
from this second round. These negative results narrow the remaining work to
larger reductions in the actual synchronous fan-out and socket scheduling
costs, rather than increasing metadata complexity or changing plugin semantics.

### Reusing an immutable snapshot across recipients

Comparing the actual finalized bytes for each recipient after policies and
observers have run would avoid assuming that their serialization is identical.
It does not, by itself, eliminate a copy in the current transport. Vega already
uses this general idea for scene tile squares: `SceneTileSquarePacketCache`
independently resolves each observer, compares their resolved tiles and reuses
an immutable exact-length serialized array when those tiles match. But the
Ordered socket still synchronously copies that array into its connection-owned
producer block. The native outbound FIFO does not have a shared payload lease,
and the existing byte budget accounts for actual connection-owned rental
capacity. Every accepted request retains its own completion credit.

The older TerraRuntime `OutboundFrame(ReadOnlyMemory<byte>)` contract also
permits immutable frame sharing. Its `BoundedOutboundQueue` charges logical
frame bytes, and its `TerrariaOutboundFrameWriter` copies adjacent frames into
a contiguous rented buffer on the writer. That is not a shared lease or a
drop-in replacement for Vega's exact retained-capacity budget, partial-send
accounting and callback lifecycle. Vega's producer-owned blocks deliberately
removed that writer-side coalescing copy in an earlier measured improvement.

For movement's short payloads, equality comparison and a managed snapshot
would add small per-broadcast work without removing the current contiguous
producer copy. Eliminating that copy would require introducing a separate
scatter/gather or writer-side merge path that retains immutable payloads until
actual I/O completes. It would need independent partial-write, cancellation,
close, reuse, FIFO and shared-budget qualification. No such existing mechanism
was found in Vega, TerrariaRuntime or the inspected TerraRuntime transport;
no universal lease/refcount layer was introduced for this unmeasured hypothesis.
