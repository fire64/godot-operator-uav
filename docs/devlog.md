# Журнал разработки

## 2026-12-03 — v0.87.0: меню, звук, камера ближе, GOR_GAME=1 по умолчанию ✅

Пожелания пользователя после v0.86: GOR_GAME по умолчанию 1; камера ближе
к дрону; звуки дрона и окружающего мира; главное меню с фоновым артом;
в игре отключить OSM-миникарту (перекрывала игровой HUD).

### Что сделано

- **GOR_GAME=1 по умолчанию** (Main.cs): игра — основной режим приложения;
  `GOR_GAME=0` — режим разработки рендерера. `scripts/run_stage1.sh`
  теперь явно выставляет `GOR_GAME=0`, чтобы CI-прогон рендерера не
  стартовал игровое меню.
- **Главное меню** (`src/Game/MainMenu.cs`, CanvasLayer layer=40): фон —
  сгенерированный арт `assets/menu/menu_bg.png` (1440×720 → 1344×768 PNG;
  первый файл от генератора оказался JPEG с расширением .png — Godot
  выдавал valid=false, конвертирован PIL в настоящий PNG). Заголовок
  «ОПЕРАТОР БПЛА», кнопки «НАЧАТЬ ПОЛЁТ»/«ПРОДОЛЖИТЬ» и «ВЫХОД», строка
  профиля пилота, подсказка управления, версия. В меню камера медленно
  облетает площадку; симуляция стоит, звук приглушён (`SetPaused`).
  Esc в меню — «Продолжить»; с доски квестов новая кнопка «Меню (пауза)»
  (событие GameHud.MenuRequested). Автопрогоны меню не показывают.
  Проверка вёрстки: `GOR_MENU_SHOT=1` → screenshots/menu_preview.png.
- **Звук** (`src/Game/GameAudio.cs` + `assets/audio/*.wav`, генератор
  `scripts/gen_audio.py`, numpy-синтез, 10 сэмплов): мотор дрона — 3D-источник
  на корпусе (pitch 0.82–1.37 и громкость −20…−4 дБ по газу/скорости,
  холостой ход 0.18, стоп при крушении/паузе); ветер — 2D-слой (громкость
  −34…−8 дБ от ветра/скорости/высоты, лёгкий дрейф pitch); город — дальний
  трафик-фон −18 дБ + два 3D-эмиттера «проезда машин» в 60–240 м от дрона
  (pitch 0.8–1.2, пере-размещение каждые 5–16 с); одиночные: затвор, клик
  UI, квест выполнен/провален, крушение, батарея. Лупы — `edit/loop_mode=1`
  в .import + рантайм-страховка (AudioStreamWav.Forward, mono 16-bit).
- **Камера от 3-го лица ближе к дрону** (GameRoot.UpdateCamera): дистанция
  9–17 м → 5.6–8.8 м (5.6 + min(3.2, v·0.22)), высота 3.6 → 2.4 м.
- **Миникарта/компас/координаты/кнопка настроек** — не создаются и не
  показываются в GameMode (`_fly && !GameMode`), игровой HUD чист.

### Проверки

- `dotnet build` — OK; `GOR_SELFTEST=1` — все проверки пройдены (без изменений).
- `GOR_GAME_AUTO=smoke` headless — exit 0: поиск-квест засчитан (d=36 м,
  AGL 31), RTH, посадка, профиль сохранён; сэмплы подгружаются без ошибок.
- `GOR_GAME_AUTO=1` под Xvfb — exit 0, кадры game_auto_1/2/3 обновлены;
  `GOR_MENU_SHOT=1` — menu_preview.png (фон+кнопки+профиль на месте).

## 2026-12-03 — v0.86.0: игра «Оператор БПЛА» (GOR_GAME=1) — физика, квесты, камеры, экономика ✅

Пользователь: «На основе этого рендера OSM разработай игру: Оператор БПЛА.
С реалистичным управлением, переключением вида от первого и третьего лица,
процедурной генерацией квестов и всем необходимым для игры».

### Что сделано (новая папка `src/Game/`, ~3.3k строк)

- **`DronePhysics.cs`** — модель «камерного дрона» в GPS-режиме (Mode 2):
  наклон корпуса → ускорение (тяга ⊥ диску, g·tan(tilt)), квадратичное
  сопротивление по **воздушной** скорости (полёт по ветру быстрее, против —
  медленнее; висение GPS-удержание почти гасит дрейф — самоутверждено
  тестом), GPS-торможение при нулевых стиках, команда вертикальной скорости,
  рыскание, спорт-режим (45°/27 м/с). Батарея: ~10 мин висения, расход растёт
  от набора высоты/скорости/ветра; 0 % → моторы глохнут → падение. Детерминизм
  (без ГСЧ в Step) — порывы ветра синусоидами от времени.
- **`WorldCollision.cs`** — коллизии без рейкаста по 4M вершин: следы зданий
  (building/building:part, незамкнутые и roof/entrance — скип) в сетке 48 м +
  point-in-polygon, высота height → levels·3.2 → 5 м (парсер «24 м»/мусора),
  верх = min(рельеф следа)+h; проверка стены по курсу (AheadSurface).
- **`QuestSystem.cs`** — процедурная генерация из OSM-данных региона:
  мишени — поимённые POI-узлы (tourism/historic/leisure/amenity/…), здания
  с именем или адресом; маршруты — реальные дороги (7 классов, длина ≥600 м).
  Пять типов: **photo** (радиус + окно высот 25–170), **delivery** (висение
  <6 м, 3 с, забрать/доставить), **search** (зона на радаре + снимок),
  **patrol** (последовательные точки вдоль дороги), **race** (ворота на
  время, золото/серебро/бронза). Сложность от уровня: цели, радиусы, лимит
  времени, ветер, ночь (уровень ≥4). Seed-детерминизм; защита от вечного
  цикла на бедных данных (nullStreak > count·4 → break).
- **`DroneController.cs`** — процедурный квадрокоптер без ассетов (корпус,
  лучи, моторы, винты с вращением, LED перед/зад, лыжи, gimbal с FPV-камерой),
  интеграция физики шагами ≤0.05 с, посадка/крушение по удару (скорость,
  вертикальная, стена), события LowBatteryRth/BatteryDead/CrashHappened,
  PD-автопилот (перелёт с навигационной скоростью, RTH с набором 60 м AGL,
  точное снижение и посадка; найден и выправлен знак крена — огрех дал
  автоколебания ±100 м, поймал трассировка).
- **`GameHud.cs`** — вёрстка кодом: панель квеста, телеметрия (ALT/AGL,
  скорости, батарея-бар, ветер-стрелка, дистанция до базы, режим), компас,
  стики Mode 2 (_Draw), радар с базой/целями/зоной поиска, уведомления,
  вспышка фото, баннеры, доска квестов + магазин апгрейдов.
- **`GameRoot.cs`** — оркестратор: площадка (ровная точка без застройки в
  радиусах от центра), ввод Mode 2 + мышь (X — рыскание, Y — подвес),
  три вида (FPV / погоня с дистанцией от скорости / станция оператора с
  телевиком 3–55°), жизненный цикл квестов (таймеры, висение доставки,
  патруль/гонка, награды), крушения и замена дрона, батарея-свап на базе,
  ночь/день квестов через `Main.SetGameDaytime`, сохранение профиля.
  **`GOR_GAME_AUTO`**: автопрогон «взлёт → фото-квест (FPV-снимки) → RTH →
  посадка → кадры → Quit(0)» + `=smoke` (headless, без снимков) и трассировка
  фаз раз в 10 с.
- **`GameSave.cs`** — профиль оператора: деньги/XP/уровень
  (1+sqrt(xp/120)), апгрейды батарея+20 %/тир, тяга+8 %/тир, оптика +6 м
  радиуса, награды по типу квеста × уровень, JSON save/load в user://.
- **`GameSelfTest.cs`** — ~30 проверок: висение, разгон до MaxSpeed (±15 %),
  GPS-торможение <2 м/с за 4 с, набор/снижение ±20 %, рыскание, монотонность
  и норма расхода батареи, дрейф при ветре (малый — GPS удерживает), полёт
  по/против ветра, спорт-режим, падение без моторов, детерминизм траектории,
  коллизии (квадрат/вырез L/высоты из тегов/мусорный height), генератор
  (состав, дистанции, патруль ≥4 точек, детерминизм seed), экономика
  (уровни, награды, покупки, JSON круг-трип, битый JSON → дефолт).
- **Интеграция в `Main.cs`** (точечно): флаг `GameMode` (`GOR_GAME=1`),
  дефолт региона для игры — Горно-Алтайск (Москва-Сити в игре не влезает
  в 4 ГБ песочницы — как и в рендере), `GOR_FLY` форсится в 1 (Main._Process
  ведёт небо/стриминг), GOR_PICK по умолчанию 0, в блоке `_fly` — ветка
  спавна GameRoot (fly.FlyEnabled=false; камерой управляет игра, стриминг
  следует за ней), `SetGameDaytime(hour)`, самотест игры в RunSelfTest
  через делегат Check.

### Проверки
- `dotnet build` — 0 ошибок; `GOR_SELFTEST=1` — **ВСЕ ПРОВЕРКИ ПРОЙДЕНЫ**
  (700 OK, из них ~35 новых игровых; EXIT=0).
- `GOR_GAME_AUTO=smoke` (headless, Горно-Алтайск, res 257): полный сценарий
  EXIT=0 — взлёт, 2 засчитанных снимка (Промсвязьбанк, d=74/32 м, AGL 56–58),
  квест завершён (done=True, награда в профиль), RTH 70 с, посадка, свап
  батареи, NRE=0; `drone_save.json` записан.
- `GOR_GAME_AUTO=1` под Xvfb+llvmpipe: кадры game_auto_1_takeoff /
  game_auto_2_fpv_shot / game_auto_3_landing + game_photo_* — визуально
  проверены (HUD, дрон, город).
- Попутные фиксы: двойное объявление _autoTraceT; сетка коллизий AddToCell
  static→instance; ternary в интерполяции; camera не передавалась в GameRoot
  (NRE в UpdateCamera) — всё поймано прогонами до коммита.


## 2026-11-29 — v0.85.1 (Deduplication/3D): дедупликация внешних контуров для `relation` outline (Останкино) и геометрическое покрытие `building:part`

- **Поддержка `relation` outline/part в `type=building` (`src/OsmMeshBuilder.cs`)**:
  - `BuildCore` теперь собирает не только `way`-члены, но и `relation`-члены `type=building` (`relOutlineRelIds`, `relPartRelIds`). На Останкинской башне (`rel 21547934`) `outline` задан как `relation 3440930` (`building=tower, height=540`), который раньше не скрывался и перекрывал все 200 деталей башни.
  - Внешний `outline` (`way` или `relation`) скрывается **только если в данных присутствует хотя бы один `part`** этого отношения; сам объект остаётся в `OsmData` для адресных табличек и пикера.
- **Умный `DeduplicatePartedBuildings` и включение по умолчанию (`src/OsmMeshBuilder.cs`, `src/Main.cs`)**:
  - `GOR_DEDUP_PARTS` включён по умолчанию (`1` вместо `0`) во всех путях загрузки и стриминга.
  - Для `building` без `type=building` внешний контур удаляется при точном совпадении узлов ИЛИ при покрытии `>= 45%` его площади **наземными** (`MinHeight <= 0.5 м`) `building:part` внутри полигона. Одиночные приподнятые части (`min_height > 0.5 м`, например барабаны/купола церкви) и мелкие пристрои (`< 45%`) базовый `building` не удаляют.
- **Проверка**: `dotnet build` — 0 ошибок; `GOR_SELFTEST=1` — **все проверки пройдены** (контрольные точки: Останкинская башня + церковь/колокольня в Киеве).

## 2026-11-29 — v0.85.0 (OSM/3D-Buildings): фикс пропадания ярусов и малых деталей `building:part` (колокольня 50.455622, 30.521862)

- **Приоритет тегов высоты в `BuildingSpec.Parse` (`src/BuildingSpec.cs`)**:
  - Исправлен порядок разбора: метровая высота (`building:height`, `height`) теперь всегда имеет приоритет над этажностью (`building:levels`, `levels`, `building:max_level`, `max_level`), а также поддержан тег `building:min_height`.
  - Ранее ярусы колокольни Михайловского собора (`way 452220677` с `height="27 m"`, `min_height="12 m"`, `building:levels="3"` и `way 452220678` с `height="35 m"`, `min_height="26 m"`, `building:levels="1"`) получали `Height = 9.6 м` / `3.2 м` из `building:levels`, `MinHeight` зажимался к `8.6 м` / `2.2 м`, и вся средняя часть здания проваливалась внутрь нижнего яруса, оставляя в воздухе верхний барабан (`min_height="34 m"`).
- **Малые архитектурные детали `building:part` и дедупликация (`src/OsmMeshBuilder.cs`)**:
  - В `BuildBuilding` для `building:part` снижен минимальный порог площади с `2.0 м²` до `0.05 м²` (и для купольных крыш `minDomeArea = 0.25 м²`), чтобы не отбрасывались главка/фонарь (`way 452220681`, `1.69 м²`, `roof:shape=onion`), пилястры (`way 452231924..452231951`, `0.14–0.28 м²`) и колонны портиков.
  - В `DeduplicatePartedBuildings` добавлена защита: базовый `building` не удаляется, если совпадающий по узлам `building:part` приподнят (`MinHeight > 0.5 м`).
- **Проверка**: `dotnet build` — 0 ошибок; `GOR_SELFTEST=1` — **все проверки пройдены**, включая регрессионные и интеграционные тесты по ярусам колокольни, главке `< 2 м²`, пилястре `< 0.2 м²` и дедупликации с `min_height > 0.5`.

## 2026-11-29 — v0.84.2 (UI/Signage): разделение плавающих подписей (`osm_labels`) и 3D-табличек/адресов (`osm_signs`)

- **Независимые контейнеры и переключатели (`src/Main.cs`, `src/SignageBuilder.cs`, `src/SettingsMenu.cs`)**:
  - Все 3D-таблички (синие адресные таблички на фасадах из `BuildAddressLabels`, вывески магазинов, таблички памятников и остановок из `SignageBuilder.Build`) теперь монтируются в отдельный узел `osm_signs` и управляются чекбоксом **«3D-вывески и адресные таблички (GOR_SIGNS)»** (`SetSignsVisible`).
  - В узле `osm_labels` оставлены только плавающие подписи (`place`, `POI`, `улиц` из `BuildOsmLabels`), управляемые чекбоксом **«Плавающие подписи (улицы, площади, POI)»** (`GOR_NO_LABELS` / `L` / `SetLabelsVisible`).
- **Проверка**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **все проверки пройдены**.

## 2026-11-29 — v0.84.1 (Signage-polish): центрирование адресной таблички над входом, уменьшенный шрифт и защита от пересечения с окнами/дверьми

- **Адресные таблички (`src/Main.cs`, `BuildAddressLabels`)**:
  - Убрано боковое смещение `sideShift`: при наличии `entrance` табличка центрируется строго над входом (`pos = g[idx]`), а без него — по центру длиннейшей стены.
  - Высота поднята до **`2.95 м`** (`plateH = 0.44 м`, низ на `2.73 м`) — строго выше проёмов дверей (`<= 2.60 м`) и окон 1-го этажа (`<= 2.50 м`).
  - Уменьшен `PixelSize` (`<= 0.0070f`, с автоматическим подгоном `(plateW * 0.86f) / (len * 21.5f)`), чтобы текст `"номер, улица"` всегда помещался с полями внутри синей плашки (`HorizontalAlignment.Center`, `VerticalAlignment.Center`).
- **Вывески (`src/SignageBuilder.cs`)**: аналогичный авто-подгон шрифта (`<= 0.0068f`) под ширину плашки.
- **Проверка**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **все проверки пройдены**.

## 2026-11-29 — v0.84.0 (Visual-fix): фикс видимости синих адресных плашек (`CustomAabb`), разведение процедурных дверей и окон, точная посадка табличек на памятниках

- **Синие адресные плашки и вывески (`src/SignageBuilder.cs`, `src/Main.cs`)**:
  - Найдена причина исчезновения синих плашек при наличии текста (`f2fa14a7`): на `MultiMeshInstance3D` (`addr_plates`, `sign_plates_*`) стоял `VisibilityRangeEnd = 240f`, который Godot считал от `(0,0,0)` вместо позиций инстансов, плюс не был задан `CustomAabb`. Убрал `VisibilityRangeEnd` с `MultiMeshInstance3D` и добавил расчёт точного `CustomAabb` по охвату всех инстансов.
  - В `BuildAddressLabels` увеличена читаемость (`plateH = 0.56 м`, `PixelSize = 0.0105`), добавлено боковое смещение на длинных стенах (`>= 8 м`), как на `Screenshot_5.jpg`.
- **Пересечение окон и дверей (`src/OsmMeshBuilder.cs`)**:
  - `AddDoor` (процедурная дверь на самом длинном крае здания) перенесён ДО `AddRingWalls` и регистрирует координаты двери в `_curDoorPositions`.
  - Проверка `IsNearDoor` (с порогом `±0.90 м`) добавлена во все проходы `AddWallWindows` (фото-окна, рамы, подоконники, стекло).
- **Памятники и стелы (`src/OsmMeshBuilder.cs`, `src/SignageBuilder.cs`)**:
  - `landmark/memorial_stela` и `landmark/statue` теперь ориентируются лицом (`-Z`) к ближайшей дороге (вместо случайного угла `Hash01`) с сохранением угла в `Result.MonumentAnchors`.
  - Для `memorial_stela.obj` табличка перенесена точно на переднюю ступень постамента (`baseY = 0.54 м`, `fwdOff = 1.20 м`, `height = 0.32 м`, `PixelSize = 0.0044`), в соответствии с `Screenshot_7.jpg` и рамкой на `8f2e7ecb`.
- **Проверки**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **все проверки пройдены** (+тест `v0.84: addr_plates без VisibilityRangeEnd и с CustomAabb`), живой прогон Москва-Сити (`адресных 737 + вывесок 240`), `EXIT=0`.

## 2026-11-29 — v0.83.1 (Signage-fix): снятие лимита 500 на адресные таблички (`4000`), сортировка к центру и защита от `NodeIds == null`

- **Причина отсутствия табличек на домах (пример: Быково, `Way 1416811332`, 2249 зданий)**:
  - В `BuildAddressLabels` (`src/Main.cs`) стоял жёсткий лимит `GOR_MAX_ADDR_LABELS = 500` без сортировки — брались только первые 500 зданий в массиве OSM, а остальные ~78% домов оставались без табличек.
  - Лимит по умолчанию поднят до **`4000`**, добавлена сортировка по расстоянию от центра тайла, защита от `w.NodeIds == null` (при отсутствии `NodeIds` в кэше), центрирование таблички на кромке с ограничением ширины до `86%` длины стены и масштабированием `PixelSize` под узкие фасады.
- **Проверка**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **все проверки пройдены** (+тест `v0.83.1: BuildAddressLabels ставит 600/600 табличек`).

## 2026-11-29 — v0.83.0 (Signage): починка 3D-табличек и приведение к эталонам из Unity (адреса, памятники, мемориалы)

- **Адресные таблички (`src/Main.cs`, `BuildAddressLabels`)**:
  - Синяя эмалированная полоса вынесена **наружу от стены** (`+ fwd * 0.06 м` вместо вдавливания внутрь `- 0.035 м`), а `Label3D` размещён на `+ fwd * 0.038 м` перед плашкой без Z-fighting.
  - Формат текста переведён на `"{номер}, {улица}"` (`addr:housenumber` + `addr:street`), размер шрифта исправлен с 4-метрового (`PixelSize = 0.085`) на аккуратный `PixelSize = 0.0085 / FontSize = 36` с шириной плашки `1.0–4.4 м`.
- **Вывески и памятники (`src/SignageBuilder.cs`)**:
  - Для памятников/бюстов/мемориалов (`historic=monument|memorial`) и вывесок добавлен `ForwardOffset` (`0.35–0.56 м`), чтобы таблички и надписи располагались на лицевой грани постаментов/стен, а не внутри 3D-модели.
  - Добавлена поддержка `OsmWay`-полигонов с `historic=memorial|monument` (центроид) и перенос строк `AutowrapMode.WordSmart` + светлая/золотистая палитра как на эталонах Unity.
  - На `MultiMeshInstance3D` явно проброшены `MaterialOverride`, `CastShadow = Off` и увеличена дальность видимости до `220–240 м`.
- **Проверки**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **все проверки пройдены** (+тест `v0.83: SignageBuilder way-мемориал, ForwardOffset и MaterialOverride`).

## 2026-11-29 — v0.82.0: zoom спутника в настройках, разведение окон/дверей и догрузка неполных OSM-объектов

- **Zoom спутниковых тайлов в настройках (`src/RenderSettings.cs`, `src/SettingsMenu.cs`, `src/Main.cs`)**:
  - Добавлен параметр `SatelliteZoom` (`GOR_SATELLITE_ZOOM`, `z12–z17`, по умолчанию `15`) и слайдер в меню настроек `SettingsMenu` с сохранением в `render_settings.json`.
- **Разведение окон и дверей на зданиях (`src/OsmMeshBuilder.cs`)**:
  - Предварительный сбор узлов `entrance=*` / `door=*` в `DoorPositions` (`[ThreadStatic] _curDoorPositions` для потокобезопасности фоновой сборки).
  - В `AddShopfronts` и `AddWallWindows` (первый этаж `y0 < bottomY + 3.0 м`) добавлена проверка `IsNearDoor` — окна и витрины не рисуются поверх дверей и козырьков.
  - Исправлено центрирование окон (`start = (L - ((count - 1) * step + w)) * 0.5f`) и ограничена ширина `w <= step - 0.35f` для исключения наложения соседних окон на коротких стенах.
- **Догрузка неполных домов и водоёмов через OSM API (`src/OsmData.cs`)**:
  - Добавлены `FindIncompleteBuildingAndWater` и `CompleteMissingBuildingAndWaterAsync`: после загрузки `bbox` выявляются `building`/`building:part`/`waterway`/`natural=water` с отсутствующими узлами, путями или вложенными отношениями и догружаются через `/api/0.6/nodes?nodes=...`, `/api/0.6/way/{id}/full` и `/api/0.6/relation/{id}/full` с пересчётом `Geometry` и записью в кэш.
- **Проверки**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **все проверки пройдены** (+тест `v0.82: SatelliteZoom, IsNearDoor и FindIncompleteBuildingAndWater`).

## 2026-11-29 — v0.81.0 (fixes): фильтр рендера landuse, провода power-only, nested relations, roof:height от площади и динамическая подсветка окон

- **Фильтр рендера местностей (`src/OsmMeshBuilder.cs`)**:
  - Добавлен `ShouldRenderLanduse(tags)`: в меш `lAcc` строятся только природные зоны (`natural=*`, `forest/grass/meadow/village_green/plant_nursery`), пляжи (`sand/beach/resort/water_park`) и спорт/парки (`park/garden/pitch/playground/track/stadium/golf_course/...`). Для `residential`, `commercial`, `industrial`, `garages`, `construction` и т.д. рендер полигона отключён, но сохранены `StoreLanduseRing` и `EmitLanduseInventory` для будущей семантики NPC/спавна.
- **Провода только по тегам `power` (`src/OsmMeshBuilder.cs`)**:
  - Удалена процедурная генерация столбов и проводов вдоль городских дорог без тегов `power`; в `BuildPowerLines` оставлены реальные `power=line|minor_line`.
- **Вложенные `relation` members (`src/OsmMeshBuilder.cs`)**:
  - Добавлен рекурсивный `CollectRelationWays` (глубина до 4, защита от циклов `visitedRels`, инверсия роли `inner`): теперь мультиполигоны с `member type="relation"` корректно разворачиваются и рендерятся.
- **Высота крыш без `roof:height` (`src/BuildingSpec.cs`, `src/OsmMeshBuilder.cs`)**:
  - В `DefaultRoofHeight` / `ResolveRoofHeight` добавлен расчёт от площади поверхности основания крыши (`areaScale = sqrt(baseArea)`) с минимальным клампом по форме (и поправлен сдвиг подземных зданий `layer < 0` с учётом высоты крыши).
- **Подсветка окон и фонарей при смене суток (`src/OsmMeshBuilder.cs`, `src/DynamicSky.cs`, `src/Main.cs`)**:
  - Добавлены `OsmMeshBuilder.SetNightEmission(lit, factor)`, `DynamicSky.CycleState.WindowFactor` (плавное включение 18:30–19:30, выключение 05:30–06:30) и `Main.SetNightLightsVisible`: при переходе с вечера/ночи на день кэшированные материалы окон (`_glassNight`, `_windowPhotoMats`), витрин (`_shopfrontMat`) и ночные фонари корректно гаснут.
- **Проверки**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **все проверки пройдены** (+комплексный тест 5 фиксов); Ейск под Xvfb+GL: `[power] опор 9 OSM + 0 уличных, пролётов 8`, `land=15216`, `EXIT=0`.

## 2026-11-29 — v0.80.0 (UI): фикс закрытия карты (M/Esc), зум до z16 и круглая мини-карта

- **Фикс закрытия карты и меню настроек (`src/Main.cs`)**:
  - Узел `Main` переведён в `ProcessMode = ProcessModeEnum.Always` (с паузой `_Process` при `GetTree().Paused`), благодаря чему `Main._Input` продолжает получать нажатия `M` и `Esc` при открытой карте или меню настроек (раньше дерево ставилось на паузу и блокировало `_Input` самого `Main`).
- **Увеличение карты до z16 (`src/MapOverlay.cs`)**:
  - Поднят `MaxZoom` с `13` до `16` (подсказка и зум колесом `z4–z16`).
- **Круглая мини-карта (`src/MiniMap.cs`, `src/Main.cs`)**:
  - Добавлен круглый радар-виджет `160×160` в правом верхнем углу HUD (`SubViewport` с круглой шейдерной маской, тайлами OSM z15 из общего кэша `tile_cache/map`, отметкой севера `N` и стрелкой направления камеры в центре).
  - Под мини-картой размещены компас (`_compassLabel`), точные координаты (`_coordsLabel`) и кнопка «Настройки (O)».
- **Проверки**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **все проверки пройдены** (+тест `UI/Map: MaxZoom == 16 и точность LatLonToPx на z16`).

## 2026-11-28 — v0.79.0 (UI): меню настроек, счётчик FPS, чистка HUD, фикс Escape/M и кэша карты

- **HUD и управление картой (`src/Main.cs`)**:
  - Убрана громоздкая текстовая раскладка клавиш (`_hint`) из верхнего UI; в строку статуса добавлен живой **счётчик FPS**.
  - При открытии карты (`MapOverlay`) нижний UI (`_info`) автоматически скрывается и восстанавливается при закрытии.
  - Исправлен баг `Escape`: при закрытых оверлеях `Escape` больше **не открывает карту** (передаётся `FreeFlyCamera`); повторное нажатие `M` скрывает карту без очистки сцены.
- **Меню настроек (`src/RenderSettings.cs`, `src/SettingsMenu.cs`)**:
  - Модальное окно настроек (клавиша `O`/`F10` или кнопка «Настройки (O)» под компасом): динамическая подгрузка (`GOR_STREAM`), трава и её плотность/дальность, подписи и 3D-вывески, авто/ПТ/пешеходы, тени, туман, время суток, погода, небо.
  - Сохранение в `render_settings.json` в каталоге кэша и автоматическое применение при последующих запусках (с приоритетом явных env-флагов CLI).
- **Кэш тайлов карты (`src/MapOverlay.cs`, `src/TileFetcher.cs`)**:
  - Убрана потеря тайлов при смене зума в момент загрузки; битые ответы удаляются из дискового кэша (`InvalidateCache`) и `_queued`; URL без `{token}` (OSM) больше не пропускаются при пустом списке токенов.
- **Проверки**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **все проверки пройдены** (+тест `UI/Settings: RenderSettings Save/Load roundtrip`).

