param([string]$PluginsDirectory = "$env:ProgramData/obs-studio/plugins")
$ErrorActionPreference = 'Stop'
if (Get-Process obs64 -ErrorAction SilentlyContinue) { throw 'Close OBS before installing or updating the plugin.' }
$source = Join-Path $PSScriptRoot 'twitchautotitler'
if (!(Test-Path "$source/bin/64bit/twitchautotitler.dll") -or !(Test-Path "$source/bin/64bit/titler-engine.dll")) {
    throw 'Run install.ps1 from the extracted release package.'
}
$manifest = Join-Path $PSScriptRoot 'SHA256SUMS.txt'
foreach ($line in Get-Content -LiteralPath $manifest) {
    if ($line -notmatch '^([a-f0-9]{64})  (twitchautotitler/bin/64bit/[a-z-]+\.dll|twitchautotitler/data/client-id\.txt)$') { throw 'Invalid package checksum manifest.' }
    if ((Get-FileHash (Join-Path $PSScriptRoot $Matches[2]) -Algorithm SHA256).Hash -ne $Matches[1]) {
        throw "Package checksum mismatch: $($Matches[2])"
    }
}
$destination = Join-Path ([IO.Path]::GetFullPath($PluginsDirectory)) 'twitchautotitler'
New-Item -ItemType Directory -Force "$destination/bin/64bit", "$destination/data" | Out-Null
$names = @('twitchautotitler.dll', 'titler-engine.dll')
$existed = @{}
foreach ($name in $names) {
    $target = Join-Path $destination "bin/64bit/$name"
    $existed[$target] = Test-Path -LiteralPath $target
    if ($existed[$target]) { Copy-Item -LiteralPath $target -Destination "$target.previous" -Force }
    Copy-Item -LiteralPath (Join-Path $source "bin/64bit/$name") -Destination "$target.new" -Force
}
$changed = [Collections.Generic.List[string]]::new()
try {
    foreach ($name in $names) {
        $target = Join-Path $destination "bin/64bit/$name"
        Move-Item -LiteralPath "$target.new" -Destination $target -Force
        $changed.Add($target)
    }
} catch {
    foreach ($target in $changed) {
        if ($existed[$target]) { Copy-Item -LiteralPath "$target.previous" -Destination $target -Force }
        else { Remove-Item -LiteralPath $target }
    }
    throw
}
Copy-Item -LiteralPath "$source/data/version.txt" -Destination "$destination/data/version.txt" -Force
$clientIdSource = Join-Path $source 'data/client-id.txt'
$clientIdDestination = Join-Path $destination 'data/client-id.txt'
if (Test-Path -LiteralPath $clientIdSource) { Copy-Item -LiteralPath $clientIdSource -Destination $clientIdDestination -Force }
elseif (Test-Path -LiteralPath $clientIdDestination) { Remove-Item -LiteralPath $clientIdDestination -Force }
Write-Host "Installed in $destination. Open OBS and choose Docks > TwitchAutoTitler."
