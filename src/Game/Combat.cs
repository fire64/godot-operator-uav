using Godot;
using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// Боевое ядро «Оператора БПЛА» (v0.89) — чистая C#-логика без Godot-узлов,
/// покрытая численным самотестом:
/// — <see cref="AmmoCatalog"/>: боеприпасы (бомбы, FPV-рамы, дымы), цены/эффекты;
/// — <see cref="BombBallistics"/>: полёт бомбы (гравитация + квадратичное
///   сопротивление по ВОЗДУШНОЙ скорости — ветер сносит бомбу) и предсказание
///   точки падения для бомбового прицела (детерминировано);
/// — <see cref="BuildingClassifier"/>: классификация зданий по тегам OSM
///   (категория + класс правил применения ROE + человеческое имя);
/// — <see cref="BuildingDamage"/>: прочность и стадии повреждений
///   (целое → повреждено → разрушено) — «руина» = пониженная коллизия;
/// — <see cref="StrikeEvaluator"/>: применение боеприпаса по точке взрыва —
///   кому достался урон, побочный ущерб, оценка жертв и вердикт (текст,
///   штраф, репутация);
/// — <see cref="ThreatModel"/>: стрелковое ПВО (накопление поражения под
///   огнём) и зоны РЭБ (проверка точки на подавление GPS/видеолинка).
/// </summary>
public static class AmmoCatalog
{
    public const string BombSmall = "bomb_small";   // ФАБ-мини: лёгкая, дешёвая
    public const string BombHe = "bomb_he";         // ФАБ-100: тяжёлая, против укреплённых
    public const string FpvFrame = "frame_fpv";     // одноразовая FPV-рама-камикадзе
    public const string SmokeGrenade = "smoke_grenade";  // дымовая завеса (без урона)

    public static readonly (string id, string name, string desc, int price,
        float damage, float radius, int perBuy, int minLevel)[] Ammo =
    {
        (BombSmall, "ФАБ-мини", "Лёгкая бомба: урон 60, радиус 10 м", 120, 60f, 10f, 2, 1),
        (BombHe, "ФАБ-100", "Тяжёлая бомба: урон 110, радиус 18 м", 320, 110f, 18f, 1, 3),
        (FpvFrame, "FPV-рама «Стриж»", "Одноразовый дрон-камикадзе: урон 90, радиус 12 м",
            150, 90f, 12f, 1, 4),
        (SmokeGrenade, "Дымовая кассета", "Завеса без урона: радиус 8 м (съёмка/маскировка)",
            60, 0f, 8f, 2, 1),
    };

    public static (string id, string name, string desc, int price, float damage,
        float radius, int perBuy, int minLevel) Find(string id)
    {
        foreach (var a in Ammo)
            if (a.id == id) return a;
        return ("?", "?", "?", 0, 0f, 0f, 0, 1);
    }

    public static string NameOf(string id) => Find(id).name;
}

/// <summary>Баллистика сбрасываемых боеприпасов. Чистая математика:
/// детерминизм и совпадение предсказания с симуляцией проверяет самотест.</summary>
public static class BombBallistics
{
    public const float Gravity = 9.81f;
    /// <summary>Коэффициент сопротивления бомбы (1/м): лёгкая сносится сильнее.</summary>
    public static float DragOf(string ammo) => ammo switch
    {
        AmmoCatalog.BombHe => 0.004f,      // тяжёлая — ветер почти не берёт
        AmmoCatalog.FpvFrame => 0.002f,    // рама летит по инерции
        _ => 0.012f,                       // ФАБ-мини
    };

    /// <summary>Один шаг полёта бомбы: скорость относительно ветра → торможение.
    /// Возвращает новую позицию/скорость (dt ≤ 0.05).</summary>
    public static (Vector3 pos, Vector3 vel) Step(Vector3 pos, Vector3 vel,
        Vector2 wind, string ammo, float dt)
    {
        float g = Gravity;
        Vector3 rel = new(vel.X - wind.X, vel.Y, vel.Z - wind.Y);
        float relSpeed = rel.Length();
        Vector3 accel = new(0f, -g, 0f);
        if (relSpeed > 0.01f)
            accel -= rel * (DragOf(ammo) * relSpeed);
        vel += accel * dt;
        pos += vel * dt;
        return (pos, vel);
    }

