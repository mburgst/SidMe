# Shared by build-native-unix.sh and build-release-unix.sh. Source it; do not run it.

# Follows a symlink chain to the real file. Portable on purpose: macOS only has
# realpath from version 13.
sidfp_resolve() {
  local path="$1" target
  while [ -L "$path" ]; do
    target="$(readlink "$path")"
    case "$target" in
      /*) path="$target" ;;
      *)  path="$(dirname "$path")/$target" ;;
    esac
  done
  printf '%s\n' "$path"
}

# sidfp_copy_library LIBDIR STEM EXT DEST MODE
#
# Copies the real file that LIBDIR/STEM.EXT resolves to, plus every STEM.* link
# in LIBDIR that resolves to the same file, into DEST. MODE "links" keeps those as
# symlinks (the development payload); "files" copies each one as a real file under
# its own name (release archives, which must not contain links).
#
# A plain STEM*.EXT* glob also picked up every older version still lying in the
# prefix, because make install never removes them, and the managed preloader then
# loaded whichever spelling it met first: libresidfp 1.2.2 instead of 1.2.3. Stale
# STEM.* files already in DEST are removed for the same reason.
#
# A missing library is fatal in "files" mode: a release without it cannot run
# anywhere but the machine that built it. In "links" mode it is not, because the
# development payload also works against distribution packages in system paths.
sidfp_copy_library() {
  local libdir="$1" stem="$2" ext="$3" dest="$4" mode="$5" target candidate
  rm -f "$dest/$stem".*
  if [ ! -e "$libdir/$stem.$ext" ]; then
    if [ "$mode" = files ]; then
      echo "$libdir/$stem.$ext not found. Set SIDFP_PREFIX to where bootstrap-libsidplayfp-unix.sh installed the libraries." >&2
      return 1
    fi
    return 0
  fi

  target="$(sidfp_resolve "$libdir/$stem.$ext")"
  cp "$target" "$dest/"
  for candidate in "$libdir/$stem".*; do
    [ -L "$candidate" ] || continue
    [ "$(sidfp_resolve "$candidate")" = "$target" ] || continue
    if [ "$mode" = links ]; then
      cp -P "$candidate" "$dest/"
    else
      cp -L "$candidate" "$dest/$(basename "$candidate")"
    fi
  done
}
