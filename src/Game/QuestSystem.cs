using Godot;
using System.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace GodotOsmRender;

/// <summary>
/// Квесты «Оператора БПЛА», генерируемые процедурно из данных OSM региона:
/// мишени — поименованные POI-узлы и здания с адресами, маршруты — реальные
/// дороги, зоны поиска — парки и открытые пространства. Пять типов заданий,
/// сложность растёт с уровнем оператора (радиусы, время, ветер, ночь).
/// Генератор детерминирован от seed — покрыт самотестом.
/// </summary>
public sealed class QuestTarget
{
    public string Name;                 // человекочитаемое имя мишени
    public string Kind;                 // poi | building | landmark | nature | road | drop
    public Vector3 WorldPos;            // точка над рельефом
    public long OsmId;
    public string OsmType = "node";
}

public sealed class Quest
{
    public string Type;                 // photo | delivery | search | patrol | race |
                                        // strike | bombing | kamikaze (v0.89)
    public string Title;
    public string Description;
    public List<QuestTarget> Targets = new();
    public float Radius;                // радиус засчитываемого сближения, м
    public float TimeLimitSec;          // 0 — без лимита
    public float RewardMoney, RewardXp;
    public float WindSpeed;             // м/с
    public float WindDirRad;
    public bool Night;
    public int Level;                   // уровень, на котором сгенерирован
    public float HoverSec;              // для delivery: время висения у точки
    public float PhotoMinAgl = 25f, PhotoMaxAgl = 170f;

    // v0.93: курсы оператора — после снимков требуется посадка на площадке
    public bool RequireLanding;
    public bool PhotosPhaseDone;        // снимки засчитаны, ждём посадку

    /// <summary>Боевая часть миссии (strike/bombing/kamikaze); null — гражданская.</summary>
    public CombatSpec Combat;

    // --- Состояние выполнения ---
    public bool Active;
    public bool Done;
    public bool Failed;
    public int NextTarget;              // последовательные режимы (patrol/race)
    public float Elapsed;
    public float HoverProgress;
    public int PhotosTaken;
    public int GoldSilverBronze;        // race: 0/1/2/3

    public bool IsCombat => Combat != null;

    public string ProgressText()
    {
        switch (Type)
        {
            case "photo":
                return RequireLanding && PhotosPhaseDone
                    ? "Возврат на площадку и посадка (H)"
                    : $"Снимки: {PhotosTaken}/{Targets.Count}";
            case "delivery":
                return NextTarget == 0
                    ? $"Груз забран: {(HoverProgress > 0 ? $"{HoverProgress * 100f:F0}%" : "нет")}"
                    : $"Доставка: {(HoverProgress > 0 ? $"{HoverProgress * 100f:F0}%" : "в пути")}";
            case "search":
                return "Найдите объект в отмеченной зоне и снимите его";
            case "patrol":
                return $"Точки: {NextTarget}/{Targets.Count}";
            case "race":
                return $"Ворота: {NextTarget}/{Targets.Count} · время {Elapsed:F1} с";
            case "strike" when Combat != null:
                return Combat.Phase switch
                {
                    "recon" => "Выявление: снимок цели (подлёт, 30–180 м)",
                    "fire" => Combat.FireRequested
                        ? $"Огонь на подходе: {Combat.FireTimer:F0} с — держите цель"
                        : "Нажмите F — вызвать огонь",
                    "bda" => "Оценка удара (BDA): снимок цели",
                    _ => "",
                };
            case "bombing" when Combat != null:
                return $"Цели уничтожено: {Combat.DestroyedTargets}/{Combat.TargetWays.Count} · " +
                       $"боеприпас: {AmmoCatalog.NameOf(Combat.AmmoId)}";
            case "kamikaze" when Combat != null:
                return $"FPV-рамы в запасе: {Combat.FramesLeft} · цель: {Targets[0].Name}";
            default:
                return "";
        }
    }

    public QuestTarget CurrentTarget() =>
        Type is "patrol" or "race" or "delivery"
            ? (NextTarget < Targets.Count ? Targets[NextTarget] : null)
            : null;
}

/// <summary>Боевая часть квеста (v0.89): фазы корректировки огня, основной
/// боеприпас, список way-id целей, охрана (ПВО) и зона РЭБ. Живёт вместе
/// с Quest; GameRoot ведёт фазы и вызывает CombatDirector.</summary>
public sealed class CombatSpec
{
    public string AmmoId = AmmoCatalog.BombSmall;
    /// <summary>strike: recon → fire → bda; bombing/kamikaze — не используется.</summary>
    public string Phase = "recon";
    public int FireRound;               // 1..2 (корректировка)
    public bool FireRequested;
    public float FireTimer;             // «огонь на подходе», с
    public float FireDelaySec = 22f;
    public int StrikesPlanned = 3;
    public List<long> TargetWays = new();
    public Vector3 TargetCenter;
    public int DestroyedTargets;
    public int FramesLeft;              // kamikaze: запас рам
    public AaaSite Aaa;                 // стрелковое ПВО у цели (может быть null)
    public EwZone Ew;                   // зона РЭБ на маршруте (может быть null)

