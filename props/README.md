# props: OBJ-модели (Ф7.3)

29 моделей в группах (`res://props/<группа>/<имя>/<имя>.obj`):

- **amenity/ (14)**: bbq, bench, bicycle_parking, binoculars, cafe_set,
  chair, drinking_water, fountain, kiosk, lounger, post_box, toilets,
  waste_basket, waste_disposal — точечные POI по amenity-тегам.
- **trees/ (3)**: deciduous, poplar, pine — natural=tree (963 в сцене),
  листва tintуется per-tree, alpha-scissor вырез крон.
- **infra/ (6)**: lamp (фонарь, головка — эмиссия ночью), pole_power
  (ЖБ СВ-95, траверса 8.98 м, провода считаются по модели), busstop
  (218 остановок), gate_swing + wicket (barrier=gate). Процедурные
  версии сохранены как фолбэк, если модели нет.
- **play/ (3)**: swing, slide, carousel — узлы leisure=playground
  (1–2 шт) и полигоны площадок (2–3 шт).
- **landmark/ (2)**: memorial_stela (historic=memorial/monument),
  water_tower (man_made=water_tower).
- **port/, beach/ (2)**: crane (man_made=crane), boat (на пляжах
  natural=beach/sand по хешу полигона).

Загрузчик: src/ObjLoader.cs (групповые пути v0.39, map_d → alpha-scissor,
грани без vt → UV (0,0)). Материалы: src/OsmMeshBuilder.PropMat —
Kd + map_Kd + vertex-color тинт, эмиссия головки фонаря ночью.
ТТХ и правила поставки: docs/props_request.md (17 новых моделей —
заявка yeysk_props_v1.zip, приняты v0.39).
