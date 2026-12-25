param(
    [string]$Runtime = "win-x64",

    [ValidateSet("zip", "7z")]
    [string]$Archive = "zip",

    # The C64 ROMs are copied to the build output by the csproj, which is what makes
    # local runs work. A release archive is a redistributable, and the ROMs are
    # Commodore's, so they are stripped from it unless this is passed explicitly.
    [switch]$IncludeRoms,

    [switch]$NoClean
)

$ErrorActionPreference = "Stop"
# $ErrorActionPreference does not apply to native commands: a failing dotnet
# publish used to leave the script happily packaging an archive with no
# executable in it and exiting 0.
$PSNativeCommandUseErrorActionPreference = $true

function Invoke-Checked([string]$what) {
    if ($LASTEXITCODE -ne 0) {
        throw "$what failed with exit code $LASTEXITCODE."
    }
}

$root = Split-Path -Parent $PSScriptRoot
# Both user interfaces, published into one folder: they share the core, the native
# libraries and the ROM folder. Both are machine code (PublishAot) and need no .NET.
$projects = @(
    (Join-Path $root "src/SidMe.Tui/SidMe.Tui.csproj"),
    (Join-Path $root "src/SidMe.Gui/SidMe.Gui.csproj")
)
$configuration = "Release"

$publishRoot = Join-Path $root "artifacts/publish"
$releaseRoot = Join-Path $root "artifacts/release"
$stageRoot = Join-Path $root "artifacts/package"

$publishDir = Join-Path $publishRoot "SidMe-$Runtime"
$timestamp = Get-Date -Format "yyyyMMdd-HHmmss"
# A release is named after its version, anything else after the time.
$packageName = if ($env:VERSION) { "SidMe-$env:VERSION-$Runtime" } else { "SidMe-$Runtime-Release-$timestamp" }
$stageDir = Join-Path $stageRoot $packageName

function Assert-FileExists([string]$path, [string]$message) {
    if (-not (Test-Path $path -PathType Leaf)) {
        throw "$message`nMissing file: $path"
    }
}

function Ensure-CleanDirectory([string]$path) {
    if ((Test-Path $path) -and (-not $NoClean)) {
        Remove-Item $path -Recurse -Force
    }
    New-Item -ItemType Directory -Force $path | Out-Null
}

function Get-7ZipPath {
    $cmd = Get-Command "7z" -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }

    $candidates = @(
        "$env:ProgramFiles\7-Zip\7z.exe",
        "${env:ProgramFiles(x86)}\7-Zip\7z.exe"
    )

    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path $candidate -PathType Leaf)) {
            return $candidate
        }
    }

    return $null
}

# The publish copies native/out/windows, so this looks at what it copied.
function Assert-NativePayload([string]$nativeOut) {
    Assert-FileExists (Join-Path $nativeOut "sidfpbridge.dll") "sidfpbridge.dll was not copied. Build it first from MSYS2 UCRT64: ./scripts/build-native-msys2.sh"

    # The checks below can pass without these on a machine whose PATH reaches the
    # MSYS2 bin folder, and the package would then fail everywhere else.
    foreach ($required in @('libsidplayfp', 'libresidfp', 'libstdc++-6', 'libgcc_s_seh-1', 'libwinpthread-1')) {
        if (-not (Get-ChildItem -Path $nativeOut -Filter "$required*.dll" -ErrorAction SilentlyContinue)) {
            throw "$required DLL is missing from the package. Run ./scripts/build-native-msys2.sh from MSYS2 UCRT64."
        }
    }

    # The managed and native sides share structs passed by raw pointer and the
    # startup handshake rejects a mismatch, so shipping a bridge older than its
    # sources produces an app that aborts on the downloader's machine.
    $bridgeBuilt = (Get-Item (Join-Path $nativeOut "sidfpbridge.dll")).LastWriteTime
    # Every file counts, not a list of extensions: sources, headers, CMakeLists.txt
    # and the linker export lists all change what gets built, and CMakeLists.txt
    # makes each of them a link dependency so a rebuild always clears this.
    # Hidden files (editor swap files and the like) do not count.
    $newestSource = Get-ChildItem (Join-Path $root "native/sidfpbridge") -Recurse -File |
        Where-Object { -not $_.Name.StartsWith('.') } |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1

    if ($newestSource -and $newestSource.LastWriteTime -gt $bridgeBuilt) {
        throw "The native bridge is older than its sources ($($newestSource.Name) changed $($newestSource.LastWriteTime)).`nRebuild it from MSYS2 UCRT64: ./scripts/build-native-msys2.sh"
    }
}

