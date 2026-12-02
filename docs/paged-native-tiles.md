> Historical RC8 and earlier architecture. RC9 exclusively uses TerrariaRuntime native SoA; the Paged switches below no longer apply.

# Paged native tile storage

Vega uses lazy pages by default for the canonical Terraria tile **reference grid**, while keeping every native `ITile` object and its behavior unchanged.

The option is applied at startup and enabled by default:

```json
{
  "pagedTileStorageEnabled": null
}
```

The distributed `null` lets the runtime select its default (Paged for the ordinary build, native SoA for the explicit source profile). Set an explicit boolean, or override it with `VEGA_PAGED_TILES=on` or `--vega-paged-tiles=on` for the ordinary build. Use `off` to retain the stock collection. Primary and sandbox processes each own their own canonical collection. Vega installs the factory before native `Main.tile` initialization and rejects startup with paging enabled if the expected collection cannot be selected; it never replaces an already loaded world.

## Why pages instead of replacing tiles

Terraria 1.4.6.1 initially creates `Main.tile` in `Main::.cctor()` with a maximum grid of 8401 × 2401 references. `WorldGen.clearWorld` clears prior cells to null and creates or clears native objects only in the current active dimensions. The default collection allocates the entire rectangular reference array on its first access, including the unused margin of small and medium worlds.

`PagedNativeTileCollection` stores actual `ITile` references in 64 × 64 lazily allocated pages. Null reads and null writes into an unallocated page do not allocate that page. Page creation uses an atomic publish operation so simultaneous initial writes cannot lose one another. Width and height stay exactly those supplied by the native factory. Assignment is reference assignment, not a copy; aliased references and detached tiles remain valid, and native `CopyFrom`, `Clone`, clearing, coating, liquid and other tile methods are unchanged.

Pages are retained for the lifetime of the collection once allocated. Clearing a cell still releases its tile reference; a later smaller world does not automatically reclaim previously allocated empty reference pages. This avoids a concurrent page-retirement race. Fresh isolated workers benefit from the missing margins. The existing world-image loader retains its conservative serial tile-write path for custom collections; it does not replace the canonical tile grid.

## Packed tile limitation

The older FakeProvider `StructTile` packs the raw nine tile fields into 14 bytes, which remains the payload size for modern native tiles. Its `TileProvider` returns a new coordinate-based `TileReference` for each read and copies fields on assignment. That is suitable for a deliberately value-oriented overlay, but it is not equivalent to the canonical collection: repeated reads return different objects, null and empty tile are conflated, assigning the same object to two coordinates does not create a native alias, and `MemberwiseClone` of a coordinate wrapper remains attached to its backing coordinates. The older implementation also has an explicit `ITile.sTileHeader` setter that discards writes. Copying this behavior into native storage would be incorrect.

Making coordinate wrappers permanent would require a reference identity table and an object per materialized tile, cancelling much of the compact-payload saving. A packed value engine could use a distinct, explicitly value-based access API, but is not a drop-in `ICollection<ITile>` implementation. Native `Tile` object storage is intentionally not changed by the paged backend.

## Storage decision

Packed, Compact and structural TileData storage were tested and removed. Paged remains the only Vega-owned canonical world provider, with a stock-grid diagnostic opt-out. See the [archived structural storage experiment](native-tile-data.md). Separate detached snapshots used in world images, schematics and FakeProvider overlays are unchanged.

## Verification

### Historical Vega packed versus paged, 30 November 2026

The Windows x64 comparison used the same Release server, TerrariaRuntime 1.1.9, a copy of a 6400 x 1800 world and one storage switch. With the world-image cache disabled, the server accepted a loopback client, processed its chat command and saved on shutdown in both modes. One cold start per mode gave 718.7 MiB paged versus 575.9 MiB packed in process private bytes before login, and 723.0 versus 595.8 MiB after login. Time to listen rose from 6.73 to 10.11 seconds. A separate packed run with the cache enabled saved the world and reloaded it with a verified cache hit.

The full-world mixed gameplay harness used 255 loopback peers, 300 warm-up ticks and 600 measured ticks per process. Each run delivered matching payload hashes to all peers. The same four runs are shown in execution order.

| Storage | Private memory, MiB | CPU, process s | Busy tick p99, ms | Busy ticks above 16.67 ms | GC pauses, total ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| Paged A1 | 793.8 | 37.97 | 26.80 | 375 | 66.5 |
| Packed B1 | 700.5 | 33.36 | 34.45 | 134 | 359.8 |
| Packed B2 | 714.9 | 33.83 | 38.08 | 179 | 384.8 |
| Paged A2 | 796.5 | 28.98 | 20.11 | 80 | 57.7 |

Packed mode reduced process private memory in both load pairs. Tick p99 and cumulative GC pauses increased in both pairs. CPU time and the number of missed deadlines varied between the paged runs. Keep packed mode opt-in while investigating object promotion during gameplay. The separate synthetic collision numbers below measure a different workload.

### GC pauses during packed-world ticks

A second ABBA test kept packed storage enabled in all four processes and changed only the allocation of the 4096-element tile-value arrays. The candidate allocated them on the .NET pinned object heap. The harness sampled cumulative process GC pause time at each tick boundary. A pause in the interval may overlap simulation, packet injection, or pacing.

