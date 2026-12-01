# Native TileData experiment (archived)

> Historical report for the discontinued TileData, Packed and Compact backends. These modes and their configuration/build switches have been removed. The experiment can be reproduced from Vega commit `97217829` and TerrariaRuntime commit `0d31d7d`. Commands and configuration below describe those commits, not the current server.

The RC3 reference is TerrariaRuntime 1.1.10 with the paged reference grid selected by default. The structural runtime is built locally for qualification. Vega enables the matching adapter by setting the MSBuild property `TileDataRuntimeVersion` to an exact experimental package version. The existing `packedTileStorageEnabled` setting selects the packed grid during startup.

## Native IL audit

Terraria 1.4.6.1 has reference semantics in its original tile API. The patched RC3 assembly contains 13,370 tile-indexer reads, 376 reference assignments, 493 tile-bearing method signatures, and 80 tile-bearing fields (including generated hook arguments). The original dedicated-server assembly has nine tile-bearing fields, including the world grid, physics events, a world-generation trap placement record and rendering caches. Reference assignment appears in world generation, network tile decoding, door operations and debug rotation. Some by-reference parameters are references to tile objects rather than references to their contents.

Reproduce the metadata scan with the patcher:

```powershell
dotnet TerrariaRuntime.Patcher.dll --audit-tiles <assembly>
```

A direct conversion of the native class to a struct would change the meaning of these references. The current experiment first converts call sites with bounded value lifetimes.

- Native `Tile` holds one 14- or 16-byte `TileData` payload. Scalar field and flag methods are copied from the audited native IL.
- Flat and paged structural stores expose synchronous column visits with `Span<TileData>` and an independent presence bitmap. A scoped borrow remains attached to its original storage even when a different store is selected. The store enforces its owning thread.
- The native WLD decoder, encoder and network section encoder use opt-in provider operations and native format logic. The reference path remains for providers with custom per-tile behavior.
- Non-escaping scalar reads, literal writes and null checks are redirected to provider operations. Unknown IL shapes, callbacks and escaped references retain reference behavior.
- Vega's packed grid stores private cells in arrays. Scalar mutations and snapshots operate on these values under the page lock. If an unconverted native caller requests a reference, the cell is published as a native Tile; its private payload is cleared and ceases to be authoritative. This transitional grid is still a hybrid.
- Scene projection, world editing snapshots, and tile-change observation can read structural cells without materializing them. Public scene and world-edit contracts continue to use detached values.

## Qualification

The patcher accepts `--tile-data` and `--tile-data-16` for specialization and layout comparison. Use different local NuGet versions and isolated feeds. The default Vega dependency remains the public release until the experiment is qualified.

The `TerrariaRuntime/tests/TileDataProbe` executable checks layout, scoped storage access, native header operations and byte-exact WLD/section codecs. Its `measure.py` runs the flat/paged layout comparison in fresh processes. Vega's `NativeTileMechanicsTests` checks native wiring, actuators, collision and light-mask behavior; the structural build additionally checks that direct reads and mutations preserve private cells. A codec fixture rejects any access through the object indexer.

`scripts/Measure-NativeTileLayouts.ps1` runs sequential, balanced trials for Paged, Packed, Data14 and Data16 on small, medium and large copies of the same worlds. Each size uses two trials of each layout in forward and reverse order. Use at least 1,000 measured native ticks to report p99.9 separately. It records matching fixture counts, raw results, world and assembly hashes, CPU, allocated bytes, GC pauses, tick percentiles, deadline misses and materialized reference-slot counts at the start and end of the measured interval. The loopback peers validate received bytes. Uncapped updates per second are a fixture throughput measure; real-time server TPS is capped at 60.

## Structural store measurements, 1 December 2026

The isolated store probes ran in fresh processes, using the same payloads and whole-column scans. Each scan checked a checksum, and the mutation phase toggled header bits twice per cycle. All measured scan and mutation passes allocated zero managed bytes on the calling thread. The table reports median timings across the balanced runs, with retained managed grid memory.

