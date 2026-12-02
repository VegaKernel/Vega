function Get-VegaSessionLog([string] $directory) {
    if (-not (Test-Path -LiteralPath $directory -PathType Container)) { return $null }
    $file = Get-ChildItem -LiteralPath $directory -File -Filter '*.jsonl' |
        Where-Object { $_.Name -notlike '*.critical.jsonl' } | Sort-Object Name -Descending | Select-Object -First 1
    if ($file) { return $file.FullName }
    return $null
}
