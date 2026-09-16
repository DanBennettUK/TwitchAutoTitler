# TwitchAutoTitler — current status (handoff document)

**Date:** 16 September 2026
**Branch:** `codex/windows-companion` (local only; no remote configured)
**Repo:** `O:\Dropbox\Documents\ChatGPT\TwitchAutoTitler`
**Authoritative spec:** `docs/PLAN.md` · **Review log:** `docs/ACCEPTANCE.md` · **Packaging:** `docs/PACKAGING.md`

---

## 1. What this project is

A Windows companion app for OBS that automatically updates the Twitch game
category while a streamer plays, based on capture/process evidence. It never
touches the stream title. Architecture (PLAN §7):

```
Windows observations + OBS observations + saved rules
                     |
              pure decision engine (Core)
                     |
             update coordinator (Core)
                     |
                  Twitch API
```

- `src/TwitchAutoTitler.Core` — immutable observations, rules, deterministic
  decisions, coordinator contracts, Twitch session/OAuth/API, automation loop.
  Targets `net10.0`. No platform dependencies.
- `src/TwitchAutoTitler.Infrastructure` — Windows process observation, OBS
  WebSocket v5 adapter, DPAPI token store. Targets
  `net10.0-windows10.0.26100.0`, `TreatWarningsAsErrors=true`.
- `src/TwitchAutoTitler.App` — WPF + WinForms tray UI, composition root.
  Same Windows TFM, `UseWPF` + `UseWindowsForms`.
- `tests/TwitchAutoTitler.Tests` — xUnit, fake clock, fake services, scripted
  WebSocket fixtures. Same Windows TFM (aligned so it can reference
  Infrastructure).
- `tools/M0Probe` — read-only probe console app used for M0 evidence.

## 2. Build / test commands (verified working)

PowerShell from repo root:

```powershell
$env:DOTNET_CLI_HOME = "$PWD/.tools/cli-home"; $env:NUGET_PACKAGES = "$PWD/.tools/nuget"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
& ./.tools/dotnet/dotnet.exe build TwitchAutoTitler.sln --configfile NuGet.Config
& ./.tools/dotnet/dotnet.exe test tests/TwitchAutoTitler.Tests/TwitchAutoTitler.Tests.csproj --no-build --no-restore
```

- SDK: 10.0.401, vendored under `.tools/dotnet/`.
- **Current state: build succeeds with 0 warnings / 0 errors; 138/138 tests pass.**
- Self-contained publish verified from a fresh win-x64 output: 479 files,
  206,691,149 bytes, `TwitchAutoTitler.App.exe` file version 0.1.0.0. Live
  Twitch/OBS behavior is not implied by a successful package build.

## 3. Milestone status (per PLAN §8)

| Milestone | Status |
| --- | --- |
| **M0** — prove integration assumptions | **Partial.** Process probe done (296 processes, readable foreground `msedge.exe`, protected-process results `error,access-denied`, read-only). OBS 32.2.1 installed but never running during development. Two-game proof, live OBS session, Twitch sign-in, and authorized category write/readback all **pending user-side**. |
| **M1** — deterministic engine + preview | **Accepted** (synthetic/core checkpoint). All PLAN §8 gate scenarios covered by fixture tests with fake time. |
| **M2** — authenticated updates + recovery | **Code-complete, not accepted.** Coordinator, DPAPI store, session, single-writer, readback, manual hold, reconnect, bounded retries, hourly token validation — all fixture-tested. No live Twitch auth/read/write ever performed. |
| **M3** — usable Windows pilot | **Code-complete, manual gate pending.** 3 screens (Status/Rules/Connections), tray host, first-run Client ID/OBS password setup, explicit automation enable, config backup/recovery, self-contained packaging and single-instance enforcement. Manual exercise (game A→B, alt-tab, OBS stop/start, disconnect/reconnect, manual Twitch edit, 60-min resource run) not yet done. |
| **M4** — release readiness | **Not accepted.** Packaging exists; fresh-machine launch, sleep/resume, expired auth, migration, keyboard nav, scaling, license checks, support matrix pending. Signing/distribution is a distinct gate. |

