# M0 feasibility record

Status: partial evidence only. The process/foreground foundation has been built and exercised. The two-game, OBS, and Twitch authorization gates remain pending because no games were running, OBS was stopped, and no Twitch public Client ID or authorization was supplied.

Test date: 2026-09-15 (Europe/Amsterdam; UTC timestamps are retained below).

## Evidence categories

- **Observed** means a local command or host inspection produced the result recorded here.
- **Researched** means the result comes from the linked first-party documentation and was not treated as runtime proof.
- **Mocked** is deliberately absent from this record. No fake OBS server, game process, Twitch token, or category response was used to claim feasibility.

## Host and tooling observed

| Item | Observed value |
| --- | --- |
| OS | Windows 11, build 26100 (workspace .NET SDK `--info`) |
| .NET SDK | `10.0.401`, x64, installed under `.tools/dotnet` |
| OBS executable | `C:\Program Files\obs-studio\bin\64bit\obs64.exe` |
| OBS installed version | `32.2.1` (local host inspection) |
| OBS process at probe time | Not running |
| OBS default endpoint | Read-only connection attempted at `ws://127.0.0.1:4455`; unavailable because OBS was stopped |

The probe project is [tools/M0Probe/M0Probe.csproj](../tools/M0Probe/M0Probe.csproj). It targets `net10.0` so the read-only Windows P/Invoke code can compile with the workspace SDK even when the Windows SDK lookup path is restricted. It does not add a package dependency.

## Windows process and foreground probe

### Commands

The probe was restored with the repository-local `NuGet.Config`, then run without a second restore:

```powershell
$env:DOTNET_CLI_HOME = (Join-Path (Get-Location) '.tools\cli-home')
$env:NUGET_PACKAGES = (Join-Path (Get-Location) '.tools\nuget')
& '.tools\dotnet\dotnet.exe' restore tools\M0Probe\M0Probe.csproj --configfile NuGet.Config
& '.tools\dotnet\dotnet.exe' run --project tools\M0Probe\M0Probe.csproj --no-restore -- processes --process pwsh --process dotnet
```

### Observed results

- The project built with zero warnings and errors in the independent root review.
- A sandbox run at `2026-09-15T13:59:17Z` enumerated `279` processes. The non-interactive runner returned `foreground=unavailable`; no title was read or printed.
- The requested non-game fixture checks found one `pwsh` instance and one `dotnet` instance. Both had executable identity access `ok` and a readable start time.
- An approved outside-sandbox run at `2026-09-15T13:59:25Z` resolved the foreground process to `ChatGPT.exe`; executable identity and start time were available. This demonstrates that the same normal-user path works when a desktop foreground window is exposed.
- The protected-process fixture checked PID 4 and `lsass` when present. The summarized access states were `error,access-denied`; the process sample continued and exited cleanly. Access denial is therefore handled as an observation rather than a fatal scan error.

The probe intentionally emits aggregate counts, requested names, and the foreground executable name only. It omits full process lists, command lines, memory, and window titles. It checks executable and start-time access. The production provider now tracks PID-plus-start-time instances in `WindowsProcessObservationProvider`; the two-game live proof remains pending.

### M0 boundary

This is not the required two-game proof. No two actual games were running during the recorded runs, so the acceptance item “normal-user process/foreground identification works for at least two actual games” is **pending**. The next run should keep two mapped games open and pass their executable names with two `--process` arguments while observing a real foreground window.

## OBS feasibility

### Observed

- OBS Studio 32.2.1 is installed at the path above.
- A read-only OBS WebSocket 5 client is implemented in [tools/M0Probe/ObsWebSocketProbe.cs](../tools/M0Probe/ObsWebSocketProbe.cs) and wired to `M0Probe obs`. It uses the built-in .NET `ClientWebSocket`, sends only `Identify` and read-only requests (`GetVersion`, `GetStreamStatus`, `GetCurrentProgramScene`, and `GetStudioModeEnabled`), and closes after the snapshot. It accepts an endpoint/password only through explicit command arguments or `OBS_WEBSOCKET_URL`/`OBS_WEBSOCKET_PASSWORD`; its output omits the URL, password, scene names, request IDs and protocol error text.
- OBS was not running during this turn, so the local WebSocket endpoint could not provide a `Hello` message. The probe was built with zero warnings and errors and run at `2026-09-15T14:26:39Z` using the default endpoint without a password and two bounded attempts:

  ```text
  probe=obs-websocket-read-only
  endpointScope=loopback endpointPort=4455
  attempts=2 passwordProvided=False
  attempt=1 outcome=unavailable
  reconnect=retrying
  reconnectAttempt=2
  attempt=2 outcome=unavailable
  outcome=unavailable
  snapshot=not-available
  ```

  This is an observed stopped-endpoint/unavailable result, not a successful OBS handshake. No OBS password was read from the host, inferred, printed, or stored, and no OBS profile, scene, source, capture target or stream state was changed.
