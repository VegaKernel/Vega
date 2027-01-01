param(
    [Parameter(Mandatory = $true)]
    [string] $ServerRoot,
    [int] $TimeoutSeconds = 180,
    [string] $WorldFile,
    [switch] $TestSandboxIsolation,
    [switch] $TestOrderedTransport,
    [switch] $TestDeferredWake,
    [switch] $TestProducerBatching,
    [switch] $TestParityCommands,
    [switch] $TestServerBots,
    [int] $BotTrackTileX = 0,
    [int] $BotTrackFloorY = 0,
    [switch] $KeepFixtureOnFailure
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Get-VegaSessionLog.ps1"
$smokePassed = $false
if ($TestProducerBatching) { $TestDeferredWake = $true }
if ($TestDeferredWake) { $TestOrderedTransport = $true }
if (($BotTrackTileX -gt 0 -or $BotTrackFloorY -gt 0) -and
    (!$TestServerBots -or !$WorldFile -or $BotTrackTileX -le 0 -or $BotTrackFloorY -le 0)) {
    throw 'Bot navigation track requires TestServerBots, WorldFile and both track coordinates.'
}
$source = (Resolve-Path -LiteralPath $ServerRoot).Path
$onWindows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
$serverHost = if ($onWindows) { 'Vega.Server.exe' } else { 'Vega.Server' }
$required = @(
    $serverHost,
    'Vega.Server.dll',
    'libs/Vega.Contracts.dll',
    'libs/Vega.Core.dll',
    'libs/Vega.PluginSerialization.dll',
    'libs/Vega.Persistence.dll',
    'libs/TerraRuntime.Schematics.dll',
    'libs/Vega.Regions.dll',
    'libs/TerrariaServer.dll',
    'licenses/FNA-LICENSE',
    'licenses/FNA-monoxna.LICENSE',
    'ServerPlugins/Vega.Modules.Pvp.dll',
    'ServerPlugins/Vega.Modules.Navigation.dll',
    'ServerPlugins/Vega.Modules.Bots.dll',
    'ServerPlugins/Vega.Modules.Restrictions.dll',
    'config/server.json',
    'config/network.json',
    'config/primary-character-persistence.json',
    'config/database.json',
    'config/soft-restart.json'
)
$missing = $required | Where-Object {
    -not (Test-Path -LiteralPath (Join-Path $source $_) -PathType Leaf)
}
if ($missing.Count -ne 0) {
    throw "Deployable server is incomplete: $($missing -join ', ')."
}
foreach ($desktop in @('FNA.dll', 'ReLogic.dll', 'System.Windows.Forms.dll')) {
    if ((Test-Path -LiteralPath (Join-Path $source $desktop)) -or (Test-Path -LiteralPath (Join-Path "$source/libs" $desktop))) {
        throw "Unexpected external desktop dependency: $desktop"
    }
}

Get-ChildItem -LiteralPath (Join-Path $source 'config') -Filter '*.json' -File |
    ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json | Out-Null }

$smokeRoot = Join-Path ([IO.Path]::GetTempPath()) ("vega-deployment-smoke-" + [Guid]::NewGuid().ToString('N'))
$deploy = Join-Path $smokeRoot 'server'
$process = $null
function Get-LoopbackPort {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try { $listener.Start(); return $listener.LocalEndpoint.Port }
    finally { $listener.Stop() }
}

function Get-TokenFingerprint([string] $token) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($token))).Replace('-', '') }
    finally { $sha.Dispose() }
}

function Wait-SmokeText([string] $path, [string] $pattern, [int] $seconds = 60) {
    $until = [DateTime]::UtcNow.AddSeconds($seconds)
    while (-not $process.HasExited -and [DateTime]::UtcNow -lt $until) {
        $file = if ($path.EndsWith('.jsonl') -or $path.EndsWith('.log')) { $path } elseif (Test-Path -LiteralPath $path -PathType Container) { Get-VegaSessionLog $path } else { $path }
        if ($file -and (Test-Path -LiteralPath $file -PathType Leaf) -and (Get-Content -LiteralPath $file -Raw -Encoding UTF8 -ErrorAction SilentlyContinue) -match $pattern) { return }
        Start-Sleep -Milliseconds 200
    }
    throw "Expected '$pattern' was not observed in '$path'."
}

function Send-SmokeCommand([string] $command) {
    $encoding = if ($onWindows) { [Text.Encoding]::Unicode } else { [Text.Encoding]::UTF8 }
    $bytes = $encoding.GetBytes("$command`n")
    $process.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
    $process.StandardInput.BaseStream.Flush()
}

