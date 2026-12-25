#!/usr/bin/env bash
set -euo pipefail

# Build a redistributable package on Linux or macOS.
#
# Packaging for these platforms has to happen ON them: the shared libraries are
# a mix of real files and version symlinks, the executable bit has to survive,
# and the native bridge links against the local audio stack. build-release.ps1
# covers Windows only and points here for the rest.
#
#   ./scripts/build-release-unix.sh [--include-roms] [--zip]
#
# Environment:
#   RUNTIME        RID override, e.g. linux-arm64 or osx-arm64
#   VERSION        names the package, e.g. 1.0.0; the release workflow sets it

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
INCLUDE_ROMS=0
ARCHIVE=tar

while [ $# -gt 0 ]; do
  case "$1" in
    --include-roms)   INCLUDE_ROMS=1 ;;
    --zip)            ARCHIVE=zip ;;
    -h|--help)        sed -n '3,16p' "$0"; exit 0 ;;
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

# What build-native-unix.sh collected and the publish copies.
case "$LIB_EXT" in
  so)    BRIDGE="$ROOT_DIR/native/out/linux/libsidfpbridge.so" ;;
  dylib) BRIDGE="$ROOT_DIR/native/out/macos/libsidfpbridge.dylib" ;;
esac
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

# A release is named after its version, anything else after the time.
if [ -n "${VERSION:-}" ]; then NAME="SidMe-$VERSION-$RUNTIME"; else NAME="SidMe-$RUNTIME-Release-$(date +%Y%m%d-%H%M%S)"; fi
PUBLISH_DIR="$ROOT_DIR/artifacts/publish/SidMe-$RUNTIME"
STAGE_DIR="$ROOT_DIR/artifacts/package/$NAME"
RELEASE_DIR="$ROOT_DIR/artifacts/release"

rm -rf "$PUBLISH_DIR" "$STAGE_DIR"
mkdir -p "$PUBLISH_DIR" "$STAGE_DIR" "$RELEASE_DIR"

echo "==== publishing $RUNTIME ===="
# Both user interfaces, into one folder: they share the core, the native
# libraries and the ROM folder. Both are machine code (PublishAot) and need no .NET.
for app in SidMe.Tui SidMe.Gui; do
  dotnet publish "$ROOT_DIR/src/$app/$app.csproj" \
    -c Release -r "$RUNTIME" -o "$PUBLISH_DIR" \
    -p:DebugType=None -p:DebugSymbols=false
  [ -f "$PUBLISH_DIR/$app" ] || { echo "The publish produced no application host for $app." >&2; exit 1; }
done
cp "$ROOT_DIR/LICENSE" "$PUBLISH_DIR/"
rm -rf "$PUBLISH_DIR"/*.pdb "$PUBLISH_DIR"/*.dbg "$PUBLISH_DIR"/*.dSYM   # debug symbols

echo "==== native payload ===="
NATIVE_OUT="$PUBLISH_DIR/native"
for stem in libsidfpbridge libresidfp libsidplayfp; do
  ls "$NATIVE_OUT/$stem".* >/dev/null 2>&1 || { echo "$stem is missing from the package. Run ./scripts/build-native-unix.sh, with SIDFP_PREFIX set to where the libraries are installed." >&2; exit 1; }
done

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
chmod 0755 "$NATIVE_OUT"/* "$PUBLISH_DIR/SidMe.Tui" "$PUBLISH_DIR/SidMe.Gui"
ls -1 "$NATIVE_OUT"

if [ "$INCLUDE_ROMS" = 0 ]; then
  rm -rf "$PUBLISH_DIR/roms"
  echo "Removed roms/ from the package. Pass --include-roms if you have redistribution rights."
else
  echo "WARNING: packaging Commodore ROMs. Make sure you may redistribute them." >&2
fi

cat > "$PUBLISH_DIR/README_RELEASE.txt" <<NOTES
SidMe $RUNTIME Release
=================================

Run:
  ./SidMe.Gui   the graphical player
  ./SidMe.Tui   the player for the terminal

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
  The native/ folder holds sidfpbridge plus libsidplayfp and libresidfp. Keep it
  beside the executables. The app loads them from there explicitly, so no
  LD_LIBRARY_PATH or DYLD_LIBRARY_PATH is needed.

License:
  GPL-2.0-or-later, see LICENSE. Source: https://github.com/mburgst/SidMe
NOTES

# Prove the shipped bridge and the managed build agree before packaging. This is
# exactly the failure the ABI handshake turns into a startup abort.
CHECKS="$ROOT_DIR/tests/SidMe.Checks/SidMe.Checks.csproj"
if [ -f "$CHECKS" ]; then
  echo "==== interop checks against the release bridge ===="
  # Quiet, not silenced: under set -e a failing build used to stop the script
  # with no compiler error shown.
  dotnet build "$CHECKS" -c Release -v quiet -nologo
  CHECKS_OUT="$ROOT_DIR/tests/SidMe.Checks/bin/Release/net10.0"
  rm -rf "$CHECKS_OUT/native"
  cp -r "$NATIVE_OUT" "$CHECKS_OUT/native"
  [ -d "$CHECKS_OUT/roms" ] || cp -r "$ROOT_DIR/roms" "$CHECKS_OUT/roms" 2>/dev/null || true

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

# The checks run the same code, but not the shipped programs. So let the player
# itself play a tune: it notes it in library.json once the bridge has taken it.
DISPLAY_RUN=()
if [ "$LIB_EXT" = so ] && [ -z "${DISPLAY:-}" ]; then
  if command -v xvfb-run >/dev/null; then DISPLAY_RUN=(xvfb-run -a); else DISPLAY_RUN=(none); fi
fi
if [ "${DISPLAY_RUN[*]:-}" = none ]; then
  echo "No display and no xvfb-run: the packaged player was not tried." >&2
else
  echo "==== starting the packaged player ===="
  trial="$(mktemp -d)"
  { printf 'PSID\0\2\0\174\020\0\020\0\020\3\0\1\0\1'; head -c 106 /dev/zero; printf '\140\0\0\140'; head -c 60 /dev/zero; } > "$trial/trial.sid"
  SIDFP_CONFIG_DIR="$trial" ${DISPLAY_RUN[@]+"${DISPLAY_RUN[@]}"} "$PUBLISH_DIR/SidMe.Gui" "$trial/trial.sid" &
  player=$!
  for _ in $(seq 120); do
    if [ -f "$trial/library.json" ] || ! kill -0 "$player" 2>/dev/null; then break; fi
    sleep 0.5
  done
  played=0; [ -f "$trial/library.json" ] && played=1
  pkill -P "$player" 2>/dev/null || true
  kill "$player" 2>/dev/null || true
  wait "$player" 2>/dev/null || true
  rm -rf "$trial"
  [ "$played" = 1 ] || { echo "The packaged player did not play a tune. Nothing was packaged." >&2; exit 1; }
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