    /// <summary>Предсказание точки падения (бомбовый прицел): интегрируем полёт
    /// от точки сброса до поверхности topY. maxT — страховка от вечного цикла.
    /// Использует тот же Step, что и реальная бомба в GameRoot → прицел честный.</summary>
    public static (Vector3 impact, float time, int steps) PredictImpact(
        Vector3 dropPos, Vector3 dropVel, Vector2 wind, string ammo, float topY,
        float dt = 0.05f, float maxT = 30f)
    {
        var (pos, vel) = (dropPos, dropVel);
        float t = 0f;
        int steps = 0;
        while (t < maxT && steps < 2000)
        {
            (pos, vel) = Step(pos, vel, wind, ammo, dt);
            t += dt;
            steps++;
            if (pos.Y <= topY)
                return (pos, t, steps);
        }
        return (pos, t, steps);
    }

    /// <summary>Начальная скорость бомбы = скорость дрона (сброс без толчка).</summary>
    public static Vector3 DropVelocity(Vector3 droneVel) => droneVel;
}

/// <summary>Категории зданий для ROE и вердиктов.</summary>
public enum BldCategory
{
    Unknown, Residential, Kindergarten, School, Hospital, Church,
    Industrial, Warehouse, Office, Commercial, Military, Infrastructure,
}

/// <summary>Класс правил применения (ROE).</summary>
public enum RoeClass { Allowed, Sensitive, Forbidden }

/// <summary>Классификатор зданий по тегам OSM: категория, ROE, имя.</summary>
public static class BuildingClassifier
{
    public static (BldCategory cat, RoeClass roe, string nameRu) Classify(
        IReadOnlyDictionary<string, string> tags)
    {
        string name = tags.TryGetValue("name", out string n) && n.Length > 1
            ? n : null;
        string am = tags.GetValueOrDefault("amenity", "");
        string bl = tags.GetValueOrDefault("building", "");
        string bu = tags.GetValueOrDefault("building:type", "");
        string use = tags.GetValueOrDefault("building:use", "");
        string shop = tags.GetValueOrDefault("shop", "");
        string man = tags.GetValueOrDefault("man_made", "");
        string mil = tags.GetValueOrDefault("military", "");
        bool isIndustrialTag = tags.ContainsKey("industrial");
        bool isMilTag = tags.ContainsKey("military");

        // Военные объекты — разрешённая цель
        if (mil is "bunker" or "checkpoint" or "barracks" or "depot" or "naval_base"
                or "airfield" or "range" || isMilTag)
            return (BldCategory.Military, RoeClass.Allowed, name ?? "военный объект");

        // Общественные/социальные — запрещённые
        switch (am)
        {
            case "kindergarten": return (BldCategory.Kindergarten, RoeClass.Forbidden, name ?? "детский сад");
            case "school": return (BldCategory.School, RoeClass.Forbidden, name ?? "школа");
            case "hospital": case "clinic": case "doctors":
                return (BldCategory.Hospital, RoeClass.Forbidden, name ?? "больница");
            case "place_of_worship": return (BldCategory.Church, RoeClass.Forbidden, name ?? "храм");
            case "police": case "fire_station": case "townhall": case "courthouse":
                return (BldCategory.Infrastructure, RoeClass.Sensitive, name ?? "административное здание");
            case "university": case "college": case "library":
                return (BldCategory.School, RoeClass.Forbidden, name ?? "учебное заведение");
        }

        // Промышленность и склады — разрешённые
        if (bl == "industrial" || use == "industrial" || bu == "industrial" ||
            man == "works" || isIndustrialTag)
            return (BldCategory.Industrial, RoeClass.Allowed, name ?? "промышленное здание");
        if (bl == "warehouse" || use == "warehouse" || bl == "shed" &&
            (man == "storage_tank" || tags.ContainsKey("storage")))
            return (BldCategory.Warehouse, RoeClass.Allowed, name ?? "склад");
        if (tags.GetValueOrDefault("storage", "") == "tank" || man == "storage_tank")
            return (BldCategory.Warehouse, RoeClass.Allowed, "резервуар");

        // Коммерция/офисы — чувствительные
        if (bl == "office" || use == "office" || bu == "office" || bl == "commercial")
            return (BldCategory.Office, RoeClass.Sensitive, name ?? "офисное здание");
        if (shop.Length > 0 || bl == "retail" || use == "retail" || bl == "kiosk")
            return (BldCategory.Commercial, RoeClass.Sensitive, name ?? "торговое здание");
        if (bl == "civic" || bl == "public" || bl == "government")
            return (BldCategory.Infrastructure, RoeClass.Sensitive, name ?? "общественное здание");

        // Остальное с явным building-тегом — жилой сектор по умолчанию
        if (bl.Length > 0 || bu.Length > 0)
            return (BldCategory.Residential, RoeClass.Forbidden, name ?? "жилой дом");
        return (BldCategory.Unknown, RoeClass.Sensitive, name ?? "здание");
    }

