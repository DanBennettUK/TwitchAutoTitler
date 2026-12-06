# TwitchAutoTitler review and adjustment plan

**Date:** 22 September 2026 (`2026-09-22`, Europe/Amsterdam)  
**Reviewed revision:** `30bf4b6` — `Improve settings UI readability`  
**Branch:** `codex/windows-companion`  
**Scope:** Repository review, remediation plan, and implementation follow-through. The review baseline below records the original findings; the execution status records the changes and verification completed on this date.

Retain the current C#/.NET, WPF, local-process and OBS architecture. The main work is to correct write cancellation, freshness, retry and state handling; complete the promised preview and controls; then establish live acceptance. The existing “M2/M3 code-complete” and “all remaining work is user-side” descriptions overstate the current implementation.

## Execution status — 22 September 2026

| Items | Disposition |
| --- | --- |
| R01–R08 | Implemented; regression tests cover cancellation, retry revalidation/readback, fresh live/process observations, stability resets, resume baselines, complete HTTP deadlines, shared API rate-limit windows across observation and update calls, and token recovery. |
| R09 | Implemented; the mapping transformation is isolated in Core and has tests for priority/enabled values, preserving unrelated mappings, and rejecting identity collisions. WPF interaction remains unexercised. |
| R10–R11 | Implemented; offline/disarmed candidate preview, pin/release and status data are wired into the app. Core preview/status tests and the WPF compile pass; interactive tray/settings synchronization remains open. |
| R12 | Implemented; tests cover first-save backup creation, recovery without backup loss, and replacement failure. |
| R13 | Updated README, CURRENTSTATUS, ACCEPTANCE and PACKAGING records. Solution build: 0 warnings and 0 errors. Test suite: 174 passed, 0 failed, 0 skipped. A fresh self-contained win-x64 publish produced 479 files (206,747,773 bytes); executable 162,816 bytes, file version 0.1.0.0. The app stayed running for a six-second first-run smoke with no Client ID or OBS process, and wrote valid disarmed defaults plus a backup. |
| Live and release acceptance | Still open: real two-game/OBS/Twitch checks, authorized category write/readback, interactive WPF/resource exercise, fresh-machine launch, sleep/resume, migration and accessibility/release review. No Twitch mutation or OBS state change was performed. |

The first-run smoke used the existing Windows profile only after verifying its TwitchAutoTitler data directory was empty; the launched process created a disarmed schema-1 rules file and valid backup, then both generated files were removed. The app data directory is empty again. This proves startup from the bundled runtime on this host, not visual UI interaction or fresh-machine release acceptance.

## Initial review evidence (before remediation)

| Check | Result on 22 September 2026 |
| --- | --- |
| Solution build | Passed: zero warnings, zero errors. |
| Initial review baseline suite | Passed: 138 tests, zero failures, zero skipped. |
| Additional isolated probes | 14 synthetic scenarios reproduced the issues described below. These were temporary review probes, not additions to the project's test suite. |
| Code and documentation | Reviewed the engine, runtime, coordinator, OAuth/session, provider adapters, storage, WPF/tray wiring, existing tests and milestone records. |
| UI behavior | Findings come from source inspection; the live application was not launched in this review. |
| Live integration and packaging | No live OBS connection, account sign-in, Twitch API action, new publish, or fresh-machine/resource acceptance test was performed. Earlier package evidence remains historical. |
| Working tree before review | Existing untracked `.agents/` and `skills-lock.json` were left untouched. No remote is configured. |

The existing build and test commands were:

```powershell
$env:DOTNET_CLI_HOME = "$PWD/.tools/cli-home"
$env:NUGET_PACKAGES = "$PWD/.tools/nuget"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
& ./.tools/dotnet/dotnet.exe build TwitchAutoTitler.sln --no-restore
& ./.tools/dotnet/dotnet.exe test tests/TwitchAutoTitler.Tests/TwitchAutoTitler.Tests.csproj --no-build --no-restore
```

Windows SDK discovery initially failed under the sandbox at `C:\Users\dan\AppData\Local\Microsoft SDKs`. The commands passed when rerun with that access allowed. An isolated file-replacement probe also needed normal local file access. These permission failures are not counted as application defects.

