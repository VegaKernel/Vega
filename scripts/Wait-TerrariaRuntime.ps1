$ErrorActionPreference = 'Stop'

[xml] $adapter = Get-Content -LiteralPath "$PSScriptRoot/../src/Vega.Terraria/Vega.Terraria.csproj" -Raw
$runtime = @($adapter.Project.ItemGroup.PackageReference | Where-Object { $_.Include -eq 'TerrariaRuntime' })
if ($runtime.Count -ne 1) { throw 'Expected one pinned TerrariaRuntime package reference.' }
$required = [string] $runtime[0].Version

# Newly published versions can take several minutes to reach the public feed.
for ($attempt = 0; $attempt -lt 30; $attempt++) {
  try {
    $versions = (Invoke-RestMethod 'https://api.nuget.org/v3-flatcontainer/terrariaruntime/index.json' -TimeoutSec 15).versions
    if ($versions -contains $required) { return }
  } catch {
    Write-Warning $_.Exception.Message
  }
  Write-Host "Waiting for TerrariaRuntime $required in the public feed."
  Start-Sleep -Seconds 30
}

throw "TerrariaRuntime $required has not reached NuGet.org yet."