    // --- Пробоина FPV-захода (v0.90) ----------------------------------------
    /// <summary>Точка входа на стене цели (заполняется GameRoot при старте
    /// камикадзе через EntryFinder — ребро, обращённое к базе, «окно»).</summary>
    public Vector3 EntryPos;
    /// <summary>Точка внутри здания на глубине ~8 м от входа — цель захода.</summary>
    public Vector3 EntryInward;
    public bool EntrySet;
}

/// <summary>Сборщики мишеней и генератор квестов. Всё статическое и
/// детерминированное (Random с seed) — самотест проверяет состав и радиусы.</summary>
public static class QuestSystem
{
    // ------------------------------------------------------------------
    // Сбор мишеней из OsmData
    // ------------------------------------------------------------------

    private static readonly string[] InterestingNodeKeys =
    {
        "tourism", "historic", "man_made", "railway", "aeroway", "natural",
    };

    /// <summary>Поименованные POI-узлы (музеи, памятники, станции, пики…).</summary>
    public static List<QuestTarget> CollectNodeTargets(OsmData osm, OsmGeoFrame frame,
        Func<float, float, float> ground)
    {
        var res = new List<QuestTarget>();
        if (osm == null) return res;
        foreach (OsmNode n in osm.Nodes)
        {
            var t = n.Tags;
            if (t == null || !t.TryGetValue("name", out string name) || name.Length < 2)
                continue;
            string kind = null;
            foreach (string key in InterestingNodeKeys)
                if (t.ContainsKey(key)) { kind = key; break; }
            if (t.TryGetValue("amenity", out string am) && AmenityTargets(am))
                kind = "amenity";
            if (t.TryGetValue("leisure", out string le) && LeisureTargets(le))
                kind = "leisure";
            if (kind == null) continue;
            if (t.GetValueOrDefault("natural") is "tree" or "scrub" or "water")
                continue;
            (float x, float z) = frame.ToWorld(n.Lat, n.Lon);
            res.Add(new QuestTarget
            {
                Name = name,
                Kind = kind,
                WorldPos = new Vector3(x, ground(x, z), z),
                OsmId = n.Id,
                OsmType = "node",
            });
        }
        return res;
    }

    private static bool AmenityTargets(string v) =>
        v is "place_of_worship" or "school" or "hospital" or "stadium" or
            "university" or "library" or "theatre" or "cinema" or "marketplace" or
            "fuel" or "bus_station" or "ferry_terminal" or "townhall" or "police" or
            "fire_station" or "clinic" or "courthouse" or "prison" or "bank";

    private static bool LeisureTargets(string v) =>
        v is "park" or "stadium" or "sports_centre" or "pitch" or "garden" or
            "playground" or "water_park" or "golf_course" or "marina" or "track";

