# Архитектура этапа 1

## Пайплайн данных

```
GOR_TOKENS_FILE (JSON с pk-токенами Mapbox)
        │
        ▼
┌──────────────────┐   terrain-rgb z13 @2x.pngraw (512px, RGBA)
│  TileFetcher     │──────────────► TerrainData.BuildGrid
│  (кэш+ретраи+    │                  │ декод h=-10000+(RGB·0.1)
│   фолбэк токенов)│                  │ сборка 3×3 → 1536² float
└──────────────────┘                  │ билинейный ресемплинг → 513×513
        │                             ▼
        │   satellite z15 .png (JPEG!)   MeshBuilder → ArrayMesh
        ├──────────────► SatelliteStitcher (12×12 → 3072²)
        │                        │ CropToBbox (точная обрезка)
        │                        ▼
        │                  Resize 2048² Lanczos + мипмапы → ImageTexture
        ▼
Main.cs: WorldEnvironment + ProceduralSky + DirectionalLight(тени)
         + Camera3D (3 ракурса) + MeshInstance3D(материал с albedo)
         → автоскриншоты PNG → Quit()
```

## Системы координат
- Мировая сцена: X — на восток, Z — на юг, Y — вверх; 1 юнит = 1 метр.
- UV: (0,0) — северо-западный угол bbox, совпадает с верхним левым углом склеенного снимка.
- Web Mercator: тайлы `x/2^z`, `y/2^z`; метраж тайла `40075016.686·cos(lat)/2^z` (изотропно).

## Ключевые формулы
- Terrain-RGB: `h[м] = -10000 + (R·256² + G·256 + B)·0.1`.
- lat/lon ↔ тайлы: `x = (lon+180)/360·2^z`; `y = (1 − ln(tan φ + sec φ)/π)/2 · 2^z`.

## Переменные окружения (GOR_*)
| Переменная | По умолчанию | Смысл |
|---|---|---|
| GOR_CENTER_LAT / GOR_CENTER_LON | 49.78 / 86.65 | центр региона (Алтай) |
| GOR_TERRAIN_ZOOM | 13 | зум terrain-rgb |
| GOR_TERRAIN_RADIUS | 1 | радиус в тайлах (3×3) |
| GOR_SATELLITE_ZOOM | 15 | зум спутника |
| GOR_TEXTURE_SIZE | 2048 | итоговая текстура |
| GOR_MESH_RESOLUTION | 513 | вершин по стороне |
| GOR_HEIGHT_SCALE | 1.0 | вертикальное преувеличение |
| GOR_TOKENS_FILE | secrets/mapbox_tokens.json | токены (вне git) |
| GOR_CACHE_DIR | /home/z/my-project/tile_cache | кэш тайлов (вне git) |
| GOR_SHOT_DIR | res://screenshots | куда класть скриншоты |
| GOR_MIPMAPS / GOR_UNSHADED / GOR_TONEMAP / GOR_CULL / GOR_NOTEX / GOR_SHADOWS / GOR_TESTPLANE / GOR_BUILDER | 1/0/aces/back/0/1/0/arrays | диагностика рендера |

## Известные особенности Godot 4.7 (C#)
- `Mesh.ArrayType.TexUV`; `Rect2I`/`Vector2I` (заглавная I); `SurfaceTool.SetUV`.
- `Image.LoadPngFromBuffer`/`LoadJpgFromBuffer` — инстанс-методы, возвращают `Error`.
- **Фронт-грани — clockwise winding** (причина «невидимого меша» дня 1).
- Спутниковые тайлы `v4/mapbox.satellite/...png` отдаются как JPEG — определяем формат по магическим байтам.

## Ограничения этапа 1
- Ландшафт конечен (по краям видна «дымка» неба).
- Один материал/текстура на весь ландшафт; LOD-чанкирование — кандидат в этап 3+.
- Меркатор-искажение внутри региона не компенсируется (для 9×9 км пренебрежимо).
