param([string]$ObsDirectory = 'C:/Program Files/obs-studio')
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/environment.ps1"
$build = Join-Path $projectRoot 'build/native'
$imports = Join-Path $projectRoot 'build/imports'
New-Item -ItemType Directory -Force $build,$imports | Out-Null
foreach ($name in @('obs', 'obs-frontend-api')) {
    $dll = Join-Path $ObsDirectory "bin/64bit/$name.dll"
    if (!(Test-Path -LiteralPath $dll)) { throw "OBS library is missing: $dll" }
    $exports = & dumpbin /nologo /exports $dll
    if ($LASTEXITCODE) { throw 'Could not read OBS exports.' }
    $names = foreach ($line in $exports) { if ($line -match '^\s+\d+\s+[0-9A-F]+\s+[0-9A-F]+\s+(\S+)') { $Matches[1] } }
    if (!$names) { throw "No exports in $dll" }
    @("LIBRARY $name.dll", 'EXPORTS') + $names | Set-Content "$imports/$name.def" -Encoding ascii
    & lib /nologo /machine:x64 "/def:$imports/$name.def" "/out:$imports/$name.lib"
    if ($LASTEXITCODE) { throw 'Import library generation failed.' }
}
& cmake -S $projectRoot -B $build -G Ninja '-DCMAKE_BUILD_TYPE=Release' '-DCMAKE_CXX_COMPILER=cl' '-DCMAKE_EXE_LINKER_FLAGS=/MANIFEST:NO' '-DCMAKE_MODULE_LINKER_FLAGS=/MANIFEST:NO' "-DCMAKE_PREFIX_PATH=$deps/qt" "-DOBS_SOURCE_DIR=$deps/obs/obs-studio-31.1.1" "-DOBS_IMPORT_DIR=$imports"
if ($LASTEXITCODE) { throw 'CMake configuration failed.' }
& cmake --build $build --parallel 4
if ($LASTEXITCODE) { throw 'Native build failed.' }
