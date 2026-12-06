# TwitchAutoTitler — current status (handoff document)

**Date:** 6 December 2026
**Branch:** `main` (`origin`: `https://github.com/DanBennettUK/TwitchAutoTitler.git`)
**Repo:** `O:\Dropbox\Documents\ChatGPT\TwitchAutoTitler`
**Authoritative spec:** `docs/PLAN.md` · **Review logs:** `docs/ACCEPTANCE.md`, `obs-plugin/ACCEPTANCE.md` · **Packaging:** `docs/PACKAGING.md`

---

## 1. What this project is

TwitchAutoTitler automatically keeps a streamer's Twitch game category aligned with the active game or OBS Program scene while streaming, without ever modifying the stream title. The repository provides two Windows delivery surfaces sharing a single core engine and infrastructure layer:

1. **In-process OBS Studio plugin (`obs-plugin/`, pre-release `0.2.0`)** — Native Qt6 dock (`twitchautotitler.dll`) + NativeAOT `.NET 10` engine (`titler-engine.dll`) loaded directly inside OBS Studio 32.2.1 on Windows x64, with no external companion process or system `.NET` install required.
2. **Standalone Windows companion app (`TwitchAutoTitler.sln`, pre-release `0.2.0` / `0.1.0`)** — Hybrid WPF + WinForms tray application (`src/TwitchAutoTitler.App`) communicating with OBS over `obs-websocket` v5.

### Unified repository layout

```
Windows observations + OBS observations (in-process C-ABI or obs-websocket v5) + saved rules
                                         |
                          pure decision engine (src/TwitchAutoTitler.Core)
                                         |
                         update coordinator (src/TwitchAutoTitler.Core)
                                         |
                                    Twitch API
```

