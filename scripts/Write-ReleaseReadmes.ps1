param(
    [Parameter(Mandatory)][string]$Destination,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Za-z.\-]+$')][string]$Version
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$base = "https://github.com/VegaKernel/Vega/blob/v$Version/"
foreach ($entry in @{ 'README.md' = 'README.md'; 'README_EN.md' = 'docs/en/README.md' }.GetEnumerator()) {
    $source = Join-Path $root $entry.Value
    $content = [IO.File]::ReadAllText($source)
    $content = [regex]::Replace($content, '\]\((?![a-z]+:|#)([^)#]+)(#[^)]*)?\)', {
        param($link)
        $path = $link.Groups[1].Value
        $dir = if ($path.StartsWith('../')) { Split-Path $source } else { $root }
        $resolved = (Resolve-Path -LiteralPath (Join-Path $dir $path)).Path
        $relative = $resolved.Substring($root.Length + 1).Replace('\', '/')
        "]($base$relative$($link.Groups[2].Value))"
    })
    [IO.File]::WriteAllText((Join-Path $Destination $entry.Key), $content)
}