| World | Layout | Retained MiB | Whole-grid read ms | Whole-grid mutation ms |
| --- | --- | ---: | ---: | ---: |
| Small | Flat 14 | 67.9 | 10.63 | 9.27 |
| Small | Flat 16 | 77.5 | 11.05 | 9.75 |
| Small | Paged 14 | 69.3 | 11.73 | 25.01 |
| Small | Paged 16 | 79.1 | 9.56 | 25.20 |
| Medium | Flat 14 | 155.2 | 12.34 | 23.94 |
| Medium | Flat 16 | 177.2 | 12.33 | 26.52 |
| Medium | Paged 14 | 160.3 | 24.00 | 21.14 |
| Medium | Paged 16 | 182.9 | 24.68 | 24.94 |
| Large | Flat 14 | 271.6 | 20.32 | 26.38 |
| Large | Flat 16 | 310.0 | 20.89 | 28.97 |
| Large | Paged 14 | 277.2 | 40.90 | 35.61 |
| Large | Paged 16 | 316.4 | 44.76 | 43.26 |

The 16-byte alignment did not deliver a consistent advantage in this workload. Flat 14-byte storage is particularly promising for full-column scans of a large world. These timings exclude native gameplay, serialization, and the transitional reference grid.

## Native gameplay matrix, 1 December 2026

The qualification ran 24 isolated servers on Windows x64 in balanced forward/reverse order, with 255 loopback peers, 300 warmup ticks and 1,200 measured ticks per run. Each test verified native update counts and peer payload hashes. The host also had an existing independent server process, left undisturbed. Reported values are medians of the two runs in each mode (deadline misses are summed). The Data14/Data16 modes use the expanded native scalar, literal-write and presence specializations, with 6,318 reads, 1,980 writes and 635 presence-check sites; the remaining reference-producing paths use the transitional grid.

| World | Mode | Private MiB | CPU ms/tick | Busy p50/p95/p99/p99.9 ms | Busy > 16.67 ms | GC pause ms | Allocated MiB | Uncapped updates/s |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| small | Paged | 526.25 | 46.05 | 12.62/16.82/18.61/20.92 | 134/2400 | 113.36 | 600.44 | 75.52 |
| small | Packed | 511.37 | 47.88 | 13.70/19.28/26.19/33.40 | 463/2400 | 414.53 | 615.40 | 67.88 |
| small | Data14 | 470.05 | 49.66 | 13.32/18.78/26.26/33.22 | 379/2400 | 413.68 | 613.84 | 69.40 |
| small | Data16 | 475.42 | 44.25 | 12.87/18.21/26.54/33.20 | 265/2400 | 419.67 | 606.30 | 72.02 |
| medium | Paged | 883.08 | 51.70 | 13.64/17.92/19.64/22.42 | 310/2400 | 112.45 | 617.91 | 70.41 |
| medium | Packed | 807.82 | 54.25 | 14.76/20.61/35.41/44.07 | 680/2400 | 730.14 | 651.17 | 62.48 |
| medium | Data14 | 714.38 | 54.71 | 14.56/19.96/37.73/41.92 | 594/2400 | 803.95 | 638.21 | 63.22 |
| medium | Data16 | 739.33 | 54.88 | 14.44/19.87/37.86/44.20 | 575/2400 | 793.40 | 639.06 | 63.68 |
| large | Paged | 1235.60 | 63.54 | 15.99/20.63/23.91/29.21 | 931/2400 | 155.08 | 672.88 | 60.15 |
| large | Packed | 1066.89 | 61.45 | 17.18/23.68/50.22/59.40 | 1406/2400 | 1256.62 | 728.15 | 53.11 |
| large | Data14 | 937.51 | 61.12 | 17.07/23.25/50.95/59.02 | 1413/2400 | 1257.79 | 703.40 | 53.21 |
| large | Data16 | 964.26 | 68.13 | 18.27/24.82/53.64/61.48 | 1765/2400 | 1317.52 | 708.98 | 50.78 |

| World | Mode | Reference cells at start/end (million) | Network ready ms | WLD tile-section encode ms | 32 network sections ms |
| --- | --- | ---: | ---: | ---: | ---: |
| small | Paged | —/— | 5876.15 | 113.40 | 25.09 |
| small | Packed | 1.71/2.15 | 7357.10 | 289.35 | 74.46 |
| small | Data14 | 0.62/0.90 | 6599.15 | 200.38 | 33.68 |
| small | Data16 | 0.62/0.89 | 6838.15 | 192.55 | 33.85 |
| medium | Paged | —/— | 6794.45 | 254.37 | 31.09 |
| medium | Packed | 3.61/4.60 | 9334.90 | 657.74 | 88.69 |
| medium | Data14 | 1.30/1.91 | 8684.55 | 461.85 | 33.71 |
| medium | Data16 | 1.30/1.91 | 8680.60 | 422.56 | 32.91 |
| large | Paged | —/— | 8651.40 | 417.40 | 32.30 |
| large | Packed | 5.94/7.74 | 11583.00 | 1109.52 | 69.83 |
| large | Data14 | 2.27/3.34 | 10233.85 | 781.91 | 35.57 |
| large | Data16 | 2.27/3.34 | 10250.20 | 763.35 | 34.67 |