## 2026-11-28 — v0.78.0 (Ф16.10): динамическое время суток, погода и процедурное небо (`DynamicSky.cs`)

- **Модуль `src/DynamicSky.cs`**:
  - **Процедурный sky-шейдер (`shader_type sky`)**: градиент дня/заката/ночи, диск и ореол солнца/луны, ночные звёзды и облака с ветровым дрейфом; режимы `GOR_SKY=volumetric|layered|static|physical` (6-шаговый рейтмарч в `volumetric`, FBM-слой в `layered`) с авто-понижением `volumetric → layered` при `FPS < 22`.
  - **Непрерывный цикл суток (`GOR_DAYTIME=auto|hh:mm`, `GOR_DAYTIME_SPEED`)**: 9 ключевых точек (ночь/рассвет/день/закат) со smoothstep-интерполяцией солнца, неба, ambient, тумана и флага ночной засветки `IsNightLights`.
- **Интеграция в `Main.cs`**:
  - Плавный **6-секундный lerp** при смене погоды (новый хоткей `Shift+W`: `Clear → Overcast → Rain → Fog`) и синхронизация с `T` (`CycleTimePreset`) и эмиттером дождя.
- **Проверки**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **все проверки пройдены** (+тест `Ф16.10`); живой прогон Ейска с `GOR_SKY=volumetric GOR_DAYTIME=19:15 GOR_WEATHER=overcast` под Xvfb+GL: 0 шейдерных ошибок, 4 кадра, `EXIT=0`.

## 2026-11-28 — v0.77.0 (Ф16.9): жители города — пешеходы по тротуарам, зебры и группы у остановок/скамеек

- **Модуль `src/LivingCity.Pedestrians.cs` (`LivingCity`)**:
  - **4 процедурных силуэта** (`GetPedestrianMesh(0..3)` — куртка, длинное пальто, ветровка, рюкзак) с палитрой одежды (`InstanceColor`) и батчингом через `MultiMeshInstance3D` с дистанционным куллингом (`VisibilityRangeEnd = 420 м` / `360 м`).
  - **Поведение**: ходьба со скоростью `1.1–1.6 м/с` по склеенным тротуарам и пешеходным дорожкам (`BuildPedestrianPaths`), остановка перед переходами `traffic_signals`/`crossing` на красный цикл (`4.0 с`), стоячие группы у остановок `bus_stop`/`tram_stop` (1–3 чел.) и скамеек `bench` (1–2 чел.).
  - Управление: `GOR_PEDS=1|0`, `GOR_PED_COUNT` (по умолчанию `260` на путях + до `90` у POI).
- **Интеграция с `OsmMeshBuilder.cs` и `LivingCity.cs`**:
  - Сбор `pedSegs` из `footway`/`pedestrian`/`path`/`steps`/`living_street` и смещённых тротуаров `sidewalk=left|right|both`, проекция узлов `traffic_signals`/`crossing` и сбор `PedHangouts`.
- **Проверки**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **все проверки пройдены** (+тест `Ф16.9`); Ейск: `[living] авто:220 автоб:48 тролл:0 трамв:0 реч:16 пеш:350`, `EXIT=0`.

## 2026-11-28 — v0.76.0 (Ф16.8): трафик с учётом дорожной разметки (`lanes`, `turn:lanes`, стоп-линии)

- **Парсинг и центры полос (`src/RoadSpec.cs`)**:
  - В `RoadSpec.Spec` добавлены `LanesForward`, `LanesBackward`, `TurnLanes` (`lanes:forward`, `lanes:backward`, `turn:lanes`, `turn:lanes:forward`).
  - Реализован `RoadSpec.ComputeLaneCenters(Spec)` для двусторонних и односторонних дорог в точном соответствии с разметкой `ComputeLines` (без смещения относительно осевой и краевых линий).
- **Lane-граф и поведение (`src/LivingCity.cs`, `src/OsmMeshBuilder.cs`)**:
  - Расширены `TrafficSegment` и `TrafficPath` (`ForwardLanes`, `BackwardLanes`, `TurnLanes`, `SignalDists`); добавлена проекция `highway=traffic_signals|stop` на пути (`ProjectSignals`, радиус `14 м`, дедупликация `>= 25 м`).
  - В `LivingCityNode`: распределение машин по полосам, плавное перестроение перед концом сегмента по `turn:lanes` (`Dist > TotalLen * 0.78`), соблюдение дистанции в своей полосе (`< 10.5 м` замедление, `< 6.5 м` остановка) и торможение у стоп-линий светофоров/знаков `stop` (выдержка `3.5 с`).
- **Проверки**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **все проверки пройдены** (+2 теста `Ф16.8`: `RoadSpec.ComputeLaneCenters` и разведение встречных полос + стоп-линия); Красная площадь: `[living] авто:220 автоб:48 тролл:6 трамв:32`.

## 2026-11-28 — v0.75.0 (Ф16.6): общественный транспорт — парсинг route-отношений, движение с остановками и маршруты на щитах

- **Модуль `src/PublicTransit.cs`**:
  - Парсинг `route=bus|trolleybus|tram` (`type=route`, PT v2): склейка последовательных `way`-членов в связные полилинии маршрутов (разворот встречных сегментов, порог разрыва `85 м`), проекция узлов `stop`/`platform` в `StopDists` и сбор номеров маршрутов по остановкам (`StopRoutes`).
- **Интеграция с `LivingCity.cs` и `SignageBuilder.cs`**:
  - Добавлены `TrafficKind.Bus` и `TrafficKind.Trolleybus` (`BuildBusMesh` с панорамными окнами, табло маршрута и штангами `5.55 м` под контактную сеть; опциональные OBJ `traffic/bus`, `traffic/trolleybus`).
  - В `LivingCityNode.Step` реализована **стоянка 6.0 с** на остановках (`DwellTimer`). Управление: `GOR_PT=1|0`, `GOR_PT_BUSES=48`, `GOR_PT_TROLLEYS=24`.
  - Синергия с 16.5: `SignageBuilder` выводит номера маршрутов (`(7, Тб3)`) на щитах остановок `bus_stop`/`tram_stop`.
- **Проверки**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **все проверки пройдены** (+тест `Ф16.6`); Красная площадь: `[living] авто:220 автоб:48 тролл:6 трамв:32`, `вывесок 240 за 98 мс`, `EXIT=0`.

## 2026-11-28 — v0.74.0 (Ф16.4 WP-E/F): закрыты хвосты природы, воды, спец-зданий, барьеров и подписей

- **WP-E (природа и вода)**:
  - `natural=tree_stump` → `trees/tree_stump` (`PoiPropTable` + `PoiPropKeys`).
  - `natural=earth_bank` → лента откоса `roadsurface/dirt`; `natural=shrubbery` → зелёный полигон.
  - `waterway=waterfall` → белая лента каскада; `waterway=fairway` → красно-белые буи каждые 45 м.
  - `emergency=water_rescue` → `beach/lifeguard_tower`; `emergency=fire_service_inlet` → `infra/manhole`.
- **WP-F (полировка, барьеры, спец-здания, подписи)**:
  - `historic=cannon` → `landmark/cannon`; `historic=heritage` → `infra/heritage_plaque` + бронзовая табличка «ОКН: …» в `SignageBuilder`.
  - `barrier=metal_detector` → `infra/metal_detector`; `barrier=sally_port` → арка в `EmitPointBarrier`.
  - `railway=halt` → `infra/busstop` + подпись в `BuildOsmLabels`; `public_transport=platform` и `place=sea|island` с `name` в `BuildOsmLabels`.
  - `amenity=parking_space` → асфальтовая площадка разметки; спец-материалы зданий в `BuildingSpec` (`greenhouse` → `glass`, `container`/`railway_car` → `metal_plates`, `boathouse`/`houseboat` → `wood`, `grandstand` → `concrete`).
  - `SignageBuilder` расширен на `craft=*`, `healthcare=laboratory`, `emergency=ambulance_station|emergency_ward_entrance`, `arts_centre/courthouse/townhall/events_venue/community_centre`; синхронизирован белый список `NotImplementedLog.cs`.
- **Проверка**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **все проверки пройдены** (+тест `Ф16.4 WP-E/F`).

## 2026-11-28 — v0.73.0 (Ф16.5): 3D-таблички и вывески (`SignageBuilder.cs`)

- **Модуль `src/SignageBuilder.cs`**:
  - Генерация 3D-подложек (`MultiMeshInstance3D` по 4 стилям материалов: `ShopLit` с ночной эмиссией, `Wood`, `BlueEnamel`, `BronzeGranite`) + `Label3D` поверх геометрии.
  - Типы: вывески магазинов/кафе/сервисов (`shop=*`, `office=*`, `amenity=cafe|restaurant|bank|pharmacy|...` с `name`), памятные доски (`historic=memorial` + `memorial=plaque`), таблички на памятниках (`historic=monument|memorial`), таблички остановок (`bus_stop`/`tram_stop`), сине-белые адресные подложки в `BuildAddressLabels`.
  - Ориентация к ближайшей дороге через `RoadSpatialIndex.FindNearest`, бюджет `GOR_MAX_SIGNS=240`, отключение `GOR_SIGNS=0`, совместимость с `GOR_NO_LABELS` и хоткеем `L` (внутри `osm_labels`), подключение в sync и async стример (`LoadStreamTileSync` / `LoadStreamTileAsyncBg`).
- **Проверки**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **все проверки пройдены** (+тест `Ф16.5: SignageBuilder`), Ейск (`GOR_TIME=dusk`): `вывесок 240 + адресных 500 за 42 мс`, `EXIT=0`.

## 2026-11-28 — v0.72.1 (Ф16.3-fix): визуальное соответствие Mansard / HalfHipped эталонам OSM Wiki и текстурированный атлас крыш

- **`BuildMansardRoof` + `BuildPolygonRoof` (`Mansard`)**: переведены с острого конька на классический профиль OSM Wiki — 4 крутых нижних ската до вложенного контура (`28%`) и плоская верхняя площадка.
- **`BuildHalfHippedRoof`**: нижние `45%` торца строятся вертикальной трапецией стены (`wallCol`), а верхние `55%` — малым вальмовым треугольником к укороченному коньку (`u = 0.55 · endLen`).
- **`BuildDemoBuildings`**: возврат переведён на `CommitTextured(acc)` — атлас крыш (`GOR_TEST_ROOFS=1`) рендерится с реальными материалами и цветами.
- **Проверка**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **323/323 OK**, `GOR_TEST_ROOFS=1` (`EXIT=0`).

## 2026-11-28 — v0.72.0 (Ф16.3): сверка форм крыш с wiki `key:roof:shape`, `sawtooth`/`butterfly` и визуальный атлас (19 корпусов)

