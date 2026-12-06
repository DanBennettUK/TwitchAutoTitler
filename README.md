# TwitchAutoTitler

TwitchAutoTitler updates your Twitch game category automatically while you stream in OBS Studio on Windows. It watches the game you are playing and your live OBS scene, then switches your Twitch category to match. It never changes your stream title.

## What it does

* Detects installed Steam games automatically when you open them and matches their title to a Twitch category, including titles with suffixes like Enhanced, Remastered, or Edition.
* Lets you add games from other launchers such as Rockstar, Xbox, Battle.net, Epic, or standalone executables, and lets you edit any game's Twitch category or priority.
* Changes or pauses category updates based on your live OBS scene, such as switching to Just Chatting on an intermission scene.
* Stops automatic updates if you or a moderator change your Twitch category manually, and waits until you click Resume.
* Starts every session in preview mode so you can see which category it would pick before turning live updates on.

## How it works

1. Every 2 seconds, TwitchAutoTitler checks your running Windows programs, your live OBS Program scene, and your current Twitch channel category.
2. Scene rules run first. An active scene rule can set a category or pause automation while that scene is live. In Studio Mode, only the live Program scene counts, not the preview scene.
3. If no scene rule applies and you pinned a category for the session, the pinned category wins.
4. Otherwise, TwitchAutoTitler checks your enabled games. If more than one mapped game is open at once, it picks a winner using rule priority, explicit OBS window or game capture targets, which game window is in the foreground, and your current category.
5. A new category must stay selected for 15 seconds before an update is sent. After updating Twitch, TwitchAutoTitler waits 60 seconds before making another automatic change. Both timers can be changed in Settings.
6. Live updates only happen when automation is enabled, OBS is streaming, and Twitch shows your channel as live. Closing a game or switching to your desktop leaves your current category alone until another game or scene rule matches.
7. Before and after every change, TwitchAutoTitler checks your Twitch channel category. If the category was changed outside the app, automation holds until you click Resume.

## Two ways to run it

* **OBS Studio plugin.** Runs inside OBS as a dock panel under `Docks > TwitchAutoTitler`. It needs no separate background app and no `.NET` install on your PC. Full plugin notes live in [obs-plugin/README.md](obs-plugin/README.md).
* **Windows tray app.** Runs in the Windows system tray and connects to OBS through `obs-websocket` v5.

Use either the OBS plugin or the tray app, not both at the same time.

## Quick start with the OBS plugin

1. Close OBS Studio.
2. Run `./obs-plugin/install.ps1` in PowerShell if you built locally, or extract `TwitchAutoTitler-OBS-0.2.0-windows-x64.zip` and run `install.ps1` from that folder.
3. Open OBS Studio and select `Docks > TwitchAutoTitler`.
4. Open the `Settings` tab, click `Sign in with Twitch`, and enter the device code shown in OBS on Twitch.
5. Check the `Games` and `Scenes` tabs. Steam games appear automatically when launched, and you can click `Add...` or `Edit...` for any other game or custom category.
6. Check the preview on the `Status` tab, then tick `Enable automatic category changes` when you are ready.

---

## Development

### Prerequisites

* Windows 11 x64.
* `.NET` SDK `10.0.401` or a newer `10.0` patch matching `global.json`.
* OBS Studio `32.2.1` x64 for building or smoke-testing the native OBS plugin, or `obs-websocket` v5 for live checks with the tray app.
* A public Twitch application Client ID using OAuth Device Code sign-in. Never use or embed a client secret.

### Build and test

If you are using the workspace SDK under `.tools/dotnet`, set these environment variables in PowerShell first:

```powershell
$env:DOTNET_CLI_HOME = "$PWD/.tools/cli-home"
$env:NUGET_PACKAGES = "$PWD/.tools/nuget"
$dotnet = "$PWD/.tools/dotnet/dotnet.exe"
```

On another machine with `.NET 10` installed globally, set `$dotnet = "dotnet"` instead.

Build and test the tray app solution and shared libraries:

```powershell
& $dotnet build TwitchAutoTitler.sln -c Release --configfile NuGet.Config
& $dotnet test tests/TwitchAutoTitler.Tests/TwitchAutoTitler.Tests.csproj -c Release --no-build --no-restore
```

Bootstrap toolchains and build the NativeAOT + C++20/Qt6 OBS plugin package:

```powershell
./obs-plugin/scripts/bootstrap.ps1
./obs-plugin/scripts/build.ps1 -DotNet $dotnet -ObsDirectory 'C:/Program Files/obs-studio'
```

### Repository layout

* `src/TwitchAutoTitler.Core`: decision engine, Twitch OAuth and Helix clients, update coordinator, and rule models.
* `src/TwitchAutoTitler.Infrastructure`: Windows process observer, Steam manifest catalog, DPAPI encrypted token storage, and `obs-websocket` v5 client.
* `src/TwitchAutoTitler.App`: standalone WPF and WinForms tray app.
* `obs-plugin/`: C++20/Qt6 OBS dock in `native/`, NativeAOT C-ABI bridge in `src/TwitchAutoTitler.Bridge`, `install.ps1`, and build/packaging scripts in `scripts/`.
* `tests/` and `obs-plugin/tests/`: automated xUnit test suites.
* `tools/M0Probe`: read-only local diagnostic probe for process and OBS observations.

### Project status and docs

Current pre-release version is `0.2.0`. Automated tests use local fixtures and never mutate a live Twitch channel; live-stream acceptance is tracked separately.

* [Current status and handoff](CURRENTSTATUS.md)
* [Architecture and milestone plan](docs/PLAN.md)
* [Companion acceptance log](docs/ACCEPTANCE.md)
* [OBS plugin acceptance log](obs-plugin/ACCEPTANCE.md)
* [Packaging notes](docs/PACKAGING.md)