    /// <summary>Здания с именем или адресом — центроид следа. v0.91: если
    /// именных нет совсем (малые села — анонимные «house=yes»), фолбэк на
    /// крупные анонимные здания (след ≥ 120 м²), иначе в деревнях нет
    /// вообще ни одной цели и ни одного квеста.</summary>
    public static List<QuestTarget> CollectBuildingTargets(OsmData osm, OsmGeoFrame frame,
        Func<float, float, float> ground, int cap = 500)
    {
        var res = new List<QuestTarget>();
        var anyBig = new List<(long id, string label, Vector3 pos)>();
        if (osm == null) return res;
        foreach (OsmWay w in osm.Ways)
        {
            var t = w.Tags;
            if (t == null || !t.ContainsKey("building") || w.Geometry == null ||
                w.Geometry.Length < 4) continue;
            string name = t.GetValueOrDefault("name", "");
            string street = t.GetValueOrDefault("addr:street", "");
            string house = t.GetValueOrDefault("addr:housenumber", "");
            bool named = name.Length >= 2 || (street.Length >= 2 && house.Length >= 1);

            float cx = 0, cz = 0;
            float area2 = 0;
            for (int i = 0; i < w.Geometry.Length; i++)
            {
                var g = w.Geometry[i];
                (float x, float z) = frame.ToWorld(g[0], g[1]);
                cx += x; cz += z;
                // площадь по шнуркам заодно (след замкнут)
                var p = w.Geometry[(i + 1) % w.Geometry.Length];
                (float nx, float nz) = frame.ToWorld(p[0], p[1]);
                area2 += x * nz - nx * z;
            }
            float area = MathF.Abs(area2) * 0.5f;
            cx /= w.Geometry.Length;
            cz /= w.Geometry.Length;
            Vector3 pos = new(cx, ground(cx, cz), cz);

            if (area >= 120f)
            {
                string label = name.Length >= 2 ? name
                    : t.GetValueOrDefault("addr:city", "") is { Length: > 0 } cityB
                        ? $"{street}, {house} ({cityB})"
                        : $"{street}, {house}".Length > 4 ? $"{street}, {house}"
                        : "Здание";
                anyBig.Add((w.Id, label, pos));
            }
            if (!named) continue;

            res.Add(new QuestTarget
            {
                Name = name.Length >= 2 ? name
                    : t.GetValueOrDefault("addr:city", "") is { Length: > 0 } city
                        ? $"{street}, {house} ({city})"
                        : $"{street}, {house}",
                Kind = "building",
                WorldPos = pos,
                OsmId = w.Id,
                OsmType = "way",
            });
            if (res.Count >= cap) break;
        }

        // Фолбэк малых городов: именных нет — крупные анонимные годятся
        if (res.Count == 0)
        {
            foreach (var (id, label, pos) in anyBig)
            {
                res.Add(new QuestTarget
                {
                    Name = label,
                    Kind = "building",
                    WorldPos = pos,
                    OsmId = id,
                    OsmType = "way",
                });
                if (res.Count >= cap) break;
            }
        }
        return res;
    }

    /// <summary>Крупные дороги (маршруты патруля и гонок): класс → длина ≥ мин.</summary>
    public static List<(OsmWay way, float length)> CollectRoads(OsmData osm,
        OsmGeoFrame frame, float minLen = 600f)
    {
        var res = new List<(OsmWay, float)>();
        if (osm == null) return res;
        foreach (OsmWay w in osm.Ways)
        {
            if (w.Tags == null || !w.Tags.TryGetValue("highway", out string hw) ||
                w.Geometry == null || w.Geometry.Length < 3) continue;
            if (hw is not ("primary" or "secondary" or "tertiary" or "residential" or
                "unclassified" or "living_street" or "primary_link" or "secondary_link"))
                continue;
            float len = 0;
            for (int i = 1; i < w.Geometry.Length; i++)
            {
                (float x0, float z0) = frame.ToWorld(w.Geometry[i - 1][0], w.Geometry[i - 1][1]);
                (float x1, float z1) = frame.ToWorld(w.Geometry[i][0], w.Geometry[i][1]);
                len += MathF.Sqrt((x1 - x0) * (x1 - x0) + (z1 - z0) * (z1 - z0));
            }
            if (len >= minLen) res.Add((w, len));
        }
        return res;
    }

    // ------------------------------------------------------------------
    // Генерация квестов
    // ------------------------------------------------------------------

    /// <summary>Линейка из `count` квестов под уровень. Детерминировано от seed.
    /// combat — боевой директор региона (v0.89): без него боевые типы не
    /// генерируются (синтетические самотесты передают собственный).</summary>
    public static List<Quest> Generate(OsmData osm, OsmGeoFrame frame,
        Func<float, float, float> ground, int level, int seed, int count = 3,
        CombatDirector combat = null)
    {
        var rng = new Random(seed);
        var nodes = CollectNodeTargets(osm, frame, ground);
        var builds = CollectBuildingTargets(osm, frame, ground);
        var roads = CollectRoads(osm, frame);
        var list = new List<Quest>();

        string[] pool = level switch
        {
            1 => new[] { "photo", "photo", "delivery" },
            2 => new[] { "photo", "delivery", "patrol", "search" },
            3 => new[] { "photo", "delivery", "patrol", "search", "race", "strike" },
            4 => new[] { "photo", "delivery", "search", "patrol", "race", "strike", "strike", "bombing" },
            _ => new[] { "photo", "delivery", "search", "patrol", "race", "strike", "bombing", "kamikaze" },
        };

        var usedTargets = new HashSet<long>();
        int nullStreak = 0;
        for (int i = 0; i < count; i++)
        {
            string type = pool[(i + seed) % pool.Length];
            Quest q = type switch
            {
                "photo" => GenPhoto(nodes, builds, ground, level, rng, usedTargets),
                "delivery" => GenDelivery(nodes, builds, ground, level, rng, usedTargets),
                "search" => GenSearch(nodes, builds, ground, level, rng, usedTargets),
                "patrol" => GenPatrol(roads, frame, ground, level, rng),
                "race" => GenRace(roads, frame, ground, level, rng),
                "strike" => combat == null ? null
                    : GenStrikeAdjust(combat, ground, level, rng, usedTargets),
                "bombing" => combat == null ? null
                    : GenBombing(combat, ground, level, rng, usedTargets),
                "kamikaze" => combat == null ? null
                    : GenKamikaze(combat, ground, level, rng, usedTargets),
                _ => GenPhoto(nodes, builds, ground, level, rng, usedTargets),
            };
            if (q == null)
            {
                // Пул не позволил собрать квест: ограниченный откат на другой
                // тип (защита от вечного цикла на бедных данных).
                if (++nullStreak > count * 4) break;
                i--;
                continue;
            }
            nullStreak = 0;
            q.Level = level;
            var (m, xp) = GameProfile.QuestReward(q.Type, level);
            q.RewardMoney = m;
            q.RewardXp = xp;
            list.Add(q);
            if (list.Count >= count) break;
        }
        return list;
    }

