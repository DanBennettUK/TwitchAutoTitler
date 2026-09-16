# TwitchAutoTitler — implementation plan

Status: approved 15 September 2026; M1 deterministic engine and synthetic checkpoint accepted with Luna (max reasoning). The Windows companion, guarded M2 client foundation and fixture coverage are implemented, but M0 runtime integration gates and M2 live-write acceptance remain pending until demonstrated.

## 1. Product decision

Automatically keep a broadcaster's Twitch **game/category** aligned with the game they are playing. The stream's written title is a separate field and is outside the first release.

Build a **Windows desktop companion for OBS**, with a tray icon and small settings window. Connect to OBS through its bundled obs-websocket interface. A native OBS plugin is a possible later wrapper if testing establishes a need for deeper capture information.

Assumptions: Windows 11 x64, one Twitch account, one OBS instance, games and OBS on the same PC. Dual-PC streaming, console capture, other operating systems and other broadcast software are later work. These are proposed boundaries, not confirmed user requirements.

| Approach | Assessment |
| --- | --- |
| Twitch Extension | Sandboxed web UI cannot directly inspect local processes or Discord IPC. A local helper would still be necessary. Poor primary format. |
| Native OBS plugin | Good access to OBS state and an integrated UI, but introduces OBS/Qt packaging and compatibility work. Consider if the companion cannot obtain required capture evidence. |
| OBS script | Useful for a spike; less suitable for polished authentication, rule editing and distribution. |
| Desktop companion | Recommended. Local process detection, secure credential storage, independent updates, and OBS connection without loading our code into OBS. |

