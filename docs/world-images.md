# Vega World Image

Terraria `.wld` remains Vega's canonical persistence and recovery format. A `.vworld` file is an optional, disposable runtime cache beside the source world. It is never the only copy of world state and is never a save target.

## Vega 1.0 policy

Vega enables the cache on a normal world launch:

```text
Vega.Server -world path/to/world.wld
```

Or select an existing image directly:

```text
Vega.Server -world path/to/world.vworld
```

Direct `.vworld` selection enables image mode automatically. Before Terraria starts,
Vega resolves the companion `.wld` as the canonical save/recovery path; the validated
image remains the actual load source. The companion `.wld` must remain beside the image.

Use `--vega-world-image=off` to disable the cache for a launch. Vega removes this option before passing arguments to Terraria.

On the first enabled load Vega uses `.wld` and builds a file-derived `world.vworld` in the background when the standalone decoder supports the source version (up to 319). For native Terraria 1.4.6.1 (world version 329), Vega captures the decoded tile runs during the first vanilla load and fingerprints the same source stream. The background worker can publish a tile cache before the first save. A subsequent local save also captures liquid state. A later load reads the embedded source section and optimized runtime sections from `.vworld`, but only after validating the source content fingerprint, Terraria format version, Vega schema, compiler parameters, manifest and section checksums. A stale or incompatible image is rebuilt when a supported source or a fresh native snapshot is available. A corrupt image is moved to `world.vworld.corrupt`; startup continues from `.wld`.

Terraria's normal `save`, shutdown save, and configurable autosave all write the authoritative `.wld`. Immediately after every completed local save, Vega captures detached packed tile runs, liquid state and the canonical source SHA-256 while the save caller still owns a consistent world view. Binary encoding of the detached runs, image I/O, repeated fingerprint validation and atomic publication then run through one coalesced background build queue. Concurrent save requests cannot run competing `.vworld.tmp` writers, and shutdown waits for the pending rebuild. If another save changes the source before publication, that build is rejected rather than pairing old runtime state with a new source. There is no separate “save as `.vworld`” command because cache refresh is part of the save lifecycle. Never delete the `.wld` after an image is generated.

Generation writes `world.vworld.tmp`, flushes it to durable storage, reopens and validates the complete artifact, then atomically replaces the previous image. Neither the source `.wld` nor the previous valid image is modified before validation succeeds.

## Schema 2

The binary layout is private to `Vega.Terraria`:

