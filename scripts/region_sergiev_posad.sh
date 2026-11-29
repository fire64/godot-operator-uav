#!/bin/bash
# Регион тестирования (смена полигона для выявления недоработок): Сергиев Посад,
# центр 56.310704N 38.130406E — Троице-Сергиева Лавра и центр города.
# Основной полигон разработки остаётся Ейск (GOR_CENTER_* по умолчанию в Main.cs).
# Использование: source scripts/region_sergiev_posad.sh
export GOR_CENTER_LAT=56.310704
export GOR_CENTER_LON=38.130406
# Радиус терраина: 0 = 1 z13-тайл (~2.7 км на этой широте, быстрый режим),
# 1 = 3x3 тайла (~8 км, полный полигон — медленнее, для финальных кадров).
export GOR_TERRAIN_RADIUS=${GOR_TERRAIN_RADIUS:-0}
export GOR_OSM_TIMEOUT=${GOR_OSM_TIMEOUT:-180}
