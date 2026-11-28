# Аудит форм крыш (`key:roof:shape`) — Фаза 16.3 (v0.72.0)

Сверка `BuildingSpec.ShapeFromTag` и `OsmMeshBuilder` со списком [OSM Wiki Key:roof:shape](https://wiki.openstreetmap.org/wiki/Key:roof:shape) и реальными частотами из **8 OSM-кэшей** проекта (Ейск, Сергиев Посад, Москва-Сити, Красная площадь, Казань, Минск — всего **6 746** зданий с тегом `roof:shape`).

## Матрица покрытия

| `roof:shape` | Частота в кэшах | Статус | Целевой `RoofShape` / билдер | Примечание |
|---|---:|---|---|---|
| `flat` | 1 940 | ✅ Есть | `Flat` (`BuildFlatRoof`) | Плоская кровля + парапет + `AddRoofProps` |
| `hipped` | 1 693 | ✅ Есть | `Hip` (`BuildHippedRoof` / `BuildPolygonRoof`) | Вальмовая (4-уг. и любой N-уг. контур) |
| `gabled` | 1 112 | ✅ Есть | `Gable` (`BuildGabledRoof` / `BuildPolygonRoof`) | Двускатная с фронтонами (4-уг. и N-уг.) |
| `skillion` | 998 | ✅ Есть | `Skillion` (`BuildSkillionRoof`) | Односкатная (учёт `roof:direction`) |
| `round` | 339 | ✅ Есть | `Round` (`BuildRoundRoof`) | Полуцилиндр / бочкообразный свод |
| `pyramidal` | 320 | ✅ Есть | `Pyramid` (`BuildPyramidRoof`) | Пирамидальная (вкл. вогнутые контуры) |
| `onion` | 105 | ✅ Есть | `Onion` (`BuildOnionRoof`) | Луковичная главка (профиль из 8 колец) |
| `dome` | 83 | ✅ Есть | `Dome` (`BuildDomeRoof`) | Полусферический купол |
| `many` | 59 | ↪️ Фолбэк | `Gable` | Сборная/сложная кровля → двускатная |
| `gambrel` | 18 | ✅ Есть | `Gambrel` (`BuildGambrelRoof` / `BuildPolygonRoof`) | Ломаная 2-скатная (амбарная) |
| `mansard` | 18 | ✅ Есть | `Mansard` (`BuildMansardRoof` / `BuildPolygonRoof`) | 4-скатная ломаная с плоской/усечённой шапкой |
| `plants` | 13 | ✅ Есть | `Plants` (`BuildFlatRoof` + `grass`) | Эксплуатируемая зелёная кровля |
| `saltbox` | 12 | ✅ Есть | `Saltbox` (`BuildSaltboxRoof` / `BuildPolygonRoof`) | Асимметричная двускатная |
| `cone` | 11 | ✅ Есть | `Cone` (`BuildConeRoof`) | Конусный шатёр (башни Кремля и др.) |
| `half-hipped` | 6 | ✅ Есть | `HalfHipped` (`BuildHalfHippedRoof` / `BuildPolygonRoof`) | Полувальмовая |
| `side_hipped` | 6 | ↪️ Фолбэк | `Hip` | Односторонняя вальмовая → `Hip` |
| `quadruple_saltbox` | 4 | ↪️ Уточнено (v0.72) | `Mansard` | 4-скатный ступенчатый профиль (ранее `Gable`) |
| `half-dome` | 4 | ↪️ Фолбэк | `Round` | Полукупол апсиды → полуцилиндр |
| `crosspitched` | 2 | ↪️ Фолбэк | `Saltbox` | Перекрёстный скат → `Saltbox` |
| `one_side_hipped` | 1 | ↪️ Фолбэк | `Saltbox` | Односторонний срез конька → `Saltbox` |
| `round_skillion` | 1 | ↪️ Фолбэк | `Round` | Изогнутый односкат → `Round` |
| `apse_gabled` | 1 | ↪️ Фолбэк | `Gable` | Апсида со скатом → `Gable` |
| `double_saltbox` | 0 (wiki) | ↪️ Уточнено (v0.72) | `Gambrel` | Двухуровневая ломаная (ранее `Gable`) |
| `sawtooth` | 0 (wiki) | ✅ Добавлено (v0.72) | `Sawtooth` (`BuildSawtoothRoof`) | Промышленная «пила» (3 зубца) |
| `butterfly` | 0 (wiki) | ✅ Добавлено (v0.72) | `Butterfly` (`BuildButterflyRoof`) | V-образная инвертированная двускатная |
| `cross_gabled` | 0 (wiki) | ↪️ Фолбэк | `Gable` | Перекрёстная двускатная |
| `quatrefoil` | 0 (wiki) | ↪️ Фолбэк | `Dome` | Четырёхлепестковый купол → `Dome` |
| «asciishape» / мусор (`yes`, `unknown`, `/\\`, `---`) | 0 | ⚠️ Политика фолбэка | `Flat` | Сбрасывается в `Flat`, `RoofFlatReason` пишет `"неизвестное roof:shape '<raw>'"` в `[rooflog]` |
