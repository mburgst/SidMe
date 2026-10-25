#!/usr/bin/env bash
set -euo pipefail

# Run from MSYS2 UCRT64. Builds and installs libresidfp + libsidplayfp into /ucrt64.
# You still need xa/xa65 available for libsidplayfp's generated 6502 code.
#
# The two refs are PINNED and must be upgraded together:
#
#   libresidfp v1.2.3 is the newest release on the 1.2 line. It still exports
#   enableOld6581caps(bool), which every RELEASED libsidplayfp calls. libresidfp main
#   (the future 1.3.0) replaced that with set6581caps(CapsType); libsidplayfp master
#   has since adopted set6581caps, but has no release carrying it yet, so pairing
#   libresidfp main with libsidplayfp v3.1.1 still does not compile.
#
#   libsidplayfp v3.1.1 added the dacLeakage / offset6581 / dcbRes tunables. It only
#   forwards them to ReSIDfp when it was itself built against libresidfp >= 1.2 --
#   otherwise the setters link fine and silently do nothing. Hence libresidfp is
#   built and installed FIRST, and this script checks the version before continuing.
#
# Override with:  LIBRESIDFP_REF=... LIBSIDPLAYFP_REF=... ./scripts/bootstrap-libsidplayfp-msys2.sh

LIBRESIDFP_REF="${LIBRESIDFP_REF:-v1.2.3}"
LIBSIDPLAYFP_REF="${LIBSIDPLAYFP_REF:-v3.1.1}"
PREFIX="${SIDFP_PREFIX:-/ucrt64}"
WORK_DIR="${SIDFP_WORK:-${1:-$HOME}}"


if [ "${MSYSTEM:-}" != "UCRT64" ]; then
  echo "Warning: MSYSTEM is '${MSYSTEM:-unset}', expected UCRT64. Start the 'MSYS2 UCRT64' shell." >&2
fi

for tool in git autoreconf automake libtool make pkg-config; do
  command -v "$tool" >/dev/null 2>&1 || { echo "Missing required command: $tool" >&2; exit 1; }
done

if ! command -v xa >/dev/null 2>&1 && ! command -v xa65 >/dev/null 2>&1; then
  echo "Missing xa/xa65 6502 assembler. Install with: pacman -S mingw-w64-ucrt-x86_64-xa" >&2
  exit 1
fi

mkdir -p "$WORK_DIR" "$PREFIX"
# Absolute from here on: prepare_checkout cd's into the first checkout, so a
# relative work dir put the second clone inside it, and a relative prefix broke
# configure --prefix and PKG_CONFIG_PATH.
# CDPATH is cleared for the cd: with it exported, cd prints the directory it
# chose and the result would hold the path twice.
WORK_DIR="$(CDPATH='' cd -- "$WORK_DIR" >/dev/null && pwd)"
PREFIX="$(CDPATH='' cd -- "$PREFIX" >/dev/null && pwd)"
export PKG_CONFIG_PATH="$PREFIX/lib/pkgconfig:${PKG_CONFIG_PATH:-}"

# Prepare an existing or fresh checkout at a pinned ref.
# 'make distclean' matters: autoreconf on a tree that still carries generated
# Makefiles and .deps from a previous ref fails in confusing ways.
prepare_checkout() {
  local dir="$1" url="$2" ref="$3"

  if [ ! -d "$dir/.git" ]; then
    git clone "$url" "$dir"
  fi

  cd "$dir"
  git fetch --tags --prune origin
  make distclean >/dev/null 2>&1 || true
  git checkout --detach "$ref"
  git submodule sync --recursive >/dev/null
  git submodule update --init --recursive --force
  autoreconf -vfi
}

echo "==== libresidfp $LIBRESIDFP_REF ===="
prepare_checkout "$WORK_DIR/libresidfp" https://github.com/libsidplayfp/libresidfp.git "$LIBRESIDFP_REF"
./configure --prefix="$PREFIX"
make -j"$(nproc)"
make install

residfp_version="$(pkg-config --modversion libresidfp)"
echo "libresidfp installed: $residfp_version"
if ! pkg-config --atleast-version=1.2 libresidfp; then
  echo "libresidfp $residfp_version is older than 1.2: libsidplayfp would accept the new" >&2
  echo "ReSIDfp tunables and silently ignore them. Aborting." >&2
  exit 1
fi

echo "==== libsidplayfp $LIBSIDPLAYFP_REF ===="
prepare_checkout "$WORK_DIR/libsidplayfp" https://github.com/libsidplayfp/libsidplayfp.git "$LIBSIDPLAYFP_REF"
./configure --prefix="$PREFIX"
make -j"$(nproc)"
make install

echo
echo "Installed into $PREFIX:"
echo "  libresidfp    $(pkg-config --modversion libresidfp)"
echo "  libsidplayfp  $(pkg-config --modversion libsidplayfp)"
echo
echo "Next: ./scripts/build-native-msys2.sh"
