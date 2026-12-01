param(
    [Parameter(Mandatory)][string]$BaselineServer,
    [Parameter(Mandatory)][string]$TileData14Server,
    [string]$TileData16Server,
    [Parameter(Mandatory)][string]$WorldDirectory,
    [Parameter(Mandatory)][string]$BenchmarkPlugin,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateRange(1000,3600)][int]$Ticks = 1200,
    [switch]$ComparePagedToData14,
    [switch]$CompareWithCompact
)
$ErrorActionPreference = 'Stop'
if ($ComparePagedToData14 -and $CompareWithCompact) { throw 'Select one comparison.' }
if (!$ComparePagedToData14 -and !$CompareWithCompact -and !$TileData16Server) { throw 'The full layout comparison requires TileData16Server.' }
$roots = @{ Paged = $BaselineServer; Packed = $BaselineServer; Compact = $BaselineServer; Data14 = $TileData14Server; Data16 = $TileData16Server }
$orderOfModes = if ($ComparePagedToData14) { @('Paged','Data14','Data14','Paged') }
elseif ($CompareWithCompact) { @('Paged','Compact','Data14','Data14','Compact','Paged') } else {
    @('Paged','Packed','Data14','Data16','Data16','Data14','Packed','Paged')
}
$destination = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -Type Directory -Force -Path $destination | Out-Null
$csv = Join-Path $destination 'gameplay.csv'
if (Test-Path -LiteralPath $csv) { throw "Choose a new results directory. $csv already exists." }
$previousPacked = $env:VEGA_PACKED_TILES
$previousPaged = $env:VEGA_PAGED_TILES
$previousCompact = $env:VEGA_COMPACT_TILES
$previousCodecs = $env:VEGA_BENCH_TILE_CODECS
try {
    $env:VEGA_PAGED_TILES = 'on'
    $env:VEGA_BENCH_TILE_CODECS = '1'
    foreach ($size in @('small','medium','large')) {
        $world = (Resolve-Path -LiteralPath (Join-Path $WorldDirectory "$size.wld")).Path
        $worldSha = (Get-FileHash -LiteralPath $world -Algorithm SHA256).Hash
        $order = 0
        foreach ($mode in $orderOfModes) {
            $order++
            $env:VEGA_PACKED_TILES = if ($mode -in @('Paged','Compact')) { 'off' } else { 'on' }
            $env:VEGA_COMPACT_TILES = if ($mode -eq 'Compact') { 'on' } else { 'off' }
            $root = $roots[$mode]
            $trial = Join-Path $destination "$size-$order-$mode"
            $text = & "$PSScriptRoot/Measure-MixedGameplay.ps1" -ServerRoot $root -WorldFile $world -OutputDirectory $trial `
                -BenchmarkPlugin $BenchmarkPlugin -Ticks $Ticks -Modes optimized -TransportModes ordered -ServerTransportDefaults -FullWorld
            $r = ($text -join [Environment]::NewLine) | ConvertFrom-Json
            if ($r.VerifiedWorldUpdates -ne $Ticks -or $r.Players -ne 255 -or
                $r.Loopback.ValidatedPeers -ne 255 -or !$r.Loopback.PayloadHashVerified) { throw "Incomplete trial $trial" }
            $log = Get-ChildItem -LiteralPath $trial -Recurse -File -Filter vega-operations.jsonl | Select-Object -First 1
            $ready = @()
            if ($log) {
                $ready = @(Get-Content -LiteralPath $log.FullName | ForEach-Object {
                    $record = $_ | ConvertFrom-Json
                    if ($record.Source -eq 'lifecycle' -and $record.Text -match 'Vega NetworkReady\s+([0-9.]+) ms') {
                        [double]::Parse($Matches[1], [Globalization.CultureInfo]::InvariantCulture)
                    }
                })
            }
            if ($ready.Count -eq 0) { throw "Missing network-ready timing for $trial" }
            $codecFile = Get-ChildItem -LiteralPath $trial -Recurse -File -Filter tile-codecs.json | Select-Object -First 1
            if (!$codecFile) { throw "Missing tile-codec timing for $trial" }
            $codec = Get-Content -LiteralPath $codecFile.FullName -Raw | ConvertFrom-Json
            $result = [pscustomobject]@{
                Size = $size; Order = $order; Storage = $mode; Ticks = $r.VerifiedWorldUpdates; Players = $r.Players
                BusyP50Ms = $r.Busy.P50Ms; BusyP95Ms = $r.Busy.P95Ms; BusyP99Ms = $r.Busy.P99Ms; BusyP999Ms = $r.Busy.P999Ms
                OverBudget = $r.BusyOverruns; CadenceOverBudget = $r.CadenceOverruns; CpuMs = $r.CpuMs; GcPauseMs = $r.GcPauseMs
                Gen0Collections = $r.Gen0Collections; Gen1Collections = $r.Gen1Collections; Gen2Collections = $r.Gen2Collections
                NetworkReadyMs = $ready[0]
                SaveTileSectionMs = $codec.SaveTileSectionMs; WorldTileBytes = $codec.WorldTileBytes
                NetworkSectionsMs = $codec.NetworkSectionsMs; NetworkSectionBytes = $codec.NetworkSectionBytes
                PrivateBytes = $r.PrivateBytes; AllocatedBytes = $r.AllocatedBytes
                ReferenceCellsBeforeWarmup = $r.ReferenceCellsBeforeWarmup; ReferenceCellsAtStart = $r.ReferenceCellsAtStart
                ReferenceCellsAtEnd = $r.ReferenceCellsAtEnd
                UncappedUpdatesPerSecond = 1000.0 * $r.Ticks / $r.WallMs
                IntervalP50Ms = $r.Cadence.P50Ms; IntervalP95Ms = $r.Cadence.P95Ms
                IntervalP99Ms = $r.Cadence.P99Ms; IntervalP999Ms = $r.Cadence.P999Ms
                Movement = $r.MovementUpdates; Hits = $r.Hits; Messages = $r.Messages; WorldSHA256 = $worldSha
                RuntimeSHA256 = (Get-FileHash -LiteralPath (Join-Path $root 'libs/TerrariaRuntime.dll')).Hash
                AdapterSHA256 = (Get-FileHash -LiteralPath (Join-Path $root 'libs/Vega.Terraria.dll')).Hash
            }
            $result | Export-Csv -NoTypeInformation -Append -LiteralPath $csv -Encoding utf8
            Write-Host "$size $order $mode p99 $($r.Busy.P99Ms) ms, late $($r.BusyOverruns)/$Ticks"
        }
    }
} finally {
    $env:VEGA_PACKED_TILES = $previousPacked
    $env:VEGA_PAGED_TILES = $previousPaged
    $env:VEGA_COMPACT_TILES = $previousCompact
    $env:VEGA_BENCH_TILE_CODECS = $previousCodecs
}