# Packaging for Linux or macOS has to happen on those platforms: the shared
# libraries are a mix of real files and version symlinks that Windows cannot copy
# faithfully, the executable bit has to survive, and the bridge links against the
# local audio stack. Refuse before publishing anything.
if (-not $Runtime.StartsWith("win-")) {
    throw "Runtime '$Runtime' is not packaged from Windows. Run scripts/build-release-unix.sh on the target platform."
}

Ensure-CleanDirectory $publishDir
New-Item -ItemType Directory -Force $releaseRoot | Out-Null
Ensure-CleanDirectory $stageRoot

$publishArgs = @(
    "-c", $configuration,
    "-r", $Runtime,
    "-o", $publishDir,
    "/p:DebugType=None",
    "/p:DebugSymbols=false"
)

# The compiler finds Visual Studio's linker through vswhere, which is not on the PATH.
$env:PATH += ";${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"

foreach ($project in $projects) {
    Write-Host "dotnet publish $project $($publishArgs -join ' ')"
    & dotnet publish $project @publishArgs
    Invoke-Checked 'dotnet publish'
}

foreach ($exe in @("SidMe.Tui.exe", "SidMe.Gui.exe")) {
    Assert-FileExists (Join-Path $publishDir $exe) "The publish produced no application host."
}

# Debug symbols, over 200 MB that only a debugger reads.
Remove-Item (Join-Path $publishDir "*.pdb") -Force

$nativeOut = Join-Path $publishDir "native"
Assert-NativePayload $nativeOut
Copy-Item (Join-Path $root "LICENSE") $publishDir -Force

$romsOut = Join-Path $publishDir "roms"
if (-not $IncludeRoms) {
    if (Test-Path $romsOut) {
        Remove-Item $romsOut -Recurse -Force
        Write-Host "Removed roms/ from the package. Pass -IncludeRoms if you have redistribution rights."
    }
} else {
    Write-Warning "Packaging Commodore ROMs. Make sure you have the right to redistribute them."
}

# Add a small release note next to the executable.
$releaseNotes = @"
SidMe $Runtime Release
=================================

Run:
  SidMe.Gui.exe   the graphical player
  SidMe.Tui.exe   the player for the terminal

Requirements:
  None.

ROMs:
  Create a roms/ folder next to the executable and put the C64 ROMs in it:
    kernal-901227-03.bin  (8192 bytes)
    basic-901226-01.bin   (8192 bytes)
    chargen-901225-01.bin (4096 bytes)
  They are not included here. Do not redistribute ROMs unless you have the rights.

HVSC:
  D in the app downloads the collection or updates it, H chooses the folder of one you have.

Native libraries:
  The native/ folder contains sidfpbridge plus libsidplayfp/libresidfp runtime libraries.
  Keep it beside the executables.

License:
  GPL-2.0-or-later, see LICENSE. Source: https://github.com/mburgst/SidMe
"@

Set-Content -Path (Join-Path $publishDir "README_RELEASE.txt") -Value $releaseNotes -Encoding UTF8

