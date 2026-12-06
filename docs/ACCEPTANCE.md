# Acceptance record

The approved specification is [PLAN.md](PLAN.md). This file records orchestrator review, not a substitute for the milestone gates.

## Current status

- M0: partial. The prior read-only process probe is retained as local evidence. Two-game proof, real OBS session, Twitch sign-in and category read/write remain open.
- M1: accepted synthetically. Candidate preview works while disarmed or disconnected and remains separate from authorization to write. Stability and resume regressions are covered by fixtures.
- M2: implementation and fixture verification complete; milestone not live-accepted. Fresh eligibility on retry, bounded network work, retry deadlines, token validation and recovery are covered by tests. No live Twitch authentication or mutation was performed in this pass.
- M3: implementation and build checks complete; interactive and live manual acceptance open. Mapping, pin/release, status, tray and activity controls are present. WPF interaction, the game/OBS/Twitch scenario sequence and 60-minute resource run remain unverified.
- M4: not accepted. The fresh self-contained x64 package started in a six-second first-run smoke using an initially empty app-data directory; fresh-machine launch, sleep/resume, authorization expiry, migration, accessibility/scaling, license/support review, signing and distribution remain open.
- Twitch developer application and user sign-in: pending.
- Live Twitch mutation: not performed.
- Remote repository: not configured; commits are local.

## 22 September 2026 review remediation

- Solution build (dotnet build TwitchAutoTitler.sln --no-restore): succeeded with 0 warnings and 0 errors.
- Test run (dotnet test tests/TwitchAutoTitler.Tests/TwitchAutoTitler.Tests.csproj --no-build --no-restore): 174 passed, 0 failed, 0 skipped.
- Added regression coverage for stop-command cancellation, retry eligibility and uncertain-write reconciliation, fresh live/process observations, stable decision identity, resume/manual-edit baselines, full HTTP deadlines and body limits, shared rate-limit windows across observation polling and update requests, refresh validation/cancellation, disarmed preview, and configuration backup recovery.
- Extracted the mapping rules transformation into Core and tested priority/enabled values, preservation of unrelated mappings, and duplicate-identity rejection.
- Fresh win-x64 self-contained publish: 479 files, 206,747,773 bytes; app executable 162,816 bytes, file version 0.1.0.0. It started and stayed running for six seconds without a Client ID, OBS password or OBS process, then produced valid disarmed rules and a backup in an initially empty app-data directory. The two generated files were removed after shutdown.
- No live Twitch request, credential use, category mutation or OBS state change was part of these checks. The packaged WPF screens and cross-surface tray/settings behavior have not been manually exercised in this pass.

## Review scenarios

| Scenario | Required outcome |
| --- | --- |
| Equal-priority Game A and B; B gains focus | B qualifies after 15 seconds, subject to cooldown. |
| A has a higher priority; B gains focus | A remains selected. |
| Highest-priority A is blacklisted | A is excluded before ranking. |
| A running; foreground becomes an unmapped browser | Keep A; do not change to a non-game category. |
| Two equally ranked games, no capture/focus/history | No automatic choice. |
| Two executables map to one category | No false category ambiguity or repeated update. |
| Candidate exits during delay or network preflight | Invalidate it; do not send its stale update. |
| PID reused by a different process | Treat as a new instance; do not reuse old evidence. |
| OBS preview differs from program | Program scene governs. |
| Nested source hidden by parent | Hidden target must not supply capture evidence. |
| Pin active; scene has suspend rule | No write. |
| Scene changes while a timer is pending | Re-evaluate and invalidate stale work. |
| OBS records without streaming | No write. |
| OBS streams elsewhere; linked Twitch channel offline | No write. |
| Live/OBS observation stale or unavailable | No write. |
| Category manually edited outside this app | Enter manual hold; Resume takes a fresh baseline. |
| Twitch timeout after server applied change | Read back before retry; no blind repeat. |
| Authorization expires/revokes | Refresh safely or stop and request reconnection. |
| App restart | Clear pending work and pins, preserve pause, obtain new baseline. |

## Evidence rules

Record commands and results for each accepted code stage. Label fixture-based tests, actual Windows observations, actual OBS connections and real Twitch updates separately. A compiled app is not a verified live integration. Do not count a missing prerequisite as a passed gate.