- **Аудит (`docs/roof_shapes_audit.md`)**: сверены все формы [OSM Wiki Key:roof:shape](https://wiki.openstreetmap.org/wiki/Key:roof:shape) и **6 746** записей `roof:shape` в 8 OSM-кэшах (Ейск, Сергиев Посад, Москва-Сити, Красная площадь, Казань, Минск).
- **Новые формы и уточнённые маппинги (`src/BuildingSpec.cs`, `src/OsmMeshBuilder.cs`)**:
  - Добавлены **`RoofShape.Sawtooth`** (`BuildSawtoothRoof`, 3-зубцовая промышленная пила) и **`RoofShape.Butterfly`** (`BuildButterflyRoof`, V-образная инвертированная двускатная).
  - Убраны дубли ветвей в `ShapeFromTag`, уточнены фолбэки (`double_saltbox` → `Gambrel`, `quadruple_saltbox` → `Mansard`, `quatrefoil` → `Dome`, `asciishape`/мусор → `Flat` с отметкой в `RoofFlatReason`).
  - Расширен визуальный «атлас крыш» (`BuildDemoBuildings`, `GOR_TEST_ROOFS=1`) с 15 до **19 тестовых корпусов** в 2 ряда (добавлены `cone`, `sawtooth`, `butterfly`, `plants`).
- **Проверки**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **323/323 OK** (+тест всех 19 форм wiki `roof:shape`, геометрии высоты и `asciishape`-фолбэка); живой рендер `GOR_TEST_ROOFS=1` (`EXIT=0`, 5 кадров атласа).

## 2026-11-28 — v0.71.0 (Ф16.2): интерактивная карта OSM — выбор центра и радиуса загрузки (GLM)

- **Новый `src/MapOverlay.cs`** (~370 строк):
  - `MapMath` — web-меркатор (пиксель ↔ lat/lon, `TileWidthMeters`, `MetersPerPixel`), оценка объёма `Estimate(radiusKm, lat)`: тайлы z13, пересекающие круг радиуса (`rT = floor(R/T + 0.5)`, чтобы 1 км = 1 тайл), вершины по эмпирике Ейска ~3.3M/тайл;
  - `MapOverlay : Control` — полноэкранный оверлей: слайд-карта из тайлов стандартного OSM-слота (z4–z13, пан — тянуть, зум — колесо с фиксацией точки под курсором, клик — новый центр сцены), маркер+круг радиуса, зелёная точка текущего центра; пресеты 1/3/8 км + слайдер 0.5–12, индикатор «тайлов z13: N · ~XM вершин» с предупреждениями (>30M → стриминг, >70M → не влезет); кнопка «Загрузить» → `ApplyEnv` + перезапуск сцены;
  - тайлы: `TileFetcher` с дисковым кешем `tile_cache/map`, батчи по 24 в фоне, декод PNG на главном потоке (`ImageLoader`); фолбэк на спутник Mapbox, если OSM-слой массово недоступен.
- **Интеграция Main.cs**: клавиша `M` (GOR_FLY=1) — открыть/закрыть оверлей (пауза дерева + видимый курсор на время выбора); `GOR_MAP_TEST=lat,lon,км` — headless-проверка цикла перезапуска (проход 1 выставляет env и делает ReloadCurrentScene, проход 2 строит сцену на новом центре — подтверждено логом `[spawn] точка 46.730000,38.283000 → мир (506.1, 1097.8)`); `GOR_MAP_SHOT=lat,lon[,zoom]` — кадр оверлея в автоматизации.
- **Уроки**:
  - `OS.SetEnvironment` НЕ виден `System.Environment.GetEnvironmentVariable` в этом биндинге → вечный reload-цикл; env для перезапуска сцены выставлять только через `System.Environment.SetEnvironmentVariable`;
  - tile.openstreetmap.org без идентифицирующего User-Agent отдаёт заглушку «Access blocked» с HTTP 200 (которая ещё и кешируется) — в `TileFetcher` добавлен UA `godot_osm_render/0.71 (…)` по их tile usage policy; при смене источника/UA чистить `tile_cache/map`.
- **Проверки**: build 0 ошибок; selftest **322/322** (+1 Ф16.2: roundtrip меркатор < 1 м, углы тайла z13 (4967,2890) = bbox кеш-тайла Ейска (46.7399/38.2764/46.7097/38.3203), оценки 1 км→1 тайл/3.3M и 8 км→25 тайлов/82.5M); кадры оверлея z9 (мир: Азовское море, Ростов-на-Дону) и z13 (улицы Ейска, круг 1.7 км) под Xvfb+GL, EXIT=0.

## 2026-11-28 — v0.70.0 (Ф16.7): светофоры и знаки — дубли на обе стороны дороги, ориентация по потоку (GLM)

- **Проблема**: узлы `highway=traffic_signals|give_way|stop` стояли на осевой линии — знак «висел в воздухе» над центром проезда, светoфор один на оба направления.
- **Реализация (`src/OsmMeshBuilder.cs`)**:
  - `BuildPoiNode(..., RoadSpec.Spec roadSpec)` — новый параметр: в BuildCore у POI-узла берётся `RoadSpec.Parse` от дороги-владельца (`ownerWay`), половина ширины проезда задаёт вынос.
  - `traffic_signals`: два светофора — по одному на каждую сторону (обочина/тротуар: `FullWidth/2 + 0.7 м`), консоль (-Z) от обочины к центру проезда, головы (±X, модель двусторонняя) видны потоку своей стороны; `res.PoiCount += 2`.
  - `give_way`/`stop`: знак на каждую сторону, пластина (±Z, двусторонняя) нормалью навстречу потоку своей стороны — yaw `atan2(side·dir.X, side·dir.Y)`; `res.PoiCount += 2`.
  - Высота посадки — рельеф в точке выноса (`SampleClamped` + `LanduseLiftAt`).
- **Проверки**: build 0 ошибок; selftest **321/321** (+1 Ф16.7: синтетическая дорога secondary → signals 2 инстанса (симметрично ±, дистанция 4.7 м ∈ [half+0.5, half+1]), give_way 2 инстанса, ориентация X-головы ∥ ±тангенсу, нормаль знака ∥ ±тангенсу встречно). Кадры под Xvfb+GL: эталон `912,368` переснят (не отличается по сцене), топ-даун на перекрёстке (610,2900) — корпуса светофоров на обеих кромках, nilog 55→55.
- **Инфра**: захваты кадров в этой песочнице НЕ работают под `--headless` (dummy-рендерер: `await RenderingServer.FramePostDraw` виснет вечно — `[shot]` не печатается, файл не пишется; воспроизводится на терраин-only сцене, pre-existing). Рабочий способ — `Xvfb :N` напрямую + `--rendering-driver opengl3` (как recovery.md и предписывал); под Xvfb и teardown-hang исчезает (EXIT=0). Отметил в recovery-заметке журнала: кадры — только под Xvfb.
- **Примечание**: клоны песочницы требуют `godot --headless --import` перед первым selftest (иначе .tres материалов не грузятся — FAIL Ф11.1/11.2), и `DOTNET_ROOT` обязателен даже для `--import`.

## 2026-11-28 — v0.69.0 (Ф16.1): фоновая неблокирующая загрузка тайлов — без фризов при движении (GLM)

- **Проблема**: подгрузка тайла стримером (Ф12) исполняла тяжёлые стадии на главном потоке: декод рельефа, Lanczos-ресайз спутника (2048²), парсинг OSM (включая cache-hit JSON), `OsmMeshBuilder.Build` (сотни мс…секунды на плотный тайл), ResourceSaver-сохранение кеша — фризы кадра при каждом перелёте через границу тайла.
- **Архитектура (`GOR_ASYNC_TILE=1`, дефолт; `0` — прежний sync-путь целиком)**:
  - **Deferred-билд (`OsmMeshBuilder.Build(..., defer: true)`)**: фоновый поток собирает ТОЛЬКО чистые C#-буферы — `SurfBuf` (Mat/V/N/C/Uv массивы) и `ChunkBufOut` (та же сетка 8×8 и формула RangeEnd, что `CommitChunked`) → `Result.Def*`. Godot-объекты (ArrayMesh, StandardMaterial3D, ImageTexture, SurfaceTool) создаёт `OsmMeshBuilder.CommitPending(res)` на главном потоке; POI-прототипы резолвятся по ключам (`PoiGroup.ProtoName/Tex/Tint/ProtoOnlyTint` → `GetOrBuildObjArrayMesh` / `PoiMesh.Bake`), пикерный AABB инстансов считается из сырых вершин ObjLoader (равен `ArrayMesh.GetAabb`). `DropDeferredBufs` освобождает буферы после монтирования+сохранения кеша.
  - **`Main.LoadStreamTileAsyncBg`**: фазы A1 fetch terrain (async) → A2 фон: `TerrainData.BuildGrid` → главный: стыковка кромок (мкс) → A3 фон: Stitch/Crop/Lanczos/мипмапы спутника (Image-операции потокобезопасны) → главный: `ImageTexture.CreateFromImage` → A4 фон: `MeshBuilder.BuildData` → главный: `MeshFromData`; B1 фон: `OsmLoader.LoadAsync` (в т.ч. cache-hit parse) → B2 фон: `Build(defer:true)`; C главный: `CommitPending` → ноды с бюджетом кадра (чанки по 24/кадр через `AddChunkNodesBudgeted`, WaitFrames между категориями) → подписи/пикер/свет; фон: бинарники кеша v3; главный: ResourceSaver `terrain.res` + meta.json.
  - **Кеш сцены v3** (`meta.json format:3`): вместо обхода нод и ResourceSaver — сериализация deferred-буферов в `mesh_N.bin`/`poi_N.bin` (BinaryWriter, Task.Run; File-IO потокобезопасен). Загрузка `LoadSceneCacheAsync(bgDecode:true)`: декод .bin в фоне → `MeshFromSurfs`/прототипы/`AddPoiLayers` на главном; кеш v1/v2 — прежний `LoadSceneCache` без изменений. Терраин — `TryLoadTerrainCacheBgAsync` (meta/grid.bin/PNG в фоне; ResourceLoader/текстура на главном). `SaveTileCacheAsync`: grid.bin+PNG в фоне, terrain.res (ResourceSaver) на главном.
  - **MeshBuilder**: `BuildData(g)` (чистые массивы) + `MeshFromData` (ArrayMesh на главном); `Build` — обёртка (GOR_BUILDER=surftool не тронут).
- **Проверки**:
  - `dotnet build`: 0 ошибок. `GOR_SELFTEST=1`: **320/320 OK** (+2 Ф16.1: паритет defer+CommitPending vs sync (вершины/счётчики/поверхности/POI) на синтетическом городе; roundtrip кеша v3 — meta/бинарники/трансформы согласованы).
  - Ейск-стриминг (`GOR_STREAM_TEST_MOVE`): тайл (4966,2890) — 7341 зд., **2.55M вершин**, bg **2413 мс** (sync-путь 2174 мс — без регресса); пустой тайл 152 мс; повторный запуск — **из v3-кеша 1253 мс, 0 fetch**.
  - Эталонная поза `GOR_POSE=912,368,-39,21,-16` (облегчённый режим) переснята, `screenshots/pose_custom.png` обновлён; notimplemented.txt 55→55.
- **Известное**: headless-прогон hang'ает в teardown Godot после успешного кадра (EXIT=124 от timeout) — воспроизводится на sync-пути и с `GOR_STREAM=0` (не связано с фоновыми потоками, в рантайме не проявляется); зафиксировано в AGENT_SYNC для отдельного разбора.

## 2026-11-26 — v0.66.0 (Ф15.4): интерактив полёта — поиск по OSM (`Ctrl+F`), перелёт, хоткеи `T`/`G`/`L` и компас HUD

- **Поиск и перелёт (`src/FlightSearch.cs`, `src/FreeFlyCamera.cs`, `src/Main.cs`)**:
  - `FlightSearch.BuildIndex` индексирует `name` и адреса (`addr:street` + `addr:housenumber`) стартового и подгруженных стримингом тайлов с дедупликацией сегментов.
  - По `Ctrl+F` открывается оверлей поиска (`LineEdit` + `ItemList`), блокируется полёт (`InputBlocked`) и освобождается мышь; `Enter` / двойной клик запускают плавный перелёт `FreeFlyCamera.FlyTo` (или посадку на рельеф в режиме пешехода).
- **Горячие клавиши и компас в HUD**:
  - `T` — циклическое переключение времени суток (`Day → Dusk → Night`) без перезапуска.
  - `G` — показ/скрытие травы (`GrassLayer.SetVisible`).
  - `L` — показ/скрытие подписей `osm_labels` на стартовом и подгруженных тайлах.
  - В правом верхнем углу HUD добавлен компактный компас (`FlightSearch.FormatCompass`, `000° N..NW`).
- **Проверка**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **303/303 OK** (+2 теста Ф15.4).

## 2026-11-26 — v0.65.0 (Ф15.3): водный шейдер и пресеты погоды (`GOR_WEATHER=clear|overcast|rain|fog`)

- **Пресеты погоды (`src/GfxEnvironment.cs`)**:
  - `WeatherPreset` (`Clear`, `Overcast`, `Rain`, `Fog`) и `ParseWeatherPreset(GOR_WEATHER)`.
  - Настройка тумана (`FogDensity`, `FogSkyAffect`, `FogHeightDensity`), ослабление и охлаждение солнца, пасмурное небо и пониженная насыщенность (`AdjustmentSaturation`).
  - `CreateRainEmitter()` — `CpuParticles3D` (320 капель, совместимо с `gl_compatibility` и `llvmpipe`), следует за камерой в `_Process` и перед `CaptureTo`.
- **Водный шейдер и мокрый асфальт (`src/OsmMeshBuilder.cs`)**:
  - Обновлён `WaterShader` (3-октавная рябь нормалей, `ROUGHNESS = 0.14`, `SPECULAR = 0.72`, френель-отражение `0.56`) с параметрами `deep_col`, `sky_col` и `ripple_scale` (`1.65×` в дождь), адаптированными под время суток и погоду.
  - При `GOR_WEATHER=rain` материалы `roadsurface/*` получают эффект мокрого асфальта (снижение `Roughness` до `0.22` и повышение `Metallic`).
- **Проверки**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **301/301 OK** (+2 теста Ф15.3, без утечек ObjectDB). Живой прогон Ейска с `GOR_WEATHER=rain`: `EXIT=0`, `4 790 мс`, дождь, туман и рябь на море видны в кадре.

## 2026-11-26 — v0.64.1 (fix): подземные водоёмы (way 488115624) и все объекты с layer < 0 ниже уровня земли

- **Причина бага (`way 488115624`, р. Чурилиха)**: `waterway=river` с `tunnel=culvert` и `layer=-1` не учитывал `layer < 0` / `tunnel` / `location=underground`, из-за чего река рисовалась поверх дорог (`+0.20 м`) и получала речной трафик.
- **Правки (`src/OsmMeshBuilder.cs`)**:
  - Введены `ParseLayer` и `UndergroundDepth(layer)` (`layer < 0 → -1.5 м * |layer|`).
  - **Водоёмы и водотоки** (`waterway=*`, `natural=water`, `waterway=riverbank`, МП `Water`): при `layer < 0`, `IsTunnel` или `location=underground` рисуются ниже земли (`UndergroundDepth`), не поднимаются до `SeaLevelY` и не получают речные суда.
  - **Дороги, ЖД, здания, landuse**: единое опускание ниже земли для `layer < 0` (включая обочины/тротуары дорог без наземной разметки и фонарей, рельсы/платформы, здания со сдвигом крыши и `AddRoofProps` только при `bLay >= 0`, полигоны `BuildAreaPolygon`).
- **Проверка**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **299/299 OK** (+тест `Underground: way 488115624`).

## 2026-11-26 — v0.64.0 (Ф15.2): «Живой город» — MultiMesh-трафик, речные суда и динамика ориентиров

- **Модуль `src/LivingCity.cs`**:
  - Слияние смежных сегментов OSM (`BuildTrafficPaths` с шагом привязки `1.5 м`) в непрерывные маршруты для **автомобилей** (`motorway`/`trunk`/`primary`/`secondary`/`tertiary`, правосторонняя полоса, учёт `oneway` и мостов), **трамваев** (`railway=tram`, пантограф до `5.45 м`) и **речного транспорта** (`waterway=river|canal`).
  - Процедурные низкополигональные меши (`BuildCarMesh`, `BuildTramMesh`, `BuildRiverBoatMesh`) с ночной эмиссией фар/окон и опциональным авто-подхватом OBJ (`res://props/traffic/{car,tram,riverboat}`). Управление через `GOR_TRAFFIC=1|0`, `GOR_TRAFFIC_CARS=220`, `GOR_TRAFFIC_TRAMS=32`, `GOR_TRAFFIC_BOATS=16`.
  - **Динамика пропов**: `ObjLoader.Get` научился разделять `park/big_wheel` и `port/crane` по тегам `o`/`g` на `#static` и `#rot` — вращается только колесо обозрения (`Y=18.35`) и поворотная башня/стрела крана (`Y`), опоры остаются в `MultiMesh`. На `landmark/lighthouse` добавлен пульсирующий маячный огонёк (`OmniLight3D` + сфера).
  - Монтирование в `Main.cs` и `LoadStreamTileAsync` (стриминг-тайлы получают собственный `living_city` и выгружаются вместе с тайлом).
- **Проверки**: `dotnet build` — 0 ошибок, `GOR_SELFTEST=1` — **298/298 OK** (+4 теста Ф15.2).
  - **Красная площадь (`GOR_TIME=dusk`)**: `[living] авто:220 трамв:32 реч:16`, билд `5 976 ms`, `EXIT=0`.
  - **Ейск**: `[living] авто:135 | краны:14 маяки:2`, билд `3 003 ms`, `EXIT=0`.
- Оформлена опциональная заявка на модели транспорта: `docs/props_request_v8.md` (работает без них).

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
- Проверка масштаба: вертикаль — точно 1:1 (настоящие метры EGM96,
  HEIGHT_SCALE=1); планарно — 1:1 с отклонением ≤0.2% на краях bbox
  (дрейф масштаба Меркатора 1/cos(φ) + сфера EPSG:3857 vs эллипсоид WGS84,
  худший случай ~18 м на 9.5 км; таблица в architecture.md). Для этапа 2
  OSM-геометрия будет проецироваться той же функцией — рассогласования
  с ландшафтом не будет; точный ENU-пересчёт — кандидат на доработку.

## 2026-11-14 — Этап 2: OSM-данные (Overpass/OSM API + кэш) и здания/дороги/вода ✅

### Доступность Overpass-серверов (проверка из песочницы)
- **overpass-api.de (немецкий) — глобально жив**: пинги check-host.net из
  CA/IL/NL/PT — OK, 65–142 мс. Но из песочницы недоступен (egress-фильтр:
  curl и WebFetch — таймаут/ETIMEDOUT; .NET — «Network is unreachable»).
- overpass.kumi.systems и overpass.private.coffee из .NET отвечают **HTTP 429**
  (rate-limit общего IP песочницы); overpass.osm.jp — DNS не резолвится.
- Рабочий путь данных: **OSM API `/api/0.6/map`** (200 OK, 0.9–2 с).
  Вывод: в коде Overpass остаётся приоритетным (вне песочницы он лучший),
  OSM API — автоматический фолбэк.

### Что сделано (src/OsmData.cs, src/OsmMeshBuilder.cs, Main.cs)
- Загрузка всех OSM-данных по bbox террейна: Overpass `(node;way;relation)(bb);out geom`
  → фолбэк OSM API `/map`; при HTTP 400 (>50k узлов — плотный город) рекурсивное
  дробление на квадранты с общим словарём узлов (пути не распадаются на границах).
- Дисковый кэш: канонический JSON `tile_cache/osm/osm_s.._w.._n.._e.json`;
  город 77 761 узлов: 16.2 с по сети → **0.37 с из кэша**; Алтай 3.5k: 4.5 с → 0.12 с.
- Клиппинг геометрии: **OSM API отдаёт пути целиком (узлы за рамкой!)** —
  первый городской прогон дал AABB воды 46 км при регионе 9 км; ленты режутся
  на отрезки внутри bbox (margin 25 м), частичные полигоны пропускаются.
- Рендер: здания (стены+кровля, base=min рельефа−1 м, h из height/levels),
  дороги-ленты 21 класса (кромки следуют террейну), водотоки-ленты,
  полигоны водоёмов. Проекция OsmGeoFrame согласована с мешем ландшафта.
- HUD: строка статуса и инфо-панель с числом зданий/дорог/воды и источником OSM.
- Диагностика: GOR_NO_OSM / GOR_OSM_SRC / GOR_OVERPASS_URL / GOR_OSM_TIMEOUT.

### Прогоны
- Алтай (49.78/86.65): 0 зданий, 8 path, 5 водотоков (горная тайга — так и есть);
  кэш-хит 119 мс; код возврата 0.
- Горно-Алтайск (51.9585/85.9602): **11 274 здания, 1 704 дороги
  (service 709, residential 607, footway 182…), 37 водных объектов**,
  539k вершин OSM-мешей, 7 частичных полигонов на границе пропущены.
- Проверка видимости через `GOR_NOTEX=1` (красный террейн): все здания стоят
  на рельефе по уличной сетке, река-лента в долине — привязка точная
  (`screenshots/city_notex/`).

### Выводы для этапа 3
- Частичные полигоны на границе bbox пока пропускаются (обрезка кольца — доработка).
- Мультиполигоны (relations) загружены, но не рендерятся.
- Дороги прижимаются к рельефу (мостов/тоннелей нет); на крутых склонах
  широкие ленты могут подрезаться склоном — заметно только в горах.
- llvmpipe переварил 539k вершин OSM + 524k террейна: прогон ~20 с.

## 2026-11-14 — Этап 3: мультиполигоны, landuse-растр, мосты/тоннели, крыши, подписи ✅

### Что сделано
- **`src/PolyMath.cs`** — плоская геометрия: клиппинг колец по прямоугольнику
  (Sutherland–Hodgman), уплотнение рёбер, point-in-ring (even-odd), и
  **триангуляция полигона с дырками — порт earcut** (мосты с дублированием
  узлов, ear-clipping с восстановительными проходами filterPoints /
  cureLocalIntersections / splitEarcut). Конвенция знаков: их
  `area = −2·наш cross`; выпуклость — `Cross > 0`, внешние кольца —
  положительный шнурок, дырки — отрицательный.
- **`src/OsmMeshBuilder.cs` v3**: мультиполигоны-relations (сборка колец
  из членов по общим узлам, вложенность «остров в дырке» → повышение до
  внешнего), landuse/natural/leisure растровой заливкой по рельефу
  (клетка 30 м, дырки исключаются проверкой), мосты (палуба по хорде +
  перила), тоннели пропускаются, частичные полигоны обрезаются по bbox
  (было: пропуск), двускатные крыши для 4-угольных домов, цвета зданий
  по назначению, заливка кровли Darkened(0.28).
- **`src/Main.cs`**: узел osm_landuse (4-й меш), подписи Label3D
  (place=city/town/village + natural=peak с высотой), GOR_NO_LABELS,
  GOR_SELFTEST, HUD: счётчики ландшафта/подписей.
- Самотест GOR_SELFTEST: 8 проверок по площадям — **8/8 OK**.

### Грабли дня
- do-while в FindHoleBridge: у earcut advance стоит В НАЧАЛЕ тела
  (`p = p.next; ...`), у меня был в конце → уточняющий проход пересекал
  stop-узел и возвращал неверный мост → площадь квадрата с дыркой 7200
  вместо 8400. Selftest поймал за минуту — обязательный инструмент.
- Порог «треугольников ≥ 12» в тесте был неверен (для 10-узлового
  склеенного кольца максимум 8) — площадь надёжнее количества.
- `Color.Zero` в Godot C# нет → `default`; `Math.Hypot` нет → `Math.Sqrt`.

### Прогоны
- Город (Горно-Алтайск, из кэша 0.35 с): 11 284 здания (двускатные крыши,
  цвета), 1 700 дорог, 40 воды, **210 ландшафтных полигонов** (лес на горах,
  парки в городе), **21 мультиполигон**, 29 мостов, 25 частичных обрезано,
  0 фолбэков триангуляции, 682k вершин за 349 мс, 5 подписей
  («Горно-Алтайск», пики с высотами, деревня). Код возврата 0.
- Алтай: 5 мультиполигонов, 14 ландшафтных полигонов (луга/лес на склонах
  Belukha), 1 мост, 5 подписей пиков. Код возврата 0.
- NOTEX-диагностика: лес/парки/здания читаются на красном террейне,
  привязка к рельефу точная.

### К ручному тестированию (следующий шаг)
- Запуск: `GOR_CENTER_LAT/LON`, `GOR_SHOT_DIR`, `GOR_OSM_*` — см. таблицу
  env в architecture.md; кэши (тайлы + OSM) переживают перезапуск песочницы.
- Что смотреть: города с плотной застройкой (проверка крыш/цветов), реки с
  мостами, крупные леса (растровая заливка по рельефу), подписи населённых
  пунктов и пиков, границы региона (обрезка частичных полигонов).
- Известные ограничения: рельеф под дорогами-лентами на крутых склонах
  может подрезать широкую ленту; landuse-заливка с клеткой 30 м на границе
  даёт погрешность ~15 м; подписи без коллизий (могут перекрываться).

## 2026-11-14 — Этап 4: режим свободной камеры ✅

### Запрос
Пользователь: автоскриншоты — для агента, а хочется самому летать по миру
и свободно осматриваться. Режим полёта — по умолчанию; автоматизация остаётся
через `GOR_FLY=0`.

### Что сделано
- **`src/FreeFlyCamera.cs`** — Camera3D с управлением полётом: ЛКМ — захват
  мыши (`MouseMode.Captured`), WASD — движение относительно взгляда,
  Space/C — вверх/вниз по **мировой** оси (камера не заваливается),
  Shift ×4, колесо — базовая скорость ×1.3 (5…3000 м/с, старт 80 м/с),
  P — скриншот `manual_*.png`, Esc — отпустить мышь / повторно — выход.
- Скорость сглаживается экспонентой `v.Lerp(target, 1−e^(−8Δt))` — разгон
  и торможение без рывков. Углы хранятся как yaw/pitch и пишутся в
  `Rotation` целиком — кумулятивный крен от накопления поворотов исключён;
  pitch клампится до ±89°.
- При `FlyEnabled=false` узел ведёт себя как обычная Camera3D — автоматические
  прогоны не затронуты (в `BuildStaticScene` камера одна на оба режима).
- **`src/Main.cs`**: `GOR_FLY=1` по умолчанию — тот же пайплайн
  (тайлы → меш → OSM → подписи), но дебаг-превью и автоскриншоты не пишутся,
  `Quit()` нет. Ветка `GOR_FLY=0` — прежние 4 позы + выход. Живой HUD в
  `_Process`: скорость камеры, высота над рельефом (сэмпл сетки), lat/lon —
  линейная обратная проекция bbox. Подсказка по управлению — отдельный Label.
- `GOR_FLY_SHOT_AFTER=N` — контрольный скриншот через N секунд после
  включения камеры (автопроверка HUD; по умолчанию выключен).
- `run_stage1.sh` выставляет `GOR_FLY="${GOR_FLY:-0}"` — по умолчанию
  автоматический прогон, смоук-тест полёта переопределяет снаружи.

### Прогоны
- Смоук GOR_FLY=1 (город из кэша, 75 с): `[fly] свободная камера включена`,
  процесс жив до kill'а по таймауту (сам не выходит), `fly_check.png` 1600×900
  — HUD читается (скорость/высота/координаты), сцена на месте.
- Регрессия GOR_FLY=0 (город): код 0, 4 позы + 2 дебаг-файла, 15.4 с.

### Заметки
- Сцена в свободном режиме живёт без сценария завершения: единственный выход —
  Esc (при отпущенной мыши) или закрытие окна; это осознанное поведение.
- Идея на будущее: коллизия с рельефом (сейчас можно пролететь сквозь гору),
  телепорт по координатам.

## 2026-11-14 — Этап 5: отладочное выделение OSM-объектов ✅

### Запрос
Пользователю для отладки нужно кликом выделять любой OSM-объект на карте и
видеть в боковой панели его OSM ID и тип (Node / Way / Relation).

### Что сделано
- **`src/OsmPick.cs`** — `OsmPickInfo` (тип/ID/категория/теги/диапазон вершин)
  и `OsmPicker`: CPU-рейкаст луча камеры — броадфаза по AABB записей, узкая
  фаза Мёллера–Трумбора (двусторонний), перекрытие рельефом — шаговый поиск
  по высотному полю с бинарным уточнением (объект за склоном не выбрать).
  `BuildHighlightMesh` — подсветка выделенного (Grow-материал, жёлтый, α0.55).
- **`src/OsmInfoPanel.cs`** — панель справа: Node/Way/Relation + ID, категория,
  имя, кликабельная ссылка openstreetmap.org/{type}/{id} (RichTextLabel
  MetaClicked → OS.ShellOpen), теги (до 25 строк, прокрутка); `CrosshairOverlay`
  — прицел при захваченной мыши.
- **`OsmMeshBuilder.Record`** — при сборке меша фиксирует диапазон вершин на
  объект (way/relation); обрезанные run'ы путей и кольца мультиполигона одного
  объекта склеиваются в одну запись. Подписи (place/peak) — квады для пикера
  (Node, 2 квада на подпись). Источники пикера: 4 поверхности + подписи.
- **Интеграция в Main**: ЛКМ при захваченной мыши — выбор в прицеле (гвард
  `_prevCaptured` отсекает самый первый клик-захват), ПКМ — снять выделение,
  клик мимо — сброс. `GOR_PICK=1` по умолчанию, `GOR_PICK=0` для CI,
  `GOR_PICK_AUTO=lon,lat` — автопик для проверок.

### Грабли дня: недотриангулированные крыши (фикс earcut)
- Автопик в центре города всё время «мимо». Диагностика: AABB-кандидаты есть,
  узкая фаза — 0 попаданий; дамп всех вершин здания + офлайн-разбор в Python:
  кольцо из 6 углов, а крыша — 2 треугольника вместо 4.
- Причина: в порте earcut восстановительные проходы запускались после ТРЁХ
  ПОДРЯД неудачных вершин; в оригинале — только после полного обхода кольца
  (`ear === stop`). Кольцо с рефлексной вершиной преждевременно уходило в
  SplitEarcut и теряло треугольники.
- Фикс по семантике актуального earcut (master): фильтровать коллинейные
  (пока удаляются) → лечить локальные пересечения (один раз) → splitEarcut и
  выход; `FilterPoints` получил `out bool removed`.
- Плюс контроль полноты в `Triangulate`: корректная триангуляция кольца из N
  узлов (после вшивания дырок) даёт ровно N−2 треугольников — недобор →
  пустой результат → веерный фолбэк вызывающего кода.
- Самотест: конкретное кольцо-баг (6-угольник с рефлексом) — 4 треугольника,
  полное покрытие площади. **13 проверок, 13/13.**
- Эффект не только для пикера: в городском прогоне зданий стало +1305 вершин
  (крыши больше не с дырками — визуальный баг рендера был с этапа 3).

### Прогоны
- Смоук GOR_PICK_AUTO на центроид здания «Управление пенсионного фонда»
  (way 87054928, из кэша): `[pick] выделено: way 87054928 (building)`,
  контрольный скриншот: панель с типом/ID/именем/URL/тегами, объект подсвечен.
- Пикер: 13 233 объекта, 5 источников (480 948 + 71 514 + 16 509 + 114 282
  вершин + 60 подписей), инициализация и клик — мгновенные.

## 2026-11-14 — Этап 6: фиксы визуальных артефактов (v0.6) ✅

### Запрос
Пользователь прислал два скриншота своего региона (55.64N 37.89E):
1. поля с «резкими пилообразными краями» вместо ровных линий;
2. здания со «странными зигзагообразными узорами у края крыши и углов стен».

### Диагностика
- Воспроизвели регион пользователя в песочнице (тайлы+OSM из кэша после
  первого прогона) и убедились в обоих артефактах.
- **Поля**: причина очевидна из кода — растровая заливка клетками 30 м;
  диагональная граница поля превращается в лестницу из клеток.
- **Здания**: сначала подозревали триангуляцию крыш. Добавили контроль
  качества `TriangulationIsBad` (сумма модулей площадей треугольников против
  площади полигона, порог 98.5%) — в городе И в регионе пользователя ни
  одного плохого кольца. Пиксельный зум скриншота показал: полоса из
  равномерно чередующихся светлых/тёмных треугольников вдоль верхней кромки
  стены — классический Z-файтинг. Изолированный рендер (новый дебаг-режим
  `GOR_ONE_BUILDING=wayid / r:relid`) мультиполигона из 31 внешнего кольца
  («Угрешская 32») показал двойные стены: смежные части здания рисуют стены
  вдоль общего ребра с ПРОТИВОПОЛОЖНЫМИ нормалями → соседние пиксели то
  светлые (нормаль к солнцу), то тёмные — регулярные зубцы.
- **Бонус-находка**: при переходе landuse на полигоны пайплайн завис.
  Файловый журнал (stdout в headless буферизуется и теряется при SIGKILL —
  поэтому DbgFile в /tmp/gor_dbg.log) локализовал: earcut на плотном кольце
  11 вершин (landuse way 47379802, «allotments», после CleanupRing+ClipToRect
  +Densify). Ловушка диагностики: печать кольца с F6 давала «рабочее» кольцо —
  зависание было чувствительно к значениям на 1e-6; понадобился формат R
  (round-trip). Кольцо с точными значениями в selftest зависло → быстрый кейс.

### Фиксы
1. **Landuse → полигоны** (`BuildAreaPolygon`): Densify рёбер (шаг 30 м,
   cap 5000 вершин/кольцо), вершины на рельеф +0.7 м, earcut; контроль по
   площади → веерный фолбэк. Границы полей — прямые линии (точки уплотнения
   лежат на ребре), поверхность следует рельефу.
2. **Раздвижка совпадающих стен** (`WallSeparation = 0.08 м`): каждая стена
   сдвигается вдоль своей внешней нормали — совпадающие стены смежных частей
   разделяются на 16 см, Z-файтинг исчезает; глазом не видно.
3. **Guard в earcut** (`CureLocalIntersections`/`SplitEarcut`): поздний cure
   мог вырезать узел-якорь start → обход `while (p != start)` никогда не
   замыкался. Ограничение числа шагов (4·N+16). Самотест на реальном
   кольце-зависании: 9 треугольников, площадь точная. **15/15 проверок.**
4. `TriangulationIsBad` оставлен как постоянный контроль качества
   (здания/вода/landuse) с дебаг-дампом кольца по GOR_DUMP_BAD=1.

### Прогоны
- Регион пользователя: пайплайн 316 мс (раньше — зависание), поля с прямыми
  границами (скриншот-зум), стены смежных частей без перемежающихся полос.
- Самотест: 15/15 (включая кольцо-зависание и шестиугольник с рефлексом).

## 2026-11-14 — Этап 7: теги зданий по спецификации OSM (v0.7) ✅

### Запрос
Расширить систему зданий: высота начала строения, материалы и цвета стен,
цвет/материал крыши, типы крыш (roof:shape) с настройками (height/levels/
angle/direction/orientation) — согласно спецификации OSM.

### Реализация (src/BuildingSpec.cs)
- Единый разбор BuildingSpec.Parse: высоты (building:height → building:levels
  → building:max_level → max_level → bare height/levels, этаж 3.2),
  min_height (min_height → building:min_level → min_level, зажим до height−1),
  стены (цвет сильнее материала; #RGB/#RRGGBB/rgb()/имена X11; ~20 материалов),
  крыша (форма, высота, угол, направление, ориентация, цвет, ~17 материалов).
- Геометрия: gable (конёк по roof:direction/orientation), hip (укороченный
  конёк, 2 трапеции + 2 торца), pyramid (апекс над центроидом), skillion
  (наклонная плоскость + «фонарные» треугольники, низкая сторона по
  direction/orientation), dome (двухъярусный 8-гранный купол).
- **Acc.TriUpN**: скатные грани теперь с нормалью по геометрии — раньше
  TriUp ставил всем нормаль Vector3.Up и крыши освещались как пол.
- Шатровые формы только для ВЫПУКЛЫХ 4-угольников (конёк/апекс могли выйти
  за контур — найдено на реальном здании way 87104342 в Горно-Алтайске).
- Демо-режим GOR_TEST_ROOFS=1: ряд из 9 зданий со всеми формами/цветами/
  min_height для визуальной проверки.

### Верификация
- GOR_SELFTEST: 49/49 (+34 проверки тегов: приоритеты высот, парсер цветов,
  формы крыш, направления/ориентации, материалы).
- Демо-сцена: все 6 форм крыш различимы, min_height «висячий» корпус виден.
- Горно-Алтайск: здания с building:material=brick/plaster и roof:shape=gabled
  рендерятся по тегам (way 87104342, 86986073); пайплайн 228–232 мс.

## 2026-11-15 — Этап 8: дороги — разметка, ширина, тротуары, покрытие (v0.8) ✅

### Запрос
Добавить поддержку тегов дорожной разметки (реализовать саму разметку),
тегов ширины и подбора ширины по полосам, тротуаров по тегам и материалов
покрытия по surface.

### Реализация (src/RoadSpec.cs)
- Ширина проезда: width → est_width → lanes·3.5+1 (явный lanes) → класс
  (motorway 12 … footway 1.8); обратный подбор lanes из ширины для линий.
- Разметка: lane_markings=yes/no, иначе эвристика (улица, покрытие,
  lanes≥2 или ширина ≥5.5, не service/living_street). Линии: центральная
  штриховая (3/6 м), штриховые делители полос (lanes≥3), крайние сплошные
  у major-классов; oneway — без центральной. Геометрия: ленты 0.12 м по
  кумулятивной длине оси, окна штрихов считаются функцией DashWindowsIn
  (покрыта тестами), высота = рельеф + lift + 0.03 (без Z-файтинга).
- Тротуары: sidewalk / sidewalk:both|left|right (+sidewalk:*:width),
  полосы от кромки проезда наружу, +0.12 м, бордюр-ступенька у проезда;
  sidewalk=separate → не рисуем. Мосты — без разметки/тротуаров.
- Покрытие: surface → цвет (~20 значений), подтипы «concrete:plates» и
  списки «asphalt|gravel» берут базовое значение.

### Найдено и исправлено при верификации
- Тротуары рисовались ПОПЕРЁК дороги: перпендикуляр уже включал side,
  а смещение бралось только width/2 от оси → полосы накрывали центр.
  Исправлено: внутренняя кромка на halfRoad (видно на демо drive_sw).
- lanes-ширина без явного тега lanes перебивала класс по умолчанию
  (motorway 12 → 11.5) — теперь только явный lanes расширяет проезд.

### Верификация
- GOR_SELFTEST: 74/74 (+25 проверок дорог: ширина, полосы, поверхности,
  тротуары, линии, окна штрихов).
- Демо GOR_TEST_ROADS: 8 участков, все линии/покрытия/тротуары различимы
  (top/oblique/drive-ракурсы).
- Горно-Алтайск: surface×208, oneway×42, lanes×4, lane_markings×2,
  width×1 — все ветки задействованы; пайплайн 276 мс (было 232),
  +179k вершин (штрихи/тротуары); изолированный рендер Коммунистического
  проспекта (primary lanes=4) — центральная + делители + крайние.

## 2026-11-15 — Этап 9: барьеры — заборы, стены, изгороди (v0.9) ✅

### Запрос
Добавить заборы, предварительно изучив документацию OSM по тегам barrier.

### Изучено (wiki.openstreetmap.org)
- Key:barrier: линейные типы (fence, wall, hedge, city_wall,
  retaining_wall, guard_rail, chain, …), узловые (gate, bollard, …),
  направленность стен (city_wall/retaining_wall: правая сторона — низ).
- Key:fence_type: сетчатые (chain_link/wire/net/bars — сталь) и сплошные
  (concrete/panel/corrugated_metal) типы; материал через material=*;
  высота — height=*, общепринятых дефолтов в вики нет.

### Реализация (src/BarrierSpec.cs)
- 11 линейных типов с высотами/толщинами по умолчанию (fence 1.7/0.06,
  wall 2.0/0.3, city_wall 3.0/0.5, hedge 1.5/0.8, retaining_wall 1.5/0.4,
  guard_rail 0.75/0.1, …); height (0.2–10) переопределяет.
- Цвет: material → fence_type → цвет типа (дерево/кирпич/камень/бетон/
  сталь/стекло; сетчатые fence_type → сталь).
- Геометрия: две вертикальные грани (±толщина/2, основание по рельефу
  независимо с двух сторон) + крышка; столбы заборов через 3 м
  (0.12×0.12, +0.1 м выше полотна) по кумулятивной длине.
- Замкнутые контуры (заборы участков) замыкаются; узловые барьеры,
  ditch/kerb/tank_trap — не рендерятся (Kind.Unknown).
- Новый меш osm_barriers: счётчик в статусе, вершины в итог, пикер
  GOR_ONE_BUILDING поддерживает барьеры.

### Найдено и исправлено при верификации
- Первая версия геометрии рисовала «внешние» точки на ±3·half → наклонные
  юбки-апроши у толстых стен и диагональная крышка. Переписано: 2
  вертикальные грани + крышка (6 треугольников на сегмент).
- Условие изолированного рендера не включало меш барьеров → падение на
  сцену «только забор» (stage-ракурсы вместо орбиты). Исправлено.

### Верификация
- GOR_SELFTEST: 93/93 (+19 проверок барьеров: типы, высоты/зажимы,
  материалы, fence_type, узловые → Unknown).
- Демо GOR_TEST_BARRIERS: 10 участков — все типы различимы (высоты,
  толщины, цвета, столбы бетонного забора).
- Горно-Алтайск: барьеры:34 (33 fence + 1 wall, 10 замкнутых), +58k
  вершин, 290 мс; изолированный рендер забора (way 163700689): контур
  со столбами по рельефу.

## 2026-11-15 — Этап 10: Simple 3D buildings — 6 новых форм крыш + building:part (v0.10) ✅

### Запрос
Прочитать статью wiki.openstreetmap.org «RU:Простые 3D здания», сравнить с
рендером и добавить недостающее.

### Инвентаризация (что уже было — v0.7)
height/min_height/building:levels/building:min_level/roof:height/roof:levels/
roof:angle, цвета building:colour/roof:colour + материалы, roof:orientation/
roof:direction, формы flat/gabled/hipped/pyramidal/skillion/dome.
Отсутствовало: half-hipped, gambrel, mansard, round, onion, saltbox,
building:part=* и отношение type=building (outline/part).

### Реализация
- BuildingSpec: enum +12 значений... добавлены 6 форм с умолчаниями высоты
  (HalfHipped как Hip, Gambrel h·0.24, Mansard h·0.20, Round span·0.30,
  Onion span·0.45, Saltbox как Gable); ShapeFromTag: round/onion выведены
  из Dome-арм'а в собственные формы (по вики — отдельные значения).
- Билдеры крыш: полувальм (конёк укорочен на 0.3·торца, ушки к вершине
  фронтона), гамбрел (перегиб 45%/50%, торец: стенка до перегиба + торец
  верхнего ската), мансарда (полка 35%/40% + пологий верх), полуцилиндр
  (6×6 сегментов, торцы веером), луковица (3 кольца + шпиль), saltbox
  (конёк смещён на 25% ширины, наклонные фронтоны).
- building:part: ways с building:part=* и member-ways type=building
  (role=part) рендерятся как здания; outline скипается (правило вики:
  «контур при наличии частей не берётся в расчёт»).
- Демо GOR_TEST_ROOFS: 15 форм.

### Найдено и исправлено при верификации
- Первая вставка форм в ShapeFromTag попала ПОСЛЕ арма с
  gambrel/mansard/saltbox → Gable (CS8510 unreachable); плюс «half-hipped»
  не матчился (дефис нормализуется в подчёркивание). Переставлено.
- Старые самотесты v0.7 проверяли round → Dome; по вики round — отдельная
  форма, проверки обновлены (round → Round, onion → Onion).

### Верификация
- GOR_SELFTEST 110/110 (+16).
- Демо: 15 домов, все формы различимы (скриншоты, фолбэков 0).
- Город Горно-Алтайск: счётчики идентичны v0.9 (зданий 11284, 851193
  вершин, 300 мс) — регрессии нет; изолированный рендер gabled-дома
  (way 87104342) корректен.

---

## v0.18.0 — Фаза 5, часть 2: osmapi-фоллбек и полный полигон (2026-11-16)

### osmapi-фоллбек проверен живыми данными
- Overpass в этой сессии недоступен (все 6 зеркал таймаутятся), сработал
  ветка `GOR_OSM_SRC=auto` → OSM API 0.6 (`/api/0.6/map`), уже
  реализованная ранее: HTTP 400 (>50k узлов) → рекурсивное дробление
  bbox квадрантами (4 уровня), дедуп узлов, резолв геометрии в конце.
- Ейск 10.1×10.1 км: 239 006 узлов, 62 969 путей, 304 отношений за
  48.6 с, 4 дробления. Кеш per-bbox JSON — повторные прогоны offline.

### Полный полигон 5.4 (критерий дорожной карты «9×9 км»)
- Сцена: GOR_TERRAIN_RADIUS=1 → 3×3 z13-тайла = 10.1 км; 784 спутниковых
  z15 (28×28). Зданий 38 766, дорог 4 991, барьеров 15 169, POI 9 544
  (деревья 5 718), навесов 736, **5 517 456 вершин** (×6.9 к 3.4 км).
- Билд 5.1 с; чанки buildings 28 / roads 28 / barriers 27
  (visibility ranges); nilog пуст.
- Сериализация на полном полигоне: 92 ресурса, 124 МиБ; загрузка сцены
  из кеша 3.0 с (вместо 48.6 с фетча + 5.1 с билда); кеш-прогон
  со скриншотами — 19 с.

### Память и стабильность (лимит песочницы 4 ГиБ)
- Дедуп: чанковая категория больше не строит единый CommitTextured-меш
  (3 копии вершин → 1+чанки; пик −~1 ГиБ). Пик godot на 10 км — 2.0 ГиБ.
- low-пресеты камер масштабируются с размером сцены (lowK = extent/3400,
  обзорная высота ×3 — иначе угол обзора деградирует).
- GOR_SHOTS=0 — прогон «построить и сохранить сцену» без скриншотов;
  снятие кадров больших полигонов — отдельным процессом через
  GOR_SCENE_LOAD (llvmpipe при рендере 5.5M вершин OOM-небезопасен в
  4 ГиБ, два прогона пережили рендер только на gl_compatibility + сетка
  257).

### Верификация
- Кадры /tmp-прогоны 42/47/48: обзор 10 км (коса, порт, лиман, город),
  HUD «источник OSM: osmapi», «размер 10.1 км», 38 766 зд.
- Отложено: геометрические LOD-уровни (2-3) и 23.5-км полигон
  (radius=3 — 67k зданий, не влезает в 4 ГиБ; кеш данных сохранён).


---

## v0.19.0 — Фаза 5, часть 3: таблички 5.5 + аудит кеша (2026-11-17)

### Таблички (Label3D)
- 4 типа: place/peak (этап 3) + POI-названия + улицы + адресные.
- Приоритеты POI: tourism(4) > historic(5) > leisure(6) > amenity(7) >
  shop/office/healthcare(8); площадочные POI — от середины полилинии.
- Адресные: entrance-узел на контуре здания (точный фасад) или
  длиннейшая кромка; yaw по кромке, нормаль наружу от центроида;
  Label3D billboard off. 320 табличек из 271 адресованных зданий
  (лимит 320), POI 150/259, улицы 48 (дедуп по имени).
- Вся подсистема: 502 подписи за 20–32 мс, [9] обёрнут в try-catch
  (дважды в 10-км прогоне forward+ падение после [8] с потерей stderr —
  подписи теперь не могут обрушить сцену).
- Сериализация: новые поля b(illboard)/c(olor)/y(aw)/v(is fade) —
  обратимо совместимы со старым кешем сцены.

### География сцены 3.4 км и камеры
- Центр 46.7200/38.3060: ⅔ сцены — Таганрогский залив (СВ), город —
  прибрежная полоса (СЗ кромка, ~⅓). Пресеты low_* и POSE_SHIFT(334,153)
  попадают в воду; debug_satellite_stitched.png окончательно зафиксировал
  географию. Верно: GOR_POSE=118,1664,0,12 (порт), 118,1900,180,55
  (город), 350,2900,270,9 (жилой квартал с адресными).
- GOR_TERRAIN_RADIUS дефолт 1 → 0: режим разработки 3.4 км; полный
  полигон 5.4 = GOR_TERRAIN_RADIUS=1.
- Новый env GOR_POSE=x,z,yaw[,height] — один кадр pose_custom точной
  посадкой (случай, когда пресеты неприменимы).

### Аудит кеша
- scripts/audit_osm_cache.py: частотные (k,v) узлов/путей bbox сцены +
  addr:housenumber (271 зд., 16 улиц, топ: Рабочая 58) + POI с name
  (259: cafe 31, hotel 24, guest_house 19, office 18, artwork 15...).
- Ложные срабатывания словаря покрытия отфильтрованы по коду:
  jersey_barrier/goods_conveyor/outdoor_seating уже рендерятся.
- Новая Фаза 6 в ROADMAP: 13 кандидатов с числами.

### Верификация
- Кадры GOR_POSE: адресная «5» на фасаде жилого дома ✓, «причал
  пассажирский»/«Гостиный замок» (POI) ✓, «улица Портовая аллея» (улицы) ✓.
- Дефолтный прогон (3.4 км, 4330 зд., 798k вершин) — подписей 502.
- Selftest: ВСЕ ПРОВЕРКИ ПРОЙДЕНЫ (после всех правок Main.cs).

---

## v0.19.1 — фиксы по вечернему тесту (2026-11-17)

### Пикер: крах при клике по дереву (POI)
- Причина: нормали для пикера брались из `Buildings/Roads/Barriers`
  (текстурированные subset-меши, нарезанные по материалам), а вершины —
  из полных `*Pick`-буферов; диапазон записи уходил за длину массива
  нормалей → IndexOutOfRangeException (OsmPick.cs:105).
- Фикс: нормали из тех же `*Pick`-буферов, что и вершины; guard длины
  в BuildHighlightMesh (нормали только при точном совпадении, подсветка
  без них просто без grow); нулевые нормали длиной с вершины у подписей.
- ValidateAll(): проверка всех записей против источников при создании
  пикера (в логе «8303 записей согласованы»); +3 selftest → 59/59.
- Проверено в прогоне: GOR_PICK_AUTO в точку террасы 301861740 →
  `way 301861740 (building)` выбран, панель тегов, без исключений.
- POI-примитивы (деревья и пр., Src=4) выбираются тем же кодовым путём;
  категорийных ограничений в панели нет.

### Крыши: триангуляция (скрин с terrace-домом)
- Гgable side=0: скаты рвались смешанными диагоналями квадов — 2 дыры-
  клина у концов конька + Z-файт (25% поверхности). Это дефолтная крыша
  жилых домов — главный источник «некорректной триангуляции».
- Gambrel side=1: перегибы к смежному концу конька + 2 треугольника.
- Mansard: пары полки по смежному ребру, торцевые клинья вместо
  перекрывавшихся угловых колпаков.
- Saltbox: конёк смещается перпендикулярно с отсечкой концов по контуру
  (прежде выносился за стену — «шипы»-навесы).
- Dome: углы исходного контура включены в базовое кольцо (щели у
  основания на прямоугольных основаниях).
- Механическая проверка scripts/roof_coverage_check.py: покрытие скатами
  квадрата-основания для всех 12 форм × обеих ориентаций — без дыр и
  копланарных перекрытий.

### Round (скрин ангара)
- Сетка лент/торцевые веера численно без дыр; slit у конька на скрине
  соответствует gable side=0-клину (кривая подсветка полос = плоскости
  неверных треугольников). Кадр verify_round_roofs.png — кластер round-
  ангаров (46.6835/38.283) чист.

### Верификация
- Selftest 59/59; валидация пикера в 2 прогонах (8303 записи).
- Кадры: verify_terrace_gable.png (район «Водника»), verify_round_roofs.png,
  verify_pick_terrace_panel.png (панель тегов Way 301861740).
- Позы камеры для точных кадров: bbox сцены округляется по тайлам —
  брать фактический bbox из строки [3] лога, не из формулы ½extent.

---

## v0.19.2 — 5 фиксов по дневному тесту 10.1 км (2026-11-17)

### Залив города морем
- Причина: BuildSeaArea поднимал поверхность воды до высоты ВЕРШИН
  кольца (max(terrain,0)+0.15) — причалы и берег в порту (+1..3 м)
  поднимали море над городом. Данные: крупные water-полигоны малы
  (<=0.35 км2), город они не содержат — заливало именно море coastline.
- Фикс: море почти плоское — рельеф вершины учитывается только до 0.2 м
  у уреза; + отбраковка колец, замкнувшихся ПО СУШЕ (>50% точек выше
  1.2 м — неверная дуга рамки), лог «[sea] кольцо ... пропущено»;
  BuildWaterArea: вода не опускается ниже SeaLevelY (дноуглубление порта
  больше не «дыра» под уровнем моря).

### Разметка дорог видна только в подсветке
- Причина: CommitTextured И CommitChunked выбрасывали поверхности
  «_plain» (разметка дорог, линии парковок) — в подсветке она была,
  т.к. та строится из полных Pick-буферов.
- Фикс: «_plain» рендерится vertex-color материалом (CullMode off —
  заодно под box-геометрию шпал/опор). Кадр verify_markings.png:
  штрихи на невыделянной дороге.

### Скамейки/лежаки погружались в «траву»
- Причина: landuse-полигоны подняты на 0.45 м над рельефом, точечные
  POI ставились на рельеф.
- Фикс: кольца landuse копятся в Result.LanduseRings; bench/lounger/
  shelter/fountain/waste_basket/tree внутри них поднимаются на ту же
  высоту (PointInRing с bbox-предфильтром).

### ЖД: полноценное полотно
- Шпалы (2.7x0.26x0.12 м, шаг 4 м, бюджет GOR_SLEEPER_BUDGET=17000 на
  сцену — память 4 ГиБ), рельсы 3D-лентами (стенки+верх, колея 1520 мм),
  балласт как прежде. Контактная сеть: стойки + кронштейны + провод при
  railway:electrified=contact_line/overhead_lines/… (парс в
  RailwaySpec; в Ейской ветке тега нет — опоры не рисуются, данные).
- 3.4 км: вершин 938 019 против 798 099 в v0.19.1 (+140k = шпалы+рельсы).

### roof:height
- Семантика уже per wiki (roof:height — над верхом стен: parse в
  BuildingSpec 348, применение ridgeY=topY+h): кадр не снят из-за OOM
  песочницы на 10-км прогоне, код перепроверен.

### Верификация
- Selftest ВСЕ ПРОВЕРКИ ПРОЙДЕНЫ; кадр verify_markings.png (разметка
  без выделения). 10-км сцена не сохраняется в песочнице (OOM на
  сериализации 5.75M вершин: 137 в 4 прогонах, сетка 257/193,
  GOR_FLY=0/1) — визуал залива/ЖД/скамейки остаётся на пользовательский
  тест; защита моря логирует отбраковку в любой 10-км сборке.

---

## v0.19.3 — пирамида на узкой башне (way 1067655673, 2026-11-17)

- Симптом: башня (building:part, height=13, roof:height=9,
  roof:shape=pyramidal) рендерилась с плоской сиреневой «нашлепкой»
  вместо 9-метрового шпиля (эталон пользователя — Unity).
- Причина 1: порог площади для куполов/пирамид 30 м2 отсекал узкие
  ротонды — контур башни 2.6x5.5 м = 10.2 м2, roofable=false → плоская
  крыша цветом roof:colour.
- Причина 2: жёсткий кламп roof:height 0.4..8 м резал законные 9 м.
- Фикс: порог domeLike 30→10 м2; кламп roof:height/roof:angle —
  1.5·высоты стен, минимум 16 м.
- Проверка: GOR_TEST_ROOFS=1 — «shape=Pyramid topY=11.5 roofH=9» (база
  -1.5 + стены 13); кадр verify_tower_pyramid.png — высокий шпиль.
  Selftest ВСЕ ПРОВЕРКИ ПРОЙДЕНЫ (149).
- Заодно: подтверждён фикс разметки v0.19.2 (штрихи на дороге без
  выделения в том же кадре).

---

## v0.20.0 — графика/освещение: GfxEnvironment (2026-11-17)

- Новый модуль src/GfxEnvironment.cs: небо, солнце, постобработка
  вынесены из Main.BuildStaticScene. Режимы GOR_GFX=quality|fast
  (fast = прежний минимум; quality по умолчанию).
- Свет: солнце из времени суток GOR_TIME (6.5..17.5, модель
  восход/зенит 62°/закат; кламп на день), тёплый цвет при низком солнце,
  4-сплитовые мягкие тени. Ночной режим GOR_NIGHT сохранён (луна).
- Постобработка: ACES-тонемап, лёгкий туман с приземной дымкой
  (GOR_FOG_DENSITY, по умолчанию 0.00012 — первая версия 0.00035
  «замыливала» кадр в молоко), сдержанный glow (intensity 0.3,
  threshold 1.2), коррекция насыщенности. MSAA 4x + debanding в рантайме
  (GOR_MSAA/GOR_FXAA). SSAO/SSR включаются безвредно — применяются
  только в Forward+ (GOR_GFX=vulkan).
- Вода: материал materials/sea.tres (roughness 0.12, metallic 0.05) —
  вода коммитится через CommitTextured + узел textured; отражение неба
  вместо матовой краски. Цвет сохранён (vertex albedo).
- project.godot: shadow size 4096, soft_shadow_filter_quality=3, debanding.
- Проверка: selftest 149 OK; кадры gfx_quality.png / gfx_fast.png /
  gfx_sunset.png (GOR_TIME=18.6 → кламп 17.5, зол. час) — сравнение на
  набережной у порта. Итерации: 1-я версия тумана давала пересвет,
  снижены плотность/ambient/glow.

---

## v0.21.0 — Фаза 7.1: земля и поверхности (2026-11-18)

- materials/ пересобраны на ассеты Unity-архива (ASSETS.md): 61 текстур
  (альбедо jpg q92 ≤1024px, normal 512px): 17 стен, 14 крыш, 22
  surface, 8 барьеров. Везде normal-карты (3 архивных: brick/concrete/
  plaster, остальные — Sobel из альбедо). Размер материалов: 135.8 →
  36.7 МБ. chainlink.png и roadsurface/markings.png (без замены в
  архиве) сохранены из git.
- Процедурно сгенерированы (scripts/build_materials.py, FFT-fBm,
  seamless): buildingroof/shingle (гонт), terrain/grass (пучки),
  terrain/sand.
- Спеки: новые ключи — стены: cement_block/brickplaster/granite/
  limestone/marble/metal_plates/tiles/timber_framing/viny; крыши:
  copper/zinc/lead/gravel/plastic/glass/grass(зелёная)/wood/tar_paper
  (дефолт плоской крыши bitumen→tar_paper); surface: paved/sett/
  concrete_plates/fine_gravel/pebblestone/compacted/ground/sand/grass
  вместо ведёр gravel|dirt|paving; барьеры: gabion/plastic/glass.
- GOR_TERRAIN=texture: тайловая бесшовная трава вместо спутника
  (мировой трипланар 12.5 м/тайл, загрузка спутника пропускается);
  по умолчанию satellite (прежнее поведение). Дебаг-превью спутника
  в texture-режиме пропущено.
- Selftest: обновлены проверки маппинга, добавлены 3 новые
  (fine_gravel, limestone, copper) — все пройдены.
- Кадры: v021_satellite.png (регрессия = v0.20), v021_texture.png
  (та же поза с травой), v021_street.png (крупный план — фактура
  стен/крыш/асфальта).
- Известное: плоские цветовые полигоны landuse спорят с текстурной
  травой (позеленение участков) — кандидат в v0.22 (текстурный
  landuse или приглушение vertex-цвета).

---

## v0.22.0 — Фаза 7.2: фасады — окна и двери (2026-11-18)

- **Все 16 текстур стен переписаны процедурно** (scripts/build_walls.py,
  1024px + normal из карт высот, seamless): кирпич с перевязкой и
  раствором, штукатурка, бетон со швами опалубки, цементный блок,
  «дикая» кладка камня/известняка/гранита (вместо пятнистых архивных),
  гладкий мрамор, плитка, фахверк, виниловый сайдинг, метал-панели с
  заклёпками, деревянная стена, кирпич-штукатурка (цоколь), вент-фасад
  стекло, фальцевый металл. uv1_scale по типу (кирпич 1.8 м/тайл,
  штукатурка 4.5 м). Повод: «Дельфин» с грязным мрамором на кадре
  пользователя.
- **Окна на фасадах** (AddWallWindows): ряды по этажам (этаж = 3.2 м или
  из высоты), шаг 3.4 м, рама — 4 белые полосы (0.93), выступ 6 см,
  стекло — тёмный мат (0.10/0.14/0.18, roughness 0.35) на 1.5 см.
  Ряды равномерно размазаны по высоте стены (12 максимум на высотки).
  buildingwindow/frame.tres (белый) + glass.tres.
- **Дверь** на самом длинном крае здания: наличник + тёмная панель.
- **Труба + 2 вент-блока** на плоских крышах > 80 м² (детерминированный
  seed по координатам). GOR_WINDOWS=0 / GOR_ROOFPROPS=0 — выключить.
- Крыши: uv1_scale укрупнён 0.25/0.3 → 0.12/0.15 (черепица читается).
- Отладка:GOR_DBG_WIN=1 печатает раскладку окон; счётчик WinRowsTotal
  в Summary (13 381 ряд на Ейске).
- **Багфиксы в процессе**: (1) нормаль стен после коррекции смотрит
  внутрь кольца — окнам передаётся -outN (иначе окна за стеной);
  (2) AddStrip игнорировал y0 — полосы тянулись от baseY до y1, белая
  рама закрывала стекло целиком; (3) стекло с metallic 0.25 в
  compatibility отражает небо (белые окна) → матовое тёмное.
- Selftest: ВСЕ ПРОВЕРКИ ПРОЙДЕНЫ. Кадры: v022_facade/street/coast.png.

---

## v0.23.0 — Фаза 7.3: OBJ-пропы и деревья-модели (2026-11-18)

- **ObjLoader** (src/ObjLoader.cs): v/vt/f (v, v/vt, v//vn, v/vt/vn),
  usemtl-группы, веерная триангуляция, отрицательные индексы, .mtl
  (Kd/Ns/d/map_Kd, sRGB→линейное). Нормали — по граням (vn в моделях
  нет). Кеш по имени: res://props/amenity/&lt;name&gt;/.
- **12 amenity-пропов** заменяют примитивы: bench, lounger,
  waste_basket, fountain (с прозрачной водой d=0.72) + новые bbq,
  bicycle_parking, binoculars, chair, drinking_water, post_box,
  toilets, waste_disposal. Ориентация по линии для мебели, случайный
  yaw для остального. Материалы — PropMat (ключ prop/&lt;obj&gt;/&lt;mat&gt;).
- **UV-пайплайн**: Acc получил список UV (по умолчанию нули — triplanar
  их не читает), CommitTextured/CommitChunked добавляют TexUV-массив.
- **Деревья**: MultiMesh-конусы → меш в barAcc: ствол-цилиндр (кора,
  текстура борозд) + крона из блоб-эллипсоидов с шумовым смещением.
  Три силуэта: лиственное (шар), тополь (узкая колонна из 3 блобов),
  ель (ярусы, темнее на 30%). Листва — leaves.jpg с vertex-color
  тонированием per-tree (hue/яркость по seed).
- POI: 1890 (деревья 963). Selftest: ВСЕ ПРОВЕРКИ ПРОЙДЕНЫ.
  Кадры: v023_facade/street/coast.png.

---

## v0.24.0 — Фаза 8: финальная полировка (2026-11-18)

- **Ночная засветка окон**: стекло фасадов стало ночным-осведомлённым.
  День — прежнее тёмное стекло (tres); при GOR_NIGHT=1 — почти чёрное,
  а ~35% окон (хэш стены, детерминированно) — материал glass_lit с
  тёплым emissive (1.0, 0.72, 0.38) × 2.3 — город «горит окнами»,
  сочетается с фонарями Ф5.3 (11 091 lit-окна на карте Ейска).
- **Цокольная полоса**: тёмная бетонная полоса 0.55 м по периметру всех
  стен высотой > 2.2 м (выступ 3 см, текстура plinth.jpg с подтёками,
  vertex-color тон) — 20 869 сегментов. Отвечает за «заземление»
  зданий, отделяет фасад от земли.
- **Тени деревьев**: блоб-кроны v0.23 отбрасывают тени (CastShadow On
  по умолчанию) — подтверждено на дневных кадрах.
- Сводка: POI:1890 (деревья 963), вершин 3.79 млн. Selftest: ВСЕ
  ПРОВЕРКИ ПРОЙДЕНЫ. Кадры: v024_street_day/street_night/coast_night.png.

---

## Эталонная поза для доработок (2026-11-18)

Референс пользователя — скриншот старой версии рендера (upload/gfx_sunset (1).png):
вид вдоль Пляжной улицы на часовню Святой Троицы (синий шпиль roof:colour
#6e12de, h13) от базы отдыха «Салют». Подобрано 7 итерациями (решение по
меткам Yeiskwind/Песчанная коса/Салют/Приазовье + итеративный съём):

- **GOR_POSE=899,366,-30,12** (x, z, yaw, height) =
  46.736572N 38.288154E, высота 12 м, взгляд СВ вдоль Пляжной улицы.
- Контрольные ориентиры кадра: шпиль часовни ≈ (470,390) экрана,
  «Yeiskwind» слева ≈ (270,455), «Салют» справа, кран порта и лиман
  на правом горизонте, «Песчанная коса» слева.
- Все последующие визуальные доработки сравниваем на позе
  899,366,-30,12; кадр v0.24 — download/v024_reference_pose.png,
  сравнение — download/reference_match.png.

---

## v0.25 — Трава-билборды (Фаза 9.1, 2026-11-18)

Плоский зелёный полигон заменён объёмной травой по всему свободному
грунту. Что вошло:

- **GrassLayer.cs**: выборка пучков кольцами плотности вокруг поз камер
  (референсная GOR_POSE в приоритете; аэро-пресеты без травы — не видят
  её). Исключения: дороги (+обочина 0.7 м), парковки, здания (+0.6 м),
  вода, причалы/волнорезы; буст плотности ×1.7 на landuse=green.
  Проплешины и сухие пятна — value-noise маской (scale 20 м).
- **Слои**: billboards-пучки (MultiMesh, меш-квад XY, атлас 4 тайла:
  2 зелёных, сухие колосья, разнотравье с цветами) + «ковры» — крупные
  плоские quads 3.5–7 м с текстурой травяного пятна (grass_cover.png)
  — дают сплошной фон при малом числе инстансов + валуны.
- **Шейдер**: цилиндрический билборд на камеру по Y, ветер vertex-sway
  по TIME+фаза, per-instance COLOR (sx, sy) и CUSTOM (фаза, dryness),
  дистанционный discard-fade 125–160 м, AO у основания.
- **Бюджет**: 150k пучков + ~6.8k ковров + валуны, ~2 с сборки.

### Найденные грабли (важно для будущих слоёв)

1. **MultiMesh.SetBuffer(float[]) в этом билде 4.7 молча не
   рендерится** — инстансы invisible. Рабочий путь: SetInstance-
   Transform/Color/CustomData (паттерн AddPoiLayers). Диагноз ставился
   по красной debug-заливке.
2. **world_vertex_coords + MultiMesh**: входной VERTEX приходит БЕЗ
   инстанс-трансформы (инстансы «стаканом» в origin чанка). Переход на
   model-space: Godot сам применяет MODEL_MATRIX (= нода × инстанс) к
   VERTEX после vertex(); масштаб пучков перенесён в COLOR.
3. **Инстанс-координаты относительны ноде чанка** — из мирового origin
   надо вычитать центр чанка (нода позиционируется в центре для
   VisibilityRange).
4. **llvmpipe (софт-рендер песочницы)**: потолок ~150k инстансов в
   широком фрустуме (230k+ → SIGKILL/segv на аэро-пресетах). Травяные
   ноды скрываются после эталонного кадра (GrassLayer.SetVisible).
5. GOR_GRASS=0 выключает слой; GOR_GRASS_BUDGET/GOR_GRASS_ROCKS —
   параметры.

Selftest: ВСЕ ПРОВЕРКИ ПРОЙДЕНЫ. Кадры: download/v025_grass_reference_
pose.png, сравнение download/v025_vs_reference.png. Эталонный ракурс
поза 899,366,-30,12 (под скрин gfx_sunset); фотореалистичный эталон
1794954853202.jpg снят с более высокой камеры (~20 м) — подгонка позы
под него — следующий шаг (9.1.1).

### 9.1.1 — Эталонная поза под фотореал (v0.25.1, 2026-11-19)

GOR_POSE получил 5-й параметр — pitch вниз в градусах (раньше камера
всегда смотрела на горизонт, из-за чего кадр был «половина неба», а
земля сжималась в нижнюю треть). Новая эталонная поза:
**GOR_POSE=912,368,-39,21,-16** (21 м высота, yaw -39°, pitch -16°).
Перебрано 6 кандидатов (A–F): дорога-диагональ слева, территория
«Салюта» крупно справа, кран 0.67 (эталон 0.75), лиман справа,
море слева-вдали — совпадают. Часовня на 0.26 (в эталоне 0.40) —
позиция объекта из OSM, экранная координата зависит только от позы;
компенсируется следующими шагами (деревья вдоль дороги, опоры ЛЭП).
Кадр: download/v0251_pose_photo_reference.png, свёрка:
download/v0251_pose_match.png.

## v0.26 — Деревья v2 (Ф9.2, 2026-11-19)

Кроны блобов заменены пересекающимися alpha-квадами с текстурами
листвы (assets/leaf_deciduous|poplar|pine.png, scripts/
leaf_textures.py): лиственное — крест из 3 квадов + юбка, тополь
пирамидальный — узкая высокая крона (вдоль tree_row), сосна — крест +
ярусные юбки темнее. Шейдер tree/leaves_*: alpha-discard 0.5, cull
off, ветер — sway через sin(TIME)+фаза по мировой позиции, вес —
COLOR.a (задаётся per-quad по высоте кроны), тон дерева — COLOR.rgb
(HSV-вариация). Дальний silhouette-billboard за 300 м сознательно не
вводится: llvmpipe, деревья вдали < 10 px. Тон листвы поднят до
эталона (HSV V 0.72+0.20). Selftest OK.

## v0.27 — Провода (Ф9.3, 2026-11-19)

Слой электролиний в barAcc (plain vertex color, чанкируются):
- EmitBar — ориентированный брус между точками (ноги, траверсы,
  сегменты проводов); EmitWire — catenary полилиния с провисом
  2% пролёта (низковольт) / 2.5% (110 кВ), 4-6 сегментов на пролёт.
- EmitPole — деревянная А-опора: ноги, траверса поперёк линии,
  изоляторы. topPin — портал 110 кВ (11.5 м, 3 провода), уличная —
  8.6 м, 2 провода на концах траверсы.
- Источники: OSM power=line (в сцене Ейска линий нет — все южнее
  границы, hvLines=0 честно) + процедурные уличные линии вдоль
  primary/secondary/tertiary/unclassified/residential/living_street
  с шагом 46 м, скип воды (grid < -1.2 м). Порог воды изначально
  был 0.6 м и вырезал приморские улицы (Пляжная у лимана ~0.5 м
  высоты) — 61 опора; после фикса 216 опор / 141 пролёт.
- Итог: опоры вдоль улиц как в эталоне; провода тонкие (радиус
  4.5 см) — на llvmpipe заметны вблизи, на GPU читаются лучше.
Selftest OK.

## v0.28 — Фасады v2 (Ф9.4, 2026-11-19)

Часть пункта уже закрыта в v0.22–0.24: нормал-мапы кирпича/штукатурки
(buildingwall/*_normal.png в .tres), шифер/metal_seam/tar_paper на
крышах (RoofTextureKey), вент-блоки и трубы на плоских крышах
(AddRoofProps). Добавлено недостающее:
- подоконники-отливы под каждым окном (вылет 9.5 см, светлый бетон);
- козырёк над входной дверью (1.56×0.6 м, тёмный бетон).
Затёки под окнами сознательно не вводятся (opaque стены, полупрозрач-
ность недоступна без смены конвейера). Selftest OK.

## v0.29 — Дороги v2 (Ф9.5, 2026-11-19)

- Изношенный асфальт: materials/roadsurface/asphalt_worn.jpg (трещины,
  заплатки со швами, выцветшие колеи; scripts/road_textures.py) +
  .tres с тем же normal; выбирается детерминированно по hash way
  (45% дорог).
- Гравийная/грунтовая обочина (BuildShoulderRun, 45 см, без
  бордюра-ступеньки) по краям улиц жилой зоны там, где нет тротуара;
  материал gravel/dirt по hash.
- Потёртая разметка: яркость сегмента 0.55..0.95 по hash (EmitSolid-
  Line); штриховка не тронута (selftest DashWindowsIn).
Selftest OK.

## v0.30 — Вода и берег (Ф9.6, 2026-11-19)

- Шейдер воды (WaterMat, замена sea.tres): процедурные нормали волн
  (2 синуса по мировой позиции + TIME), vertex-рябь, fresnel-микс
  с «небом» (умеренный 0.32 — на llvmpipe сильный fresnel заливал
  дальнюю воду белым крапом), metallic 0.02 / roughness 0.32
  (шарп-спекуляр давал шум). Нейтрален по яркости против sea.tres
  (167 vs 166) и даёт живую рябь в кадре.
- Пена у кромки: реализована, но ОТЛОЖЕНА — без depth-fade полосы
  попадают на дамбы салин и рамочные дуги морских колец («крап» по
  воде, 3 попытки гейта по высотам/радиусу не спасли на llvmpipe).
  Вернуть в v0.33+ с depth-texture. GOR_NO_FOAM не нужен — выключено.
- Брёвна-плавник: стволы на берегу вдоль кромки (hash 18%, тёмное
  дерево). Волнорезы/молы — барьеры с v0.14.
Selftest OK.

## v0.31 — Небо и свет (Ф9.7, 2026-11-19)

- Кучевые облака: Y-билборды на шейдере травяного паттерна
  (cull_disabled, discard 0.38, лёгкий EMISSION), текстура
  assets/cloud.png (scripts/cloud_texture.py). 9 облаков дальним
  кольцом вокруг центра + 6 вокруг эталонной позы (с pitch-вниз
  камерой небо видно узкой полосой — низкое кольцо у позы даёт
  гарантированные облака в кадре). GOR_CLOUDS=0 — выключить.
- **Грабли**: StandardMaterial3D+FixedY billboard не отрисовался;
  первый вариант шейдера облаков имел uniform `tint : source_color
  = 1.0` (source_color на float) — SHADER ERROR молча убивал
  материал (все облака невидимы при «успешном» билде). Диагноз —
  grep SHADER ERROR в логе. Правило: float uniform без source_color.
- Дымка (GOR_FOG), bloom, тёплый послеполуденный свет (GOR_TIME=15),
  SSAO/SSR Forward+ — уже в v0.20.
Selftest OK.

## v0.32 — Мелочи (Ф9.8, 2026-11-19)

- Процедурная уличная мебель: скамейки/урны/баки (waste_disposal) у
  уличных опор ЛЭП с шагом-шансом 40% (33 bench + 23 waste) — в OSM
  Ейска bench/урны отсутствуют (16 shelter на сцену). Ориентация
  вдоль дороги, позиция у кромки проезда.
- Dirt-тропинки — уже с v0.13 (footway/path → dirt-ленты 1.5-1.8 м).
Selftest OK.

---

## Итог Фазы 9 «к эталонному качеству» (v0.25–v0.32, 2026-11-19)

Все пункты дорожной карты выполнены коммитами:
- v0.25 трава-билборды + ковры + валуны (146k пучков), грабли
  SetBuffer/world_vertex_coords/llvmpipe задокументированы;
- 9.1.1 эталонная поза GOR_POSE с pitch (5-й параметр);
- v0.26 деревья v2 (кроны alpha-квадов, 3 силуэта, ветер);
- v0.27 провода (А-опоры, catenary, 216 опор/141 пролёт);
- v0.28 фасады v2 (отливы + козырьки; нормали/шифер/венты с v0.22);
- v0.29 дороги v2 (asphalt_worn, обочины, потёртая разметка);
- v0.30 вода (нормали волн + fresnel, брёвна; пена отложена);
- v0.31 небо (кучевые облака; source_color-uniform грабли);
- v0.32 мебель (бench/урны/баки процедурно).
Каждая версия: рендер эталонной позы + selftest «ВСЕ ПРОВЕРКИ
ПРОЙДЕНЫ» + push. Кадры — download/v025…v032_*.png.

## v0.33 — leaf_type кроны + height узлов (Ф6, 2026-11-19)

- leaf_type/leaf_cycle узлов natural=tree (1439 в кеше Ейска):
  needleleaf/evergreen → сосна, broadleafed/deciduous → лиственное/
  тополь; без тегов — прежний hash. height узла — масштаб дерева
  (clamp 0.6–2.2, база 6.2 м).
- TagHeight(): height/building:height «12», «12.5», «12 m/м» → метры.
  Применено к man_made-узлам (мачта 20, флагшток 12, вышка 12,
  антенна 15, маяк 12, труба 28, свая 6, створ 5 — дефолты) и
  street_lamp (дефолт 6 м, clamp 3–14; головка фонаря смещается
  вместе с высотой).
- tourism=artwork/attraction проверен — уже рендерится памятником
  (EmitMonument, v0.14).
Selftest OK.

## v0.34 — отели/гостевые дома, gazebo, навесы (Ф6, 2026-11-19)

- tourism=hotel|guest_house|hostel на УЗЛАХ без тега building —
  объёмный корпус-примитив (EmitHotelVolume): 9–13×6–9 м, 2–3 этажа,
  плоская крыша со свесом и парапетом, тёмный вход; поворот по хэшу.
  Подпись имени приходит из 5.5 (tourism-приоритет). Узлы с тегом
  building=* — аннотации на корпусах, дубликат не рисуется.
- shelter_type=gazebo (16 в кеше) — новый POI-меш «беседка»: пол,
  4 столба, двускатная крыша коньком (PoiMesh.Gazebo, категория в
  selftest-списке).
- amenity=waste_disposal — над OBJ-контейнером навес (4 стойки +
  плита) — контейнерная площадка из Ф6.
Selftest OK.

## v0.35 — LOD окон дальних чанков (Ф7.6, 2026-11-19)

CommitChunked: окна (buildingwindow/glass, glass_lit, frame) вынесены
в собственные чанк-узлы с VisibilityRangeEnd = min(формула, 800 м) —
за 800 м стены и крыши видны, окна исчезают (эфф. вершины -25…-30%).
Стены/крыши остаются без ограничений.
Сознательно не делается (llvmpipe): билборды деревьев > 300 м (в
кадре < 10 px, подтверждено v0.26); прогон 60 FPS на среднем GPU —
пользовательский тест. Трава-кольца плотности уже были (Rings в
GrassLayer, v0.25). Selftest OK.

## Итог закрытия ROADMAP (2026-11-19)

Ф4.2/4.3/4.4 — все пункты подтверждены в коде (width/incline/
lane_markings/area, wood/metal, seawall/wire/hedge; building_passage
— сознательный скип, 2 объекта). Ф6 — все строки закрыты или
помечены deferred (boundary, атрибутные вариации лавок). Ф7.4/7.5/
7.6 — закрыты сdefer-ами (прибой, билборды деревьев). Бэклог: 1/2/
4/5 реализованы (v0.21–0.24, Ф9), 3 (bad-case крыш) — нужен список
от пользователя после теста.

## Правило «остановиться и запросить» (2026-11-19)

Пользователь установил правило: при нехватке ассетов/данных/возможностей
для КАЧЕСТВА — сохранить результат (коммит+push), зафиксировать контекст
(devlog+ROADMAP+ASSETS-заявка), запросить конкретное у пользователя и
остановить задачу, не делая заглушек. Записано в docs/AGENT_RULES.md с
журналом применений. Немедленно применено: пена прибоя (EmitCoastProps,
заготовка v0.30) официально запаркована — DEPTH_TEXTURE недоступен в
gl_compatibility на llvmpipe, depth-fade проверить негде; в заявку №2
добавлена alpha-текстура пены (P2), возобновление — на GPU пользователя
(Forward+) или с текстурой. Дорожная карта без этого деферра закрыта
полностью; ждём поставку заявки №2 (P0: деревья/фонарь/опоры/песок/
асфальт).

## v0.37 — режим пешехода (2026-11-20)

**Управление**: клавиша N — переключение полёт/пешеход (и наоборот);
GOR_PED=1 — старт сразу в пешеходе. В пешеходе:
- камера всегда на уровне глаз **1.7 м** над рельефом (не ниже зеркала
  моря 0.18 м — можно зайти в воду по грудь, камера не уходит под воду);
- WASD — ходьба **5 км/ч**, Shift — бег **12 км/ч**; движение в
  плоскости взгляда (только yaw), то же экспоненциальное сглаживание;
- Space/C и колесо скорости не действуют (высота фиксирована);
- HUD: «пешеход N.N км/ч» вместо м/с, высота над рельефом ~1.7 —
  видно прямо в статусе; справка управления дополнена «N — пешеход».

**Реализация**: FreeFlyCamera — SetPedestrian/PedGround, делегат
GroundAt (Main: grid.SampleClamped, late-binding на _gridRef);
посадка работает и при FlyEnabled=false — GOR_PED=1 + GOR_POSE даёт
кадр с уровня глаз для прогонов.

**Проверка**: selftest OK; кадр GOR_PED=1 GOR_POSE=912,368,-39,21,-16
(запрошенная высота 21 м игнорируется, посадка y=1.9) — забор,
трава и стены дома с уровня глаз. Ограничение: коллизий со зданиями
нет (физика не строилась) — сквозь стены пройти можно; при нужде —
отдельная задача (AABB-коллайдеры зданий).

## v0.38 — текстуры заявки №2 (2026-11-20)

Пакет: 20 сгенерированных текстур (сплит-архив Downloads). Конверсия
scripts/convert_assets_v2.py: tileable → кроп-квадрат 1024, сшивка
шва (roll+гаусс в эллипсе центра), jpg q92 + normal из альбедо
(Sobel, сила по типу 0.6–2.4) + .tres (world-triplanar, scale по
метражу плитки); alpha-атласы → PNG с альфой (листва/хвоя — вырез
по белому, окна — flood fill белого от краёв, пена — alpha=яркость).

Подключено (все в materials/, код-маппинг):
- стены: plaster_beige/yellow/grey, brick_white, brick_orange —
  «народный набор» безтеговых жилых домов (ApplyVernacular, hash по
  центру: 28/12/10/22/10 %; tint white — цвета вшиты);
- крыши: slate — замена на волновой шифер (scale 0.67), proflist,
  falz — hash 38/18/10 % у скатных крыш без roof:material
  (RoofTagged-флаг в BuildingSpec; tint 0.88/0.90/0.92 — выгоревшие);
- дороги: asphalt_worn — фото-замена (scale 0.18);
- тротуары: prom_slabs (плитка набережной) вместо concrete;
- забор: 45 % без fence_type/material → proflist (tint white);
- пляжи (natural=sand|beach): terrain/sand.jpg текстура вместо
  плоского цвета (tres новый, scale 0.31);
- деревья: leaves.tres → фото-атлас с альфа-scissor (0.45), свет
  текстуры поднял +30 % под зелёный tint крон; pine.tres — запас
  (подключение leaf_type — v0.39);
- окна-витражи (window1/2.png, alpha) и пена прибоя (sea/foam.png)
  сконвертированы, код-подключение — v0.39.

Грабли: (1) Godot run не импортирует новые ресурсы — нужен прогон
`--headless --import` с PATH, содержащим dotnet (иначе mono-крэш —
«стены чёрные»); (2) ndimage.label вызывать на маске БЕЛОГО, а не
на краевых точках (фоновая область флаг по краям).

Проверка: selftest OK; эталонная поза — кирпичный дом с сеткой,
рёбра профлиста, выгоревший шифер, песок вдоль кромки, пучки травы;
0 Failed-loading в логе рендера.

### v0.38.1 — откат фото-атласов листвы

Подмена assets/leaf_{deciduous,poplar,pine}.png фото-атласами
(материал крон — ShaderMaterial с Image.LoadFromFile, мимо импорта)
даже с подгоном среднего тона (match по непрозрачным пикселям ref) и
резким alpha-порогом даёт бледные кроны: мелкие листья фото-атласа
просвечивают небом в промежутках, у процедурного лист крупнее и
плотнее слипается. Атласы откатаны (git), листья лежат в
materials/tree/leaves|pine.png — к подключению после поставки моделей
деревьев (Ф7.3) или доработки шейдера (плотность/подсветка).

### v0.39 — пропы заявки №3: 17 OBJ-моделей подключены

Поставка yeysk_props_v1.zip: деревья ×3, фонарь, опора СВ-95,
остановка, ворота+калитка, киоск, качели/горка/карусель, стела,
водонапорка, кран, лодка, зонт кафе. Валидация ТТХ — все в допуске
(scripts/validate_props.py); альфа вырезов — в RGBA-канале PNG.

Код: ObjLoader — групповые пути props/<группа>/, map_d → alpha-scissor
(без сортировки, лес 963 крон), грани без vt → UV(0,0) (фикс падения
загрузки 8 моделей); PropMat — VertexColorUseAsAlbedo (тинт листвы
per-tree через EmitObj tint), эмиссия головки фонаря ночью; EmitPole —
модель СВ-95 с точками подвеса проводов по траверсе (8.98·s);
EmitStreetLamp — модель с кронштейном вдоль dir; AddTree — модели
по leafHint/хешу с процедурным фолбэком; bus_stop — павильон+табличка
со сдвигом; barrier=gate — ворота/калитка; кран и водонапорка — в
EmitManMadeNode (узлы man_made; water_tower добавлен в список);
мемориалы/монументы — стела; киоск — vending/ice_cream; cafe_set —
50 % кафе; лодки — по пляжным полигонам; инвентарь площадок — по
узлам (1–2) и полигонам (2–3), счётчик в Summary.

Проверка: selftest OK; эталонная поза — модельные тополя/лиственные
кроны с alpha-вырезом, ЖБ опоры с траверсами, кран-модель в порту;
0 ошибок [obj]; notimplemented.txt пуст. Ночь — горящие окна, ночная
сборка без ошибок.

Ограничение llvmpipe: сцена выросла до 5.9 млн вершин — при 4 ГБ RAM
контрольные кадры гоняются с GOR_GRASS=0 GOR_MIPMAPS=0 GOR_NO_LABELS=1
(OOM на траве при полной сборке); на пользовательском GPU ограничения
нет. Эмиссия головок фонарей ночью требует точечной позы у lit-улицы —
v0.39.1.


### v0.40 — пропы заявки №4: 37 OBJ-моделей подключены (партия №2)

Поставка yeysk_props_v2.zip: знаки перехода/уступи, гидрант, светофор,
вышка сотовой связи, шлагбаум, жд-тупиковый упор, будка ТП, труба с
полосами, флагшток с alpha-флагом, статуя, обзорная башня, мачта
освещения, маяк, ВЛ 35-110, банкомат, сити-стела, билборд, бетонный
блок, воркаут, ёмкость-силос, пожарный бак, спасательная вышка, стойка
с кругом, турникет, цепь, аттракцион, инфощит, камеры, крест, столы,
раковина, такси, велопрокат, урна. Валидация ТТХ: 35 OK + 2 WARN
приняты по ТТХ заявки (cctv_cam — голова на стойку, lift_gate — стрела
30°) — scripts/validate_props_v2.py.

Код: таблица PoiPropTable (24 простые замены, ориентация 0/1/2),
перекрёстки — sign_ped/traffic_light у зебры, переезды + шлагбаум,
барьеры (block/turnstile/lift_gate → OBJ), EmitManMadeNode (mast/
chimney/flagpole/tower по tower:type/lighthouse/storage_tank → OBJ),
EmitPowerNode → будка, EmitHVPole — pylon_35 с точками подвеса
(15.5/17.6 м), chain-линии тайлами, аттракционы по центрам полигонов,
статуя для artwork и memorial=bust/statue. isPoiTag расширен
(traffic_signals/give_way/stop/speed_camera/buffer_stop/advertising/
attraction/sport; man_made: surveillance/cross).

Память (OOM llvmpipe 4 ГБ): barAcc пересёк удвоение списков 4M→8M —
пресайз Acc(capHint) + SkipMainColor (цвета/UV не дублируются в главные
списки barAcc, пикер читает позиции+нормали) + пикерные меши только при
CollectPicks (GOR_PICK=0 −0.13 ГБ). Selftest: CollectPicks=true в
RunSelfTest (MaxYOf через BuildingsPick ?? Buildings).

Проверка: selftest 153/153 OK; кадры v0.40_frames (эталон центра 21 м +
3 уровня глаз): деревья/кран/стела; [dbg] accs: bar=4.31M; POI:2150
(+105 новых объектов); notimplemented.txt пуст.

Процедура кадров в пересобранной песочнице: инструменты в
/tmp/my-project/tools (godot 4.7.2 mono + dotnet), DISPLAY=:99 (Xvfb),
GOR_TOKENS_FILE=/tmp/my-project/secrets/mapbox_tokens.json,
GOR_FLY=0 + GOR_POSE=x,z,yaw,h,pitch → авто-screenshot + Quit; вместе с
GOR_PED высоту задавать 5-м параметром позы (2 м). Мониторный сброс
Roslyn-сервера (dotnet build-server shutdown) — −320 МБ baseline.

## v0.41 — Партия пропов №3 (заявка №5) + ЖД-текстуры (2026-11-21)

Приёмка yeysk_props_v3.zip: 7 моделей — validate_props_v3.py 7/7 OK
(big_wheel 2752 tri/H34.5/Ø32.3; weighbridge 240; shower_cabin 276;
carousel_zoo 852; animal_horse 468; animal_deer 460; sign_parking 94,
текстура sign_p.png). Текстуры rail: ballast.jpg 512² бесшовная,
sleeper.jpg 256². props/ 66→73.

Подключение:
- POI-таблица: amenity=weighbridge → infra/weighbridge (5 узлов, 1
  внутри корпуса — ок), amenity=shower → beach/shower_cabin (6),
  amenity=parking → infra/sign_parking (mode 2; у узлов lineDir пуст —
  хеш-yaw, пластина может встать ребром — не баг).
- Спец-ветка ways attraction без building: big_wheel (в сцене 1 из 3 —
  парк, остальные за краем), carousel (1 «Вертолетик»; остальные —
  здания/бассейн), animal (2 загона; вольеры с building=* — здания).
  EmitAttraction: центр кольца, хеш-yaw, у animal — 2 фигуры
  (horse/deer) со сдвигом 3 м.
- v0.41.1 guard: проп аттракциона не ставится при
  grid.SampleClamped(cx,cz) < SeaLevelY−0.4 — острова зверинца в
  лимане не замаплены coastline'ом (рендер даёт воду, проп бы утонул).
- ЖД: балласт → materials/rail/ballast.tres (triplanar world, uv1_scale
  0.7 — крупный камень при 0.3 читался как брусчатка; vertex-tint
  белый), шпалы → rail/sleeper.tres (0.5) с возвратом
  SetMaterial(null) перед рельсами; заброшка без изменений (dirt).
  BallastColor (0.46,0.44,0.41) больше не используется.

Проверка: selftest 153/153 OK; кадры verify_v3_* (park — колесо с
кабинками + карусель «Вертолетик», rail/weigh/signp — пересъёмка без
травы GOR_GRASS=0, weigh вертикально сверху). POI:2150→2184. Урок:
yaw в Godot — не компас: yaw 90 = ЗАПАД (dir = −sinθ, −cosθ);
повторить при ручных позах. notimplemented.txt пуст.

## v0.42 — Регион-тест Сергиев Посад: высоты на склонах (2026-11-21)

Смена полигона по запросу пользователя (центр 56.310704N 38.130406E —
Троице-Сергиева Лавра; пресет `scripts/region_sergiev_posad.sh`,
env GOR_CENTER_*). Ейск остаётся основным полигоном разработки.

Загрузка: Overpass 429 на трёх инстансах → osmapi fallback (8 с); кеш
osm_s56.2922_w38.1006_n56.3165_e38.1445.json (28070 узлов, 5185 путей,
309 отношений). Тайлы Mapbox z13/z15 (16 шт) — снимок зимний (снег).

Проблемы, выявленные холмистым регионом (в плоском Ейске не видны):
1. Стены не следовали склону: baseY = min(кольца)−1 → дома-«монолиты»
   на косогорах, купола башен торчали из земли без стен.
2. Вода-полигоны плоской на минимум берега — зеркала топились в склонах.
3. building:part-мультиполигоны (132 отн., теги только на relation —
   Успенский собор и его части) не диспетчились.
4. Культовые здания без height/levels получали дефолт 5 м → барабаны
   с min_height=20 «висели» в воздухе.
5. roof:shape side_hipped/crosspitched и barrier:material metal_bars —
   в notimplemented.

Фиксы:
- AddRingWalls: пер-вершинные низы стен (местная земля −0.6 м), крыша
  плоская topY = max(рельеф)+height; окна от верхнего угла фундамента;
  горизонтальный цоколь на крутом склоне (перепад в стене > 1.2 м) не
  рисуется.
- BuildBuilding: grounds[] по всем вершинам кольца и дырок; worship без
  height/levels → 22 м (building=cathedral|church|temple|monastery|
  basilica, amenity=place_of_worship).
- BuildWaterArea: пер-вершинный уровень terrain+WaterLiftLevel (не ниже
  SeaLevelY); EmitFlatTris/FanFallback с массивом высот; ленты
  (BuildRibbonRun) уже сэмплировали по точкам — без изменений.
- МП: isBuilding += building:part → зданий 2918→3020 (+102 части
  соборов Лавры).
- ShapeFromTag: side_hipped→Hip, crosspitched→Saltbox;
  BMaterialKey: metal_bars→metal.

Диагностика «зависания» первого прогона: НЕ баг — холодная компиляция
шейдеров llvmpipe (первый кадр региона 500+ с, повторные 40–90 с;
бисект: terrain-only 27 с, OSM-no-grass 44 с, полный с травой 41 с,
низкая поза с травой после прогрева — ок). Урок: при оценке времени
прогона учитывать прогрев шейдерного кеша Godot.

Проверка: selftest 153/153 OK; кадры sp_w1_lavra_fixed (ансамбль Лавры
собран, монолиты исчезли), sp_w2_domes_fixed (луковичные купола на
барабанах, вода в долине Кончуры), sp_v3_city_fixed (пруд на склоне).
Известное: купола серые (metal_seam — цвета не тегированы), окна-сетка
на соборах как на жилых (спец-разметки культовых нет) — бэклог.

## v0.42.1 — Регион-тест СП: утечка материала стен, окна по правилам, купола (2026-11-21)

Запрос пользователя (скриншоты уличных видов): onion-крыша плоская,
городская стена чёрная с окнами, «половина здания белая, половина
чёрная», окна на башнях/стенах не нужны.

**Главный баг — УТЕЧКА МАТЕРИАЛА СТЕН (существовал с v0.24):**
AddWallWindows внутри цикла AddRingWalls переключал буфер Acc на
buildingwindow/glass(_lit), и СТЕНЫ СЛЕДУЮЩИХ РЁБЕР УЕЗЖАЛИ В
СТЕКЛЯННЫЙ МАТЕРИАЛ — glass.tres (0.20,0.25,0.31), без vertex color →
каждая стена, кроме первого ребра кольца, рендерилась тёмно-синим
стеклом. Симптомы: «чёрная стена с окнами» (551734630: 1 светлое ребро
из 6), «половина здания белая, половина чёрная» (первое ребро / остальные),
тёмно-синие многоэтажки на аэрокадрах СП (и Ейска — маскировалось
малой этажностью и солнечными ракурсами). Фикс: wallMat-параметр
AddRingWalls, SetMaterial(wallMat) на каждом ребре до tri стен (и на
дырках). Выявление: GOR_WINDOWS=0 дал светлые фасады на той же позе →
окна меняют материал стен; изолированный рендер (GOR_ONE_BUILDING —
ВАЖНО: без префикса w:, голый id) показал здание светлым → стекло в
полной сцене. GOR_PICK_AUTO в fly-режиме — точная идентификация
объекта по координатам.

**Прочие фиксы:**
- domeLike += Onion и Round: апсиды/барабаны с roof:shape=onion (way
  447825212, 17-угольник, roof #FFBE60 золото) прежде получали плоскую
  крышу; ShapeFromTag: half_dome → Round, zakomar → Round (закомара),
  cross_gabled → Gable, side_hipped → Hip, crosspitched → Saltbox.
- Правила окон (запрос): windowless для building=tower/city_wall,
  ЛЮБОГО barrier=*, культовых (cathedral/church/temple/monastery/
  basilica, amenity=place_of_worship) и частей (building:part=apse/
  tower/dome/drum/bell_tower) — оконная сетка на крепостной стене
  Лавры исчезла.
- Named-цвета: sienna, cadetblue, maroon; BarrierSpec: metal_bars (и в
  ветке material, и barrier:material) → metal.
- Обмотка стен согласована с флипом нормали на вогнутых контурах
  (материалы стен cull_disabled — на видимость не влияла, но теперь
  корректна для будущих cull_back).
- Ambient: Sky → Color (0.56,0.61,0.70) energy 1.0 (GOR_AMBIENT_E —
  оверрайд): Sky-радианс в gl_compatibility/llvmpipe давал слишком
  тёмные теневые фасады. glass.tres посветлён 0.10→0.20 albedo.
- GOR_ONE_BUILDING фильтр принимает голый way id (w: префикс не
  парсился — «изолированные» рендеры были полными сценами).

**Урок пайплайна:** после отката рабочего дерева песочницей
инкрементальный msbuild МОЛЧА пропускал перекомпиляцию (obj-кеш
старше исходников) — «успешные» сборки не обновляли
.godot/mono/temp/bin DLL, рендеры шли на старом коде. Диагностика:
stat dll vs src mtimes; лечение: rm -rf .godot/mono/temp/obj bin перед
сборкой после любых git-операций/откатов. Чистая сборка вскрыла и
реальную ошибку компиляции (away вне scope) под маской инкремента.

Проверка: selftest 153/153; кадры sp_h2_final (та же поза, что
скриншот пользователя: все фасады светлые, «половина/половина»
исчезла, жёлтый/оранжевый корпуса по тегам), sp_h1_lavra_final,
sp_h3_wall_final (стена белая, без окон), sp_yeysk_control (Ейск без
регрессий — парк, колесо, карусель, деревья). Остаток nilog: motley (2).

## v0.42.2 — N-независимые луковицы (onion) и купола-ротонды (2026-11-21)

Скриншоты пользователя (СП, стены/башни Лавры): над белыми барабанами
собора — тёмные «паруса» вместо луковиц, у стеновых башен — усечённые
жёлтые колпаки.

**Причина:** BuildOnionRoof был жёстко 4-угольным (for i<4, pts[i],
Mid(i,(i+1)%4)) — v0.42.1 открыл ему многоугольные кольца
(domeLike += Onion/Round), и на 9/17-угольных барабанах он строил
«луковицу» из 4 случайных точек окружности → перекошенный парус.
BuildRoundRoof (цилиндрический свод) тоже квадро-специфичен.

**Фикс:**
- BuildOnionRoof переписан по образцу N-независимого BuildDomeRoof:
  пересемплирование контура по периметру (20 точек + исходные вершины,
  углы не срезаются) + профиль луковицы (талия 0.72@40%, раздува
  0.98@72%, сужение, шпиль 1.12h). Работает для 4..N вершин.
- roof:shape=round при outer.Count >= 5 → BuildDomeRoof (полусфера,
  N-независимый); свод BuildRoundRoof остался для 4-угольников.
- Пятницкая башня: roof:height=0.5 (тег маппера) → почти плоский шатёр
  — это данные, не баг; жёлтые колпаки стеновых башен = onion с
  roof:colour=#FFBE60 (золото по тегам ✓), теперь строятся луковицами.

Проверка: чистая сборка (rm obj bin — см. урок v0.42.1), DLL свежий,
selftest 153/153; кадр на позе скриншота пользователя (sp_r3): синие
луковицы на белых барабанах собора, «паруса» исчезли; Ейск (sp_rc) —
парк/колесо/карусель без регрессий.

## 2026-11-22 — Восстановление песочницы: сборка и selftest зелёные; блокер — токен Mapbox

Песочница пересоздана: в /home/z/my-project уцелел только git-репозиторий;
tools/, secrets/, tile_cache/ и скрипты песочницы потеряны. Восстановлено.

### Окружение
- Установлен **.NET 8 SDK 8.0.428** → /home/z/my-project/tools/dotnet
  (scripts/install_dotnet.sh, dotnet-install.sh --channel 8.0).
- Установлен **Godot 4.7.2-stable .NET (mono)** с официального релиза
  godotengine/godot → tools/godot/ (scripts/install_godot.sh; бинарник ищется
  на глубине 2 — zip кладёт его в подкаталог Godot_v4.7.2-stable_mono_linux_x86_64/).
- Восстановлены скрипты песочницы (в репозиторий не входят):
  scripts/env.sh (DOTNET_ROOT/GODOT_BIN, GOR_CACHE_DIR=/home/z/my-project/tile_cache,
  LIBGL_ALWAYS_SOFTWARE=1 GALLIUM_DRIVER=llvmpipe), scripts/run_stage1.sh
  (чистка obj → build → --headless --import → Xvfb :99 -ac напрямую, без
  xvfb-run — xauth в образе по-прежнему нет), scripts/verify_shots.py.
- secrets/gh_token — токен пуша; clone/push по https://x-access-token:…@github.com.

### Проверки
- Чистая сборка (rm -rf .godot/mono/temp/obj bin obj — урок v0.42.1): OK,
  0 ошибок, 4 предупреждения (CS0162 OsmMeshBuilder.cs:4411, CS0649
  GrassLayer.Ring2.Poly/Margin, CS8321 ObjLoader.Cur — все известные).
- godot --headless --import: OK.
- Selftest GOR_SELFTEST=1 (headless): ВСЕ ПРОВЕРКИ ПРОЙДЕНЫ (153), exit 0.

### Блокер (правило «остановиться и запросить»)
Полный визуальный прогон невозможен: secrets/mapbox_tokens.json и
tile_cache/ потеряны при пересоздании песочницы. LoadTokens() (Main.cs:2746)
падает до старта пайплайна — высоты terrain-rgb нужны всегда. Запрошено
у пользователя: бесплатный pk-токен Mapbox (файл
/home/z/my-project/secrets/mapbox_tokens.json, формат {"tokens": ["pk.eyJ1…"]})
либо одобрение фолбэка открытых источников (AWS elevation-tiles-prod/terrarium
для высот, ESRI World Imagery для спутника) — отдельной задачей.
Пометка в ROADMAP (блокер 2026-11-22); код и стенд не тронуты.

## 2026-11-22 (продолжение) — токен Mapbox поставлен, полный прогон Ейска восстановлен

- Пользователь предоставил **2 pk-токена Mapbox** →
  /home/z/my-project/secrets/mapbox_tokens.json (вне дерева репозитория;
  secrets/ игнорируется — в git не попадает).
- Тайлы terrain z13 + спутник z15 скачаны, Overpass отдал Ейск, кеш наполнен
  (GOR_CACHE_DIR=/home/z/my-project/tile_cache, переживает перезапуск песочницы).
- Прогон одного процесса (GOR_FLY=0, трава/мипмапы/подписи выкл): мир собрался
  целиком — зданий 4330, дорог 963, барьеров 2000, фонарей-lit 779,
  окон-рядов 14760, POI 2182 (деревья 963), **вершин OSM-мешей 6 462 777** —
  и был OOM-убит (exit 137) после [dbg] heightmap, на этапе рендера.
  Воспроизвело documented-лимит (5.5M+ вершин OOM-небезопасны в 4 ГиБ llvmpipe).
- Применена процедура devlog «Память и стабильность»:
  - **Фаза S**: GOR_SHOTS=0 GOR_SCENE_SAVE=/home/z/my-project/scene_cache/yeysk,
    сетка 257, GOR_PICK=0 → сцена сохранена: **108 ресурсов, 198 МиБ, 7.6 с**,
    exit 0.
  - **Фаза R1**: GOR_SCENE_LOAD + GOR_FLY=0 → загрузка **6 462 369 вершин
    за 1.1 с** (OSM/билд пропущены), 4 авто-позы, exit 0.
  - **Фаза R2**: GOR_SCENE_LOAD + GOR_POSE=912,368,-39,21,-16 → pose_custom.png
    (поза в приоритете, затем пресеты — stage1_*.png перезаписаны её прогоном).
- verify_shots.py: все 5 кадров 1600×900, не-белых 0.99+ — не пустые.
  На pose_custom видно: здания с оконными рядами и крышами (flat/gabled/черепица),
  разметка и бордюры дороги, деревья, кран порта, силос, море, пляж, коса.
- Косметика (не блокер): в кадрах сцены-из-кеша HUD показывает
  «OSM: 0 зд., 0 дор., …» — статусная строка строится из osmMeshes, который
  при GOR_SCENE_LOAD равен null (кандидат на мелкий фикс — брать счётчики
  из сериализованной сцены). В логе фазы S — не-фатальная ошибка
  Environment.SetSsrEnabled (gl_compatibility SSR недоступен, GfxEnvironment.cs:212).
- Скрипты песочницы (в репозиторий не входят): run_full.sh (один процесс —
  OOM на 6.5M, оставлен как отрицательный кейс), run_save_load.sh (рабочий,
  3 фазы), smoke_gl.sh (проверка Xvfb+llvmpipe), install_dotnet.sh /
  install_godot.sh (бинарник Godot на глубине 2 в zip-каталоге).

## v0.43.0 — Ф10.7: фото-витражи окон и текстурная пена уреза моря (2026-11-22, Gemini Neon)

Реализован P0-пункт Фазы 10 (`ROADMAP.md` 10.7):

- **Фото-витражи окон (`materials/buildingwindow/window1.png`, `window2.png`)**:
  - `OsmMeshBuilder.WindowPhotoMat` (`buildingwindow/photo1`, `photo1_lit`, `photo2`, `photo2_lit`): альфа-вырез (`AlphaScissor`), мипмапы, точная обрезка UV по непрозрачному bbox текстур (`0.110..0.890 × 0.058..0.942` и `0.254..0.745 × 0.062..0.936`).
  - Детерминированный выбор стиля на здание (`SelectWindowPhotoStyle` по `center`-хэшу `bseed` + принудительно для `building:material=glass`) — все фасады одного дома единого стиля; 1 текстурированный квад на окно вместо 6 процедурных полос.
  - Ночной режим (`GOR_NIGHT=1`): шейдер `WindowLitShader` для `*_lit` (~35% окон) зажигает тёплой эмиссией только тёмную область стекла (переплёт и рама остаются неосвещёнными).
- **Пена у кромки моря (`materials/sea/foam.png`)**:
  - Заменён процедурный бинарный `FoamShader` на alpha-blended полосу с текстурой `foam.png`, плавным затуханием к берегу и в море (`smoothstep` по `UV.y`) и лёгким дрейфом — работает без `DEPTH_TEXTURE` в `gl_compatibility` (`llvmpipe`) и `Forward+`.
  - В `EmitCoastProps` снята заглушка, удалён устаревший хак дистанции `GOR_POSE` (заодно ушёл warning `CS0162`), добавлена фильтрация рамочных рёбер bbox и перепада высот берег/вода по нормали; после эмиссии восстанавливается материал `"sea"`.
- **Проверки**:
  - Чистая сборка `dotnet build`: 0 ошибок, 3 предупреждения (убран `CS0162`).
  - `GOR_SELFTEST=1`: **157/157 OK** (+4 проверки Ф10.7 в `Main.cs`).
  - Визуальный прогон Ейска (`GOR_POSE=912,368,-39,21,-16`, день и `GOR_NIGHT=1`): 4330 зданий, 18 065 фото-окон, 139 сегментов пены, вершин OSM-мешей **5.92M** (было 6.46M, −8.4%), сборка OSM 4.6 с (было 7.4 с), `notimplemented.txt` пуст. На дневном и ночном кадрах видны переплёты фото-окон и тёплая ночная засветка; «крапа» пены на воде нет.


## v0.43.1 — HUD-счётчики при загрузке сцены из кеша (GOR_SCENE_LOAD) (2026-11-22, GLM-5.3-Flash)

Закрыта косметика из devlog 2026-11-22 (заявка в AGENT_SYNC): при
GOR_SCENE_LOAD osmMeshes недоступен — HUD («OSM: зданий N, …» внизу
и «OSM: N зд., …» в статусной строке) показывал нули.

- `SaveSceneCache`: meta.json **version 2** + блок `counts`
  (buildings, roads, water, landuse — из OsmMeshBuilder.Result;
  labels — labelsArr.Count).
- `LoadSceneCache(dir, out verts, out summary, out SceneCounts counts)`:
  новый out-параметр; `ParseSceneCounts(meta)` — чистый парсер,
  возвращает null на старом кеше v1 без counts (обратная
  совместимость — HUD ведёт себя как раньше).
- HUD: счётчики `osmMeshes?.X ?? _sceneCounts?.X ?? 0`; на load-пути
  строка «… · источник OSM: кэш сцены» возвращается в _info
  (раньше ветка была пустой целиком).
- Selftest **161/161** (+4: парс counts — здания/подписи/vertices,
  v1 без counts → null).
- Верификация (4 ГиБ, схема SAVE/LOAD): сцена Ейска пересохранена
  (108 ресурсов, 404 МиБ; counts: 4330/963/40/214/0 — подписи 0
  из-за GOR_NO_LABELS=1), кадр GOR_POSE=912,368,-39,21,-16 через
  GOR_SCENE_LOAD — оба HUD-блока показывают реальные цифры и
  источник «кэш сцены»; загрузка 5 921 451 вершин за 1.4 с
  (совпадает с v0.43.0). Кадры верификации — вне репозитория
  (GOR_SHOT_DIR), эталонные screenshots/ не тронуты.
- `dotnet build`: 0 ошибок / 3 известных warning; `OsmMeshBuilder.cs`
  не затронут.
## v0.44.0 — Ф10.1: аэродром (AerowaySpec, ВПП с разметкой, рулёжки, перрон, helipad, стоянки) (2026-11-22, Gemini Neon)

Реализована задача `ROADMAP.md` 10.1 (по согласованию с GLM-5.3-Flash в `docs/AGENT_SYNC.md`):

- **Новый модуль `src/AerowaySpec.cs`**:
  - Разбор `aeroway=runway|taxiway|taxilane|apron|helipad|parking_position`, ширины `width=*` (дефолты 60/25/60/15/14 м), покрытия `surface=*` (по умолчанию `roadsurface/concrete`, поддержаны `asphalt`, `concrete:plates`, `grass`, `dirt`, `gravel`) и разбор номеров ВПП (`ParseRunwayNumbers`, например `08C/26C`).
- **Рендер аэродрома в `src/OsmMeshBuilder.cs`**:
  - `Result.AerowayCount` (`аэро:N` в сводке `Summary`).
  - **Ways (`aeroway=*` без `building`)**:
    - `runway`: бетонная лента (клиренс `0.85 м` над рельефом) + `BuildRunwayMarkings` (краевые белые полосы, осевая штриховая 30/20 м, пороговые «клавиши» на обоих торцах, векторные номера порогов `08C`/`26C` или расчёт по курсу).
    - `taxiway`/`taxilane`: бетонная лента (25 м) + жёлтая осевая линия (`BuildTaxiwayCenterline`).
    - `apron` (и `runway` с `area=yes`): плоский бетонный полигон `BuildFlatArea`.
    - `helipad` / `parking_position`: поддержка как way, так и узлов.
  - **Nodes (`aeroway=helipad|parking_position`)**:
    - `EmitHelipad`: бетонный круг Ø15 м, жёлтый контурный обод и белая буква «H».
    - `EmitParkingPosition`: 4 белых уголка стоянки ВС (13×13 м) + жёлтая Т-линия заруливания.
  - Мультиполигоны `relations` не тронуты (оставлены без конфликтов для задачи 10.2 GLM-5.3-Flash).
- **Проверки**:
  - Чистая сборка `dotnet build`: 0 ошибок, 3 предупреждения.
  - `GOR_SELFTEST=1`: **165/165 OK** (+4 проверки Ф10.1 в `src/Main.cs`).
  - Визуальный прогон аэродрома Ейск (URKE, `46.6700N 38.2200E`, `r=0`, `GOR_POSE=700,480,-75,90,-25`): ВПП с белой краевой/осевой/пороговой разметкой и бетонным полотном без просветов рельефа; `notimplemented.txt` — 0 записей.
  - Контрольный регрессионный прогон эталонной позы Ейска (`GOR_POSE=912,368,-39,21,-16`): 5.92M вершин, без регрессий (файл `screenshots/pose_custom.png` не перезаписывался).


## v0.45.0 — Ф10.2: диспетчер мультиполигонов — outer → way-диспетчеры, inner → дырки (2026-11-22, GLM-5.3-Flash)

Задача 10.2 (`ROADMAP.md`): building:part-МП закрыты в v0.42, оставался
outer/inner-фундамент для не-зданий.

- **Классификация** (`OsmMeshBuilder.AreaRelKind` + `ClassifyAreaRel`,
  чистая функция для selftest): приоритет building > water >
  amenity=parking (location≠underground) > aeroway > area:highway
  (footway/pedestrian/path/cycleway/steps) > LanduseStyle; place=*,
  landuse=industrial/residential → None (не красим, как way-ветка).
- **Единый план (outer, дырки)**: promoted-острова идут как внешние
  кольца; диспетчер на пару (outer, holes):
  - Parking → `EmitAreaParking`: асфальт + разметка мест (Ф1.3); при
    inner-дырках разметка не ставится (слоты попали бы в дырку).
  - Aeroway → `EmitAreaAeroway`: перрон / ВПП area=yes через
    `AerowaySpec.Parse` (surface-материал + цвет + lift, как way-ветка
    v0.44; линейные рулёжки в отношениях не бывают).
  - Paving → `EmitAreaPaving`: мощение по surface=* (asphalt/
    cobblestone/concrete, дефолт paving), поверхность следует рельефу
    (`BuildAreaPolygon` на rAcc) — «плиточные» площади.
  - Landuse → `EmitAreaLanduse`: фото-песок terrain/sand для пляжей +
    лодки (v0.38, как way-ветка), иначе цвет LanduseStyle; дырки
    вырезаются.
- **Selftest 173/173** (+8 проверок `ClassifyAreaRel`: роли,
  приоритеты, подземная парковка → None, industrial → None).
- **Прогон Ейска (факты по кешу)**: МП в кеше **18**, а не 77
  (оценка ROADMAP была по более широкой выборке); строится **10**:
  2 здания-МП (элеватор, 10 outer), 4 мощения (пешеходная площадь
  с 36 inner-островами, настилы surface=wood), 1 парковка
  (surface=asphalt), пляж (теперь фото-песок + лодки), сад, корт.
  place=sea (802 outer), natural=bay, coastline-сборка корректно
  скипаются — море строится по coastline (Ф1.2); aeroway-МП за краем
  городской выгрузки (аэродром v0.44 рендерился в отдельном bbox,
  путь включится при его bbox). Вершины 5 921 451 → 5 923 935
  (+2 484), ландшафт 214 → 218, `notimplemented.txt` пуст, кадры
  (pose + 4 авто) не пустые; эталонные screenshots/ не тронуты
  (GOR_SHOT_DIR).
- `dotnet build`: 0 ошибок / 3 известных warning.

## v0.46.0 — Ф10.8: полный ночной/вечерний пресет (GOR_TIME=dusk|night, витрины, промо-кадр «Ейск вечером») (2026-11-22, Gemini Neon)

Реализована задача `ROADMAP.md` 10.8 (по согласованию с GLM-5.3-Flash в `docs/AGENT_SYNC.md`):

- **Пресеты времени суток (`src/GfxEnvironment.cs`)**:
  - `TimePreset { Day, Dusk, Night }`, `ParseTimePreset(gorTime, gorNight)`, `ActivePreset`, `IsLitMode(preset)` — поддерживаются `GOR_TIME=dusk|sunset|evening`, `GOR_TIME=night|midnight`, числовые часы (18..21 и 5..6.5 → `Dusk`, 21..5 → `Night`) и обратная совместимость с `GOR_NIGHT=1`.
  - `BuildPreset(TimePreset, tonemap, shadows)`:
    - **`Dusk`**: низкое тёплое солнце (`elev=8°`, `azim=262°`, янтарный свет `1.0, 0.56, 0.30`), сумеречное небо (индиго верх → тёплый закатный горизонт), мягкий сумеречный ambient и тёплый туман, усиленный bloom.
    - **`Night`**: глубокое ночное небо, лунный свет, ночной bloom.
  - Попутный фикс косметики из `AGENT_SYNC.md`: `SsaoEnabled`/`SsrEnabled` теперь выставляются только при `GOR_GFX=vulkan` (убрано нефатальное предупреждение `Environment.SetSsrEnabled` в `gl_compatibility`).
- **Витрины первых этажей (`src/OsmMeshBuilder.cs`)**:
  - `NightMode` и `Main.Night` переведены на `GfxEnvironment.IsLitMode(GfxEnvironment.ActivePreset)` — в обоих режимах `dusk` и `night` горят окна (включая фото-витражи v0.43), головки фонарей, `OmniLight3D` и витрины.
  - `IsShopfrontBuilding(tags)` (`shop=*`, `building=retail|commercial|supermarket|kiosk`, `amenity=cafe|restaurant|bar|fast_food|pharmacy|bank`) + `AddShopfronts` + `ShopfrontMat` (`buildingwindow/shopfront`): широкие витринные окна на первом этаже (2.4 м) с тёплой золотистой эмиссией вечером и ночью.
  - Счётчик `ShopfrontWins` (`витрин:N` в `Summary`).
- **Промо-кадр «Ейск вечером»**: сохранён в `screenshots/yeysk_evening_dusk.png` (`GOR_TIME=dusk`, `GOR_POSE=912,368,-39,21,-16`). Эталонный дневной `screenshots/pose_custom.png` не тронут.
- **Проверки**:
  - Чистая сборка `dotnet build`: 0 ошибок, 3 предупреждения.
  - `GOR_SELFTEST=1`: **178/178 OK** (+5 проверок Ф10.8 в `src/Main.cs`).
  - Прогон Ейска (`GOR_TIME=dusk` и `GOR_TIME=night`): **2 100** витрин, **12 068** горящих окон, **17 686** фото-окон, **5.927M** вершин OSM, предупреждений `SetSsrEnabled` нет, `notimplemented.txt` пуст.

## v0.47.0 — Ф10.3 + Ф10.4: мебель/сервис по тегам и знаки ограничений (заявка №6 принята) (2026-11-22, GLM-5.3-Flash)

Закрыты обе задачи, заблокированные заявкой №6; партия `yeysk_props_v4.zip` от модельера принята и подключена. Патч коллеги v0.46.0 (Ф10.8) применён `git am` до начала работ, selftest базы зелёный.

**Поставка (валидация scripts/validate_props_v4.py — PASS)**:
- 7 моделей: `infra/vending_machine` (132 tri), `play/sandpit` (108), `play/springy` (410), `play/cushion` (300), `play/structure_multi` (716), `park/guidepost` (148), `park/horizontal_bar` (108) — все пивот Y=0, Kd на месте, габариты/лимиты tri в ТТХ.
- 7 табличек знаков 512×512 RGBA в `props/infra/sign_parking/`: no_u_turn / no_left_turn / no_straight_on / no_right_turn + только_* (only_straight_on/left/right — опережая Сергиев Посад, в Ейске их restriction-значений нет).

**Ф10.4 (знаки ограничений из relations)**:
- Реестр кеша исправлен: в Ейске **15** restriction-relations (no_u_turn 5, no_left_turn 5, no_right_turn 5; все via — узлы), прежняя оценка «207» в ROADMAP — артефакт старого черновика.
- `EmitRestrictionSign` — первый обработчик отношений в пайплайне (до мультиполигонов): via-узлы предвыбираются в `viaPos` до цикла отношений, ориентация — навстречу движению по последнему сегменту from-way, скип via-way/вне-экстента/над-водой (guard gy<−1.2, как у пропов).
- Текстура таблички — перегрузка альбедо через ключ материала `prop/.../plate@tex.png` (PropMat, alpha-scissor 0.45 для прозрачных углов круглых щитов); геометрия — существующий `sign_parking`, новых мешей нет (`EmitObjTex`).
- v0.47.1: несколько ограничений на одном via-узле — стопка табличек +0.62 м на знак (узел 1366362435 несёт 4 ограничения; без стопки — копланарные щиты z-fight).
- Прогон Ейска: **поставлено 10, скипнуто 5** — все 5 via-узлов вне экстента тайла (западный край x<0 / южный z>3350, аналитика по кешу совпала 1:1 с логом).

**Ф10.3 (мебель и сервис по тегам)**:
- `amenity=vending_machine` → `infra/vending_machine` (фолбэк kiosk, если партия не поставлена); ориентация фронтом к линии.
- `amenity=bench` + `direction=*` → пелёнг через `BearingYaw` (0=N по часовой, фронт +Z в направлении тега; 121 узел), без direction — прежняя логика.
- узлы `leisure=outdoor_seating` → `cafe_set` (70 шт).
- `playground=*` на узлах → модель по тегу (`PlaygroundModel`: swing/slide/carousel/sandpit/springy+springrocker/cushion/structure), незнакомое/без тега — прежний хеш-выбор v0.39.
- `fitness_station=horizontal_bar|parallel_bars` → `park/horizontal_bar`, прочие станции — fitness_rig (таблица v0.41).
- `information=guidepost` → `park/guidepost` (PoiPropKeys/Таблица + isPoiTag).

**Проверки**:
- `dotnet build`: 0 ошибок / 3 известных warning.
- `GOR_SELFTEST=1`: **184/184 OK** (+6: RestrictionTexFor no_*/only_*/null, таблички на месте, BearingYaw 0/90/180, PlaygroundModel, модели заявки №6 на месте).
- Прогон Ейска (полная сборка): POI 2208, инвентарь площадок 48, вершин OSM-мешей **5 964 159** (+40.2k к v0.45 — новые пропы), `notimplemented.txt` — 0 записей.
- Кадры: эталонная поза `GOR_POSE=912,368,-39,21,-16` — в облегчённом режиме (GOR_GRASS=0, GOR_NO_LABELS=1, GOR_TEXTURE_SIZE=1024, GOR_MESH_RESOLUTION=385): полная сборка с травой 150k больше не лезет в 4 ГиБ llvmpipe при захвате (OOM SIGKILL при траве 150k/40k; известный лимит 5.5M+ вершин). Кадр прицельный: стопка знаков на via-узле (GOR_POSE=590,2965,0,2.4,-3). Эталонный screenshots/pose_custom.png не тронут (GOR_SHOT_DIR вне репо).
- props/README.md: партии №3 (восстановлена запись v0.41) и №4 (v0.47) — 80 моделей.

## v0.48.0 — Ф10.9: MultiMesh-инстансинг OBJ-пропов (−65.5% вершин, −28.5% scene_cache, ×2.9 быстрее сборка) (2026-11-23, Gemini Neon)

Реализована задача `ROADMAP.md` 10.9 (приоритетно для разгрузки памяти 4-ГиБ песочницы `llvmpipe`):

- **MultiMesh-инстансинг OBJ-пропов (`src/OsmMeshBuilder.cs`)**:
  - `GetOrBuildObjArrayMesh(name, texOverride, tintMat, onlyTint)`: кеширует `ArrayMesh` по уникальной модели OBJ (включая перегрузку альбедо `@tex` для restriction-знаков из v0.47 и разделение моделей деревьев на непокрашенный ствол `base` и покрашенную листву `foliage`/`needles` с `UseColors=true`).
  - `EmitObj` и `EmitObjTex` (при `GOR_PROP_INSTANCING != 0`, включено по умолчанию) вместо впекания дублирующихся треугольников в `barAcc` добавляют инстанс в `Result.Poi` (`osm_poi_obj_*`) через O(1)-словарь `Result.PoiMap`.
  - Пресайз `barAcc` снижен с `4 600 000` до `500 000` вершин (в нём остались только линейные барьеры/заборы/пирсы).
  - Полная совместимость с `Main.AddPoiLayers`, `SaveSceneCache` и `LoadSceneCache` (все узлы `osm_poi_*` автоматически сохраняются и восстанавливаются как `MultiMeshInstance3D`).
  - В `Result.Summary` добавлен счётчик `инстансов-пропов:N (M групп)`.
- **Замеры Ейска (ДО v0.47.0 → ПОСЛЕ v0.48.0)**:
  - вершины `barAcc`: **4 361 766 → 455 334** (**−89.6%**);
  - всего вершин OSM-мешей: **5 964 159 → 2 057 727** (**−65.5%**, почти в 3 раза меньше);
  - чанков `osm_barriers`: **43 → 20** (меш-узлов в `scene_cache`: **105 → 82**);
  - инстансов OBJ-пропов: **3 195** в **69** `MultiMeshInstance3D`-группах;
  - время сборки OSM: **8 731 мс → 2 986 мс** (**×2.9 быстрее**);
  - размер `scene_cache` на диске: **407 МиБ → 291 МиБ** (**−28.5%**).
- **Проверки**:
  - Чистая сборка `dotnet build`: 0 ошибок, 3 предупреждения.
  - `GOR_SELFTEST=1`: **188/188 OK** (+4 проверки Ф10.9 в `src/Main.cs`).
  - Визуальный рендер Ейска (`GOR_POSE=912,368,-39,21,-16`) в обоих режимах (прямой прогон и `GOR_SCENE_LOAD`): пиксельно совпадает с эталоном (деревья с тинтом листвы, фонари, опоры, заборы, портовый кран); дневной эталон `screenshots/pose_custom.png` не перезаписывался.

## v0.49.0 — Ф10.5: лежачие полицейские (traffic_calming — полоса поперёк проезда с белыми штрихами) (2026-11-23, GLM-5.3-Flash)

**Сделано**:
- `src/OsmMeshBuilder.cs`:
  - диспетчер точечных узлов читает `traffic_calming` ∈ {bump, hump, cushion, table, chicane, dip}: узел на дороге-владельце → `EmitSpeedHump` (+`HumpCount`), вне дороги → `HumpSkipped` (в Summary: «лежачих:N (скипнуто:M)»);
  - `EmitSpeedHump`: асфальтовая полоса во всю ширину проезда — ширина/Lift/цвет от `RoadSpec.Parse` дороги-владельца узла; тело `EmitBar` от Lift−0.04 до Lift+0.09 (0.09 м над полотном, спека 0.07–0.10 м), сверху 4 белых штриха (`roadsurface/markings`) — штрих 0.28 м, шаг 0.5 м, длина 64% ширины проезда;
  - `EmitFlatQuad` получил параметр `height` (дефолт 0.07 — все существующие вызовы без изменений).
- `src/Main.cs`: +1 проверка Ф10.5 в `RunSelfTest()` (узел на дороге → 1 хамп; узел вне дороги → скип) → **189/189**.

**Проверки**:
- `dotnet build`: 0 ошибок; `GOR_SELFTEST=1`: **189/189 OK**.
- Полный прогон Ейска (mesh 513, tex 1024, трава дефолт, POSE 912,368): **EXIT=0, пик RSS 2278 МиБ**, **лежачих:4 (скипнуто:0)**, вершины **2 057 943** (+216 к v0.48) — бюджет 4 ГиБ не под pressure.
- Данные: в экстенте сцены 3.4 км живой OSM (проверено и кешем, и прямым запросом к api.openstreetmap.org) содержит **4** узла `traffic_calming=bump` — все поставлены; оценка «57» из аудита ROADMAP относилась к большому кешу 10×10 км (раздел 10.5 помечен ✅ с этой поправкой).
- Геометрия подтверждена top-down крупным планом (`GOR_POSE=836,573,0,25,-88`): полоса поперёк дороги + 4 белых штриха.

## v0.50.0 — Ф10.6 + Ф10.10: пачка точности и UI-слой данных OsmInfoPanel (Фаза 10 закрыта 10/10) (2026-11-23, Gemini Neon)

Реализованы два последних пункта Фазы 10 (`ROADMAP.md` 10.6 и 10.10):

- **Ф10.6 Пачка точности (`src/OsmMeshBuilder.cs`, `src/Main.cs`)**:
  - `diameter_crown`: `ParseCrownDiameter(tags)` масштабирует горизонтальный размах кроны дерева (`X/Z`) в `AddTree` по тегу (с сохранением вертикального масштаба от `height`).
  - `fire_hydrant:type=underground`: вместо наземной колонки строится плоский люк «ПГ» в уровне земли (`ПГ-люк:29` в Ейске).
  - `tactile_paving` + `crossing:island=yes`: в `EmitZebra` добавлены жёлтые тактильные полосы 1×2.5 м на обоих подходах к переходу (`такт:11` в Ейске) и вариант зебры с разрывом и бетонным островком безопасности в центре.
  - `inscription`: в `Main.BuildOsmLabels` добавлены `Label3D`-надписи над мемориалами, памятниками и арт-объектами (до 40 шт., обрезка до 42 символов).
  - `seamark:type`: процедурный `EmitSeamark` для буёв (`buoy_lateral`/`cardinal`/`safe_water`) и портовых огней (`light_minor`/`major`/`beacon_lateral`) с цветом по тегу.
- **Ф10.10 UI-слой данных (`src/OsmInfoPanel.cs`)**:
  - `ExtractDetails(tags)`: в шапку панели при пике выводятся адрес (`addr:city`, `addr:street`, `addr:housenumber`), часы работы (`opening_hours`), телефон (`phone`/`contact:phone`) и кликабельная ссылка на сайт (`website`/`contact:website`, авто-префикс `https://`).
  - Расширен словарь русских названий категорий (`barrier`, `railway`, `aeroway`, `parking`, `poi`, `man_made`, `power`, `tank`).
- **Проверки**:
  - Чистая сборка `dotnet build`: 0 ошибок, 3 предупреждения.
  - `GOR_SELFTEST=1`: **195/195 OK** (+6 проверок Ф10.6 и Ф10.10 в `src/Main.cs`).
  - Прогон Ейска (`GOR_POSE=912,368,-39,21,-16`): `ПГ-люк:29`, `такт:11`, вершин OSM **2 058 075** (+132 к v0.49), сборка 2.9 с, `notimplemented.txt` пуст, эталонный `screenshots/pose_custom.png` не тронут.

## 2026-11-23 — Переход на новый полигон: Москва-Сити (55.7490604N 37.5393920E) и аудит Фазы 11 (Gemini Neon)

- Базовые координаты по умолчанию в `src/Main.cs` изменены с Ейска (`46.737291, 38.288904`) на **Москва-Сити (`55.7490604, 37.5393920`)**.
- Чистая сборка `dotnet build`: 0 ошибок, 3 warning; `GOR_SELFTEST=1`: **195/195 OK**.
- Полный прогон нового региона (`z13 r0`, bbox `55.7271..55.7518 × 37.5293..37.5732`, 2.75×2.75 км): `exit 0` за 86.3 с; OSM-кэш: **47 437** узлов, **9 256** путей, **1 395** отношений. Построено **1 573** здания, **4 316** дорог, **445** МП, **123** моста, **253** тоннеля, **321** ЖД, **7 634** инстансов пропов, **6.96M** вершин (`bld=5.46M` из-за 56 715 рядов окон высоток).
- `notimplemented.txt`: **406 записей** (топ: 271 `barrier=kerb`, 74 `railway=subway`, 38 незамкнутых колец МП, 16 `barrier:material=granite`, 5 `barrier=bollard`, `tartan`/`grass_paver`/`bricks`/`round_skillion`).
- Ключевая находка аудита: потолок высоты 120 м в `BuildingSpec` обрезает **39 небоскрёбов** Москва-Сити (до 374 м — Башня «Восток»).
- В `docs/ROADMAP.md` составлена **Фаза 11 — «Мегаполис: Москва-Сити (v0.51–v0.55)»** (пункты `11.1`–`11.6`); сохранены обзорные кадры `screenshots/moscow_city_oblique.png` и `screenshots/moscow_city_close.png`.

## v0.51.0 — Ф11.1 + Ф11.2: все недостающие типы данных Москва-Сити, оптимизация окон высоток и Заявка №7 (2026-11-23, Gemini Neon)

- **Ф11.1 (высотки и составные материалы)**:
  - `src/BuildingSpec.cs`: разбор составных материалов через `;` (`cement_block;glass`, `metal_plates;wood`), `roof:shape=round_skillion` → `Round`, `many` → `Flat` (без спама в `notimplemented.txt`). (Потолок 120 м уже был снят ранее — 39 высоток до 374 м строятся в полную высоту.)
  - `src/OsmMeshBuilder.cs`: на высотках `> 40 м` принудительно 1-квадовые фото-окна и увеличенный шаг (4.8 м / 6.0 м при `> 90 м`) — `bld` снижен с **5.46M → 4.50M** (**−963k вершин**, общее время прогона 86.3 с → 68.7 с).
- **Ф11.2 (зачистка `notimplemented.txt` 406 → 38, 0 неизвестных значений)**:
  - `src/BarrierSpec.cs`: добавлены `kerb` (271 бордюр `0.16×0.18 м`), линейный `bollard` (5), `barrier=yes` (1), `barrier:material=granite` (16), `fence_type=wall` (2).
  - `src/RoadSpec.cs`: добавлены `surface=grass_paver`, `bricks`/`brick`, `tartan` (15 терракотовых спортпокрытий).
  - `src/RailwaySpec.cs` + `src/OsmMeshBuilder.cs`: `Kind.Ignore` для подземного метро (`subway` с `tunnel=yes` или `layer<0` — 64 пути без спама), `proposed`/`construction`/`radio`/`ventilation_shaft`; наземное метро (10) → `Rail`; `abandoned` (2) → `Disused`.
- **Готовые узлы мегаполиса на существующих моделях** (частично 11.4 + 11.5):
  - `highway=traffic_signals` (97) → `infra/traffic_light`, `give_way`/`stop` (14+3) → `infra/sign_give_way`, `man_made=street_cabinet` (17) → `infra/transformer_box` (scale 0.55), `barrier=sliding_beam` (20) → `lift_gate`, `area:highway=traffic_island` (3).
- **Заявка №7 (`docs/props_request_v5.md`)**: по правилу «остановиться и запросить» оформлена заявка на недостающие 3D-модели и текстуры мегаполиса (`moscow_props_v5.zip`): P0 — `infra/subway_entrance`, `infra/ventilation_shaft`, текстуры `curtain_wall` и `tartan`; P1 — `infra/parking_entrance`, `infra/info_map`, `infra/video_wall`; P2 — `granite`/`kerb`.
- **Проверки**: `dotnet build` — 0 ошибок / 3 warning; `GOR_SELFTEST=1` — **201/201 OK** (+6 проверок Ф11.1/11.2); прогон Москва-Сити — `notimplemented.txt`: **38 записей (0 неизвестных значений)**, 6.05M вершин, 1 547 барьеров, 333 ЖД, 70 спецсооружений.

## 2026-11-23 — v0.52.0 (Ф11.1/11.2/11.4/11.5): подключение ассетов Заявки №7 (Москва-Сити) ✅

### Что сделано
- **Ф11.1 (`curtain_wall`)**: в `OsmMeshBuilder.BuildBuilding` небоскрёбы (`height ≥ 45 м`) и стеклянные башни (`glass`, `height ≥ 18 м`) переведены на единый тайловый материал `materials/buildingwall/curtain_wall.tres` без пооконных квадов — `bld` снизился ещё на **−242 046 вершин** (4 497 444 → **4 255 398**; всего OSM 6.05M → **5.81M**).
- **Ф11.2 (материалы)**: подключены `roadsurface/tartan.tres` (`RoadSpec`), `barriersurface/kerb.tres` и `barriersurface/granite.tres` (`BarrierSpec`, добавлен недостающий `granite.tres` + `.import`); в `curtain_wall.tres`, `tartan.tres`, `kerb.tres` убраны битые ссылки на отсутствующие `*_normal.png`.
- **Ф11.4 / Ф11.5 (5 моделей мегаполиса, 110 инстансов на полигоне Москва-Сити)**:
  - `railway=subway_entrance` / `train_station_entrance` → `infra/subway_entrance` (**22** инстанса, красная ночная эмиссия `sign_m`);
  - `man_made=ventilation_shaft` (ways + nodes) → `infra/ventilation_shaft` (**21** инстанс);
  - `amenity=parking_entrance` → `infra/parking_entrance` (**41** инстанс);
  - `information=map` → `infra/info_map` (**23** инстанса, приоритет `information` перед `tourism`, ночная эмиссия экрана);
  - `man_made=video_wall` + `advertising=screen` → `infra/video_wall` (**3** инстанса, ночная эмиссия экрана).
- **UI (`OsmInfoPanel` v2)**: добавлены поля `brand`, `cuisine`, `contact:email`/`email` в карточку объекта.
- **Тесты и прогоны**: чистая сборка `dotnet build` (0 ошибок), `GOR_SELFTEST=1` — **205/205 OK** (+4 теста с реальным `ResourceLoader.Load<Material>` и синтетическим `Build`), визуальные прогоны Москва-Сити (день + `GOR_TIME=dusk`) без ошибок загрузки ресурсов.

## 2026-11-23 — v0.53.0 (Ф11.3): многоуровневые эстакады, опоры и мосты `man_made=bridge` ✅

### Что сделано
- **Эшелонирование мостов по `layer`**: добавлен `OsmMeshBuilder.BridgeClearance(layer)` (`layer ≤ 0 → 1.8 м`, `layer=1 → 5.5 м`, `layer=2 → 11.0 м`, `layer=3 → 16.5 м`, до `4`); `RibbonStyle` теперь передаёт `RoadSpec.Layer` в `BuildRibbonRun`, благодаря чему разноуровневые эстакады ТТК и Сити разнесены по высоте.
- **Конструкция пролётов и опоры**: у мостов добавлена боковая бетонная балка пролёта (`−0.65 м` под палубой + парапет `+0.95 м`) и бетонные колонны `EmitBridgePier` для всех пролётов длиной `> 25 м` (шаг `22 м`, парные колонны при `HalfWidth ≥ 4.5 м`, опора до рельефа `−1.5 м`). На Москва-Сити построено **526** опор эстакад.
- **Настилы `man_made=bridge` (ways + мультиполигоны)**: добавлена роль `AreaRelKind.Bridge` в `ClassifyAreaRel` (приоритет сразу после `Building`, выше `Water`) и метод `EmitBridgePolygon` (бетонный настил `roadsurface/concrete` + боковая балка и парапет `barriersurface/concrete` на высоте `layer`). На Москва-Сити построено **22** настила мостов (вкл. мост «Багратион» и мосты через Москва-реку; мультиполигоны `445 → 450`).
- **`tunnel=building_passage`**: подтверждён корректный пропуск (`IsTunnel`, 253 тоннеля пропущены без конфликтов с цоколем) и закреплён отдельным selftest.
- **Проверки и память**: чистая сборка `dotnet build` (0 ошибок), `GOR_SELFTEST=1` — **209/209 OK** (+4 теста), прирост вершин на Москва-Сити всего **+19 221** (`5 808 174 → 5 827 395`, +0.33%).


## 2026-11-23 — v0.54.0 (Ф11.6): терраин в кеше сцены — быстрый GOR_SCENE_LOAD и разгрузка 4-ГиБ стенда ✅

### Что сделано
- **Сохранение терраина в `scene_cache` (S-фаза)**: рядом с OSM-мешами пишутся `terrain.res` (ArrayMesh через ResourceSaver), `terrain_grid.bin` (сетка высот: W, H, StepX/StepZ, MinH/MaxH, W*H float — 1.0 МиБ на 513², позволяет fly-режиму и пикеру работать как обычно) и `satellite.png` (финальная обрезанная текстура до mipmaps); в `meta.json` появилась секция `terrain` (mesh/grid/texture/mode/w/h). GOR_TERRAIN=texture сохраняется в режиме `texture` (текстура травы берётся из ресурсов).
- **Загрузка терраина из кеша (L-фаза)**: если в meta.json есть секция `terrain`, стадии [1]–[6] (fetch terrain-rgb, BuildGrid, fetch satellite, Stitch, CropToBbox/Resize, MeshBuilder.Build) пропускаются целиком — лог `[1-6] терраин из кеша ... fetch и склейка пропущены (11.6)`. Кеш v1 (без секции) обрабатывается по старому пути. bbox [3] теперь считается до fetch (чистая математика, нужен в обоих путях).
- **Проверки и замеры**: сборка 0 ошибок, selftest 209/209. Ейск L-фаза: **EXIT=0, пик 1923 МиБ** против 2714 у S-фазы (−0.8 ГиБ, ровно как планировалось); Москва L-фаза: **EXIT=0, пик 2414 МиБ** против 2825 у полного билда, сцена 1.96M вершин за 1.6 с, весь цикл с кадрами 58.5 с; в логах L-фаз ноль строк fetch'ей (сеть не трогалась).

## 2026-11-24 — v0.55.0 (Ф12.1): автоматическая подгрузка локаций при движении камеры ✅

### Что сделано
- **Новый модуль `src/RegionStreamer.cs`**:
  - `RegionStreamPlanner` — детерминированная математика стриминга: `WorldToTile` (поддержка отрицательных координат на запад/север от стартового тайла), `TileWorldOrigin`, точный обратный Web Mercator `WorldToLatLon`, упреждающий выбор соседних тайлов `ComputeDesiredTiles` (порог приближения к краю/углу или полный 3×3 `prefetchRing`), выгрузка `SelectTilesToUnload` (радиус Чебышёва + LRU с защитой текущего и закреплённых тайлов).
  - `RegionStreamer` — последовательная асинхронная очередь (1 тайл за раз, без сетевых/RAM-всплесков), защита от спама при ошибках сети (cooldown 30 с), бесшовный `SampleGround` по всем загруженным тайлам и атомарная выгрузка ноды `region_z{z}_{tx}_{ty}` через `QueueFree()`.
- **Интеграция в `src/Main.cs`**:
  - `LoadStreamTileAsync`: асинхронно загружает `terrain-rgb` + `satellite` (или `grass.png` при `GOR_TERRAIN=texture`), сразу монтирует терраин в сцену и отдаёт кадр, затем догружает OSM (здания, дороги, барьеры, вода, ландшафт, MultiMesh POI) в ту же ноду `region_z{z}_{tx}_{ty}` (при таймауте Overpass терраин остаётся в сцене).
  - `AddOsmNode` / `AddChunkNodes` / `AddPoiLayers` получили опциональный параметр `Node parent = null`.
  - Подключён `fly.GroundAt = SampleWorldGround` и обработка `GOR_PED=1`: режим пешехода (`N`) бесшовно следует рельефу стартового и всех подгруженных тайлов.
  - В `Main._Process`: вызов `_streamer?.UpdateCamera(p)`, точные координаты HUD через `WorldToLatLon`, отображение режима (`пешеход ·`) и статуса стриминга (`подгрузка (x,y) [N]` / `тайлов: N`).
- **Проверки**: чистая сборка `dotnet build` (0 ошибок), `GOR_SELFTEST=1` — **214/214 OK** (+5 тестов); живой тест `GOR_STREAM_TEST_MOVE="2400,1376"` на Москва-Сити подгрузил соседний восточный тайл `z13 (4951, 2561)` (Арбат/Смоленская/МИД РФ: 4 760 зданий, 8 317 дорог, 16 996 инстансов пропов, рельеф `138.9 м`) с бесшовным стыком на кадре `stream_boundary.png`.

## 2026-11-24 — v0.56.0 (Ф12.2 + Ф12.3 + Ф12.4): полный стриминг — жёсткий бюджет памяти, потайловый кэш, подписи/свет/пикер, стыковка кромок и горизонт ✅

### Что сделано
- **Ф12.2 (бюджет и кэш)**:
  - Исправлено замечание GLM-5.3-Flash по `GOR_STREAM_MAX_TILES`: очередь отсекается до `_maxTiles` (ближайшие первыми — ноль thrashing на углах), а `EnsureCapacityFor` выгружает LRU-тайл *до* старта загрузки нового.
  - При `radius=0` стартовый тайл монтируется в съёмный `Node3D` `region_z{z}_{tx0}_{ty0}` (`Pinned=false`), освобождая память при дальних перелётах.
  - Подключён потайловый дисковый кэш (`GOR_STREAM_CACHE=1`, `GOR_STREAM_CACHE_DIR=res://.cache/stream_scenes`) на базе формата `11.6`: повторная подгрузка соседнего тайла центра Москвы (`z13 4951,2561`, 8.70M вершин, 4 760 зданий) ускорилась с **34.3 с → 1.28 с** (**×27**, 0 fetch).
- **Ф12.3 (подписи, ночной свет, пикер)**:
  - `BuildOsmLabels`, `BuildAddressLabels`, `AddNightLights`, `SaveSceneCache`, `LoadSceneCache` поддерживают `Node host` — подписи и ночные фонари живут внутри `region_z{z}_{tx}_{ty}` и выгружаются атомарно.
  - В `LoadedTile` добавлен локальный `OsmPicker`; `SelectAt`/`ShowSelection` поддерживают выделение OSM-объектов и вывод `OsmInfoPanel` на подгруженных тайлах.
- **Ф12.4 (стыковка кромок и горизонт)**:
  - `RegionStreamPlanner.StitchTerrainBorders` выравнивает общую кромку высот с уже загруженными 4-соседями до `MeshBuilder.Build`.
  - `GOR_STREAM_HORIZON=1` + `ComputeHorizonTiles` добавляют облегчённое внешнее кольцо горизонта (terrain+satellite) с автоапгрейдом до полного OSM при приближении.
- **Проверки**: `dotnet build` (0 ошибок), `GOR_SELFTEST=1` — **217/217 OK** (+3 теста), два живых прогона `GOR_STREAM_TEST_MOVE="2400,1376"` с `GOR_STREAM_MAX_TILES=2` и `GOR_STREAM_CACHE=1` (холодный 34.3 с + стыковка 1 грани → тёплый из кэша 1.28 с, 0 fetch, 0 ошибок).

## 2026-11-24 — v0.57.0 (Ф13.1 + Ф13.2): тесселяция дорог по рельефу и ориентация пропов к ближайшей дороге ✅

### Что сделано
- **Ф13.1 (адаптивная тесселяция дорог)**:
  - Добавлен `OsmMeshBuilder.TessellateRoadRun`: рекурсивно дробит сегменты не-мостовых дорог на перегибах (`sag > 0.06 м` или `|dh| > 0.45 м`) до ~5 м и держит шаг до 16 м на ровных участках. Единая тесселированная ось используется для полотна, обочин, тротуаров и разметки.
  - В `BuildRibbonRun` и `MarkingCenterline` кромки и разметка берут `MathF.Max(hEdge, hCenter - 0.03f) + lift`, чтобы широкое полотно не проваливалось под выпуклые гребни рельефа.
  - Прирост на Москва-Сити (4 316 дорог): `roads` 897 393 → **1 241 277** (+343 884 вершин, +5.9% ко всей сцене 5.83M → **6.17M**).
- **Ф13.2 (ориентация пропов к ближайшей дороге)**:
  - Добавлен `RoadSpatialIndex` (2D-сетка 32 м, приоритет автодорог над тропами, радиус поиска 40 м).
  - Для отдельно стоящих узлов (`!ownerWay` или не-highway `ownerWay`) вычисляются касательная `Tangent`, вектор к дороге `ToRoad` и дистанция `Dist`:
    - `bus_stop` разворачивается открытой стороной (`-Z`) к дороге по `ToRoad`;
    - `bench` (без тега `direction`) — спинкой от дороги, лицом (`+Z`) к дороге;
    - дорожные знаки (`give_way`, `stop`, `traffic_signals`, `speed_camera`) ориентируются по касательной ближайшей дороги и не сдвигаются повторно в сторону при `roadDist >= 2.0 м`;
    - шлагбаумы/ворота (`lift_gate`, `gate`, `sliding_beam`) рядом с дорогой (`<= 6 м`) ориентируются поперёк проезда.
- **Проверки**: `dotnet build` (0 ошибок), `GOR_SELFTEST=1` — **221/221 OK** (+4 теста), визуальный прогон Москва-Сити — без ошибок.

## 2026-11-24 — v0.57.1: спавн камеры ровно по GOR_CENTER_LAT/GOR_CENTER_LON ✅

### Проблема
Пользователь задаёт координаты (`GOR_CENTER_LAT/LON`), но камера спавнилась в геометрическом центре **тайловой сетки** (`center = extent/2` в `Main.cs`), т.е. в центре центрального тайла, а не в запрошенной точке: расхождение до полтайла — до ~1.4 км на z13 Москвы и ~1.7 км на Ейске. HUD (WorldToLatLon) показывал фактическое смещение — оно и выдало баг.

### Решение
- В `Main.cs` строится `focusPoint` — мировая позиция ровно (`_centerLat`, `_centerLon`) точным обращением Web Mercator `RegionStreamPlanner.WorldToLatLon` (мир (0,0) = СЗ-угол тайла `(tx0,ty0)`, `tileMeters` как у стримера). Самопроверка печатается в лог: `[spawn] точка … → мир (…), обратное: …`.
- Fly-спавн (`GOR_FLY=1`, включая пешеходный режим) теперь ставит камеру **в точку запроса** на высоте глаз: `GOR_SPAWN_ALT` (по умолчанию 1.7 м над рельефом), взгляд на север, `GOR_SPAWN_YAW` поворачивает по часовой (°). Прежний обзорный спавн с офсетом воспроизводится через `GOR_POSE`.
- Стейдж-позы автоскриншотов (`GOR_SHOTS`) и `GOR_POSE` остались в прежнем якорении — эталонные кадры и счётчики регрессии не изменились (проверено: Ейск 2124669 вершин / 4330 зд / 3166(69) / ПГ-люк 29·такт 11 — бит-в-бит v0.57.0).

### Проверки
- `dotnet build` (0 ошибок), `GOR_SELFTEST=1` — **222/222 OK** (+1 тест roundtrip LatLon→World→LatLon ±0.5 м).
- Живой прогон Ейска (46.737291, 38.288904): `[spawn] … → мир (956.5, 286.1), обратное: 46.737291,38.288904` — совпадение до 6 знаков; fly-прогон: `pos=(956.46, 1.10, 286.05) fwd=(-0,-0,-1)` (взгляд на север, высота ровно 1.7 м над рельефом берега −0.6 м); кадр из точки спавна (`GOR_POSE 956.5,286.1,0,1.7`) — камера в точке запроса, HUD `46.7373N 38.2889E`.

## 2026-11-24 — v0.57.2: дедуп детализированных корпусов (GOR_DEDUP_PARTS=1) ✅

### Проблема
«Нехорошая практика OSM»: детализированное здание (`building:part`) закрывается сверху отдельным грубым корпусом (`building=*`), и при рендере грубый бокс режет/прячет детальные части. Референс решения — Unity-рендер пользователя (`upload/BuildingMaker.cs`, `ClearPartsedBuilding`/`IsUseInParts`): корпус БЕЗ `building:part` удаляется, если его состав полностью повторяется `building:part`-объектами.

### Решение
- `OsmMeshBuilder.DeduplicatePartedBuildings(osm)` — порт референсной логики:
  - way-корпус удаляется, если part-way повторяет его точный набор узлов (равные количества, все узлы part содержатся в main — как `pointslist` в референсе);
  - relation-корпус удаляется, если part-relation имеет общий way-член (как `memberslist` в референсе);
  - оже-защита: way-члены корректных `type=building` отношений (Simple 3D) не трогаются — их outline билдер и так не рендерит (v0.14).
- Включается env `GOR_DEDUP_PARTS=1` (по умолчанию выключен), читается в `Main.cs`: основной путь — после `OsmLoader.LoadAsync` до `OsmMeshBuilder.Build`, лог `[dedup] … убрано: путей N, отношений M`; и в `LoadStreamTileAsync` для стриминговых тайлов (межтайловые main/part пары не ловятся — известное ограничение).

### Проверки
- `dotnet build` (0 ошибок), `GOR_SELFTEST=1` — **224/224 OK** (+2: way-дубль удаляется при целых соседях; relation-дубль с общим way-членом удаляется).
- Москва-Сити A/B (reduced 513, окна/трава/подписи off): OFF — здания 1573, вершины 2308305 (бит-в-бит эталон); ON — `[dedup] путей 0, отношений 81`, здания **1495**, вершины **2277099** (−31 206), дороги 4316, мосты 123/22, опоры 526 — нетронуты. EXIT=0 оба.
- Ейск env off — бит-в-бит эталон (2124669 / 4330 / 3166(69) / ПГ-люк 29·такт 11), EXIT=0.
- Кадр Сити (mesh 257, `GOR_POSE=632,900,0,120,-10`, dedup ON): башни-стеклянки без грубых корпусов поверх, Evolution со спиралью читается, HUD `1495 зд.`.

## 2026-11-24 — v0.57.3: onion-крыша на малых главках (way 447441545) ✅

### Диагноз (запрос пользователя)
Way 447441545 (Лавра, 56.310203/38.132289): `building:part=yes, height=32, min_height=20, roof:colour=#FFBE60, roof:height=6, roof:shape=onion` — луковица не строилась. Объект — partway корректного `type=building`-отношения (9474763), теги парсились (`Onion` в selftest v0.10), путь эмита живой (v0.42.1/42.2 чинили соседние барабаны).

Причина: кольцо — 9-угольник r≈1.7 м, **площадь 8.3 м²**, а гейт `roofable` купольных форм (Dome/Onion/Round/Pyramid) требовал `area >= 10` — v0.42.1 опустила порог 30→10 ради way 1067655673 (10.2 м²), но малые главки Лавры ниже и его. Все прочие условия (выпуклость, без дырок, ≥4 вершин) выполнялись → объект отсекался в плоский верх.

### Решение
- Порог `roofable` купольных форм **10 → 5 м²** (`OsmMeshBuilder.cs`): купольная форма — явный `roof:shape` картографа, уважаем даже на малых главках; против вырожденных щепок по-прежнему стоят выпуклость + закрытость + ≥4 вершин.

### Проверки
- `dotnet build` (0 ошибок), `GOR_SELFTEST=1` — **225/225 OK** (+1: drum 8.3 м² с тегами объекта — onion даёт больше геометрии, чем плоский близнец; до фикса тест бы падал равенством).
- Изолированный прогон `GOR_ONE_BUILDING=447441545`: `[bld] shape=Onion topY=242.4 roofH=6`, кадр — золотая луковица (#FFBE60) на белом барабане (min_height 20→32).
- Сцена Лавры (257): **19 onion-главок**; по кешу OSM в полосе 5–10 м² — 10 объектов (447441545 8.29; главки 551897949–552 7.5 ×4; 556494037 8.34; 448479491 6.94; 1288593954 8.34; dome 555440525 6.41; 623080563 8.68).
- Регрессии: Москва reduced бит-в-бит (1573 зд / 2308305 верш); Ейск здания/пропы/ПГ бит-в-бит (4330 / 3166(69) / 29·11), вершины **2124669 → 2125653 (+984)** — 2 легитимных купола 5–10 м² (onion 1070729664 5.11, dome 1066258445 8.04), больше в Ейске объектов в полосе нет (анализ кеша OSM).
- Примечание окружения: после пересборки песочницы свежему клону нужен прогон `godot --headless --import` (иначе Ф11-тест материалов падает) и `GOR_TOKENS_FILE=/home/z/my-project/.secrets/mapbox_tokens.json` (добавлено в scripts/env.sh).

## 2026-11-25 — v0.57.4: пирамидальная крыша на вогнутом следе (way 36128102) ✅

### Диагноз (запрос пользователя)
Way 36128102 «Сушильная башня» (Лавра, 56.311358/38.132131): `building=tower, man_made=tower, height=25, roof:height=10, roof:shape=pyramidal, roof:colour=#1a5945` — шатёр не строился. `pyramidal` парсится (самтест добавлен), `BuildPyramidRoof` N-независим и безопасен на любом простом кольце (веер «ребро → вершина-центроид», самопересечений нет). Причина: след башни — **вогнутый** 8-угольник (ступенчатый, вырезы 1.6–3.1 м, 171.9 м²), а гейт `roofable` купольных форм требовал `IsConvexPoly` → плоский верх.

### Решение
- Гейт `roofable`: пирамида разрешена на **вогнутых** простых кольцах без дырок (`spec.Shape == Pyramid || IsConvexPoly(outer)`) — веер валиден на любом простом кольце; Dome/Onion/Round по-прежнему только на выпуклых.

### Проверки
- `dotnet build` (0 ошибок), `GOR_SELFTEST=1` — **227/227 OK** (+2: `pyramidal → Pyramid`; ступенчатый 8-угольник с тегами башни — pyramidal даёт больше геометрии, чем плоский близнец; масштаб 0.5, чтобы у близнеца не было трубы/вентов area>80).
- Изолированный `GOR_ONE_BUILDING=36128102`: `[bld] shape=Pyramid topY=243.2 roofH=10`; кадр — белая башня с тёмно-зелёным шатром в контексте стены Лавры.
- По кешу OSM: вогнутых pyramidal — Ейск 9, Лавра 5 (36128102, 447556578 22 м, 447865918 26 м, 1317880631 15 м, 291862137) — все теперь получают шатры.
- Регрессии: Ейск здания/пропы/ПГ бит-в-бит (4330 / 3166(69) / 29·11), вершины **2125653 → 2125671 (+18)** — 3 из 9 вогнутых пирамид в радиусе сцены. Москва reduced: здания 1573 бит-в-бит, вершины **2308305 → 2308221 (−84)** — 2 вогнутых pyramidal >80 м² (53662625 — 146.7 м²; 1293275864 — 656.3 м², height 18/roof:height 1) раньше получали плоскую крышу с трубой/вентами (~96 вершин пропсов), теперь честные пирамиды без пропсов на шатре; фолбэки-трианг 32→32 не изменились. Обе дельты — корректное поведение, эталонные счётчики обновлены.

## 2026-11-25 — v0.57.5: журнал решений по крышам [rooflog] (запрос пользователя) ✅

### Задача
Пользователь: «часть крыш плоские, хотя должны быть оформлены» — нужно логирование всех отклонений по крышам с указанием причин, типов и id зданий; пользователь пришлёт логи, по ним будет разбор.

### Реализация
- **`RoofFlatReason`** (`OsmMeshBuilder.cs`, internal static, чистая) — зеркало гейта `roofable`: возвращает причину плоской крыши (`дырки` / `вершин` / `площадь < 5` / `площадь < 40` / `вогнутый контур` / `не 4-угольник (N)` / `невыпуклый 4-угольник` / `неизвестное roof:shape '<сырое значение>'`) или null, если крыша оформится. Unknown-значения тега (парсятся в Flat) попадают в журнал с сырым значением — готовый работный список для `ShapeFromTag`.
- **Счётчики в `Result`**: `RoofShapedCount`, `RoofRejectedCount`, `RoofRejectReasons` (агрегация по категориям: числа отброшены — иначе «площадь 24.8 м² < 40» даёт сотни несравнимых ключей; неизвестные значения сохраняются целиком).
- **Построчный журнал** под `GOR_ROOF_LOG=1`: `[rooflog] ok|FLAT way=<id> "<тег>"→<Тип> area=<S> верш=<N> дырок=<H> причина='<…>'`. id: way-корпуса — `w.Id`, relation-корпуса — `rel.Id` (новый параметр `id` в `BuildBuilding`, демо — 0).
- **Сводка всегда** (после [8] в Main): `[rooflog] итог: оформлено X, плоских с формой Y — <причины ×N>; детальный журнал: GOR_ROOF_LOG=1`.

### Проверки
- Selftest **234/234** (+7: классификатор — сливер 4.2 м², главка 8.3 м² строится, вогнутый купол, вогнутая пирамида строится, неизвестное значение с сырым тегом, плоская без тега не отклонение, двускатная на 5 вершинах).
- Ейск (513, GOR_ROOF_LOG=1): вершины **бит-в-бит 2125671**; `итог: оформлено 698, плоских с формой 1632 — не 4-угольник ×816, площадь < 40 (скатные) ×784, площадь < 5 ×32`; 2331 строка [rooflog]. Москва (reduced): **бит-в-бит 2308221**; `оформлено 211, плоских 336 — не 4-угольник ×283, площадь < 40 ×50, вогнутый ×2, меньше 4 вершин ×1`; в деталях сразу видны кандидаты: dome на 8938 м² вогнутого 55-вершинного кольца (way 468901539), dome 1997 м² (way 45099463).
- Образцы журнала: `download/v057_5/rooflog_sample_yeysk.log`, `rooflog_sample_moscow.log`.

### Первичные выводы из статистики (для будущего разбора)
Доминируют два класса: (1) скатные формы (Gable/Hip — тегом или эвристикой) на многоугольных контурах — гейт требует ровно 4 вершины; (2) мелкие контуры площади < 40. Незначительный класс — вогнутые купола (2 шт в Москве). Пока разбор не проводился — ждём логи пользователя.

## 2026-11-25 — v0.59.0: notimplemented.txt — игнорируемые значения тегов точечных объектов (запрос пользователя) ✅

Пользователь: «пусть в notimplemented.txt записываются неподдерживаемые типы точечных объектов — игнорируемые/неиспользуемые значения тегов» + список 27 тегов (attraction, advertising, information, playground, cemetery, natural, man_made, memorial, power, emergency, amenity, highway, traffic_calming, railway, barrier, shop, place, office, public_transport, noexit, entrance, artwork_type, historic, tourism, leisure, traffic_sign, xmas:feature).

### Реализация
- **`NotImplementedLog.PointTagList`** — список из 27 тегов; **`LogIgnoredPointTags(tags, id)`** — для каждого присутствующего тега из списка значение уходит в агрегатор (`Note(tag, value)`, контекст-пример «node N»), если рендер его на узле не использует. Семантика «используется»: (1) значение входит в набор поддерживаемой точечной геометрии (диспетчер узлов OsmMeshBuilder:1580 + BuildPoiNode + PoiPropTable — barrier 6 значений, traffic_calming 6, man_made 16, power 2, natural tree/peak(с name), highway 7, railway 4, advertising 4, attraction amusement_ride, information guidepost/map, emergency 4, amenity 24 + POI-подписи, leisure 6 + подписи, historic memorial/monument/wayside_cross + подписи, tourism 7 + подписи); (2) либо подпись названия при наличии name (shop/office — только так); (3) либо контекст: memorial — только при historic=memorial|monument, artwork_type — только при tourism=artwork, playground — только при leisure=playground. cemetery/public_transport/noexit/traffic_sign/xmas:feature на узлах геометрии не имеют вовсе — любое значение игнорируется. entrance — всегда используется (дверь/якорь адресной таблички).
- Вызов — в начале цикла узлов OsmMeshBuilder (`if (n.Tags == null) continue;` → LogIgnoredPointTags), до гейта диспетчера: покрывает и отрендеренные узлы с «лишними» тегами, и полностью скипнутые.
- `NotImplementedLog.Has(cat, value)` — internal-хелпер самтестов; в шапку файла добавлена строка про точечные записи.

### Проверки
- `dotnet build` 0 ошибок; selftest **258/258** (+16: barrier=fence в журнале при поддержанном bench-соседе; memorial=plaque без historic → журнал, memorial=bust при historic=memorial → нет; power=tower/railway=tram_stop/traffic_sign/xmas:feature → журнал; place=hamlet → журнал, place=village с name → нет; shop/office без name → журнал, с name → нет; entrance=main → нет; запись в файле с примером «node 557»). Ф11-тест материалов — потребовался `--headless --import` свежего клона (восстановление окружения после пересборки песочницы, см. v0.58.0).
- Прогон Ейска (res 513, EXIT=0, RSS 1.72 ГБ): notimplemented.txt содержит **76 типов / 247 точечных объектов** по новым тегам: railway=crossing ×44 (пешеходные ж/д переезды), public_transport=platform ×28, shop=* без подписей ×70+, noexit=yes ×7, natural=shrub ×6, leisure=sauna ×7, barrier=chain ×3, amenity=fast_food без name ×5 — готовый работа-список для следующих заявок. Вершины зданий/пропов не менялись (только логирование).
- Замечание по семантике: расчёт per-тег независимый — если узел «занят» другой POI-веткой (return раньше в BuildPoiNode), значение соседнего тега считается использованным, хотя геометрия могла не построиться; для доминирующих случаев (один тег на узле) это точно, дубли-комбо редки.

## 2026-11-25 — v0.58.0: скатные крыши без отсечений — N-угольный билдер (разбор логов [rooflog]) ✅

### Причины из логов v0.57.5 (Ейск 1632 FLAT, Москва 336 FLAT)
| Причина | Ейск | Москва | Устранение |
| --- | --- | --- | --- |
| не 4-угольник (5–217 вершин) | 816 | 283 | **BuildPolygonRoof** — генерализация скатных на любой контур |
| площадь < 40 (скатные quads) | 784 | 50 | порог 40 убран — квад-билдеры принимают любые |
| площадь < 5 (купол. формы) | 32 | 0 | порог 5 → 2 (мусорный порог здания) |
| вогнутый контур (dome) | 0 | 2 | IsConvexPoly снят со всех купольных (стадион 468901539 — 8938 м², 55 верш.) |
| меньше 4 вершин | 0 | 1 | скатные теперь от 3 вершин (треугольник skillion way 55466936) |
| неизвестное roof:shape | 0 | 0 | — (в Москве 6× apse_gabled → маппинг в Gable, v0.58.0) |
| дырки | 0 | 0 | структурное ограничение: двор нельзя кривать скатом (Москва 7 шт — остаточные) |

### Реализация
- **`BuildPolygonRoof`** (`OsmMeshBuilder.cs`, ~200 строк): скатная крыша на простом контуре N ≥ 3. Ось конька — PCA контура либо roof:direction (у skillion — азимут ската вниз, конёк ⟂; roof:orientation=across — поворот). Поверхность — полосы между уровнями профиля «карниз → колено → конёк»: каждое ребро карниза проводим через цепочку образов (карниз, колени с долями квад-билдеров: gambrel 45%/50%, mansard 35%/40%; конёк с t-клампами вальм: hip u=W/2, half-hip u=0.15·W, mansard u=W/2; saltbox — смещённый конёк 0.25·W через ClipRidgeEnds/PointInRing). Рёбра подразбиваются на изломах поля высот (пересечения спайна, колен и t-кламп). План-вырожденные полосы → вертикальные стенки: gable/skillion — стенка (фронтоны/фонари), gambrel — стенка в нижнем поясе, остальные — скатный цвет (как у квад-билдеров). Вырожденные/нулевые треугольники скипаются — самопересечений нет, на вогнутых планах допустимы скрытые перекрытия.
- **Гейт `roofable`**: скатные — любой простой контур от 3 вершин без порога 40 м² (quads → прежние специализированные билдеры без изменений геометрии); купольные — порог 2 м², выпуклость не требуется.
- **`RoofFlatReason`** упрощён (дырки → вершины → площадь; вогнутость/4-угольность/порог 40 убраны) — классификатор осталось-то 2 причины: «дырки» и «меньше 3/4 вершин» + «площадь < 2» для купольных.
- **`apse_gabled` → Gable** (`BuildingSpec.ShapeFromTag`) — Москва, 6 шт.

### Проверки
- `dotnet build` 0 ошибок; selftest **242/242** (+8: классификатор v0.58.0 ×10 заменённых кейсов; N-уг билд-тесты ×5 — gable на 6-вершинном гексагоне, вогнутом L-следе, треугольнике skillion, пентагоне hip, вогнутом контуре dome — каждый против плоского близнеца с явным flat, height=2 без пропсов). Ф11-тест материалов: потребовался `godot --headless --import` свежего клона (см. примечание v0.57.3).
- Изолированный способ 77686188 (Ейск, gabled, 10 верш., 2318 м²): старый бинарник 2892 верш (плоский cap 24 + труба/венты ~78), новый 2850 (шатёр ~60, пропсы на скатных больше не ставятся — корректно).
- **Отсечения → 0**: Ейск **1632 → 0** (оформлено 698 → **2330**), Лавра **→ 0** (2709), Сити **→ 0** (547), Москва 336 → **7** (только дворы-дырки, apse_gabled замаплен).
- Сцены (GOR_ROOF_LOG=1, res 513): Ейск верш. 2125671 → **2127159** (+1488: прирост скатной геометрии частично компенсирован снятием трубы/вентов с плоских крыш больших зданий — теперь честные скаты), зданий 4330 бит-в-бит, фолбэки 14→14; Лавра → **2657682**; Москва reduced → **3409305**; Сити → **2304030** (зданий 1130, RSS 1.55 ГБ). Прогон с кадрами на Сити упирался в memory-guard (EXIT=137 при 2.8 ГБ) — не регрессия v0.58.0 (без кадров EXIT=0); для кадров Сити использовать res 257 + GOR_GRASS=0.
- Визуальная проверка: Ейск — длинный склад (многоугольный след) с двускатной крышей по всей длине, фронтоны и скаты без дыр; Лавра/Сити — сцены живые, крыши на месте. Кадры: `download/v058_0/yeysk_roofs.png`, `lavra_roofs.png`; образцы журналов 4 сцен: `download/v058_0/rooflog_*.log`.
- Окружение: песочница пересобралась посреди задачи — репо восстановлен клоном fire64/godot_osm_render @ 7dd2ac7 (remote найден через токен из /tmp-зеркала), Godot/dotnet/Xvfb/токены скопированы из /tmp/my-project, run_measure.sh возвращён.


## 2026-11-25 — v0.59.1: аудит трёх полигонов по точечному журналу → заявка №8 (props_request_v6.md) ✅

Запрос пользователя: «прогони Ейск, Москва-Сити, Сергиев Посад, собери логи, посмотри что упускаем, вышли новую заявку на контент».

- Прогоны v0.59.0 (res 513, tex 1024, overpass.private.coffee): Ейск EXIT=0 RSS 1.29 ГБ — 76 записей; Сити EXIT=0 RSS 2.40 ГБ — 181; Посад EXIT=0 RSS 1.61 ГБ — 62. Точечный раздел: **186 типов / 1748 объектов** (Ейск 247, Сити 1226, Посад 275).
- Агрегатор `scripts/analyze_ni_v059.py` (workspace): топ — `railway=switch` 276, `public_transport=stop_position` 182, `platform` 132, `railway=milestone` 111, `barrier=kerb` 106 (узлы — шум), `railway=crossing` 85, `railway=stop` 66, `power=tower/pole` 60, `playground=*` без leisure 47, барьеры sliding_beam/entrance/wicket_gate/chain 50, `place=suburb/…` 15, `xmas:feature=tree` 6. Скипы: 41 незамкнутое кольцо МП (Сити). «Прочие» чисты — только `wall:colour=motley` ×2 (Посад).
- Находка: `sliding_beam → infra/lift_gate` значилась подключённой в заявке №7, но лог ×20 — маппинга в коде нет (долг). Модели `power/pylon_35`, `power/pole_power`, `infra/turnstile`, `infra/gate_swing`, `infra/chain_line`, `infra/sign_ped`, `infra/info_board` есть — ~700 объектов закрывается код-маппингами без поставки.
- **Заявка №8** (`docs/props_request_v6.md`): P0 — `infra/switch_box` (276), `infra/stop_sign` (248 stop_position+stop), `infra/milestone` (111), `infra/payment_terminal` (14), `infra/ev_charger` (8), `infra/parcel_locker` (5); P1 — `infra/speed_limit_sign`, `play/xmas_tree`, `infra/fire_cabinet`; P2 — `park/shrub`. Текстур не требуется. Код-задачи v0.60.0 и список сознательного игнора (kerb-узлы, noexit, анонимные услуги без name 427 шт.) — внутри. Ожидаемое сокращение журнала: 1748 → ~600.

## 2026-11-25 — v0.60.0: поставка city_point_props_v8 подключена — точечные объекты ЖД/транспорт/город (заявка №8) ✅

Пользователь передал архив `city_point_props_v8.zip` (10 моделей заявки №8).

### Поставка и код
- **Модели**: `infra/switch_box` (36 tri), `infra/stop_sign` (31, текстура stop_plate), `infra/milestone` (22), `infra/payment_terminal` (23, terminal_ui), `infra/ev_charger` (68), `infra/parcel_locker` (87, locker_cells), `infra/speed_limit_sign` (82, speed_40), `play/xmas_tree` (410), `infra/fire_cabinet` (30), `park/shrub` (118). Валидатор `scripts/validate_props_v8.py`: пивот Y≈0 у всех, ТТХ соответствуют заявке.
- **PoiPropTable +15 записей** (ключи + traffic_sign/public_transport/xmas:feature): switch→switch_box (вдоль линии), milestone→milestone, stop→stop_sign, crossing/railway_crossing→sign_ped, maxspeed→speed_limit_sign, stop_position→stop_sign, board→info_board, payment_terminal/charging_station/parcel_locker→модели, fire_hose/fire_extinguisher→fire_cabinet, xmas:feature=tree→xmas_tree.
- **Ветки BuildPoiNode**: natural=shrub→park/shrub; standalone `playground=*` (без leisure) — узел сам предмет (PlaygroundModel); `public_transport=platform` → павильон bus_stop (в ветке bus_stop).
- **EmitPointBarrier**: +wicket_gate (infra/wicket → gate_swing 0.6/0.75 → столбики), +entrance (beach/turnstile), +chain (2 столбика + провис). sliding_beam закрылся уже существующим case (долг заявки №7).
- **EmitPowerNode**: сигнатура +lineDir; tower→EmitHVPole (pylon_35), pole→EmitPole (pole_power).
- **Лейблы**: place=suburb/quarter/neighbourhood (prio 3, Px 0.30), railway/public_transport=station (prio 5/6, с name); peak сдвинут на prio 4.
- **NotImplementedLog**: used-наборы расширены по всем новым маппингам (selftest-правки: power=tower и xmas:feature=tree больше не журнал).

### Проверки
- `dotnet build` 0 ошибок; selftest **275/275** (+17: nilog-наборы v0.60 + сборочная сцена из 21 узла новых типов — POI≥15, барьеры≥4, опоры≥2). После пересборки песочницы репо восстановлен из origin/main в новом корне `/home/z/my-project` (старый путь — пустой хвост; run_measure.sh переправлен).
- Прогоны (кадры в staging/shots_v060): Ейск EXIT=0 2.78 ГБ — журнал **59** записей (−17); Сити кадры убил memory-guard (EXIT=137, 2.93 ГБ — известно с v0.58), прогон GOR_SHOTS=0 res 513 EXIT=0 2.64 ГБ — **144** (−37); Посад EXIT=0 2.49 ГБ — **45** (−17). Итого точечный журнал **1748 → 626 объектов (−64%)** — как предсказано в заявке (~600).
- Счётчики: Сити power:51 (было 0), знаки-ограничений:109, инвентарь площадок:217, инстансы-пропов 8357 (80 групп); Посад power:43, знаки:27; Ейск power:9. Кадры: сцены живые, подписи районов/станций на месте (Ейск 505, Посад 525 подписей).

## 2026-11-26 — v0.61.0: поставка city_props_v9 подключена — 12 моделей заявки №9 ✅

Пользователь передал архив `city_props_v9.zip` (заявка №9 Gemini Neon).

### Поставка и код
- **Модели** (все `infra/`, валидатор `scripts/validate_props_v9.py` — пивот Y≈0, Kd, высоты по ТТХ): `manhole` (176 tri, Ø0.78×0.03), `catenary_mast` (111, 7.5 м), `tram_stop` (59), `recycling_bin` (38), `ticket_validator` (28), `poster_box` (44), `street_clock` (90, 3.38 м), `railway_signal` (136, 4.2 м), `traffic_mirror` (94), `kick_scooter_dock` (74), `emergency_phone` (64), `fuel_pump` (84). Текстуры: tram_sign/poster/recycle_icon/clock_dial/mirror.
- **PoiPropTable +11**: tram_stop→tram_stop (лицом к дороге), railway=signal→railway_signal (вдоль линии), traffic_mirror→traffic_mirror, advertising=poster_box|board→poster_box, emergency=phone→emergency_phone, amenity recycling/ticket_validator/clock/kick-scooter_parking/fuel→модели.
- **EmitManMadeNode +2**: manhole (плоский, случайный yaw, +1 см), man_made=advertising→poster_box (yaw по дороге).
- **EmitPowerNode +1**: catenary_mast (вдоль lineDir).
- **Гейт/диспетчер**: man_made += manhole|advertising; power += catenary_mast; railway += tram_stop|signal; highway += traffic_mirror; advertising += poster_box|board.
- **NotImplementedLog**: used-наборы по всем новым значениям; selftest-флип railway=tram_stop (бывший «журнал»).

### Проверки
- Сборка 0 ошибок; selftest **288/288** (+13: 12 nilog-кейсов v0.61 + сборочная сцена расширена до 34 узлов новых типов — POI≥25, барьеры≥4, опоры≥3, спец≥2).
- Прогоны: Ейск EXIT=0 2.74 ГБ (журнал 58, −1), Сити EXIT=0 2.55 ГБ без кадров (137, −7), Посад EXIT=0 2.64 ГБ (43, −2); **Казань EXIT=0 2.21 ГБ (res 257, GOR_SHOTS=0, GOR_GRASS=0)** — журнал 152→140, счётчики совпали с аудитом (2250 зд./4013 дор.); **Минск EXIT=0 2.51 ГБ** — журнал 139→131, power:156 (контактная сеть), спец:329 (люки). Красная пл. не запускалась (11.31M вершин — за лимитом 4 ГБ).
- Окружение после recycle: восстановлены godot 4.7.2 и dotnet SDK 8.0.428 из /tmp (частичная workspace-копия dotnet без host/fxr давала «Failed to load hostfxr» и «Missing OutputPath» — вылечено полной заменой), мусорный автокоммит окружения 30026c4 (содержал .secrets/gh_token!) снят mixed-reset до 9d4952a и не пушится; .gitignore дополнен workspace-каталогами (.secrets/download/upload/staging/tools/tile_cache/skills).

## 2026-11-26 — v0.62.0 (Ф14.1 + Ф14.2 + Ф14.3 + Ф14.4): закрытие кодовой дорожной карты Фазы 14 ✅

### Что сделано
- **Ф14.1 (цвета и маппинги `notimplemented.txt`)**:
  - `BuildingSpec.Named`: добавлено ~60 недостающих CSS/X11-цветов (`firebrick`, `darksalmon`, `floralwhite`, `palegoldenrod`, `burlywood`, `palegreen`, `lemonchiffon`, `darkseagreen`, `lightcyan`, `cornsilk`, `dimgray`, `darkslategrey`, `seagreen`, `aquamarine` и др.).
  - `OsmMeshBuilder`: `railway=tram_crossing` → `infra/sign_ped`, `railway=tram_level_crossing` → `infra/traffic_light`, `barrier=swing_gate` → `infra/gate_swing`, `barrier=sliding_gate` → `infra/lift_gate`, `traffic_calming=rumble_strip` → `EmitSpeedHump`.
  - `BarrierSpec` / `RoadSpec`: `marble`→`granite`, `plaster`→`concrete`, `fence_type` `mb`/`metal_bars`/`wire_mesh`/`fence`, `road:surface` `rubber`→`tartan`, `metal_grid`→`metal`.
- **Ф14.2 (крыши башен и дворов-колодцев)**:
  - Добавлены `RoofShape.Cone` (`BuildConeRoof` для `cone`/`conical`, башни Кремля) и `RoofShape.Plants` (`grass` материал + зелёный тон), `one_side_hipped` → `Saltbox`.
  - В `BuildBuilding` и `RoofFlatReason` снят запрет на скатные крыши для зданий с внутренними дворами (`holes`) — теперь они строятся через `BuildPolygonRoof` (в Казани и Минске `[rooflog]` плоских с формой снижен до **0**: 10→0 и 4→0).
- **Ф14.3 (трамвай и троллейбус)**:
  - `RailwaySpec.Kind.Tram`: трамвайные пути `railway=tram` строятся в уровне мостовой (`roadsurface/sett`, `Lift=0.28 м`, без щебня и шпал) с контактным проводом на 5.6 м.
  - `EmitTrolleyWire`: контактная сеть троллейбуса (`trolley_wire=yes`) на дорогах на высоте 5.6 м.
- **Ф14.4 (тексты и подписи)**:
  - `BuildOsmLabels`: добавлены `place=square` (`prio=2`, `px=0.48`), лимиты вынесены в `GOR_MAX_POI_LABELS` (300), `GOR_MAX_STREET_LABELS` (80), `GOR_MAX_ADDR_LABELS` (500).
- **Проверки**: `dotnet build` (0 ошибок), `GOR_SELFTEST=1` — **293/293 OK** (+5 тестов). Прогоны: Казань (`notimplemented` 152→**108**, `[rooflog]` плоских 10→**0**, жд 99→123, лежачие 26→38), Минск (`notimplemented` 139→**112**, `[rooflog]` плоских 4→**0**, жд 153→166).

## 2026-11-26 — v0.63.0 (Ф15.1): авто-бюджет памяти для сверхплотных центров (`GOR_AUTO_BUDGET=1` + `Acc.Release`) ✅

### Что сделано
- **Двухуровневый авто-бюджет (`GOR_AUTO_BUDGET=1`, включён по умолчанию)**:
  - `ComputeBudgetTier(bldVerts, softCap=1_800_000, hardCap=2_600_000)` (пороги настраиваются через `GOR_AUTO_BUDGET_SOFT` / `GOR_AUTO_BUDGET_HARD`):
    - **Tier 0** (`bld < 1.8M`): 100% полная детализация (Ейск и малые сцены не затрагиваются, эталоны бит-в-бит);
    - **Tier 1** (`1.8M ≤ bld < 2.6M`): принудительный переход на 1-квадовые фото-окна (вместо 6-квадовых 36-вершинных рам) на зданиях `≥ 8.5 м`, шаг `5.2 м`, до `8` рядов, пропуск мелких крышных пропов;
    - **Tier 2** (`bld ≥ 2.6M`): тайловые текстурированные фасады без пооконных квадов на зданиях `≥ 9 м` (витрины первых этажей, двери, цвет и форма крыш сохраняются).
- **Освобождение промежуточных буферов (`Acc.Release`)**: сразу после `Commit`/`CommitChunked` и подсчёта `res.Vertices` управляемые списки `bAcc`, `rAcc`, `wAcc`, `lAcc`, `barAcc` очищаются (`Clear` + `TrimExcess`), снижая пиковый managed heap.
- **Замеры и тесты**:
  - `dotnet build` (0 ошибок), `GOR_SELFTEST=1` — **294/294 OK** (+1 тест `ComputeBudgetTier`).
  - **Красная площадь** (`5 686` зданий): `11 314 362 → 6 603 228` вершин (**−4 711 134, −41.6%**), время сборки мешей **15.98 с → 6.10 с** (×2.6).
  - **Москва-Сити** (`1 573` здания): `bld` `4 255 398 → 2 628 804` (**−1.63M, −38.2%**), общая сцена `6.17M → 4.54M`.

