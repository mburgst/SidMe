# Used by build-native-unix.sh. Source it; do not run it.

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

# sidfp_copy_library LIBDIR STEM EXT DEST
#
# Copies the library LIBDIR/STEM.EXT resolves to into DEST, as one real file under
# the name the loader asks for: its soname on Linux, the file name of its install
# name on macOS. No symlinks, which neither a release archive nor a Windows copy
# of the folder can hold, and no second copy under another version's name.
#
# A missing library is not fatal here: a build against distribution packages finds
# them in the system paths. The release script requires them.
sidfp_copy_library() {
  local libdir="$1" stem="$2" ext="$3" dest="$4" real name=""
  [ -e "$libdir/$stem.$ext" ] || { echo "$libdir/$stem.$ext not found; relying on the system's $stem." >&2; return 0; }

  real="$(sidfp_resolve "$libdir/$stem.$ext")"
  if [ "$ext" = dylib ]; then
    name="$(otool -D "$real" | tail -n 1)"
    name="$(basename "$name")"
  else
    name="$(readelf -d "$real" | sed -n 's/.*(SONAME).*\[\(.*\)\]/\1/p')"
  fi
  cp "$real" "$dest/${name:-$(basename "$real")}"
}
