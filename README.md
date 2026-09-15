# TwitchAutoTitler

A Windows companion for OBS that will keep Twitch's game category aligned with the selected game, with exclusions, priorities and manual controls.

**Status:** M1 deterministic engine and preview UI checkpoint accepted; an M2-safe Twitch client foundation is reviewed. Live OBS/Twitch integration is not enabled.

- [Approved plan](docs/PLAN.md)
- [Acceptance record](docs/ACCEPTANCE.md)
- [Read-only Windows probe](tools/M0Probe/README.md)
- [M0 feasibility record](docs/FEASIBILITY.md)

The Twitch foundation is intentionally not wired into the preview app. It has no credentials and performs no live requests until the M0 integration gates and the M2 coordinator safety review are complete.

## Development prerequisites

- Windows 11 x64.
- .NET SDK matching `global.json` (10.0.401, or a later patch).
- OBS Studio with obs-websocket 5 enabled for actual OBS checks.
- A registered **public-client** Twitch application and broadcaster sign-in for actual Twitch checks. Never supply or embed a client secret.

This workspace has an ignored SDK in `.tools/dotnet`. To use it from PowerShell:

```powershell
$env:DOTNET_CLI_HOME = "$PWD/.tools/cli-home"
$env:NUGET_PACKAGES = "$PWD/.tools/nuget"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
& ./.tools/dotnet/dotnet.exe --info
```

The SDK and build outputs are not committed. On another machine, install the matching SDK from [Microsoft](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) and use `dotnet` directly.

## Runtime verification

Synthetic tests do not establish that a real game, OBS configuration or Twitch account works. Live integration evidence is tracked separately. No live category mutation has been performed during initial setup.

## M1 build and test

The solution is [TwitchAutoTitler.sln](TwitchAutoTitler.sln). Build the cross-platform core and run its tests with the workspace SDK:

```powershell
& ./.tools/dotnet/dotnet.exe restore TwitchAutoTitler.sln --configfile NuGet.Config
& ./.tools/dotnet/dotnet.exe build src/TwitchAutoTitler.Core/TwitchAutoTitler.Core.csproj --no-restore
& ./.tools/dotnet/dotnet.exe test tests/TwitchAutoTitler.Tests/TwitchAutoTitler.Tests.csproj --no-restore
```

The WPF preview project targets `net10.0-windows` and may require an unrestricted Windows SDK lookup during build:

```powershell
& ./.tools/dotnet/dotnet.exe build src/TwitchAutoTitler.App/TwitchAutoTitler.App.csproj --no-restore
```

The preview window labels all sample input as synthetic and never authenticates, persists fixture mappings, or writes to Twitch.
