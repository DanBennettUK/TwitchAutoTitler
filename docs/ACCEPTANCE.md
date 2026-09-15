# Acceptance record

The approved specification is [PLAN.md](PLAN.md). This file records orchestrator review, not a substitute for the milestone gates.

## Current status

- M0: partial evidence accepted. SDK 10.0.401; Windows build 26100 x64; OBS 32.2.1 installed but not running. Two-game, OBS and Twitch live checks remain pending.
- M1–M4: not accepted.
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