**Priority:** P1 means resolve before enabling live automation; P2 means resolve before accepting the usable pilot, unless explicitly identified as a release gate. “Reproduced” means synthetic execution against the current implementation. “Source-confirmed” means the relevant production path was inspected, without claiming a live reproduction.

## 1. Correct write and decision safety

### R01 — P1: Make stop commands invalidate pending work immediately

**Evidence — reproduced:** Pause, Disable automation and Sign out all wait for `_tickGate`, which the running tick retains throughout observation, HTTP calls, readback and retry delays. A command requested while the coordinator is waiting for its first channel response cannot change the rules/session seen by that tick. Each of the three probes recorded **one write after the stop command was requested**. Serializing the command after the tick does not provide the promised immediate stop behavior. Quit also waits for token-validation shutdown before stopping the automation loop.

**Locations:** [AutomationLoop.cs:76](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/AutomationLoop.cs:76), [AutomationLoop.cs:111](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/AutomationLoop.cs:111), [AutomationLoop.cs:179](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/AutomationLoop.cs:179), [TrayHost.cs:261](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.App/TrayHost.cs:261).

**Planned adjustment:** Register a stop/invalidation signal before waiting for serialized state or disk work. Cancel pending preflight and retry work, recheck the signal immediately before sending, and persist the requested state safely. Apply the same rule to mapping/blacklist reloads and shutdown. Cancel or supersede pending sign-in work when signing out.

**Acceptance:** Issue each command during a blocked observation, channel preflight, token refresh and retry delay. No new PATCH may begin after invalidation. A request already dispatched may still have reached Twitch; reconcile it without sending another write. A failed settings save must not silently re-enable in-memory writes.

### R02 — P1: Revalidate every retry and reconcile uncertain writes

**Evidence — reproduced:** The 401 branch sends a second PATCH after refreshing without another eligibility check. The probe recorded **two write attempts but one eligibility check**, with eligibility false at the retry. The 5xx branch retries without another channel preflight; a runtime probe using the real observation cache overwrote an intervening manual category edit and returned `Confirmed` without a hold.

**Locations:** [UpdateCoordinator.cs:96](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/UpdateCoordinator.cs:96), [UpdateCoordinator.cs:134](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/UpdateCoordinator.cs:134), [UpdateCoordinator.cs:152](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/UpdateCoordinator.cs:152).

**Planned adjustment:** Route all write attempts through the same fresh preflight, including retries after refresh, 429, 5xx and readback delay. Recheck the account, command/rules generation, candidate and current channel category. Reconcile an uncertain server outcome before deciding another PATCH is safe. Preserve the single-writer behavior and bounded attempts.

**Acceptance:** Change the game, scene, pause state, account or channel category while refresh/backoff is pending. No stale retry is sent; external changes enter hold. A 5xx after a simulated server-side success produces readback rather than a duplicate update. Keep the documented limitation that Twitch offers no atomic compare-and-swap for the final read/write interval.

### R03 — P1: Fetch fresh live state before writing and preserve observation age

**Evidence — reproduced:** Runtime revalidation calls the normal 30-second cached observation path. Coordinator preflight reads channel information only. A warmed live cache allowed **one write after the fake channel went offline**, with no second live-state read. `RecordCategory` also replaces the observation timestamp while retaining the old `IsLive` value: a 46-second-old live result was reported as only two seconds old after a category-cache update.

**Locations:** [AutomationRuntime.cs:225](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/AutomationRuntime.cs:225), [TwitchObservationAdapter.cs:56](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/TwitchObservationAdapter.cs:56), [TwitchObservationAdapter.cs:112](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/TwitchObservationAdapter.cs:112).

**Planned adjustment:** Provide a forced fresh channel/live observation for write eligibility. Track category confirmation separately from live-state freshness, or preserve the older timestamp conservatively. Record provider timestamps at the relevant sample, rather than stamping later process observations with the time before earlier network operations.

**Acceptance:** After warming the cache, make the linked channel offline or its live read fail before preflight; no write occurs. Confirming a category must not extend the live-state validity period. Test the 30-second poll and 45-second freshness boundaries with fake time, including slow observations and clock changes.

### R04 — P1: Require continuous stability for the same decision

**Evidence — reproduced:** `ApplyCandidateSelection` returns the existing pending state when the winner already matches Twitch. Sequence: B starts qualifying, A becomes foreground and already matches Twitch, then B returns. B was immediately recommended using its original timer. Separately, revalidation sets the stability delay to zero and compares only category IDs; a replacement process instance aged zero seconds passed despite a configured 15-second delay.

