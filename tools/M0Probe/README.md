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