# Prove the shipped bridge and the managed build still agree before packaging.
# This is exactly the failure the ABI handshake turns into a startup abort.
$checks = Join-Path $root "tests/SidMe.Checks/SidMe.Checks.csproj"
if (Test-Path $checks -PathType Leaf) {
    Write-Host "Running interop checks against the release bridge..."

    & dotnet build $checks -c $configuration
    Invoke-Checked 'dotnet build (checks)'

    # Point the runner at the bridge and ROMs that are actually being shipped, not
    # at whatever a previous build left lying around. The old folder goes first:
    # Copy-Item into an existing folder nests the copy inside it, so a second
    # release run tested the first run's bridge from native\ and shipped the new
    # one untested.
    $checksOut = Join-Path $root "tests/SidMe.Checks/bin/$configuration/net10.0"
    $checksNative = Join-Path $checksOut "native"
    if (Test-Path $checksNative) {
        Remove-Item $checksNative -Recurse -Force
    }
    Copy-Item $nativeOut $checksNative -Recurse -Force
    $checksRoms = Join-Path $checksOut "roms"
    if (-not (Test-Path $checksRoms)) {
        $sourceRoms = Join-Path $root "roms"
        if (Test-Path $sourceRoms) {
            Copy-Item $sourceRoms $checksRoms -Recurse -Force
        }
    }

    # The runner needs no ROMs or tune, so any non-zero exit is a failure; 2 means
    # the shipped bridge could not even be loaded. The preference is lifted for
    # this one call so the failure reaches the message below on every PowerShell
    # version, instead of a generic native-command error on 7.3 and later.
    $PSNativeCommandUseErrorActionPreference = $false
    try {
        & dotnet run --project $checks -c $configuration --no-build
        $checksExit = $LASTEXITCODE
    }
    finally {
        $PSNativeCommandUseErrorActionPreference = $true
    }
    if ($checksExit -ne 0) {
        throw "Interop checks failed with exit code $checksExit. The release was not packaged."
    }
}

# The checks run the same code, but not the shipped programs. So let the player
# itself play a tune: it notes it in library.json once the bridge has taken it.
Write-Host "Starting the packaged player..."
$trial = Join-Path ([IO.Path]::GetTempPath()) "sidme-trial-$PID"
New-Item -ItemType Directory -Force $trial | Out-Null
$tune = [byte[]]::new(0x7c + 64)
$fields = @{ 0 = 0x50; 1 = 0x53; 2 = 0x49; 3 = 0x44; 5 = 2; 7 = 0x7c; 8 = 0x10; 10 = 0x10; 12 = 0x10; 13 = 3; 15 = 1; 17 = 1; 0x7c = 0x60; 0x7f = 0x60 }
foreach ($at in $fields.Keys) { $tune[$at] = $fields[$at] }
[IO.File]::WriteAllBytes((Join-Path $trial "trial.sid"), $tune)
$savedConfig = $env:SIDFP_CONFIG_DIR
$env:SIDFP_CONFIG_DIR = $trial
try {
    $player = Start-Process (Join-Path $publishDir "SidMe.Gui.exe") "`"$(Join-Path $trial 'trial.sid')`"" -PassThru
    $played = $false
    for ($i = 0; $i -lt 120 -and -not $played -and -not $player.HasExited; $i++) {
        Start-Sleep -Milliseconds 500
        $played = Test-Path (Join-Path $trial "library.json")
    }
    if (-not $player.HasExited) { $player.Kill(); $player.WaitForExit() }
}
finally {
    $env:SIDFP_CONFIG_DIR = $savedConfig
    Remove-Item $trial -Recurse -Force -ErrorAction SilentlyContinue
}
if (-not $played) { throw "The packaged player did not play a tune. The release was not packaged." }

# Stage with a top-level folder inside the archive.
if (Test-Path $stageDir) {
    Remove-Item $stageDir -Recurse -Force
}
New-Item -ItemType Directory -Force $stageDir | Out-Null
Copy-Item (Join-Path $publishDir "*") $stageDir -Recurse -Force

$archivePath = Join-Path $releaseRoot "$packageName.$Archive"
if (Test-Path $archivePath) {
    Remove-Item $archivePath -Force
}

if ($Archive -eq "zip") {
    Compress-Archive -Path $stageDir -DestinationPath $archivePath -CompressionLevel Optimal
} else {
    $sevenZip = Get-7ZipPath
    if (-not $sevenZip) {
        throw "7-Zip was requested but 7z.exe was not found. Install 7-Zip or use -Archive zip."
    }

    Push-Location $stageRoot
    try {
        & $sevenZip a -t7z $archivePath (Split-Path -Leaf $stageDir) | Write-Host
        Invoke-Checked '7-Zip'
    }
    finally {
        Pop-Location
    }
}

Write-Host ""
Write-Host "Release package created:"
Write-Host "  $archivePath"
Write-Host ""
Write-Host "Publish folder:"
Write-Host "  $publishDir"