    private static (QuestTarget a, QuestTarget b) PickPair(List<QuestTarget> pool,
        Random rng, HashSet<long> used, float minDist, float maxDist)
    {
        for (int attempt = 0; attempt < 200; attempt++)
        {
            var a = pool[rng.Next(pool.Count)];
            var b = pool[rng.Next(pool.Count)];
            if (a == b) continue;
            if (used.Contains(a.OsmId) || used.Contains(b.OsmId)) continue;
            float d = a.WorldPos.DistanceTo(b.WorldPos);
            if (d >= minDist && d <= maxDist)
            {
                used.Add(a.OsmId);
                used.Add(b.OsmId);
                return (a, b);
            }
        }
        return (null, null);
    }

    // ------------------------------------------------------------------
    // Курсы оператора (v0.93): обучающая линейка для новых пилотов
    // ------------------------------------------------------------------

    /// <summary>Три учебных миссии для первой сессии (MissionsDone == 0):
    /// 1 — съёмка и возврат, 2 — серия снимков и посадка, 3 — маршрут с грузом.
    /// Механика обычная (photo/delivery — тот же код зачёта), но радиусы
    /// щедрые, ветер слабый, описания объясняют управление. null — в мире
    /// нет целей для обучения.</summary>
    public static List<Quest> GenTrainingLineup(OsmData osm, OsmGeoFrame frame,
        Func<float, float, float> ground, Vector3 home)
    {
        var pool = Merge(CollectNodeTargets(osm, frame, ground),
                         CollectBuildingTargets(osm, frame, ground));
        if (pool.Count < 2) return null;
        // Уроки локальны: цели в порядке возрастания дальности от площадки
        var near = new List<QuestTarget>(pool);
        near.Sort((x, y) => x.WorldPos.DistanceTo(home)
            .CompareTo(y.WorldPos.DistanceTo(home)));
        if (near.Count > 6) near.RemoveRange(6, near.Count - 6);

        var les1 = new Quest
        {
            Type = "photo",
            Title = "Курсы оператора — Урок 1: съёмка и возврат",
            Description = "W/S — газ, A/D — рыскание, стрелки — наклон, мышь — камера, " +
                          "Q/E — подвес. Подлетите к «" + near[0].Name + "» и снимите (Space) " +
                          "в радиусе 140 м (высота 25–170 м), затем вернитесь к площадке (H) " +
                          "и приземлитесь.",
            Targets = { near[0] },
            Radius = 140f,
            TimeLimitSec = 420f,
            WindSpeed = 1.5f,
            RequireLanding = true,
            RewardMoney = 80f,
            RewardXp = 30f,
        };
        var second = near.Count > 2 ? near[2] : near[0];
        var les2 = new Quest
        {
            Type = "photo",
            Title = "Курсы оператора — Урок 2: серия снимков и посадка",
            Description = "Снимите два объекта: «" + near[1].Name + "» и «" + second.Name +
                          "» (Space, радиус 110 м), порядок любой. После обоих снимков — " +
                          "возврат на площадку (H) и посадка: батарея расходуется на весь маршрут.",
            Targets = { near[1], second },
            Radius = 110f,
            TimeLimitSec = 480f,
            WindSpeed = 2.5f,
            RequireLanding = true,
            RewardMoney = 120f,
            RewardXp = 45f,
        };
        var les3 = new Quest
        {
            Type = "delivery",
            Title = "Курсы оператора — Урок 3: маршрут и груз",
            Description = $"Заберите груз над «{near[0].Name}» (висение ниже 6 м, 3 с) " +
                          $"и доставьте к «{near[near.Count - 1].Name}». Следите за ветром " +
                          "(стрелка в HUD) и батареей: перелёт с грузом тратит больше.",
            Targets = { near[0], near[near.Count - 1] },
            Radius = 45f,
            TimeLimitSec = 420f,
            WindSpeed = 2f,
            HoverSec = 3f,
            RewardMoney = 150f,
            RewardXp = 50f,
        };
        return new List<Quest> { les1, les2, les3 };
    }

