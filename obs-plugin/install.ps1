param([string]$PluginsDirectory = "$env:ProgramData/obs-studio/plugins")
$ErrorActionPreference = 'Stop'
if (Get-Process obs64 -ErrorAction SilentlyContinue) { throw 'Close OBS before installing or updating the plugin.' }

$packageRoot = $PSScriptRoot
if (!(Test-Path (Join-Path $packageRoot 'twitchautotitler/bin/64bit/twitchautotitler.dll'))) {
    $distDir = Join-Path $PSScriptRoot 'dist'
    $latest = if (Test-Path -LiteralPath $distDir) {
        Get-ChildItem -LiteralPath $distDir -Directory -Filter 'TwitchAutoTitler-OBS-*-windows-x64' |
            Where-Object { Test-Path (Join-Path $_.FullName 'twitchautotitler/bin/64bit/twitchautotitler.dll') } |
            Sort-Object LastWriteTimeUtc -Descending |
            Select-Object -First 1
    }
    if ($latest) { $packageRoot = $latest.FullName }
}

$source = Join-Path $packageRoot 'twitchautotitler'
if (!(Test-Path "$source/bin/64bit/twitchautotitler.dll") -or !(Test-Path "$source/bin/64bit/titler-engine.dll")) {
    throw 'No built plugin files found. Run ./scripts/build.ps1 first, or run install.ps1 from an extracted release zip.'
}

$manifest = Join-Path $packageRoot 'SHA256SUMS.txt'
foreach ($line in Get-Content -LiteralPath $manifest) {
    if ($line -notmatch '^([a-f0-9]{64})  (twitchautotitler/bin/64bit/[a-z-]+\.dll|twitchautotitler/data/client-id\.txt)$') {
        throw 'Invalid package checksum manifest.'
    }
    if ((Get-FileHash (Join-Path $packageRoot $Matches[2]) -Algorithm SHA256).Hash -ne $Matches[1]) {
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
if (Test-Path -LiteralPath $clientIdSource) {
    Copy-Item -LiteralPath $clientIdSource -Destination $clientIdDestination -Force
}
Write-Host "Installed in $destination. Open OBS and choose Docks > TwitchAutoTitler."
