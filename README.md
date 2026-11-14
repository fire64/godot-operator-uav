# godot_osm_render

Рендер данных OpenStreetMap на движке **Godot 4 (.NET / C#)**.
Проект развивается поэтапно; состояние и планы — в [`docs/tasks.md`](docs/tasks.md).

## Этап 1 — ландшафт из карты высот + спутниковые снимки ✅

- **Высоты**: тайлы [Mapbox Terrain-RGB](https://docs.mapbox.com/data/tilesets/reference/mapbox-terrain-rgb-v1/)
  (`@2x.pngraw`, 512×512). Декодирование: `h = -10000 + ((R·256² + G·256 + B) · 0.1)` метров.
- **Текстура**: тайлы `mapbox.satellite` (z15), склейка, обрезка точно по bbox ландшафта,
  уменьшение до 2048×2048, мипмапы.
- **Меш**: равномерная сетка 513×513 вершин (билинейный ресемплинг карты высот),
  нормали через центральные разности, UV привязан к север-западному углу bbox.
- **Сцена**: процедурное небо, направленный свет с тенями, камера (3 ракурса),
  HUD с координатами и диапазоном высот.
- **Скриншоты**: автоматически сохраняются в `screenshots/` на прогоне.

Демо-регион по умолчанию — Алтай (49.78°N, 86.65°E, зона примера terrain-тайла из ТЗ):
3×3 тайла z13 (~9.4 × 9.4 км), спутник z15 (12×12 тайлов).

## Запуск

```bash
godot --path .   # окно 1600×900, прогон завершается сам после скриншотов
```

Под Sandbox есть headless-обёртка (`scripts/env.sh`, `scripts/run_stage1.sh`
в корне рабочего каталога песочницы — в репозиторий не входят).

Параметры (переменные окружения, `GOR_*`): `GOR_CENTER_LAT`, `GOR_CENTER_LON`,
`GOR_TERRAIN_ZOOM`, `GOR_TERRAIN_RADIUS`, `GOR_SATELLITE_ZOOM`, `GOR_TEXTURE_SIZE`,
`GOR_MESH_RESOLUTION`, `GOR_HEIGHT_SCALE`.

## Токены Mapbox

Для terrain-rgb и спутниковых тайлов нужен бесплатный токен
([account.mapbox.com/access-tokens](https://account.mapbox.com/access-tokens/)).
Файл ищется в трёх местах (первое найденное):

1. путь из переменной окружения `GOR_TOKENS_FILE`;
2. `secrets/mapbox_tokens.json` рядом с `project.godot` (в git не попадает);
3. `~/.gor/mapbox_tokens.json` (на Windows — `%USERPROFILE%\.gor\mapbox_tokens.json`).

Содержимое:

```json
{ "tokens": [ "pk.eyJ1Ijoi...", "pk.eyJ1Ijoi..." ] }
```

Токенов может быть несколько — при HTTP 429 автоматически берётся следующий.
Кэш тайлов — `GOR_CACHE_DIR` (по умолчанию `.cache/tiles` рядом с проектом).
Высоты terrain-rgb нужны всегда, поэтому без токена загрузка тайлов не стартует;
спутниковый слой можно отключить (`GOR_NOTEX=1`), но не высоты.

## Структура

```
src/
  Main.cs               — сцена, пайплайн этапа 1, Web Mercator, скриншоты
  TileFetcher.cs        — HTTP-загрузчик тайлов: кэш, ретраи, фолбэк токенов
  TerrainData.cs        — декод terrain-rgb, сборка карты высот, ресемплинг
  MeshBuilder.cs        — ArrayMesh из сетки высот
  SatelliteStitcher.cs  — склейка спутниковых тайлов
  ImageLoader.cs        — PNG/JPEG по магическим байтам
docs/
  tasks.md              — задачи и стадии
  devlog.md             — журнал разработки
  architecture.md       — как устроен пайплайн
  recovery.md           — восстановление окружения песочницы
  logs/                 — логи прогонов
screenshots/            — скриншоты прогонов
```

## Технические решения

- Рендерер `gl_compatibility` (OpenGL3) — работает на программном Mesa llvmpipe под Xvfb (Vulkan в песочнице недоступен).
- Godot 4.7 API-особенности учтены (`TexUV`, `Rect2I`, инстанс-методы `LoadPngFromBuffer`).
- Токены и кэш намеренно вынесены из репозитория.
