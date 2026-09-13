#!/usr/bin/env bash
# Drive the real TUI inside a tmux pty and capture what it actually paints, so the
# screen can be inspected without a human watching it. Needs tmux.
#
#   ./scripts/tui-drive.sh 80 25              just the opening screen
#   ./scripts/tui-drive.sh 80 25 C Down Down  open the config screen and move down
#   ./scripts/tui-drive.sh 100 34 B M         open the browser and the manual path prompt
#
# Key names are tmux send-keys names: C, Down, Enter, Escape, Space and so on.
set -u
APP="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/src/SidFpNet10Player/bin/Debug/net10.0/SidFpNet10Player"
COLS=${1:-80}; ROWS=${2:-25}; shift 2 || true
S=sidfpdrive

tmux kill-session -t $S 2>/dev/null
tmux new-session -d -s $S -x "$COLS" -y "$ROWS" "cd $(dirname $APP) && ./SidFpNet10Player"
sleep 4

snap() {
  echo "======== $1 ($COLS x $ROWS) ========"
  tmux capture-pane -t $S -p | nl -ba -w2 -s'| '
  echo "----------------------------------------"
}

snap "initial"

for k in "$@"; do
  tmux send-keys -t $S "$k"
  sleep 1.5
  snap "after $k"
done

tmux kill-session -t $S 2>/dev/null
