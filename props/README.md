# props: OBJ-модели (Ф7.3 + Ф8)

66 моделей в группах (`res://props/<группа>/<имя>/<имя>.obj`):

## Партия №1 — v0.39 (заявка yeysk_props_v1.zip, 17 шт)

- **amenity/ (14)**: bbq, bench, bicycle_parking, binoculars, cafe_set,
  chair, drinking_water, fountain, kiosk, lounger, post_box, toilets,
  waste_basket, waste_disposal — точечные POI по amenity-тегам.
- **trees/ (3)**: deciduous, poplar, pine — natural=tree (963 в сцене),
  листва tintуется per-tree, alpha-scissor вырез крон.
- **infra/ (6 + 4)**: lamp (фонарь, головка — эмиссия ночью), pole_power
  (ЖБ СВ-95, траверса 8.98 м), busstop (218 остановок), gate_swing +
  wicket (barrier=gate); Ф8: cell_tower (mast, 89), lift_gate
  (шлагбаумы + ж/д переезды), sign_ped (переходы), sign_give_way
  (give_way/stop), hydrant (239), transformer_box (узлы+подстанции).
- **play/ (3)**: swing, slide, carousel — узлы leisure=playground
  (1–2 шт) и полигоны площадок (2–3 шт).
- **landmark/ (2 + 6)**: memorial_stela (memorial/monument), water_tower;
  Ф8: chimney_stack (52, масштаб по height), flagpole (27), statue
  (artwork + memorial bust/statue), observation_tower / light_tower
  (tower:type), lighthouse, tank_silo (storage_tank/silo).
- **port/, beach/ (2 + 3)**: crane (34), boat; Ф8: lifeguard_tower,
  life_ring_stand, turnstile, chain_line (линии barrier=chain).

## Партия №2 — v0.40 (заявка yeysk_props_v2.zip, 37 шт, Ф8)

- **infra/ (18)**: atm, billboard, block_barrier, buffer_stop, cctv_cam
  (на стойке 3.5 м), city_column (advertising=column/totem),
  fire_water_tank (emergency=water_tank), info_board (tourism=
  information/viewpoint), smoking_bin, taxi_sign, traffic_camera
  (speed_camera), traffic_light (узлы + переходы с crossing=
  traffic_signals).
- **park/ (6)**: amusement_ride (узлы + центры полигонов), bandstand,
  bike_station (bicycle_rental), fitness_rig (fitness_station),
  picnic_table, table_tennis.
- **power/ (1)**: pylon_35 — ВЛ 35-110 кВ (power=line порталы, провода
  по точкам 15.5/17.6 м).
- **beach/ (4)**: lifeguard_tower (emergency=lifeguard), life_ring_stand,
  turnstile (barrier=turnstile), chain_line (barrier=chain, тайлы).

Загрузчик: src/ObjLoader.cs (групповые пути v0.39, map_d → alpha-scissor,
грани без vt → UV (0,0)). Материалы: src/OsmMeshBuilder.PropMat —
Kd + map_Kd + vertex-color тинт, эмиссия головки фонаря ночью.
Простые замены — таблица PoiPropTable в OsmMeshBuilder (24 позиции);
процедурные версии сохранены как фолбэк, если модели нет.
ТТХ: docs/props_request.md (v1) и docs/props_request_v2.md (v2, 37
позиций — заявка yeysk_props_v2.zip, приняты v0.40).
