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
#   libresidfp is pinned to a commit on main, the 1.3 line, because no release
#   carries it yet (v1.2.3 is the newest). It brings the adjusted 6581 combined
#   waveforms, 330pF "Galway" caps for the 6581 and a background noise level in
#   place of the dithering, and VICE has bundled this line since 2026-09. It
#   replaced enableOld6581caps(bool) with set6581caps(CapsType), which no
#   libsidplayfp release calls yet (v3.1.2 is the newest), so libsidplayfp is
#   pinned to a commit on master, the 3.2 line. Move both to tags when
#   libresidfp 1.3 and libsidplayfp 3.2 ship.
#
#   libsidplayfp only forwards the ReSIDfp tunables a libresidfp actually has,
#   decided when libsidplayfp itself is built. Against libresidfp 1.2, master
#   turns 330pF into 470pF and ignores the noise level, without a diagnostic.
#   libresidfp is therefore built first, and its version checked.
#
# Optional environment variables:
#   SIDFP_PREFIX=$HOME/.local/sidfp
#   SIDFP_WORK=$HOME/src/sidfp-deps
#   LIBRESIDFP_REF=v1.2.3
#   LIBSIDPLAYFP_REF=v3.1.2

# libresidfp main, "Lower the default noise level" (2026-10-13)
LIBRESIDFP_REF="${LIBRESIDFP_REF:-c1791383ca843a855e5d4366da6a7277e34e801d}"
# libsidplayfp master, "Run workflows on stable branches" (2026-10-21). Not the
# tip: its "Prepare for release" (6236cd9f) committed configure.ac with merge
# conflict markers, so it labels itself 3.1.2 despite the 3.2 API, and the
# bridge then compiles out the 330pF caps and the noise level. The two commits
# after it touch only the authors file and the USBSID-Pico driver.
LIBSIDPLAYFP_REF="${LIBSIDPLAYFP_REF:-6d1da4dce5ec2eea18f2b1a6a483e49a532f9b41}"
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

# Both sources first, nothing built yet: which libresidfp the chosen libsidplayfp
# needs is known only from its sources, and the gate used to run after
# libresidfp had been installed, so an abort left a libsidplayfp in the prefix
# that no longer loaded against the libresidfp next to it.
echo "==== sources: libresidfp $LIBRESIDFP_REF, libsidplayfp $LIBSIDPLAYFP_REF ===="
prepare_checkout "$WORK_DIR/libsidplayfp" https://github.com/libsidplayfp/libsidplayfp.git "$LIBSIDPLAYFP_REF"
prepare_checkout "$WORK_DIR/libresidfp" https://github.com/libsidplayfp/libresidfp.git "$LIBRESIDFP_REF"

# The last m4_define of a part counts, as in m4 itself.
version_part() {
  sed -n "s/^m4_define(\[lib_$2\], \[\([0-9]*\)\]).*/\1/p" "$1/configure.ac" | tail -n 1
}
sidplayfp_major="$(version_part "$WORK_DIR/libsidplayfp" major)"
sidplayfp_minor="$(version_part "$WORK_DIR/libsidplayfp" minor)"
residfp_major="$(version_part "$WORK_DIR/libresidfp" major)"
residfp_minor="$(version_part "$WORK_DIR/libresidfp" minor)"

# libsidplayfp hands ReSIDfp only the tunables its build-time libresidfp has, and
# takes the rest without a word: 3.1's DAC leakage, wave offset and DC blocker
# need libresidfp 1.2, 3.2's 330pF caps and noise level need 1.3.
needed_minor=2
if [ "${sidplayfp_major:-0}" -gt 3 ] || { [ "${sidplayfp_major:-0}" -eq 3 ] && [ "${sidplayfp_minor:-0}" -ge 2 ]; }; then
  needed_minor=3
fi
if [ "${residfp_major:-0}" -lt 1 ] || { [ "${residfp_major:-0}" -eq 1 ] && [ "${residfp_minor:-0}" -lt "$needed_minor" ]; }; then
  echo "libsidplayfp ${sidplayfp_major:-?}.${sidplayfp_minor:-?} needs libresidfp 1.$needed_minor or newer, but $LIBRESIDFP_REF is ${residfp_major:-?}.${residfp_minor:-?}:" >&2
  echo "its ReSIDfp tunables would be silently ignored. Nothing was built or installed. Aborting." >&2
  exit 1
fi

echo "==== libresidfp $LIBRESIDFP_REF ===="
cd "$WORK_DIR/libresidfp"
./configure --prefix="$PREFIX"
make -j"$(cpu_count)"
make install

residfp_version="$(pkg-config --modversion libresidfp)"
echo "libresidfp installed: $residfp_version"
if ! pkg-config --atleast-version=1.$needed_minor libresidfp; then
  echo "libresidfp $residfp_version is older than 1.$needed_minor: libsidplayfp would accept its newer" >&2
  echo "ReSIDfp tunables and silently ignore them. Aborting." >&2
  exit 1
fi

echo "==== libsidplayfp $LIBSIDPLAYFP_REF ===="
cd "$WORK_DIR/libsidplayfp"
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
