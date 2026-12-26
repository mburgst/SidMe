#!/usr/bin/env bash
set -euo pipefail

# Linux/macOS source build helper for libresidfp + libsidplayfp.
# Installs into a user-local prefix by default so sudo is not needed.
#
# Prerequisites, depending on OS:
#   Linux:  gcc/g++, make, autoconf, automake, libtool, pkg-config, cmake, ninja, git, xa/xa65
#   macOS:  clang, make, autoconf, automake, libtool, pkg-config, cmake, ninja, git, xa
#
# Optional environment variables:
#   SIDFP_PREFIX=$HOME/.local/sidfp
#   SIDFP_WORK=$HOME/src/sidfp-deps
#   LIBRESIDFP_REF=<ref>, LIBSIDPLAYFP_REF=<ref>   (pins in scripts/lib/sidfp-deps.sh;
#                                                 the bridge needs libsidplayfp 3.3 and libresidfp 1.3.1)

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
need_cmd automake
need_cmd pkg-config

# libtoolize, not libtool: autoreconf runs libtoolize, and configure writes its
# own ./libtool. Debian and Ubuntu ship /usr/bin/libtool separately, in
# libtool-bin; Homebrew names it glibtoolize.
if ! command -v libtoolize >/dev/null 2>&1 && ! command -v glibtoolize >/dev/null 2>&1; then
  echo "Missing libtoolize. Install package 'libtool'." >&2
  exit 1
fi

if ! command -v xa >/dev/null 2>&1 && ! command -v xa65 >/dev/null 2>&1; then
  echo "Missing xa/xa65 6502 assembler. Install package 'xa' or 'xa65'." >&2
  exit 1
fi

cpu_count() {
  getconf _NPROCESSORS_ONLN 2>/dev/null || sysctl -n hw.ncpu 2>/dev/null || echo 4
}

mkdir -p "$WORK_DIR" "$PREFIX"
# Absolute from here on: sidfp_prepare_checkout cd's into each checkout, so a
# relative work dir put the second clone inside it, and a relative prefix broke
# configure --prefix and PKG_CONFIG_PATH.
# CDPATH is cleared for the cd: with it exported, cd prints the directory it
# chose and the result would hold the path twice.
WORK_DIR="$(CDPATH='' cd -- "$WORK_DIR" >/dev/null && pwd)"
PREFIX="$(CDPATH='' cd -- "$PREFIX" >/dev/null && pwd)"
export PKG_CONFIG_PATH="$PREFIX/lib/pkgconfig:${PKG_CONFIG_PATH:-}"

# The pins, the checkout, the version gate and the build are shared with the
# other bootstrap script.
. "$(dirname "${BASH_SOURCE[0]}")/lib/sidfp-deps.sh"
sidfp_fetch_sources
sidfp_build_libs "$(cpu_count)"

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
