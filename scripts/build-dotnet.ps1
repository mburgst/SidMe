param(
    # Delete the projects' bin/ and obj/ and rebuild everything. Rarely needed: only
    # for sources whose timestamps went backwards, for example files copied out of
    # an archive, where an incremental build can keep a stale DLL.
    [switch]$Clean,

    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

# Directory.Build.targets copies the audio library from here beside every executable.
if (-not (Test-Path (Join-Path $root 'native/out/windows/sidfpbridge.dll'))) {
    throw "Missing miniaudio device library. Run ./scripts/build-native-windows.ps1 first."
}

if ($Clean) {
    foreach ($project in 'src/SidMe.Core', 'src/SidMe.Tui', 'src/SidMe.Gui', 'tests/SidMe.Checks') {
        Remove-Item (Join-Path $root "$project/bin"), (Join-Path $root "$project/obj") -Recurse -Force -ErrorAction SilentlyContinue
    }
}

dotnet build (Join-Path $root 'SidMe.slnx') -c $Configuration
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE."
}

Write-Host ""
Write-Host "Terminal UI : $root/src/SidMe.Tui/bin/$Configuration/net10.0/SidMe.Tui.exe"
Write-Host "GUI         : $root/src/SidMe.Gui/bin/$Configuration/net10.0/SidMe.Gui.exe"
