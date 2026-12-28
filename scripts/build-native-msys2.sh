#!/usr/bin/env bash
set -euo pipefail

# Run this from an MSYS2 UCRT64 shell, not from plain cmd.exe:
#   cd /c/path/to/SidMe
#   ./scripts/build-native-msys2.sh

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="$ROOT_DIR/native/build-ucrt64"
# Where Directory.Build.targets takes them from, for every executable.
OUT_DIR="$ROOT_DIR/native/out/windows"
PREFIX="${SIDFP_PREFIX:-/ucrt64}"

export PKG_CONFIG_PATH="$PREFIX/lib/pkgconfig:${PKG_CONFIG_PATH:-}"

if [ "${MSYSTEM:-}" != "UCRT64" ]; then
  echo "Warning: MSYSTEM is '${MSYSTEM:-unset}', expected UCRT64. Start the 'MSYS2 UCRT64' shell." >&2
fi

sidplayfp_version="$(pkg-config --modversion libsidplayfp)"
residfp_version="$(pkg-config --modversion libresidfp)"
echo "Building against libsidplayfp $sidplayfp_version + libresidfp $residfp_version"

# pkg_check_modules results are cached, so a CMake cache produced against an older
# libsidplayfp keeps using the old include and link flags after an upgrade. Drop the
# cache when the detected versions no longer match what it recorded. The fetched
# miniaudio source under _deps is left alone so this stays cheap.
cache="$BUILD_DIR/CMakeCache.txt"
if [ -f "$cache" ]; then
  cached_sidplayfp="$(sed -n 's/^SIDPLAYFP_VERSION:INTERNAL=//p' "$cache" | head -1)"
  cached_residfp="$(sed -n 's/^LIBRESIDFP_VERSION:INTERNAL=//p' "$cache" | head -1)"
  if [ "$cached_sidplayfp" != "$sidplayfp_version" ] || [ "$cached_residfp" != "$residfp_version" ]; then
    echo "Library versions changed since the last configure (was ${cached_sidplayfp:-none} / ${cached_residfp:-none}). Clearing the CMake cache."
    rm -rf "$BUILD_DIR/CMakeCache.txt" "$BUILD_DIR/CMakeFiles"
  fi
fi

# SIDFP_WERROR=ON turns compiler warnings into errors, as the Linux CI build does.
cmake -S "$ROOT_DIR/native/sidfpbridge" -B "$BUILD_DIR" -G Ninja -DCMAKE_BUILD_TYPE=Release -DSIDFP_WERROR="${SIDFP_WERROR:-OFF}"
cmake --build "$BUILD_DIR" --config Release
ctest --test-dir "$BUILD_DIR" -C Release --output-on-failure

rm -rf "$OUT_DIR"
mkdir -p "$OUT_DIR"

# CMake emits libsidfpbridge.dll on MinGW; the managed resolver looks for sidfpbridge.dll.
if [ -f "$BUILD_DIR/libsidfpbridge.dll" ]; then
  built="$BUILD_DIR/libsidfpbridge.dll"
elif [ -f "$BUILD_DIR/sidfpbridge.dll" ]; then
  built="$BUILD_DIR/sidfpbridge.dll"
else
  echo "Build produced no sidfpbridge DLL in $BUILD_DIR" >&2
  exit 1
fi
"$ROOT_DIR/scripts/check-bridge-exports.sh" "$built"
cp "$built" "$OUT_DIR/sidfpbridge.dll"

# The libraries it needs. The first two are required: without them the app only
# runs where the MSYS2 bin folder is on the PATH.
for stem in libsidplayfp libresidfp; do
  cp "$PREFIX"/bin/$stem*.dll "$OUT_DIR/" || { echo "$stem DLL not found in $PREFIX/bin. Run ./scripts/bootstrap-libsidplayfp-msys2.sh first." >&2; exit 1; }
done
for dll in libgcc_s_seh-1.dll libstdc++-6.dll libwinpthread-1.dll; do
  if [ -e "$PREFIX/bin/$dll" ]; then
    cp "$PREFIX/bin/$dll" "$OUT_DIR/"
  elif [ -e "/ucrt64/bin/$dll" ]; then
    cp "/ucrt64/bin/$dll" "$OUT_DIR/"
  fi
done

echo "Native bridge and libraries collected in: $OUT_DIR"
ls -1 "$OUT_DIR"
echo
echo "Next: dotnet build SidMe.slnx"