The candidate saved 56, 169 and 298 MiB compared with Paged on small, medium and large worlds respectively. It also reduced live reference slots versus the original Packed grid by about 57–58 percent, and brought native network-section serialization close to Paged. The reference grid still delivers the best tick-tail latency. On a large world the Data14 median per-run p99 was 50.95 ms versus 23.91 ms for Paged. GC pauses remain a major issue. The 16-byte candidate did not show enough upside to justify the higher memory cost. These measurements establish neither a fully structural simulation nor stable 60 TPS. Keep the deployment default Paged.

Codec times cover the in-memory native tile-section encoder and 32 section fixtures after gameplay, so they exclude disk I/O and network delivery. Network-ready time includes startup and world loading. Generation, save, sandbox and schematic behavior passed the small-world deployment smoke; dedicated generation-speed A/B and full WLD I/O comparisons remain open.

## Remaining object-producing reads

A separate, instrumented medium-world run sampled every 127th packed indexer call on the game thread before materialization. It observed 3,851 samples of private cells during warmup and gameplay. Around 79 percent came from `WorldGen.SpreadGrassWalls`, primarily from the overground and underground world-update paths. `WorldGen.CountTiles` accounted for 363 samples (9.4 percent); `Collision.CanHitLine` during vine growth was the next major source. This probe changes execution cost and its timings are excluded from the A/B matrix. The measured 600-tick interval in that diagnostic run performed 21 Gen0, five Gen1 and zero Gen2 collections under workstation GC with Interactive latency mode.

### Biome source value conversion

The native biome-spreading method has one cached ITile local, read by twelve scalar operations. The patcher now produces a value specialization for this method and checks its instruction shape, field accesses and terminal conversion branches. It keeps the original random draws, branch order, world bounds and conversion calls; providers that do not support native values use the original method. The regression test verifies both the missing-cell exception and that inspecting a private air cell leaves it unmaterialized.

Four further 1,200-tick medium-world trials used the same 14-byte Vega adapter and benchmark plugin. A used the expanded scalar/presence runtime; B adds the cached biome-source specialization.

| Run | Busy p99 ms | Busy p99.9 ms | Over-budget ticks | GC pause ms | Gen1 collections | Materialized cells at end | Private MiB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| A1 | 34.81 | 41.19 | 53 | 762.48 | 10 | 1,915,507 | 710.82 |
| B1 | 19.58 | 21.92 | 60 | 156.04 | 5 | 1,297,297 | 688.35 |
| B2 | 18.19 | 23.40 | 34 | 144.81 | 5 | 1,293,135 | 683.74 |
| A2 | 34.75 | 41.20 | 52 | 776.26 | 10 | 1,915,964 | 707.77 |

The candidate reduced median p99 from 34.78 to 18.88 ms, total GC pause per run from 769.37 to 150.42 ms and materialized cells by about 620,000. It completed the same workload, including matching output hashes for all 255 peers. This is an improvement inside the transitional structural backend; comparison with Paged requires the subsequent same-host ABBA. Full Vega regression tests passed (1,163 passed, 10 skipped).

### Direct comparison of the biome candidate and released Paged

The selected 14-byte candidate was then compared directly with the RC3 Paged configuration in 12 more balanced trials. This series used the same fixtures and benchmark executable for both modes. No promotion sampling was enabled.