## M0 process probe review — 15 September 2026

- Independent `dotnet restore tools/M0Probe/M0Probe.csproj --configfile NuGet.Config` and `dotnet build tools/M0Probe/M0Probe.csproj --no-restore`: succeeded, zero warnings/errors.
- SDK smoke test also compiled and ran. Sandbox NuGet configuration access failed; restore/build succeeded through the approved external execution path.
- Probe inside sandbox: process enumeration and Codex executable/start-time access succeeded; foreground unavailable.
- Probe outside sandbox at 13:59:25 UTC: foreground ChatGPT executable/start-time access succeeded; window title omitted. Protected-process access failure was handled. This is an ordinary-app observation, not game evidence.
- Review corrections applied: dispose requested process handles, tolerate foreground process exit, valid exception filters and synchronous entry point.
- OBS was absent from running processes. No stream was started, credentials collected or Twitch mutation made.

M1 can proceed independently with simulated observations. This does not accept the full M0 integration gate.

## M1 deterministic engine and preview review — 15 September 2026

- Full solution build (`TwitchAutoTitler.sln`): succeeded with zero warnings/errors. Projects built: Core, WPF preview, tests and M0Probe.
- `dotnet test tests/TwitchAutoTitler.Tests/TwitchAutoTitler.Tests.csproj --no-build --no-restore`: 22 passed, 0 failed, 0 skipped.
- Tests cover candidate stability across fresh samples, process restart and scene changes, foreground/priority/blacklist selection, category deduplication, unmapped-browser retention, ambiguous capture, preview-versus-program evidence, hidden parent visibility, safety gates, manual hold, pin and scene precedence, stale/future observations, unknown mappings and session-pin persistence.
- Interactive Windows smoke check: the WPF preview displayed explicit disconnected provider states and a `PREVIEW ONLY` warning. Evaluating the labeled synthetic sample displayed `Pending` / `CandidateStability` with the 15-second timer and stated that no provider or Twitch request was made.
- The WPF app could not be launched from its apphost on this host because the system does not have the .NET 10 runtime; launching the same built DLL with the workspace .NET 10 SDK worked. Packaging/runtime installation is a later release concern.

M1 is accepted for the core and synthetic preview scope. It does not satisfy the M0 two-game, OBS or Twitch runtime gates and does not authorize M2 live writes.

## M2-safe Twitch foundation review — 15 September 2026

- Full solution build (`TwitchAutoTitler.sln --no-restore`): succeeded with zero warnings/errors, including WPF, Core, tests and M0Probe.
- Core test run: 40 passed, 0 failed, 0 skipped.
- Added public-client Device Code request/exchange, token validation with client and `channel:manage:broadcast` scope checks, refresh-token rotation preservation and serialized refresh coordination.
- Added read-only category search, channel/live reads, typed HTTP status/rate-limit errors, and an explicit category writer whose request body contains only `game_id`.
- Fake HTTP tests cover missing-client no-network guards, OAuth request shape, refresh rotation, concurrent refresh coalescing, 401/403/429/5xx handling, category search, channel/live reads, OAuth message errors and update request shape.
- `ITwitchTokenStore` is only a contract at this stage. DPAPI-backed atomic storage, application wiring, live gates, readback, bounded retries and real Twitch authorization remain unimplemented or unverified.
- No Twitch credentials were supplied or stored. No live Twitch request or category mutation was made.

This checkpoint is code-level evidence only. M0 remains blocked on a controlled public-client sign-in and OBS/runtime proof; M2 remains unaccepted until its coordinator and live-write gates are exercised safely.

## M2 coordinator and DPAPI store review — 16 September 2026

