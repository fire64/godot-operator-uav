#!/bin/bash
# CI локаций (v0.93.2): полный auto-CI на пресетах LocationCatalog через
# GOR_LOCATION — проверка что мир собирается и миссия выполняется не только
# на Горно-Алтайске. Вызовы: bash scripts/run_locations_ci.sh [сценарий]
# Сценарии запускаются последовательно (llvmpipe — один CPU).
set -u
cd "$(dirname "$0")/.." || exit 1
source /home/z/my-project/scripts/env.sh
LOC="${1:-auto}"
export GOR_LOCATION="$LOC"
echo "[loc-ci] сценарий=$LOC GOR_LOCATION=$GOR_LOCATION"
exec bash scripts/run_game_xvfb.sh "${2:-auto}"
