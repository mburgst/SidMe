#!/usr/bin/env bash
set -euo pipefail

# Build a redistributable package on Linux or macOS.
#
# Packaging for these platforms has to happen ON them: the shared libraries are
# a mix of real files and version symlinks, the executable bit has to survive,
# and the native bridge links against the local audio stack. build-release.ps1
# covers Windows only and points here for the rest.
#
#   ./scripts/build-release-unix.sh [--self-contained] [--include-roms] [--zip]
#
# Environment:
#   SIDFP_PREFIX   where bootstrap-libsidplayfp-unix.sh installed the libraries
#   RUNTIME        RID override, e.g. linux-arm64 or osx-arm64

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PREFIX="${SIDFP_PREFIX:-$HOME/.local/sidfp}"
SELF_CONTAINED=0
INCLUDE_ROMS=0
ARCHIVE=tar

while [ $# -gt 0 ]; do
  case "$1" in
    --self-contained) SELF_CONTAINED=1 ;;
    --include-roms)   INCLUDE_ROMS=1 ;;
    --zip)            ARCHIVE=zip ;;
    -h|--help)        sed -n '3,17p' "$0"; exit 0 ;;
    *) echo "Unknown option: $1" >&2; exit 2 ;;
  esac
  shift
done

case "$(uname -s)" in
  Linux)  DEFAULT_RID="linux-$(uname -m | sed 's/x86_64/x64/; s/aarch64/arm64/')" ; LIB_EXT=so ;;
  Darwin) DEFAULT_RID="osx-$(uname -m | sed 's/x86_64/x64/; s/arm64/arm64/')"     ; LIB_EXT=dylib ;;
  *) echo "This script builds Linux and macOS packages. Use scripts/build-release.ps1 on Windows." >&2; exit 2 ;;
esac
RUNTIME="${RUNTIME:-$DEFAULT_RID}"

BUILD_DIR="$ROOT_DIR/native/build-unix"
BRIDGE="$BUILD_DIR/libsidfpbridge.$LIB_EXT"
if [ ! -f "$BRIDGE" ]; then
  echo "No native bridge at $BRIDGE. Run ./scripts/build-native-unix.sh first." >&2
  exit 1
fi

# The managed and native sides share structs passed by raw pointer, and the
# startup handshake rejects a mismatch, so never ship a bridge older than its
# sources. Every file counts, not a list of extensions: sources, headers,
# CMakeLists.txt and the linker export lists all change what gets built, and
# CMakeLists.txt makes each of them a link dependency so a rebuild always clears
# this. Hidden files (.DS_Store, editor swap files) do not count.
newest_source=$(find "$ROOT_DIR/native/sidfpbridge" -type f ! -name '.*' -newer "$BRIDGE" -print -quit)
if [ -n "$newest_source" ]; then
  echo "The native bridge is older than $newest_source. Run ./scripts/build-native-unix.sh." >&2
  exit 1
fi

STAMP=$(date +%Y%m%d-%H%M%S)
NAME="SidFpNet10Player-$RUNTIME-Release-$STAMP"
PUBLISH_DIR="$ROOT_DIR/artifacts/publish/SidFpNet10Player-$RUNTIME"
STAGE_DIR="$ROOT_DIR/artifacts/package/$NAME"
RELEASE_DIR="$ROOT_DIR/artifacts/release"

rm -rf "$PUBLISH_DIR" "$STAGE_DIR"
mkdir -p "$PUBLISH_DIR" "$STAGE_DIR" "$RELEASE_DIR"

echo "==== publishing $RUNTIME ===="
if [ "$SELF_CONTAINED" = 1 ]; then
  dotnet publish "$ROOT_DIR/src/SidFpNet10Player/SidFpNet10Player.csproj" \
    -c Release -r "$RUNTIME" --self-contained -o "$PUBLISH_DIR" \
    -p:DebugType=None -p:DebugSymbols=false
else
  dotnet publish "$ROOT_DIR/src/SidFpNet10Player/SidFpNet10Player.csproj" \
    -c Release -r "$RUNTIME" --no-self-contained -o "$PUBLISH_DIR" \
    -p:DebugType=None -p:DebugSymbols=false
fi

[ -f "$PUBLISH_DIR/SidFpNet10Player" ] || { echo "The publish produced no application host." >&2; exit 1; }

echo "==== native payload ===="
NATIVE_OUT="$PUBLISH_DIR/native"
mkdir -p "$NATIVE_OUT"
cp "$BRIDGE" "$NATIVE_OUT/"

# Only the library version the development symlinks point at, as real files: a
# package wants no links, and older versions still lying in the prefix must not
# ship, because the managed resolver preloads whichever spelling it meets first.
# shellcheck source=lib/native-libs.sh
. "$ROOT_DIR/scripts/lib/native-libs.sh"
sidfp_copy_library "$PREFIX/lib" libresidfp "$LIB_EXT" "$NATIVE_OUT" files
sidfp_copy_library "$PREFIX/lib" libsidplayfp "$LIB_EXT" "$NATIVE_OUT" files

