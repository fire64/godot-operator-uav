#!/bin/bash
# CI-прогон реплея GPX-трека (v0.96): мир строится на GOR_CENTER_LAT/LON,
# камера прокручивает трек GOR_REPLAY_TRACK (снимки раз в GOR_REPLAY_SHOT_SEC),
# по завершении трека godot завершается с кодом 0 (файл не читается — 1).
# ВНИМАНИЕ: без head/grep в пайплайне вывода — SIGPIPE убивает прогон до финала.
set -e
source /home/z/my-project/scripts/env.sh
export LIBGL_ALWAYS_SOFTWARE=1
export GALLIUM_DRIVER=llvmpipe
export GOR_FLY=1        # игра требует _fly=true (GOR_GAME=1 по умолчанию)
export GOR_STREAM=0     # как в auto-CI: стример выключен (гонка на пустом кэше)
export GOR_REPLAY_TRACK=${GOR_REPLAY_TRACK:?}
export GOR_REPLAY_SPEED=${GOR_REPLAY_SPEED:-10}
export GOR_REPLAY_SHOT_SEC=${GOR_REPLAY_SHOT_SEC:-15}

DISP=$(( 90 + RANDOM % 20 ))
/usr/bin/Xvfb ":$DISP" -screen 0 1600x900x24 -nolisten tcp >/dev/null 2>&1 &
XVFB_PID=$!
trap 'kill $XVFB_PID 2>/dev/null || true' EXIT
for i in $(seq 1 30); do [ -e "/tmp/.X11-unix/X$DISP" ] && break; sleep 0.2; done
export DISPLAY=":$DISP"

LOG=/home/z/my-project/scripts/replay_ci.log
cd /home/z/my-project/godot_osm_render
set +e
timeout ${CI_TIMEOUT:-800} "$GODOT_BIN" --path . > "$LOG" 2>&1
CODE=$?
set -e
echo "=== godot exit=$CODE ==="
grep -E "\[game|\[shot" "$LOG" | tail -20
exit 0
