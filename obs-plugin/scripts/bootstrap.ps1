$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$deps = Join-Path $root '.deps'
New-Item -ItemType Directory -Force $deps | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
function Fetch($url, $name, $hash = '') {
    $path = Join-Path $deps $name
    if (!(Test-Path -LiteralPath $path)) { Invoke-WebRequest $url -OutFile $path }
    if ($hash -and (Get-FileHash $path -Algorithm SHA256).Hash -ne $hash) { throw "Checksum mismatch: $name" }
    return $path
}
function Unzip($path, $destination) {
    New-Item -ItemType Directory -Force $destination | Out-Null
    [IO.Compression.ZipFile]::ExtractToDirectory($path, $destination, $true)
}
if (!(Test-Path "$deps/vs-manifest.json")) {
    $channel = Invoke-RestMethod https://aka.ms/vs/17/release/channel
    $url = ($channel.channelItems | Where-Object id -eq 'Microsoft.VisualStudio.Manifests.VisualStudio').payloads[0].url
    Fetch $url 'vs-manifest.json' | Out-Null
}
$manifest = Get-Content "$deps/vs-manifest.json" -Raw | ConvertFrom-Json
$ids = @('Microsoft.VC.14.44.17.14.Tools.HostX64.TargetX64.base', 'Microsoft.VC.14.44.17.14.Tools.HostX64.TargetX64.Res.base', 'Microsoft.VC.14.44.17.14.CRT.Headers.base', 'Microsoft.VC.14.44.17.14.CRT.x64.Desktop.base', 'Microsoft.VC.14.44.17.14.CRT.x64.Store.base')
foreach ($id in $ids) {
    $package = $manifest.packages | Where-Object { $_.id -eq $id -and (!$_.language -or $_.language -eq 'en-US') } | Select-Object -First 1
    if (!$package) { throw "Missing compiler package: $id" }
    foreach ($payload in $package.payloads) {
        Write-Host "Preparing $($payload.fileName)"
        $archive = Fetch $payload.url $payload.fileName $payload.sha256
        Unzip $archive "$deps/msvc"
    }
}
foreach ($package in @('microsoft.windows.sdk.cpp', 'microsoft.windows.sdk.cpp.x64')) {
    $version = '10.0.26100.3916'
    $archive = Fetch "https://api.nuget.org/v3-flatcontainer/$package/$version/$package.$version.nupkg" "$package.zip"
    Unzip $archive "$deps/sdk"
}
$qt = Fetch 'https://github.com/obsproject/obs-deps/releases/download/2025-07-11/windows-deps-qt6-2025-07-11-x64.zip' 'qt.zip' '0e76bf0555dd5382838850b748d3dcfab44a1e1058441309ab54e1a65b156d0a'
Unzip $qt "$deps/qt"
$obs = Fetch 'https://github.com/obsproject/obs-studio/archive/refs/tags/31.1.1.zip' 'obs-source.zip' '2c8427c10b55ac6d68008df2e9a3e82f4647aaad18f105e30d4713c2de678ccf'
Unzip $obs "$deps/obs"
$cmake = Fetch 'https://github.com/Kitware/CMake/releases/download/v3.31.8/cmake-3.31.8-windows-x86_64.zip' 'cmake.zip'
Unzip $cmake "$deps/cmake"
$ninja = Fetch 'https://github.com/ninja-build/ninja/releases/download/v1.12.1/ninja-win.zip' 'ninja.zip'
Unzip $ninja "$deps/ninja"
Write-Host 'Local compiler, Windows SDK, Qt and OBS headers are ready.'

