# Native TCP receive readiness — December 1, 2026

Terraria's `RemoteClient.Update` checks the active connection, the single outstanding read flag, `ISocket.IsDataAvailable()`, and the native receive-buffer capacity before submitting `AsyncReceive`. Vega's ordered TCP receiver already implements a bounded asynchronous receive that can remain pending until data or disconnect. Calling `Socket.Poll(0, SelectRead)` for every otherwise-idle peer is unnecessary for that particular native invocation.

The candidate substitutes only the readiness predicate in the preserved native update method for Vega-owned `NativeTcpConnection` instances. The native `_isReading` and capacity checks, receive callback, buffer ownership, close handling, and native `Reset` wait remain authoritative. Other socket providers keep the original predicate; direct SDK/native calls to `IsDataAvailable()` still report actual readiness. The detour checks the relevant native instruction shape and leaves unknown shapes unchanged. It is scoped to the ordered transport host lifetime. It changes neither packet contents nor the outbound FIFO, and introduces no new TerrariaRuntime package requirement beyond RC4's 1.1.11.

## Focused ABBA

`Vega.NativeTcp.Benchmarks --readiness --mixed [--armed]` uses 255 private local TCP pairs, actual `RemoteClient.Update`, and Vega's real socket receiver. It first executes 300 warmup and 1,200 measured idle receive passes. After verifying data delivery to every peer, it runs 300 paced 60 Hz passes, with 32 clients submitting one test byte after each pass. Clients are selected round-robin so each has roughly eight passes between submissions. The fixture records callback arrival and validates every byte in the native message buffer, without parsing or executing any gameplay packet.

| Run | Idle pass mean/p99 ms | Mixed pass mean/p99 ms | Mixed process CPU ms | Byte arrival to native callback p50/p99 ms |
| --- | ---: | ---: | ---: | ---: |
| Poll A1 | 0.482/0.665 | 0.806/1.611 | 484.38 | 14.836/30.921 |
| Armed B1 | 0.014/0.017 | 0.238/0.600 | 421.88 | 0.016/0.052 |
| Armed B2 | 0.012/0.014 | 0.208/0.429 | 406.25 | 0.015/0.049 |
| Poll A2 | 0.500/0.709 | 0.943/1.811 | 562.50 | 14.838/30.625 |

Each mixed run verified 9,600 bytes in per-peer stream order. Idle process-private memory was approximately 93 MiB for Poll and 95 MiB for Armed (one outstanding 1,024-byte native receive per connection, plus async state). The two candidate mixed passes both saved more than half a millisecond of synchronous receive-pass time. Callback arrival is not the same as player-observed latency or authoritative packet application: the latter still waits for Terraria's normal main-thread packet processing. These focused timings do not establish a full gameplay TPS improvement.

The transport regression test exercises the native update with an idle socket, native buffer backpressure, one-read-at-a-time behavior, byte delivery, the unchanged public readiness predicate and native reset with a pending read. All 17 TCP transport tests passed. Raw focused reports and the isolated socket-poll probe are under `D:/VegaBuilds/rc4-network-2026-12-01/`.

## Full-world output regression

The RC4 deployment and the candidate differed only by `Vega.Terraria.dll`. Both used the same Paged medium world, TerrariaRuntime 1.1.11, benchmark plugin and default Ordered transport. Four fresh ABBA runs used 255 loopback peers, 300 warmup and 600 measured native ticks. This fixture uses passive socket adapters and does not drive real ingress; it qualifies the unaffected output path, not the receive speedup. Every run verified the expected updates, movement, combat, chat and all 255 output stream hashes.

| Run | Busy p99 ms | Ticks > 16.67 ms | CPU ms | GC pause ms | Mean movement send ms/tick |
| --- | ---: | ---: | ---: | ---: | ---: |
| A1 | 19.13 | 79 | 31578.13 | 59.35 | 4.85 |
| B1 | 18.87 | 80 | 27968.75 | 54.28 | 4.89 |
| B2 | 18.96 | 37 | 32640.63 | 55.50 | 4.58 |
| A2 | 19.77 | 66 | 31531.25 | 57.35 | 5.00 |

There was no repeatable output regression. Median busy p99 was 19.45 ms for A and 18.92 ms for B, with 145 and 117 late updates respectively (1,200 per mode). Since the fixture does not exercise the actual native ingress path, do not attribute the variation to the new read scheduling or claim that it establishes 60 TPS. All 1,158 runtime and architecture regression tests passed, with ten skipped. Separate deployment checks passed generated world, schematic, sandbox, parity command and actual loopback Ordered listener/connection lifecycle validation. The focused receive savings justify retaining the candidate without adding a configuration switch.