| World | Mode | Private MiB | CPU ms/tick | Busy p50/p95/p99/p99.9 ms | Busy > 16.67 ms | GC pause ms | Allocated MiB | Uncapped updates/s |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| small | Paged | 538.09 | 42.34 | 11.39/14.07/16.33/17.58 | 18/2400 | 108.56 | 585.73 | 85.62 |
| small | Data14 | 459.73 | 47.69 | 12.58/15.06/17.60/21.18 | 44/2400 | 123.50 | 594.84 | 77.90 |
| medium | Paged | 891.32 | 51.91 | 13.27/16.71/18.27/21.13 | 203/2400 | 103.66 | 616.39 | 73.27 |
| medium | Data14 | 687.46 | 51.45 | 14.03/17.36/19.97/24.24 | 177/2400 | 168.24 | 619.72 | 69.57 |
| large | Paged | 1229.45 | 61.08 | 16.03/21.16/23.39/26.93 | 1010/2400 | 157.20 | 674.68 | 59.82 |
| large | Data14 | 899.25 | 65.53 | 17.40/22.78/25.26/30.97 | 1496/2400 | 245.23 | 682.01 | 55.00 |

| World | Mode | Materialized cells at end (million) | Network ready ms | WLD tile-section encode ms | 32 network sections ms |
| --- | --- | ---: | ---: | ---: | ---: |
| small | Paged | n/a | 5640.80 | 113.91 | 25.23 |
| small | Data14 | 0.62 | 6823.95 | 169.81 | 29.87 |
| medium | Paged | n/a | 6656.55 | 238.49 | 29.01 |
| medium | Data14 | 1.29 | 8649.45 | 367.47 | 28.06 |
| large | Paged | n/a | 8198.20 | 436.01 | 29.36 |
| large | Data14 | 2.26 | 10125.30 | 609.13 | 29.72 |

The final candidate saves about 15%, 23% and 27% of private memory on the three world sizes. Its median p99 is now within roughly 1.3–1.9 ms of Paged, compared with the much larger differences in the initial 24-trial matrix. The large world still has more deadline misses and lower uncapped throughput, so retain Paged as the production default. Native format serialization, load readiness, and the remaining reference-producing scans still require further work. The 16-byte layout was not selected for the final biome comparison.

The final 14-byte candidate also passed the generated small-world deployment smoke, including schematic export, shared admission and sandbox isolation, graceful shutdown and native parity commands. The standalone layout/header and byte-exact codec probes passed against the final runtime.

## Column census and line-of-sight locals

The next specialization converts the cached tile in the native one-column `WorldGen.CountTiles(int)` and seven cached values in `Collision.CanHitLine`. The census preserves its native missing-cell factory and assignment path; column zero retains the original callback-bearing path. Regression tests compare exact counts, skyblock tile/wall presence, active-cell totals and 4,096 deterministic line-of-sight queries against Paged. All existing populated cells in these fixtures remain unmaterialized.

Four medium-world 1,200-tick trials isolated these initial specializations against the biome-source build. All 255-peer output checks passed.

| Run | Busy p99 ms | Over-budget ticks | GC pause ms | Materialized cells at end | Private MiB |
| --- | ---: | ---: | ---: | ---: | ---: |
| A1 | 20.88 | 145 | 160.77 | 1,294,100 | 698.71 |
| B1 | 21.91 | 177 | 170.65 | 1,157,353 | 688.74 |
| B2 | 18.46 | 34 | 147.27 | 1,159,309 | 685.00 |
| A2 | 17.94 | 22 | 147.41 | 1,293,223 | 687.72 |

The initial candidate reduces reference slots by about 135,000 but does not establish a tick-time benefit. The native sight method first checks presence, then reads the same seven positions into cached locals; the follow-up merges those reads on the structural provider.

The merged sight emitter checks the pinned control-flow shape and coordinate expressions before moving the recorded values into the original cached locals. All presence checks preserve their original branch order, and the second reads are removed. Four medium and four large trials isolated the merged census/sight build against the biome-source build, with the same adapter and benchmark plugin. All emitted payload hashes and 255 peers were verified.

| World | Run | Busy p99 ms | Busy p99.9 ms | Over-budget ticks | GC pause ms | Materialized cells at end |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Medium | A1 | 22.76 | 27.92 | 275 | 183.14 | 1,294,055 |
| Medium | B1 | 19.00 | 21.80 | 56 | 132.45 | 1,158,054 |
| Medium | B2 | 19.39 | 23.05 | 62 | 150.10 | 1,154,754 |
| Medium | A2 | 18.67 | 25.44 | 42 | 165.52 | 1,295,086 |
| Large | A1 | 25.19 | 32.59 | 667 | 260.10 | 2,260,847 |
| Large | B1 | 21.75 | 24.17 | 272 | 171.78 | 2,017,038 |
| Large | B2 | 21.03 | 25.20 | 182 | 179.92 | 2,026,815 |
| Large | A2 | 25.31 | 30.53 | 539 | 244.00 | 2,262,659 |

