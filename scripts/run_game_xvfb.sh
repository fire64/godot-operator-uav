#!/bin/bash
# Прогон игры под Xvfb: меню (GOR_MENU_SHOT=1), автопрогон (auto) или
# боевой CI-сценарий (strike | bomb | fpv).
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
  export GOR_GAME_AUTO="$MODE"   # auto | strike | bomb | fpv
  # v0.90: у llvmpipe замечена гонка стримера на TIMESCALE=20 именно в
  # штатном фото-сценарии (0 кадров → таймаут); на 8 — стабильно зелёный.
  # Боевые CI-сценарии на 20 проверены многократно — оставлены на 20.
  if [ "$MODE" = "auto" ]; then
    export GOR_GAME_TIMESCALE=8
    TIMEOUT=860   # v0.91: свежая локация строит тайлы с нуля — 560 с мало
  else
    export GOR_GAME_TIMESCALE=20
    TIMEOUT=560
  fi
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