**Locations:** [DecisionEngine.cs:198](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/DecisionEngine.cs:198), [DecisionEngine.cs:218](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/DecisionEngine.cs:218), [AutomationRuntime.cs:230](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/AutomationRuntime.cs:230).

**Planned adjustment:** Clear or replace pending state whenever the qualifying winner changes, including the Already Current path. Carry enough decision identity into preflight to distinguish process PID/start time, rule generation and governing scene. Revalidation may bypass a timer only for the exact decision that already qualified.

**Acceptance:** B → already-current A → B starts a new 15-second period. A restarted process, a different executable mapping to the same category, or a changed governing scene cannot inherit the prior qualification. Preserve category deduplication and the intended immediate pin behavior.

### R05 — P1: Preserve manual-edit protection through outages and Resume

**Evidence — reproduced/source-confirmed:** The engine unconditionally replaces `LastObservedCategoryId` with the latest observation, including null from an unavailable/unauthorized observation. A probe showed that an outage erased the trusted baseline and a different category on reconnect did not enter hold. `ClearManualHoldAsync` clears the baseline without invalidating the Twitch cache, so Resume can baseline cached state and then re-enter hold when the real value is fetched. The coordinator also checks Already Current before checking for an unexplained external change.

**Locations:** [DecisionEngine.cs:36](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/DecisionEngine.cs:36), [AutomationLoop.cs:93](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/AutomationLoop.cs:93), [UpdateCoordinator.cs:111](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/UpdateCoordinator.cs:111).

**Planned adjustment:** Advance the baseline only from trusted reads or confirmed own writes. Preserve it across temporary same-account outages. Resume should obtain a fresh baseline before clearing the hold and restarting qualification. Distinguish an account change or app restart from a temporary provider failure, following the approved restart semantics. Treat unexplained edits consistently even when they happen to match the pending desired category.

**Acceptance:** Edit Twitch during a temporary outage, while paused, and between evaluation and preflight; hold remains effective after recovery. One explicit Resume takes a fresh baseline and succeeds without a cache-induced second hold. An unavailable refresh of that baseline leaves automation held.

## 2. Bound network work and recover authorization

### R06 — P1: Apply deadlines to complete HTTP operations

**Evidence — reproduced:** Requests use `ResponseHeadersRead`; subsequent JSON/error-body reads have no separate deadline. With `HttpClient.Timeout` set to 50 ms, a synthetic response body still completed after approximately 944 ms. A stalled body can retain the loop or session gate indefinitely. Microsoft documents that this completion mode requires a separate timeout for content reads. [HttpCompletionOption documentation](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpcompletionoption?view=net-10.0).

**Locations:** [TwitchHttp.cs:17](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/TwitchHttp.cs:17), [TwitchHttp.cs:46](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/TwitchHttp.cs:46), [TwitchHttp.cs:171](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/TwitchHttp.cs:171).

**Planned adjustment:** Bound sending and consuming each response with an explicit linked deadline. Handle body transport failures consistently and retain caller cancellation. Use bounded response sizes suitable for these small API payloads. Keep error reporting free of response bodies and credentials.

**Acceptance:** Fake handlers that return headers and then stall, truncate or fail their bodies terminate predictably. Preflight failures produce no PATCH. Pause, sign-out, cancellation and quit finish without waiting indefinitely for a response body.

### R07 — P2: Respect retry windows across polling and update cycles