    private static Quest GenPhoto(List<QuestTarget> nodes, List<QuestTarget> builds,
        Func<float, float, float> ground, int level, Random rng, HashSet<long> used)
    {
        int count = Math.Min(2 + (level - 1) / 2, 5);
        var targets = new List<QuestTarget>();
        var pool = nodes.Count >= count ? nodes : builds;
        if (pool.Count < count) pool = Merge(nodes, builds);
        if (pool.Count < count) return null;

        // v0.92: ограничение области миссии — якорь берётся из «плотных» мест
        // (есть соседи в радиусе), остальные цели — из его окрестности.
        // В редких регионах прежний случайный выбор давал перелёты 1-2 км и
        // смерть батареи до третьей цели (Онгудай)
        float regionR = 750f + 150f * level;
        var hubs = new List<QuestTarget>();
        foreach (var t in pool)
        {
            int nb = 0;
            foreach (var o in pool)
                if (!ReferenceEquals(o, t) &&
                    o.WorldPos.DistanceTo(t.WorldPos) <= regionR) nb++;
            if (nb >= count - 1) hubs.Add(t);
        }
        var source = hubs.Count > 0 ? hubs : pool;
        var first = source[rng.Next(source.Count)];
        targets.Add(first);
        if (hubs.Count > 0)
        {
            var nearPool = new List<QuestTarget>();
            foreach (var t in pool)
                if (!ReferenceEquals(t, first) &&
                    t.WorldPos.DistanceTo(first.WorldPos) <= regionR)
                    nearPool.Add(t);
            if (nearPool.Count >= count - 1) pool = nearPool;
        }
        float spread = 250f + 60f * count;
        for (int attempt = 0; attempt < 300 && targets.Count < count; attempt++)
        {
            var cand = pool[rng.Next(pool.Count)];
            if (used.Contains(cand.OsmId)) continue;
            bool far = true;
            foreach (var t in targets)
                if (t.WorldPos.DistanceTo(cand.WorldPos) < spread) far = false;
            if (far) targets.Add(cand);
        }
        foreach (var t in targets) used.Add(t.OsmId);

        float path = 0;
        for (int i = 1; i < targets.Count; i++)
            path += targets[i - 1].WorldPos.DistanceTo(targets[i].WorldPos);
        float radius = MathF.Max(55f, 95f - 3f * level);
        bool night = level >= 4 && rng.NextSingle() < 0.25f;
        return new Quest
        {
            Type = "photo",
            Title = night ? "Ночная съёмка объектов" : "Аэрофотосъёмка объектов",
            Description = $"Сделайте снимки {targets.Count} объектов " +
                          $"(подлёт {radius:F0} м, высота 25–170 м).",
            Targets = targets,
            Radius = radius,
            TimeLimitSec = path / 7f + 150f + 25f * targets.Count,
            WindSpeed = MathF.Min(2f + level * 0.8f, 12f),
            WindDirRad = rng.NextSingle() * MathF.PI * 2f,
            Night = night,
        };
    }

    private static Quest GenDelivery(List<QuestTarget> nodes, List<QuestTarget> builds,
        Func<float, float, float> ground, int level, Random rng, HashSet<long> used)
    {
        var pool = Merge(nodes, builds);
        if (pool.Count < 2) return null;
        float maxDist = 900f + 250f * level;
        var (a, b) = PickPair(pool, rng, used, 400f, maxDist);
        if (a == null) return null;
        bool night = level >= 5 && rng.NextSingle() < 0.2f;
        float dist = a.WorldPos.DistanceTo(b.WorldPos);
        return new Quest
        {
            Type = "delivery",
            Title = "Доставка груза",
            Description = $"Заберите груз над «{a.Name}» (висение < 6 м, 3 с), " +
                          $"доставьте к «{b.Name}».",
            Targets = { a, b },
            Radius = 40f,
            TimeLimitSec = dist / 5.5f + 140f,
            WindSpeed = MathF.Min(2f + level * 0.7f, 11f),
            WindDirRad = rng.NextSingle() * MathF.PI * 2f,
            Night = night,
            HoverSec = 3f,
        };
    }

