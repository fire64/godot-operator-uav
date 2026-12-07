# Steamworks: настройка AppID 2811500 («Оператор БПЛА»)

Страница игры опубликована. Этот документ — чек-лист настройки
Steamworks-портала и серверных объектов под клиентский код v0.98.
Id объектов портала должны совпадать с кодом **1:1** — тогда клиент
(v0.98+) работает сразу после сборки с GodotSteam GDExtension.

## 1. Статистика по объектам

| Объект | Где в коде | Что создать на портале |
|---|---|---|
| Достижения ×13 | `AchievementCatalog.All` (src/Game/SteamService.cs) | Steamworks → Технические работы → Достижения, API-имя = `id` |
| Лидерборд | `SteamService.LeaderboardBoard = "mission_score"` | Лидерборды: имя `mission_score`, сортировка по убыванию, отображение макс |
| Инвентарь ×8 | `InventoryCatalog.All` (src/Game/SteamInventoryService.cs) | Инвентарь: itemdefid = `DefId`, API-имя = `ApiName`, тип item, promo |
| Облако | `SteamService.ProfileCloudName = "profile.json"` | Steam Cloud включён, квот ≥ 1 МБ |
| Rich Presence | `SteamScoring.PresenceText` | Токены `#Status*` не требуются (ключ `status`) |

## 2. Достижения (API-имя → отображаемое имя)

| id | Название | Условие |
|---|---|---|
| ach_first_flight | Первый вылет | Взлететь впервые |
| ach_first_photo | Глаз оператора | Первый снимок дроном |
| ach_first_quest | Контракт закрыт | Первый выполненный квест |
| ach_quest_10 | Ветеран службы | 10 квестов |
| ach_first_combat | Огонь на поддержку | Первая боевая миссия |
| ach_kamikaze | Через пробоину | Миссия FPV-камикадзе |
| ach_strikes_10 | Штурмовик | 10 боевых сбросов |
| ach_rth | Домой самостоятельно | Успешный RTH-посадка |
| ach_first_crash | Прототип списан | Разбить дрон |
| ach_replay | Режиссёр | Посмотреть реплей GPX-трека |
| ach_10km | Дальнобойный рейс | Суммарно 10 км налёта |
| ach_level5 | Профи | Уровень 5 |
| ach_rich | Золотой запас | Накопить 5000₽ |

Иконки (256×256, сгенерированы): `assets/steam/ach/<id>.png` — залить
на портал для каждого достижения (locked-иконка = та же с фильтром
«серый» на стороне портала или сгенерировать позже).

## 3. Инвентарь (itemdefid / API-имя → предмет)

| DefId | API-имя | Название | Тип | Эффект |
|---|---|---|---|---|
| 1001 | item_paint_camo | Окрас: Камуфляж | promo, не расходник | окрас paint_camo |
| 1002 | item_paint_gold | Окрас: Золотой | promo | окрас paint_gold |
| 1003 | item_decal_star | Наклейка: Звезда | promo | наклейка decal_star |
| 1101 | item_bomb_he_pack | Пакет ФАБ-100 ×3 | promo, расходник | ammo bomb_he ×3 |
| 1102 | item_bomb_small_pack | Пакет ФАБ-мини ×8 | promo, расходник | ammo bomb_small ×8 |
| 1103 | item_smoke_pack | Пакет дымовых ×4 | promo, расходник | ammo smoke_grenade ×4 |
| 1201 | item_battery_full | Аккумулятор: полный заряд | promo, расходник | батарея 100% |
| 1301 | item_frame_fpv | FPV-рама «Стриж» | promo, расходник | ammo frame_fpv ×1 |

Модель экономики: предметы — **промо** (не покупаются в магазине Steam):
квесты дают расходники, уровни/миллистоуны — косметику. Клиент вызывает
`add_promo_item(defid)`; на портале для каждого itemdef выставить
«Promo: granted via API». Цена/валюта не задаются.

## 4. Клиент и сборка

1. **GodotSteam GDExtension**: релиз **v4.24** (2026-11-08) официально
   поддерживает Godot **4.7.2** — тег `v4.24` на
   https://github.com/GodotSteam/GodotSteam/releases, пакеты
   `godotsteam-g472-s165-gs424-*` (g472 = Godot 4.7.2, s165 = Steamworks
   SDK 1.65). GDExtension совместим и с mono/.NET-сборкой редактора
   (расширение подключается на уровне движка, `Engine.HasSingleton("Steam")`).
   Распаковать в `extensions/godotsteam/…` проекта (или поставить из
   Asset Store: «GodotSteam — GDExtension», v4.24), затем проверить в
   живом клиенте:
   лог `[steam] steamInit → True` (при отсутствии расширения игра работает
   в offline-first — это штатно).
2. **steam_appid.txt**: лежит в корне проекта (`2811500`), при dev-запуске
   создаётся автоматически, если отсутствует. Для экспортированных сборок
   файл кладётся рядом с бинарем (деплой-скрипт).
3. **Env-переключатели**: `GOR_STEAM_OFF=1` (без Steam), `GOR_STEAM_MOCK=1`
   (mock-бэкенд, CI), `GOR_STEAM_APPID` (переопределить AppID).
4. **Проверка живого клиента** (18.2-хвост): unlocks достижений, тосты,
   Rich Presence в списке друзей, `profile.json` в Steam Cloud, сабмит
   `mission_score`, промо-выдача `item_decal_star` на уровне 5, авто-расход
   аккумулятора при разряде < 35%.
5. **Верификация инвентаря**: полный клиентский цикл (request_inventory →
   item_instanceid → consume_item) в bridge помечен комментарием; для
   первого живого прогона достаточно add_promo_item (выдача видна в
   инвентаре Steam), consume подтверждается по itemdefid.

## 5. Известные ограничения v0.98

- consume_item передаёт itemdefid, а не item_instanceid (нужен живой
  клиент для получения instance-карты) — отмечено в SteamGodotBridge.cs;
- иконки достижений — геометрические плейсхолдеры (генератор
  `scripts/gen_ach_icons.py`), можно заменить артами;
- ливреи/наклейки из Steam-инвентаря сразу попадают в ангар профиля
  (при выдаче и при старте — `SteamInvGrant`/`SteamInvApplyCosmetics`).
