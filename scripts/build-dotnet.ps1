param(
    # Delete bin/ and obj/ and rebuild everything. Rarely needed in a git checkout;
    # the default incremental build takes seconds instead of a minute or more.
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'
# $ErrorActionPreference does not apply to native commands, so a failing dotnet
# call would otherwise be reported as a successful build.
$PSNativeCommandUseErrorActionPreference = $true

function Invoke-Checked([string]$what) {
    if ($LASTEXITCODE -ne 0) {
        throw "$what failed with exit code $LASTEXITCODE."
    }
}

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src/SidFpNet10Player/SidFpNet10Player.csproj'
$configuration = 'Debug'
$framework = 'net10.0'
$outputDir = Join-Path $root "src/SidFpNet10Player/bin/$configuration/$framework"
$outputNative = Join-Path $outputDir 'native'
$nativeBuild = Join-Path $root 'native/build-ucrt64'

Write-Host "Project : $project"
Write-Host "Output  : $outputDir"

if ($Clean) {
    # For sources whose timestamps went backwards, for example files copied out
    # of an archive, where an incremental build can keep a stale DLL.
    Remove-Item (Join-Path $root 'src/SidFpNet10Player/bin') -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $root 'src/SidFpNet10Player/obj') -Recurse -Force -ErrorAction SilentlyContinue
}

dotnet restore $project
Invoke-Checked 'dotnet restore'

$buildArgs = @('build', $project, '-c', $configuration, '--framework', $framework, '--no-restore')
if ($Clean) {
    $buildArgs += @('--no-incremental', '/p:UseSharedCompilation=false')
}
& dotnet @buildArgs
Invoke-Checked 'dotnet build'

# Then copy the current native bridge and runtime DLLs, preventing managed/native export drift.
# The bridge is looked up first. A missing one used to be only a warning, issued
# after the folder holding a working copy had been wiped, and the script still
# reported "Build complete." with exit code 0.
$bridge = @('libsidfpbridge.dll', 'sidfpbridge.dll') |
    ForEach-Object { Join-Path $nativeBuild $_ } |
    Where-Object { Test-Path $_ -PathType Leaf } |
    Select-Object -First 1
if (-not $bridge) {
    throw "Native bridge DLL was not found in $nativeBuild. Run ./scripts/build-native-msys2.sh from MSYS2 UCRT64 first."
}

# The folder starts empty, as it did when the script wiped bin/ every time: the
# checks below then prove the DLLs came from this run, not from an earlier one.
Remove-Item $outputNative -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $outputNative | Out-Null

$bridgeOut = Join-Path $outputNative 'sidfpbridge.dll'
Copy-Item $bridge $bridgeOut -Force
Write-Host "Copied native bridge: $bridge -> $bridgeOut"

# Override with $env:SIDFP_UCRT64_BIN when MSYS2 is not at the default location.
$ucrtBin = if ($env:SIDFP_UCRT64_BIN) { $env:SIDFP_UCRT64_BIN } else { 'C:\msys64\ucrt64\bin' }
if (-not (Test-Path $ucrtBin -PathType Container)) {
    # A warning here used to leave an output tree that looked built but could not
    # load libsidplayfp at runtime, so fail instead.
    throw "UCRT64 bin folder not found: $ucrtBin`nSet `$env:SIDFP_UCRT64_BIN to your MSYS2 ucrt64\bin folder."
}

foreach ($pattern in @('libsidplayfp*.dll', 'libresidfp*.dll', 'libstdc++-6.dll', 'libgcc_s_seh-1.dll', 'libwinpthread-1.dll')) {
    Get-ChildItem -Path $ucrtBin -Filter $pattern -ErrorAction SilentlyContinue | ForEach-Object {
        Copy-Item $_.FullName $outputNative -Force
    }
}

foreach ($required in @('libsidplayfp', 'libresidfp')) {
    if (-not (Get-ChildItem -Path $outputNative -Filter "$required*.dll" -ErrorAction SilentlyContinue)) {
        throw "$required DLL was not found in $ucrtBin. Run ./scripts/bootstrap-libsidplayfp-msys2.sh from MSYS2 UCRT64 first."
    }
}

$managedDll = Join-Path $outputDir 'SidFpNet10Player.dll'
$appExe = Join-Path $outputDir 'SidFpNet10Player.exe'

Write-Host ""
Write-Host "Managed DLL : $managedDll"
if (Test-Path $managedDll) {
    Write-Host ("DLL time    : " + (Get-Item $managedDll).LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss'))
}

if (Test-Path $appExe) {
    Write-Host "App host    : $appExe"
    Write-Host "Note        : the .exe is only the .NET apphost. Its timestamp may stay older; the real app code is in SidFpNet10Player.dll."
}

Write-Host "Native DLLs : $outputNative"
Write-Host "Build complete."
