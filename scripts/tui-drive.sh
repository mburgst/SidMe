#!/usr/bin/env bash
# Drive the real TUI inside a tmux pty and capture what it actually paints, so the
# screen can be inspected without a human watching it. Needs tmux.
#
#   ./scripts/tui-drive.sh 80 25              just the opening screen
#   ./scripts/tui-drive.sh 80 25 C Down Down  open the config screen and move down
#   ./scripts/tui-drive.sh 100 34 B M         open the browser and the manual path prompt
#   ./scripts/tui-drive.sh 100 40 B M /path/to/tune.sid Enter wait:5 I
#                                             load a tune, give it time, open the info screen
#   SIDFP_DRIVE_ARGS=/path/to/tune.sid ./scripts/tui-drive.sh 80 25 wait:3
#                                             start the player on a tune
#
# Key names are tmux send-keys names: C, Down, Enter, Escape, Space and so on.
# Anything tmux does not know as a key is typed literally. wait:N pauses N
# seconds without sending anything, for steps that block the UI (a tune load
# reads the HVSC databases, which is slow over a WSL /mnt mount).
set -u
APP_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/src/SidFpNet10Player/bin/Debug/net10.0"
COLS=${1:-80}
ROWS=${2:-25}
if [ $# -ge 2 ]; then shift 2; else shift $#; fi

# One session per run, so two drivers (or a driver and a human) never kill each
# other's session. Every target is an exact match ("=name"): tmux otherwise
# matches session names by prefix, so once sidfpdrive-1234 had exited its
# commands, and its exit trap, reached sidfpdrive-12345.
S="sidfpdrive-$$"
T="=$S:"

# Never against the user's own settings.json: the app saves it on every load and
# every applied setting, and a drive that loads a tune used to rewrite it. A copy
# seeds the sandbox, so a drive still starts from the user's setup. The variable
# goes on the command line rather than through export, because a tmux server
# that is already running gives a new session its own environment, not ours.
CFG="$(mktemp -d)"
REAL_CFG="${XDG_CONFIG_HOME:-$HOME/.config}/SidFpNet10Player/settings.json"
[ -f "$REAL_CFG" ] && cp "$REAL_CFG" "$CFG/"
trap 'tmux kill-session -t "=$S" 2>/dev/null; rm -rf "$CFG"' EXIT

# --no-resume unless SIDFP_DRIVE_ARGS says otherwise: the copied settings name the
# user's last tune, which the player reopens at startup, and a drive should start
# from the same screen every time. SIDFP_DRIVE_ARGS="" starts it plain.
tmux new-session -d -s "$S" -x "$COLS" -y "$ROWS" "cd '$APP_DIR' && SIDFP_CONFIG_DIR='$CFG' ./SidFpNet10Player ${SIDFP_DRIVE_ARGS---no-resume}"

# Wait for the first paint rather than a fixed time: a cold start right after a
# build, reading everything over a WSL /mnt mount, can take well over 4 s, and a
# snapshot of a blank pane makes every comparison after it meaningless.
for _ in $(seq 1 80); do
  if tmux capture-pane -t "$T" -p 2>/dev/null | grep -q '[^[:space:]]'; then
    break
  fi
  sleep 0.25
done
sleep 1

snap() {
  echo "======== $1 ($COLS x $ROWS) ========"
  tmux capture-pane -t "$T" -p | nl -ba -w2 -s'| '
  echo "----------------------------------------"
}

snap "initial"

for k in "$@"; do
  case "$k" in
    wait:*)
      sleep "${k#wait:}"
      snap "after $k"
      ;;
    *)
      tmux send-keys -t "$T" "$k"
      sleep 1.5
      snap "after $k"
      ;;
  esac
done
