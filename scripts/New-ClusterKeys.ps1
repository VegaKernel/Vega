# Run once on the Windows host as the OS user that runs all participating watchdogs.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateCount(2, 32)][string[]]$ServerId,
    [Parameter(Mandatory)][string]$Destination
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security
if (Test-Path -LiteralPath $Destination) { throw 'Use a new staging directory.' }
$names = @($ServerId | ForEach-Object {
    if ($_ -notmatch '^[a-zA-Z0-9]{1,48}$') { throw 'Use an alphanumeric server ID.' }
    $_.ToUpperInvariant()
})
if (@($names | Sort-Object -Unique).Count -ne $names.Count) { throw 'Duplicate server ID.' }
$sets = @{}
foreach ($name in $names) { $sets[$name] = @{} }
$rng = [Security.Cryptography.RandomNumberGenerator]::Create()
try {
    foreach ($from in $names) {
        foreach ($to in $names) {
            if ($from -eq $to) { continue }
            $random = [byte[]]::new(32)
            $rng.GetBytes($random)
            $key = 'VEGA_' + $from + '_TO_' + $to
            $value = [BitConverter]::ToString($random).Replace('-', '')
            $sets[$from][$key] = $value
            $sets[$to][$key] = $value
        }
    }

    $root = (New-Item -ItemType Directory -Path $Destination).FullName
    foreach ($name in $names) {
        $folder = Join-Path $root $name.ToLowerInvariant()
        [void][IO.Directory]::CreateDirectory($folder)
        $data = [Text.Encoding]::UTF8.GetBytes(($sets[$name] | ConvertTo-Json -Compress))
        try {
            $cipher = [Security.Cryptography.ProtectedData]::Protect(
                $data, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
            [IO.File]::WriteAllBytes((Join-Path $folder 'cluster.dpapi'), $cipher)
        } finally { [Array]::Clear($data, 0, $data.Length) }
    }
} finally { $rng.Dispose() }