```text
VegaWorldImage
|-- SourceWorld     original .wld bytes and SHA-256
|-- TileRuns        64-column chunks of fixed packed tile runs and SHA-256
|-- LiquidState     runtime Liquid/LiquidBuffer queues and counters, when captured
|-- Manifest        schema, Terraria version, snapshot flags, source fingerprint and compiler parameters
`-- Footer          manifest offset, length and SHA-256
```

Tile chunks are restored with at most four workers when Terraria uses the known disjoint-write collection implementation; custom tile collections use the sequential fallback. Runtime snapshots preserve liquid queue entries and their transient tile flags. The historical fast liquid-restore path is disabled for the current native runtime; ordinary native liquid initialization still runs, even when the tile cache is hit. Any format, checksum or source mismatch falls back to `.wld`.

Chests, signs, NPCs and tile entities still load from the embedded canonical source. Their measured creation time is small compared with tile reconstruction and liquid settling, so schema 2 does not add speculative duplicate indexes for them.

## Startup telemetry

Structured `world-image` log records and `OperationsSnapshot.WorldLoad` expose:

- cache hit/miss and machine-readable reason;
- whether the hit contains a full runtime snapshot;
- fallback and quarantine behavior;
- source/image size;
- file read, tile decode, chest, sign, NPC, tile-entity and post-load durations;
- `.wld`, image-build, image-load and `WorldReady` durations;
- allocation and GC deltas.

## Schema 1 benchmark record

Measurements were collected on 2026-08-20 with the Release build, .NET 10, TerrariaRuntime 3.3.11 and three real local worlds. Each server run used a temporary world copy, one player slot and a dedicated listener port. "Image" is a validated warm `.vworld`; OS page-cache state was not forcibly flushed, so the figures are engineering evidence rather than a hardware-neutral promise.

| World | Dimensions | Path | Tile decode | Load body | Peak working set | Allocated | GC 0/1/2 |
|---|---:|---|---:|---:|---:|---:|---:|
| Small | 4200×1200 | `.wld` | 162.3 ms | 1465.8 ms | 554 MiB | 4.55 GiB | 284/23/1 |
| Small | 4200×1200 | `.vworld` | 384.9 ms | 1705.0 ms | 571 MiB | 8.36 GiB | 528/22/1 |
| Medium | 6400×1800 | `.wld` | 262.8 ms | 2435.5 ms | 763 MiB | 9.67 GiB | 613/46/2 |
| Medium | 6400×1800 | `.vworld` | 534.5 ms | 2639.3 ms | 792 MiB | 12.37 GiB | 784/45/2 |
| Large | 8400×2400 | `.wld` | 651.7 ms | 4138.0 ms | 1041 MiB | 17.94 GiB | 1145/79/3 |
| Large | 8400×2400 | `.vworld` | 758.6 ms | 4199.4 ms | 1095 MiB | 18.33 GiB | 1167/86/3 |

The standalone compiler benchmark recorded image build times of 253 ms, 617 ms and 504 ms, with bounded managed allocations below 0.7 MiB. Images were 17.6 MB, 39.8 MB and 65.2 MB for source files of 3.1 MB, 6.8 MB and 11.7 MB. Validation cost 13 ms, 29 ms and 48 ms respectively.

That result rejected tile-only schema 1 as a default startup path and directly motivated profiling the complete post-load phase instead of treating binary tile parsing as the whole load.

## Schema 2 runtime-snapshot smoke measurements

The same machine was used for live server comparisons after a real `save` produced schema 2. These are single engineering smoke samples, not the full cold/warm three-world enablement gate.

| World | Dimensions | Path | Tile decode | Post-load | Load body | Allocated |
|---|---:|---|---:|---:|---:|---:|
| Small | 4200×1200 | `.wld` | 240.0 ms | 753.4 ms | 1854.3 ms | 5.28 GB |
| Small | 4200×1200 | runtime `.vworld` | 163.7 ms | 84.6 ms | 1112.5 ms | 2.09 GB |
| Medium | 6400×1800 | `.wld` | 387.9 ms | 925.6 ms | 2954.9 ms | 10.61 GB |
| Medium | 6400×1800 | runtime `.vworld` | 341.5 ms | 174.3 ms | 2180.9 ms | 5.96 GB |

The meaningful gain came from restoring prepared liquid state, not from the tile decoder alone: approximately 40% faster on the small sample and 26% on the medium sample, with substantially fewer allocations. Snapshot capture after save took 192–254 ms on the small world and 501 ms on the medium world; durable publication then took 44–94 ms on the worker. These measurements used the historical liquid-restore implementation.

## Reproducing compiler measurements

```powershell
dotnet run --project benchmarks/Vega.WorldImage.Benchmarks -c Release -- small.wld medium.wld large.wld
```

The harness copies inputs into a temporary directory, builds and validates images there, emits JSON, and removes the temporary copies. It never writes beside the supplied worlds.

## Schema 2 codec ABBA (2026-12-02)

The runtime snapshot's detached runs already have a fixed packed 14-byte tile
payload and 2-byte repetition count. Little-endian machines now write each
owned chunk as one bounded byte span, rather than ten scalar writes per run.
The decoder reads the same fixed packed record in one operation. Big-endian
machines retain the explicit little-endian scalar codec. Format version,
section checksums, source fingerprint, durable flush and atomic publication are
unchanged. For long runs on the built-in Paged provider only, the synchronous
loader traverses bounded page-column segments instead of looking up each
repeated cell independently. The original native CopyFrom is still called on
every destination, preserving object references, aliases and custom tile
semantics. Unknown providers retain the original indexer path, and Paged remains
single-threaded during loading.

A Release net11.0 ABBA replay of three actual schema-v2 Paged world images
compared separately built baseline and final candidate assemblies in fresh
processes. The measured stages were actual native-object tile decoding,
detached snapshot capture, and encoding that snapshot into a pre-sized memory
stream. The allocation of the blank native grid and file validation happened
outside the timed region. These are warm-filesystem codec measurements, not
complete server startup/save times. All four re-encoded tile-section SHA-256
values and lengths matched for each world; all images passed canonical
fingerprint and section validation before being read.

| World | Decode A / B (ms) | Decode change | Capture A / B (ms) | Encode A / B (ms) | Encode speedup |
|---|---:|---:|---:|---:|---:|
| 4200 x 1200 | 262.03 / 257.51 | -1.7% | 133.92 / 133.77 | 74.08 / 6.98 | 10.6x |
| 6400 x 1800 | 338.77 / 313.00 | -7.6% | 255.82 / 258.48 | 153.89 / 14.51 | 10.6x |
| 8400 x 2400 | 418.15 / 377.20 | -9.8% | 442.23 / 442.82 | 264.09 / 23.02 | 11.5x |

The encode improvement is a background-worker stage, not a proportional
reduction in the save caller's pause. Decode and capture allocations matched
the baseline on all sizes. Capture remains the same algorithm: a trial with
page spans in capture yielded only around 0.9–2.2% improvement and was rejected
to avoid an extra provider-specific path. Section sizes were 14,182,348;
32,806,308; and 53,713,188 bytes. The codec means faster decoding and
background rebuilding without a new cache schema, canonical-state copy or
changed provider default. It does not establish improved gameplay TPS or full
start/save latency, and the current liquid restore policy remains unchanged.

The conformance tests compare the optimized writer against independent
scalar schema-v2 bytes containing all nine tile fields, including signed
frames, across page and chunk boundaries. The loader restores them into
both Paged and DefaultCollection grids without replacing existing tile
objects. Existing cache validation/corruption/atomic publication tests also
cover the unchanged persistence contract.

Recreate the stage comparison by building the old and new revisions (with
the benchmark harness in both) to separate artifact directories, then run
A, B, B, A in fresh processes for each adjacent validated WLD/VWORLD pair:

```powershell
dotnet build benchmarks/Vega.WorldImage.Benchmarks -c Release --artifacts-path <output-path>
dotnet <output-path>/bin/Vega.WorldImage.Benchmarks/release/Vega.WorldImage.Benchmarks.dll --runtime <world.wld>
```

This mode reads the supplied pairs without modifying them and reports the
three stage durations, CPU, allocated bytes and re-encoded tile-section
SHA-256. Raw local replay metrics were retained in
`D:/VegaBuilds/world-image-ad-results.jsonl`.

### Whole-server confirmation

The exact A and final D `Vega.Terraria.dll` builds above were also installed
in two otherwise identical clean local server deployments. Four fresh
processes loaded the same medium WLD/VWORLD pair in ABBA order, with the
normal cache enabled, waited for NetworkReady, issued the native save
command, waited for the detached snapshot and atomic image publication,
then shut down gracefully. All four had cache hits without fallback.

| Real medium-world stage | A1 | B1 | B2 | A2 |
|---|---:|---:|---:|---:|
| Tile decode (ms) | 810.8 | 845.2 | 604.0 | 823.1 |
| Whole world-load metric (ms) | 3451.1 | 2935.5 | 3156.9 | 3683.3 |
| Synchronous snapshot capture (ms) | 348.5 | 346.5 | 347.5 | 356.1 |
| Background image build/publication (ms) | 601.1 | 206.5 | 198.4 | 619.1 |

The background publication result was consistent: approximately 610 to
202 ms on average, about 3x faster. Whole world-load measurements averaged
3.57 to 3.05 seconds, but the tile-decode and post-load times varied
substantially, so the end-to-end load advantage is preliminary. The
synchronous capture pause remained essentially unchanged. All four saved
the same world and image sizes (6,846,656 and 39,643,869 bytes), with
unchanged input SHA-256 and no image failures.

An additional process reopened the final B2-produced saved WLD/VWORLD pair.
It again reported a cache hit without fallback and successfully rebuilt and
published the image. Its whole-load duration was 3.69 seconds, reinforcing
that the stable improvement here is background publication, not a guaranteed
percentage reduction of every startup.

The existing `scripts/Measure-WorldImageSnapshot.ps1` with
`-RequireInitialCacheHit` reproduces the full-server path. Local evidence:
`D:/VegaBuilds/full-world-image-abba-9aef2941`.
This complements, rather than replaces, the controlled codec comparison.