On the large world both candidate runs improved p99 and deadline misses. The medium runs varied with host load. The complete Vega regression suite passed on both generations of the candidate (1,173 passed, 10 skipped).

In a separate diagnostic-only medium-world profile (300 warmup ticks and 600 measured native updates), the sampler recorded 156 private-cell indexer reads per 151,609,875 indexer calls, sampling every 127th call. Before the biome, census and sight specializations it recorded 3,851 per 154,167,331 calls. The normalized sampled materialization rate fell by approximately 96%. These counts are not clean timing measurements. The largest remaining sampled sites are underground tile updates, NPC spawn flags and grass growth; approximately 1.1 million reference slots already exist before the medium-world measured workload. Eliminating those startup and remaining mutation/reference paths is still necessary for a fully structural store.

## Direct Paged comparison after census and sight

The census/sight candidate (local runtime `1.2.0-tiledata.9.14`) was compared with the released RC3 reference grid in a fresh sequential ABBA series. Each of the 12 runs used the same fixture per world size, 255 loopback peers, 300 warmup updates and 1,200 measured native updates, with promotion diagnostics disabled. All runs verified peer payload hashes, movement, hits and chat counts. The process-private memory and CPU are whole-process metrics. Medians of the two runs and summed deadline misses are shown below.

| World | Mode | Private MiB | CPU ms/tick | Busy p50/p95/p99/p99.9 ms | Busy > 16.67 ms | GC pause ms | Allocated MiB | Uncapped updates/s |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| small | Paged | 538.02 | 44.14 | 11.90/16.15/17.34/19.84 | 69/2400 | 98.26 | 599.16 | 79.76 |
| small | Data14 | 450.45 | 46.20 | 12.65/17.34/18.92/22.52 | 199/2400 | 150.05 | 599.82 | 74.58 |
| medium | Paged | 882.96 | 49.53 | 13.09/17.45/19.52/21.74 | 225/2400 | 108.10 | 616.75 | 72.67 |
| medium | Data14 | 685.44 | 48.58 | 14.22/18.68/20.67/23.51 | 464/2400 | 163.80 | 621.34 | 67.05 |
| large | Paged | 1231.99 | 56.78 | 15.16/20.21/21.97/24.91 | 726/2400 | 153.63 | 666.53 | 62.87 |
| large | Data14 | 894.11 | 60.53 | 16.48/21.87/24.61/29.70 | 1117/2400 | 198.53 | 671.65 | 57.86 |

| World | Mode | Reference cells at start/end (million) | Network ready ms | WLD tile-section encode ms | 32 network sections ms |
| --- | --- | ---: | ---: | ---: | ---: |
| small | Paged | n/a/n/a | 5434.35 | 121.38 | 25.41 |
| small | Data14 | 0.54/0.56 | 6648.85 | 169.08 | 27.50 |
| medium | Paged | n/a/n/a | 6896.80 | 233.46 | 28.83 |
| medium | Data14 | 1.14/1.16 | 8847.85 | 363.27 | 28.33 |
| large | Paged | n/a/n/a | 8383.65 | 407.42 | 26.73 |
| large | Data14 | 1.99/2.02 | 10322.65 | 622.20 | 28.15 |

The hybrid saves 16%, 22% and 27% of private memory (roughly 88, 198 and 338 MiB) compared with the released reference grid. It still has more deadline misses at every size and higher p99. Network section encoding is close to the baseline, but world tile serialization and network readiness remain slower. The improvement against the earlier structural variant does not imply an improvement over Paged. Keep Paged as default. This comparison uses the existing published and experimental adapters, not an isolated storage-only microbenchmark. Raw run reports, world and assembly hashes and aggregate CSV are preserved under `D:/VegaBuilds/tile-data-census-1796120274555/paged-comparison`.

## World startup reference materialization

