# OBS plugin checks — 24 September 2026

The Windows x64 Steam-detection build is installed and loaded in OBS 32.2.1, profile Dan1. It reads Steam's installed-game manifests locally; it does not connect to Steam or read the Steam account. The Twitch integration uses the registered public Client ID and stores no client secret.

## Verified

- All 154 regression tests pass.
- The native OBS dock and NativeAOT engine build successfully. An isolated OBS 32.2.1 smoke check loaded the dock while offline and shut down cleanly.
- The packaged plugin was installed after OBS was closed. The installed engine and OBS DLL hashes matched the package. OBS then reopened and loaded the updated dock in the user's profile.
- In the user's OBS, the Twitch account was connected, the stream was offline, and automatic category changes were off.
- Notepad was opened and focused during the Steam-only discovery test. It was not added to the Games tab.
- PUBG was launched from Steam. The Steam-only build found `PUBG: BATTLEGROUNDS` and added it to the Games tab. After the update, OBS showed one PUBG row and preview identified it as the current Twitch category.
- On update, Aniimo remained enabled. The old Explorer and Codex rows were kept but disabled because their executables aren't in a Steam game install. This keeps them out of category selection without deleting saved rules.
- Unticking PUBG removed it from the preview candidate; the status returned to “Open a game to check for a Twitch category match.” PUBG was re-enabled afterward.
- Automatic category changes stayed off and the channel stayed offline during all OBS checks.
- The install ZIP contains no user rules or Twitch sign-in details.

## Still to check

1. Test multiple running games, game exits, priorities, exclusions, capture hints, and scene rules.
2. Test category changes during a real stream, including manual category changes. No live-stream write has been tested.
3. Test pause and resume, pins, stream stop and restart, OBS profile changes, sign-out, network interruptions, token renewal, and revoked sign-in.
4. Check long streaming sessions, sleep and resume, high-DPI displays, keyboard and screen-reader use, and installation on a clean machine.
5. Test other OBS versions before claiming support for them.
6. Test games installed through launchers other than Steam. Automatic discovery currently supports Steam installs only.

Testing used OBS offline with automation off. No category change or stream start was made. The package is unsigned and has not been published.

## 6 December 2026 — Offline hardening (`0.2.0`)

Validation type: **offline xUnit regression suite + NativeAOT `dock-smoke.exe` harness** (no live Twitch mutations or live OBS stream).

- Replaced `Process.MainModule` / `FileVersionInfo` polling in `WindowsProcessObservationProvider` with `K32EnumProcesses`, `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)`, `GetProcessTimes`, `QueryFullProcessImageNameW`, and a swept `(PID, CreationTime)` metadata cache so anti-cheat games retain full executable paths without repeated handle/disk churn.
- Added throttled manifest reload on lookup misses in `SteamInstalledGameCatalog` (10 s cooldown) so Steam games installed while OBS is open can be discovered without restarting OBS.
- Tightened `PluginHost` so disconnected/unauthenticated discovery attempts do not permanently mark an executable checked for the session, rule edits/imports reset discovery skip state, common edition/trademark suffixes (*Enhanced*, *Ultimate Edition*, *Remastered*, *Director's Cut*, *™*, *®*) fall back to exact base-title matches, manual non-Steam rules stay enabled across restarts, and non-`%SystemRoot%` user process paths are cached once per 2 s tick rather than sorted on every 500 ms UI snapshot.
- Added **Add…**, **Edit…**, and **Remove** controls (plus double-click editing and running-app / `.exe` file picker) on the OBS Dock **Games** tab along with context-aware state gating on dock action buttons.
- Enabled fallback recovery from `twitch.tokens.bin.bak` in `DpapiTokenStore.LoadAsync` when the primary encrypted token file is missing or corrupted.
- Unified `TwitchAutoTitler.Core`, `TwitchAutoTitler.Infrastructure` (with AOT-clean `Utf8JsonWriter` serialization in `ObsWebSocketClient`), and shared xUnit suites into root `src/` and `tests/`, eliminating duplicate project copies under `obs-plugin/`.
- Upgraded `Microsoft.DotNet.ILCompiler` to `10.0.15` (`GHSA-p3jp-9v83-76w9`) and reset pre-release version metadata from `1.0.0` to `0.2.0` until live acceptance gates are complete.
- Verified: 186/186 shared xUnit tests + 20/20 OBS plugin bridge tests passing (`Release`, `TreatWarningsAsErrors`), `TwitchAutoTitler.sln` building with 0 warnings/errors, NativeAOT `titler-engine.dll` + C++ `/W4 /WX` build clean, and `dock-smoke.exe` passing offline.

