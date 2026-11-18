# Ассеты из Unity-рендера (архив content.zip, 2026-11-18)

Источник: upload/content.z01–.z03 + content.zip (сплит-архив ~129 МБ,
распаковка: `zip -s 0 content.zip --out full.zip && unzip full.zip`).
Рабочая копия: /tmp/my-project/assets_import/combined (не переживает
сandbox — распаковывать заново при необходимости). 249 МБ, 124 файла.

## Материалы (текстуры, albedo jpg 512–1408px + 3 normal-карты)

| Категория | Типы | Маппинг на наш рендер |
|---|---|---|
| Walls (19) | brick, brickplaster, cement_block, concrete, glass, granite, limestone, marble, metal, metal_plates, mirror, plaster, plastic, porcelain_stoneware, stone, tiles, timber_framing, vinyl, wood; normal: brick/concrete/plaster | buildingwall/* (1:1: brick, concrete, glass, plaster, stone, wood, metal) + новые типы в BuildingSpec.WallMatKey |
| Roofs (12) | concrete, copper, glass, grass, gravel, lead, metal, plastic, roof_tiles, slate, tar_paper, wood, zinc | buildingroof/*: tile→roof_tiles, slate, metal_seam→metal, bitumen→tar_paper, concrete, gravel + новые (copper/zinc/lead) |
| Roads/surface (21) | asphalt, cobblestone, compacted, concrete, concrete_plates, dirt, fine_gravel, granite, grass, grass_paver, gravel, ground, metal, paved, paving_stones, pebblestone, rock, sand, sett, stone, unpaved, wood | roadsurface/* — прямое покрытие surface=* из RoadSpec |
| Roads/type | bridge, cycle_lane, footway, path, sidewalk | sidewalk/велодорожки — доп. вариантам Ф4.2 |
| Barriers | surface: brick/concrete/gabion/granite/metal/plastic/stone/wood…; Types/hedge | barriersurface/* 1:1; hedge — объёмный куст (Ф7.4) |
| Inustrial/Types (14) | advertising, chimney, crane, flagpole, lighthouse, manhole, mineshaft, mount, pier, pipeline, storage_tank, street_cabinet, surveillance, water_tap | текстуры для man_made (пирсы/танки v0.14) |
| Railway (22) | balast, rail, sleeper, catenary, platform, tunnel, subway_* | будущая ЖД-фаза (77 путей в кеше, сейчас не рендерятся) |
| Parking | asphalt, parking, parking_marking, paved | парковки (amenity=parking) |

Water: текстур нет (остаётся sea.tres v0.20). RoadMarking: 0 — разметка
у нас геометрия (v0.19.2) ✓.

## Пропы (12 OBJ, метры, parametric, MTL+map_Kd, 300–1500 вершин)

bbq, bench, bicycle_parking, binoculars, chair, drinking_water,
fountain, lounger, post_box, toilets, waste_basket, waste_disposal —
категория amenity. Деревья/фонари/ЛЭП в архиве НЕТ (генерировать или
брать CC0 — Ф7.3/7.4).

## Чего не хватает до цели (Фаза 7)

1. Трава/песок для террейна — использовать Roads/surface/grass + sand.
2. Деревья, лампы, опоры ЛЭП — нет моделей.
3. Окна/двери фасадов — нет текстур (процедурная геометрия Ф7.2).
4. Облака — нет.

## План подключения

- v0.21: пересобрать materials/*.tres на новые альбедо+normal,
  терраин GOR_TERRAIN=texture (grass/sand), конверсия в png/webp
  (jpg 1408px → ~1024 webp, экономия 60 %) — цель < 80 МБ в проекте.
- v0.23: ObjLoader.cs (v/vn/vt/f + mtl map_Kd → ArrayMesh) на этих 12
  пропах; раскладка по amenity=* узлам кеша Ейска (bench/waste_basket
  уже в POI v0.15 — заменить примитивы).
