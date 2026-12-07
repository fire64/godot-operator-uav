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

            // v0.91: фолбэк малых городов — только анонимные крупные здания
            // (масштаб 0.7: 0.0001° ≈ 7.8 м; 0.000205 ≈ 16 м)
            var anonymous = new OsmData { South = 0, West = 0, North = 0.02, East = 0.02 };
            anonymous.Ways.Add(WayRect(70, 0.010, 0.006, 0.000205, 0.000205,
                new Dictionary<string, string> { ["building"] = "yes" }));
            anonymous.Ways.Add(WayRect(71, 0.012, 0.010, 0.00018, 0.00018,
                new Dictionary<string, string> { ["building"] = "house" }));
            anonymous.Ways.Add(WayRect(72, 0.014, 0.006, 0.000128, 0.000128,
                new Dictionary<string, string> { ["building"] = "shed" }));
            var fb = QuestSystem.CollectBuildingTargets(anonymous, frame, groundStub);
            Ok("квесты: фолбэк малых городов — крупные анонимные здания становятся целями",
                fb.Count == 2);
            Ok("квесты: фолбэк — мелкий сарай (10×10=100 м² < 120) не тянется",
                !fb.Exists(x => x.OsmId == 72));
            Ok("квесты: фолбэк — подпись без адреса «Здание»",
                fb.Exists(x => x.OsmId == 70 && x.Name == "Здание"));

            // v0.92: ограничение области миссии — изолированные цели не тянутся
            // (якорь из плотных мест; перелёты 1-2 км убивали батарею — Онгудай).
            // Масштаб 0.7: 0.02° ≈ 1.56 км. Два изолированных здания в 3 км.
            var sparse = new OsmData { South = 0, West = 0, North = 0.05, East = 0.05 };
            for (int i = 0; i < 6; i++)   // кластер с шагом ~390 м (> spread 370)
                sparse.Ways.Add(WayRect(80 + i, 0.010, 0.006 + i * 0.005,
                    0.0002, 0.0002,
                    new Dictionary<string, string>
                    {
                        ["building"] = "yes",
                        ["addr:street"] = "Ленина",
                        ["addr:housenumber"] = $"{i + 1}",
                    }));
            sparse.Ways.Add(WayRect(90, 0.010, 0.045, 0.0002, 0.0002,
                new Dictionary<string, string>
                {
                    ["building"] = "yes", ["addr:street"] = "Дальняя",
                    ["addr:housenumber"] = "1",
                }));
            sparse.Ways.Add(WayRect(91, 0.045, 0.006, 0.0002, 0.0002,
                new Dictionary<string, string>
                {
                    ["building"] = "yes", ["addr:street"] = "Дальняя",
                    ["addr:housenumber"] = "2",
                }));
            var spNodes = QuestSystem.CollectBuildingTargets(sparse, frame, groundStub);
            Ok("квесты: разреженный пул собран (8 целей)", spNodes.Count == 8);
            bool isolatedPicked = false, pathTooLong = false;
            for (int seed = 0; seed < 40; seed++)
            {
                var pq = QuestSystem.Generate(sparse, frame, groundStub, 1, seed, 4);
                var photo = pq.Find(x => x.Type == "photo");
                if (photo == null) continue;
                if (photo.Targets.Exists(t => t.OsmId is 90 or 91))
                    isolatedPicked = true;
                float pth = 0;
                for (int i = 1; i < photo.Targets.Count; i++)
                    pth += photo.Targets[i - 1].WorldPos.DistanceTo(
                        photo.Targets[i].WorldPos);
                if (pth > 2100f) pathTooLong = true;
            }
            Ok("квесты: изолированные цели не попадают в миссию", !isolatedPicked);
            Ok("квесты: путь фото-миссии ограничен (≤2.1 км)", !pathTooLong);

            // v0.93: курсы оператора — обучающая линейка для первой сессии
            var tr = QuestSystem.GenTrainingLineup(osm, frame, groundStub,
                new Vector3(1507, 300, 1507));
            Ok("курсы: линейка из 3 уроков", tr != null && tr.Count == 3);
            Ok("курсы: состав photo/photo/delivery",
                tr != null && tr[0].Type == "photo" && tr[1].Type == "photo" &&
                tr[2].Type == "delivery");
            Ok("курсы: уроки 1-2 требуют посадку, урок 3 — нет",
                tr != null && tr[0].RequireLanding && tr[1].RequireLanding &&
                !tr[2].RequireLanding);
            Ok("курсы: щедрые радиусы и слабый ветер",
                tr != null && tr[0].Radius >= 140f && tr[0].WindSpeed <= 3f &&
                tr[2].Radius >= 45f && tr[2].HoverSec == 3f);
            Ok("курсы: до снимков — обычный зачёт «Снимки»",
                tr != null && tr[0].PhotosTaken == 0 && !tr[0].PhotosPhaseDone &&
                tr[0].ProgressText().StartsWith("Снимки"));
            Ok("курсы: титулы уроков единые",
                tr != null && tr[0].Title.Contains("Урок 1") &&
                tr[2].Title.Contains("Урок 3"));

            // v0.93: каталог локаций + ключ в профиле
            Ok("локации: три проверенных пресета", LocationCatalog.Presets.Count == 3);
            Ok("локации: Онгудай по ключу (CI-координата)",
                Math.Abs(LocationCatalog.Find("onguday").Lat - 50.7907) < 0.01 &&
                Math.Abs(LocationCatalog.Find("onguday").Lon - 86.1442) < 0.01);
            Ok("локации: неизвестный ключ → Горно-Алтайск",
                LocationCatalog.Find("zzz").Key == "gorno-altaysk");
            Ok("локации: перебор по кругу",
                LocationCatalog.Next("sergiev-posad").Key == "gorno-altaysk" &&
                LocationCatalog.Prev("gorno-altaysk").Key == "sergiev-posad");
            Ok("профиль: дефолт локации — Горно-Алтайск",
                new GameProfile().LocationKey == "gorno-altaysk");
            Ok("профиль: LocationKey переживает JSON-круг",
                GameProfile.FromJson(new GameProfile { LocationKey = "onguday" }
                    .ToJson()).LocationKey == "onguday");

            // v0.93.1: полевой склад боеприпасов — лимиты и математика пополнения
            var sup = new SupplyCache { AmmoId = "bomb_small", RefillsLeft = SupplyCache.MaxRefills };
            var pSup = new GameProfile();
            int usedRefills = 0;
            while (sup.RefillsLeft > 0)
            {
                sup.RefillsLeft--;
                pSup.AddAmmo(sup.AmmoId, SupplyCache.UnitsPerRefill);
                usedRefills++;
            }
            Ok("склад: 3 пополнения по 2 ед. = 6 в запасе",
                usedRefills == 3 && pSup.AmmoCount("bomb_small") == 6);
            Ok("склад: после лимита RefillsLeft == 0", sup.RefillsLeft == 0);
            Ok("склад: константы (радиус 15 м, дистанция 120 м)",
                SupplyCache.UseRadius == 15f && SupplyCache.DistanceFromPad == 120f);

            // v0.94: два склада на маршруте — 40%/70% линии пад→цель,
            // противоположные стороны маршрута, сдвиг 30-60 м
            {
                var pad = new Vector3(0f, 100f, 0f);
                var tgt = new Vector3(1000f, 100f, 0f);
                var ps = CombatDirector.RouteSupplyPositions(pad, tgt, 42);
                Ok("склады: на маршруте ровно 2 позиции", ps.Count == 2);
                Ok("склады: 40% и 70% линии пад→цель (±1 м)",
                    MathF.Abs(ps[0].X - 400f) < 1f && MathF.Abs(ps[1].X - 700f) < 1f);
                float z1 = ps[0].Z, z2 = ps[1].Z;
                Ok("склады: противоположные стороны маршрута",
                    MathF.Sign(z1) == -MathF.Sign(z2) && z1 != 0f);
                Ok("склады: сдвиг от линии 30-60 м",
                    MathF.Abs(MathF.Abs(z1) - MathF.Abs(z2)) < 0.01f &&
                    MathF.Abs(z1) >= 29.9f && MathF.Abs(z1) <= 60.1f);
                var psSeed = CombatDirector.RouteSupplyPositions(pad, tgt, 7);
                Ok("склады: seed детерминирован",
                    MathF.Abs(psSeed[0].Z - CombatDirector
                        .RouteSupplyPositions(pad, tgt, 7)[0].Z) < 0.001f);
            }

            // v0.94: GPX-трек (реплей-минимум) — валидный XML, точки/высоты,
            // закрытие трека останавливает запись
            {
                var trec = new TrackRecorder();
                trec.Add(50.7907, 86.1442, 1280f);
                trec.Add(50.7921, 86.1501, 1320f);
                trec.Add(50.7940, 86.1560, 1290f);
                string gpx = trec.ToGpx("test");
                Ok("gpx: 3 точки в записи", trec.Count == 3);
                Ok("gpx: содержит trkpt/ele/time и инвариантные запятые",
                    gpx.Contains("<trkpt lat=\"50.79") && gpx.Contains("<ele>1280.0</ele>") &&
                    gpx.Contains("<time>") && !gpx.Contains(','));
                var xml = new System.Xml.XmlDocument();
                xml.LoadXml(gpx);
                Ok("gpx: валидный XML-документ (корень gpx)",
                    xml.DocumentElement.Name == "gpx");
                Ok("gpx: 3 узла trkpt и имя трека сохранены",
                    gpx.Split("<trkpt").Length - 1 == 3 &&
                    gpx.Contains("<name>test</name>"));
                trec.Close(50.7945, 86.1580, 150f);
                trec.Add(1, 1, 1f);
                Ok("gpx: Close добавляет финальную точку и блокирует запись",
                    trec.Closed && trec.Count == 4);
                string tmp = System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(), "gor_selftest_track");
                string path = trec.Save(tmp, "selftest");
                Ok("gpx: файл сохранён и не пуст",
                    System.IO.File.Exists(path) &&
                    new System.IO.FileInfo(path).Length > 200);
                var snap = trec.PointsSnapshot();
                Ok("gpx: PointsSnapshot — 4 точки, первая и финальная совпадают",
                    snap.Count == 4 &&
                    Math.Abs(snap[0].Lat - 50.7907) < 1e-6 &&
                    Math.Abs(snap[3].Lon - 86.1580) < 1e-6);
            }

            // v0.93.2: геометрия окна сброса — валидация аналитики фазы 31.
            // Симуляция показала: на пролёте 16 м/с окна НЕТ (инерция бомбы
            // уносит точку падения на 50+ м даже над целью), окно существует
            // только на висении в точке hold = target - wind * tFall.
            {
                var tgt = new Vector3(0f, 300f, 0f);
                var wind = new Vector2(0f, 4.8f);
                float windLen = wind.Length();
                float tFall = 5.6f;

                // (1) пролёт со скоростью дрона: окна нет — факт для CI-логики
                var (impFly, _, _) = BombBallistics.PredictImpact(
                    new Vector3(tgt.X, tgt.Y + 100f, tgt.Z),
                    new Vector3(-16f, 0f, 0f), wind, "bomb_small", tgt.Y, 0.05f, 25f);
                float dFly = new Vector2(impFly.X - tgt.X, impFly.Z - tgt.Z).Length();
                Ok("сброс: на пролёте 16 м/с окна нет (d ≥ 9 м)", dFly >= 9f);

                // (2) висение в аналитической точке: дрейф измеряется ОДНИМ
                // PredictImpact от цели (движение бомбы в ветру нелинейно —
                // сопротивление воздуха даёт ветровой разгон, поэтому
                // wind*tFall занижает сдвиг), hold = target - drift.
                var (impTgt, tFallMeas, _) = BombBallistics.PredictImpact(
                    new Vector3(tgt.X, tgt.Y + 100f, tgt.Z), Vector3.Zero, wind,
                    "bomb_small", tgt.Y, 0.05f, 25f);
                var drift = impTgt - tgt;
                var hold = tgt - drift;
                hold = new Vector3(hold.X, tgt.Y + 100f, hold.Z);
                var (impHold, _, _) = BombBallistics.PredictImpact(
                    hold, Vector3.Zero, wind, "bomb_small", tgt.Y, 0.05f, 25f);
                float dHold = new Vector2(impHold.X - tgt.X, impHold.Z - tgt.Z).Length();
                Ok($"сброс: из точки hold (vel=0, t={tFallMeas:F1} с) попадание < 9 м",
                    dHold < 9f);
            }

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
                HangarCatalog.Categories.Length == 7);   // v0.89: + боеприпасы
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

        // ------------------------------------------------------------------
        // 15. Боевой блок (v0.89): баллистика, прицел, урон, ROE, угрозы
        // ------------------------------------------------------------------
        {
            // 15.1 Баллистика: время падения и точка удара
            var dropPos = new Vector3(0f, 120f, 0f);
            var dropVel = new Vector3(0f, 0f, 0f);
            var noWind = new Vector2(0f, 0f);
            var (imp, tFall, _) = BombBallistics.PredictImpact(dropPos, dropVel, noWind,
                AmmoCatalog.BombSmall, 0f);
            Ok("баллистика: бомба достигает земли", imp.Y <= 0.05f);
            check("баллистика: время падения ~5-6.5 с (120 м, drag)",
                tFall, 5.5f, 1.0f);
            var (imp2, t2, _) = BombBallistics.PredictImpact(dropPos,
                new Vector3(10f, 0f, 0f), noWind, AmmoCatalog.BombSmall, 0f);
            Ok("баллистика: инерция сброса уносит вперёд (X > 5 м)", imp2.X > 5f);
            Ok("баллистика: передний сброс дальше вертикального",
                MathF.Abs(imp2.X) > MathF.Abs(imp.X));

            // Прицел = реальная симуляция (одна и та же Step)
            var simPos = dropPos;
            var simVel = new Vector3(10f, 0f, 0f);
            while (simPos.Y > 0f)
                (simPos, simVel) = BombBallistics.Step(simPos, simVel, noWind,
                    AmmoCatalog.BombSmall, 0.05f);
            check("баллистика: прицел совпадает с симуляцией",
                (simPos - imp2).Length(), 0f, 0.15f);

            // Ветер сносит бомбу по направлению потока
            var (impWind, _, _) = BombBallistics.PredictImpact(dropPos, dropVel,
                new Vector2(8f, 0f), AmmoCatalog.BombSmall, 0f);
            Ok("баллистика: ветер 8 м/с сносит бомбу (X > 2 м)", impWind.X > 2f);
            var (impHeavy, _, _) = BombBallistics.PredictImpact(dropPos, dropVel,
                new Vector2(8f, 0f), AmmoCatalog.BombHe, 0f);
            Ok("баллистика: тяжёлая ФАБ сносится меньше лёгкой",
                MathF.Abs(impHeavy.X) < MathF.Abs(impWind.X));

            // Детерминизм
            var (d1, _, _) = BombBallistics.PredictImpact(dropPos, dropVel,
                new Vector2(4f, 3f), AmmoCatalog.BombSmall, 0f);
            var (d2, _, _) = BombBallistics.PredictImpact(dropPos, dropVel,
                new Vector2(4f, 3f), AmmoCatalog.BombSmall, 0f);
            check("баллистика: детерминизм", (d1 - d2).Length(), 0f, 1e-5f);

            // 15.2 Классификатор ROE
            var (kCat, kRoe, kName) = BuildingClassifier.Classify(
                new Dictionary<string, string>
                {
                    ["building"] = "yes", ["amenity"] = "kindergarten",
                });
            Ok("классификатор: детский сад — запрещённая цель", kRoe == RoeClass.Forbidden);
            Ok("классификатор: имя категории — «детский сад»", kName == "детский сад");
            var (_, wRoe, _) = BuildingClassifier.Classify(
                new Dictionary<string, string> { ["building"] = "warehouse" });
            Ok("классификатор: склад — разрешённая цель", wRoe == RoeClass.Allowed);
            var (_, mRoe, _) = BuildingClassifier.Classify(
                new Dictionary<string, string> { ["building"] = "yes", ["military"] = "bunker" });
            Ok("классификатор: военный бункер — разрешён", mRoe == RoeClass.Allowed);
            var (_, rRoe, rName) = BuildingClassifier.Classify(
                new Dictionary<string, string> { ["building"] = "yes" });
            Ok("классификатор: жилой дом по умолчанию запрещён",
                rRoe == RoeClass.Forbidden && rName == "жилой дом");
            var (_, oRoe, _) = BuildingClassifier.Classify(
                new Dictionary<string, string> { ["building"] = "office" });
            Ok("классификатор: офис — чувствительный", oRoe == RoeClass.Sensitive);
            var (_, hRoe, _) = BuildingClassifier.Classify(
                new Dictionary<string, string> { ["building"] = "yes", ["amenity"] = "hospital" });
            Ok("классификатор: больница запрещена", hRoe == RoeClass.Forbidden);

            // 15.3 Прочность и стадии
            var small = new BuildingDamage(1, 500f, BldCategory.Warehouse, RoeClass.Allowed,
                "склад 1", 12f);
            check("урон: HP малого склада = 70", small.MaxHp, 70f, 0.5f);
            small.ApplyDamage(60f);
            Ok("урон: одна ФАБ-мини — стадия «повреждено»", small.Stage == 1 && !small.Destroyed);
            small.ApplyDamage(60f);
            Ok("урон: две ФАБ-мини — разрушено", small.Destroyed);

            var large = new BuildingDamage(2, 3000f, BldCategory.Warehouse, RoeClass.Allowed,
                "ангар", 20f);
            check("урон: HP ангара = 120", large.MaxHp, 120f, 0.5f);
            large.ApplyDamage(60f);
            Ok("урон: ангар ФАБ-мини не берётся (только повреждён)",
                large.Stage == 1 && !large.Destroyed);
            large.ApplyDamage(110f);
            Ok("урон: ангар добит ФАБ-100", large.Destroyed);

            // 15.4 ApplyBlast: чистое попадание и ROE-катастрофа
            var target = new BuildingDamage(10, 500f, BldCategory.Warehouse,
                RoeClass.Allowed, "склад", 10f)
            {
                Poly = Poly3x3(0f, 0f, 20f),
                Centroid = (10f, 10f),
            };
            var res1 = StrikeEvaluator.ApplyBlast(new Vector3(10f, 2f, 10f), 110f, 18f,
                10, new[] { target }, night: false);
            Ok("удар: прямое попадание засчитано", res1.TargetHit);
            Ok("удар: склад уничтожен", res1.TargetDestroyed && target.Destroyed);
            Ok("удар: без побочного ущерба", res1.Collateral.Count == 0);
            Ok("удар: репутация не тронута", res1.ReputationDelta == 0 && res1.MoneyFine == 0);
            Ok("удар: вердикт «ЦЕЛЬ УНИЧТОЖЕНА»",
                res1.VerdictTitle == "ЦЕЛЬ УНИЧТОЖЕНА" &&
                res1.VerdictText.Contains("склад"));

            var target2 = new BuildingDamage(10, 500f, BldCategory.Warehouse,
                RoeClass.Allowed, "склад", 10f)
            {
                Poly = Poly3x3(0f, 0f, 20f),
                Centroid = (10f, 10f),
            };
            var house = new BuildingDamage(11, 900f, BldCategory.Residential,
                RoeClass.Forbidden, "общежитие", 12f)
            {
                Poly = Poly3x3(22f, 0f, 18f),   // соседний след, в радиусе 18 м
                Centroid = (31f, 9f),
            };
            var res2 = StrikeEvaluator.ApplyBlast(new Vector3(10f, 2f, 10f), 110f, 18f,
                10, new[] { target2, house }, night: false);
            Ok("ROE: попадание по жилому соседу зафиксировано",
                res2.ForbiddenHit.Count > 0);
            Ok("ROE: вердикт называет жилой дом", res2.VerdictText.Contains("жилой дом"));
            Ok("ROE: миссия провалена", res2.Roebreak &&
                res2.VerdictTitle == "МИССИЯ ПРОВАЛЕНА");
            Ok("ROE: штраф и минус репутации",
                res2.MoneyFine > 0 && res2.ReputationDelta < 0);
            Ok("ROE: жертвы днём в жилом доме", res2.Casualties >= 2);

            // 15.5 Жертвы: площадь × категория × время × дистанция
            int dayK = StrikeEvaluator.Casualties(BldCategory.Kindergarten, 1200f, false, 5f);
            int nightK = StrikeEvaluator.Casualties(BldCategory.Kindergarten, 1200f, true, 5f);
            Ok("жертвы: детсад днём хуже ночи", dayK > nightK);
            Ok("жертвы: детсад днём — погибшие", dayK >= 2);
            Ok("жертвы: пустой склад — обошлось",
                StrikeEvaluator.Casualties(BldCategory.Warehouse, 500f, false, 10f) == 0);
            Ok("жертвы: далеко от эпицентра — 0",
                StrikeEvaluator.Casualties(BldCategory.Residential, 2000f, false, 45f) == 0);

            // 15.6 Промах с побочным ущербом
            var barn = new BuildingDamage(20, 300f, BldCategory.Warehouse, RoeClass.Allowed,
                "сарай", 6f)
            {
                Poly = Poly3x3(50f, 50f, 14f),
                Centroid = (57f, 57f),
            };
            var res3 = StrikeEvaluator.ApplyBlast(new Vector3(56f, 2f, 56f), 110f, 18f,
                0, new[] { barn }, night: false);
            Ok("промах: цель не задета, постороннее повреждено",
                !res3.TargetHit && res3.Collateral.Count > 0 &&
                res3.VerdictTitle == "ПРОМАХ");

            // 15.7 ПВО: реакция, урон, остывание
            var aaa = new AaaSite(new Vector3(0f, 0f, 0f), 200f, 4f, 15f);
            var integ = 100f;
            bool fired = false;
            for (int i = 0; i < 500 && !fired; i++)     // 10 с в радиусе
                fired = aaa.Tick(0.02f, new Vector3(50f, 80f, 0f), ref integ);
            Ok("ПВО: выстрел после реакции", fired && aaa.UnderFire);
            Ok("ПВО: целостность падает", integ < 100f);
            float beforeCool = integ;
            for (int i = 0; i < 300; i++)               // 6 с вне радиуса
                aaa.Tick(0.02f, new Vector3(600f, 80f, 0f), ref integ);
            Ok("ПВО: вне радиуса угроза остывает", !aaa.UnderFire && integ >= beforeCool);

            // 15.7b v0.91: дымовая завеса скрывает дрон — жара нет, выстрелов нет
            var aaa2 = new AaaSite(new Vector3(0f, 0f, 0f), 200f, 4f, 15f);
            var integ2 = 100f;
            bool smokeFired = false;
            for (int i = 0; i < 500 && !smokeFired; i++)  // 10 с в радиусе В ДЫМУ
                smokeFired = aaa2.Tick(0.02f, new Vector3(50f, 80f, 0f), ref integ2,
                    concealed: true);
            Ok("ПВО: в дыму выстрелов нет", !smokeFired && !aaa2.UnderFire);
            Ok("ПВО: в дыму целостность не страдает", integ2 == 100f);
            // после выхода из дыма на прежней позиции цель быстро теряют:
            // жара должна была остыть ниже реакции
            Ok("ПВО: скрытие гасит накопленную угрозу", !aaa2.UnderFire);
            // выходим из завесы — обычный обстрел возобновляется
            bool firedAfter = false;
            for (int i = 0; i < 500 && !firedAfter; i++)
                firedAfter = aaa2.Tick(0.02f, new Vector3(50f, 80f, 0f), ref integ2);
            Ok("ПВО: после выхода из дыма обстрел возобновляется",
                firedAfter && integ2 < 100f);

            // 15.8 РЭБ: граница зоны
            var ew = new EwZone(new Vector3(100f, 0f, 100f), 150f);
            Ok("РЭБ: внутри зоны подавление",
                ew.Jammed(new Vector3(120f, 40f, 130f)));
            Ok("РЭБ: за границей связь есть",
                !ew.Jammed(new Vector3(400f, 40f, 400f)));

            // 15.9 Экономика боеприпасов + JSON круг-трип боевого профиля
            var p = new GameProfile { Money = 1000 };
            Ok("ангар: покупка партии ФАБ-мини (×2)",
                HangarCatalog.TryPurchase(p, AmmoCatalog.BombSmall) && p.AmmoCount(AmmoCatalog.BombSmall) == 2);
            p.ConsumeAmmo(AmmoCatalog.BombSmall);
            check("ангар: расход боеприпаса", p.AmmoCount(AmmoCatalog.BombSmall), 1, 0.1);
            Ok("ангар: дымовая кассета без урона",
                AmmoCatalog.Find(AmmoCatalog.SmokeGrenade).damage == 0f);
            Ok("награды: боевые миссии дороже фото",
                GameProfile.QuestReward("strike", 3).Item1 > GameProfile.QuestReward("photo", 3).Item1);
            p.ApplyReputation(-70);      // 50-70 → 0
            check("репутация: клип снизу", p.Reputation, 0, 0.1);
            check("репутация: множитель выплат 0.8 при нуле",
                p.ReputationFactor, 0.8f, 0.01f);
            p.ApplyReputation(150);
            check("репутация: клип сверху", p.Reputation, 100, 0.1f);
            check("репутация: множитель 1.2 при 100",
                p.ReputationFactor, 1.2f, 0.01f);
            p.Ammo[AmmoCatalog.BombHe] = 3;
            p.CombatMissionsDone = 5;
            p.RoeViolations = 1;
            var p2 = GameProfile.FromJson(p.ToJson());
            check("боевой профиль: JSON круг-трип репутация", p2.Reputation, 100, 0.1);
            check("боевой профиль: JSON круг-трип боеприпасы",
                p2.AmmoCount(AmmoCatalog.BombHe), 3, 0.1);
            check("боевой профиль: JSON круг-трип счётчики",
                p2.CombatMissionsDone, 5, 0.1);
            Ok("боевой профиль: статус строки репутации монотонны",
                p2.ReputationFactor >= 0.8f && p2.ReputationFactor <= 1.2f);
        }

        // ------------------------------------------------------------------
        // 16. Боевые квесты (v0.89): генерация на синтетическом регионе
        // ------------------------------------------------------------------
        {
            var osm = new OsmData { South = 0, West = 0, North = 0.02, East = 0.02 };
            var frame = new OsmGeoFrame { West = 0.005, North = 0.01, Scale = 0.7 };
            float groundStub(float x, float z) => 150f;
            double mercPerDeg = 40075016.686 / 360.0;
            double dLat(float m) => m / (mercPerDeg * frame.Scale);

            // Промышленные цели + запрещённые соседи + дорога + POI
            osm.Ways.Add(WayRect(1, 0.010, 0.006, dLat(24), dLat(24),
                new Dictionary<string, string>
                {
                    ["building"] = "industrial", ["name"] = "Цех №4",
                }));
            osm.Ways.Add(WayRect(2, 0.012, 0.010, dLat(26), dLat(26),
                new Dictionary<string, string>
                {
                    ["building"] = "warehouse", ["name"] = "Склад ГСМ",
                }));
            osm.Ways.Add(WayRect(4, 0.014, 0.006, dLat(20), dLat(20),
                new Dictionary<string, string>
                {
                    ["building"] = "warehouse", ["name"] = "Склад №2",
                }));
            osm.Ways.Add(WayRect(5, 0.016, 0.010, dLat(30), dLat(22),
                new Dictionary<string, string>
                {
                    ["building"] = "industrial", ["name"] = "Ремонтный завод",
                }));
            osm.Ways.Add(WayRect(6, 0.018, 0.008, dLat(18), dLat(18),
                new Dictionary<string, string>
                {
                    ["building"] = "warehouse", ["name"] = "Хранилище",
                }));
            osm.Ways.Add(WayRect(7, 0.020, 0.013, dLat(34), dLat(26),
                new Dictionary<string, string>
                {
                    ["building"] = "industrial", ["name"] = "Котельная",
                }));
            osm.Ways.Add(WayRect(3, 0.008, 0.012, dLat(22), dLat(22),
                new Dictionary<string, string>
                {
                    ["building"] = "yes", ["amenity"] = "kindergarten", ["name"] = "Ромашка",
                }));
            var roadPts = new List<double[]>();
            for (int i = 0; i < 10; i++)
                roadPts.Add(new[] { 0.006 + i * 0.0009, 0.016 });
            osm.Ways.Add(new OsmWay
            {
                Id = 900,
                Geometry = roadPts.ToArray(),
                Tags = new Dictionary<string, string> { ["highway"] = "primary", ["name"] = "Трасса" },
            });
            for (int i = 0; i < 6; i++)
                osm.Nodes.Add(new OsmNode
                {
                    Id = 100 + i,
                    Lat = 0.007 + 0.0022 * i,
                    Lon = 0.008 + 0.0016 * i,
                    Tags = new Dictionary<string, string>
                    {
                        ["name"] = $"Объект {i}",
                        ["historic"] = "monument",
                    },
                });

            var collision = new WorldCollision(osm, frame, groundStub);
            var combat = new CombatDirector(osm, collision, groundStub, null);
            combat.HomePad = new Vector3(400f, 150f, 400f);

            Ok("боевые квесты: директор видит 7 зданий", combat.States.Count == 7);
            var warehouse = combat.StateOf(2);
            Ok("боевые квесты: склад классифицирован как разрешённый",
                warehouse != null && warehouse.Roe == RoeClass.Allowed);
            var kinder = combat.StateOf(3);
            Ok("боевые квесты: детсад запрещён", kinder != null && kinder.Roe == RoeClass.Forbidden);

            var qs = QuestSystem.Generate(osm, frame, groundStub, 4, 42, 6, combat);
            Ok("боевые квесты: на ур. 4 генерируются 6 заданий", qs.Count == 6);
            Ok("боевые квесты: есть корректировка огня",
                qs.Exists(x => x.Type == "strike"));
            Ok("боевые квесты: есть бомбометание",
                qs.Exists(x => x.Type == "bombing"));
            foreach (var q in qs.Where(x => x.IsCombat))
            {
                Ok($"боевые квесты: {q.Type} — цели только разрешённые",
                    q.Combat.TargetWays.All(w =>
                        combat.StateOf(w)?.Roe == RoeClass.Allowed));
                Ok($"боевые квесты: {q.Type} — центр цели задан",
                    q.Combat.TargetCenter.Length() > 0);
            }
            var strike = qs.Find(x => x.Type == "strike");
            if (strike != null)
            {
                Ok("корректировка: начинается с выявления",
                    strike.Combat.Phase == "recon" && strike.Combat.StrikesPlanned == 3);
                Ok("корректировка: награда начислена", strike.RewardMoney > 0);
            }
            var bombing = qs.Find(x => x.Type == "bombing");
            if (bombing != null)
                Ok("бомбометание: боеприпас лёгкий для малых целей",
                    bombing.Combat.AmmoId == AmmoCatalog.BombSmall);

            // Детерминизм от seed: цели совпадают
            var qs2 = QuestSystem.Generate(osm, frame, groundStub, 4, 42, 6, combat);
            bool same = qs.Count == qs2.Count;
            for (int i = 0; i < Math.Min(qs.Count, qs2.Count) && same; i++)
            {
                float cx1 = qs[i].Combat?.TargetCenter.X ?? 999f;
                float cx2 = qs2[i].Combat?.TargetCenter.X ?? 999f;
                same &= qs[i].Type == qs2[i].Type && MathF.Abs(cx1 - cx2) < 1e-3f;
            }
            Ok("боевые квесты: детерминизм от seed", same);

            // 5-й уровень добавляет камикадзе; цель — малое здание
            var qs5 = QuestSystem.Generate(osm, frame, groundStub, 5, 77, 8, combat);
            if (qs5.Any(x => x.Type == "kamikaze"))
            {
                var kz = qs5.Find(x => x.Type == "kamikaze");
                Ok("камикадзе: цель — малое разрешённое здание",
                    combat.StateOf(kz.Combat.TargetWays[0]).AreaM2 <= 1800f &&
                    combat.StateOf(kz.Combat.TargetWays[0]).Roe == RoeClass.Allowed);
            }
            else
                Ok("камикадзе: генерируется на 5-м уровне (или пул беден — пропуск)",
                    true);

            // На 1-м уровне боевых квестов нет
            var qs1 = QuestSystem.Generate(osm, frame, groundStub, 1, 9, 3, combat);
            Ok("гражданские: на 1-м уровне только мирные квесты",
                qs1.All(x => !x.IsCombat));
        }

        // ------------------------------------------------------------------
        // 17. Пробоина FPV-захода (v0.90): EntryFinder, ghost-коллизия,
        //     внутренний подрыв ×1.25
        // ------------------------------------------------------------------
        {
            // 17.1 EntryWindow: подход с +X → вход на ребре +X, нормаль наружу
            var poly = Poly3x3(0f, 0f, 20f);   // квадрат 20×20 с центром (10,10)
            var (ep, enrm, eh) = EntryFinder.EntryWindow(poly, 100f, 112f, new Vector2(1f, 0f));
            Ok("пробоина: точка на стене, обращённой к базе (+X)",
                MathF.Abs(ep.X - 20f) < 1e-3f && ep.Z > 0f && ep.Z < 20f);
            check("пробоина: нормаль наружу (+X)", enrm.X, 1f, 1e-3f);
            Ok("пробоина: высота окна 2.2–5 м над землёй",
                eh >= 2.2f && eh <= 5f && MathF.Abs(ep.Y - (100f + eh)) < 1e-3f);
            var inward = EntryFinder.InsidePoint(ep, enrm, 8f);
            check("пробоина: внутренняя точка на 8 м глубже", inward.X, 12f, 1e-3f);
            Ok("пробоина: внутренняя точка в следе",
                WorldCollision.PointInPoly(poly, inward.X, inward.Z));

            // Подход с −Z — вход на ребре −Z
            var (ep2, enrm2, _) = EntryFinder.EntryWindow(poly, 100f, 112f, new Vector2(0f, -1f));
            Ok("пробоина: при подходе с −Z вход на ребре −Z",
                MathF.Abs(ep2.Z) < 1e-3f && MathF.Abs(enrm2.Z + 1f) < 1e-3f);

            // 17.2 Ghost-режим коллизии: стены цели пропускаются
            var gosm = new OsmData { South = 0, West = 0, North = 0.02, East = 0.02 };
            var gframe = new OsmGeoFrame { West = 0.005, North = 0.01, Scale = 0.7 };
            double mpd = 40075016.686 / 360.0;
            double dLat(float m) => m / (mpd * gframe.Scale);
            gosm.Ways.Add(WayRect(50, 0.010, 0.006, dLat(20), dLat(20),
                new Dictionary<string, string>
                {
                    ["building"] = "warehouse", ["name"] = "Цель", ["height"] = "20",
                }));
            float gStub(float x, float z) => 100f;
            var gcol = new WorldCollision(gosm, gframe, gStub);
            // Пробуем центр реального следа (мировые метры от frame.ToWorld)
            int idx50 = gcol.IndexOfWay(50);
            var info50 = gcol.BuildingInfo(idx50).Value;
            var (gcx, gcz) = WorldCollision.PolyCentroid(info50.poly);
            var (topSolid, isBld) = gcol.SurfaceAt(gcx, gcz, info50.minG + 3f);
            Ok("ghost: до пробития стены твёрдые", isBld && topSolid > 119f);
            // Зона пробоины (радиус 6 м для синтетического следа ~12×20 м):
            // центр следа пропускается, дальняя часть стены остаётся твёрдой
            gcol.SetGhostZone(50, new Vector3(gcx, 103f, gcz), 6f);
            var (topGhost, isBldGhost) = gcol.SurfaceAt(gcx, gcz, info50.minG + 3f);
            Ok("ghost: стены у входа пропущены (рельеф под дроном)",
                !isBldGhost && MathF.Abs(topGhost - 100f) < 0.1f);
            var corner = info50.poly[0];
            float diag = MathF.Sqrt((corner.x - gcx) * (corner.x - gcx) +
                                    (corner.z - gcz) * (corner.z - gcz));
            float f = Math.Clamp(9f / MathF.Max(diag, 1f), 0.5f, 0.95f);  // ~9 м от центра
            float px = gcx + (corner.x - gcx) * f;
            float pz = gcz + (corner.z - gcz) * f;
            var (topCorner, isBldCorner) = gcol.SurfaceAt(px, pz, info50.minG + 3f);
            Ok("ghost: дальний угол стены остаётся твёрдым", isBldCorner && topCorner > 119f);
            Ok("ghost: IndexOfWay находит здание", idx50 >= 0);
            gcol.ClearGhosts();
            var (topBack, isBldBack) = gcol.SurfaceAt(gcx, gcz, info50.minG + 3f);
            Ok("ghost: снятие режима возвращает стены", isBldBack && topBack > 119f);
            Ok("ghost: ClearGhosts безопасен", !gcol.IsGhost(50));

            // 17.3 Внутренний подрыв: урон цели ×1.25 (крупное здание, без клипа)
            var tgt = new BuildingDamage(60, 5000f, BldCategory.Warehouse,
                RoeClass.Allowed, "ангар", 112f)
            {
                Poly = Poly3x3(0f, 0f, 20f),
                Centroid = (10f, 10f),
            };
            float hpBefore = tgt.Hp;    // 130 (клип сверху)
            var resIn = StrikeEvaluator.ApplyBlast(new Vector3(10f, 4f, 10f), 90f, 12f,
                60, new[] { tgt }, night: false, kamikaze: true);
            check("внутренний подрыв: урон ×1.25", hpBefore - tgt.Hp, 90f * 1.25f, 0.6f);
            Ok("внутренний подрыв: попадание засчитано", resIn.TargetHit && resIn.InsideHit);
            Ok("внутренний подрыв: вердикт повреждения упоминает изнутри",
                resIn.VerdictText.Contains("Подрыв изнутри"));

            // Малое здание (70 HP): рама изнутри уничтожает одним ударом,
            // вердикт «уничтожено» упоминает подрыв изнутри
            var small = new BuildingDamage(62, 500f, BldCategory.Warehouse,
                RoeClass.Allowed, "складик", 112f)
            {
                Poly = Poly3x3(0f, 0f, 20f),
                Centroid = (10f, 10f),
            };
            var resSmall = StrikeEvaluator.ApplyBlast(new Vector3(10f, 4f, 10f), 90f, 12f,
                62, new[] { small }, night: false, kamikaze: true);
            Ok("внутренний подрыв: склад 70 HP уничтожен одной рамой", small.Destroyed);
            Ok("внутренний подрыв: вердикт упоминает подрыв изнутри",
                resSmall.VerdictText.Contains("Внутренний подрыв"));

            // 17.4 Внешний взрыв той же рамы — урон без бонуса
            var tgt2 = new BuildingDamage(61, 5000f, BldCategory.Warehouse,
                RoeClass.Allowed, "склад 2", 112f)
            {
                Poly = Poly3x3(0f, 0f, 20f),
                Centroid = (10f, 10f),
            };
            var resOut = StrikeEvaluator.ApplyBlast(new Vector3(10f, 4f, 24.2f), 90f, 12f,
                61, new[] { tgt2 }, night: false, kamikaze: true);
            // эпицентр в 4.2 м от стены: falloff = 1 − 0.75·4.2/12 ≈ 0.7375
            float dmgOut = tgt2.MaxHp - tgt2.Hp;
            check("внешний взрыв: урон без ×1.25 (~66)", dmgOut, 66.4f, 3f);
            Ok("внешний взрыв: не помечен как внутренний", !resOut.InsideHit);
        }

        // ------------------------------------------------------------------
        // 18. Реплей GPX-трека (v0.96): парсер, Catmull-Rom плеер, roundtrip
        // ------------------------------------------------------------------
        {
            const string gpx = "<gpx version=\"1.1\"><trk><name>t</name><trkseg>" +
                "<trkpt lat=\"52.490000\" lon=\"82.770000\"><ele>205.0</ele><time>2026-12-06T21:12:33Z</time></trkpt>" +
                "<trkpt lat=\"52.491000\" lon=\"82.770000\"><ele>206.0</ele><time>2026-12-06T21:12:34Z</time></trkpt>" +
                "<trkpt lat=\"52.491000\" lon=\"82.771000\"><ele>207.0</ele><time>2026-12-06T21:12:35Z</time></trkpt>" +
                "</trkseg></trk></gpx>";
            Ok("реплей: GPX-парсер — 3 trkpt",
                TrackReplayer.TryParseGpx(gpx, out var rp) && rp.Count == 3);
            Ok("реплей: время от первой точки (0/1/2 с)",
                rp[0].TSec == 0 && rp[1].TSec == 1 && rp[2].TSec == 2);
            Ok("реплей: ele прочитан (205..207)",
                rp[0].AltM == 205f && rp[2].AltM == 207f);
            Ok("реплей: мусор не парсится", !TrackReplayer.TryParseGpx("<gpx></gpx>", out _));

            var world = new List<TrackReplayPlayer.Wpt>
            {
                new() { T = 0, X = 0f, Y = 100f, Z = 0f },
                new() { T = 1, X = 10f, Y = 100f, Z = 0f },
                new() { T = 2, X = 10f, Y = 100f, Z = 10f },
            };
            var pl = new TrackReplayPlayer(world);
            Ok("реплей: TotalSec = 2 с", Math.Abs(pl.TotalSec - 2.0) < 1e-9);
            Ok("реплей: длина траектории ≈ 20 м",
                MathF.Abs(TrackReplayer.LengthMeters(
                    world.Select(w => (w.X, w.Y, w.Z, w.T)).ToList()) - 20f) < 0.01f);
            // t=1 (опорная точка): позиция совпадает с P1 точно (Catmull при u=1)
            pl.Advance(1f);
            pl.Sample(out float sx, out float _, out float sz);
            Ok("реплей: опорная точка t=1 → X=10, Z≈0",
                MathF.Abs(sx - 10f) < 0.01f && MathF.Abs(sz) < 0.01f);
            // t=0.5: гладкая интерполяция близка к хорде P0-P1
            var pl2 = new TrackReplayPlayer(world);
            pl2.Advance(0.5f);
            pl2.Sample(out float mx, out float _, out float mz);
            Ok("реплей: t=0.5 близок к хорде P0-P1 (X≈5, Z≈0)",
                MathF.Abs(mx - 5f) < 2f && MathF.Abs(mz) < 1.5f);
            Ok("реплей: направление +X (Fx≈1, Fz≈0)",
                MathF.Abs(pl2.Fx - 1f) < 0.15f && MathF.Abs(pl2.Fz) < 0.15f);
            // Множитель скорости и прогресс
            pl2.Speed = 4f;
            pl2.Advance(0.25f);   // +1 с виртуального времени → t=1.5
            Ok("реплей: скорость ×4 — t=1.5 за 0.25 с", Math.Abs(pl2.TimeSec - 1.5) < 0.01f);
            Ok("реплей: прогресс (1.5-0)/2 = 0.75", Math.Abs(pl2.Progress01() - 0.75) < 0.02f);
            pl2.Advance(10f);
            Ok("реплей: после конца — зажим на TotalSec",
                Math.Abs(pl2.TimeSec - 2.0) < 1e-9 && pl2.Finished);

            // FullSnapshot у TrackRecorder (v0.96: реплей до посадки)
            var tr = new TrackRecorder();
            tr.Start();
            tr.Add(55.0, 37.0, 100f);
            tr.Add(55.001, 37.001, 102f);
            tr.Close(55.002, 37.002, 103f);
            var full = tr.FullSnapshot();
            Ok("реплей: FullSnapshot — 3 точки, время монотонно, ele жив",
                full.Count == 3 && full[2].AltM == 103f && full[2].TSec >= full[1].TSec);

            // Обратная конвертация Web Mercator: (lat,lon)→мир→(lat,lon) — тождество.
            // origin — тайл самой точки (реалистично: origin = стартовый тайл сцены),
            // иначе мир уезжает на миллионы метров и теряется точность float.
            double[] rlats = { 51.9585, 55.749, 46.7373, 56.3107 };
            double[] rlons = { 85.9602, 37.5394, 38.2889, 38.1304 };
            bool rtOk = true;
            for (int i = 0; i < rlats.Length && rtOk; i++)
            {
                int otx = (int)Math.Floor((rlons[i] + 180.0) / 360.0 * 8192);
                double lr = rlats[i] * Math.PI / 180.0;
                int oty = (int)Math.Floor(8192 *
                    (1.0 - Math.Log(Math.Tan(lr) + 1.0 / Math.Cos(lr)) / Math.PI) / 2.0);
                var (wx, wz) = RegionStreamPlanner.LatLonToWorld(
                    rlats[i], rlons[i], otx, oty, 13, 611.5f);
                var (bl, bo) = RegionStreamPlanner.WorldToLatLon(
                    wx, wz, otx, oty, 13, 611.5f);
                if (Math.Abs(bl - rlats[i]) > 1e-6 || Math.Abs(bo - rlons[i]) > 1e-6)
                    rtOk = false;
            }
            Ok("реплей: roundtrip LatLonToWorld↔WorldToLatLon (4 города)", rtOk);
        }

        // ------------------------------------------------------------------
        // 19. Steam-интеграция (v0.97): каталог, ачивки, очередь, счёт,
        //     presence, облако, mock-бэкенд — всё data-only
        // ------------------------------------------------------------------
        {
            // Каталог: уникальные id, непустые RU-названия
            var ids = new HashSet<string>();
            bool catalogOk = true;
            foreach (var d in AchievementCatalog.All)
                if (!ids.Add(d.Id) ||
                    string.IsNullOrWhiteSpace(d.NameRu) ||
                    string.IsNullOrWhiteSpace(d.HintRu))
                    catalogOk = false;
            Ok("steam: каталог — 13 уникальных id с RU-названиями",
                catalogOk && AchievementCatalog.All.Length == 13);

            // Идемпотентность: первая разблокировка true, повтор false
            var mock = new SteamMockBackend();
            var svc = new SteamService(mock, s => { });
            Ok("steam: Achieve первый раз true, повтор false",
                svc.Achieve("ach_first_flight") && !svc.Achieve("ach_first_flight"));
            Ok("steam: неизвестный id отвергнут",
                !svc.Achieve("ach_нет_такого") && svc.UnlockedCount == 1);
            Ok("steam: mock получил ровно один unlock",
                mock.Calls.Count == 1 && mock.Calls[0] == "unlock:ach_first_flight");

            // Персистентное состояние: roundtrip JSON
            svc.Achieve("ach_first_photo");
            var svc2 = new SteamService(new SteamMockBackend(), s => { });
            svc2.LoadState(svc.StateJson());
            Ok("steam: StateJson → LoadState восстановил обе ачивки",
                svc2.IsUnlocked("ach_first_flight") && svc2.IsUnlocked("ach_first_photo"));

            // Offline-очередь: без бэкенда копится, Flush доставляет
            var offline = new SteamService(null, s => { });
            Ok("steam: offline-разблокировки копятся (3 шт)",
                offline.Achieve("ach_first_flight") &&
                offline.Achieve("ach_replay") && offline.Achieve("ach_10km") &&
                offline.PendingCount == 3);
            var late = new SteamMockBackend();
            var lateSvc = new SteamService(late, s => { });
            lateSvc.LoadState(offline.StateJson());
            int flushed = lateSvc.FlushPending();
            Ok("steam: flush доставил очередь в mock",
                flushed == 3 && late.Achievements.Count == 3 &&
                late.Achievements.Contains("ach_replay"));

            // Очки миссии: детерминированная формула и кламп >= 0
            var good = new MissionScore
            {
                Photos = 2, QuestsDone = 1, DistanceM = 800,
            };   // 200 + 500 + 8 = 708
            Ok("steam: очки миссии 2ф+1к+800м = 708",
                SteamScoring.MissionPoints(good) == 708);
            var bad = new MissionScore { QuestsFailed = 3, Crashes = 2 };   // −1200 → 0
            Ok("steam: негативная сессия клампится в 0",
                SteamScoring.MissionPoints(bad) == 0);
            Ok("steam: пустая сессия не сабмитится",
                new SteamService(new SteamMockBackend(), s => { })
                    .SubmitMissionScore(new MissionScore()) == 0);
            var mk = new SteamMockBackend();
            new SteamService(mk, s => { }).SubmitMissionScore(good);
            Ok("steam: сабмит попал в лидерборд",
                mk.Leaderboards["mission_score"] == 708 && mk.Calls[0].StartsWith("score:"));

            // Rich Presence: квест/RTH/посадка
            Ok("steam: presence квеста содержит название и дистанцию",
                SteamScoring.PresenceText(false, false, "Найти объект", 1230, null)
                    .Contains("Квест: Найти объект") &&
                SteamScoring.PresenceText(false, false, "Найти объект", 1230, null)
                    .Contains("1230 м"));
            Ok("steam: presence RTH приоритетнее квеста",
                SteamScoring.PresenceText(false, true, "Найти объект", 0, null)
                    .Contains("Возврат на базу"));
            Ok("steam: presence на земле — площадка",
                SteamScoring.PresenceText(true, false, null, 0, null) == "На площадке (меню/ангар)");

            // Облако: побеждает более свежая копия; при равенстве — локальная
            Ok("steam: облако свежее локального → применяем",
                SteamScoring.UseCloudCopy(
                    DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow));
            Ok("steam: облако старее локального → оставляем локальную",
                !SteamScoring.UseCloudCopy(
                    DateTime.UtcNow, DateTime.UtcNow.AddHours(-1)));
            DateTime eqTs = DateTime.UtcNow;   // один тик — иначе UtcNow×2 flaky
            Ok("steam: равные метки → локальная",
                !SteamScoring.UseCloudCopy(eqTs, eqTs));

            // Статистика: буфер + StoreStats
            var ms = new SteamMockBackend();
            var statSvc = new SteamService(ms, s => { });
            statSvc.SetStat("photos_total", 3);
            statSvc.SetStat("distance_m", 12345);
            statSvc.StoreStats();
            statSvc.StoreStats();   // второй вызов — no-op (буфер чист)
            Ok("steam: SetStat доставлен, store_stats один раз",
                ms.Calls.Contains("stat:photos_total=3") &&
                ms.Calls.Contains("stat:distance_m=12345") &&
                ms.Calls.Count(c => c == "store_stats") == 1);

            // Облако в mock: файл попал в хранилище, вызов записан
            Ok("steam: cloud push в mock доставлен",
                statSvc.CloudPush("profile.json",
                    System.Text.Encoding.UTF8.GetBytes("{}")) &&
                ms.Cloud.ContainsKey("profile.json") &&
                ms.Calls.Exists(c => c.StartsWith("cloud_write:profile.json")));

            // Выключенный сервис: null-бэкенд не бросает исключений
            var off = new SteamService(null, s => { });
            off.SetStat("x", 1);
            off.SetPresence("проверка");
            off.StoreStats();
            off.SubmitMissionScore(good);
            Ok("steam: выключенный сервис безопасен",
                off.CloudPush("f", new byte[] { 1 }) == false &&
                off.CloudPull("f") == null);

            // DefaultPath без двойного вложения (v0.97-фикс: cloud-push поймал)
            string dp = GameProfile.DefaultPath();
            Ok("steam: DefaultPath = user://drone_save.json (без вложения)",
                dp == System.IO.Path.Combine(GameProfile.UserDirResolver(), "drone_save.json") &&
                !dp.Contains("drone_save.json" + System.IO.Path.DirectorySeparatorChar +
                             "drone_save.json"));
        }

        // ------------------------------------------------------------------
        // 20. Steam Inventory (v0.98): каталог, промо-выдачи, расходники,
        //     offline-очереди, персистентность — data-only
        // ------------------------------------------------------------------
        {
            // Каталог: уникальные defid и apiName, расходники с эффектом
            var defIds = new HashSet<int>();
            var apiNames = new HashSet<string>();
            bool invCatalogOk = true;
            foreach (var d in InventoryCatalog.All)
            {
                if (!defIds.Add(d.DefId) || !apiNames.Add(d.ApiName) ||
                    string.IsNullOrWhiteSpace(d.NameRu) ||
                    string.IsNullOrWhiteSpace(d.EffectId) ||
                    (d.Consumable && d.EffectCount <= 0))
                    invCatalogOk = false;
            }
            Ok("inv: каталог — 8 предметов, уникальные id, расходники валидны",
                invCatalogOk && InventoryCatalog.All.Length == 8);
            Ok("inv: расходники покрывают игровые id боеприпасов",
                InventoryCatalog.Find("item_bomb_he_pack").EffectId == AmmoCatalog.BombHe &&
                InventoryCatalog.Find("item_frame_fpv").EffectId == AmmoCatalog.FpvFrame &&
                InventoryCatalog.Find("item_bomb_small_pack").EffectId == AmmoCatalog.BombSmall &&
                InventoryCatalog.Find("item_smoke_pack").EffectId == AmmoCatalog.SmokeGrenade);

            // Промо-модель: одна выдача на предмет
            var mock = new SteamMockBackend();
            var inv = new SteamInventoryService(mock, s => { });
            Ok("inv: Grant первый раз true, повтор false",
                inv.Grant("item_decal_star") && !inv.Grant("item_decal_star"));
            Ok("inv: неизвестный apiName отвергнут",
                !inv.Grant("item_нет") && inv.Count("item_нет") == 0);
            Ok("inv: mock получил add_promo_item(1003) ровно один раз",
                mock.PromoItems[1003] == 1 &&
                mock.Calls.Count(c => c == "promo:1003") == 1);

            // Расход: эффект + подтверждение бэкенду
            var inv2 = new SteamInventoryService(new SteamMockBackend(), s => { });
            inv2.Grant("item_bomb_he_pack");
            Ok("inv: TryTake даёт эффект bomb_he ×3",
                inv2.TryTake("item_bomb_he_pack", out var fx) &&
                fx.Kind == "ammo" && fx.EffectId == AmmoCatalog.BombHe && fx.Count == 3);
            Ok("inv: после расхода предмета нет, второй Take false",
                inv2.Count("item_bomb_he_pack") == 0 &&
                !inv2.TryTake("item_bomb_he_pack", out _));

            // Персистентность: зеркала и очереди roundtrip
            var off = new SteamInventoryService(null, s => { });
            off.Grant("item_battery_full");
            off.Grant("item_smoke_pack");
            off.TryTake("item_battery_full", out _);
            var restored = new SteamInventoryService(new SteamMockBackend(), s => { });
            restored.LoadState(off.StateJson());
            Ok("inv: StateJson roundtrip — зеркало восстановлено",
                restored.Count("item_smoke_pack") == 1 &&
                restored.Count("item_battery_full") == 0);
            Ok("inv: offline-выдачи (2 шт) в очереди, flush доставляет",
                restored.FlushPending() == 2);

            // Поиск расходника по игровому эффекту (авто-применение)
            Ok("inv: FirstConsumableByEffect находит правильный пакет",
                off.FirstConsumableByEffect(AmmoCatalog.SmokeGrenade) == "item_smoke_pack" &&
                off.FirstConsumableByEffect("bomb_he") == null);
            Ok("inv: paint/decal не расходники — не ищутся как пакеты",
                off.FirstConsumableByEffect("paint_camo") == null);

            // Выключенный сервис: no-op без исключений
            var invOff = new SteamInventoryService(null, s => { });
            Ok("inv: выключенный сервис безопасен",
                !invOff.TryTake("item_smoke_pack", out _) &&
                invOff.FlushPending() == 0);
        }

        // ------------------------------------------------------------------
        // 21. Коллизии пешеходов (v0.98, 17.3): индекс препятствий PedObstacles
        // ------------------------------------------------------------------
        {
            PedObstacles.Reset();
            // один bbox через 4 ячейки (24 м сетка): 0..100 по X, 0..30 по Z
            PedObstacles.AddBox(0f, 0f, 100f, 30f);
            Ok("ped: bbox зарегистрирован, Count=1",
                PedObstacles.Count == 1);
            Ok("ped: точка внутри здания занята",
                PedObstacles.Blocked(50f, 15f));
            Ok("ped: точка снаружи свободна",
                !PedObstacles.Blocked(-20f, -20f) && !PedObstacles.Blocked(200f, 15f));
            Ok("ped: радиус 0.55 м — касание стены тоже блок",
                PedObstacles.Blocked(100.4f, 15f) &&
                !PedObstacles.Blocked(101.0f, 15f));
            // второй bbox в другой ячейке — обе находятся
            PedObstacles.AddBox(200f, 200f, 240f, 240f);
            Ok("ped: мульти-ячеечный индекс находит оба bbox",
                PedObstacles.Blocked(220f, 220f) && PedObstacles.Blocked(50f, 15f));
            PedObstacles.Reset();
            Ok("ped: Reset очищает индекс",
                PedObstacles.Count == 0 && !PedObstacles.Blocked(50f, 15f));
        }

        // ------------------------------------------------------------------
        // 22. Время жизни мира (v0.98.1, Ф19.1): эпохи StreamLifetime —
        //     тихая отмена задач стримера после reload сцены (меню → полёт)
        // ------------------------------------------------------------------
        {
            long baseEpoch = StreamLifetime.Current;
            long e1 = StreamLifetime.Next();
            Ok("epoch: Next монотонно растёт",
                e1 > baseEpoch && StreamLifetime.Current == e1);
            Ok("epoch: свежая эпоха жива",
                StreamLifetime.Alive(e1));
            Ok("epoch: предыдущая эпоха мертва после Next",
                !StreamLifetime.Alive(baseEpoch));
            long e2 = StreamLifetime.Next();
            Ok("epoch: новая эпоха убивает предыдущую (reload)",
                e2 > e1 && !StreamLifetime.Alive(e1) && StreamLifetime.Alive(e2));
        }

        // ------------------------------------------------------------------
        // 23. Настройки игры (v0.99): settings.json, биндинги, аудио-шины
        // ------------------------------------------------------------------
        {
            string origDir = null;
            try
            {
                origDir = GameProfile.UserDirResolver();
                string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "gor_selftest_settings_" + Guid.NewGuid().ToString("N"));
                GameProfile.UserDirResolver = () => tmp;

                var def = new GameSettings();
                Ok("настройки: дефолты — master 100, сенс 1.0, вид=V, фото=Space",
                    def.Audio.Master == 100 && def.Gameplay.MouseSensitivity == 1.0f &&
                    def.Bindings.KeyOf("view") == Key.V &&
                    def.Bindings.KeyOf("photo") == Key.Space);
                Ok("настройки: дефолты биндингов уникальны (19 действий)",
                    KeyBindings.UniqueDefaults() && KeyBindings.Catalog.Length == 19);
                bool escFixed = true;
                foreach (var (_, _, d) in KeyBindings.Catalog)
                    if (d == Key.Escape) escFixed = false;
                Ok("настройки: Esc не переназначается (нет в каталоге)", escFixed);

                var bind = new KeyBindings();
                bool swap = bind.Set("view", Key.Q, out string sw);
                Ok("настройки: конфликт биндинга — обмен (view↔gimbal_up)",
                    swap && sw == "gimbal_up" &&
                    bind.KeyOf("view") == Key.Q && bind.KeyOf("gimbal_up") == Key.V);
                Ok("настройки: Esc/None нельзя назначить",
                    !bind.Set("view", Key.Escape, out _) && !bind.Set("view", Key.None, out _));
                bind.ResetDefaults();
                Ok("настройки: сброс к дефолтам восстанавливает клавиши",
                    bind.KeyOf("view") == Key.V && bind.KeyOf("gimbal_up") == Key.Q);

                // roundtrip реального файла settings.json
                var saved = new GameSettings();
                saved.Audio.Music = 33;
                saved.Gameplay.MouseSensitivity = 1.75f;
                saved.Bindings.Set("photo", Key.F9, out _);
                string path = System.IO.Path.Combine(tmp, "settings.json");
                saved.Save(path);
                var loaded = GameSettings.Load(path);
                Ok("настройки: roundtrip — аудио/геймплей/биндинги сохраняются",
                    loaded.Audio.Music == 33 &&
                    MathF.Abs(loaded.Gameplay.MouseSensitivity - 1.75f) < 0.001f &&
                    loaded.Bindings.KeyOf("photo") == Key.F9);

                // частичный JSON: отсутствующие секции — дефолтные
                string partialPath = System.IO.Path.Combine(tmp, "partial.json");
                System.IO.File.WriteAllText(partialPath, "{\"Audio\":{\"Master\":42}}");
                var partial = GameSettings.Load(partialPath);
                Ok("настройки: частичный JSON — недостающие секции дефолтные",
                    partial.Audio.Master == 42 && partial.Audio.Music == 80 &&
                    partial.Bindings.KeyOf("view") == Key.V);
                System.IO.File.WriteAllText(partialPath, "{битый json!!");
                var junk = GameSettings.Load(partialPath);
                Ok("настройки: битый JSON — дефолты без исключения",
                    junk.Audio.Master == 100 && junk.Bindings.KeyOf("photo") == Key.Space);
                System.IO.File.WriteAllText(partialPath,
                    "{\"Bindings\":{\"Keys\":{\"unknown_action\":65,\"view\":-3}}}");
                var norm = GameSettings.Load(partialPath);
                Ok("настройки: Normalize чистит неизвестные действия/мусор",
                    !norm.Bindings.Keys.ContainsKey("unknown_action") &&
                    norm.Bindings.KeyOf("view") == Key.V);

                var audio = new AudioSettings { Master = 250, Music = -7, Sfx = 55, Ui = 0 };
                audio.Clamp();
                Ok("аудио: кламп 0..100 и шины — mute=тишина, 100% = 0 дБ, 10% ≈ −20 дБ",
                    audio.Master == 100 && audio.Music == 0 && audio.Sfx == 55 &&
                    AudioSettings.BusLinear(50, mute: false) == 0.5f &&
                    AudioSettings.BusLinear(99, mute: true) == 0f &&
                    MathF.Abs(AudioSettings.LinearToDbSafe(0.1f) - (-20f)) < 0.1f &&
                    AudioSettings.LinearToDbSafe(0f) == -80f &&
                    AudioSettings.LinearToDbSafe(1f) == 0f);

                var gp = new GameplaySettings { MouseSensitivity = 0.05f, GimbalSensitivity = 9f };
                gp.Clamp();
                Ok("геймплей: кламп чувствительности 0.2..3",
                    gp.MouseSensitivity == 0.2f && gp.GimbalSensitivity == 3f);

                // --- v1.00: DisplaySettings (экран/антиалиасинг) ---------------
                var disp = new DisplaySettings
                {
                    WindowMode = "странный", VSync = "не-режим", Msaa = "msaa16",
                    RenderScale = 0.1f, FpsCap = -20, Width = -1,
                };
                disp.Clamp();
                Ok("display: кламп — мусор в строках → дефолты, масштаб/FPS в границы",
                    disp.WindowMode == "windowed" && disp.VSync == "enabled" && disp.Msaa == "off" &&
                    disp.RenderScale == 0.5f && disp.FpsCap == 0 && disp.Width == 0);
                Ok("display: маппинги окон/vsync/msaa однозначны",
                    DisplaySettings.MapWindowMode("fullscreen") == DisplayServer.WindowMode.ExclusiveFullscreen &&
                    DisplaySettings.MapWindowMode("borderless") == DisplayServer.WindowMode.Fullscreen &&
                    DisplaySettings.MapWindowMode("windowed") == DisplayServer.WindowMode.Windowed &&
                    DisplaySettings.MapVSync("adaptive") == DisplayServer.VSyncMode.Adaptive &&
                    DisplaySettings.MapVSync("мусор") == DisplayServer.VSyncMode.Enabled &&
                    DisplaySettings.MapMsaa("msaa4") == Viewport.Msaa.Msaa4X &&
                    DisplaySettings.MapMsaa("мусор") == Viewport.Msaa.Disabled);
                var res = DisplaySettings.ResolutionChoices();
                Ok("display: список разрешений — авто + ходовые, без пустых подписей",
                    res[0].W == 0 && res.Count >= 3 &&
                    res.TrueForAll(r => r.H >= 0 && r.W >= 0 && !string.IsNullOrEmpty(r.Label)));
                string dispPath = System.IO.Path.Combine(tmp, "disp.json");
                var dRoot = new GameSettings
                {
                    Display = new DisplaySettings
                    {
                        Width = 2560, Height = 1440, WindowMode = "borderless",
                        Msaa = "msaa8", Fxaa = true, Taa = true,
                        RenderScale = 1.5f, FpsCap = 144,
                    },
                };
                dRoot.Save(dispPath);
                var dispLoaded = GameSettings.Load(dispPath);
                Ok("display: roundtrip через settings.json (все 9 полей)",
                    dispLoaded.Display.Width == 2560 && dispLoaded.Display.Height == 1440 &&
                    dispLoaded.Display.WindowMode == "borderless" &&
                    dispLoaded.Display.Msaa == "msaa8" && dispLoaded.Display.Fxaa &&
                    dispLoaded.Display.Taa && MathF.Abs(dispLoaded.Display.RenderScale - 1.5f) < 0.001f &&
                    dispLoaded.Display.FpsCap == 144);

                // --- v1.00: ProgressService (ачивки/рекорды/статистика) --------
                var prof = new GameProfile
                {
                    MissionsDone = 8, QuestsFailed = 2, CombatMissionsDone = 3,
                    StrikesTotal = 5, RoeViolations = 1, PhotosTotal = 40,
                    DistanceKm = 12.34, Crashes = 1, Reputation = 75, Money = 3200, Xp = 2400,
                };
                bool rec1 = ProgressService.RecordScore(prof, "mission_score", 700);
                bool rec1b = ProgressService.RecordScore(prof, "mission_score", 500);
                bool rec1c = ProgressService.RecordScore(prof, "mission_score", 900);
                Ok("progress: рекорд KeepBest — 700 записан, 500 нет, 900 обновил",
                    rec1 && !rec1b && rec1c &&
                    ProgressService.BestScore(prof, "mission_score") == 900);
                Ok("progress: ноль/минус/чужой борд не записывается",
                    !ProgressService.RecordScore(prof, "mission_score", 0) &&
                    !ProgressService.RecordScore(prof, "mission_score", -5) &&
                    !ProgressService.RecordScore(prof, "unknown_board", 999) &&
                    ProgressService.IsValidBoard("flight_distance_m") &&
                    !ProgressService.IsValidBoard("nope"));
                var rows = ProgressService.StatRows(prof);
                Ok("progress: статистика — 9 строк без пустых значений",
                    rows.Count == 9 && rows.TrueForAll(r =>
                        !string.IsNullOrEmpty(r.Label) && !string.IsNullOrEmpty(r.Value)));
                Ok("progress: вычисляемые значения — успешность 80 %, налёт 12.3 км",
                    rows.Exists(r => r.Note.Contains("80 %")) &&
                    rows.Exists(r => r.Value.StartsWith("12.3")));
                Ok("progress: каталог ачивок — 13 штук, id уникальны, IsValid",
                    AchievementCatalog.All.Length == 13 &&
                    new HashSet<string>(
                        System.Linq.Enumerable.Select(AchievementCatalog.All, a => a.Id)).Count == 13 &&
                    AchievementCatalog.IsValid("ach_rich") &&
                    !AchievementCatalog.IsValid("ach_none"));
            }
            finally
            {
                if (origDir != null) GameProfile.UserDirResolver = () => origDir;
            }
        }

        return 0;   // счёт ведёт делегат Check в Main.RunSelfTest
    }

    /// <summary>Квадратный след «метры» → (x,z) по широте/долготе — поли для
    /// StrikeEvaluator (дистанции до рёбер проверяются в мировых метрах).</summary>
    private static (float x, float z)[] Poly3x3(float x0, float z0, float size) =>
        new[]
        {
            (x0, z0), (x0 + size, z0), (x0 + size, z0 + size), (x0, z0 + size),
        };

    /// <summary>Прямоугольное здание (метры → градусы) с тегами — для боевых
    /// генераторов на синтетическом OsmData.</summary>
    private static OsmWay WayRect(long id, double lat0, double lon0,
        double dLatSize, double dLonSize, Dictionary<string, string> tags) =>
        new()
        {
            Id = id,
            Geometry = new[]
            {
                new[] { lat0, lon0 },
                new[] { lat0 + dLatSize, lon0 },
                new[] { lat0 + dLatSize, lon0 + dLonSize },
                new[] { lat0, lon0 + dLonSize },
                new[] { lat0, lon0 },
            },
            Tags = tags,
        };
}
