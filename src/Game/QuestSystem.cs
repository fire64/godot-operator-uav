using Godot;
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
    public string Type;                 // photo | delivery | search | patrol | race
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

    // --- Состояние выполнения ---
    public bool Active;
    public bool Done;
    public bool Failed;
    public int NextTarget;              // последовательные режимы (patrol/race)
    public float Elapsed;
    public float HoverProgress;
    public int PhotosTaken;
    public int GoldSilverBronze;        // race: 0/1/2/3

    public string ProgressText()
    {
        switch (Type)
        {
            case "photo":
                return $"Снимки: {PhotosTaken}/{Targets.Count}";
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
            default:
                return "";
        }
    }

    public QuestTarget CurrentTarget() =>
        Type is "patrol" or "race" or "delivery"
            ? (NextTarget < Targets.Count ? Targets[NextTarget] : null)
            : null;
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

    /// <summary>Здания с именем или адресом — центроид следа.</summary>
    public static List<QuestTarget> CollectBuildingTargets(OsmData osm, OsmGeoFrame frame,
        Func<float, float, float> ground, int cap = 500)
    {
        var res = new List<QuestTarget>();
        if (osm == null) return res;
        foreach (OsmWay w in osm.Ways)
        {
            var t = w.Tags;
            if (t == null || !t.ContainsKey("building") || w.Geometry == null ||
                w.Geometry.Length < 4) continue;
            string name = t.GetValueOrDefault("name", "");
            string street = t.GetValueOrDefault("addr:street", "");
            string house = t.GetValueOrDefault("addr:housenumber", "");
            if (name.Length < 2 && (street.Length < 2 || house.Length < 1)) continue;

            float cx = 0, cz = 0;
            foreach (var g in w.Geometry)
            {
                (float x, float z) = frame.ToWorld(g[0], g[1]);
                cx += x; cz += z;
            }
            cx /= w.Geometry.Length;
            cz /= w.Geometry.Length;
            string label = name.Length >= 2 ? name
                : t.GetValueOrDefault("addr:city", "") is { Length: > 0 } city
                    ? $"{street}, {house} ({city})"
                    : $"{street}, {house}";
            res.Add(new QuestTarget
            {
                Name = label,
                Kind = "building",
                WorldPos = new Vector3(cx, ground(cx, cz), cz),
                OsmId = w.Id,
                OsmType = "way",
            });
            if (res.Count >= cap) break;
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

    /// <summary>Линейка из `count` квестов под уровень. Детерминировано от seed.</summary>
    public static List<Quest> Generate(OsmData osm, OsmGeoFrame frame,
        Func<float, float, float> ground, int level, int seed, int count = 3)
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
            3 => new[] { "photo", "delivery", "patrol", "search", "race" },
            _ => new[] { "photo", "delivery", "search", "patrol", "race", "race" },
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

    private static Quest GenPhoto(List<QuestTarget> nodes, List<QuestTarget> builds,
        Func<float, float, float> ground, int level, Random rng, HashSet<long> used)
    {
        int count = Math.Min(2 + (level - 1) / 2, 5);
        var targets = new List<QuestTarget>();
        var pool = nodes.Count >= count ? nodes : builds;
        if (pool.Count < count) pool = Merge(nodes, builds);
        if (pool.Count < count) return null;

        var first = pool[rng.Next(pool.Count)];
        targets.Add(first);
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

    // frame передаётся во все генераторы параметром — статического
    // связывания не требуется.

    private static List<QuestTarget> Merge(List<QuestTarget> a, List<QuestTarget> b)
    {
        var r = new List<QuestTarget>(a);
        r.AddRange(b);
        return r;
    }
}
