# M0Probe

This is a deliberately small, read-only feasibility probe for Windows process and foreground-window identification. It does not enumerate or print a process list, window titles, command lines, memory, or credentials.

Run from the repository root with the workspace SDK:

```powershell
$env:DOTNET_CLI_HOME = (Join-Path (Get-Location) '.tools\cli-home')
$env:NUGET_PACKAGES = (Join-Path (Get-Location) '.tools\nuget')
& '.tools\dotnet\dotnet.exe' run --project tools\M0Probe\M0Probe.csproj -- processes
```

Supply known executable names when two actual games are running. The output reports only each requested name, instance count, whether executable identity access succeeded, and whether a start time was available:

```powershell
& '.tools\dotnet\dotnet.exe' run --project tools\M0Probe\M0Probe.csproj -- processes --process game-a --process game-b
```

The protected-process fixture checks PID 4 and `lsass` when present. An access-denied result is expected evidence that the normal-user path handles restricted processes without failing the whole sample.

## OBS read-only snapshot

The `obs` command uses the built-in .NET `ClientWebSocket` implementation. It performs the OBS WebSocket 5 Hello/Identify handshake, then requests `GetVersion`, `GetStreamStatus`, `GetCurrentProgramScene` and `GetStudioModeEnabled`. It closes the socket after the snapshot and never sends an OBS mutation request.

The endpoint and password may be supplied explicitly as arguments or environment variables. Passwords, endpoint URLs, scene names, request IDs and protocol error text are never printed:

```powershell
$env:OBS_WEBSOCKET_URL = 'ws://127.0.0.1:4455'
$env:OBS_WEBSOCKET_PASSWORD = '<approved-local-test-password>'
& '.tools\dotnet\dotnet.exe' run --project tools\M0Probe\M0Probe.csproj -- obs --attempts 2
```

`--attempts` is bounded to three attempts and exercises a reconnect retry only for transient connection or timeout outcomes. `unavailable`, `auth-required`, `auth-failed`, `timeout` and protocol outcomes are reported as redacted status values. The probe does not start OBS, alter OBS settings, read a saved password or perform Twitch requests.
