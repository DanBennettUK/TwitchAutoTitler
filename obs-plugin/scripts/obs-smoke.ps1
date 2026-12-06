param([string]$ObsDirectory = 'C:/Program Files/obs-studio')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$portable = Join-Path $root 'build/obs-smoke'
if (Test-Path "$portable/config/obs-studio/plugin_config/twitchautotitler/twitch.tokens.bin") {
    throw 'Smoke profile contains credentials; use a fresh test directory.'
}
New-Item -ItemType Directory -Force "$portable/bin", "$portable/data", "$portable/obs-plugins/64bit", "$portable/config/obs-studio" | Out-Null
Copy-Item "$ObsDirectory/bin/64bit" "$portable/bin" -Recurse -Force
Copy-Item "$ObsDirectory/data/obs-studio" "$portable/data" -Recurse -Force
Copy-Item "$ObsDirectory/data/libobs" "$portable/data" -Recurse -Force
foreach ($name in @('obs-outputs', 'obs-x264', 'obs-ffmpeg', 'obs-transitions', 'image-source', 'rtmp-services', 'win-capture')) {
    Copy-Item "$ObsDirectory/obs-plugins/64bit/$name.dll" "$portable/obs-plugins/64bit" -Force
    if (Test-Path "$ObsDirectory/data/obs-plugins/$name") {
        New-Item -ItemType Directory -Force "$portable/data/obs-plugins" | Out-Null
        Copy-Item "$ObsDirectory/data/obs-plugins/$name" "$portable/data/obs-plugins" -Recurse -Force
    }
}
Copy-Item "$root/build/native/twitchautotitler.dll", "$root/build/native/obs-smoke-driver.dll", "$root/build/engine/titler-engine.dll" "$portable/obs-plugins/64bit" -Force
Set-Content "$portable/config/obs-studio/user.ini" "[General]`nFirstRun=true`n[BasicWindow]`nWarnBeforeStartingStream=true`n" -Encoding utf8
Set-Content "$portable/config/obs-studio/global.ini" "[General]`nLastVersion=537001985`n" -Encoding utf8
Set-Content "$portable/portable_mode.txt" ''
$env:TITLER_TEST_OUTPUT = "$portable/results"
$env:QT_QPA_PLATFORM = 'windows'
$env:QT_PLUGIN_PATH = "$portable/bin/64bit"
$process = Start-Process -FilePath "$portable/bin/64bit/obs64.exe" -WorkingDirectory "$portable/bin/64bit" -ArgumentList '--portable','--multi','--disable-updater','--disable-missing-files-check' -WindowStyle Hidden -PassThru
Write-Host "Isolated OBS process: $($process.Id)"
if (!$process.WaitForExit(45000)) { throw "Isolated OBS did not close in 45 seconds. Inspect process $($process.Id) and the smoke logs." }
if (!(Test-Path "$portable/results/obs-smoke.json")) { throw 'OBS did not produce the smoke report.' }
$report = Get-Content "$portable/results/obs-smoke.json" -Raw | ConvertFrom-Json
if (!$report.dockFound -or $report.streaming) { throw 'OBS dock smoke failed.' }
if ($process.ExitCode -ne 0) { throw "OBS exited with code $($process.ExitCode)." }
Write-Host "OBS $($report.obsVersion): dock loaded, no streaming, clean shutdown."