    private static Quest GenSearch(List<QuestTarget> nodes, List<QuestTarget> builds,
        Func<float, float, float> ground, int level, Random rng, HashSet<long> used)
    {
        var pool = Merge(nodes, builds);
        if (pool.Count < 1) return null;
        var anchor = pool[rng.Next(pool.Count)];
        // Объект поиска — в пределах зоны от якоря
        float zone = 220f + 30f * level;
        float ang = rng.NextSingle() * MathF.PI * 2f;
        float dist = 80f + (float)rng.NextDouble() * zone;
        var pos = anchor.WorldPos + new Vector3(MathF.Sin(ang) * dist, 0f, MathF.Cos(ang) * dist);
        pos = new Vector3(pos.X, ground(pos.X, pos.Z), pos.Z);
        used.Add(anchor.OsmId);
        bool night = level >= 4 && rng.NextSingle() < 0.3f;
        return new Quest
        {
            Type = "search",
            Title = night ? "Ночной поиск" : "Поиск объекта",
            Description = $"Объект потерян у «{anchor.Name}». Найдите его в зоне " +
                          $"и сделайте снимок с высоты 20–150 м.",
            Targets =
            {
                new QuestTarget { Name = "объект поиска", Kind = "search", WorldPos = pos },
            },
            Radius = 45f,
            TimeLimitSec = 260f + 20f * level,
            WindSpeed = MathF.Min(2f + level * 0.8f, 12f),
            WindDirRad = rng.NextSingle() * MathF.PI * 2f,
            Night = night,
            PhotoMinAgl = 20f,
        };
    }

    private static Quest GenPatrol(List<(OsmWay way, float length)> roads, OsmGeoFrame frame,
        Func<float, float, float> ground, int level, Random rng)
    {
        if (roads.Count == 0) return null;
        var (way, _) = roads[rng.Next(roads.Count)];
        int steps = Math.Clamp(3 + level / 2, 4, 9);
        var targets = new List<QuestTarget>();
        string name = way.Tags.GetValueOrDefault("name", "маршрут");
        int n = way.Geometry.Length;
        for (int s = 0; s < steps; s++)
        {
            int idx = (int)MathF.Round(s * (n - 1) / (float)(steps - 1));
            idx = Math.Clamp(idx, 0, n - 1);
            var g = way.Geometry[idx];
            (float x, float z) = frame.ToWorld(g[0], g[1]);
            targets.Add(new QuestTarget
            {
                Name = $"{name}: точка {s + 1}",
                Kind = "road",
                WorldPos = new Vector3(x, ground(x, z), z),
                OsmId = way.Id,
                OsmType = "way",
            });
        }
        float total = 0;
        for (int i = 1; i < targets.Count; i++)
            total += targets[i - 1].WorldPos.DistanceTo(targets[i].WorldPos);
        return new Quest
        {
            Type = "patrol",
            Title = $"Патрулирование: {name}",
            Description = $"Последовательно пройдите {steps} точек над маршрутом " +
                          $"(радиус 30 м). Длина ~{total / 1000f:F1} км.",
            Targets = targets,
            Radius = 30f,
            TimeLimitSec = total / 9f + 120f,
            WindSpeed = MathF.Min(3f + level * 0.8f, 13f),
            WindDirRad = rng.NextSingle() * MathF.PI * 2f,
        };
    }

    private static Quest GenRace(List<(OsmWay way, float length)> roads, OsmGeoFrame frame,
        Func<float, float, float> ground, int level, Random rng)
    {
        if (roads.Count == 0) return null;
        var (way, _) = roads[rng.Next(roads.Count)];
        int gates = Math.Clamp(6 + level, 6, 12);
        var targets = new List<QuestTarget>();
        int n = way.Geometry.Length;
        for (int s = 0; s < gates; s++)
        {
            int idx = (int)MathF.Round(s * (n - 1) / (float)(gates - 1));
            idx = Math.Clamp(idx, 0, n - 1);
            var g = way.Geometry[idx];
            var (x, z) = frame.ToWorld(g[0], g[1]);
            targets.Add(new QuestTarget
            {
                Name = $"ворота {s + 1}",
                Kind = "road",
                WorldPos = new Vector3(x, ground(x, z) + 22f, z),
                OsmId = way.Id,
                OsmType = "way",
            });
        }
        float total = 0;
        for (int i = 1; i < targets.Count; i++)
            total += targets[i - 1].WorldPos.DistanceTo(targets[i].WorldPos);
        return new Quest
        {
            Type = "race",
            Title = "Трасса на скорость",
            Description = $"Пройдите {gates} ворот последовательно на минимальное " +
                          $"время. Спорт-режим (Shift) разрешён.",
            Targets = targets,
            Radius = 28f,
            TimeLimitSec = 0f,
            WindSpeed = MathF.Min(2f + level * 0.6f, 10f),
            WindDirRad = rng.NextSingle() * MathF.PI * 2f,
        };
    }

    // ------------------------------------------------------------------
    // Боевые миссии (v0.89): цели из состояний зданий CombatDirector
    // ------------------------------------------------------------------