    /// <summary>Краткая подпись категории для HUD/вердикта.</summary>
    public static string CatLabel(BldCategory c) => c switch
    {
        BldCategory.Residential => "жилой дом",
        BldCategory.Kindergarten => "детский сад",
        BldCategory.School => "учебное заведение",
        BldCategory.Hospital => "медицинское учреждение",
        BldCategory.Church => "храм",
        BldCategory.Industrial => "промышленное здание",
        BldCategory.Warehouse => "склад",
        BldCategory.Office => "офисное здание",
        BldCategory.Commercial => "торговое здание",
        BldCategory.Military => "военный объект",
        BldCategory.Infrastructure => "административное здание",
        _ => "здание",
    };
}

/// <summary>Расчёт точки входа (влетаемая пробоина для FPV). Чистые
/// функции — самотест.</summary>
public static class EntryFinder
{
    /// <summary>Точка входа в здание: ребро следа, обращённое к направлению
    /// подхода (от базы к цели), на высоте «окна первого этажа». Возвращает
    /// позицию, внешнюю нормаль стены (для ориентации пробоины) и высоту.
    /// poly — замкнутый след в мировых метрах.</summary>
    public static (Vector3 pos, Vector3 normal, float height) EntryWindow(
        (float x, float z)[] poly, float groundY, float topY, Vector2 approachDir)
    {
        if (poly == null || poly.Length < 3)
            return (new Vector3(0, groundY + 3f, 0), new Vector3(0, 0, -1), 3f);

        // Центроид — чтобы нормаль ребра смотрела НАРУЖУ
        float cx = 0, cz = 0;
        foreach (var p in poly) { cx += p.x; cz += p.z; }
        cx /= poly.Length;
        cz /= poly.Length;

        Vector2 dir = approachDir.Length() > 0.01f
            ? approachDir.Normalized()
            : new Vector2(0, -1);

        float bestDot = float.MinValue;
        Vector3 bestPos = new Vector3(cx, 0f, cz);
        Vector3 bestNormal = new Vector3(0, 0, -1);
        int n = poly.Length;
        for (int i = 0; i < n; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % n];
            float mx = (a.x + b.x) * 0.5f;
            float mz = (a.z + b.z) * 0.5f;
            // Нормаль ребра (перпендикуляр), наружу от центроида
            float nx = b.z - a.z;
            float nz = -(b.x - a.x);
            float len = MathF.Sqrt(nx * nx + nz * nz);
            if (len < 1e-5f) continue;
            nx /= len; nz /= len;
            if ((mx - cx) * nx + (mz - cz) * nz < 0) { nx = -nx; nz = -nz; }
            float d = nx * dir.X + nz * dir.Y;
            if (d > bestDot)
            {
                bestDot = d;
                bestNormal = new Vector3(nx, 0f, nz);
                bestPos = new Vector3(mx, 0f, mz);
            }
        }

        // Высота «окна»: 35 % высоты стены, зажата 2.2–5 м над землёй
        float wallH = MathF.Max(topY - groundY, 3f);
        float h = Math.Clamp(wallH * 0.35f, 2.2f, 5f);
        return (new Vector3(bestPos.X, groundY + h, bestPos.Z), bestNormal, h);
    }

    /// <summary>Точка внутри следа на глубину `depth` м от входа (по нормали
    /// внутрь) — цель захода FPV перед подрывом.</summary>
    public static Vector3 InsidePoint(Vector3 entry, Vector3 outwardNormal, float depth) =>
        entry - new Vector3(outwardNormal.X, 0f, outwardNormal.Z) * depth;
}

