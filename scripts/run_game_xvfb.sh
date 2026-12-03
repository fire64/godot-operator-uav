#!/bin/bash
# Прогон игры под Xvfb: меню (GOR_MENU_SHOT=1) или автопрогон (GOR_GAME_AUTO=1).
# Использование: run_game_xvfb.sh menu | auto
# ВНИМАНИЕ: без head/grep в пайплайне вывода — SIGPIPE убивает прогон до финала.
set -e
source /home/z/my-project/scripts/env.sh
export LIBGL_ALWAYS_SOFTWARE=1
export GALLIUM_DRIVER=llvmpipe
export GOR_FLY=1   # игра требует _fly=true (GOR_GAME=1 по умолчанию)

MODE=${1:-auto}
LOG="/home/z/my-project/scripts/game_xvfb_$MODE.log"
if [ "$MODE" = "menu" ]; then
  export GOR_MENU_SHOT=1
  TIMEOUT=240
else
  export GOR_GAME_AUTO=1
  export GOR_GAME_TIMESCALE=20   # llvmpipe ~1 FPS: ускоряем сценарий
  TIMEOUT=560
fi

DISP=$(( 90 + RANDOM % 20 ))
/usr/bin/Xvfb ":$DISP" -screen 0 1600x900x24 -nolisten tcp >/dev/null 2>&1 &
XVFB_PID=$!
trap 'kill $XVFB_PID 2>/dev/null || true' EXIT
for i in $(seq 1 30); do [ -e "/tmp/.X11-unix/X$DISP" ] && break; sleep 0.2; done
export DISPLAY=":$DISP"

cd /home/z/my-project/godot_osm_render
set +e
timeout $TIMEOUT "$GODOT_BIN" --path . > "$LOG" 2>&1
CODE=$?
set -e
echo "=== godot exit=$CODE ==="
grep -E "\[game|\[game-auto|\[audio|\[shot" "$LOG" | tail -20
exit 0