- Consequently there is no runtime evidence yet for authentication, `GetVersion`, scene/program snapshot, streaming state, stream events, reconnect, capture hints, nested scenes, or Studio Mode preview/program separation.
- The bounded reconnect retry path was exercised against the stopped endpoint, but a live disconnect/reconnect remains unproven.

### Researched

OBS documents that OBS bundles obs-websocket from OBS 28 onward in the [OBS Studio and obs-websocket announcement](https://obsproject.com/blog/obs-studio-and-obs-websocket-join-forces). The current [obs-websocket 5.x protocol](https://github.com/obsproject/obs-websocket/blob/master/docs/generated/protocol.md) specifies the Hello/Identify handshake, optional challenge/response authentication, request/response opcodes, event subscriptions, and the read-only requests needed for the first spike (`GetVersion`, scene/program/preview state, `GetStreamStatus`, input and scene-item lists).

The protocol documentation also says that `obsWebSocketVersion` is a feature hint and that the client should verify each desired request through `GetVersion`. It does not establish that a configured Game Capture or Window Capture setting is proof of the process OBS is currently presenting. Fullscreen/display capture and nested source semantics therefore remain runtime checks, as required by the plan.

### M0 boundary

OBS integration is **blocked pending a controlled local session**. To close this gate, start OBS with a disposable or explicitly approved test scene collection, enable its bundled WebSocket server, and run a read-only handshake/snapshot probe. Exercise stream start/stop or an approved fixture for event delivery, reconnect by disconnecting the probe, Studio Mode preview/program state, explicit Game/Window Capture targets, fullscreen/display capture, and nested scenes. Record only aggregate source/capability evidence; do not mutate a Twitch category as part of this OBS check.

## Twitch public-client authentication feasibility

### Observed

- No `TWITCH_CLIENT_ID` or user access token was supplied to the workspace.
- No OAuth device code request, browser authorization, token validation, refresh, or Twitch API request was run.
- No client secret was embedded, searched for, or inspected.
- No Twitch channel/category was read or changed. The requested live category test remains outside this run because the plan requires explicit test authorization and the original category must be captured and safely restorable.

### Researched

Twitch’s [OAuth token guide](https://dev.twitch.tv/docs/authentication/getting-tokens-oauth/) states that the Device Code Grant Flow supports public clients, does not require a client secret, and can refresh without passing a secret. It requires a registered public Client ID and user authorization. The first-release writer scope is `channel:manage:broadcast`.

The [token validation guide](https://dev.twitch.tv/docs/authentication/validate-tokens) requires third-party apps to call `/oauth2/validate` at startup and hourly. The [API reference](https://dev.twitch.tv/docs/api/reference/#modify-channel-information) requires a user access token with `channel:manage:broadcast` for Modify Channel Information; this endpoint is the only planned writer and would send `game_id` only. The [app registration guide](https://dev.twitch.tv/docs/authentication/register-app) describes Client IDs as public application identifiers, while client secrets must remain out of a distributed public client.

### M0 boundary

The public-client architecture is **research-feasible but not runtime-proven**. A valid Client ID and an explicit user authorization session are required to test the device endpoint, account/scope validation, refresh rotation, and the correct-account check. Until those are supplied, the correct status is blocked; a backend or embedded secret is not an acceptable workaround.

## Discord conclusion

The [Discord RPC documentation](https://docs.discord.com/developers/topics/rpc) describes games publishing activity through RPC. It does not establish a supported local subscription for a separate application to read every other game’s activity. Gateway presence events would add a bot, mutual-server, account-linking, and privileged-intent dependency; the [Gateway intent documentation](https://docs.discord.com/developers/events/gateway) is not equivalent to a local RPC feed. This is documented research, not a runtime proof. The MVP baseline remains process/foreground detection and must work with Discord closed.

## Gate summary

| M0 item | Status | Evidence |
| --- | --- | --- |
| Normal-user process enumeration and identity | Partial pass | `M0Probe` built; ordinary and protected fixtures exercised |
| Foreground process identification | Partial pass | Desktop foreground resolved outside sandbox; unavailable in non-interactive runner |
| Two actual games | Pending | No games were running during this record |
| OBS authentication/snapshot/events/reconnect | Blocked | Read-only probe built and stopped-endpoint result observed; no live WebSocket session |
| OBS capture hints/nested/Studio Mode | Pending | Requires controlled OBS fixture |
| Twitch public-client sign-in/refresh/validation | Blocked | No public Client ID or authorization supplied |
| Live category update/readback | Not attempted | Explicit test authorization and safe restore procedure are still required |
| Discord provider | Researched only | Supported local read path not established |

M0 is therefore not accepted. Independent core and preview work may proceed because the plan explicitly allows missing credentials and external integration blockers to leave unaffected work unblocked.
