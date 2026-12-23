# Shared by bootstrap-libsidplayfp-msys2.sh and bootstrap-libsidplayfp-unix.sh.
# Source it after setting PREFIX and WORK_DIR (both absolute) and exporting
# PKG_CONFIG_PATH; do not run it. Everything a pin move or a gate fix touches is
# here, once: the two scripts used to carry it twice, and every change had to be
# made in both.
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
#   libresidfp 1.3 and libsidplayfp 3.2 ship. The bridge needs at least those.
#
#   libsidplayfp only forwards the ReSIDfp tunables a libresidfp actually has,
#   decided when libsidplayfp itself is built: against libresidfp 1.2, 3.2 turns
#   330pF into 470pF and ignores the noise level, without a diagnostic. Hence
#   libresidfp is built and installed first, and both versions are checked
#   before anything is built.

# libresidfp main, "Lower the default noise level" (2026-10-13)
LIBRESIDFP_REF="${LIBRESIDFP_REF:-c1791383ca843a855e5d4366da6a7277e34e801d}"
# libsidplayfp master, "Run workflows on stable branches" (2026-10-21). Not the
# tip: its "Prepare for release" (6236cd9f) committed configure.ac with merge
# conflict markers, so it labels itself 3.1.2 despite the 3.2 API. The two
# commits after it touch only the authors file and the USBSID-Pico driver.
LIBSIDPLAYFP_REF="${LIBSIDPLAYFP_REF:-6d1da4dce5ec2eea18f2b1a6a483e49a532f9b41}"

# Prepare an existing or fresh checkout at a pinned ref.
# 'make distclean' matters: autoreconf on a tree that still carries generated
# Makefiles and .deps from a previous ref fails in confusing ways.
sidfp_prepare_checkout() {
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

  # A committed merge conflict still configures: m4 takes the last of two
  # definitions, so libsidplayfp's master once called itself 3.1.2 and the bridge
  # compiled its 3.2 settings out. Stop on one rather than build it.
  if grep -qE '^(<<<<<<<|>>>>>>>)' configure.ac; then
    echo "$ref of $(basename "$dir") has merge-conflict markers in configure.ac; pin another commit." >&2
    exit 1
  fi

  autoreconf -vfi
}

# A part of the version in a checkout's configure.ac. The last m4_define counts, as in m4.
sidfp_version_part() {
  sed -n "s/^m4_define(\[lib_$2\], \[\([0-9]*\)\]).*/\1/p" "$1/configure.ac" | tail -n 1
}

# Both sources first, nothing built yet: which libresidfp the chosen libsidplayfp
# needs is known only from its sources, and a gate after libresidfp's install
# left, on an abort, a libsidplayfp in the prefix that no longer loaded against
# the libresidfp next to it.
sidfp_fetch_sources() {
  echo "==== sources: libresidfp $LIBRESIDFP_REF, libsidplayfp $LIBSIDPLAYFP_REF ===="
  sidfp_prepare_checkout "$WORK_DIR/libsidplayfp" https://github.com/libsidplayfp/libsidplayfp.git "$LIBSIDPLAYFP_REF"
  sidfp_prepare_checkout "$WORK_DIR/libresidfp" https://github.com/libsidplayfp/libresidfp.git "$LIBRESIDFP_REF"

  local sidplayfp_major sidplayfp_minor residfp_major residfp_minor
  sidplayfp_major="$(sidfp_version_part "$WORK_DIR/libsidplayfp" major)"
  sidplayfp_minor="$(sidfp_version_part "$WORK_DIR/libsidplayfp" minor)"
  residfp_major="$(sidfp_version_part "$WORK_DIR/libresidfp" major)"
  residfp_minor="$(sidfp_version_part "$WORK_DIR/libresidfp" minor)"

  # 3.1's DAC leakage, wave offset and DC blocker need libresidfp 1.2; 3.2's
  # 330pF caps and noise level need 1.3.
  needed_residfp_minor=2
  if [ "${sidplayfp_major:-0}" -gt 3 ] || { [ "${sidplayfp_major:-0}" -eq 3 ] && [ "${sidplayfp_minor:-0}" -ge 2 ]; }; then
    needed_residfp_minor=3
  fi
  if [ "${residfp_major:-0}" -lt 1 ] || { [ "${residfp_major:-0}" -eq 1 ] && [ "${residfp_minor:-0}" -lt "$needed_residfp_minor" ]; }; then
    echo "libsidplayfp ${sidplayfp_major:-?}.${sidplayfp_minor:-?} needs libresidfp 1.$needed_residfp_minor or newer, but $LIBRESIDFP_REF is ${residfp_major:-?}.${residfp_minor:-?}:" >&2
    echo "its ReSIDfp tunables would be silently ignored. Nothing was built or installed. Aborting." >&2
    exit 1
  fi
}

# Configures, builds and installs libresidfp, then libsidplayfp against it, with
# $1 make jobs. Run after sidfp_fetch_sources.
sidfp_build_libs() {
  local jobs="$1" residfp_version

  echo "==== libresidfp $LIBRESIDFP_REF ===="
  cd "$WORK_DIR/libresidfp"
  ./configure --prefix="$PREFIX"
  make -j"$jobs"
  make install

  residfp_version="$(pkg-config --modversion libresidfp)"
  echo "libresidfp installed: $residfp_version"
  if ! pkg-config --atleast-version="1.$needed_residfp_minor" libresidfp; then
    echo "libresidfp $residfp_version is older than 1.$needed_residfp_minor: libsidplayfp would accept its newer" >&2
    echo "ReSIDfp tunables and silently ignore them. Aborting." >&2
    exit 1
  fi

  echo "==== libsidplayfp $LIBSIDPLAYFP_REF ===="
  cd "$WORK_DIR/libsidplayfp"
  ./configure --prefix="$PREFIX"
  make -j"$jobs"
  make install
}