| Run | Busy tick p99, ms | Busy ticks above 16.67 ms | Over-budget intervals with GC | GC pause in those intervals, ms | Private memory, MiB |
| --- | ---: | ---: | ---: | ---: | ---: |
| Ordinary A1 | 36.23 | 201 | 21 | 381.7 | 706.0 |
| Pinned B1 | 33.47 | 166 | 21 | 352.7 | 690.3 |
| Pinned B2 | 38.08 | 197 | 21 | 370.0 | 690.7 |
| Ordinary A2 | 32.36 | 215 | 21 | 364.2 | 707.7 |

All runs verified 600 native updates and matching payload hashes for 255 peers on the same TerrariaRuntime 1.1.9 build. All measured GC pause time fell in over-budget intervals, but most overruns occurred without a GC pause. Pinning saved about 16 MiB and did not consistently improve p99, so the release uses ordinary arrays. On the A1 slow ticks the mean native update took 11.43 ms and movement sends took another 6.43 ms. These measurements motivate separate work on simulation and movement fan-out as well as GC.

### Historical packed collision prototype, 30 November 2026

The archived TerrariaRuntime commit `92effc2` contains `tests/PackedCollisionProbe`, which compares the native four-integer `Collision.SolidTiles` overload with a direct read of packed tile values. The prototype preserves the order of the native bounds, missing-cell, active, actuated, solid and solid-top checks. A separate presence bitmap distinguishes missing cells from air. Run `PackedCollisionProbe verify` to compare every answer in a deterministic set of 65,536 rectangles against the patched engine. Run `native` and `packed` in separate processes for the memory and timing measurements.

| Medium synthetic grid, 6400 × 1800 | Native objects, A₁ / A₂ | Packed values, B₁ / B₂ |
| --- | ---: | ---: |
| Retained managed grid, MiB | 437.6 / 437.6 | 155.2 / 155.2 |
| 65,536 rectangle queries, median ms | 50.96 / 50.93 | 13.87 / 14.07 |
| Managed bytes allocated across nine measured scans | 0 / 0 | 0 / 0 |

Each run used a fresh process, a grid with about one missing cell per 191 positions, three warm-up scans and nine timed scans. The reference grid had the exact fixture dimensions. These numbers describe tile storage and this collision overload. The benchmark does not implement mutable `ITile` aliases, plugin references retained across assignment, saving or world loading. The default Vega configuration uses the paged reference grid.

The isolated `Vega.TileStorage.Benchmarks` project exercises the actual native construction hook without loading or saving any world. Run each variant in a separate process:

```powershell
dotnet run --project benchmarks/Vega.TileStorage.Benchmarks -c Release -- default small
dotnet run --project benchmarks/Vega.TileStorage.Benchmarks -c Release -- paged small
dotnet run --project benchmarks/Vega.TileStorage.Benchmarks -c Release -- default medium
dotnet run --project benchmarks/Vega.TileStorage.Benchmarks -c Release -- paged medium
```

The synthetic reference-map workload deliberately assigns the same tile object to every occupied cell, isolating reference-grid allocation and access from the unchanged per-tile object storage. It measures native `Tile` and coordinate-wrapper object allocation separately. Production evaluation also needs disposable native world load/save/reload and ordinary gameplay measurements; synthetic grid results alone do not establish a gameplay TPS improvement.

On Windows x64, with TerrariaRuntime 1.1.5 and the same Vega Release build, the disposable-world A/B gave:

| Metric | Small default | Small paged | Medium default | Medium paged |
|---|---:|---:|---:|---:|
| Reference-map allocation (synthetic, MB) | 161.37 | 41.12 | 161.37 | 95.10 |
| Idle server working set (MiB) | 559.82 | 447.69 | 767.19 | 707.79 |
| Full active scan (synthetic, ms) | 30.97 | 56.49 | 69.52 | 129.81 |

The native servers saved both fixtures successfully; the resulting worlds and rolling backups had identical tile and entity bytes, and the stock collection reloaded both saved worlds. Only native timestamp and cloud-state header bytes varied between the independent processes. The paged synthetic scan was about 1.8 times slower, and native save throughput did not improve. Paging is therefore an optional memory tradeoff, particularly for small isolated worlds, not a universal speed improvement.

### Small world: heap and network load

On Windows x64 with Terraria 1.4.6.1, both modes ran the same small world with the stock TCP transport. Separate GC heap captures before players joined showed one 161,366,448-byte rectangular tile-reference array with the default grid, versus about 41.2 MB of page arrays and page directory with paging. Both retained 5,040,000 native `Terraria.Tile` objects. Reported managed heap size fell from 484 to 369 MiB. The private commit on an idle empty server fell from 534 to 417 MiB (official Terraria 1.4.6.1: 407 MiB on the same world, using a different .NET runtime).

| Full workload (one 12-second phase per mode) | Default grid | Paged grid |
| --- | ---: | ---: |
| Working set (MiB) | 641.3 | 530.0 |
| CPU (process-seconds) | 13.56 | 13.03 |
| Movement p99 (ms) | 28.55 | 28.63 |
| Chat p99 (ms) | 64.57 | 59.83 |

All 64 simulated clients remained connected during movement, shots, chat, and the two-boss phase in both runs. These were loopback clients, not full gameplay clients. One run per mode does not establish a CPU or latency improvement. Large-world and real-client workloads require separate validation.
