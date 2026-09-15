# Acceptance record

The approved specification is [PLAN.md](PLAN.md). This file records orchestrator review, not a substitute for the milestone gates.

## Current status

- M0: partial evidence accepted. SDK 10.0.401; Windows build 26100 x64; OBS 32.2.1 installed but not running. Two-game, OBS and Twitch live checks remain pending.
- M1: accepted as a deterministic core and synthetic preview checkpoint. No live provider writes are included.
- M2: safe Twitch client foundation reviewed, but the milestone is not accepted. No live authentication, read, or write was performed; coordinator/application integration, secure DPAPI storage, live gates, readback and retry behavior remain pending.
- M3–M4: not accepted.
- Twitch developer application and user sign-in: pending.
- Live Twitch mutation: not performed.
- Remote repository: not configured; commits are local.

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
