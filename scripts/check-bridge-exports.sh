#!/usr/bin/env bash
# Verify that a built sidfpbridge exports exactly the functions declared with
# SIDFP_API in native/sidfpbridge/include/sidfp_bridge.h, and nothing else.
#
#   ./scripts/check-bridge-exports.sh path/to/sidfpbridge.dll|libsidfpbridge.so|.dylib
#
# The managed side binds by name, so a missing export only surfaces as an
# EntryPointNotFoundException the first time that call is made, and an extra one
# (miniaudio's ma_* functions, say) means the visibility settings broke. Both
# build-native scripts run this after every build.
set -euo pipefail

LIB="${1:?usage: check-bridge-exports.sh <library>}"
ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
HEADER="$ROOT_DIR/native/sidfpbridge/include/sidfp_bridge.h"

expected="$(grep -oE '^SIDFP_API[^(]*\b(sidfp_[a-z0-9_]+)\(' "$HEADER" | grep -oE 'sidfp_[a-z0-9_]+' | sort -u)"

case "$LIB" in
  *.dll)
    # The export directory lists one "[ordinal] name" row per symbol.
    actual="$(objdump -p "$LIB" | awk '/\[Ordinal\/Name Pointer\] Table/{f=1;next} f&&/^[[:space:]]*\[/{print $NF} f&&/^$/{if(n++)exit}' | sort -u)"
    ;;
  *.dylib)
    actual="$(nm -gU "$LIB" | awk '$2 ~ /^[TDBS]$/ {sub(/^_/, "", $3); print $3}' | sort -u)"
    ;;
  *)
    # The exclusion is done in awk, not grep: grep exits 1 when nothing is left,
    # and under set -e an empty export table then stopped the build with no message.
    actual="$(nm -D --defined-only "$LIB" | awk '$2 ~ /^[TDBVWRi]$/ && $3 !~ /^(_init|_fini|_edata|_end|__bss_start)$/ {print $3}' | sort -u)"
    ;;
esac

if [ "$expected" != "$actual" ]; then
  echo "sidfpbridge export table does not match sidfp_bridge.h:" >&2
  diff <(echo "$expected") <(echo "$actual") | sed -n 's/^</  missing: /p; s/^>/  unexpected: /p' >&2
  exit 1
fi

echo "Exports OK: $(echo "$expected" | wc -l | tr -d ' ') functions, matching sidfp_bridge.h."