/// <summary>Состояние повреждений одного здания. Прочность зависит от площади
/// следа: крупный ангар (≥ 2000 м²) лёгкой бомбой не берётся (только повреждается).
/// Стадии: 0 целое → 1 повреждено → 2 разрушено (коллизия понижается до 45 %).</summary>
public sealed class BuildingDamage
{
    public const float DestroyedTopK = 0.45f;

    public long WayId;
    public float AreaM2;
    public BldCategory Category;
    public RoeClass Roe;
    public string NameRu;
    public float Hp;            // 0..MaxHp
    public float TopY;          // исходная крыша (мировая)

    /// <summary>След здания (мировые метры) и центроид — для расчёта
    /// дистанции до взрыва и постановки руин. Заполняется CombatDirector.</summary>
    public (float x, float z)[] Poly;
    public (float x, float z) Centroid;

    public float MaxHp => HealthOf(AreaM2);
    public int Stage => Hp <= 0f ? 2 : Hp < MaxHp * 0.6f ? 1 : 0;
    public bool Destroyed => Stage == 2;
    public bool Damaged => Stage >= 1;

    public static float HealthOf(float areaM2) =>
        Math.Clamp(60f + areaM2 * 0.02f, 60f, 130f);

    public BuildingDamage(long wayId, float areaM2, BldCategory cat, RoeClass roe,
        string nameRu, float topY)
    {
        WayId = wayId;
        AreaM2 = areaM2;
        Category = cat;
        Roe = roe;
        NameRu = nameRu;
        TopY = topY;
        Hp = MaxHp;
    }

    /// <summary>Применить урон (клип до 0..MaxHp). Возвращает новую стадию.</summary>
    public int ApplyDamage(float dmg)
    {
        Hp = Math.Clamp(Hp - dmg, 0f, MaxHp);
        return Stage;
    }
}

/// <summary>Итог применения боеприпаса: что пострадало и вердикт.</summary>
public sealed class StrikeResult
{
    public bool TargetHit;
    public bool TargetDestroyed;
    public List<string> Collateral = new();     // «повреждён склад (12 м от эпицентра)»
    public List<string> ForbiddenHit = new();   // попадания по запрещённым
    public int Casualties;                      // 0 нет · 1 раненые · 2 погибшие · 3 много погибших
    /// <summary>Жертвы вне основной цели (согласованный удар по цели сам по себе
    /// миссию не проваливает — проваливают запрещённые объекты и соседи).</summary>
    public int NonTargetCasualties;
    /// <summary>Взрыв внутри следа цели (FPV-подрыв изнутри): урон ×1.25,
    /// стены гасят удар по соседям.</summary>
    public bool InsideHit;
    public string VerdictTitle;
    public string VerdictText;
    public int ReputationDelta;                 // может быть 0 у чистого попадания
    public int MoneyFine;                       // штраф (0 — нет)
    public bool Roebreak => ForbiddenHit.Count > 0 || NonTargetCasualties >= 2;
}

/// <summary>Оценка жертв и вердикты (ROE). Чистые функции — самотест.</summary>
public static class StrikeEvaluator
{
    /// <summary>Оценка жертв по категории, площади, времени суток и удалению
    /// от эпицентра. Ночь снижает людность, большие дистанции — тоже.</summary>
    public static int Casualties(BldCategory cat, float areaM2, bool night, float distToBlast)
    {
        if (distToBlast > 40f) return 0;
        // Базовая людность категории (0..1) × площадь × время
        float occupancy = cat switch
        {
            BldCategory.Kindergarten => 0.9f,
            BldCategory.School => 0.8f,
            BldCategory.Hospital => 0.85f,
            BldCategory.Church => 0.6f,
            BldCategory.Residential => 0.7f,
            BldCategory.Commercial => 0.5f,
            BldCategory.Office => 0.45f,
            BldCategory.Infrastructure => 0.35f,
            BldCategory.Industrial => 0.25f,
            BldCategory.Warehouse => 0.08f,
            BldCategory.Military => 0.05f,
            _ => 0.2f,
        };
        if (night) occupancy *= 0.35f;
        float load = occupancy * MathF.Sqrt(MathF.Max(areaM2, 20f));
        float prox = 1f - Math.Clamp(distToBlast / 40f, 0f, 1f);
        float score = load * prox;
        if (score < 1.5f) return 0;       // пустое/маленькое — обошлось
        if (score < 4f) return 1;         // раненые
        if (score < 10f) return 2;        // погибшие
        return 3;                          // массовые
    }