try {
    New-Item -ItemType Directory -Path $deploy -Force | Out-Null
    Copy-Item -Path (Join-Path $source '*') -Destination $deploy -Recurse -Force
    foreach ($relative in @('data', 'logs', 'worlds', 'schematics')) {
        $generated = Join-Path $deploy $relative
        if ([IO.Directory]::Exists($generated)) { [IO.Directory]::Delete($generated, $true) }
    }
    if ($TestOrderedTransport -or $TestDeferredWake) {
        # Change only the disposable deployment copy, never the source package.
        $networkPath = Join-Path $deploy 'config/network.json'
        $network = Get-Content -LiteralPath $networkPath -Raw | ConvertFrom-Json
        $network.orderedQueueDiagnostics = $true
        $network.orderedBatchRequests = 16
        if ($TestDeferredWake) {
            $network.orderedDeferredWakeMilliseconds = 2
        }
        $network | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $networkPath -Encoding UTF8
    }
    if ($TestSandboxIsolation) {
        $fixtureProject = Join-Path $PSScriptRoot '../tests/Vega.HotReload.HealthyTestPlugin/Vega.HotReload.HealthyTestPlugin.csproj'
        $fixtureOutput = Join-Path $smokeRoot 'fixture-plugin'
        dotnet build $fixtureProject -c Release -o $fixtureOutput --nologo
        if ($LASTEXITCODE -ne 0) { throw 'Could not build the sandbox SDK smoke plugin.' }
        $moduleConfigPath = Join-Path $deploy 'config/modules.json'
        $moduleConfig = Get-Content -LiteralPath $moduleConfigPath -Raw | ConvertFrom-Json
        $moduleConfig.enabled = $true
        $moduleConfig | ConvertTo-Json | Set-Content -LiteralPath $moduleConfigPath -Encoding UTF8
    }
    if ($TestServerBots) {
        $sampleProject = Join-Path $PSScriptRoot '../samples/Vega.PluginSamples/Vega.PluginSamples.csproj'
        $sampleOutput = Join-Path $smokeRoot 'bot-sample'
        dotnet build $sampleProject -c Release -o $sampleOutput --nologo
        if ($LASTEXITCODE -ne 0) { throw 'Could not build the bot SDK smoke plugin.' }
        Copy-Item -LiteralPath (Join-Path $sampleOutput 'Vega.PluginSamples.dll') -Destination (Join-Path $deploy 'ServerPlugins')
        $moduleConfigPath = Join-Path $deploy 'config/modules.json'
        $moduleConfig = Get-Content -LiteralPath $moduleConfigPath -Raw | ConvertFrom-Json
        $moduleConfig.enabled = $true
        $moduleConfig | ConvertTo-Json | Set-Content -LiteralPath $moduleConfigPath -Encoding UTF8
    }
    $world = Join-Path $deploy 'worlds/smoke.wld'
    New-Item -ItemType Directory -Path (Split-Path -Parent $world) -Force | Out-Null
    if ($WorldFile) { Copy-Item -LiteralPath (Resolve-Path -LiteralPath $WorldFile).Path -Destination $world }

    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = Join-Path $deploy $serverHost
    $start.WorkingDirectory = $deploy
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.CreateNoWindow = $true
    # Smoke assertions below use English console output regardless of the package default.
    $start.EnvironmentVariables["VEGA_DEFAULT_CULTURE"] = "en-US"
    $quotedWorld = '"' + $world.Replace('"', '\"') + '"'
    $primaryPort = Get-LoopbackPort
    do { $restPort = Get-LoopbackPort } while ($restPort -eq $primaryPort)
    $readerToken = [Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N')
    $writerToken = [Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N')
    $start.EnvironmentVariables['VEGA_REST_PORT'] = [string]$restPort
    $start.EnvironmentVariables['VEGA_REST_TOKEN_SHA256'] = Get-TokenFingerprint $readerToken
    $start.EnvironmentVariables['VEGA_REST_MAINTENANCE_TOKEN_SHA256'] = Get-TokenFingerprint $writerToken
    $start.Arguments = "--vega-ui=plain -autocreate 1 -world $quotedWorld -ip 127.0.0.1 -port $primaryPort -maxplayers 4 -password deployment-smoke -noupnp"

    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $start
    if (-not $process.Start()) { throw "$serverHost did not start." }
    $standardOutput = $process.StandardOutput.ReadToEndAsync()
    $standardError = $process.StandardError.ReadToEndAsync()
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    $operationsLog = $null
    while (-not $process.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        $operationsLog = Get-VegaSessionLog (Join-Path $deploy 'logs')
        if ($operationsLog -and (Test-Path -LiteralPath $operationsLog) -and
            (Get-Content -LiteralPath $operationsLog -Raw -ErrorAction SilentlyContinue) -match 'NetworkReady') { break }
        Start-Sleep -Milliseconds 200
    }
    if ($process.HasExited) {
        throw "Server exited before NetworkReady with code $($process.ExitCode):`n$($standardOutput.Result)`n$($standardError.Result)"
    }
    if (-not $operationsLog -or -not (Test-Path -LiteralPath $operationsLog) -or
        (Get-Content -LiteralPath $operationsLog -Raw) -notmatch 'NetworkReady') {
        throw "Server did not reach NetworkReady within $TimeoutSeconds seconds."
    }

    if (-not (Test-Path -LiteralPath $world -PathType Leaf)) { throw 'Generated world was not saved.' }
    if (-not (Test-Path -LiteralPath (Join-Path $deploy 'data/vega.db') -PathType Leaf)) {
        throw 'The baseline SQLite database was not created.'
    }

    $rest = "http://127.0.0.1:$restPort/v1/world"
    $readHeaders = @{ Authorization = 'Bearer ' + $readerToken }
    $writeHeaders = @{ Authorization = 'Bearer ' + $writerToken }
    $worldDeadline = [DateTime]::UtcNow.AddSeconds(15)
    while ($true) {
        try { $initialWorld = Invoke-RestMethod -Uri $rest -Headers $readHeaders -TimeoutSec 5; break }
        catch {
            if ([DateTime]::UtcNow -ge $worldDeadline) { throw }
            Start-Sleep -Milliseconds 200
        }
    }
    if ($initialWorld.widthTiles -le 0 -or $initialWorld.heightTiles -le 0) { throw 'REST world snapshot was unavailable.' }
    $timeResponse = Invoke-WebRequest -UseBasicParsing -Uri ($rest + '/time') -Method Post -Headers $writeHeaders `
        -ContentType 'application/json' -Body '{"isDaytime":true,"timeTicks":12000}' -TimeoutSec 10
    $weatherResponse = Invoke-WebRequest -UseBasicParsing -Uri ($rest + '/weather') -Method Post -Headers $writeHeaders `
        -ContentType 'application/json' -Body '{"raining":true,"rainIntensity":0.5,"windSpeed":-0.4}' -TimeoutSec 10
    $updatedWorld = Invoke-RestMethod -Uri $rest -Headers $readHeaders -TimeoutSec 10
    if ($timeResponse.StatusCode -ne 204 -or $weatherResponse.StatusCode -ne 204 -or
        -not $updatedWorld.isDaytime -or $updatedWorld.timeTicks -lt 12000 -or $updatedWorld.timeTicks -gt 13200 -or
        -not $updatedWorld.raining -or [Math]::Abs($updatedWorld.windSpeed + 0.4) -gt 0.1) {
        throw 'REST world mutations were not reflected by the native world snapshot.'
    }
    Wait-SmokeText $operationsLog 'action=time status=204'
    Wait-SmokeText $operationsLog 'action=weather status=204'
    Write-Output 'Native loopback REST world read, time/weather mutation and operation audit passed.'

    if ($TestServerBots) {
        $track = $BotTrackTileX -gt 0
        $botX = if ($track) { $BotTrackTileX * 16 + 8 } else { 1000 }
        $botY = if ($track) { $BotTrackFloorY * 16 - 21 } else { 600 }
        Send-SmokeCommand "samplebot create $botX $botY"
        Wait-SmokeText $operationsLog 'Bot created\.'
        Send-SmokeCommand 'samplebot god on'
        Wait-SmokeText $operationsLog 'Bot god mode changed\.'
        Send-SmokeCommand 'samplebot info'
        Wait-SmokeText $operationsLog 'god=True'
        Send-SmokeCommand 'samplebot god off'
        Send-SmokeCommand 'samplebot info'
        Wait-SmokeText $operationsLog 'god=False'
        Send-SmokeCommand 'samplebot equip 0 3509 1'
        Wait-SmokeText $operationsLog 'Equipped\.'
        Send-SmokeCommand 'samplebot inventory'
        Wait-SmokeText $operationsLog 'Bot inventory: 0:3509x1'
        if ($track) {
            $mineX = $BotTrackTileX - 2
            $mineY = $BotTrackFloorY - 1
            Send-SmokeCommand 'antibuild on'
            Wait-SmokeText $operationsLog 'Global build protection: True\.'
            Send-SmokeCommand "samplebot mine $mineX $mineY 1 1"
            Wait-SmokeText $operationsLog 'Mining\.'
            Start-Sleep -Milliseconds 1600
            Send-SmokeCommand 'samplebot inventory'
            Start-Sleep -Milliseconds 350
            if ((Get-Content -LiteralPath $operationsLog -Raw -Encoding UTF8) -match 'Bot inventory: [^"\r\n]*:\s*12x[1-9]') {
                throw 'Native bot mined despite global building protection.'
            }
            Send-SmokeCommand 'antibuild off'
            Wait-SmokeText $operationsLog 'Global build protection: False\.'
            Send-SmokeCommand "samplebot mine $mineX $mineY 1 1"
            Wait-SmokeText $operationsLog 'Mining\.'
            $mined = $false
            $deadline = [DateTime]::UtcNow.AddSeconds(12)
            while ([DateTime]::UtcNow -lt $deadline -and !$process.HasExited) {
                Send-SmokeCommand 'samplebot inventory'
                Start-Sleep -Milliseconds 350
                if ((Get-Content -LiteralPath $operationsLog -Raw -Encoding UTF8) -match 'Bot inventory: [^"\r\n]*:\s*12x[1-9]') { $mined = $true; break }
            }
            if (!$mined) { throw 'Native bot did not mine and collect copper ore.' }
            Send-SmokeCommand 'samplebot stop'
            Wait-SmokeText $operationsLog 'Bot stopped\.'
            Write-Output 'Native bot mining and pickup into authoritative inventory passed.'
        }
        Send-SmokeCommand 'samplebot info'
        Wait-SmokeText $operationsLog 'SampleBot: slot='
        Send-SmokeCommand 'playing'
        Wait-SmokeText $operationsLog 'There are currently no players online\.'
        $goalX = $botX + $(if ($track) { 256 } else { 128 })
        Send-SmokeCommand "samplebot move $goalX $botY"
        Wait-SmokeText $operationsLog 'Movement set\.'
        if ($track) {
            $reached = $false
            $deadline = [DateTime]::UtcNow.AddSeconds(15)
            while ([DateTime]::UtcNow -lt $deadline -and !$process.HasExited) {
                Send-SmokeCommand 'samplebot info'
                Start-Sleep -Milliseconds 350
                $positions = [regex]::Matches((Get-Content -LiteralPath $operationsLog -Raw -Encoding UTF8),
                    'SampleBot: slot=\d+, position=\(([-\d.]+), ([-\d.]+)\), state=([^,]+)')
                if ($positions.Count -gt 0) {
                    $last = $positions[$positions.Count - 1]
                    $x = [double]::Parse($last.Groups[1].Value, [Globalization.CultureInfo]::InvariantCulture)
                    if ([Math]::Abs($x - $goalX) -le 16 -and $last.Groups[3].Value -eq 'Idle') { $reached = $true; break }
                }
            }
            if (!$reached) { throw 'Native bot did not traverse the obstacle track and reach its destination.' }
            Write-Output 'Native bot obstacle and short-gap traversal and destination arrival passed.'
            $blockedGoal = $botX + 480
            Send-SmokeCommand "samplebot move $blockedGoal $botY"
            $blocked = $false
            $deadline = [DateTime]::UtcNow.AddSeconds(12)
            while ([DateTime]::UtcNow -lt $deadline -and !$process.HasExited) {
                Send-SmokeCommand 'samplebot info'
                Start-Sleep -Milliseconds 350
                $positions = [regex]::Matches((Get-Content -LiteralPath $operationsLog -Raw -Encoding UTF8),
                    'SampleBot: slot=\d+, position=\(([-\d.]+), ([-\d.]+)\), state=([^,]+)')
                if ($positions.Count -gt 0) {
                    $last = $positions[$positions.Count - 1]
                    $x = [double]::Parse($last.Groups[1].Value, [Globalization.CultureInfo]::InvariantCulture)
                    $y = [double]::Parse($last.Groups[2].Value, [Globalization.CultureInfo]::InvariantCulture)
                    if ($last.Groups[3].Value -eq 'Blocked' -and $x -lt $botX + 320 -and $y -lt $botY + 32) { $blocked = $true; break }
                }
            }
            if (!$blocked) { throw 'Native bot did not stop before the wide gap.' }
            Write-Output 'Native bot blocked route and ledge safety passed.'
        }
        Send-SmokeCommand 'samplebot stop'
        Wait-SmokeText $operationsLog 'Bot stopped\.'
        Send-SmokeCommand 'samplebot remove'
        Wait-SmokeText $operationsLog 'Bot retired\.'
        Write-Output 'SDK server actor lifecycle and human-player directory passed.'
        if ($track) {
            Start-Sleep -Milliseconds 500
            Send-SmokeCommand "samplebot create $botX $botY"
            Start-Sleep -Milliseconds 400
            Send-SmokeCommand 'samplebot equip 62 761 1'
            Start-Sleep -Milliseconds 400
            Send-SmokeCommand 'samplebot inventory'
            Wait-SmokeText $operationsLog '62:761x1'
            Send-SmokeCommand "samplebot move $botX $($botY - 160)"
            $lifted = $false
            $deadline = [DateTime]::UtcNow.AddSeconds(10)
            while ([DateTime]::UtcNow -lt $deadline -and !$process.HasExited) {
                Send-SmokeCommand 'samplebot info'
                Start-Sleep -Milliseconds 250
                $positions = [regex]::Matches((Get-Content -LiteralPath $operationsLog -Raw -Encoding UTF8),
                    'SampleBot: slot=\d+, position=\(([-\d.]+), ([-\d.]+)\), state=([^,]+)')
                if ($positions.Count -gt 0) {
                    $last = $positions[$positions.Count - 1]
                    $y = [double]::Parse($last.Groups[2].Value, [Globalization.CultureInfo]::InvariantCulture)
                    if ($y -lt $botY - 95) { $lifted = $true; break }
                }
            }
            if (!$lifted) { throw 'Native bot equipped with wings did not climb beyond an ordinary jump.' }
            Send-SmokeCommand 'samplebot remove'
            Write-Output 'Native wing-equipped actor ascent passed.'
            Start-Sleep -Milliseconds 500
            Send-SmokeCommand "samplebot create $($botX - 256) $botY"
            Start-Sleep -Milliseconds 400
            Send-SmokeCommand 'samplebot equip 5 50 1'
            Start-Sleep -Milliseconds 400
            Send-SmokeCommand "samplebot move $blockedGoal $botY"
            $recalled = $false
            $deadline = [DateTime]::UtcNow.AddSeconds(20)
            while ([DateTime]::UtcNow -lt $deadline -and !$process.HasExited) {
                Send-SmokeCommand 'samplebot info'
                Start-Sleep -Milliseconds 250
                $positions = [regex]::Matches((Get-Content -LiteralPath $operationsLog -Raw -Encoding UTF8),
                    'SampleBot: slot=\d+, position=\(([-\d.]+), ([-\d.]+)\), state=([^,]+)')
                if ($positions.Count -gt 0) {
                    $last = $positions[$positions.Count - 1]
                    $x = [double]::Parse($last.Groups[1].Value, [Globalization.CultureInfo]::InvariantCulture)
                    if ([Math]::Abs($x - $blockedGoal) -le 16 -and $last.Groups[3].Value -eq 'Idle') { $recalled = $true; break }
                }
            }
            if (!$recalled) { throw 'Native bot did not recover across the blocked route with an equipped mirror.' }
            Send-SmokeCommand 'samplebot remove'
            Write-Output 'Native mirror recovery to world spawn passed.'
            Start-Sleep -Milliseconds 500
            Send-SmokeCommand "sampleduel start $botX $botY"
            Wait-SmokeText $operationsLog 'Duel started\.'
            $duelHit = $false
            $deadline = [DateTime]::UtcNow.AddSeconds(8)
            while ([DateTime]::UtcNow -lt $deadline -and !$process.HasExited) {
                Send-SmokeCommand 'sampleduel info'
                Start-Sleep -Milliseconds 200
                if ((Get-Content -LiteralPath $operationsLog -Raw -Encoding UTF8) -match 'Duel hits=[1-9][0-9]*') { $duelHit = $true; break }
            }
            if (!$duelHit) { throw 'Native duel damage was not attributed to the exact bot identity through the SDK.' }
            Send-SmokeCommand 'sampleduel stop'
            Wait-SmokeText $operationsLog 'Duel retired\.'
            Write-Output 'Native actor duel and SDK damage attribution passed.'
            Start-Sleep -Milliseconds 500
            Send-SmokeCommand "sampleduel start $botX $botY bow"
            $rangedHit = $false
            $deadline = [DateTime]::UtcNow.AddSeconds(10)
            while ([DateTime]::UtcNow -lt $deadline -and !$process.HasExited) {
                Send-SmokeCommand 'sampleduel info'
                Start-Sleep -Milliseconds 200
                if ((Get-Content -LiteralPath $operationsLog -Raw -Encoding UTF8) -match 'Duel hits=\d+, projectile=[1-9][0-9]*') { $rangedHit = $true; break }
            }
            if (!$rangedHit) { throw 'Native ranged duel damage was not attributed through the SDK.' }
            Send-SmokeCommand 'sampleduel stop'
            Write-Output 'Native ranged duel and exact projectile damage attribution passed.'
            Start-Sleep -Milliseconds 500
            Send-SmokeCommand 'projban add 2'
            Wait-SmokeText $operationsLog 'Projectile restriction 2 updated=True\.'
            Send-SmokeCommand "sampleduel start $botX $botY fire"
            Start-Sleep -Milliseconds 1800
            Send-SmokeCommand 'sampleduel info'
            Start-Sleep -Milliseconds 300
            $duelResults = [regex]::Matches((Get-Content -LiteralPath $operationsLog -Raw -Encoding UTF8), 'Duel hits=(\d+), projectile=(\d+)')
            if ($duelResults.Count -eq 0 -or $duelResults[$duelResults.Count - 1].Groups[1].Value -ne '0') {
                throw 'A restricted selected projectile caused native duel damage.'
            }
            Send-SmokeCommand 'projban del 2'
            Start-Sleep -Milliseconds 400
            $unbanned = $false
            $deadline = [DateTime]::UtcNow.AddSeconds(10)
            while ([DateTime]::UtcNow -lt $deadline -and !$process.HasExited) {
                Send-SmokeCommand 'sampleduel info'
                Start-Sleep -Milliseconds 200
                $duelResults = [regex]::Matches((Get-Content -LiteralPath $operationsLog -Raw -Encoding UTF8), 'Duel hits=(\d+), projectile=(\d+)')
                if ($duelResults.Count -gt 0 -and [int]$duelResults[$duelResults.Count - 1].Groups[2].Value -gt 0) { $unbanned = $true; break }
            }
            if (!$unbanned) { throw 'Allowed native ammunition did not resume after the projectile restriction was removed.' }
            Send-SmokeCommand 'sampleduel stop'
            Write-Output 'Native selected ammunition restriction and live revocation passed.'
            Start-Sleep -Milliseconds 500
            Send-SmokeCommand "sampleduel start $botX $botY magic"
            Start-Sleep -Milliseconds 500
            $magicHit = $false
            $deadline = [DateTime]::UtcNow.AddSeconds(12)
            while ([DateTime]::UtcNow -lt $deadline -and !$process.HasExited) {
                Send-SmokeCommand 'sampleduel info'
                Start-Sleep -Milliseconds 200
                $duelResults = [regex]::Matches((Get-Content -LiteralPath $operationsLog -Raw -Encoding UTF8), 'Duel hits=(\d+), projectile=(\d+)')
                if ($duelResults.Count -gt 0 -and [int]$duelResults[$duelResults.Count - 1].Groups[2].Value -gt 0) { $magicHit = $true; break }
            }
            if (!$magicHit) { throw 'Native magic duel did not report attributed damage.' }
            Send-SmokeCommand 'sampleduel stop'
            Write-Output 'Native magic duel and SDK damage attribution passed.'

        }
    }

    Send-SmokeCommand 'schematic export smoke-region 10 10 3 2'
    $schematicPath = Join-Path $deploy 'schematics/smoke-region.trschem'
    $schematicDeadline = [DateTime]::UtcNow.AddSeconds(20)
    while (-not $process.HasExited -and -not (Test-Path -LiteralPath $schematicPath) -and [DateTime]::UtcNow -lt $schematicDeadline) {
        Start-Sleep -Milliseconds 200
    }
    if (-not (Test-Path -LiteralPath $schematicPath) -or [BitConverter]::ToUInt32([IO.File]::ReadAllBytes($schematicPath), 0) -ne 0x43535254) {
        throw 'Native schematic export did not create a TRSC document.'
    }
    Start-Sleep -Milliseconds 500
    Send-SmokeCommand 'fake schematic smoke-preview smoke-region 20 20'
    Write-Output 'Native schematic document exported.'

    if ($TestOrderedTransport) {
        $tcpProbe = [Net.Sockets.TcpClient]::new()
        try { $tcpProbe.Connect([Net.IPAddress]::Loopback, $primaryPort) }
        finally { $tcpProbe.Dispose() }
        Wait-SmokeText $operationsLog '"source"\s*:\s*"ordered-tcp".*oldest_send_ms='
        if ($TestProducerBatching) {
            Wait-SmokeText $operationsLog 'Ordered producer-owned packet batching enabled with deferred wake'
        }
        Write-Output 'Native Ordered TCP listener, local connection lifecycle and queue diagnostics passed.'
    }

    if ($TestSandboxIsolation) {
        Send-SmokeCommand 'antibuild on'
        $buildPolicy = Join-Path $deploy 'config/world-rules.json'
        Wait-SmokeText $buildPolicy '"globalDisabled": true'
        # File publication precedes release of the asynchronous mutation gate.
        Start-Sleep -Milliseconds 500
        Send-SmokeCommand 'protectspawn radius 30'
        Wait-SmokeText $buildPolicy '"spawnRadius": 30'
        Start-Sleep -Milliseconds 500
        Send-SmokeCommand 'protectspawn on'
        Wait-SmokeText $buildPolicy '"spawnProtected": true'
        Start-Sleep -Milliseconds 500
        $backendPort = Get-LoopbackPort
        Send-SmokeCommand "sandbox create arena Arena $quotedWorld persistent 4 disabled $backendPort"
        Wait-SmokeText $operationsLog 'action=create arena.*outcome=Success'
        foreach ($verb in @('start', 'restart', 'rolling-update')) {
            Send-SmokeCommand "sandbox $verb arena"
            Wait-SmokeText $operationsLog "action=$verb arena.*outcome=InvalidUsage"
        }
        $probeData = Join-Path $deploy 'data/plugins/Vega.Test.HealthyPlugin'
        New-Item -ItemType Directory -Path $probeData -Force | Out-Null
        New-Item -ItemType File -Path (Join-Path $probeData 'start-smoke-arena') | Out-Null
        Copy-Item -LiteralPath (Join-Path $fixtureOutput 'Vega.HotReload.HealthyTestPlugin.dll') -Destination (Join-Path $deploy 'ServerPlugins')
        $backendDirectory = Join-Path $deploy 'logs/sandboxes/arena'
        Wait-SmokeText $backendDirectory 'NetworkReady' $TimeoutSeconds
        $backendLog = Get-VegaSessionLog $backendDirectory
        Wait-SmokeText $operationsLog 'Smoke arena SDK start: Applied'
        Send-SmokeCommand 'ipcfixture arena'
        Wait-SmokeText $operationsLog 'IPC fixture delivered\.'
        Wait-SmokeText $backendLog 'IPC fixture received from primary: ready'
        $instanceRuntime = Join-Path $deploy 'data/sandboxes/instances/arena/runtime'
        if (-not (Test-Path -LiteralPath (Join-Path $instanceRuntime 'saves')) -or
            (Test-Path -LiteralPath (Join-Path $instanceRuntime 'data/build-protection.json')) -or
            (Test-Path -LiteralPath (Join-Path $instanceRuntime 'schematics/smoke-region.trschem'))) {
            throw 'Sandbox save directory or mutable policy was not isolated from the primary world.'
        }
        # These are deployment-wide admission policies, not files scoped to a world worker.
        $sharedWhitelist = Join-Path $deploy 'data/whitelist.json'
        if (-not (Test-Path -LiteralPath $sharedWhitelist) -or
            -not (Test-Path -LiteralPath ($sharedWhitelist + '.lock')) -or
            (Test-Path -LiteralPath (Join-Path $instanceRuntime 'data/whitelist.json')) -or
            (Test-Path -LiteralPath (Join-Path $instanceRuntime 'data/vega.db'))) {
            throw 'Sandbox did not use the shared deployment admission storage.'
        }
        # Mutate the shared store after the secondary process is already running.
        Send-SmokeCommand 'whitelist add 127.0.0.1'
        Wait-SmokeText $sharedWhitelist '127\.0\.0\.1'
        Send-SmokeCommand 'whitelist on'
        Wait-SmokeText $sharedWhitelist '"enabled": true'
        Send-SmokeCommand 'whitelist off'
        Wait-SmokeText $sharedWhitelist '"enabled": false'
        Send-SmokeCommand 'sandbox stop arena'
        Wait-SmokeText $operationsLog 'action=stop arena.*outcome=Success'
        if ((Get-Content -LiteralPath $operationsLog -Raw) -match "Forcing sandbox 'arena' to stop" -or
            (Get-Content -LiteralPath $backendLog -Raw) -notmatch 'Stopping') {
            throw 'Sandbox did not reach a native graceful stopping stage.'
        }
        Write-Output 'Native sandbox readiness, local policy isolation, shared admission storage and graceful shutdown passed.'
    }

    # Vanilla uses UTF-16LE for console input on Windows and UTF-8 elsewhere.
    if ($TestParityCommands) {
        $reference = Join-Path $PSScriptRoot '../docs/server-command-audit.md'
        $aliasReplies = foreach ($row in (Get-Content -LiteralPath $reference -Encoding UTF8 | Where-Object { $_ -like '| command-*' })) {
            $columns = $row.Split('|')
            $name = $columns[2].Trim().Trim([char]96)
            $aliases = @([regex]::Matches($columns[3], '[a-z0-9][a-z0-9-]*') | ForEach-Object { $_.Value })
            Send-SmokeCommand "aliases $name"
            if ($aliases.Count) { "Aliases of /$name" + ': /' + ($aliases -join ', /') }
            else { "/$name defines no aliases." }
        }
        if ($aliasReplies.Count -ne 95) { throw 'Unexpected TShock command registry size.' }
        # All changes target this disposable copied world and its local database.
        foreach ($command in @('group add paritygroup', 'group prefix paritygroup "[P]"',
            'region help', 'region help 2', 'user help', 'grow unknown-species', 'group suffix paritygroup "!"', 'group color paritygroup 00ff00', 'group show paritygroup',
            'region create parityzone 100 100 10 10', 'region expand parityzone r 5',
            'region rename parityzone parityrenamed', 'region info parityrenamed',
            'itemban add Copper Shortsword', 'itemban del Copper Shortsword', 'itemban add Torch', 'itemban allow Torch paritygroup', 'itemban disallow Torch paritygroup',
            'worldevent', 'help worldevent', 'worldevent bloodmoon', 'worldevent bloodmoon', 'worldevent lanterns', 'worldevent lanterns', 'worldevent meteorshower', 'worldevent meteorshower',
            'worldevent rain coin', 'worldevent rain coin', 'ban add name:ParityBan probe 1h -e', 'ban details 1', 'ban del 1', 'hardmode', 'hardmode')) {
            Send-SmokeCommand $command
            Start-Sleep -Milliseconds 500
        }
    }
    foreach ($command in @('spawnrate 300', 'maxspawns 20', 'forcehalloween on', 'forcehalloween off', 'clearangler',
        'worldmode expert', 'time noon', 'wind -20', 'off deployment smoke')) {
        Send-SmokeCommand $command
        Start-Sleep -Milliseconds 500
    }
    if (-not $process.WaitForExit(30000) -or $process.ExitCode -ne 0) {
        throw 'Server did not shut down cleanly after the command smoke test.'
    }
    if ($TestOrderedTransport -and (Get-Content -LiteralPath $operationsLog -Raw) -match 'Ordered TCP transport shutdown (exceeded|reported)') {
        throw 'Ordered TCP did not shut down cleanly.'
    }
    if ($standardOutput.Result -notmatch 'World time set to 12:00' -or
        $standardOutput.Result -notmatch 'Wind speed set to -20 mph' -or
        $standardOutput.Result -notmatch 'spawnrate: 300' -or $standardOutput.Result -notmatch 'maxspawns: 20' -or
        $standardOutput.Result -notmatch 'Halloween forced override: True' -or
        $standardOutput.Result -notmatch 'World mode: expert' -or $standardOutput.Result -notmatch 'angler completion list has been cleared' -or
        $standardOutput.Result -notmatch "Schematic 'smoke-region' loaded as provider 'smoke-preview'") {
        throw "Native console hook did not execute Vega world commands:`n$($standardOutput.Result)`n$($standardError.Result)"
    }
    if ($TestParityCommands) {
        foreach ($reply in $aliasReplies) {
            if (!$standardOutput.Result.Contains($reply)) { throw "Missing TShock alias response: $reply" }
        }
        if ($standardError.Result -notmatch 'Usage: /grow <tree-type>') {
            throw 'Invalid /grow arguments did not produce the command syntax on the console error stream.'
        }
        if ($standardError.Result -notmatch 'Valid event types: meteor, fullmoon, bloodmoon, eclipse, invasion, sandstorm, rain, lanternsnight, meteorshower' -or
            $standardError.Result -notmatch 'Valid invasion types if spawning an invasion: goblins, snowmen, pirates, pumpkinmoon, frostmoon, martians' -or
            $standardOutput.Result -notmatch 'Enables starting and stopping various world events' -or
            $standardOutput.Result -notmatch '/worldevent <event type>') {
            throw 'World-event usage or command help was missing from the live console.'
        }
        foreach ($expected in @('Prefix: \[P\] \| suffix: ! \| color: 00FF00', 'Information about region parityrenamed \(1/1\)', '/region help 2', '/user add <name> <password> <group>',
            'X: 100, Y: 100, W: 15, H: 10', 'Item restriction 8 updated=True',
            'vega\.restrictions\.allow\.item\.8 enabled=True', 'vega\.restrictions\.allow\.item\.8 enabled=False',
            'Ban 1 created for PlayerName:ParityBan', 'Ban 1 was revoked', 'Hardmode is now on', 'Hardmode is now off', 'started a blood moon event\.', 'stopped the current blood moon\.', 'started a lantern night\.', 'stopped the lantern night\.',
            'started a meteor shower\.', 'stopped the meteor shower\.',
            'caused it to coin rain\.', 'ended the coin rain\.')) {
            if ($standardOutput.Result -notmatch $expected) {
                throw "Native parity command result missing ($expected):`n$($standardOutput.Result)`n$($standardError.Result)"
            }
        }
        Write-Output 'Native TShock-compatible group, region, content restriction and world-event command smoke passed.'
    }
    $smokePassed = $true
}
finally {
    if ($null -ne $process) {
        if (-not $process.HasExited) {
            try { $process.Kill($true) } catch { $process.Kill() }
            $process.WaitForExit()
        }
        if ($KeepFixtureOnFailure -and -not $smokePassed) {
            if ($standardOutput) { $standardOutput.Result | Set-Content -LiteralPath (Join-Path $smokeRoot 'stdout.log') }
            if ($standardError) { $standardError.Result | Set-Content -LiteralPath (Join-Path $smokeRoot 'stderr.log') }
        }
        $process.Dispose()
    }
    $resolvedSmokeRoot = [IO.Path]::GetFullPath($smokeRoot)
    $expectedTempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    if ($KeepFixtureOnFailure -and -not $smokePassed) {
        Write-Output "Preserved failed disposable fixture: $resolvedSmokeRoot"
    }
    elseif ($resolvedSmokeRoot.StartsWith($expectedTempRoot, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $resolvedSmokeRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