- Full solution build (`TwitchAutoTitler.sln --configfile NuGet.Config`): succeeded with zero warnings/errors, now including the new `TwitchAutoTitler.Infrastructure` project.
- Core test run: 51 passed, 0 failed, 0 skipped (was 40 at the previous checkpoint).
- Added `CategoryUpdateCoordinator`: single-writer semaphore gate with newer-desired-state coalescing, fresh preflight channel read, skip-if-already-current, external-change manual hold before any write, 401 → refresh exactly once then retry, 403 → stop without refresh, 429/5xx → bounded retry without readback, uncertain write (transport failure) → readback decides (match → confirmed, differ → manual hold), maximum 3 write attempts and 3 readback attempts.
- Added `DpapiTokenStore` in Infrastructure: DPAPI CurrentUser protection with entropy, atomic write with `.bak` backup, corrupt ciphertext returns null. Fixture-tested only; no real credentials were stored.
- New fixture tests cover: skip-when-current, external-change hold, confirmed write via readback, 401 refresh-once, second-401 stop, 403 no-refresh, 429 bounded retry, timeout-with-server-applied-change readback, differing-value-after-uncertain-write hold (no retry loop), concurrent apply coalescing (deterministic via gated fake), and missing-token no-network guard.
- Two test defects were found and fixed during review: the uncertain-write fixture previously returned HTTP 200 for the PATCH (so no transport exception was raised), and the concurrency fixture was racy (the first call could finish before the second started); it now blocks the first write on a task-completion source so the second call deterministically observes a busy gate.
- No live Twitch request, credential, client secret or OBS mutation was involved; all evidence is fake-HTTP fixture based.

This checkpoint remains code-level evidence only. M2 is still unaccepted pending the M0 live gates (two-game proof, OBS live session, Twitch public-client sign-in) and application wiring.

## M2 automation runtime review — 16 September 2026

- Full solution build (`TwitchAutoTitler.sln --configfile NuGet.Config`): succeeded with zero warnings/errors.
- Core test run: 59 passed, 0 failed, 0 skipped (was 51 at the previous checkpoint).
- Added `AutomationRuntime` in Core: one automation cycle gathers provider snapshots (Twitch, OBS, processes), evaluates the deterministic engine, and executes a recommended change through the single-writer coordinator. Provider failures block the cycle and drop pending work; a write already in flight prevents stale follow-up writes; confirmed writes record the automatic change (cooldown baseline) and refresh the external-change observation; uncertain writes enter manual hold; coordinator exceptions clear the in-flight marker and block without state advance.
- New fixture tests cover: blocked decision performs no write, recommend-change executes write and records automatic change, confirmed write starts cooldown for the next tick, provider failure blocks and drops pending, write-in-flight prevents stale follow-up, uncertain write enters manual hold, already-current refreshes baseline without cooldown, and coordinator exception clears in-flight state.
- Three test defects were found and fixed during review: the fake writer was not wired to the fake Twitch provider (readback never saw the applied write), two fixtures did not simulate the server applying the change (readback still reported the old category), and the cooldown fixture re-requested the already-current category so the engine correctly returned already-current before the cooldown check — it now launches a higher-priority game B mid-test so the cooldown gate is genuinely exercised.
- No live Twitch request, credential, client secret or OBS mutation was involved; all evidence is fake-provider fixture based.

This checkpoint remains code-level evidence only. M2 is still unaccepted pending the M0 live gates and WPF application wiring (tray, screens, composition).

## M2 session, adapter and loop wiring review — 16 September 2026

