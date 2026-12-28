#!/usr/bin/env bash
set -euo pipefail

# Build the native bridge on Linux/macOS.
# If libsidplayfp/libresidfp were installed with bootstrap-libsidplayfp-unix.sh,
# leave SIDFP_PREFIX unset or set it to the same prefix.

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="$ROOT_DIR/native/build-unix"
SIDFP_PREFIX="${SIDFP_PREFIX:-$HOME/.local/sidfp}"

if [ -d "$SIDFP_PREFIX/lib/pkgconfig" ]; then
  export PKG_CONFIG_PATH="$SIDFP_PREFIX/lib/pkgconfig:${PKG_CONFIG_PATH:-}"
fi

sidplayfp_version="$(pkg-config --modversion libsidplayfp)"
residfp_version="$(pkg-config --modversion libresidfp)"
echo "Building against libsidplayfp $sidplayfp_version + libresidfp $residfp_version"

# pkg_check_modules results are cached, so a CMake cache produced against an older
# libsidplayfp keeps using the old include and link flags after an upgrade.
cache="$BUILD_DIR/CMakeCache.txt"
if [ -f "$cache" ]; then
  cached_sidplayfp="$(sed -n 's/^SIDPLAYFP_VERSION:INTERNAL=//p' "$cache" | head -1)"
  cached_residfp="$(sed -n 's/^LIBRESIDFP_VERSION:INTERNAL=//p' "$cache" | head -1)"
  if [ "$cached_sidplayfp" != "$sidplayfp_version" ] || [ "$cached_residfp" != "$residfp_version" ]; then
    echo "Library versions changed since the last configure (was ${cached_sidplayfp:-none} / ${cached_residfp:-none}). Clearing the CMake cache."
    rm -rf "$BUILD_DIR/CMakeCache.txt" "$BUILD_DIR/CMakeFiles"
  fi
fi

# SIDFP_WERROR=ON turns compiler warnings into errors, as the CI build does.
cmake -S "$ROOT_DIR/native/sidfpbridge" -B "$BUILD_DIR" -G Ninja -DCMAKE_BUILD_TYPE=Release -DSIDFP_WERROR="${SIDFP_WERROR:-OFF}"
cmake --build "$BUILD_DIR" --config Release
ctest --test-dir "$BUILD_DIR" -C Release --output-on-failure

case "$(uname -s)" in
  Darwin) LIB_EXT=dylib; OUT_DIR="$ROOT_DIR/native/out/macos" ;;
  *)      LIB_EXT=so;    OUT_DIR="$ROOT_DIR/native/out/linux" ;;
esac

"$ROOT_DIR/scripts/check-bridge-exports.sh" "$BUILD_DIR/libsidfpbridge.$LIB_EXT"

# Collected where Directory.Build.targets takes them from, for every executable.
rm -rf "$OUT_DIR"
mkdir -p "$OUT_DIR"
cp "$BUILD_DIR/libsidfpbridge.$LIB_EXT" "$OUT_DIR/"

# shellcheck source=lib/native-libs.sh
. "$ROOT_DIR/scripts/lib/native-libs.sh"
sidfp_copy_library "$SIDFP_PREFIX/lib" libresidfp "$LIB_EXT" "$OUT_DIR"
sidfp_copy_library "$SIDFP_PREFIX/lib" libsidplayfp "$LIB_EXT" "$OUT_DIR"

echo "Native bridge and libraries collected in: $OUT_DIR"
ls -1 "$OUT_DIR"
echo
echo "Next: dotnet build SidMe.slnx"
