# Releasing Vega

`src/Directory.Build.props` is the single source of truth for the Vega base version. RC tags use the base version and a numbered prerelease suffix, for example `v1.0.0-rc.1`.

## Automatic tagged release

The `Release Tag` workflow in `.github/workflows/publish.yml` validates the tag, runs the solution tests, builds the SDK package and compiles a plugin using that exact package version. It also checks the server ZIP with an isolated sandbox and publishes the verified files and `SHA256SUMS.txt` to the GitHub prerelease.

Tags with the `-rc.` suffix additionally publish the verified `VegaKernel.Vega` package to nuget.org through GitHub Actions Trusted Publishing. The login uses the NuGet policy creator's username `kidlok` and the package owner is `VegaKernel`. Only the publishing job receives the OIDC permission. Other prerelease tags produce GitHub artifacts only.

Plugin assemblies declare API 1.0. Tagged releases use the tag version for the NuGet package distributed alongside the server ZIP. Local packs use a unique development version by default; CI assigns a version per run and attempt and verifies restoration of an updated consumer project. Pass the version of the package being deployed to `dotnet new vegaplugin --sdkVersion <version>`.

## Manual server publication

`Publish Manual` is started from the Actions page. It selects and checks out the newest stable `vMAJOR.MINOR.PATCH` tag, verifies that the tag matches `VersionPrefix`, selects that tag's pinned SDK (falling back to .NET 10 for pre-`global.json` tags), restores and publishes only `Vega.Runtime`, and creates or refreshes the matching GitHub Release. It deliberately skips tests, package creation and NuGet publication.

Use this workflow when only the server distribution needs to be regenerated. It does not create or publish a NuGet package.

## Server archive layout

Both workflows publish `Vega.Server-VERSION.zip`. The archive is ready to start immediately after extraction: `Vega.Server.exe`, host metadata, the license, both README files and `VERSION` are at its root; runtime libraries are under `libs/`; bundled first-party modules are under `ServerPlugins/`. The legacy `bin/` and `Plugins/` directories are rejected during publication.
