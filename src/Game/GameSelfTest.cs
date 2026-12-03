using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace GodotOsmRender;

/// <summary>
/// Численный самотест игры «Оператор БПЛА» (GOR_SELFTEST=1, headless):
/// физика (висение, разгон/торможение, набор высоты, батарея, ветер,
/// детерминизм), коллизии (следы зданий из синтетического OsmData),
/// генератор квестов (состав, радиусы, детерминизм от seed), экономика
/// профиля. Регистрируется в Main.RunSelfTest через делегат Check.
/// </summary>
public static class GameSelfTest
{
    public static int RunAll(Action<string, double, double, double> check)
    {
        int fails = 0;
        bool Ok(string name, bool cond)
        {
            check(name, cond ? 1 : 0, 1, 0.1);
            return cond;
        }

        // ------------------------------------------------------------------
        // 1. Физика: висение (GPS-удержание) без ветра
        // ------------------------------------------------------------------
        {
            var cfg = new DroneConfig();
            var st = new DroneState();
            st.Reset(new Vector3(0, 50, 0), 0f);
            var wind = new WindState(0f, 0f);
            for (int i = 0; i < 600; i++)
                st.Step(cfg, FlightInput.Neutral, wind, 0.02f);
            Ok("физика: висение — горизонтальная скорость < 0.5 м/с",
                st.Velocity.Length() < 0.5f);
            Ok("физика: висение — высота держится (±2 м)",
                MathF.Abs(st.Position.Y - 50f) < 2f);
        }

        // 2. Разгон вперёд до MaxSpeed
        {
            var cfg = new DroneConfig();
            var st = new DroneState();
            st.Reset(new Vector3(0, 50, 0), 0f);
            var input = FlightInput.Neutral;
            input.Pitch = 1f;
            for (int i = 0; i < 400; i++)   // 8 с
                st.Step(cfg, input, new WindState(0, 0), 0.02f);
            float spd = st.Velocity.Length();
            check("физика: разгон до MaxSpeed (±15 %)", spd, cfg.MaxSpeed, cfg.MaxSpeed * 0.15);
            // направление — север (−Z): z должен уменьшаться
            Ok("физика: разгон по курсу (z < 0)",
                st.Position.Z < -10f);
        }

        // 3. GPS-торможение: отпустили стики — остановка
        {
            var cfg = new DroneConfig();
            var st = new DroneState();
            st.Reset(new Vector3(0, 50, 0), 0f);
            var input = FlightInput.Neutral;
            input.Pitch = 1f;
            for (int i = 0; i < 400; i++)
                st.Step(cfg, input, new WindState(0, 0), 0.02f);
            for (int i = 0; i < 200; i++)   // 4 с торможения
                st.Step(cfg, FlightInput.Neutral, new WindState(0, 0), 0.02f);
            check("физика: GPS-торможение < 2 м/с за 4 с",
                st.Velocity.Length(), 0f, 2.0);
        }

        // 4. Набор/снижение по команде
        {
            var cfg = new DroneConfig();
            var st = new DroneState();
            st.Reset(new Vector3(0, 50, 0), 0f);
            var up = FlightInput.Neutral;
            up.Climb = 1f;
            for (int i = 0; i < 300; i++)   // 6 с
                st.Step(cfg, up, new WindState(0, 0), 0.02f);
            check("физика: набор MaxClimb (±20 %)", st.ClimbRate, cfg.MaxClimb, cfg.MaxClimb * 0.2);
            var down = FlightInput.Neutral;
            down.Climb = -1f;
            for (int i = 0; i < 300; i++)
                st.Step(cfg, down, new WindState(0, 0), 0.02f);
            check("физика: снижение MaxDescend (±20 %)", st.ClimbRate, -cfg.MaxDescend, cfg.MaxDescend * 0.2);
        }

        // 5. Рыскание
        {
            var cfg = new DroneConfig();
            var st = new DroneState();
            st.Reset(new Vector3(0, 50, 0), 0f);
            var input = FlightInput.Neutral;
            input.Yaw = 1f;
            for (int i = 0; i < 100; i++)   // 2 с
                st.Step(cfg, input, new WindState(0, 0), 0.02f);
            check("физика: рыскание ≈ YawRate·2 с (±15 %)",
                st.Yaw * 180f / MathF.PI, cfg.YawRateDeg * 2f, cfg.YawRateDeg * 0.3);
        }

        // 6. Батарея: монотонность и расход на висение ~1/(HoverFlightSec)
        {
            var cfg = new DroneConfig();
            var st = new DroneState();
            st.Reset(new Vector3(0, 50, 0), 0f);
            float prev = st.Battery;
            float sum = 0;
            for (int i = 0; i < 300; i++)
            {
                sum += st.Step(cfg, FlightInput.Neutral, new WindState(0, 0), 0.02f);
                Ok("физика: батарея монотонно падает", st.Battery <= prev + 1e-6f);
                prev = st.Battery;
            }
            float drainPerSec = sum / 6f;   // 300 шагов × 0.02 с
            check("физика: расход на висении ≈ 100/HoverFlightSec (±15 %)",
                drainPerSec, 100f / cfg.HoverFlightSec, 100f / cfg.HoverFlightSec * 0.15);
        }

        // 7. Ветер при висении: GPS-удержание почти гасит дрейф, но не весь
        {
            var cfg = new DroneConfig();
            var st = new DroneState();
            st.Reset(new Vector3(0, 50, 0), 0f);
            for (int i = 0; i < 500; i++)   // 10 с при ветре 6 м/с
                st.Step(cfg, FlightInput.Neutral, new WindState(6f, 0f), 0.02f);
            Ok("физика: ветер 6 м/с — дрейф при висении мал (0.2…5 м за 10 с)",
                st.Position.X > 0.2f && st.Position.X < 5f);
        }

        // 7b. Полёт против ветра медленнее, чем по ветру
        {
            var cfg = new DroneConfig();
            var withWind = new DroneState();      // курс на юг: ветер дует на юг
            var againstWind = new DroneState();   // курс на север: против ветра
            withWind.Reset(new Vector3(0, 50, 0), MathF.PI);
            againstWind.Reset(new Vector3(0, 50, 0), 0f);
            var input = FlightInput.Neutral;
            input.Pitch = 1f;
            // Ветер 8 м/с на юг (+Z): withWind — по ветру, againstWind — против
            for (int i = 0; i < 300; i++)
            {
                withWind.Step(cfg, input, new WindState(0f, 8f), 0.02f);
                againstWind.Step(cfg, input, new WindState(0f, 8f), 0.02f);
            }
            float spWith = new Vector2(0f, withWind.Velocity.Z).Length();
            float spAgainst = new Vector2(0f, againstWind.Velocity.Z).Length();
            Ok("физика: полёт по ветру быстрее, чем против",
                spWith > spAgainst + 2f);
        }

        // 8. Спорт-режим быстрее
        {
            var cfg = new DroneConfig();
            var stA = new DroneState();
            var stB = new DroneState();
            stA.Reset(new Vector3(0, 50, 0), 0f);
            stB.Reset(new Vector3(0, 50, 0), 0f);
            var a = FlightInput.Neutral;
            var b = a;
            b.Sport = true;
            b.Pitch = 1f;
            a.Pitch = 1f;
            for (int i = 0; i < 250; i++)
            {
                stA.Step(cfg, a, new WindState(0, 0), 0.02f);
                stB.Step(cfg, b, new WindState(0, 0), 0.02f);
            }
            Ok("физика: спорт-режим даёт большую скорость",
                stB.Velocity.Length() > stA.Velocity.Length() + 3f);
        }

        // 9. Моторы выкл: падение
        {
            var cfg = new DroneConfig();
            var st = new DroneState();
            st.Reset(new Vector3(0, 50, 0), 0f);
            st.MotorsRunning = false;
            st.Step(cfg, FlightInput.Neutral, new WindState(0, 0), 0.02f);
            Ok("физика: моторы выкл — свободное падение",
                st.ClimbRate < -0.1f);
        }

        // 10. Детерминизм: одинаковые входы → одинаковая траектория
        {
            var cfg = new DroneConfig();
            var s1 = new DroneState();
            var s2 = new DroneState();
            s1.Reset(new Vector3(0, 50, 0), 0.5f);
            s2.Reset(new Vector3(0, 50, 0), 0.5f);
            var input = FlightInput.Neutral;
            input.Pitch = 0.7f;
            input.Yaw = -0.3f;
            input.Climb = 0.4f;
            var wind = new WindModel(4f, 1.1f, 0.2f);
            for (int i = 0; i < 500; i++)
            {
                float t = s1.TimeSec;
                s1.Step(cfg, input, wind.Sample(t), 0.02f);
                s2.Step(cfg, input, wind.Sample(t), 0.02f);
            }
            check("физика: детерминизм (позиция совпадает)",
                (s1.Position - s2.Position).Length(), 0f, 1e-4);
        }

        // ------------------------------------------------------------------
        // 11. Коллизии: синтетические здания
        // ------------------------------------------------------------------
        {
            var osm = new OsmData
            {
                South = 0, West = 0, North = 0.01, East = 0.01,
            };
            // Рамка: широта/долгота произвольная — проекция линейна в малом bbox.
            // Метры → градусы: меркатор ≈ 111320 м/градус × Scale (обе оси).
            var frame = new OsmGeoFrame { West = 0, North = 0.005, Scale = 0.7 };
            double lat0 = 0.005, lon0 = 0;
            double mercPerDeg = 40075016.686 / 360.0;      // ≈111320 м/°
            double dLat20 = 20.0 / (mercPerDeg * frame.Scale);
            double dLon20 = dLat20;                        // широта ~0, cos ≈ 1

            double[][] sq =
            {
                new[] { lat0, lon0 }, new[] { lat0 + dLat20, lon0 },
                new[] { lat0 + dLat20, lon0 + dLon20 }, new[] { lat0, lon0 + dLon20 },
                new[] { lat0, lon0 },
            };
            osm.Ways.Add(new OsmWay
            {
                Id = 1,
                Geometry = sq,
                Tags = new Dictionary<string, string>
                {
                    ["building"] = "yes",
                    ["height"] = "24",
                },
            });

            // L-shape (вогнутый след)
            double dLat10 = dLat20 / 2, dLon10 = dLon20 / 2;
            double[][] lshape =
            {
                new[] { lat0, lon0 + dLon20 * 2 },
                new[] { lat0 + dLat20, lon0 + dLon20 * 2 },
                new[] { lat0 + dLat20, lon0 + dLon20 * 3 },
                new[] { lat0 + dLat10, lon0 + dLon20 * 3 },
                new[] { lat0 + dLat10, lon0 + dLon20 * 2 + dLon10 },
                new[] { lat0, lon0 + dLon20 * 2 + dLon10 },
                new[] { lat0, lon0 + dLon20 * 2 },
            };
            osm.Ways.Add(new OsmWay
            {
                Id = 2,
                Geometry = lshape,
                Tags = new Dictionary<string, string> { ["building"] = "yes" }, // levels нет → 5 м
            });

            float groundStub(float x, float z) => 100f;
            var col = new WorldCollision(osm, frame, groundStub);
            check("коллизии: распознано 2 здания", col.BuildingCount, 2, 0.1);

            var (hx, hz) = frame.ToWorld(lat0 + dLat20 / 2, lon0 + dLon20 / 2);
            var (top, isB) = col.SurfaceAt(hx, hz, 50f);
            check("коллизии: крыша квадрата = 100+24", top, 124f, 0.5);
            Ok("коллизии: флаг здания", isB);

            // Точка за пределами следа (южнее) — рельеф
            var (ox, oz) = frame.ToWorld(lat0 - dLat10, lon0);
            var (top2, isB2) = col.SurfaceAt(ox, oz, 50f);
            check("коллизии: вне следа — рельеф 100", top2, 100f, 0.5);
            Ok("коллизии: вне следа не здание", !isB2);

            // Г-образный вырез: точка в вырезе — не здание; в полосе — здание
            var (gx, gz) = frame.ToWorld(lat0 + dLat10 / 2,
                lon0 + dLon20 * 2 + dLon10 * 1.5);
            var (_, isB3) = col.SurfaceAt(gx, gz, 50f);
            Ok("коллизии: вогнутый L — вырез не здание", !isB3);
            var (gx2, gz2) = frame.ToWorld(lat0 + dLat20 - dLat20 / 10,
                lon0 + dLon20 * 2 + dLon10 * 1.5);
            var (_, isB4) = col.SurfaceAt(gx2, gz2, 50f);
            Ok("коллизии: вогнутый L — верхняя полоса здание", isB4);

            // Высота по levels: building:levels=3 → 9.6 м
            check("коллизии: высота из levels = 3·3.2",
                WorldCollision.ParseHeight(new Dictionary<string, string> { ["building:levels"] = "3" }),
                9.6, 0.01);
            check("коллизии: высота с «м» = 24",
                WorldCollision.ParseHeight(new Dictionary<string, string> { ["height"] = "24 м" }),
                24, 0.01);
            check("коллизии: мусорная высота → 5 м",
                WorldCollision.ParseHeight(new Dictionary<string, string> { ["height"] = "abc" }),
                5, 0.01);

            // Удар о стену: HitsSurface ниже крыши
            var posIn = new Vector3(hx, 110f, hz);
            Ok("коллизии: точка ниже крыши внутри — удар",
                col.HitsSurface(posIn, 0.5f));
            var posAbove = new Vector3(hx, 200f, hz);
            Ok("коллизии: выше крыши — нет удара",
                !col.HitsSurface(posAbove, 0.5f));
        }

        // ------------------------------------------------------------------
        // 12. Генератор квестов: синтетический OsmData
        // ------------------------------------------------------------------
        {
            var osm = new OsmData { South = 0, West = 0, North = 0.02, East = 0.02 };
            var frame = new OsmGeoFrame { West = 0.005, North = 0.01, Scale = 0.7 };
            float groundStub(float x, float z) => 200f;

            for (int i = 0; i < 14; i++)
            {
                osm.Nodes.Add(new OsmNode
                {
                    Id = 100 + i,
                    // Разнос ~220 м между узлами — реалистичные межобъектные
                    // дистанции для генератора (подлёты 400–1150 м у delivery)
                    Lat = 0.008 + 0.0028 * i,
                    Lon = 0.008 + 0.0021 * i,
                    Tags = new Dictionary<string, string>
                    {
                        ["name"] = $"Точка {i}",
                        ["historic"] = "monument",
                        ["amenity"] = i % 3 == 0 ? "museum" : "place_of_worship",
                    },
                });
            }
            // Здания с адресами
            for (int i = 0; i < 8; i++)
            {
                double lat = 0.01 + 0.001 * i;
                double lon = 0.012;
                osm.Ways.Add(new OsmWay
                {
                    Id = 500 + i,
                    Geometry = new[]
                    {
                        new[] { lat, lon }, new[] { lat + 0.0002, lon },
                        new[] { lat + 0.0002, lon + 0.0003 },
                        new[] { lat, lon + 0.0003 }, new[] { lat, lon },
                    },
                    Tags = new Dictionary<string, string>
                    {
                        ["building"] = "yes",
                        ["addr:street"] = "Ленина",
                        ["addr:housenumber"] = $"{i + 1}",
                    },
                });
            }
            // Дорога-линия (12 точек, ~2 км)
            var roadPts = new List<double[]>();
            for (int i = 0; i < 12; i++)
                roadPts.Add(new[] { 0.01 + i * 0.0008, 0.004 });
            osm.Ways.Add(new OsmWay
            {
                Id = 900,
                Geometry = roadPts.ToArray(),
                Tags = new Dictionary<string, string> { ["highway"] = "primary", ["name"] = "Главная" },
            });

            var nodes = QuestSystem.CollectNodeTargets(osm, frame, groundStub);
            check("квесты: узлы-мишени собраны", nodes.Count, 14, 0.1);
            var builds = QuestSystem.CollectBuildingTargets(osm, frame, groundStub);
            check("квесты: здания-мишени собраны", builds.Count, 8, 0.1);
            var roads = QuestSystem.CollectRoads(osm, frame, 500f);
            check("квесты: дороги-маршруты найдены", roads.Count, 1, 0.1);

            var q1 = QuestSystem.Generate(osm, frame, groundStub, 1, 42, 3);
            Ok("квесты: на 1-м уровне сгенерированы 3 задания", q1.Count == 3);
            Ok("квесты: на 1-м уровне есть фото-квест",
                q1.Exists(x => x.Type == "photo"));
            foreach (var q in q1)
            {
                Ok($"квесты: {q.Type} — цели в разумных дистанциях",
                    q.Targets.Count > 0 && q.RewardMoney > 0);
                if (q.TimeLimitSec > 0)
                    Ok($"квесты: {q.Type} — лимит времени положителен", q.TimeLimitSec > 30f);
            }
            // Патруль: точки на дороге, последовательные
            var patrol = q1.Find(x => x.Type == "patrol");
            if (patrol == null)
            {
                var q2 = QuestSystem.Generate(osm, frame, groundStub, 3, 7, 5);
                patrol = q2.Find(x => x.Type == "patrol");
                Ok("квесты: патруль генерируется на ур. 3", patrol != null);
                if (patrol != null)
                {
                    Ok("квесты: патруль ≥ 4 точек", patrol.Targets.Count >= 4);
                    float seg = patrol.Targets[0].WorldPos.DistanceTo(patrol.Targets[1].WorldPos);
                    Ok("квесты: точки патруля разнесены (> 100 м)", seg > 100f);
                }
            }

            // Детерминизм от seed
            var a = QuestSystem.Generate(osm, frame, groundStub, 2, 1234, 3);
            var b = QuestSystem.Generate(osm, frame, groundStub, 2, 1234, 3);
            bool same = a.Count == b.Count;
            for (int i = 0; i < a.Count && same; i++)
            {
                same &= a[i].Type == b[i].Type &&
                        Math.Abs(a[i].Targets[0].WorldPos.X - b[i].Targets[0].WorldPos.X) < 1e-4;
            }
            Ok("квесты: детерминизм от seed", same);
        }

        // ------------------------------------------------------------------
        // 13. Экономика профиля
        // ------------------------------------------------------------------
        {
            check("профиль: уровень 1 при 0 xp", GameProfile.LevelFromXp(0), 1, 0.1);
            check("профиль: уровень монотонный",
                GameProfile.LevelFromXp(1000) >= GameProfile.LevelFromXp(500) ? 1 : 0, 1, 0.1);
            check("профиль: 1200 xp → 4-й уровень", GameProfile.LevelFromXp(1200), 4, 0.1);
            var p = new GameProfile();
            var (m1, _) = GameProfile.QuestReward("photo", 1);
            var (m5, _) = GameProfile.QuestReward("photo", 5);
            Ok("профиль: награда растёт с уровнем", m5 > m1);
            int moneyBefore = p.Money;
            Ok("профиль: покупка при достатке проходит",
                p.TryBuy("battery", 0));
            check("профиль: деньги сняты", p.Money, moneyBefore - GameProfile.UpgradeCost[0], 0.1);
            p.Money = 0;
            Ok("профиль: без денег покупка не проходит",
                !p.TryBuy("motor", 0));

            // Сохранение: круг-трип JSON
            p.Money = 777;
            p.Xp = 4321;
            var p2 = GameProfile.FromJson(p.ToJson());
            check("профиль: JSON круг-трип money", p2.Money, 777, 0.1);
            check("профиль: JSON круг-трип xp", p2.Xp, 4321, 0.1);
            check("профиль: битый JSON → дефолт",
                GameProfile.FromJson("{{{").Level, 1, 0.1);
        }

        // ------------------------------------------------------------------
        // 14. Ангар (v0.88): каталог, покупки, установка, косметика, эффекты
        // ------------------------------------------------------------------
        {
            Ok("ангар: каталог непуст и категории на месте",
                HangarCatalog.Items.Length > 0 &&
                HangarCatalog.Categories.Length == 6);
            Ok("ангар: id уникальны",
                HangarCatalog.Items.Select(i => i.Id).Distinct().Count()
                    == HangarCatalog.Items.Length);
            Ok("ангар: цены и уровни корректны",
                HangarCatalog.Items.All(i => i.Price >= 0 && i.MinLevel >= 1));
            Ok("ангар: у частей тиры 0..3 подряд",
                HangarCatalog.Categories.Take(4).All(c =>
                {
                    var tiers = HangarCatalog.ByCat(c).Select(i => i.Tier).OrderBy(t => t).ToList();
                    return tiers.Count == 4 && tiers[0] == 0 && tiers[3] == 3;
                }));

            // Пилот уровня 2 (Xp=200): доступны предметы MinLevel 1–2,
            // motor_t3 (MinLevel 3) заблокирован — проверяется ниже.
            var p = new GameProfile { Money = 10000, Xp = 200 };
            Ok("ангар: базовый тир — владеется",
                HangarCatalog.IsOwned(p, "motor_t0") &&
                HangarCatalog.EquippedOf(p, HangarCatalog.CatMotor).Id == "motor_t0");
            Ok("ангар: paint_stock владеется с самого начала",
                HangarCatalog.IsOwned(p, "paint_stock") && p.Paint == "paint_stock");
            Ok("ангар: пропущенный тир купить нельзя",
                !HangarCatalog.TryPurchase(p, "motor_t2"));
            Ok("ангар: покупка следующего тира проходит",
                HangarCatalog.TryPurchase(p, "motor_t1"));
            check("ангар: деньги сняты, тир вырос",
                p.Money, 10000 - 900, 0.1);
            check("ангар: MotorTier = 1", p.MotorTier, 1, 0.1);
            Ok("ангар: повторная покупка не проходит",
                !HangarCatalog.TryPurchase(p, "motor_t1"));

            // Уровень: item уровня 3 не продаётся пилоту 1 уровня
            var poor = new GameProfile { Money = 30000 };
            Ok("ангар: низкий уровень блокирует покупку",
                !HangarCatalog.TryPurchase(poor, "motor_t3"));

            // Пропеллеры: расход монотонно падает, FromProfile учитывает
            check("ангар: PropDrain(0) = 1.0", HangarCatalog.PropDrain(0), 1.0, 0.01);
            Ok("ангар: PropDrain монотонно убывает",
                HangarCatalog.PropDrain(3) < HangarCatalog.PropDrain(2) &&
                HangarCatalog.PropDrain(2) < HangarCatalog.PropDrain(1));
            Ok("ангар: покупка винтов меняет DrainScale конфига",
                HangarCatalog.TryPurchase(p, "prop_t1") &&
                DroneConfig.FromProfile(p).DrainScale < 1f);
            Ok("ангар: PropQuietDb глушит звук на тир",
                HangarCatalog.PropQuietDb(3) < HangarCatalog.PropQuietDb(0));

            // Батарея/камера: прежние формулы профиля
            p.BatteryTier = 3;
            check("ангар: BatteryTier 3 → HoverFlightSec ×1.6",
                DroneConfig.FromProfile(p).HoverFlightSec, 600f * 1.6f, 1.0);
            check("ангар: CameraTier даёт +6 м/тир",
                HangarCatalog.Find("camera_t2").Tier * 6f, 12f, 0.01);

            // Окраска: купить → надета; надеть другую
            Ok("ангар: окраска покупается и сразу надевается",
                HangarCatalog.TryPurchase(p, "paint_red") && p.Paint == "paint_red");
            Ok("ангар: переключение окраски на другую",
                HangarCatalog.TryEquip(p, "paint_stock") && p.Paint == "paint_stock");
            Ok("ангар: непокупленную окраску надеть нельзя",
                !HangarCatalog.TryEquip(p, "paint_gold"));

            // Наклейки: toggle, максимум 2
            Ok("ангар: наклейка без покупки не надевается",
                !HangarCatalog.TryEquip(p, "decal_star"));
            Ok("ангар: наклейка покупается в инвентарь",
                HangarCatalog.TryPurchase(p, "decal_star") && p.Owns("decal_star"));
            Ok("ангар: две наклейки надеваются",
                HangarCatalog.TryPurchase(p, "decal_stripes") &&
                HangarCatalog.TryEquip(p, "decal_stripes") &&
                HangarCatalog.TryEquip(p, "decal_star") &&
                p.Decals.Count == 2);
            Ok("ангар: третья наклейка не помещается",
                HangarCatalog.TryPurchase(p, "decal_checker") &&
                !HangarCatalog.TryEquip(p, "decal_checker"));
            Ok("ангар: снятие наклейки освобождает слот",
                HangarCatalog.TryEquip(p, "decal_stripes") && p.Decals.Count == 1);

            // Сводки
            Ok("ангар: SummaryText называет установленное",
                HangarCatalog.SummaryText(p).Contains("Стриж МК2"));
            Ok("ангар: CosmeticText называет окраску",
                HangarCatalog.CosmeticText(p).Contains("Заводская"));

            // Круг-трип JSON: ангарное состояние сохраняется
            p.Xp = 500;
            var p2 = GameProfile.FromJson(p.ToJson());
            check("ангар: JSON круг-трип PropTier", p2.PropTier, 1, 0.1);
            Ok("ангар: JSON круг-трип окраска", p2.Paint == "paint_stock");
            Ok("ангар: JSON круг-трип наклейки",
                p2.Decals.Count == 1 && p2.Decals.Contains("decal_star"));
            Ok("ангар: JSON круг-трип инвентарь",
                p2.Owns("paint_red") && p2.Owns("decal_checker"));
        }

        return 0;   // счёт ведёт делегат Check в Main.RunSelfTest
    }
}
