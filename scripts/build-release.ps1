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

function Set-UnixZipHost([string]$zipPath) {
    $bytes = [System.IO.File]::ReadAllBytes($zipPath)
    $patched = 0

    # Central directory header: 0x02014b50, then "version made by" at offset 4..5
    # whose high byte is the host system.
    for ($i = 0; $i -lt $bytes.Length - 5; $i++) {
        if ($bytes[$i] -eq 0x50 -and $bytes[$i + 1] -eq 0x4B -and
            $bytes[$i + 2] -eq 0x01 -and $bytes[$i + 3] -eq 0x02) {
            $bytes[$i + 5] = 3
            $patched++
        }
    }

    if ($patched -eq 0) {
        throw "Could not find any central directory headers in $zipPath."
    }

    [System.IO.File]::WriteAllBytes($zipPath, $bytes)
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

    $ucrtBin = "C:\msys64\ucrt64\bin"
    if (-not (Test-Path $ucrtBin -PathType Container)) {
        throw "MSYS2 UCRT64 bin folder was not found: $ucrtBin"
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

    # The managed and native sides share structs passed by raw pointer and the
    # startup handshake rejects a mismatch, so shipping a bridge older than its
    # sources produces an app that aborts on the downloader's machine.
    $bridgeBuilt = (Get-Item (Join-Path $nativeOut "sidfpbridge.dll")).LastWriteTime
    $newestSource = Get-ChildItem (Join-Path $root "native/sidfpbridge") -Recurse -File |
        Where-Object { $_.Extension -in ".cpp", ".h", ".txt" } |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1

    if ($newestSource -and $newestSource.LastWriteTime -gt $bridgeBuilt) {
        throw "The native bridge is older than its sources ($($newestSource.Name) changed $($newestSource.LastWriteTime)).`nRebuild it from MSYS2 UCRT64: ./scripts/build-native-msys2.sh"
    }
}

function Copy-UnixNativeDependencies([string]$nativeOut, [string]$runtime) {
    $nativeBuild = Join-Path $root "native/build-unix"
    $sidfpPrefix = if ($env:SIDFP_PREFIX) { $env:SIDFP_PREFIX } else { Join-Path $HOME ".local/sidfp" }

    if ($runtime.StartsWith("osx-")) {
        $bridge = Join-Path $nativeBuild "libsidfpbridge.dylib"
        Assert-FileExists $bridge "Native macOS bridge was not found. Build it first on macOS: ./scripts/build-native-unix.sh"
        Copy-Item $bridge $nativeOut -Force

        $libDir = Join-Path $sidfpPrefix "lib"
        if (Test-Path $libDir) {
            Get-ChildItem $libDir -Filter "libsidplayfp*.dylib" -ErrorAction SilentlyContinue | Copy-Item -Destination $nativeOut -Force
            Get-ChildItem $libDir -Filter "libresidfp*.dylib" -ErrorAction SilentlyContinue | Copy-Item -Destination $nativeOut -Force
        }
    } elseif ($runtime.StartsWith("linux-")) {
        $bridge = Join-Path $nativeBuild "libsidfpbridge.so"
        Assert-FileExists $bridge "Native Linux bridge was not found. Build it first on Linux: ./scripts/build-native-unix.sh"
        Copy-Item $bridge $nativeOut -Force

        $libDir = Join-Path $sidfpPrefix "lib"
        if (Test-Path $libDir) {
            Get-ChildItem $libDir -Filter "libsidplayfp*.so*" -ErrorAction SilentlyContinue | Copy-Item -Destination $nativeOut -Force
            Get-ChildItem $libDir -Filter "libresidfp*.so*" -ErrorAction SilentlyContinue | Copy-Item -Destination $nativeOut -Force
        }
    } else {
        throw "Unsupported runtime for Unix native dependency copy: $runtime"
    }
}

if (-not (Test-Path $project -PathType Leaf)) {
    throw "Project file not found: $project"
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

$appHostName = if ($Runtime.StartsWith("win-")) { "SidFpNet10Player.exe" } else { "SidFpNet10Player" }
Assert-FileExists (Join-Path $publishDir $appHostName) "The publish produced no application host."

$nativeOut = Join-Path $publishDir "native"
New-Item -ItemType Directory -Force $nativeOut | Out-Null

if ($Runtime.StartsWith("win-")) {
    Copy-WindowsNativeDependencies $nativeOut
} elseif ($Runtime.StartsWith("linux-") -or $Runtime.StartsWith("osx-")) {
    Copy-UnixNativeDependencies $nativeOut $Runtime
} else {
    throw "Unsupported Runtime '$Runtime'. Use win-x64, linux-x64, osx-x64, osx-arm64, etc."
}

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
  Windows: SidFpNet10Player.exe
  Linux/macOS: ./SidFpNet10Player

Requirements:
  $(if ($SelfContained) { "None. This package carries its own .NET runtime." } else { "The .NET 10 runtime must be installed: https://dotnet.microsoft.com/download/dotnet/10.0`n  Rebuild with -SelfContained for a package that needs no installed runtime." })

ROMs:
  Create a roms/ folder next to the executable and put the C64 ROMs in it:
    kernal-901227-03.bin  (8192 bytes)
    basic-901226-01.bin   (8192 bytes)
    chargen-901225-01.bin (4096 bytes)
  They are not included here. Do not redistribute ROMs unless you have the rights.

Linux/macOS:
  The archive records the executable bit, so no chmod is needed.
  If your extraction tool drops it anyway: chmod +x SidFpNet10Player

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
if ($Runtime.StartsWith("win-")) {
    $checks = Join-Path $root "tests/SidFpNet10Player.Checks/SidFpNet10Player.Checks.csproj"
    if (Test-Path $checks -PathType Leaf) {
        Write-Host "Running interop checks against the release bridge..."

        & dotnet build $checks -c $configuration
        Invoke-Checked 'dotnet build (checks)'

        # Point the runner at the bridge and ROMs that are actually being shipped,
        # not at whatever a previous Debug build left lying around.
        $checksOut = Join-Path $root "tests/SidFpNet10Player.Checks/bin/$configuration/net10.0"
        Copy-Item $nativeOut (Join-Path $checksOut "native") -Recurse -Force
        $checksRoms = Join-Path $checksOut "roms"
        if (-not (Test-Path $checksRoms)) {
            $sourceRoms = Join-Path $root "src/SidFpNet10Player/roms"
            if (Test-Path $sourceRoms) {
                Copy-Item $sourceRoms $checksRoms -Recurse -Force
            }
        }

        # Exit code 2 means the prerequisites are absent, which is not a failure.
        $PSNativeCommandUseErrorActionPreference = $false
        & dotnet run --project $checks -c $configuration --no-build
        $checksExit = $LASTEXITCODE
        $PSNativeCommandUseErrorActionPreference = $true

        if ($checksExit -eq 2) {
            Write-Warning "Interop checks were skipped: no ROMs or no .sid file available."
        } elseif ($checksExit -ne 0) {
            throw "Interop checks failed with exit code $checksExit. The release was not packaged."
        }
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
    if ($Runtime.StartsWith("win-")) {
        Compress-Archive -Path $stageDir -DestinationPath $archivePath -CompressionLevel Optimal
    } else {
        # Compress-Archive cannot record Unix permissions, so a linux/osx package
        # extracts without the executable bit and will not run. Write the zip
        # directly so the app host and the shared libraries keep mode 0755.
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = [System.IO.Compression.ZipFile]::Open($archivePath, [System.IO.Compression.ZipArchiveMode]::Create)
        try {
            $stageParent = Split-Path -Parent $stageDir
            foreach ($file in Get-ChildItem $stageDir -Recurse -File) {
                $relative = $file.FullName.Substring($stageParent.Length + 1).Replace('\', '/')
                $entry = [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                    $zip, $file.FullName, $relative, [System.IO.Compression.CompressionLevel]::Optimal)

                # 0100755 for the app host and anything loadable, 0100644 otherwise.
                $executable = ($file.Name -eq "SidFpNet10Player") -or ($file.Name -like "*.so*") -or ($file.Name -like "*.dylib")
                $mode = if ($executable) { 0x81ED } else { 0x81A4 }
                $entry.ExternalAttributes = $mode -shl 16
            }
        }
        finally {
            $zip.Dispose()
        }
        # .NET stamps "version made by" as Windows, and unzip only honours the
        # Unix mode bits when that host field says Unix. Patch the high byte of
        # each central directory header to 3 (UNIX); verified by extracting on
        # Linux and checking the modes.
        Set-UnixZipHost $archivePath

        Write-Host "Wrote $archivePath with Unix permissions preserved."
    }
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