- `src/TwitchAutoTitler.Core` — Pure `net10.0` domain & orchestration library (`DecisionEngine`, `CategoryUpdateCoordinator`, `TwitchSession`, `TwitchApiClient`, `TokenValidationScheduler`, `AutomationRuntime`, `AutomationLoop`, `RuleConfigurationStore`, `MappingRulesEditor`, `StatusText`, and NativeAOT `CoreJsonContext`). Shared by both `TwitchAutoTitler.sln` and `obs-plugin/`.
- `src/TwitchAutoTitler.Infrastructure` — Shared `net10.0-windows10.0.26100.0` Windows adapters:
  - `WindowsProcessObservationProvider` (`K32EnumProcesses` + `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `GetProcessTimes` + `QueryFullProcessImageNameW` + swept `(PID, CreationTime)` metadata cache so anti-cheat-protected games retain canonical full `.exe` paths without `PROCESS_VM_READ` or per-tick disk churn).
  - `SteamInstalledGameCatalog` (local Steam `libraryfolders.vdf` + `appmanifest_*.acf` reader with 10 s throttled reload on lookup misses for games installed while OBS is open).
  - `DpapiTokenStore` & `DpapiSecretStore` (CurrentUser DPAPI storage with `.bak` fallback recovery).
  - `ObsWebSocketClient` & `ObsObservationAdapter` (read-only `obs-websocket` v5 client for the companion app, using reflection-free `Utf8JsonWriter` so `Infrastructure` compiles cleanly under NativeAOT).
- `src/TwitchAutoTitler.App` — WPF + WinForms tray companion app (`TwitchAutoTitler.sln`).
- `obs-plugin/src/TwitchAutoTitler.Bridge` — NativeAOT C-ABI bridge (`titler-engine.dll`), `PluginHost` worker, and `NativeObsProvider` referencing `src/TwitchAutoTitler.Core` and `src/TwitchAutoTitler.Infrastructure`.
- `obs-plugin/native` — C++20 / Qt6 OBS dock (`TitlerDock`), native engine loader, offline `dock-smoke.exe`, and isolated `obs-smoke-driver.dll` (`/W4 /WX`).
- `tests/TwitchAutoTitler.Tests` — Shared xUnit suite covering `Core` and `Infrastructure` (`186` tests).
- `obs-plugin/tests/TwitchAutoTitler.Tests` — OBS plugin bridge & `PluginHost` xUnit suite (`20` tests).
- `tools/M0Probe` — Read-only probe console app for M0 evidence.

---

## 2. Build / test commands (verified 6 December 2026)

PowerShell from repo root (`O:\Dropbox\Documents\ChatGPT\TwitchAutoTitler`):

```powershell
$env:DOTNET_CLI_HOME = "$PWD/.tools/cli-home"
$env:NUGET_PACKAGES = "$PWD/.tools/nuget"
$dotnet = "$PWD/.tools/dotnet/dotnet.exe"

# 1. Companion solution build & shared Core/Infrastructure tests (186 tests)
& $dotnet build TwitchAutoTitler.sln -c Release --configfile NuGet.Config --nologo
& $dotnet test tests/TwitchAutoTitler.Tests/TwitchAutoTitler.Tests.csproj -c Release --no-build --no-restore --nologo

# 2. OBS plugin bridge tests (20 tests)
& $dotnet test obs-plugin/tests/TwitchAutoTitler.Tests/TwitchAutoTitler.Tests.csproj -c Release -p:PublishAot=false --nologo

# 3. OBS plugin NativeAOT engine + C++20/Qt6 dock + offline smoke check
. "$PWD/obs-plugin/scripts/environment.ps1"
& $dotnet publish "$projectRoot/src/TwitchAutoTitler.Bridge/TwitchAutoTitler.Bridge.csproj" -c Release -r win-x64 -o "$projectRoot/build/engine" -p:IlcUseEnvironmentalTools=true --nologo
& "$projectRoot/scripts/build-native.ps1" -ObsDirectory 'C:/Program Files/obs-studio'
```

- Vendored SDK: `.NET 10.0.401` under `.tools/dotnet/`, with `Microsoft.DotNet.ILCompiler` upgraded to `10.0.15` in `TwitchAutoTitler.Bridge.csproj` (`GHSA-p3jp-9v83-76w9` resolved cleanly under `TreatWarningsAsErrors=true`).
- **6 December 2026 offline verification:**
  - `TwitchAutoTitler.sln`: `0` warnings, `0` errors; `186/186` tests passed.
  - `obs-plugin` bridge tests: `0` warnings, `0` errors; `20/20` tests passed.
  - `titler-engine.dll` (NativeAOT), `twitchautotitler.dll` (`/W4 /WX`), and `dock-smoke.exe` built cleanly and passed end-to-end offline smoke verification.
  - Pre-release versioning across `obs-plugin/` is set to `0.2.0` (no `1.0.0` tag/version until feature-complete and live-accepted).

---

## 3. Recent engineering changes — 6 December 2026

- **Anti-cheat-safe process observation & caching (`WindowsProcessObservationProvider`):** Switched from `Process.GetProcesses()` + `Process.MainModule` (`PROCESS_VM_READ`) to `K32EnumProcesses` + `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `GetProcessTimes` + `QueryFullProcessImageNameW` with a swept `(PID, CreationTime)` cache, skipping `FileVersionInfo` disk reads for `%SystemRoot%` processes.
- **OBS Dock manual game & category management (`obs-plugin/native/dock.cpp`, `PluginHost.cs`):**
  - Added **Add…**, **Edit…**, and **Remove** buttons (plus double-click editing, running user-app selector, `.exe` file browser, priority spinbox, and Twitch category picker) to the **Games** tab so non-Steam launchers (Rockstar, Xbox, Battle.net, Epic, standalone `.exe`) and custom category overrides can be configured directly in OBS.
  - Preserved enabled non-Steam manual mappings across OBS restarts in `NormalizeSteamMappings`.
  - Added exact base-title fallback stripping common edition/trademark suffixes (*Enhanced*, *Ultimate Edition*, *Definitive Edition*, *GOTY Edition*, *Remastered*, *Director's Cut*, *™*, *®*) during automatic Steam category matching.
  - Added context-aware enable/disable gating across Dock buttons (`Resume`, `Clear pin`, `Sign in`, `Cancel sign-in`, `Sign out`, `Edit…`, `Remove`).
- **Resilience & deduplication:**
  - Added 10 s throttled live manifest reload on lookup misses in `SteamInstalledGameCatalog`.
  - Added `twitch.tokens.bin.bak` fallback recovery in `DpapiTokenStore.LoadAsync`.
  - Deduplicated `TwitchAutoTitler.Core`, `TwitchAutoTitler.Infrastructure`, and shared unit tests into root `src/` and `tests/`.

---

## 4. Milestone & live acceptance status

| Area | Status |
| --- | --- |
| **M0** — integration assumptions | **Partial.** Offline/local OBS 32.2.1 Steam discovery (`PUBG: BATTLEGROUNDS`) was exercised while offline on 24 September 2026 (`obs-plugin/ACCEPTANCE.md`). Two-game priority/foreground live proof and authorized live Twitch category write/readback remain open. |
| **M1** — deterministic engine + preview | **Accepted synthetically / offline.** Covered by shared `Core` and `PluginHost` regression suites plus `dock-smoke.exe`. |
| **M2** — authenticated updates + recovery | **Implementation and fixture checks complete; live acceptance open.** No live-stream Twitch category mutation has been executed. |
| **M3** — usable Windows pilot (companion + OBS dock) | **Implementation and offline build checks complete; interactive & live-stream acceptance open.** Manual game add/edit/remove UI, multi-game switching, Alt-Tab, stream stop/restart, manual Twitch category edit -> hold -> resume, and 60-minute stability run remain open. |
| **M4** — release readiness (`1.0.0` gate) | **Not accepted (currently `0.2.0`).** Clean-machine install, sleep/resume, high-DPI/accessibility checks, OBS version matrix, and code signing remain open. |

---

## 5. Known gotchas & governance rules

- **No `1.0.0` before feature-complete + live acceptance:** Keep pre-release `0.x` versioning until all M0–M4 live gates are verified.
- **Vendored `.NET 10` SDK:** The host machine does not have a global `.NET 10` runtime; always run `dotnet` via `.tools/dotnet/dotnet.exe` with `DOTNET_CLI_HOME` and `NUGET_PACKAGES` pointed at `.tools/`.
- **Companion vs OBS plugin:** Do not run the standalone companion app and the in-process OBS plugin simultaneously against the same Twitch channel.
- **Evidence discipline:** Never claim live OBS/Twitch milestone gates passed from offline tests or smoke harnesses, and never embed or log a Twitch Client Secret.
