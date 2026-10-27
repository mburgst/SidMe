param(
    [string]$Runtime = "win-x64",

    [ValidateSet("zip", "7z")]
    [string]$Archive = "zip",

    [switch]$SelfContained,

    [switch]$SingleFile,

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
$project = Join-Path $root "src/SidFpNet10Player/SidFpNet10Player.csproj"
$configuration = "Release"

$publishRoot = Join-Path $root "artifacts/publish"
$releaseRoot = Join-Path $root "artifacts/release"
$stageRoot = Join-Path $root "artifacts/package"

$publishDir = Join-Path $publishRoot "SidFpNet10Player-$Runtime"
$timestamp = Get-Date -Format "yyyyMMdd-HHmmss"
$packageName = "SidFpNet10Player-$Runtime-Release-$timestamp"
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

function Copy-IfExists([string]$path, [string]$destination) {
    if (Test-Path $path) {
        Copy-Item $path $destination -Force
    }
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

function Copy-WindowsNativeDependencies([string]$nativeOut) {
    $nativeBuild = Join-Path $root "native/build-ucrt64"

    $bridgeA = Join-Path $nativeBuild "libsidfpbridge.dll"
    $bridgeB = Join-Path $nativeBuild "sidfpbridge.dll"

    if (Test-Path $bridgeA -PathType Leaf) {
        Copy-Item $bridgeA (Join-Path $nativeOut "sidfpbridge.dll") -Force
    } elseif (Test-Path $bridgeB -PathType Leaf) {
        Copy-Item $bridgeB (Join-Path $nativeOut "sidfpbridge.dll") -Force
    } else {
        throw "Native bridge DLL was not found in $nativeBuild. Build it first from MSYS2 UCRT64: ./scripts/build-native-msys2.sh"
    }

    # The same override build-dotnet.ps1 honours, so both copy the libraries the
    # bridge was actually built against.
    $ucrtBin = if ($env:SIDFP_UCRT64_BIN) { $env:SIDFP_UCRT64_BIN } else { 'C:\msys64\ucrt64\bin' }
    if (-not (Test-Path $ucrtBin -PathType Container)) {
        throw "MSYS2 UCRT64 bin folder was not found: $ucrtBin`nSet `$env:SIDFP_UCRT64_BIN to your MSYS2 ucrt64\bin folder."
    }

    foreach ($pattern in @(
        "libsidplayfp*.dll",
        "libresidfp*.dll",
        "libstdc++-6.dll",
        "libgcc_s_seh-1.dll",
        "libwinpthread-1.dll"
    )) {
        Get-ChildItem -Path $ucrtBin -Filter $pattern -ErrorAction SilentlyContinue | ForEach-Object {
            Copy-Item $_.FullName $nativeOut -Force
        }
    }

    Assert-FileExists (Join-Path $nativeOut "sidfpbridge.dll") "sidfpbridge.dll was not copied."

    # The same requirement build-dotnet.ps1 enforces. The checks below can pass
    # without these on a machine whose PATH reaches the MSYS2 bin folder, and the
    # package would then fail everywhere else.
    foreach ($required in @('libsidplayfp', 'libresidfp')) {
        if (-not (Get-ChildItem -Path $nativeOut -Filter "$required*.dll" -ErrorAction SilentlyContinue)) {
            throw "$required DLL was not found in $ucrtBin. Run ./scripts/bootstrap-libsidplayfp-msys2.sh from MSYS2 UCRT64 first."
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

if (-not (Test-Path $project -PathType Leaf)) {
    throw "Project file not found: $project"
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
    "publish",
    $project,
    "-c", $configuration,
    "-r", $Runtime,
    $(if ($SelfContained) { "--self-contained" } else { "--no-self-contained" }),
    "-o", $publishDir,
    "/p:DebugType=None",
    "/p:DebugSymbols=false"
)

if ($SingleFile) {
    $publishArgs += "/p:PublishSingleFile=true"

    # Compression in a single-file bundle is only supported for a self-contained
    # publish; asking for it otherwise is a hard SDK error (NETSDK1176).
    if ($SelfContained) {
        $publishArgs += @(
            "/p:IncludeNativeLibrariesForSelfExtract=true",
            "/p:EnableCompressionInSingleFile=true"
        )
    }
}

Write-Host "Publishing managed app..."
Write-Host "dotnet $($publishArgs -join ' ')"
& dotnet @publishArgs
Invoke-Checked 'dotnet publish'

Assert-FileExists (Join-Path $publishDir "SidFpNet10Player.exe") "The publish produced no application host."

$nativeOut = Join-Path $publishDir "native"
New-Item -ItemType Directory -Force $nativeOut | Out-Null
Copy-WindowsNativeDependencies $nativeOut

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
SidFpNet10Player $Runtime Release
=================================

Run:
  SidFpNet10Player.exe

Requirements:
  $(if ($SelfContained) { "None. This package carries its own .NET runtime." } else { "The .NET 10 runtime must be installed: https://dotnet.microsoft.com/download/dotnet/10.0`n  Rebuild with -SelfContained for a package that needs no installed runtime." })

ROMs:
  Create a roms/ folder next to the executable and put the C64 ROMs in it:
    kernal-901227-03.bin  (8192 bytes)
    basic-901226-01.bin   (8192 bytes)
    chargen-901225-01.bin (4096 bytes)
  They are not included here. Do not redistribute ROMs unless you have the rights.

HVSC:
  Configure the HVSC root in the app with H.
  Your local default can be C:\C64\C64Music on Windows.

Native libraries:
  The native/ folder contains sidfpbridge plus libsidplayfp/libresidfp runtime libraries.
  Keep it beside the executable.
"@

Set-Content -Path (Join-Path $publishDir "README_RELEASE.txt") -Value $releaseNotes -Encoding UTF8

# Prove the shipped bridge and the managed build still agree before packaging.
# This is exactly the failure the ABI handshake turns into a startup abort.
$checks = Join-Path $root "tests/SidFpNet10Player.Checks/SidFpNet10Player.Checks.csproj"
if (Test-Path $checks -PathType Leaf) {
    Write-Host "Running interop checks against the release bridge..."

    & dotnet build $checks -c $configuration
    Invoke-Checked 'dotnet build (checks)'

    # Point the runner at the bridge and ROMs that are actually being shipped, not
    # at whatever a previous build left lying around. The old folder goes first:
    # Copy-Item into an existing folder nests the copy inside it, so a second
    # release run tested the first run's bridge from native\ and shipped the new
    # one untested.
    $checksOut = Join-Path $root "tests/SidFpNet10Player.Checks/bin/$configuration/net10.0"
    $checksNative = Join-Path $checksOut "native"
    if (Test-Path $checksNative) {
        Remove-Item $checksNative -Recurse -Force
    }
    Copy-Item $nativeOut $checksNative -Recurse -Force
    $checksRoms = Join-Path $checksOut "roms"
    if (-not (Test-Path $checksRoms)) {
        $sourceRoms = Join-Path $root "src/SidFpNet10Player/roms"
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
