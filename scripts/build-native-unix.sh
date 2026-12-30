#!/usr/bin/env bash
set -euo pipefail

# Build the native bridge on Linux/macOS.

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="$ROOT_DIR/native/build-unix"

# SIDFP_WERROR=ON turns compiler warnings into errors, as the CI build does.
cmake -S "$ROOT_DIR/native/sidfpbridge" -B "$BUILD_DIR" -G Ninja -DCMAKE_BUILD_TYPE=Release -DSIDFP_WERROR="${SIDFP_WERROR:-OFF}"
cmake --build "$BUILD_DIR" --config Release

case "$(uname -s)" in
  Darwin) LIB_EXT=dylib; OUT_DIR="$ROOT_DIR/native/out/macos" ;;
  *)      LIB_EXT=so;    OUT_DIR="$ROOT_DIR/native/out/linux" ;;
esac

"$ROOT_DIR/scripts/check-bridge-exports.sh" "$BUILD_DIR/libsidfpbridge.$LIB_EXT"

mkdir -p "$OUT_DIR"
cp "$BUILD_DIR/libsidfpbridge.$LIB_EXT" "$OUT_DIR/"

echo "Audio device: $OUT_DIR/libsidfpbridge.$LIB_EXT"
echo "Next: dotnet build SidMe.slnx"