    /// <summary>Применение боеприпаса по точке взрыва: урон с ослаблением по
    /// удалению от следа, стадии, побочный ущерб, запрещённые цели, оценка
    /// жертв и вердикт. Полностью чистая функция — покрыта самотестом.
    /// kamikaze: попадание по следу засчитывается точнее (подлёт к цели).</summary>
    public static StrikeResult ApplyBlast(Vector3 blast, float baseDmg, float radius,
        long targetWayId, IReadOnlyList<BuildingDamage> buildings, bool night,
        bool kamikaze = false)
    {
        var r = new StrikeResult();
        BuildingDamage target = null;
        foreach (var b in buildings)
            if (b.WayId == targetWayId) { target = b; break; }
        // Подрыв внутри следа цели (FPV влетел через пробоину): урон ×1.25
        bool insideTarget = target != null &&
            WorldCollision.PointInPoly(target.Poly, blast.X, blast.Z);

        foreach (var b in buildings)
        {
            float dist = DistToPoly(blast, b.Poly, b.Centroid);
            if (dist > radius) continue;
            if (b.Destroyed) continue;
            bool isTarget = targetWayId != 0 && b.WayId == targetWayId;
            float falloff = Math.Clamp(1f - 0.75f * dist / MathF.Max(radius, 1f), 0.25f, 1f);
            float dmg = baseDmg * falloff * (isTarget && insideTarget ? 1.25f : 1f);
            int stageBefore = b.Stage;
            int stageAfter = b.ApplyDamage(dmg);
            if (stageAfter == stageBefore) continue;

            // kamikaza: у цели урон до последней точки — подлёт в упор
            if (isTarget) r.TargetHit = true;
            if (isTarget && insideTarget) r.InsideHit = true;
            if (b.Destroyed)
            {
                if (isTarget) r.TargetDestroyed = true;
                else r.Collateral.Add($"{BuildingClassifier.CatLabel(b.Category)} «{b.NameRu}» (разрушен)");
            }
            else
            {
                if (!isTarget)
                    r.Collateral.Add($"{BuildingClassifier.CatLabel(b.Category)} «{b.NameRu}» " +
                                     $"({MathF.Max(1f, dist):F0} м от эпицентра)");
            }
            if (b.Roe == RoeClass.Forbidden && (isTarget || stageAfter > stageBefore))
                r.ForbiddenHit.Add(BuildingClassifier.CatLabel(b.Category));

            // Жертвы: худшая оценка по задетым зданиям; отдельно — вне цели
            int cas = Casualties(b.Category, b.AreaM2, night, MathF.Max(0f, dist - 4f));
            r.Casualties = Math.Max(r.Casualties, cas);
            if (!isTarget)
                r.NonTargetCasualties = Math.Max(r.NonTargetCasualties, cas);
        }

        // Цель задета, но не изменила стадию? (ослабший удар — уже учтён выше)
        if (targetWayId != 0 && !r.TargetHit && target != null &&
            DistToPoly(blast, target.Poly, target.Centroid) <= radius * 0.55f && kamikaze)
            r.TargetHit = true;

        Verdict(r, target?.NameRu, target?.Category ?? BldCategory.Unknown,
            r.TargetDestroyed, targetWayId != 0);
        return r;
    }

