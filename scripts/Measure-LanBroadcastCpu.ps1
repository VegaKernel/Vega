# Measure an already running Windows Vega server. Keep its player count and UI mode
# constant for the entire run. dotnet-trace must be installed on the measuring host.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][int]$ServerProcessId,
    [string]$DotnetTrace = 'dotnet-trace',
    [ValidateRange(1, 300)][int]$SecondsPerSample = 30,
    [ValidateRange(1, 20)][int]$Samples = 3
)

$ErrorActionPreference = 'Stop'
$server = Get-Process -Id $ServerProcessId
$directory = [IO.Directory]::CreateDirectory([IO.Path]::Combine([IO.Path]::GetTempPath(), "vega-lan-$([guid]::NewGuid())"))
$trace = Join-Path $directory.FullName 'lan.nettrace'
$profile = Join-Path $directory.FullName 'lan.speedscope.json'
try {
    & $DotnetTrace collect -p $ServerProcessId --profile dotnet-sampled-thread-time --duration 00:00:08 -o $trace | Out-Host
    if ($LASTEXITCODE) { throw 'Could not collect the server trace.' }
    & $DotnetTrace convert $trace --format Speedscope | Out-Host
    if ($LASTEXITCODE) { throw 'Could not convert the server trace.' }
    $data = Get-Content -LiteralPath $profile -Raw -Encoding UTF8 | ConvertFrom-Json
    $frames = $data.shared.frames
    $matchesByThread = @(foreach ($threadProfile in $data.profiles) {
        foreach ($event in $threadProfile.events) {
            if ($frames[$event.frame].name -like '*Terraria.Netplay.BroadcastThread(*') {
                if ($threadProfile.name -match '^Thread \((\d+)\)') { [int]$Matches[1] }
                break
            }
        }
    })
    if ($matchesByThread.Count -ne 1) { throw "Expected one LAN thread, found $($matchesByThread.Count)." }
    $threadId = $matchesByThread[0]
    function Read-Cpu {
        $server.Refresh()
        $thread = $server.Threads | Where-Object Id -eq $threadId
        if (!$thread) { throw 'The measured LAN thread exited.' }
        [pscustomobject]@{ Wall = [Diagnostics.Stopwatch]::GetTimestamp(); Process = $server.TotalProcessorTime; Lan = $thread.TotalProcessorTime }
    }
    Start-Sleep -Seconds 8
    $previous = Read-Cpu
    for ($i = 1; $i -le $Samples; $i++) {
        Start-Sleep -Seconds $SecondsPerSample
        $current = Read-Cpu
        [pscustomobject]@{
            Sample = $i
            ServerProcessId = $ServerProcessId
            LanThreadId = $threadId
            WallSeconds = ($current.Wall - $previous.Wall) / [Diagnostics.Stopwatch]::Frequency
            ProcessCpuMs = ($current.Process - $previous.Process).TotalMilliseconds
            LanCpuMs = ($current.Lan - $previous.Lan).TotalMilliseconds
        }
        $previous = $current
    }
} finally {
    $server.Dispose()
    foreach ($name in 'lan.nettrace','lan.nettrace.etlx','lan.speedscope.json') {
        $file = Join-Path $directory.FullName $name
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
    if (@(Get-ChildItem -LiteralPath $directory.FullName -Force).Count -eq 0) { [IO.Directory]::Delete($directory.FullName) }
}