- Full solution build (`TwitchAutoTitler.sln --configfile NuGet.Config`): succeeded with zero warnings/errors. The App project now targets `net10.0-windows10.0.26100.0` to match the Infrastructure project's Windows SDK requirement and references it.
- Core test run: 69 passed, 0 failed, 0 skipped (was 59 at the previous checkpoint).
- Added `TwitchObservationAdapter` (Core): converts channel/live API reads into the engine-facing `TwitchObservation`, with a bounded cache so a failed poll degrades to a stale observation (the engine's staleness gate then blocks writes) and an explicit unauthorized state so a 401 shows reconnect-required rather than a stale snapshot.
- Added `TwitchSession` (Core): token restore with validation and scope checks, device-code sign-in with a UI callback for the user code, single refresh through the token refresh coordinator, and sign-out that deletes stored credentials. State changes surface through an event.
- Added `AutomationLoop` (Core): timer-driven host that loads rules from disk (pins never restored from storage), skips ticks while a previous tick runs, requires a connected session, and never throws — unexpected failures surface as blocked decisions.
- Added `CompositionRoot` (App): reads the public client ID from LocalAppData, builds the OAuth client, API client, DPAPI token store, refresh coordinator, update coordinator and observation adapter. Construction performs no network I/O; returns null when no client ID is configured so the UI can show setup guidance.
- New fixture tests cover: adapter success/offline/unauthorized/transport-degradation/no-cache states, loop no-rules/no-session/pending-tick/invalid-rules-error/unexpected-failure-survival paths.
- Test defects fixed during review: the unexpected-failure fixture only ticked once (the first tick is legitimately pending, so the write never fired); it now advances fake time past the stability delay and asserts the second tick surfaces the blocked decision.
- No live Twitch request, credential, client secret or OBS mutation was involved; all evidence is fake-provider fixture based.

This checkpoint remains code-level evidence only. M2 is still unaccepted pending the M0 live gates (two-game proof, OBS live session, Twitch public-client sign-in). The remaining M2-adjacent work is the WPF UI surface (tray, screens, sign-in dialog) and the hourly token validation schedule, which belong to the M3 usability scope.

## M3 UI surface review — 16 September 2026

- Full solution build (`TwitchAutoTitler.sln --configfile NuGet.Config`): succeeded with zero warnings/errors, including the WPF App project with `UseWindowsForms` enabled for the tray icon.
- Core test run: 74 passed, 0 failed, 0 skipped (was 69 at the previous checkpoint).
- Added `StatusText` (Core): pure formatters turning session state, tick results and Twitch observations into the short status lines shown by the tray and Status screen; covered by 5 new fixture tests.
- Added `TrayHost` (App): tray icon with the plan's menu (status line, open settings, pause/resume, quit), double-click opens settings, all UI mutations marshalled to the WPF dispatcher. Pause/resume flips `Paused` in rules.json; quit disposes the loop and icon.
- Added `SettingsWindow` (App): the three plan screens as tabs — Status (current decision, Twitch state, resume-after-manual-hold, reload rules, recent-activity log), Games & rules (rules.json path, summary counts, open-in-notepad), Connections (Twitch sign-in/sign-out, OBS and process provider placeholders labelled as M0 live-gate work).
- Added `SignInDialog` (App): device-code dialog showing the user code, expiry and a button that opens the verification URI; its `ShowUserCodeAsync` callback is passed to `TwitchSession.SignInAsync`.
- Added `StubProcessProvider`/`StubObsProvider` (App): explicit placeholders reporting no processes and OBS disconnected, so the engine blocks all writes until the M0 live gate wires real providers.
- `AppRuntime` now owns the `AutomationLoop` lazily (`GetOrCreateLoop`) so the tray host and settings window share one loop instance; `ClearManualHoldAsync` added to `AutomationLoop` for the resume-after-hold button.
- The M1 preview-only `MainWindow` was removed; `App.xaml` uses `ShutdownMode="OnExplicitShutdown"` so the app lives in the tray.
- No live Twitch request, credential, client secret or OBS mutation was involved; all evidence is fixture-based plus a zero-warning build. The UI has not been interactively exercised on this host (no .NET 10 system runtime; same launch caveat as M1).

This checkpoint remains code-level evidence only. M3 is not accepted: the UI has not been manually exercised, and the M0 live gates (two-game proof, OBS live session, Twitch public-client sign-in) remain pending. The hourly token validation schedule from PLAN.md §6 is still unimplemented.

## Hourly token validation schedule review — 16 September 2026

- Full solution build (`TwitchAutoTitler.sln --configfile NuGet.Config`): succeeded with zero warnings/errors.
- Core test run: 83 passed, 0 failed, 0 skipped (was 74 at the previous checkpoint).
- Added `TokenValidationOutcome` and `TokenValidationScheduler` (Core): implements the PLAN.md §6 requirement to validate tokens at startup and hourly. The scheduler is passive and fixture-testable with a fake clock — a tick validates when due (immediately at startup, then once per interval, default one hour), records the last successful validation, and never throws.
- Added `TwitchSession.ValidateNowAsync`: validates the current access token; on 401 it refreshes exactly once through the existing serialized refresh coordinator and re-validates the replacement; if that also fails the session is disconnected and `ReconnectRequired` is returned (writes stop; the UI shows reconnect). Transient HTTP/protocol/transport failures keep the session and return `ValidationUnavailable` for retry on the next cycle.
- New fixture tests cover: immediate startup validation, no revalidation within the interval, revalidation after the interval elapses, 401 → refresh-once → revalidate success, revoked token (both validations 401) → disconnect and reconnect-required, transient failure keeps the session and the next tick retries, not-connected session reports without network, unexpected exception survival, and forced revalidation via `Invalidate()`.
- One compile defect was found and fixed during review: the inner re-validation catch referenced the outer exception variable in its pattern; it now matches the inner exception.
- App wiring: `AppRuntime.GetOrCreateValidationScheduler()` builds the scheduler lazily; `TrayHost` runs a background validation cycle (startup validation, then a 15-minute check that validates only when the hour has elapsed) and surfaces a reconnect-required outcome as a tray warning. Quit cancels and awaits the validation task before disposing the loop.
- No live Twitch request, credential, client secret or OBS mutation was involved; all evidence is fake-OAuth fixture based.

This checkpoint remains code-level evidence only. The M0 live gates (two-game proof, OBS live session, Twitch public-client sign-in) remain pending, and the UI has still not been interactively exercised on this host. With the §6 schedule implemented, the remaining plan work is: real process/OBS observation providers (M0 live-gate scope), interactive UI verification, and release packaging.

## Windows process observation provider review — 16 September 2026

- Full solution build (`TwitchAutoTitler.sln --configfile NuGet.Config`): succeeded with zero warnings/errors.
- Core test run: 83 passed, 0 failed, 0 skipped (unchanged; the provider lives in Infrastructure and is exercised by a live probe, not unit fixtures).
- Added `WindowsProcessObservationProvider` (Infrastructure): implements the PLAN.md §4 Windows provider — samples running processes and the foreground window without administrator privileges, tracks instances by PID plus start time, prefers the canonical full executable path and falls back to the executable file name where path access is denied, and skips access-denied or exited-mid-enumeration processes instead of failing. No process memory, command lines or window content are read. Foreground resolution is injected as a delegate so tests can script it without a desktop session.
- Live read-only probe on this machine (Windows build 26100, normal user): 166 processes observed, exactly one foreground observation (`msedge.exe`, full canonical path, valid PID and start time), and 105 access-denied start-time reads correctly skipped without breaking enumeration. This is an ordinary-app observation, not the M0 two-game proof.
- App wiring: `CompositionRoot` now builds the automation runtime with the real process provider; the OBS stub remains in place pending the OBS WebSocket adapter (M0 live-gate scope).
- No Twitch request, credential, or OBS mutation was involved; the probe only read local process metadata.

This checkpoint remains code-level evidence only. The M0 live gates remain pending: the two-game process proof (requires two actual games running), the OBS WebSocket adapter and live session, and Twitch public-client sign-in. The remaining plan work after those is interactive UI verification and release packaging.

## Settings connections text update — 16 September 2026

- Full solution build: succeeded with zero warnings/errors; 83 tests passed.
- The Connections screen now states that live Windows process observation is active (accurate after the previous stage) and keeps the OBS placeholder text pending the WebSocket adapter.
- No behavior change; documentation-only commit `f1a2cf5`.

## OBS WebSocket adapter review — 16 September 2026

- Full solution build (`TwitchAutoTitler.sln --configfile NuGet.Config`): succeeded with zero warnings/errors.
- Test run: 92 passed, 0 failed, 0 skipped (was 83 at the previous checkpoint; 9 new OBS protocol tests).
- Added `ObsWebSocketClient` (Infrastructure): implements the obs-websocket v5 protocol surface from PLAN.md §4 — Hello/Identify handshake with SHA-256 challenge-response authentication, RPC version negotiation (rejects a negotiated version other than 5), request/response correlation by request ID with op-5 event frames skipped, and a read-only snapshot (`GetStreamStatus`, `GetSceneList`, `GetCurrentProgramScene`, `GetCurrentPreviewScene`) mapped into the engine's `ObsObservation`. The adapter never mutates OBS state.
- Capture-hint mapping follows the §4 rule that capture targets are hints, not proof: `game_capture`/`window_capture` inputs are marked explicit-capture but ambiguous (obs-websocket v5 does not expose the hooked process in scene-item payloads); a source named exactly like an executable (`*.exe`) is the one supported identity hint and clears ambiguity; nested scenes and camera/display inputs never identify a game. The engine's `CaptureState` matching (explicit capture + unambiguous hint + effective visibility) is unchanged and now receives real data.
- Failure behavior: any protocol, socket, or JSON failure during a poll degrades to a disconnected observation, so the automation loop's availability gate blocks writes until the next successful connect — consistent with the stub behavior it replaces.
- Added `ObsObservationAdapter` (Infrastructure): adapts the client to `IObsObservationProvider` with a connect-snapshot-disconnect lifecycle per tick (the loop ticks every 2 seconds; a persistent event-subscribed socket is a later optimization after the M0 live gate proves the surface).
- New fixture tests use a scripted fake `WebSocket` that replays Hello/Identified and request responses: identify without auth, identify with computed authentication, missing password rejection, populated snapshot mapping (streaming state, program/preview scenes, capture identity hints, ambiguity flags), not-connected degradation, failed-request degradation, event-frame skipping, nested-scene mapping, and disabled scene items.
- App wiring: `CompositionRoot.GetOrCreateLoop()` now builds the runtime with `ObsObservationAdapter` in place of `StubObsProvider`; the Settings Connections tab text was updated to describe the active OBS WebSocket integration and how to enable the obs-websocket server. The test project now references Infrastructure and targets the same Windows TFM.
- No live OBS connection, Twitch request, credential, or OBS mutation was involved; all protocol evidence is fixture based. The M0 OBS live gate (a real OBS session proving scene/capture evidence end-to-end) remains pending.

## Stub provider cleanup — 16 September 2026

- Full solution build: succeeded with zero warnings/errors; 92 tests passed, 0 failed.
- Removed `src/TwitchAutoTitler.App/StubProviders.cs`: both stubs are now fully replaced by real providers (`WindowsProcessObservationProvider` and `ObsObservationAdapter` in `CompositionRoot.GetOrCreateLoop()`), and no remaining code referenced them.
- No behavior change; the automation loop's offline behavior is unchanged because the real OBS adapter degrades to the same disconnected observation the stub produced.

## Configuration backup recovery review — 16 September 2026

- Full solution build: succeeded with zero warnings/errors.
- Test run: 95 passed, 0 failed, 0 skipped (was 92; 3 new recovery tests).
- Added backup recovery to `AutomationLoop` (PLAN.md §7: "versioned JSON configuration under LocalAppData with atomic replacement and a recoverable backup"): when the primary `rules.json` fails to load or validate, the loop now attempts to load `rules.json.bak` — the file `RuleConfigurationStore.SaveAsync` already writes on every save. Recovery never overwrites the primary file; the next successful save does. A new `RulesRecovered` event reports successful recovery, and the existing `RulesError` event still surfaces the primary failure (plus a distinct message when the backup itself is also unreadable).
- New fixture tests: corrupt primary with a valid backup recovers and continues ticking; corrupt primary without a backup stays unloaded with no recovery event; corrupt primary and corrupt backup surface both failures. One test defect was found and fixed during review: the store only writes a backup when a prior primary exists, so the fixture saves twice to produce the pair.
- No live Twitch request, credential, or OBS mutation was involved; all evidence is fixture based.

## Self-contained packaging review — 16 September 2026

- Full solution build: succeeded with zero warnings/errors; 95 tests passed, 0 failed.
- Added `docs/PACKAGING.md`: the publish command for a self-contained Windows x64 package, first-run setup (Twitch client ID + device-code sign-in, OBS WebSocket server enablement, rules mapping), behavior notes (write gates, tray lifecycle, single instance), and uninstall instructions (delete the package folder and `%LocalAppData%\TwitchAutoTitler`; no registry, services, or scheduled tasks).
- Verified the publish command end-to-end on this machine: `dotnet publish -c Release -r win-x64 --self-contained true` produced `publish/win-x64/` with `TwitchAutoTitler.App.exe` (0.16 MB) plus the bundled .NET 10 runtime — 271 files, ~197 MB total, no installed runtime required on the target machine. The package is unsigned; signing/distribution remains a distinct M4 release gate per PLAN.md.
- Added assembly metadata (title, product, description, version 0.1.0) to the App project and gitignored the `publish/` output directory.
- The package was not launched interactively; UI exercise remains part of the M3 manual gate on a machine with a live OBS session and Twitch credentials.

## Independent Astra review and remediation — 16 September 2026

- The full review was performed with Astra at medium reasoning over the repository,
  `CURRENTSTATUS.md`, `PLAN.md`, `ACCEPTANCE.md`, the app wiring and the fixture
  tests. The changes below are implementation work on the current branch, not a
  live-gate acceptance.
- Corrected the OBS protocol assumptions: obs-websocket v5 sends Hello as op 0,
  negotiates RPC version 1, and scene sources are read through
  `GetSceneItemList`/`GetGroupSceneItemList`. The client now bounds message size
  and operation time, checks the `GetVersion` capability list, cleans up sockets,
  traverses nested scenes with cycle and item limits, and treats source names as
  untrusted. See the
  [OBS protocol reference](https://github.com/obsproject/obs-websocket/blob/master/docs/generated/protocol.md).
- Added first-run Twitch Client ID setup, DPAPI-protected OBS password storage,
  explicit preview-only-by-default automation enablement, immediate tray
  pause/resume, captured-dispatcher UI updates and per-user single-instance
  enforcement.
- Fixed device-code sign-in so the WPF dialog stays responsive while the session
  polls `authorization_pending`/`slow_down`; serialized sign-in, refresh,
  validation and sign-out; added permanent-auth disconnect behavior; and retained
  Twitch's required scope in the public-client flow. See the
  [Twitch device-code flow](https://dev.twitch.tv/docs/authentication/getting-tokens-oauth/#device-code-grant-flow).
- Hardened the write path with preflight reads, eligibility revalidation before
  each write, bounded readback, retry-after/429/5xx handling, invalid-mapping and
  authorization outcomes, external-edit/uncertain-write manual holds, fresh
  cooldown timestamps, invalid-category holds, authorization-cache invalidation
  and rule recovery that disarms automation.
- Added regression coverage for these paths. Current verification: full solution
  build succeeded with 0 warnings and 0 errors; the expanded test suite passed
  **138/138**. DPAPI tests run against the current Windows user profile.
- Routed Connections-tab sign-out through the automation loop serialization gate
  and added a regression test so disconnect cannot race a tick's final write
  eligibility check.
- Added transient saved-token restore handling so a temporary Twitch 429/5xx
  leaves the app disconnected and retryable instead of aborting runtime startup.
- Preserved permanent invalid-category holds across Pause/automation-toggle
  changes, requiring a rules reload or mapping repair before that category is
  considered again.
- No live Twitch request, credential, category mutation or OBS connection was
  performed during this review. M0 live proof, M3 interactive UI exercise and
  M4 release acceptance remain open.

### Read-only runtime and packaging checks

- `M0Probe obs --attempts 2` made only bounded loopback attempts; with OBS not
  running it returned `unavailable` twice and exited with the expected non-zero
  probe status. It did not hang or mutate OBS.
- `M0Probe processes --process obs64 --process TwitchAutoTitler` completed with
  process enumeration working (296 processes), a readable foreground Edge
  process, no matching OBS/TwitchAutoTitler process, and protected-process
  results reported as `error,access-denied` without aborting.
- The self-contained `win-x64` publish completed after a runtime-specific
  restore into a fresh output: 479 files, 206,691,149 bytes, app file version
  0.1.0.0.
- Launching the published executable succeeded. A second simultaneous launch
  exited immediately because of the single-instance mutex; the first test
  process was then stopped by PID after verifying its exact executable path.
- No local Client ID, token or OBS password existed before this check, and the
  app created no credential files. No live account or OBS session was used.
- The packaged first-run UI was also inspected without credentials or saved
  changes: Status, Games & rules, and Connections rendered with the expected
  setup guidance, explicit automation gate, native mapping editor, Client ID
  control, DPAPI-backed OBS password control, and process-provider status. Full
  live M3 interaction and the 60-minute resource run remain pending.
- A final packaged UI readability pass replaced the default WPF selected-tab and
  disabled-button states with explicit dark-theme templates and widened the
  settings window to 900x720. The three packaged tabs were rechecked visually;
  the follow-up build again had 0 warnings / 0 errors and the full suite passed
  138/138.
