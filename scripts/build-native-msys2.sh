#!/usr/bin/env bash
set -euo pipefail

# Run this from an MSYS2 UCRT64 shell, not from plain cmd.exe:
#   cd /c/path/to/SidMe
#   ./scripts/build-native-msys2.sh

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="$ROOT_DIR/native/build-ucrt64"
# Where Directory.Build.targets takes the DLL from, for every executable.
OUT_DIR="$ROOT_DIR/native/out/windows"

if [ "${MSYSTEM:-}" != "UCRT64" ]; then
  echo "Warning: MSYSTEM is '${MSYSTEM:-unset}', expected UCRT64. Start the 'MSYS2 UCRT64' shell." >&2
fi

# SIDFP_WERROR=ON turns compiler warnings into errors, as the Linux CI build does.
cmake -S "$ROOT_DIR/native/sidfpbridge" -B "$BUILD_DIR" -G Ninja -DCMAKE_BUILD_TYPE=Release -DSIDFP_WERROR="${SIDFP_WERROR:-OFF}"
cmake --build "$BUILD_DIR" --config Release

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
if objdump -p "$built" | grep -Ei 'DLL Name: (libgcc|libstdc\+\+|libwinpthread)'; then
  echo "The audio DLL must link the MinGW runtimes statically." >&2
  exit 1
fi
cp "$built" "$OUT_DIR/sidfpbridge.dll"

echo "Audio device: $OUT_DIR/sidfpbridge.dll"
echo "Next: dotnet build SidMe.slnx"
