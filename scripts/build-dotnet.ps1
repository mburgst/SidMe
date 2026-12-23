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

# Directory.Build.targets copies the bridge from here beside every executable.
if (-not (Test-Path (Join-Path $root 'native/out/windows/sidfpbridge.dll'))) {
    throw "No native bridge in native/out/windows. Run ./scripts/build-native-msys2.sh from MSYS2 UCRT64 first."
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
