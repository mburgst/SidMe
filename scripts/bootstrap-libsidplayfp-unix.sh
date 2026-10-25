#!/usr/bin/env bash
set -euo pipefail

# Linux/macOS source build helper for libresidfp + libsidplayfp.
# Installs into a user-local prefix by default so sudo is not needed.
#
# Prerequisites, depending on OS:
#   Linux:  gcc/g++, make, autoconf, automake, libtool, pkg-config, cmake, ninja, git, xa/xa65
#   macOS:  clang, make, autoconf, automake, libtool, pkg-config, cmake, ninja, git, xa
#
# The two refs are PINNED and must be upgraded together:
#
#   libresidfp v1.2.3 is the newest release on the 1.2 line and still exports
#   enableOld6581caps(bool), which every RELEASED libsidplayfp calls. libresidfp main
#   replaced that with set6581caps(CapsType); libsidplayfp master has adopted it but
#   has no release carrying it yet.
#
#   libsidplayfp v3.1.1 added dacLeakage / offset6581 / dcbRes, but only forwards
#   them to ReSIDfp when it was itself built against libresidfp >= 1.2 -- otherwise
#   they link fine and silently do nothing. libresidfp is therefore built first.
#
# Optional environment variables:
#   SIDFP_PREFIX=$HOME/.local/sidfp
#   SIDFP_WORK=$HOME/src/sidfp-deps
#   LIBRESIDFP_REF=v1.2.3
#   LIBSIDPLAYFP_REF=v3.1.1

LIBRESIDFP_REF="${LIBRESIDFP_REF:-v1.2.3}"
LIBSIDPLAYFP_REF="${LIBSIDPLAYFP_REF:-v3.1.1}"
PREFIX="${SIDFP_PREFIX:-$HOME/.local/sidfp}"
WORK_DIR="${SIDFP_WORK:-${1:-$HOME/src/sidfp-deps}}"

need_cmd() {
  if ! command -v "$1" >/dev/null 2>&1; then
    echo "Missing required command: $1" >&2
    exit 1
  fi
}

need_cmd git
need_cmd make
need_cmd autoreconf
need_cmd pkg-config

if ! command -v xa >/dev/null 2>&1 && ! command -v xa65 >/dev/null 2>&1; then
  echo "Missing xa/xa65 6502 assembler. Install package 'xa' or 'xa65'." >&2
  exit 1
fi

cpu_count() {
  getconf _NPROCESSORS_ONLN 2>/dev/null || sysctl -n hw.ncpu 2>/dev/null || echo 4
}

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
make -j"$(cpu_count)"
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
make -j"$(cpu_count)"
make install

cat <<MSG

Installed into:
  $PREFIX
    libresidfp    $(pkg-config --modversion libresidfp)
    libsidplayfp  $(pkg-config --modversion libsidplayfp)

For later builds in this shell, use:
  export SIDFP_PREFIX="$PREFIX"
  export PKG_CONFIG_PATH="$PREFIX/lib/pkgconfig:\${PKG_CONFIG_PATH:-}"

Next: ./scripts/build-native-unix.sh
MSG
