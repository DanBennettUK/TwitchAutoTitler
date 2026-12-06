param(
    [string]$TwitchClientId = $env:TWITCH_AUTO_TITLER_CLIENT_ID,
    [string]$Version = '0.2.0'
)
$ErrorActionPreference = 'Stop'
$TwitchClientId = "$TwitchClientId".Trim()
if ($TwitchClientId.Length -gt 128 -or ($TwitchClientId -and $TwitchClientId -notmatch '^[A-Za-z0-9]+$')) {
    throw 'The publisher Twitch Client ID must contain 1–128 ASCII letters or digits.'
}
$root = Split-Path $PSScriptRoot -Parent
$dist = Join-Path $root 'dist'
$packageName = "TwitchAutoTitler-OBS-$Version-windows-x64"
$package = Join-Path $dist $packageName
$binary = Join-Path $package 'twitchautotitler/bin/64bit'
New-Item -ItemType Directory -Force $binary, "$package/twitchautotitler/data" | Out-Null
Copy-Item "$root/build/native/twitchautotitler.dll", "$root/build/engine/titler-engine.dll" $binary -Force
Copy-Item "$root/README.md", "$root/LICENSE", "$root/THIRD-PARTY-NOTICES.md" $package -Force
Copy-Item "$root/licenses" $package -Recurse -Force
Copy-Item "$root/ACCEPTANCE.md" $package -Force
Set-Content "$package/twitchautotitler/data/version.txt" $Version -Encoding ascii
$clientIdPath = "$package/twitchautotitler/data/client-id.txt"
if ($TwitchClientId) { Set-Content -LiteralPath $clientIdPath -Value $TwitchClientId -Encoding ascii }
elseif (Test-Path -LiteralPath $clientIdPath) { Remove-Item -LiteralPath $clientIdPath -Force }
Copy-Item "$root/scripts/install.ps1" "$package/install.ps1" -Force
$files = @(Get-ChildItem $binary -File | Sort-Object Name)
$manifest = @($files | ForEach-Object { '{0}  twitchautotitler/bin/64bit/{1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.Name })
if (Test-Path -LiteralPath $clientIdPath) {
    $manifest += '{0}  twitchautotitler/data/client-id.txt' -f (Get-FileHash $clientIdPath -Algorithm SHA256).Hash.ToLower()
}
Set-Content "$package/SHA256SUMS.txt" $manifest -Encoding ascii
Compress-Archive -Path "$package/*" -DestinationPath "$dist/$packageName.zip" -Force
Write-Host "Package: $dist/$packageName.zip"
