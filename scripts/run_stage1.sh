#!/bin/bash
# Headless-прогон godot_osm_render в песочнице: Xvfb + llvmpipe (OpenGL3, gl_compatibility).
# По умолчанию — автоматический режим (GOR_FLY=0): 4 ракурса + авто-выход.
# Переменные GOR_* прокидываются снаружи (GOR_CENTER_LAT, GOR_SELFTEST=1 и т.д.).
# Примечание: в песочнице нет xauth, поэтому xvfb-run не работает —
# Xvfb запускается напрямую на свободном дисплее.
set -e
source /home/z/my-project/scripts/env.sh
export LIBGL_ALWAYS_SOFTWARE=1
export GALLIUM_DRIVER=llvmpipe
export GOR_FLY=${GOR_FLY:-0}
# v0.87: GOR_GAME=1 стал умолчанием — CI-прогон рендерера должен явно
# выключать игровой режим, иначе вместо 4 ракурсов стартует меню игры.
export GOR_GAME=${GOR_GAME:-0}

DISP=$(( 90 + RANDOM % 20 ))
/usr/bin/Xvfb ":$DISP" -screen 0 1600x900x24 -nolisten tcp >/dev/null 2>&1 &
XVFB_PID=$!
trap 'kill $XVFB_PID 2>/dev/null || true' EXIT
for i in $(seq 1 30); do [ -e "/tmp/.X11-unix/X$DISP" ] && break; sleep 0.2; done
export DISPLAY=":$DISP"

cd /home/z/my-project/godot_osm_render
"$GODOT_BIN" --path . --rendering-driver opengl3
