function Get-VegaSessionLog([string] $directory) {
    if (-not (Test-Path -LiteralPath $directory -PathType Container)) { return $null }
    $file = Get-ChildItem -LiteralPath $directory -File |
        Where-Object { $_.Name -match '^(?:[0-9]{4}-[0-9]{2}-[0-9]{2}_[0-9]{2}-[0-9]{2}-[0-9]{2}\.[0-9]{3}(?:-[0-9]+)?|vega-operations)\.(?:log|jsonl)$' } | Sort-Object Name -Descending | Select-Object -First 1
    if ($file) { return $file.FullName }
    return $null
}
