# TwitchAutoTitler

A Windows companion for OBS that will keep Twitch's game category aligned with the selected game, with exclusions, priorities and manual controls.

**Status:** M1 deterministic engine and the Windows companion foundation are implemented and fixture-tested. Automation writes are disabled by default; live OBS/Twitch acceptance remains pending.

- [Approved plan](docs/PLAN.md)
- [Acceptance record](docs/ACCEPTANCE.md)
- [Read-only Windows probe](tools/M0Probe/README.md)
- [M0 feasibility record](docs/FEASIBILITY.md)

The app is wired for Twitch OAuth, OBS WebSocket observation, Windows process observation and guarded category updates. It performs no Twitch request until a public Client ID is configured and the user signs in. Category writes also require the explicit automation enable switch plus every OBS, live-channel, freshness, mapping and manual-hold gate.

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

## Build and test

The solution is [TwitchAutoTitler.sln](TwitchAutoTitler.sln). Build the cross-platform core and run its tests with the workspace SDK:

```powershell
& ./.tools/dotnet/dotnet.exe restore TwitchAutoTitler.sln --configfile NuGet.Config
& ./.tools/dotnet/dotnet.exe build TwitchAutoTitler.sln --no-restore
& ./.tools/dotnet/dotnet.exe test tests/TwitchAutoTitler.Tests/TwitchAutoTitler.Tests.csproj --no-restore
```

The WPF companion project targets `net10.0-windows` and may require an unrestricted Windows SDK lookup during build:

```powershell
& ./.tools/dotnet/dotnet.exe build src/TwitchAutoTitler.App/TwitchAutoTitler.App.csproj --no-restore
```

The test project uses synthetic observations and never performs live Twitch mutations. The packaged WPF/tray app is the runtime path; live integration evidence is tracked separately from fixture results.