    /// <summary>Расстояние точки до следа здания: 0 внутри, иначе до ближайшего
    /// ребра (м). Полигон может быть незамкнут — ребро между последней и первой.</summary>
    public static float DistToPoly(Vector3 p, (float x, float z)[] poly,
        (float x, float z) centroid)
    {
        if (poly == null || poly.Length < 3)
            return new Vector2(p.X, p.Z).DistanceTo(new Vector2(centroid.x, centroid.z));
        float px = p.X, pz = p.Z;
        if (WorldCollision.PointInPoly(poly, px, pz)) return 0f;
        float best = float.MaxValue;
        int n = poly.Length;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            var a = poly[j];
            var b = poly[i];
            // дистанция до отрезка ab
            float ax = b.x - a.x, az = b.z - a.z;
            float lenSq = ax * ax + az * az;
            float t = lenSq > 1e-9f
                ? Math.Clamp(((px - a.x) * ax + (pz - a.z) * az) / lenSq, 0f, 1f)
                : 0f;
            float dx = px - (a.x + ax * t);
            float dz = pz - (a.z + az * t);
            float d = MathF.Sqrt(dx * dx + dz * dz);
            if (d < best) best = d;
        }
        return best;
    }

    /// <summary>Вердикт по результату удара: текст для игрока, штраф, репутация.
    /// targetName/targetCat — свойства главной цели (null — свободный сброс).</summary>
    public static StrikeResult Verdict(StrikeResult r, string targetName,
        BldCategory targetCat, bool targetWasDestroyed, bool missionQuest)
    {
        string target = targetName ?? "цель";
        string catRu = BuildingClassifier.CatLabel(targetCat);

        // 1. Попадания по запрещённым (жилой сектор/социальные) — жёстко
        foreach (string f in r.ForbiddenHit)
        {
            r.ReputationDelta -= 10 + 6 * r.Casualties;
            r.MoneyFine += 200 + 150 * r.Casualties;
        }
        // 2. Побочный ущерб без запрещённых — умеренно
        if (r.ForbiddenHit.Count == 0 && r.Collateral.Count > 0)
        {
            r.ReputationDelta -= 3 * r.Collateral.Count;
            r.MoneyFine += 60 * r.Collateral.Count;
        }
        // 3. Жертвы усиливают штраф
        if (r.Casualties >= 2)
        {
            r.MoneyFine += 120 * (r.Casualties - 1) * Math.Max(1, r.ForbiddenHit.Count);
            if (r.ForbiddenHit.Count == 0)
                r.ReputationDelta -= 6 * (r.Casualties - 1);
        }
        else if (r.Casualties == 1 && r.ForbiddenHit.Count > 0)
            r.ReputationDelta -= 3;

        // Текст
        if (r.ForbiddenHit.Count > 0)
        {
            r.VerdictTitle = missionQuest ? "МИССИЯ ПРОВАЛЕНА" : "НАРУШЕНИЕ ПРАВИЛ";
            string first = r.ForbiddenHit[0];
            string cas = r.Casualties switch
            {
                0 => "обошлось без жертв",
                1 => "есть раненые среди гражданских",
                2 => "погибли гражданские",
                _ => "многочисленные жертвы среди гражданских",
            };
            r.VerdictText = $"В результате удара повреждён {first}. {cas}. " +
                            $"Штраф {r.MoneyFine} ₽, репутация {r.ReputationDelta:+#;-#;0}.";
        }
        else if (r.TargetHit && targetWasDestroyed)
        {
            r.VerdictTitle = missionQuest ? "ЦЕЛЬ УНИЧТОЖЕНА" : "ПОПАДАНИЕ";
            string inside = r.InsideHit
                ? " Внутренний подрыв — стены смягчили удар по соседям." : "";
            r.VerdictText = r.Collateral.Count > 0
                ? $"{catRu} «{target}» уничтожен(а).{inside} Побочный ущерб: {string.Join("; ", r.Collateral)}. " +
                  $"Репутация {r.ReputationDelta:+#;-#;0}, штраф {r.MoneyFine} ₽."
                : $"{catRu} «{target}» уничтожен(а), гражданские объекты не задеты.{inside} Чистая работа!";
        }
        else if (r.TargetHit)
        {
            r.VerdictTitle = "ЦЕЛЬ ПОВРЕЖДЕНА";
            string inside = r.InsideHit ? " Подрыв изнутри." : "";
            r.VerdictText = r.Collateral.Count > 0
                ? $"{catRu} «{target}» повреждён(а);{inside} рядом задето: {string.Join("; ", r.Collateral)}."
                : $"{catRu} «{target}» повреждён(а){inside} — добейте или смените боеприпас.";
        }
        else if (r.Collateral.Count > 0)
        {
            r.VerdictTitle = "ПРОМАХ";
            r.VerdictText = $"Цель не задета, повреждено постороннее: {string.Join("; ", r.Collateral)}. " +
                            $"Репутация {r.ReputationDelta:+#;-#;0}.";
        }
        else
        {
            r.VerdictTitle = "ПРОМАХ";
            r.VerdictText = "Взрыв пришёлся в пустоту — цель не пострадала.";
        }
        return r;
    }
}

