#!/usr/bin/env bash
set -euo pipefail

# Build the native bridge on Linux/macOS.
# If libsidplayfp/libresidfp were installed with bootstrap-libsidplayfp-unix.sh,
# leave SIDFP_PREFIX unset or set it to the same prefix.

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="$ROOT_DIR/native/build-unix"
PUBLISH_NATIVE_DIR="$ROOT_DIR/src/SidFpNet10Player/bin/Debug/net10.0/native"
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

# SIDFP_WERROR=ON turns compiler warnings into errors, as CI does.
cmake -S "$ROOT_DIR/native/sidfpbridge" -B "$BUILD_DIR" -G Ninja -DCMAKE_BUILD_TYPE=Release -DSIDFP_WERROR="${SIDFP_WERROR:-OFF}"
cmake --build "$BUILD_DIR" --config Release

case "$(uname -s)" in
  Darwin) LIB_EXT=dylib ;;
  *)      LIB_EXT=so ;;
esac

"$ROOT_DIR/scripts/check-bridge-exports.sh" "$BUILD_DIR/libsidfpbridge.$LIB_EXT"

mkdir -p "$PUBLISH_NATIVE_DIR"
cp "$BUILD_DIR/libsidfpbridge.$LIB_EXT" "$PUBLISH_NATIVE_DIR/"

# Copy each library as the one real file its development symlink points at, plus
# the symlinks that point at that same file. A plain glob also copied every older
# version still lying in the prefix (make install never removes them), and the
# managed preloader could then pick, say, libresidfp.so.0.2.2 over 0.2.3. Stale
# copies already in the destination are removed for the same reason.
copy_library() {
  local stem="$1" target link
  rm -f "$PUBLISH_NATIVE_DIR/$stem".*
  [ -e "$SIDFP_PREFIX/lib/$stem.$LIB_EXT" ] || return 0
  target="$(cd "$SIDFP_PREFIX/lib" && realpath "$stem.$LIB_EXT")"
  cp "$target" "$PUBLISH_NATIVE_DIR/"
  for link in "$SIDFP_PREFIX/lib/$stem".*; do
    if [ -L "$link" ] && [ "$(realpath "$link")" = "$target" ]; then
      cp -P "$link" "$PUBLISH_NATIVE_DIR/"
    fi
  done
}
copy_library libresidfp
copy_library libsidplayfp

echo "Native bridge copied to: $PUBLISH_NATIVE_DIR"
echo "If the app cannot load libsidplayfp/libresidfp, run it with:"
echo "  LD_LIBRARY_PATH=\"$PUBLISH_NATIVE_DIR:\${LD_LIBRARY_PATH:-}\" dotnet run --project src/SidFpNet10Player/SidFpNet10Player.csproj"
echo "On macOS, use DYLD_LIBRARY_PATH similarly for local development if needed."
