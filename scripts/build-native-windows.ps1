# Windows x64, Visual Studio 2022 or newer with Desktop development with C++.
param(
    [string]$BuildDirectory = "$PSScriptRoot/../native/build-msvc",
    [string]$OutputDirectory = "$PSScriptRoot/../native/out/windows",
    [string]$MiniaudioSourceDir = $env:FETCHCONTENT_SOURCE_DIR_MINIAUDIO
)

$ErrorActionPreference = 'Stop'
$source = Join-Path (Split-Path -Parent $PSScriptRoot) 'native/sidfpbridge'
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (!(Test-Path -LiteralPath $vswhere)) { throw 'Install Visual Studio with Desktop development with C++.' }
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -format json | ConvertFrom-Json
if (!$vs) { throw 'No Visual Studio installation with the x64 C++ tools found.' }
$cmake = Join-Path $vs.installationPath 'Common7/IDE/CommonExtensions/Microsoft/CMake/CMake/bin/cmake.exe'
if (!(Test-Path -LiteralPath $cmake)) { $cmake = 'cmake' }

# VS 2026 reports the major version instead of the release year in
# productLineVersion. Use the actual generator name advertised by CMake.
$major = $vs.installationVersion.Split('.')[0]
$capabilities = & $cmake -E capabilities | ConvertFrom-Json
$generator = $capabilities.generators.name | Where-Object { $_ -like "Visual Studio $major *" } | Select-Object -First 1
if (!$generator) { throw "This CMake cannot generate projects for Visual Studio $major." }

$werror = if ($env:SIDFP_WERROR) { $env:SIDFP_WERROR } else { 'OFF' }
if ($MiniaudioSourceDir) { $MiniaudioSourceDir = (Resolve-Path -LiteralPath $MiniaudioSourceDir).Path }
& $cmake -S $source -B $BuildDirectory -G $generator -A x64 `
    "-DCMAKE_GENERATOR_INSTANCE=$($vs.installationPath)" "-DSIDFP_WERROR=$werror" `
    "-DFETCHCONTENT_SOURCE_DIR_MINIAUDIO=$MiniaudioSourceDir"
if ($LASTEXITCODE) { throw 'Audio device configuration failed.' }
& $cmake --build $BuildDirectory --config Release --target sidfpbridge
if ($LASTEXITCODE) { throw 'Audio device build failed.' }

# Verify the same C exports as check-bridge-exports.sh and a static MSVC runtime.
$dll = Join-Path $BuildDirectory 'Release/sidfpbridge.dll'
$tools = Get-Content -LiteralPath (Join-Path $vs.installationPath 'VC/Auxiliary/Build/Microsoft.VCToolsVersion.default.txt') -TotalCount 1
$dumpbin = Join-Path $vs.installationPath "VC/Tools/MSVC/$tools/bin/Hostx64/x64/dumpbin.exe"
$table = & $dumpbin /nologo /exports /dependents $dll
if ($LASTEXITCODE) { throw 'Could not inspect the audio device DLL.' }
$expected = @(Get-Content (Join-Path $source 'include/sidfp_audio.h') | ForEach-Object {
    if ($_ -cmatch '^SIDFP_API\s+.+\s+(sidfp_[a-z0-9_]+)\(') { $Matches[1] }
})
$actual = @($table | ForEach-Object {
    if ($_ -match '^\s+\d+\s+[a-f0-9]+\s+[a-f0-9]{8}\s+(\S+)') { $Matches[1] }
})
if (!$expected.Count -or !$actual.Count -or (Compare-Object $expected $actual -CaseSensitive)) {
    throw "Audio exports differ from sidfp_audio.h. Found $actual"
}
if ($table -match '^\s*(msvcp|msvcr|vcruntime|concrt|ucrtbase|api-ms-win-crt)\S*\.dll\s*$') {
    throw 'The audio device DLL must link the MSVC runtime statically.'
}

New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
Copy-Item -LiteralPath $dll -Destination $OutputDirectory -Force
Write-Host "Verified $($actual.Count) exports and static runtime. Audio device in $OutputDirectory"