/// <summary>Сайт стрелкового ПВО: реагирует не мгновенно (реакция оператора),
/// под огнём дрон копирует повреждения → при нуле целостности сбивается.</summary>
public sealed class AaaSite
{
    public Vector3 Pos;
    public float RangeM = 220f;
    public float ReactionSec = 5f;      // время до первого выстрела
    public float DamagePerShot = 18f;   // целостность дрона 0..100
    public float AccHeat;               // накопленное «нахождение под огнём»

    public AaaSite(Vector3 pos, float range, float reaction, float dmgPerShot)
    {
        Pos = pos;
        RangeM = range;
        ReactionSec = reaction;
        DamagePerShot = dmgPerShot;
    }

    /// <summary>Тик угрозы: dt в зоне обстрела → накопление, вне — остывание.
    /// concealed (v0.91): дрон в дымовой завесе — стрелки теряют цель: жара
    /// остывает и выстрелов нет. Возвращает true, если произведён выстрел.</summary>
    public bool Tick(float dt, Vector3 dronePos, ref float integrity,
        bool concealed = false)
    {
        float dist = new Vector2(dronePos.X - Pos.X, dronePos.Z - Pos.Z).Length();
        bool inRange = dist <= RangeM && !concealed;
        float prev = AccHeat;
        AccHeat = Math.Clamp(AccHeat + (inRange ? dt : -dt * 2f), 0f, 60f);
        if (inRange && prev < ReactionSec && AccHeat >= ReactionSec)
        {
            // выстрел: урон с расстоянием падает
            float falloff = 1f - 0.5f * Math.Clamp((dist - RangeM * 0.5f) / (RangeM * 0.5f), 0f, 1f);
            integrity = MathF.Max(0f, integrity - DamagePerShot * falloff);
            return true;
        }
        // последующие выстрелы каждые ~1.2 с пока под огнём
        if (inRange && prev >= ReactionSec)
        {
            _nextShot -= dt;
            if (_nextShot <= 0f)
            {
                _nextShot = 1.2f;
                float falloff = 1f - 0.5f * Math.Clamp((dist - RangeM * 0.5f) / (RangeM * 0.5f), 0f, 1f);
                integrity = MathF.Max(0f, integrity - DamagePerShot * falloff);
                return true;
            }
        }
        else if (!inRange)
            _nextShot = 0.8f;
        return false;
    }

    private float _nextShot = 0.8f;
    public bool UnderFire => AccHeat >= ReactionSec;
}

/// <summary>Зона РЭБ: подавление GPS-удержания и видеолинка.</summary>
public sealed class EwZone
{
    public Vector3 Pos;
    public float RadiusM = 200f;

    public EwZone(Vector3 pos, float radiusM)
    {
        Pos = pos;
        RadiusM = radiusM;
    }

    public bool Jammed(Vector3 p) =>
        new Vector2(p.X - Pos.X, p.Z - Pos.Z).Length() <= RadiusM;
}

/// <summary>Целостность дрона (обстрел ПВО): 0 → принудительный краш.</summary>
public sealed class DroneIntegrity
{
    public float Value = 100f;
    public bool Dead => Value <= 0f;
    public bool Warning => Value <= 40f;
    public void Reset() => Value = 100f;
}

/// <summary>Полевой склад боеприпасов (v0.93.1): ящик у пада, развёртывается
/// на время боевой миссии. Приземление в радиусе 15 м — пополнение (лимит
/// задан RefillsLeft, исчерпан — склад убирается). Данные живут в
/// CombatDirector, пополнение — в GameRoot.</summary>
public sealed class SupplyCache
{
    public Vector3 Pos;
    public string AmmoId;
    public int RefillsLeft;

    /// <summary>Стартовый запас пополнений на миссию.</summary>
    public const int MaxRefills = 3;
    /// <summary>Единиц боеприпаса за одно пополнение.</summary>
    public const int UnitsPerRefill = 2;
    /// <summary>Радиус посадки для зачёта пополнения, м.</summary>
    public const float UseRadius = 15f;
    /// <summary>Расстояние от пада до ящика, м (сбоку от стартовой площадки).</summary>
    public const float DistanceFromPad = 120f;
}