**Evidence — reproduced/source-confirmed:** A 429 observation response requesting 60 seconds of backoff was polled again two seconds later. The adapter only throttles a recent cached observation; it discards retry metadata on failure. Coordinator delays also cap a requested wait at 30 seconds, and no retry deadline survives the current `ApplyAsync` call. The HTTP parser does not handle the date form of `Retry-After`. Twitch instructs clients to wait until `Ratelimit-Reset` following a rate-limit response. [Twitch rate limits](https://dev.twitch.tv/docs/api/guide/#twitch-rate-limits).

**Locations:** [TwitchObservationAdapter.cs:56](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/TwitchObservationAdapter.cs:56), [UpdateCoordinator.cs:442](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/UpdateCoordinator.cs:442), [TwitchHttp.cs:194](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/TwitchHttp.cs:194).

**Planned adjustment:** Retain the next permitted request time across ticks, retries and applicable API reads. Return a deferred state rather than holding the loop lock through a long backoff. Honor the full server deadline and use bounded backoff for other transient failures. Inject time/delay handling so boundary tests do not sleep for real retry intervals.

**Acceptance:** A 60-second reset produces no applicable request at 2 or 30 seconds. Test polling, preflight, readback and subsequent ticks, with and without a cached observation. Stop commands remain responsive during backoff.

### R08 — P2: Connect API authorization failures to session recovery

**Evidence — source-confirmed:** The observation adapter reports 401/403 as unauthorized but does not trigger session refresh; the blocked decision can prevent the coordinator's refresh path from running. Recovery then depends on the separate scheduled validation. `TryRefreshAsync` exposes the replacement access token without validating its client/account/scope. After a transient startup restore failure, scheduled `ValidateNowAsync` sees no access token and cannot retry restoration.

**Locations:** [TwitchObservationAdapter.cs:70](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/TwitchObservationAdapter.cs:70), [TwitchSession.cs:167](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/TwitchSession.cs:167), [TwitchSession.cs:217](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/TwitchSession.cs:217), [TrayHost.cs:127](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.App/TrayHost.cs:127).

**Planned adjustment:** Route ordinary API 401s through one serialized refresh-and-validation path, invalidate stale observations, and retry the read once. Permanent authorization failures should stop and show reconnect. Add bounded retry for a transient startup restore failure, with sign-out cancelling that recovery. Keep successful token rotation distinct from changing accounts. Twitch recommends reactive handling of 401 responses. [Refreshing access tokens](https://dev.twitch.tv/docs/authentication/refresh-tokens/).

**Acceptance:** An expired token encountered by normal polling recovers without waiting for the hourly schedule. Wrong-client/scope validation fails closed. Transient startup failure recovers when the fake service returns; explicit sign-out cannot be undone by a queued restore. Concurrent consumers do not issue duplicate refreshes.

## 3. Correct rules editing and complete the pilot controls

### R09 — P1: Preserve mapping settings when editing

**Evidence — source-confirmed:** `SaveMapping_Click` constructs a new `GameMapping` using only identity, display name and category. Replacing an existing mapping therefore resets `Priority` to `0` and `Enabled` to `true`, including mappings configured through JSON. Editing a label can unintentionally reactivate a disabled game.

**Locations:** [SettingsWindow.xaml.cs:225](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.App/SettingsWindow.xaml.cs:225), [SettingsWindow.xaml.cs:255](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.App/SettingsWindow.xaml.cs:255), [SettingsWindow.xaml.cs:310](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.App/SettingsWindow.xaml.cs:310).

**Planned adjustment:** Edit the selected mapping while preserving fields the user has not changed. Expose priority and enabled/ignored state clearly. Provide an explicit New mapping action so creating another entry is distinguishable from renaming the selected one; handle identity collisions deliberately.

**Acceptance:** Editing the name/category of a disabled mapping with nonzero priority preserves both settings. Creating a second mapping preserves the first. Renaming into another existing identity does not silently remove unrelated configuration.

### R10 — P2: Make preview useful and expose the promised controls

**Evidence — reproduced/source-confirmed:** `AutomationEnabled=false` returns before candidate selection; two mapped running games produced zero preview candidates. The loop skips observations entirely without a Twitch session, and the composition root does not build a runtime without a Client ID. The WPF UI has no detected-app picker, priority/ignore editor, or Pin/Release commands. Editing `Pin` in JSON cannot substitute for a command because the store clears pins when loading and saving.

**Locations:** [DecisionEngine.cs:62](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/DecisionEngine.cs:62), [AutomationLoop.cs:198](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/AutomationLoop.cs:198), [CompositionRoot.cs:81](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.App/CompositionRoot.cs:81), [SettingsWindow.xaml:29](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.App/SettingsWindow.xaml:29), [RuleConfigurationStore.cs:26](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/RuleConfigurationStore.cs:26).

**Planned adjustment:** Separate displaying a candidate decision from authorizing a write. Allow local process/rule preview before sign-in and while offline/disarmed, while keeping write gates intact. Add detected-app selection, priority/ignore controls, and session-only Pin/Release. Keep advanced scene rules in JSON where appropriate; this does not require a general UI rewrite.

**Acceptance:** A first-run user can inspect local candidates and mappings without enabling writes. Preview explains the candidate and the closed write gates. Pin is reachable, obeys pause/scene/availability gates, clears on restart, and Release restarts normal qualification. Every preview scenario records zero writer calls.

### R11 — P2: Synchronize status, connections and tray controls

**Evidence — source-confirmed:** The Connections account label is refreshed when controls are initialized, not on every session change. OBS connection text is setup guidance, not observed connection state. `ReportTick` exposes a generic gate sentence rather than current category, separate provider states or the pending countdown. Tray menu captions are updated by tray actions/startup, so a Settings change can leave the tray caption stale. Provider failures collapse to “disconnected,” hiding actionable differences such as a wrong OBS password.

**Locations:** [SettingsWindow.xaml.cs:62](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.App/SettingsWindow.xaml.cs:62), [SettingsWindow.xaml.cs:515](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.App/SettingsWindow.xaml.cs:515), [TrayHost.cs:111](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.App/TrayHost.cs:111), [TrayHost.cs:237](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.App/TrayHost.cs:237), [ObsObservationAdapter.cs:33](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Infrastructure/ObsObservationAdapter.cs:33).

**Planned adjustment:** Publish a coherent status snapshot to both UI surfaces: connected account, OBS state, linked-channel live state, current/desired category, candidate reason/countdown, hold/pin state and last update outcome. Carry redacted actionable provider errors. Prevent duplicate sign-in actions while one is active. Keep useful bounded activity across window close/reopen and avoid adding identical tick messages continuously.

**Acceptance:** Sign-in, sign-out, expired authorization, OBS failure, enable/disable and pause/resume update every relevant label without reopening Settings. Verify Settings-to-tray and tray-to-Settings changes, countdown behavior and cancellation using an isolated fixture setup.

### R12 — P2: Preserve a known-good configuration backup

**Evidence — reproduced:** After recovering a valid backup from a corrupt primary, the next save copies the corrupt primary over the valid `.bak`. The probe confirmed the backup then contained `invalid-primary`. Recovery currently disarms rules correctly, but the next save weakens the recovery path.

**Locations:** [RuleConfigurationStore.cs:56](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/RuleConfigurationStore.cs:56), [AutomationLoop.cs:318](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/src/TwitchAutoTitler.Core/AutomationLoop.cs:318).

**Planned adjustment:** Only rotate a validated primary into the known-good backup, or use the recovered validated rules to preserve a recoverable pair. Keep replacement atomic and maintain the disarmed recovery state until reviewed. Distinguish first-run absence from corrupt/unsupported configuration; report unsuccessful reloads accurately.

**Acceptance:** Corrupt primary → recover backup → save → corrupt primary again still recovers valid rules. Inject replacement failures and verify a valid recoverable copy remains. New/recovered configuration never arms itself; unknown schema versions are rejected safely.

## 4. Update acceptance records to match the implementation

### R13 — P2: Correct milestone and setup claims after remediation

**Evidence — source-confirmed:** [CURRENTSTATUS.md](O:/Dropbox/Documents/ChatGPT/TwitchAutoTitler/CURRENTSTATUS.md) is dated 16 September and says all remaining work depends on user prerequisites. The current acceptance summary still says application wiring is pending even though it exists, while M3 is called code-complete despite the missing controls above. Historical acceptance sections also describe a source-name capture hint that the current adapter intentionally rejects.

**Planned adjustment:** Once implementation work is authorized and completed, reconcile the current summaries in `CURRENTSTATUS.md`, `docs/ACCEPTANCE.md`, `README.md` and `docs/PACKAGING.md`. Preserve dated historical evidence and clearly identify superseded claims. Link each resolved item to its tests and reviewed revision. Correct first-save backup wording and immediate-pause claims, and document the actual preview and setup flow.

**Acceptance:** Documentation has one consistent current milestone status. Reopen the affected M1 preview/stability acceptance and M2/M3 implementation claims until their checks pass. Keep package, fixture, UI and live evidence separate. Do not label remaining code work as credential-blocked or call the app release-ready.

## 5. Execution order and remaining acceptance gates

| Order | Work | Exit condition |
| --- | --- | --- |
| 1–4 | R01–R12: safety, recovery, mapping, preview, controls and status | Implemented and regression-tested where described above; WPF interaction still needs a dedicated manual run. |
| 5 | R13 plus build/test/publish verification | Documentation reconciled; build, 174-test suite, fresh package and first-run process smoke passed. Visual UI interaction and fresh-machine validation remain open. |
| 6 | Controlled live M0/M2 and M3 checks | Actual game/OBS/Twitch and resource evidence is recorded; not performed in this pass. |
| 7 | M4 release checks | Support, installation, accessibility, migration and distribution decisions are recorded; still open. |

**Testing approach:** Relevant synthetic failures now have durable regression tests, using fake clocks and controllable calls for concurrency, timeout and retry behavior. The suite grew from the 138-test review baseline to 174 passing tests. Mapping transformation, shared API rate limiting across polling and writes, candidate preview, sign-in cancellation and status formatting have focused coverage. Do not infer interactive WPF or live correctness from these tests.

**Controlled live acceptance, after the code gates pass:**

1. Record the actual Windows and OBS versions and prove ordinary-user process/foreground identification with two real games, including protected/exiting processes and rapid restarts.
2. Verify real OBS authentication, program versus preview, nested/hidden sources, stream stop/start and reconnect. Current production capture inputs deliberately have no verified executable identity; preserve process/foreground fallback unless a separate real capture-target proof supports more. Record the runtime's snapshot-polling behavior separately from any event checks in the M0 probe.
3. Configure the public Twitch Client ID and secrets locally, complete device-code sign-in and refresh, and verify broadcaster identity and scope. No secrets belong in the evidence record.
4. With explicit authorization for the live test, record the original category and title, perform one category update/readback, and restore only if no intervening external edit occurred. Confirm that the title is unchanged.
5. Exercise game A → B, alt-tab, priorities, ignored apps, pin/release, all stop controls, manual edits/Resume, disconnect/reconnect, and operation with Discord closed. Verify no updates while the linked channel is offline or OBS is only recording.
6. Measure a 60-minute run on a recorded test PC: average CPU below 1%, working set below 150 MB, no sustained growth and no UI freeze. Measure OBS connection churn and request latency before deciding whether a persistent socket or other performance work is necessary.

**Release acceptance:** Verify a fresh Windows machine without a separately installed .NET runtime, sleep/resume, revoked/expired auth, versioned configuration migration/rejection, standard-user permissions, keyboard navigation, high-DPI scaling and readable contrast. Check production dependencies and licenses, publish a tested support matrix and uninstall instructions, and decide signing/distribution explicitly. Keep Windows versions implied by target-framework minimums separate from versions actually supported and tested. Add automated CI only when a remote/hosting workflow is chosen; local repeatable validation is sufficient for this review stage.

**Scope retained:** Category-only updates, deterministic selection, DPAPI-protected local credentials, localhost OBS and a self-contained Windows x64 app. No title automation, Discord integration, backend, AI runtime integration or architectural rewrite is needed to address these findings.

## Baseline probe evidence summary

These probes describe the pre-remediation behavior reproduced with synthetic data. They are retained as the rationale for the regression tests, not as a statement about the current implementation.

| Probe | Observed pre-remediation behavior | Plan item |
| --- | --- | --- |
| Pause during preflight | Command queued; one subsequent write | R01 |
| Disable during preflight | Command queued; one subsequent write | R01 |
| Sign out during preflight | Command queued; one subsequent write | R01 |
| Eligibility changes during 401 refresh | Two attempts, one eligibility check; retry sent while ineligible | R02 |
| Manual edit after 503 | Retry overwrote manual category; no hold | R02 |
| Channel offline after cache warmup | One write; live endpoint read only during warmup | R03 |
| Category-cache update renews live age | 46-second-old live result appeared two seconds old | R03 |
| Poll receives 60-second 429 backoff | Another poll two seconds later | R07 |
| Process restarts during preflight | Zero-second-old instance wrote despite 15-second stability | R04 |
| B → already-current A → B | B immediately recommended using old qualification | R04 |
| Disarmed preview with two mapped games | Zero candidates and no proposed category | R10 |
| Lost observation then changed category | Baseline cleared; no manual hold on reconnect | R05 |
| Save after backup recovery | Corrupt primary replaced the valid backup | R12 |
| Slow HTTP response body | 50 ms client timeout did not bound body consumption | R06 |
