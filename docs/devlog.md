# Журнал разработки

## 2026-11-14 — Этап 1: ландшафт из terrain-rgb + спутниковые снимки ✅

### Окружение
- Установлен **.NET 8 SDK 8.0.428** → `/home/z/my-project/tools/dotnet` (вне git, переживает перезапуск песочницы).
- Установлен **Godot 4.7.2-stable .NET (mono)** с официального релиза godotengine/godot → `tools/godot/`.
- Рендер: **Xvfb + Mesa llvmpipe** (OpenGL 4.5 Core, software). Vulkan ICD в песочнице нет → рендерер `gl_compatibility`.
- `xvfb-run` в песочнице неработоспособен (нет `xauth`, нет sudo) → скрипт запускает `Xvfb -ac` напрямую (`scripts/run_stage1.sh`).

### Что сделано
- Скелет Godot-проекта на C#: `project.godot` (gl_compatibility, 1600×900), `src/Main.tscn`, `godot_osm_render.csproj` (Godot.NET.Sdk/4.7.2, net8.0).
- `src/TileFetcher.cs` — HTTP-загрузчик тайлов Mapbox: дисковый кэш (`GOR_CACHE_DIR`), 3 ретрая, фолбэк на второй токен, параллельная загрузка (12 потоков).
- `src/TerrainData.cs` — декод Terrain-RGB: `h = -10000 + (R·256² + G·256 + B)·0.1` м; сборка карты высот из пачки тайлов @2x (512 px/тайл); билинейный ресемплинг в сетку 513×513; масштаб Меркатора `40075016.686·cos(lat)/2^z` м/тайл.
- `src/MeshBuilder.cs` — ArrayMesh (вершины+нормали через центральные разности+UV+индексы) и диагностический вариант через SurfaceTool (`GOR_BUILDER=surftool`).
- `src/SatelliteStitcher.cs` — склейка спутниковых тайлов, обрезка точно по bbox ландшафта (`Main.CropToBbox`), resize до 2048×2048 (Lanczos) + мипмапы.
- `src/ImageLoader.cs` — PNG/JPEG по магическим байтам (спутниковые тайлы приходят JPEG при расширении .png!).
- `src/Main.cs` — пайплайн: сцена (ProceduralSky, DirectionalLight с тенями, Camera3D, HUD), загрузка, меш, 3 ракурса камеры, автоскриншоты, автозавершение.
- Скрипты: `scripts/env.sh` (окружение), `scripts/run_stage1.sh` (сборка+прогон+скриншоты), `scripts/verify_shots.py` (проверка «не пустые ли»), `scripts/fetch_godot.sh`.
- Документация: README, tasks, recovery, architecture, logs.

### Результаты финального прогона (10.7 с, exit 0)
- terrain-тайлы: **9/9** (z13, 3×3), кэш после первого прогона;
- сетка 513×513, шаг **18.5 м**, высоты **1726…4447 м** (Алтай, 49.78°N 86.65°E);
- спутник: **144/144** (z15, 12×12), пропущено 0;
- текстура 2048×2048, меш 263169 вершин / 524288 треугольников;
- скриншоты 1600×900: `stage1_pose1_overview`, `stage1_pose2_oblique`, `stage1_pose3_topdown` + дебаг-превью (`debug_heightmap`, `debug_satellite_stitched`) в `screenshots/`;
- верификация `verify_shots.py`: PASS по всем.

### Проблемы и решения
1. **NuGet/API Godot 4.7 отличается от 4.3–4.4**: `Mesh.ArrayType.TexUV` (не `TexUv`), `Rect2I` (не `Rect2i`), `Image.LoadPngFromBuffer/LoadJpgFromBuffer` — инстанс-методы, возвращающие `Error`. Решение: разбор GodotSharp.dll через `ilspycmd` (запуск с `DOTNET_ROLL_FORWARD=LatestMajor`).
2. **`xauth` отсутствует** → отказ от `xvfb-run`, прямой `Xvfb -ac`.
3. **Главный баг дня: невидимый меш.** Симптом: небо и HUD рисуются, террейн нет; AABB валидный, NaN нет, даже SurfaceTool не помогал. Диагностика через красный PlaneMesh показала, что 3D-геометрия рендерится. Причина: в Godot фронт-грани — **clockwise** winding, у меша был CCW → весь террейн отсекался back-face culling'ом. Решение: переворот индексов (a,b,c)/(b,d,c). Часть промежуточных «экспериментов» ничего не меняла из-за того, что при ошибке сборки запускалась старая DLL — теперь перед прогоном всегда контролируется `Build succeeded`.
4. Пересвет снега в ACES при энергии 1.3 → снижены `LightEnergy` до 1.1, `AmbientLightEnergy` до 0.8; Ground-цвета неба осветлены под «дымку».
5. Камера ракурса №2 оказалась внутри склона (первый снимок — белый пересвет) → поднят offset до (−0.35E, 0.30E, 0.55E) + guard «не ниже земли+250 м».

### Выводы для следующих этапов
- Кэш тайлов работает (повторный прогон: 32–63 мс на пачку вместо секунд).
- Прогон целиком ≈ 5–11 с; llvmpipe тянет 524k треугольников при 1600×900.
- Диагностические переключатели `GOR_*` (см. architecture.md) оставлены в коде.