# The checks below run on this machine, where an absolute RUNPATH in the bridge
# would find the libraries whether or not the package holds them. Only $ORIGIN
# may be there.
if [ "$LIB_EXT" = so ] && command -v readelf >/dev/null 2>&1; then
  runpath="$(readelf -d "$NATIVE_OUT/libsidfpbridge.so" | awk -F'[][]' '/\((RPATH|RUNPATH)\)/ {print $2}')"
  if [ -n "$runpath" ] && [ "$runpath" != '$ORIGIN' ]; then
    echo "The bridge searches $runpath for its libraries, so the package checks would not prove it is self-contained. Rebuild it with ./scripts/build-native-unix.sh." >&2
    exit 1
  fi
fi
# Data files stay 0644; only the app host and the loadable objects are executable.
find "$PUBLISH_DIR" -type f -exec chmod 0644 {} +
chmod 0755 "$NATIVE_OUT"/* "$PUBLISH_DIR/SidFpNet10Player"
ls -1 "$NATIVE_OUT"

if [ "$INCLUDE_ROMS" = 0 ]; then
  rm -rf "$PUBLISH_DIR/roms"
  echo "Removed roms/ from the package. Pass --include-roms if you have redistribution rights."
else
  echo "WARNING: packaging Commodore ROMs. Make sure you may redistribute them." >&2
fi

cat > "$PUBLISH_DIR/README_RELEASE.txt" <<NOTES
SidFpNet10Player $RUNTIME Release
=================================

Run:
  ./SidFpNet10Player

Requirements:
$(if [ "$SELF_CONTAINED" = 1 ]; then
    echo "  None. This package carries its own .NET runtime."
  else
    echo "  The .NET 10 runtime must be installed:"
    echo "    https://dotnet.microsoft.com/download/dotnet/10.0"
    echo "  Rebuild with --self-contained for a package that needs no installed runtime."
  fi)

ROMs:
  Create a roms/ folder next to the executable and put the C64 ROMs in it:
    kernal-901227-03.bin  (8192 bytes)
    basic-901226-01.bin   (8192 bytes)
    chargen-901225-01.bin (4096 bytes)
  They are not included here. Do not redistribute ROMs unless you have the rights.

Native libraries:
  The native/ folder holds sidfpbridge plus libsidplayfp and libresidfp. Keep it
  beside the executable. The app loads them from there explicitly, so no
  LD_LIBRARY_PATH or DYLD_LIBRARY_PATH is needed.
NOTES

# Prove the shipped bridge and the managed build agree before packaging. This is
# exactly the failure the ABI handshake turns into a startup abort.
CHECKS="$ROOT_DIR/tests/SidFpNet10Player.Checks/SidFpNet10Player.Checks.csproj"
if [ -f "$CHECKS" ]; then
  echo "==== interop checks against the release bridge ===="
  # Quiet, not silenced: under set -e a failing build used to stop the script
  # with no compiler error shown.
  dotnet build "$CHECKS" -c Release -v quiet -nologo
  CHECKS_OUT="$ROOT_DIR/tests/SidFpNet10Player.Checks/bin/Release/net10.0"
  rm -rf "$CHECKS_OUT/native"
  cp -r "$NATIVE_OUT" "$CHECKS_OUT/native"
  [ -d "$CHECKS_OUT/roms" ] || cp -r "$ROOT_DIR/src/SidFpNet10Player/roms" "$CHECKS_OUT/roms" 2>/dev/null || true

  # No ROMs or tune are needed any more, so every non-zero exit is a failure;
  # 2 means the shipped bridge could not even be loaded.
  set +e
  dotnet run --project "$CHECKS" -c Release --no-build
  checks_exit=$?
  set -e
  if [ "$checks_exit" != 0 ]; then
    echo "Interop checks failed with exit code $checks_exit. Nothing was packaged." >&2
    exit 1
  fi
fi

echo "==== packaging ===="
cp -a "$PUBLISH_DIR/." "$STAGE_DIR/"
cd "$ROOT_DIR/artifacts/package"

if [ "$ARCHIVE" = zip ]; then
  command -v zip >/dev/null || { echo "zip is not installed; drop --zip for tar.gz." >&2; exit 1; }
  ARCHIVE_PATH="$RELEASE_DIR/$NAME.zip"
  rm -f "$ARCHIVE_PATH"
  zip -qr "$ARCHIVE_PATH" "$NAME"
else
  ARCHIVE_PATH="$RELEASE_DIR/$NAME.tar.gz"
  rm -f "$ARCHIVE_PATH"
  tar -czf "$ARCHIVE_PATH" "$NAME"
fi

echo
echo "Release package created:"
echo "  $ARCHIVE_PATH"