## 4. Review changes applied on this branch

The Astra medium-reasoning review identified and the current working tree addressed:

- Correct OBS v5 Hello/Identify negotiation to RPC version 1, bounded reads and
  real `GetSceneItemList`/`GetGroupSceneItemList` traversal with visibility and
  cycle protection. Capture source names remain untrusted and do not identify a
  hooked executable.
- Add first-run Client ID and DPAPI-protected OBS password controls, a
  preview-only-by-default `AutomationEnabled` gate, immediate tray pause/resume,
  and a per-user single-instance mutex.
- Make device-code sign-in poll `authorization_pending`/`slow_down` without
  blocking the WPF dialog; serialize refresh/validation/sign-out and disconnect
  on permanent authorization failures.
- Recheck eligibility before each Twitch write, honor retry-after/backoff, bound
  readback, enter manual hold on uncertain/external results, hold rejected
  category IDs, invalidate authorization caches and use current timestamps for
  cooldown/baseline state.
- Serialize Connections-tab sign-out through the automation loop gate so an
  in-flight tick cannot start a write after account disconnect begins.
- Preserve rejected-category holds when only Pause or the global automation
  arm changes; a rules reload/configuration repair is required before retry.
- Marshal tray updates through the captured WPF dispatcher, recover rules with
  automation disabled, and add regression coverage for these paths.
- Add a native Games & rules mapping editor with explicit category search
  selection, mapping save/remove, and JSON fallback for advanced rules.

Earlier session commits remain in the repository history; the review changes
above are committed on `codex/windows-companion`; no remote is configured.

## 5. Key implementation facts

### Providers (all wired in `CompositionRoot.GetOrCreateLoop()`)
- **Process:** `WindowsProcessObservationProvider` (Infrastructure) — PID+start-time
  instances, canonical path identity with `.exe`-name fallback, access-denied
  skipped, injected foreground delegate (P/Invoke `GetForegroundWindow`).
- **OBS:** `ObsObservationAdapter` → `ObsWebSocketClient` (Infrastructure) —
  obs-websocket v5 (`ws://127.0.0.1:4455` default), Hello/Identify with SHA-256
  challenge-response, RPC version 1, request/response correlation by ID, and
  op-5 events skipped. Each snapshot first checks `GetVersion` capabilities, then
  requests `GetStreamStatus`, `GetSceneList`, and nested
  `GetSceneItemList`/`GetGroupSceneItemList` data for the program and preview
  roots. Connect-snapshot-disconnect per tick; persistent socket is deferred.
  **Read-only — never mutates OBS.** Any poll failure → disconnected observation
  → engine's availability gate blocks writes.
- **Capture hints (PLAN §4):** `game_capture`/`window_capture` identify a capture
  input but not the hooked process in this read-only surface. Source names are
  untrusted, so capture hints remain ambiguous unless independently proven.
  Engine `CaptureState` (DecisionEngine.cs ~line 434) requires
  `IsEffectivelyVisible` + explicit capture + unambiguous hint for
  `CaptureEvidence.Unambiguous`.
- **Twitch:** `TwitchObservationAdapter` + `UpdateCoordinator` (Core) — poll
  channel/live every 30 s while armed, single writer, readback before retry,
  manual hold on external edit, bounded retries. `TwitchSession.ValidateNowAsync`
  (401 → refresh once → revalidate; both fail → disconnect + ReconnectRequired).
  `TokenValidationScheduler`: startup + hourly (15-min check cycle in TrayHost).

### Configuration & storage
- Rules: `%LocalAppData%\TwitchAutoTitler\rules.json`, atomic write via temp file,
  `.bak` backup on every save (only when a prior primary exists — first save has
  no backup). `AutomationLoop` auto-recovers from `.bak` on primary load failure
  (`RulesRecovered` event); recovery never overwrites the primary.
- Client ID: `%LocalAppData%\TwitchAutoTitler\client-id.txt` (public ID, not secret).
- OBS password: `%LocalAppData%\TwitchAutoTitler\obs-password.bin`, protected by
  Windows current-user DPAPI; blank removes it.