Twitch documents Extensions as sandboxed iframes: [Extensions](https://dev.twitch.tv/docs/extensions/). OBS bundles obs-websocket from version 28: [OBS announcement](https://obsproject.com/blog/obs-studio-and-obs-websocket-join-forces). These facts inform the architectural recommendation; they do not establish runtime compatibility for this app.

## 2. Discord feasibility

Discord Rich Presence is principally a way for a game to publish its own activity. Its documented RPC commands include setting activity, but do not establish a supported general subscription to all other applications' local activity. Do not assume that connecting another RPC client lets us receive the game's messages. [Discord RPC](https://docs.discord.com/developers/topics/rpc), [Rich Presence overview](https://docs.discord.com/developers/platform/rich-presence).

A bot can potentially observe shared presence through a mutual server and the required Gateway intent, but this adds a bot, account linking, privacy dependencies, and privileged-intent requirements. It is not equivalent to a local RPC feed. [Gateway events](https://docs.discord.com/developers/events/gateway-events), [Gateway intents](https://docs.discord.com/developers/events/gateway).

**Decision:** local process detection is the baseline. Discord is an optional future provider, subject to a separate supported-access proof. Do not implement token extraction, self-bots, client modifications, memory scraping, or interception of Discord's IPC endpoints. The MVP must work with Discord closed.

This preserves the automation idea, while replacing the uncertain data source. Rich presence names, if supported later, still require mapping to Twitch category IDs.

## 3. First-release user experience

1. Open the app and connect Twitch in the system browser. Show the connected broadcaster clearly.
2. Connect to OBS on localhost using its WebSocket password; provide short setup instructions and connection feedback.
3. Show detected apps locally. The streamer picks the Twitch category for a game once and saves the mapping. Suggest search terms, but require confirmation of the result.
4. Let the streamer ignore apps, change game priorities and preview the decision without changing Twitch.
5. Enable automation. While OBS streams and the linked Twitch channel is live, a stable mapped game can change the category.
6. Show the current category, selected game, reason, pending countdown, connection state and last result. Provide Pause, Resume and Pin category controls.

Unknown games require one-time mapping; the initial release does not promise a complete automatic game database. A small shipped mapping catalogue can be added only with verified identities and category IDs.

Screens: Status, Games & rules, Connections. Keep copy short. The tray menu exposes status, open settings, pause/resume and quit. No viewer overlay, cloud account or hosted backend is required for the MVP.

## 4. Detection and mapping

### Windows provider

- Sample running processes and the foreground window every 2 seconds without administrator privileges.
- Track process instances by PID plus start time; resolve executable identity where permission allows. Prefer a canonical executable path; allow an explicitly confirmed executable-name rule where full path access fails.
- Do not read process memory, inspect command lines or scrape window content. Access-denied processes are normal and must not break detection.
- Only mapped executable identities become automatic candidates. Browsers, Discord, music players, launchers and utilities are not games merely because they are running.
- Deduplicate multiple instances of the same identity/category. Handle exits, rapid restarts and PID reuse.

### OBS provider

- Read streaming state and current program scene. Studio Mode preview is not the live program.
- Evaluate enabled sources, including nested scenes/groups, with cycle protection. A scene rule can either suspend automation or nominate a category such as Just Chatting.
- Investigate whether explicit Game Capture/Window Capture settings identify a running mapped executable. Configured target is a hint, not proof that OBS is currently capturing it.
- Auto/fullscreen capture and display capture may not identify a game. Use process/foreground evidence instead. Do not claim universal capture-target detection.
- Capability-check the connected OBS version and requests; unsupported capture hints disable that feature visibly without disabling baseline process detection.

The protocol exposes input settings, scene information and streaming status; the capture-specific semantics require a real spike: [obs-websocket protocol](https://raw.githubusercontent.com/obsproject/obs-websocket/master/docs/generated/protocol.md).

### Category mapping

Store executable identity -> Twitch category ID and display name. Search Twitch during configuration and let the user confirm. Persist IDs; never choose the first fuzzy search result automatically. Launchers and generic executables need an explicit, sufficiently specific rule or remain unmapped. Deleted/invalid categories suspend the affected mapping until repaired.

## 5. Deterministic selection rules

Apply these in order, and display the winning reason:

1. **Safety/availability gate:** no writes if paused, in preview mode, disconnected, authorization invalid, live status stale/unknown, OBS not streaming or the linked channel offline.
2. **Manual hold:** an external Twitch category change pauses automatic writes until Resume. A user pin fixes the desired category until released. Both still obey availability gates.
3. **Scene rule:** a suspend rule prevents writes, including pinned writes; otherwise a pin takes precedence over a scene category rule. A scene category rule takes precedence over detected games.
4. **Blacklist:** excluded executable identities cannot participate in automatic selection, regardless of their priority. A manual category selection is independent of executable exclusions.
5. **Priority:** among mapped running games, higher user-assigned priority wins. Default priority is equal for all games; explain that raising it deliberately allows a background game to win.
6. **Evidence within equal priority:** unambiguous explicit OBS capture hint, then foreground mapped game, then retain the previously selected game while it is running, then a sole remaining mapped game.
7. **Ambiguity:** if equally ranked games remain, retain the current category and show that a selection is needed. Never resolve an unresolved tie alphabetically.

Suggested defaults, configurable and covered by tests:

- New automatic winner must remain eligible for 15 seconds before an update.
- Minimum 60 seconds between automatic successful changes. These are product defaults, not claimed Twitch rate limits.
- Alt-tabbing to an unmapped browser does not replace the selected running game.
- If the game closes, cancel pending writes and retain the last Twitch category. A replacement must qualify independently. No automatic fallback to Just Chatting unless the user configured a scene rule.
- Pause, blacklist edits, scene changes, process exits and disconnects invalidate pending decisions immediately.
- Pins require no detection delay but still use the single update coordinator and request throttling. A pin is cleared on app restart; pause is persisted. Restart clears pending work and obtains a fresh baseline.

Example: Spotify and Wallpaper Engine are ignored; Game A is running and selected; opening a browser changes nothing. Launching Game B with equal priority and focusing it selects B after the delay. If A has higher user priority, A remains selected until priorities change, A exits or the user pins B.

## 6. Twitch integration and update coordinator

Use broadcaster authorization with `channel:manage:broadcast`. Derive the broadcaster identity from the validated token. Update only `game_id` through Modify Channel Information. Search Categories resolves user mappings; Get Channel Information checks current state; Get Streams supplies the linked channel's live state. [Twitch API reference](https://dev.twitch.tv/docs/api/reference/#modify-channel-information).

Use Twitch's public-client Device Code Grant flow, subject to an actual app-registration/authentication proof in milestone 0. Do not ship a client secret. Handle authorization expiry, cancellation, polling intervals and refresh rotation. Serialize refreshes and persist replacement credentials atomically. [OAuth flows](https://dev.twitch.tv/docs/authentication/getting-tokens-oauth/#device-code-grant-flow).

Validate tokens at startup and hourly, as Twitch requires; on revoked/invalid authorization stop writes and show reconnect. [Token validation](https://dev.twitch.tv/docs/authentication/validate-tokens/).

Coordinator contract:

- One writer and at most one request in flight. Desired state replaces older pending state; never build a queue of stale category changes.
- Poll channel/live state every 30 seconds while armed; treat data older than 45 seconds as stale. Fetch fresh channel/live state before each write.
- On first arm/startup, baseline the existing category. Thereafter, a category differing from the last observed/confirmed value, not explained by our own in-flight write, enters manual hold.
- Before sending, recheck decision generation, game eligibility, scene, pause, account, OBS and live gates. Skip if Twitch already matches.
- Confirm successful changes by reading channel state, with a bounded retry for propagation. Distinguish pending, sent, confirmed and failed in the UI.
- A timeout may mean the update succeeded. Read back before retrying. A differing value during an uncertain write enters hold rather than a write loop.
- Respect rate-limit headers/429 backoff; use bounded retries for transient network/5xx failures. On 401 refresh once and revalidate; invalid authorization/403 requires user action. On an invalid mapping, stop that mapping.
- Drop pending automatic work on stop/disconnect; reconnect takes fresh snapshots and restarts the stability period.

There is a small unavoidable race between reading Twitch and writing: this endpoint provides no atomic compare-and-swap for category edits. Document that manual edits made in that interval can be overwritten once; subsequent detection pauses automation. Do not promise perfect coordination with other bots.

## 7. Implementation architecture

Proposed stack: C# / .NET 10, WPF for Windows UI, xUnit for meaningful behavior tests. Use built-in HTTP, JSON and WebSocket facilities unless a maintained dependency materially reduces protocol work. Pin dependencies at implementation time. WPF is Windows-specific: [Microsoft desktop documentation](https://learn.microsoft.com/en-us/dotnet/desktop/), [.NET 10 WPF](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/whats-new/net100).

```text
Windows observations + OBS observations + saved rules
                         |
                  pure decision engine
                         |
                 update coordinator
                         |
                      Twitch

WPF/tray UI -> commands/configuration -> engine/coordinator
```

Suggested projects:

- `src/TwitchAutoTitler.Core`: immutable observations, rules, deterministic decisions and coordinator contracts.
- `src/TwitchAutoTitler.Infrastructure`: Windows process/window APIs, OBS protocol adapter, Twitch auth/API, credential and configuration stores.
- `src/TwitchAutoTitler.App`: WPF screens, tray, startup and composition.
- `tests/TwitchAutoTitler.Tests`: engine/coordinator tests with fake clock and fake services; adapter fixtures where useful.

Use versioned JSON configuration under LocalAppData with atomic replacement and a recoverable backup. Protect credentials with Windows DPAPI for the current user; exclude credentials from exports and source control. OBS access remains localhost-only for MVP. Logs contain decisions/results and redacted identifiers, never tokens, passwords, full process lists or sensitive window titles. Keep a bounded local history. Enforce one app instance per user to avoid competing writers.

Do not add a web server, database, telemetry, updater, Discord bot or plugin DLL to the MVP. Provide a self-contained Windows x64 package and setup instructions; signing and public distribution are a distinct release gate.

## 8. Milestones and acceptance gates

### M0 — prove integration assumptions

Deliver a short `docs/FEASIBILITY.md` with exact tested Windows/OBS versions and evidence:

- Normal-user process/foreground identification works for at least two actual games; permission-denied behavior is observed or exercised with a fixture.
- OBS authentication, initial snapshot, streaming events and reconnect work. Check explicit target, fullscreen capture, nested sources and Studio Mode. Record supported capture hints and limitations.
- Public-client Twitch sign-in and refresh work without a distributed secret. Validate the correct account/scope.
- In an explicitly authorized test, update a category and read it back. Record original/final state; restore the original only if no intervening external change occurred.
- Record the Discord conclusion as documented research, not a claimed runtime proof.

Gate: process baseline, OBS connection and secret-free Twitch flow proven. Missing credentials can leave auth proof blocked while independent core work proceeds; do not report integration complete. If public-client auth is unavailable, return an explicit architecture decision before adding a backend. If capture hints fail, retain process detection and document the limitation.

### M1 — deterministic engine and preview

Implement provider contracts, saved mappings, blacklist, priorities, pins, scene rules, timers and a preview decision view. No automated Twitch writes yet.

Gate: tests cover two games, background utility, alt-tab, equal priorities, explicit priority, blacklist precedence, ambiguous capture, scene suspension, process exit/restart, unknown category, pin/release and stale observations. All write decisions can be reproduced using fake time.

### M2 — authenticated updates and recovery

Implement OAuth/secure storage, category search, live gates, single writer, readback, manual hold, reconnect and bounded retries.

Gate: integration fixtures cover 401, 403, 429, 5xx, timeout-after-success, refresh rotation, external edits, pause during delay and candidate changes during network calls. No duplicate or stale follow-up writes. Real Twitch category update/readback remains separately labelled if unavailable.

### M3 — usable Windows pilot

Complete the three screens, tray controls, setup guidance, configuration backup/recovery and self-contained packaging.

Gate: manually exercise game A -> game B, alt-tab, ignored utilities, priority override, pin, OBS stop/start, disconnect/reconnect and manual Twitch edit. Confirm category changes while written title stays intact. Confirm Discord can be closed. Demonstrate no writes offline or when only OBS recording is active.

Measure a 60-minute observation run on a recorded test PC; targets are average CPU below 1% and working set below 150 MB, with no growth trend or UI freeze. Record measured results rather than claiming these budgets from unit tests.

### M4 — release readiness

Fresh-machine launch/setup, sleep/resume, expired authorization, configuration migration, uninstall instructions, keyboard navigation, readable scaling, dependency/license checks and a documented support matrix. Decide signing/distribution before calling it a public release. Keep pilot evidence distinct from release readiness.

## 9. Luna handoff and orchestration

The user approved the plan on 15 September 2026. Luna (max reasoning) owns implementation; the root assistant orchestrates and reviews milestones. M1 is accepted as a synthetic/core checkpoint; M0 live integration evidence is still required before M2 writes.

- Builder: Luna with **max** reasoning, as requested by the user.
- Orchestrator: current assistant, responsible for scope, milestone gates, independent review and acceptance evidence.
- Begin with M0, then implement in the listed order. The orchestrator reviews each milestone and sends bounded corrections before accepting it.
- Keep one implementation owner initially. Do not add parallel builders merely to fill slots.
- Each milestone reports changed files, commands/checks, real-vs-simulated evidence, unresolved issues and commit reference. Commit accepted stages; push when a remote has been configured and pushing is authorized.
- A failed gate is not permission to silently replace requirements. Record the blocker and continue only unaffected work.

Suggested initial builder instruction:

> Read docs/PLAN.md and applicable repository instructions. Implement M0 first using the proposed Windows companion architecture. Record supported capabilities and observed evidence in docs/FEASIBILITY.md. Do not assume Discord RPC provides third-party activity reads or OBS settings prove the active captured process. Keep application code minimal. Do not embed secrets or perform live Twitch mutations without the user's test authorization. Report M0 evidence and remaining blockers to the orchestrator before claiming the gate passed.

## 10. Deferred work

Native OBS dock/plugin, a supported Discord provider, automatic game catalogue imports, title templates, Stream Deck controls, dual-PC support and macOS/Linux are separate follow-ups. The first product is successful when it reliably changes mapped game categories during an OBS stream and respects the streamer's exceptions and manual choices.