    /// <summary>Кандидаты: разрешённые ROE здания подходящей площади в целости.
    /// Если тегированных разрешённых в регионе нет (малые города) — фолбэк на
    /// «чувствительные» (офисы/торговля/административные) с меньшим порогом
    /// площади. Запрещённые (жилые/социальные) не берутся никогда.</summary>
    private static List<BuildingDamage> StrikeCandidates(CombatDirector combat,
        float minArea, float maxArea)
    {
        var res = new List<BuildingDamage>();
        foreach (var st in combat.States)
        {
            if (st.Roe != RoeClass.Allowed) continue;
            if (st.AreaM2 < minArea || st.AreaM2 > maxArea) continue;
            if (st.Stage > 0) continue;                    // уже повреждено
            res.Add(st);
        }
        if (res.Count > 0) return res;
        float low = MathF.Min(minArea, 200f);              // фолбэк-порог
        foreach (var st in combat.States)
        {
            if (st.Roe != RoeClass.Sensitive) continue;
            if (st.Category is BldCategory.Residential or BldCategory.Unknown) continue;
            if (st.AreaM2 < low || st.AreaM2 > maxArea) continue;
            if (st.Stage > 0) continue;
            res.Add(st);
        }
        return res;
    }

    private static QuestTarget TargetOf(BuildingDamage st, Func<float, float, float> ground,
        string kindName)
    {
        var (x, z) = st.Centroid;
        return new QuestTarget
        {
            Name = $"{kindName} «{st.NameRu}»",
            Kind = "building",
            WorldPos = new Vector3(x, ground(x, z), z),
            OsmId = st.WayId,
            OsmType = "way",
        };
    }

    /// <summary>Охрана цели: ПВО с уровня 3 (вероятность растёт), РЭБ с уровня 4.
    /// Сайт ПВО ставится у цели, зона РЭБ — на полпути между базой и целью.</summary>
    private static (AaaSite aaa, EwZone ew) AttachThreats(CombatDirector combat,
        Vector3 targetCenter, Vector3 homePos, int level, Random rng)
    {
        AaaSite aaa = null;
        EwZone ew = null;
        if (level >= 3 && rng.NextSingle() < 0.25f + 0.12f * (level - 3))
        {
            double a = rng.NextDouble() * Math.Tau;
            float off = 30f + (float)rng.NextDouble() * 50f;
            var pos = targetCenter + new Vector3(
                MathF.Sin((float)a) * off, 0f, MathF.Cos((float)a) * off);
            float range = 180f + 20f * level;
            aaa = new AaaSite(pos,
                MathF.Min(range, 320f),
                MathF.Max(3.5f, 6.5f - 0.3f * level),
                MathF.Min(22f, 12f + 1.6f * level));
        }
        if (level >= 4 && rng.NextSingle() < 0.45f)
        {
            var mid = (targetCenter + homePos) * 0.5f;
            float rr = 140f + 25f * level;
            ew = new EwZone(mid, MathF.Min(rr, 340f));
        }
        return (aaa, ew);
    }

    private static Quest GenStrikeAdjust(CombatDirector combat,
        Func<float, float, float> ground, int level, Random rng, HashSet<long> used)
    {
        var cands = StrikeCandidates(combat, 350f, 6000f)
            .Where(c => !used.Contains(c.WayId)).ToList();
        if (cands.Count == 0) return null;
        var st = cands[rng.Next(cands.Count)];
        used.Add(st.WayId);
        var (aaa, ew) = AttachThreats(combat, new Vector3(st.Centroid.x, st.TopY, st.Centroid.z),
            combat.HomePad, level, rng);
        bool night = level >= 5 && rng.NextSingle() < 0.2f;
        var q = new Quest
        {
            Type = "strike",
            Title = $"Корректировка огня: {st.NameRu}",
            Description = "Выявите цель (снимок 30–180 м), вызовите артиллерию (F) " +
                          "и после залпа оцените результат (снимок BDA).",
            Targets = { TargetOf(st, ground, "цель") },
            Radius = 90f,
            TimeLimitSec = 260f + 25f * level,
            WindSpeed = MathF.Min(2f + level * 0.7f, 12f),
            WindDirRad = rng.NextSingle() * MathF.PI * 2f,
            Night = night,
            PhotoMinAgl = 30f,
            PhotoMaxAgl = 180f,
            Combat = new CombatSpec
            {
                TargetWays = { st.WayId },
                TargetCenter = new Vector3(st.Centroid.x, st.TopY, st.Centroid.z),
                StrikesPlanned = 3,
                Aaa = aaa,
                Ew = ew,
            },
        };
        return q;
    }

