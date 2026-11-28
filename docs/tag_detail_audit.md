# Аудит тег-детализации (Ф16.4) — глубокая дифференциация всех объектов

База: **190 904** тегированных элемента из 9 OSM-кэшей проекта (Ейск ×7 листов, Казань, Москва) — майнинг `scripts/mine_tags.py` + `scripts/mine_tags2.py` (частоты в `download/f16_4/tagfreq.json`, полные срезы `values_full.txt`). Инвентаризация кода — обход всех диспетчеров `src/*.cs` (BuildCore, BuildPoiNode, PoiPropTable, LanduseStyle, BarrierSpec, RoadSpec, BuildingSpec, NotImplementedLog, BuildOsmLabels). Сверка значений — [OSM Wiki](https://wiki.openstreetmap.org/wiki/Map_Features) (Key:shop, Tag:shop=outpost, Key:amenity, Key:leisure, Tag:leisure=sauna, Key:healthcare, Tag:healthcare=laboratory, Key:military, Tag:man_made=works, Key:aeroway, Tag:aeroway=hangar, Key:checkpoint...).

Статусы: ✅ есть · ↪️ фолбэк (рендерится упрощённо) · 🆕 нет — предложение · 🏷️ только подпись · 📄 журнал (nilog/notimplemented).

## 1. Сводка по категориям

| Ключ | Объектов | Значений | Покрытие | Главные пробелы |
|---|---:|---:|---|---|
| building | 78 466 | 63 | ✅ все рендерятся корпусами | boathouse/greenhouse/container/grandstand/railway_car/houseboat/ship — без спец-геометрии; ruins/construction выглядят как обычные корпуса |
| barrier | 33 916 | 22 | ✅ 20 значений | metal_detector (2), sally_port (2) |
| highway | 22 586 | 28 | ✅ классы и мебель | corridor (13 ways), raceway (1); kerb-узлы без геометрии (610) |
| amenity | 8 805 | 113 | ✅ ~55 значений | car_wash 74, node-объекты без геометрии (shopfront только на зданиях) |
| shop | 5 184 | 134 | ↪️ витрины на зданиях + подписи | **node shop=* ничего не строит**; ПВЗ shop=outpost 295 |
| landuse | 3 871 | 20 | ↪️ 12 значений покрашены | residential 975, commercial 425, industrial 299, retail 175, garages 68, construction 30, religious 20 — **не красятся и не логируются** |
| railway | 2 051 | 29 | ✅ основные | halt 6, derail 2; facility (rels) 12 |
| office | 902 | 39 | 🏷️ только подписи | node office=* без геометрии |
| power | 942 | 12 | ✅ 6 значений | switchgear 8, generator 4, compensator 4, converter 3, cable 34 (политика) |
| man_made | 1 253 | 43 | ✅ ~28 значений | **works 42**, quay 4, dovecote 3, obelisk 2, water_well 2, campanile 2, heat_exchange_station 4, monitoring_station 4 |
| leisure | 1 982 | 30 | ✅ ~20 значений | **sauna 32**, amusement_arcade 21 (label), marina 1, dog_park 6, escape_game 7, trampoline_park 4 |
| public_transport | 970 | 4 | ↪️ stop_position → знак | **platform: 467 именованных без подписи** |
| natural | 14 061 | 20 | ✅ деревья/поверхности | tree_stump 8, earth_bank 18, shrubbery 4 |
| tourism | 1 864 | 17 | ✅ объемы/пропы | **chalet 18**, caravan_site 4, picnic_site 1, aquarium 2 |
| historic | 429 | 17 | ✅ мемориалы | **cannon 6, citywalls 12, ruins 9, tomb 9**, wayside_shrine 1, obelisk→man_made |
| military | 44 | 7 | 🏷️ только landuse=military | **checkpoint 14, parade_ground 12, obstacle_course 4, range 2, base 4** |
| aeroway | 316 | 8 | ✅ 6 значений | **hangar 20 (way) — не строится**, terminal 2, aerodrome 2 |
| craft | 189 | 27 | 🏷️ только подписи | node craft=* без геометрии |
| waterway | 182 | 7 | ✅ ribbon | **boatyard 7**, waterfall 2, fairway 2 |
| emergency | 599 | 11 | ✅ 6 значений | emergency_ward_entrance 4, ambulance_station 2, water_rescue 1, fire_service_inlet 1 |
| healthcare | 14 | 3 | 🏷️ подписи | laboratory 9 — лабораторный бокс? |
| place | 56 | 9 | 🏷️ подписи | sea 6, island 1 — на рельефе |
| aerialway | 0 | 0 | — | wiki-полнота: gondola/cable_car/chair_lift (данных в кэшах нет) |

## 2. Матрицы предложений (значение · частота · статус · план)

### WP-A (P0) — Точки продаж и уличная мини-инфраструктура узлов (~750 объектов)

| Значение | Частота | Статус | План |
|---|---:|---|---|
| `shop=outpost` (ПВЗ Wildberries/Ozon/Яндекс) | 295 | 🆕 | Павильон ПВЗ (4×3×2.8): брендовый цвет по `brand=*` (WB — красный, Ozon — синий, Яндекс — жёлтый), логотип-табличка `name`, постамат-приставка у 30% |
| `shop=*` node (любое из 134) | 4 889 | 🆕 | Generic-киоск-бокс с витриной и вывеской: 3 прототипа (food: bakery/condimone/convenience; retail: clothes/electronics; services: hairdresser/tailor/repair) + `cuisine`-независимая палитра по типу |
| `amenity=car_wash` | 74 | 🆕 | Мойка: арка-портал 6×4 + цистерна, мокрая плита |
| `amenity=vending_machine` + `vending=*` | 114 | ↪️ | Подтипы: `vending=parking_tickets` → паркомат с рогом, `coffee` → кофейный автомат с стаканомчиком, `cigarettes` → закрытый автомат, `water` → кулер |
| `amenity=bicycle_repair_station` | 5 | 🆕 | Стенд с подвесом и насосом (props/park) |
| `amenity=motorcycle_parking` | 5 | 🆕 | Рамка-стойка мото + 2 мотоцикла-силуэта |
| `amenity=security_booth` / `checkpoint` | 6 | 🆕 | Будка охраны 2×2×2.5 с окном и прожектором |
| `amenity=luggage_locker` | 4 | 🆕 | Стена камер хранения (сетки ячеек) |
| `amenity=telephone` | 3 | 🆕 | Таксофон-столбик с козырьком |
| `amenity=photo_booth` | 2 | 🆕 | Кабина фотобудки |
| `amenity=compressed_air` | 2 | 🆕 | Компрессор-тумба со шлангом |
| `amenity=grit_bin` | 4 | 🆕 | Жёлтый ящик-солебункер |
| `amenity=payment_terminal` / `money_transfer` | 17 | ↪️ | Уже есть проп; + баннер-сервис |
| `shop=gas` / `shop=fuel` node | 2 | 🆕 | Топливная колонка (1 насос) |

### WP-B (P0) — Зонирование кварталов (~2 500 полигонов)

| Значение | Частота | Статус | План |
|---|---:|---|---|
| `landuse=residential` | 975 | 🆕 | Подложка тёплого серо-бежевого (α 0.35) + редкая трава |
| `landuse=commercial` / `retail` | 600 | 🆕 | Подложка прохладного серого + торговые павильоны-шаблоны у пустых полигонов |
| `landuse=industrial` | 299 | 🆕 | Подложка буро-серого + инвентарь (еврофура-силуэт, контейнер) |
| `landuse=garages` | 68 | 🆕 | Регулярная сетка гаражных боксов по полигону (2.5×5) |
| `landuse=construction` | 30 | 🆕 | Забор-сетка по периметру + кран + плита |
| `landuse=religious` | 20 | 🆕 | Подложка камня + дорожки к алтарю |
| `landuse=institutional` / `plant_nursery` | 5 | 🆕 | Подложки (лёгкие) |

### WP-C (P1) — Промышленность, порты, авиация, военные (~150 объектов)

| Значение | Частота | Статус | План |
|---|---:|---|---|
| `man_made=works` (именованные заводы) | 42 | 🆕 | Производственный цех: пилообразная крыша (v0.72 Sawtooth!), трубы, конвейер-галерея |
| `aeroway=hangar` | 20 | 🆕 | Ангар: арочный пролёт 30×40×12, ворота-створки, `building`-палитра |
| `military=checkpoint` | 14 | 🆕 | КПП: будка + шлагбаум + блоки + прожектор |
| `military=parade_ground` | 12 | 🆕 | Плац: бетонная плита с разметкой «строя» |
| `military=base` / `training_area` / `range` | 8 | 🆕 | Ограждение + вышка; range — земляной вал и мишени |
| `man_made=quay` | 4 | 🆕 | Причальная стенка: вертикальный бетон с кнехтами |
| `waterway=boatyard` | 7 | 🆕 | Стапель/эллинг: слип-плита в воду + кильблоки |
| `aeroway=terminal` / `aerodrome` | 4 | 🆕 | Здание аэровокзала (стекло 1 этаж) / подпись+ограждение |
| `power=switchgear` / `generator` / `converter` / `compensator` | 19 | 🆕 | Будка распределительного щита / дизель-контейнер с выхлопом |
| `military=obstacle_course` | 4 | 🆕 | Полоса препятствий: стенка-бревно-сетка |

### WP-D (P1) — История, культура, отдых (~90 объектов)

| Значение | Частота | Статус | План |
|---|---:|---|---|
| `leisure=sauna` | 32 | 🆕 | Банный сруб с трубой и крыльцом; `sauna:type`? |
| `tourism=chalet` | 18 | 🆕 | Домик с покатой крышей до земли + балкон-навес |
| `historic=citywalls` | 12 | 🆕 | Крепостная стена по линии: кладка + зубцы через 3 м |
| `historic=tomb` | 9 | 🆕 | Склеп/надгробие: плита + стела, `religion`-стили |
| `historic=ruins` | 9 | 🆕 | Руины: стены с рваным верхом (шум по длине) + щебень |
| `historic=cannon` | 6 | 🆕 | Пушка на лафете (props/landmark) |
| `leisure=dog_park` | 6 | 🆕 | Сетка-ограждение + стойка-агит + бумажник |
| `leisure=escape_game` / `trampoline_park` / `bowling_alley` / `amusement_arcade` | 35 | 🏷️ | Подписи уже есть; + вывеска-неон на фасад |
| `leisure=marina` | 1 | 🆕 | Мостки-пирсы + стоянка лодок на прицепах |
| `tourism=picnic_site` / `caravan_site` | 5 | 🆕 | Стол+навес / домики-прицепы рядами |

### WP-E (P1) — Природа и вода (~45 объектов)

| Значение | Частота | Статус | План |
|---|---:|---|---|
| `natural=earth_bank` | 18 | 🆕 | Обрыв: юбка-уступ по линии с бурой текстурой |
| `natural=tree_stump` | 8 | 🆕 | Пень: обрубок с трещинами (props/trees) |
| `natural=shrubbery` | 4 | 🆕 | Живая изгородь-шар по полигону |
| `waterway=waterfall` | 2 | 🆕 | Белая лента + пена-партиклы у основания |
| `waterway=fairway` | 2 | 🆕 | Пунктир красно-белых буёв по линии |
| `emergency=water_rescue` / `fire_service_inlet` | 2 | 🆕 | Пост спасателей (вышка+лодка) / люк с красной крышкой |

### WP-F (P2) — Подписи, вывески, полировка (~700 объектов)

| Значение | Частота | Статус | План |
|---|---:|---|---|
| `public_transport=platform` + name | 467 | 🏷️ | Включить в BuildOsmLabels (сейчас подписи нет!) |
| `railway=halt` | 6 | 🆕 | Навес + скамья на существующей платформе |
| `historic=heritage` | 46 | 🏷️ | Золотая табличка ОКН на фасад здания |
| `office=*` node | 902 | 🏷️ | Табличка-вывеска на стене ближайшего здания (перенос подписи в 3D) |
| `craft=*` node | 189 | 🏷️ | Аналогично office |
| `healthcare=laboratory` | 9 | 🏷️ | Бокс с красным крестом-подписью |
| `amenity=arts_centre/courthouse/townhall/events_venue/community_centre` | 82 | 🏷️ | Колонна-флаг у входа + вывеска |
| `man_made=campanile/obelisk/water_well/dovecote/heat_exchange_station/monitoring_station` | 17 | 🆕 | Колокольня-узкая башня / обелиск / сруб-колодец / голубятня / ТП-будка / метео-будка |
| `barrier=metal_detector` / `sally_port` | 4 | 🆕 | Рамка металлодетектора / арка-калитка в стене |
| `railway=derail` | 2 | 🆕 | Сбрасыватель-клин у рельса |
| `building=boathouse/greenhouse/container/grandstand/railway_car/houseboat` | 82 | ↪️ | Спец-палитры: greenhouse — стекло, container — гофра, houseboat — на воде |
| `place=sea/island` | 7 | 🏷️ | Подпись на рельефе/воде |
| `emergency=ambulance_station/emergency_ward_entrance` | 6 | 🆕 | Подпись + знак «Приёмное» |
| `amenity=parking_space` | 10 | ↪️ | Разметка одиночного места |

### WP-G (P3) — Wiki-полнота и политика журнала

- `aerialway` (gondola/cable_car/chair_lift/mixed_lift) — в кэшах 0 объектов, но поддержка должна появиться до encounters ( wiki [Key:aerialway](https://wiki.openstreetmap.org/wiki/Key:aerialway)); оценить при первом появлении.
- `power=cable` (34) — подземный: политика «молча игнорировать» (не nilog); надземный `location=overhead` → опоры.
- `shop=vacant`, `railway=proposed/construction` — пропуск без nilog (уже так? проверить и закрепить тестом).
- kerb-узлы (`barrier=kerb` node, 610): `kerb=flush/lowered` — без геометрии; `kerb=raised` — мини-бордюр 0.15 м.
- «Мусорные» значения (`amenity=gaming club`, `tourism=anexcity@mail.ru`, `craft=shoemaker;clockmaker`) — нормализация: split по ';', пропуск e-mail-значений, отметка в nilog как «нестандартное значение».

## 3. Критерии приёмки

1. Каждый новый объект: selftest-строка (геометрия существует, высоты в границах, nilog не растёт) + строка в атласе `GOR_TEST_POIS=1` (новый — по образцу `GOR_TEST_ROOFS`, 2 ряда×10).
2. Поддержанные значения удаляются из notimplemented.txt на Ейске/Казани (цель: amenity/shop/man_made/military/aeroway/historic nilog → 0 записей по WP-значениям).
3. Wiki-сверка каждого значения перед реализацией (страница Key:/Tag: указывается в описании PR).
4. Бренд-цвета ПВЗ — только по `brand` из кэша, без хардкода названий, которых нет в данных.

## 4. Оценка объёма

Пакет | Объектов закрывается | Новых прототипов | Приоритет
--- | ---: | ---: | ---
WP-A | ~750 | 12 | P0
WP-B | ~2 500 | 7 | P0
WP-C | ~150 | 10 | P1
WP-D | ~90 | 10 | P1
WP-E | ~45 | 6 | P1
WP-F | ~700 | 12 | P2
WP-G | — | политика | P3