- Tokens: DPAPI-protected (`DpapiTokenStore`), current user, never logged or exported.
- New and recovered rules default to `AutomationEnabled=false`; writes require an
  explicit tray or Status-tab action after setup.
- App builds return null runtime when client ID unset → UI shows setup guidance.

### UI
- `TrayHost` (tray menu, status text truncated at 63 chars, enable/disable,
  pause/resume, quit), `SettingsWindow` (Status/Rules/Connections tabs with
  Client ID, OBS password and automation controls), `SignInDialog` (non-blocking
  device-code display while the session polls). `ShutdownMode="OnExplicitShutdown"`
  — closing the window keeps the tray running. A per-user mutex prevents competing
  writers. The packaged settings window uses explicit dark-theme control templates
  so headings, selected tabs, disabled actions and form fields remain readable at
  the default size. No `MainWindow` anymore.

## 6. Test inventory (138 total)

- Engine/decision scenarios (M1 gate): two games, background utility, alt-tab,
  equal/higher priority, blacklist, ambiguous capture, scene suspension,
  process exit/restart, unknown category, pin/release, stale observations.
- Coordinator/session (M2): 401/403/429/5xx, timeout-after-success, refresh
  rotation, device-code polling, permanent auth failure, external edits before
  and after writes, pause during delay, candidate changes mid-flight and
  pre-write eligibility cancellation.
- Token validation scheduler: startup, interval, 401-refresh-once, revoked,
  transient, forced invalidation, transient restore startup.
- OBS WebSocket (9): identify ± auth, missing password, snapshot mapping,
  not-connected/failed-request degradation, event skipping, nested scenes,
  disabled items.
- Automation loop and storage: preview-only default, rules errors, backup
  recovery, unexpected tick failure survival, serialized sign-out, DPAPI
  round-trip/corruption, rejected-category persistence and invalid scene
  actions.

## 7. Known gotchas (for whoever continues)

- Transient file locks after `dotnet run` probes (`GenerateDepsFile` MSB4018 on
  `TwitchAutoTitler.Infrastructure.deps.json`): wait a few seconds, retry.
- Git emits LF→CRLF warnings on every commit — harmless.
- `AppRuntime` record lives at the bottom of `src/TwitchAutoTitler.App/CompositionRoot.cs`
  (there is no `AppRuntime.cs`).
- `Win32Exception` needs `using System.ComponentModel;` in Infrastructure;
  nullable warnings are errors there.
- xUnit analyzers are enforced: `Assert.Single` not `Assert.Equal(1, …)`, no
  blocking `.GetAwaiter().GetResult()` in async tests.
- `RuleConfigurationStore.SaveAsync` writes `.bak` only when the primary already
  exists — tests that need a backup pair save twice.
- The host machine has no system .NET 10 runtime; always use the vendored
  `.tools/dotnet/dotnet.exe` with the env vars above.

## 8. What remains (all blocked on user-side prerequisites)

1. **M0 live gates:** two actual games running (process proof), a live OBS
   session with the WebSocket server enabled (Tools → WebSocket Server Settings,
   password configured in the app), a Twitch app registration + client ID +
   device-code sign-in, and one explicitly authorized category write/readback.
2. **M3 manual gate:** game A→B, alt-tab, ignored utilities, priority override,
   pin, OBS stop/start, disconnect/reconnect, manual Twitch edit, title intact,
   60-minute resource run (targets: <1% avg CPU, <150 MB working set, no growth).
3. **Interactive UI verification:** the packaged first-run window was inspected
   on 16 September 2026 (Status, Games & rules, and Connections rendered; no
   credentials entered or settings saved). The remaining M3 manual work is to
   exercise sign-in cancellation, tray controls, rules recovery, and visible
   status updates with live prerequisites.
4. **M4:** fresh-machine launch, sleep/resume, expired auth, migration, keyboard
   navigation, scaling, license checks, support matrix, signing decision.

Evidence rules (ACCEPTANCE.md): no live Twitch requests, credentials, client
secrets, or OBS mutations during development — all evidence must be fixture-based
or read-only local probes. Live gates must never be claimed passed without real
user-side evidence.
