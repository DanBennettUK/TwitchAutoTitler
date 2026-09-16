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
& ./.tools/dotnet/dotnet.exe build TwitchAutoTitler.sln --configfile NuGet.Config
& ./.tools/dotnet/dotnet.exe test tests/TwitchAutoTitler.Tests/TwitchAutoTitler.Tests.csproj --no-build --no-restore
```

- SDK: 10.0.401, vendored under `.tools/dotnet/`.
- **Current state: build succeeds with 0 warnings / 0 errors; 95/95 tests pass.**
- Publish (verified): `dotnet publish src/TwitchAutoTitler.App/TwitchAutoTitler.App.csproj -c Release -r win-x64 --self-contained true -o publish/win-x64` → 271 files, ~197 MB, no runtime needed on target. `publish/` is gitignored.

## 3. Milestone status (per PLAN §8)

| Milestone | Status |
| --- | --- |
| **M0** — prove integration assumptions | **Partial.** Process probe done (166 processes, 1 foreground, 105 access-denied reads skipped, read-only). OBS 32.2.1 installed but never running during development. Two-game proof, live OBS session, Twitch sign-in, and authorized category write/readback all **pending user-side**. |
| **M1** — deterministic engine + preview | **Accepted** (synthetic/core checkpoint). All PLAN §8 gate scenarios covered by fixture tests with fake time. |
| **M2** — authenticated updates + recovery | **Code-complete, not accepted.** Coordinator, DPAPI store, session, single-writer, readback, manual hold, reconnect, bounded retries, hourly token validation — all fixture-tested. No live Twitch auth/read/write ever performed. |
| **M3** — usable Windows pilot | **Code-complete, manual gate pending.** 3 screens (Connections/Rules/About), tray host, setup guidance, config backup/recovery, self-contained packaging. Manual exercise (game A→B, alt-tab, OBS stop/start, disconnect/reconnect, manual Twitch edit, 60-min resource run) not yet done. UI never interactively exercised. |
| **M4** — release readiness | **Not accepted.** Packaging exists; fresh-machine launch, sleep/resume, expired auth, migration, keyboard nav, scaling, license checks, support matrix pending. Signing/distribution is a distinct gate. |

## 4. Recent commits (this session, newest last)

| Hash | Subject |
| --- | --- |
| `2496b54` | Add OBS WebSocket v5 adapter with fixture tests and wire into composition |
| `48d0405` | Remove replaced stub providers |
| `d904ff8` | Add configuration backup recovery to automation loop |
| `d5005ea` | Add self-contained packaging docs and assembly metadata |
| `1825be2` | Update acceptance status for M3 code-complete |

Earlier session commits: `f1a2cf5` (settings text), `0ebb11d` (process provider),
`86af337` (token validation scheduler), `fdcc9a8` (M3 UI), `7253cfc` (docs).

## 5. Key implementation facts

### Providers (all wired in `CompositionRoot.GetOrCreateLoop()`)
- **Process:** `WindowsProcessObservationProvider` (Infrastructure) — PID+start-time
  instances, canonical path identity with `.exe`-name fallback, access-denied
  skipped, injected foreground delegate (P/Invoke `GetForegroundWindow`).
- **OBS:** `ObsObservationAdapter` → `ObsWebSocketClient` (Infrastructure) —
  obs-websocket v5 (`ws://127.0.0.1:4455` default), Hello/Identify with SHA-256
  challenge-response, RPC version must be 5, request/response correlation by ID,
  op-5 events skipped. Snapshot: `GetStreamStatus`, `GetSceneList`,
  `GetCurrentProgramScene`, `GetCurrentPreviewScene`. Connect-snapshot-disconnect
  per tick (2 s loop interval); persistent socket is deferred. **Read-only —
  never mutates OBS.** Any poll failure → disconnected observation → engine's
  availability gate blocks writes.
- **Capture hints (PLAN §4):** `game_capture`/`window_capture` = explicit but
  ambiguous (v5 doesn't expose hooked process); source named `*.exe` = the one
  identity hint (clears ambiguity); nested scenes/camera/display never identify.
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
- Tokens: DPAPI-protected (`DpapiTokenStore`), current user, never exported.
- App builds return null runtime when client ID unset → UI shows setup guidance.

### UI
- `TrayHost` (tray menu, status text truncated at 63 chars, quit cancels
  validation task then disposes loop), `SettingsWindow` (3 tabs, includes
  `ObsConnectionText`), `SignInDialog` (device-code flow via
  `SignInDialog.ShowUserCodeAsync`). `ShutdownMode="OnExplicitShutdown"` —
  closing the window keeps the tray running. No `MainWindow` anymore.

## 6. Test inventory (95 total)

- Engine/decision scenarios (M1 gate): two games, background utility, alt-tab,
  equal/higher priority, blacklist, ambiguous capture, scene suspension,
  process exit/restart, unknown category, pin/release, stale observations.
- Coordinator/session (M2): 401/403/429/5xx, timeout-after-success, refresh
  rotation, external edits, pause during delay, candidate changes mid-flight.
- Token validation scheduler: startup, interval, 401-refresh-once, revoked,
  transient, forced invalidation.
- OBS WebSocket (9): identify ± auth, missing password, snapshot mapping,
  not-connected/failed-request degradation, event skipping, nested scenes,
  disabled items.
- Automation loop: rules errors, backup recovery (3 tests), unexpected
  tick failure survival.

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
   password set), a Twitch app registration + client ID + device-code sign-in,
   and one explicitly authorized category write/readback.
2. **M3 manual gate:** game A→B, alt-tab, ignored utilities, priority override,
   pin, OBS stop/start, disconnect/reconnect, manual Twitch edit, title intact,
   60-minute resource run (targets: <1% avg CPU, <150 MB working set, no growth).
3. **Interactive UI verification** (never done — app must be launched from the
   published output or SDK DLL).
4. **M4:** fresh-machine launch, sleep/resume, expired auth, migration, keyboard
   navigation, scaling, license checks, support matrix, signing decision.

Evidence rules (ACCEPTANCE.md): no live Twitch requests, credentials, client
secrets, or OBS mutations during development — all evidence must be fixture-based
or read-only local probes. Live gates must never be claimed passed without real
user-side evidence.