The diagnostic sampler was also enabled during world loading and stopped before gameplay warmup. On the medium fixture, 9,070 sampled private-cell reads occurred across 26,577,177 indexer calls. `Liquid.SettleWaterAt` accounted for 5,973 samples, the native fairy log scan for 3,090, and water checking for seven. The read-only fairy log scan now uses one value snapshot per inspected cell, preserving native scan direction, bounds, active/type/liquid checks and stump coordinate resolution. The subsequent mutable liquid path is not changed.

In a follow-up diagnostic run on the same fixture with the new specialization, the fairy scan disappeared from the sampled materializations (5,980 remaining samples across 26,180,313 calls, including the same 5,973 liquid samples). Before warmup, the number of published cells fell from 1,130,618 to 738,181, a reduction of 392,437. Both diagnostic runs verified 255 peers and the expected 120 world updates and payload hashes. These instrumented results establish the materialization reduction, not timing. `VEGA_BENCH_TILE_STARTUP_PROMOTIONS=1` enables the startup-only sampler in the benchmark plugin; leave it disabled during clean comparisons.

The clean startup-focused ABBA series used the same medium-world fixture, adapter and benchmark plugin, without the sampler, 300 warmup ticks and 600 measured updates. A is the census/sight build; B additionally specializes the fairy scan (`1.2.0-tiledata.10.14`). All four trials verified 255 peers and payload hashes.

| Run | Network ready ms | Published cells before warmup | Private MiB | Busy p99 ms | Over-budget ticks |
| --- | ---: | ---: | ---: | ---: | ---: |
| A1 | 8789.7 | 1,130,618 | 690.34 | 21.64 | 140 |
| B1 | 8522.2 | 738,181 | 662.28 | 21.83 | 139 |
| B2 | 8570.8 | 738,181 | 665.66 | 21.79 | 169 |
| A2 | 8910.7 | 1,130,618 | 691.83 | 20.27 | 100 |

The scan specialization reduces published cells by 34.7%, process-private memory by approximately 27 MiB, and time to network readiness by approximately 304 ms in this series. Tick p99 and deadline misses did not improve. The structural backend remains opt-in; do not interpret the startup specialization as a gameplay latency improvement. Raw fixtures are in `D:/VegaBuilds/tile-data-census-1796120274555/fairy-ab*`. The complete suite on the latest experimental runtime passed (1,175 passed, 10 skipped); the public-runtime build passed (1,167 passed, 10 skipped). Tests include native stump coordinates and wet/inactive log exclusion in normal and remix worlds. The standalone 14-byte layout, ownership, header and decoder probes also passed on the census/sight build.

The latest runtime also passed the generated-world deployment smoke, including native REST world operations, schematic export, sandbox readiness and isolation, shared admission, graceful shutdown and parity commands.

## Remaining migration

The canonical native path still contains reference-typed locals, calls accepting ITile, null/reference comparisons involving more than one instruction, object creation and retained references. The scoped flat/paged store probes do not substitute for a fully native structural gameplay path. Further work must migrate these uses, account for provider replacement and asynchronous readers, and re-run generation, loading, saving, liquid, lighting, wiring, network and plugin regressions. Paged remains the deployment default until the complete gameplay comparison demonstrates a benefit.

## Coordinate-adapter comparison

TShock 6.2.1 selects TSAPI's [ConstileationProvider](https://github.com/Pryaxis/TSAPI/blob/33cbc2a598a7173f63e23d420b70f1be17f27844/TerrariaServerAPI/TerrariaApi.Server/ConstileationProvider.cs) by default. Its 14-byte cells are stored in a flat array and exposed through native Tile-derived references. The original FakeProvider uses 14-byte cells in rectangular arrays, coordinate adapters, and a separate ushort index map for layer selection. Its shared air collection is intended for views outside overlays; canonical cells need independent mutable state.

Vega's experimental `CompactNativeTileCollection` uses 64-by-64 lazy pages, 14-byte value cells, presence bits, and managed coordinate adapters. It runs on the public TerrariaRuntime 1.1.10 without structural IL specialization. A bounded 65,536-entry cache retains frequently used adapters. Evicted adapters remain valid while their callers hold them; a retained adapter keeps its page alive. Clone returns a detached native Tile. Assignment copies data, so retained references track their coordinates. This differs from native reference identity and aliasing, and needs qualification in reference-sensitive algorithms. Presence distinguishes missing cells from empty tiles.