    private static Quest GenBombing(CombatDirector combat,
        Func<float, float, float> ground, int level, Random rng, HashSet<long> used)
    {
        var cands = StrikeCandidates(combat, 250f, 5200f)
            .Where(c => !used.Contains(c.WayId)).ToList();
        if (cands.Count == 0) return null;
        int want = Math.Min(1 + (level >= 5 ? 1 : 0), cands.Count);
        var picked = new List<BuildingDamage>();
        for (int a = 0; a < 80 && picked.Count < want; a++)
        {
            var c = cands[rng.Next(cands.Count)];
            if (picked.Contains(c)) continue;
            // цели не сливаются: разлёт ≥ 160 м
            if (picked.All(p => MathF.Sqrt((p.Centroid.x - c.Centroid.x) * (p.Centroid.x - c.Centroid.x)
                    + (p.Centroid.z - c.Centroid.z) * (p.Centroid.z - c.Centroid.z)) > 160f))
                picked.Add(c);
        }
        if (picked.Count == 0) return null;
        bool heavy = picked.All(p => p.AreaM2 >= 1600f);
        var ammoId = heavy ? AmmoCatalog.BombHe : AmmoCatalog.BombSmall;
        float path = 0f;
        var prev = combat.HomePad;
        var targets = new List<QuestTarget>();
        foreach (var st in picked)
        {
            used.Add(st.WayId);
            var t = TargetOf(st, ground, "склад-цель");
            targets.Add(t);
            path += prev.DistanceTo(t.WorldPos);
            prev = t.WorldPos;
        }
        var (aaa, ew) = AttachThreats(combat,
            new Vector3(picked[0].Centroid.x, picked[0].TopY, picked[0].Centroid.z),
            combat.HomePad, level, rng);
        bool night = level >= 6 && rng.NextSingle() < 0.2f;
        return new Quest
        {
            Type = "bombing",
            Title = heavy ? "Бомбометание (тяжёлые цели)" : "Бомбометание",
            Description = $"Сбросьте {AmmoCatalog.NameOf(ammoId)} (F) с высоты 40–160 м " +
                          $"и уничтожьте {picked.Count} цели. Прицел учитывает ветер.",
            Targets = targets,
            Radius = 90f,
            TimeLimitSec = path / 6f + 220f,
            WindSpeed = MathF.Min(2f + level * 0.6f, 11f),
            WindDirRad = rng.NextSingle() * MathF.PI * 2f,
            Night = night,
            PhotoMinAgl = 20f,
            PhotoMaxAgl = 200f,
            Combat = new CombatSpec
            {
                AmmoId = ammoId,
                TargetWays = picked.Select(p => p.WayId).ToList(),
                TargetCenter = new Vector3(picked[0].Centroid.x, picked[0].TopY, picked[0].Centroid.z),
                Aaa = aaa,
                Ew = ew,
            },
        };
    }

    private static Quest GenKamikaze(CombatDirector combat,
        Func<float, float, float> ground, int level, Random rng, HashSet<long> used)
    {
        var cands = StrikeCandidates(combat, 180f, 1800f)
            .Where(c => !used.Contains(c.WayId)).ToList();
        if (cands.Count == 0) return null;
        var st = cands[rng.Next(cands.Count)];
        used.Add(st.WayId);
        var (aaa, ew) = AttachThreats(combat, new Vector3(st.Centroid.x, st.TopY, st.Centroid.z),
            combat.HomePad, level, rng);
        return new Quest
        {
            Type = "kamikaze",
            Title = $"FPV-камикадзе: {st.NameRu}",
            Description = "Односторонний полёт на раме «Стриж»: разгон, подлёт к цели, " +
                          "F — детонация. Рама расходуется безвозвратно.",
            Targets = { TargetOf(st, ground, "цель") },
            Radius = 80f,
            TimeLimitSec = 300f + 15f * level,
            WindSpeed = MathF.Min(2f + level * 0.6f, 11f),
            WindDirRad = rng.NextSingle() * MathF.PI * 2f,
            PhotoMinAgl = 10f,
            PhotoMaxAgl = 200f,
            Combat = new CombatSpec
            {
                AmmoId = AmmoCatalog.FpvFrame,
                TargetWays = { st.WayId },
                TargetCenter = new Vector3(st.Centroid.x, st.TopY, st.Centroid.z),
                Aaa = aaa,
                Ew = ew,
            },
        };
    }

    // frame передаётся во все генераторы параметром — статического
    // связывания не требуется.

    private static List<QuestTarget> Merge(List<QuestTarget> a, List<QuestTarget> b)
    {
        var r = new List<QuestTarget>(a);
        r.AddRange(b);
        return r;
    }
}
