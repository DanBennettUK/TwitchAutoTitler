param([string]$DotNet = 'dotnet', [string]$ObsDirectory = 'C:/Program Files/obs-studio',
    [string]$TwitchClientId = $env:TWITCH_AUTO_TITLER_CLIENT_ID)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/environment.ps1"
if (!(Get-Command $DotNet -ErrorAction SilentlyContinue)) { throw 'Install .NET SDK 10.0.401 or pass -DotNet with its executable path.' }
$repoRoot = Split-Path $projectRoot -Parent
& $DotNet test "$repoRoot/tests/TwitchAutoTitler.Tests/TwitchAutoTitler.Tests.csproj" -c Release -p:PublishAot=false
if ($LASTEXITCODE) { throw 'Shared regression tests failed.' }
& $DotNet test "$projectRoot/tests/TwitchAutoTitler.Tests/TwitchAutoTitler.Tests.csproj" -c Release -p:PublishAot=false
if ($LASTEXITCODE) { throw 'Plugin regression tests failed.' }
& $DotNet publish "$projectRoot/src/TwitchAutoTitler.Bridge/TwitchAutoTitler.Bridge.csproj" -c Release -r win-x64 -o "$projectRoot/build/engine" -p:IlcUseEnvironmentalTools=true
if ($LASTEXITCODE) { throw 'Native engine compilation failed.' }
& "$PSScriptRoot/build-native.ps1" -ObsDirectory $ObsDirectory
$env:QT_QPA_PLATFORM = 'windows'
$env:QT_PLUGIN_PATH = "$deps/qt/plugins"
$smokePath = Join-Path $projectRoot ("build/smoke-" + [guid]::NewGuid().ToString('N'))
try {
    & "$projectRoot/build/native/dock-smoke.exe" "$projectRoot/build/engine/titler-engine.dll" $smokePath
    if ($LASTEXITCODE) { throw 'Native dock smoke failed.' }
}
finally {
    if (Test-Path -LiteralPath $smokePath) { Remove-Item -LiteralPath $smokePath -Recurse -Force }
}
& "$PSScriptRoot/package.ps1" -TwitchClientId $TwitchClientId