Select the standalone experimental mode with `--vega-compact-tiles=on` or `VEGA_COMPACT_TILES=on`; packed and compact modes are mutually exclusive. The default remains Paged.

The 600-tick medium-world A/B used the same RC3 source with only the adapter cache changed. A reuses the last adapter, B uses the bounded cache.

| Run | Busy p99 ms | Over-budget ticks | Allocated bytes | GC pause ms | Private MiB |
| --- | ---: | ---: | ---: | ---: | ---: |
| A1 | 26.58 | 524 | 6,233,467,312 | 907.88 | 566.6 |
| B1 | 26.29 | 142 | 399,009,096 | 192.11 | 614.7 |
| B2 | 26.10 | 204 | 408,111,464 | 210.41 | 611.0 |
| A2 | 27.48 | 476 | 6,233,860,928 | 837.92 | 578.8 |

The bounded cache cuts allocations by approximately 94% and lowers the number of late ticks. It retains more process memory and only modestly improves p99. The control is a safe managed approximation of the TShock/FakeProvider technique, not a measurement of TShock's raw-pointer implementation.

The follow-up used 18 sequential trials with 255 loopback peers and 1,200 measured native updates per run. Paged and Compact use the same RC3 source snapshot, stock TerrariaRuntime 1.1.10, and differ only by storage selection. Data14 uses the biome-source-specialized build from the prior A/B. Each size ran Paged, Compact, Data14, then the reverse order. All trials verified the expected peer counts and payload hashes.

| World | Mode | Private MiB | CPU ms/tick | Busy p50/p95/p99/p99.9 ms | Busy > 16.67 ms | GC pause ms | Allocated MiB | Uncapped updates/s |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| small | Paged | 534.99 | 46.35 | 13.00/17.04/18.34/23.00 | 194/2400 | 110.92 | 601.38 | 73.37 |
| small | Compact | 434.32 | 52.21 | 13.57/18.53/22.28/29.76 | 403/2400 | 242.96 | 675.93 | 69.02 |
| small | Data14 | 452.57 | 51.93 | 14.28/18.82/21.83/25.81 | 456/2400 | 148.68 | 606.52 | 67.59 |
| medium | Paged | 883.78 | 51.09 | 13.23/17.74/19.02/21.77 | 310/2400 | 101.81 | 618.24 | 71.71 |
| medium | Compact | 611.54 | 52.25 | 14.46/19.89/25.54/29.44 | 679/2400 | 395.09 | 757.26 | 65.01 |
| medium | Data14 | 694.58 | 53.70 | 14.51/19.56/21.43/25.17 | 690/2400 | 176.37 | 626.82 | 65.02 |
| large | Paged | 1235.65 | 62.58 | 16.79/21.41/23.76/25.86 | 1209/2400 | 164.59 | 675.51 | 57.86 |
| large | Compact | 779.81 | 63.65 | 18.24/25.50/31.84/35.98 | 1844/2400 | 661.24 | 1103.44 | 51.92 |
| large | Data14 | 899.56 | 69.80 | 17.60/23.44/26.35/33.33 | 1640/2400 | 246.68 | 687.08 | 54.06 |

| World | Mode | Network ready ms | WLD tile-section encode ms | 32 network sections ms |
| --- | --- | ---: | ---: | ---: |
| small | Paged | 5528.05 | 109.94 | 25.40 |
| small | Compact | 6659.40 | 316.00 | 65.12 |
| small | Data14 | 6529.15 | 177.77 | 30.31 |
| medium | Paged | 6631.25 | 245.31 | 29.03 |
| medium | Compact | 8418.90 | 629.30 | 53.21 |
| medium | Data14 | 8642.25 | 375.98 | 27.56 |
| large | Paged | 8501.00 | 403.11 | 26.32 |
| large | Compact | 10130.20 | 1089.18 | 53.21 |
| large | Data14 | 10370.20 | 615.79 | 29.56 |

Compact has the lowest private memory. On a large world it saves about 456 MiB compared with Paged and 120 MiB compared with Data14. Its p99, GC pauses and codec times are worse than those of Data14; it also has coordinate-based assignment semantics. The default remains Paged, and Compact is an explicit experiment rather than a replacement for reference-safe native storage. A generated small-world deployment smoke passed with the coordinate-adapter backend (before the bounded-cache refinement), and both cache variants passed the value/clone and byte-exact codec tests.

