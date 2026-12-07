#!/bin/bash
# Прогон игры под Xvfb: меню (GOR_MENU_SHOT=1), автопрогон (auto) или
# боевой CI-сценарий (strike | bomb | fpv).
# ВНИМАНИЕ: без head/grep в пайплайне вывода — SIGPIPE убивает прогон до финала.
set -e
source /home/z/my-project/scripts/env.sh
export LIBGL_ALWAYS_SOFTWARE=1
export GALLIUM_DRIVER=llvmpipe
export GOR_FLY=1   # игра требует _fly=true (GOR_GAME=1 по умолчанию)
export GOR_STEAM_MOCK=1   # v0.97: mock-бэкенд Steam — [steam] вызовы в лог CI

MODE=${1:-auto}
LOG="/home/z/my-project/scripts/game_xvfb_$MODE.log"
if [ "$MODE" = "menu" ]; then
  # v0.99: GOR_SETTINGS_SHOT=1 — снимки вкладок настроек; MENU_SHOT не включаем
  # (его Quit(0) раньше уходил и срезал 4-й кадр — гонка двух снималок)
  if [ -z "$GOR_SETTINGS_SHOT" ] && [ -z "$GOR_PROGRESS_SHOT" ]; then export GOR_MENU_SHOT=1; fi
  TIMEOUT=240
else
  export GOR_GAME_AUTO="$MODE"   # auto | strike | bomb | fpv | training
  # v0.93: CI-прогоны летают в центральном z13-тайле; стример выключен —
  # фоновые достройки тайлов на пустом .cache зависают (гонка потоков,
  # тёплый кэш маскировал её с v0.8x). Троттлинг ОС llvmpipe тоже меньше.
  export GOR_STREAM=0
  # v0.93: медленный CI-хост (llvmpipe ~1 FPS) — боевой цикл bomb не сходится
  # в 420 с, поднимаем предохранитель
  export GOR_AUTO_LIMIT=900
  # v0.93: уроки появляются только при MissionsDone=0 — прошлые CI-прогоны
  # сохранили профиль; для training-сценария стартуем с чистого
  if [ "$MODE" = "training" ]; then
    rm -f "$HOME/.local/share/godot/app_userdata/godot_osm_render/drone_save.json"
  fi
  # v0.90: у llvmpipe замечена гонка стримера на TIMESCALE=20 именно в
  # штатном фото-сценарии (0 кадров → таймаут); на 8 — стабильно зелёный.
  # Боевые CI-сценарии на 20 проверены многократно — оставлены на 20.
  if [ "$MODE" = "auto" ] || [ "$MODE" = "training" ]; then
    export GOR_GAME_TIMESCALE=8
    # v0.93: свежий клон песочницы — llvmpipe компилирует пайплайны игрового
    # вида >14 мин (шейдерный кэш копится прогонами), поэтому 1600 с
    TIMEOUT=1600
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
