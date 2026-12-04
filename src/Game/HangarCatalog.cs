using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace GodotOsmRender;

/// <summary>Предмет ангара: запчасть (тир), окраска или наклейка.</summary>
public sealed class HangarItem
{
    public string Id;
    public string Cat;          // motor | prop | battery | camera | paint | decal
    public string Name;
    public string Desc;
    public int Tier;            // для частей 0..3, для косметики 0
    public int Price;           // 0 — базовый (владеется с самого начала)
    public int MinLevel = 1;    // требуемый уровень пилота
}

/// <summary>
/// Каталог ангара (v0.88) — единственная точка истины по предметам,
/// ценам, требованиям уровня и эффектам на модель полёта. Чистая логика
/// поверх GameProfile (без Godot-узлов) — покрывается численным самотестом.
/// Части реализуют прежнюю тир-систему профиля: покупка предмета тира N
/// поднимает MotorTier/PropTier/BatteryTier/CameraTier до N (шагами по 1).
/// </summary>
public static class HangarCatalog
{
    public const string CatMotor = "motor";
    public const string CatProp = "prop";
    public const string CatBattery = "battery";
    public const string CatCamera = "camera";
    public const string CatPaint = "paint";
    public const string CatDecal = "decal";
    public const string CatAmmo = "ammo";       // v0.89: расходники боевых миссий

    /// <summary>Максимум наклеек на дроне одновременно.</summary>
    public const int MaxDecals = 2;

    public static readonly string[] Categories =
        { CatMotor, CatProp, CatBattery, CatCamera, CatAmmo, CatPaint, CatDecal };

    public static readonly HangarItem[] Items =
    {
        // --- Моторы: тяга/скорость (+8 % / тир) -----------------------------
        new() { Id = "motor_t0", Cat = CatMotor, Tier = 0, Price = 0, MinLevel = 1,
            Name = "Штатные моторы", Desc = "Базовая тяга и скорость" },
        new() { Id = "motor_t1", Cat = CatMotor, Tier = 1, Price = 900, MinLevel = 1,
            Name = "Моторы «Стриж МК2»", Desc = "Тяга/скорость +8 %" },
        new() { Id = "motor_t2", Cat = CatMotor, Tier = 2, Price = 1600, MinLevel = 2,
            Name = "Моторы «Халкион»", Desc = "Тяга/скорость +16 %" },
        new() { Id = "motor_t3", Cat = CatMotor, Tier = 3, Price = 3200, MinLevel = 3,
            Name = "Турбины «Раптор RL-X»", Desc = "Тяга/скорость +24 %" },

        // --- Пропеллеры: расход батареи и шум винтов ------------------------
        new() { Id = "prop_t0", Cat = CatProp, Tier = 0, Price = 0, MinLevel = 1,
            Name = "Штатные пропеллеры", Desc = "Базовый расход батареи" },
        new() { Id = "prop_t1", Cat = CatProp, Tier = 1, Price = 700, MinLevel = 1,
            Name = "Карбоновые пропеллеры", Desc = "Расход −8 % · мотор тише" },
        new() { Id = "prop_t2", Cat = CatProp, Tier = 2, Price = 1400, MinLevel = 2,
            Name = "Винты «Сайлент-Эйр»", Desc = "Расход −16 % · заметно тише" },
        new() { Id = "prop_t3", Cat = CatProp, Tier = 3, Price = 2800, MinLevel = 3,
            Name = "Складные «Икс-Винг»", Desc = "Расход −24 % · почти бесшумны" },

        // --- Батареи: ёмкость (+20 % / тир) ---------------------------------
        new() { Id = "battery_t0", Cat = CatBattery, Tier = 0, Price = 0, MinLevel = 1,
            Name = "Штатная батарея", Desc = "≈10 мин висения" },
        new() { Id = "battery_t1", Cat = CatBattery, Tier = 1, Price = 500, MinLevel = 1,
            Name = "Литий-плюс", Desc = "Время полёта +20 %" },
        new() { Id = "battery_t2", Cat = CatBattery, Tier = 2, Price = 1100, MinLevel = 2,
            Name = "Литий-про", Desc = "Время полёта +40 %" },
        new() { Id = "battery_t3", Cat = CatBattery, Tier = 3, Price = 2200, MinLevel = 3,
            Name = "Графен-макс", Desc = "Время полёта +60 %" },

        // --- Камеры: радиус засчитываемой съёмки (+6 м / тир) ---------------
        new() { Id = "camera_t0", Cat = CatCamera, Tier = 0, Price = 0, MinLevel = 1,
            Name = "Штатная камера", Desc = "Базовый радиус съёмки" },
        new() { Id = "camera_t1", Cat = CatCamera, Tier = 1, Price = 600, MinLevel = 1,
            Name = "Камера HD", Desc = "Радиус съёмки +6 м" },
        new() { Id = "camera_t2", Cat = CatCamera, Tier = 2, Price = 1200, MinLevel = 2,
            Name = "Камера 4K", Desc = "Радиус съёмки +12 м" },
        new() { Id = "camera_t3", Cat = CatCamera, Tier = 3, Price = 2400, MinLevel = 3,
            Name = "Оптика «Сокол»", Desc = "Радиус съёмки +18 м" },

        // --- Окраска ---------------------------------------------------------
        new() { Id = "paint_stock", Cat = CatPaint, Tier = 0, Price = 0, MinLevel = 1,
            Name = "Заводская", Desc = "Серый графит с тёмными вставками" },
        new() { Id = "paint_orange", Cat = CatPaint, Tier = 0, Price = 300, MinLevel = 1,
            Name = "Оранжевая", Desc = "Спасательная, видна издалека" },
        new() { Id = "paint_red", Cat = CatPaint, Tier = 0, Price = 300, MinLevel = 1,
            Name = "Красная", Desc = "Классика гоночных квадров" },
        new() { Id = "paint_blue", Cat = CatPaint, Tier = 0, Price = 300, MinLevel = 1,
            Name = "Синяя", Desc = "Холодный операторский стиль" },
        new() { Id = "paint_green", Cat = CatPaint, Tier = 0, Price = 300, MinLevel = 1,
            Name = "Зелёная", Desc = "Хищный хаки-акцент" },
        new() { Id = "paint_black", Cat = CatPaint, Tier = 0, Price = 600, MinLevel = 2,
            Name = "Чёрный матовый", Desc = "Стелс-вариант" },
        new() { Id = "paint_yellow", Cat = CatPaint, Tier = 0, Price = 600, MinLevel = 1,
            Name = "Жёлтая тактическая", Desc = "Яркая, для съёмок в сумерках" },
        new() { Id = "paint_camo", Cat = CatPaint, Tier = 0, Price = 1200, MinLevel = 3,
            Name = "Камуфляж «Тайга»", Desc = "Хвойный камуфляж" },
        new() { Id = "paint_gold", Cat = CatPaint, Tier = 0, Price = 3000, MinLevel = 4,
            Name = "Золото «Максимус»", Desc = "Роскошь чемпиона" },

        // --- Наклейки (одеваются до MaxDecals) -------------------------------
        new() { Id = "decal_stripes", Cat = CatDecal, Tier = 0, Price = 200, MinLevel = 1,
            Name = "Гоночные полосы", Desc = "Две продольные полосы на корпусе" },
        new() { Id = "decal_racing", Cat = CatDecal, Tier = 0, Price = 250, MinLevel = 1,
            Name = "Кант-полоса", Desc = "Широкая центральная полоса" },
        new() { Id = "decal_checker", Cat = CatDecal, Tier = 0, Price = 300, MinLevel = 1,
            Name = "Шашечки", Desc = "Ряд шашечек на верхней плите" },
        new() { Id = "decal_number", Cat = CatDecal, Tier = 0, Price = 350, MinLevel = 1,
            Name = "Номер 07", Desc = "Белая номерная пластина" },
        new() { Id = "decal_warning", Cat = CatDecal, Tier = 0, Price = 400, MinLevel = 1,
            Name = "Аварийные шевроны", Desc = "Жёлто-чёрная лента по носу" },
        new() { Id = "decal_star", Cat = CatDecal, Tier = 0, Price = 500, MinLevel = 2,
            Name = "Звезда «Ас»", Desc = "Золотая звезда пилота" },
    };

    public static HangarItem Find(string id) =>
        Items.FirstOrDefault(i => i.Id == id) ?? AmmoItems().FirstOrDefault(i => i.Id == id);

    /// <summary>Предметы категории боеприпасов — генерируются из AmmoCatalog
    /// (единая точка истины по урону/радиусам в Combat.cs).</summary>
    public static IEnumerable<HangarItem> AmmoItems()
    {
        foreach (var a in AmmoCatalog.Ammo)
            yield return new HangarItem
            {
                Id = a.id,
                Cat = CatAmmo,
                Name = a.name,
                Desc = $"{a.desc} · партия ×{a.perBuy}",
                Tier = 0,
                Price = a.price,
                MinLevel = a.minLevel,
            };
    }

    public static IEnumerable<HangarItem> ByCat(string cat) =>
        cat == CatAmmo ? AmmoItems() : Items.Where(i => i.Cat == cat);

    public static string CatTitle(string cat) => cat switch
    {
        CatMotor => "Моторы",
        CatProp => "Пропеллеры",
        CatBattery => "Батареи",
        CatCamera => "Камеры",
        CatAmmo => "Боеприпасы",
        CatPaint => "Окраска",
        CatDecal => "Наклейки",
        _ => cat,
    };

    // --- Владение / установка ----------------------------------------------

    /// <summary>Тир части, установленный в профиле (−1 для косметики).</summary>
    public static int PartTierOf(GameProfile p, string cat) => cat switch
    {
        CatMotor => p.MotorTier,
        CatProp => p.PropTier,
        CatBattery => p.BatteryTier,
        CatCamera => p.CameraTier,
        _ => -1,
    };

    /// <summary>Владеет ли пилот предметом: части — по тиру профиля,
    /// боеприпасы — наличием на складе (любое количество),
    /// косметика — по списку OwnedItems (базовые Price=0 — всегда).</summary>
    public static bool IsOwned(GameProfile p, string id)
    {
        var it = Find(id);
        if (it == null) return false;
        if (it.Price == 0) return true;
        if (it.Cat == CatAmmo) return p.AmmoCount(id) > 0;
        if (it.Cat is CatMotor or CatProp or CatBattery or CatCamera)
            return PartTierOf(p, it.Cat) >= it.Tier;
        return p.Owns(id);
    }

    /// <summary>Предмет, установленный в категории (частей и окраски).</summary>
    public static HangarItem EquippedOf(GameProfile p, string cat) => cat switch
    {
        CatMotor or CatProp or CatBattery or CatCamera =>
            ByCat(cat).FirstOrDefault(i => i.Tier == PartTierOf(p, cat)),
        CatPaint => Find(p.Paint),
        _ => null,
    };

    /// <summary>Покупка: деньги, уровень, последовательность тиров.
    /// Часть после покупки сразу установлена; окраска надевается;
    /// наклейка только кладётся в инвентарь (надевание — TryEquip);
    /// боеприпасы — добавляют партию на склад (покупать можно многократно).</summary>
    public static bool TryPurchase(GameProfile p, string id)
    {
        var it = Find(id);
        if (it == null || p == null || it.Price == 0) return false;
        if (it.Cat == CatAmmo)
        {
            var a = AmmoCatalog.Find(id);
            if (a.perBuy <= 0 || p.Level < it.MinLevel || p.Money < it.Price) return false;
            p.Money -= it.Price;
            p.AddAmmo(id, a.perBuy);
            return true;
        }
        if (IsOwned(p, id)) return false;
        if (p.Level < it.MinLevel || p.Money < it.Price) return false;
        if (IsPart(it))
        {
            if (it.Tier != PartTierOf(p, it.Cat) + 1) return false;   // только следующий тир
            p.Money -= it.Price;
            SetPartTier(p, it.Cat, it.Tier);
            return true;
        }
        p.Money -= it.Price;
        p.OwnedItems.Add(id);
        if (it.Cat == CatPaint) p.Paint = id;   // купил — сразу надел
        return true;
    }

    /// <summary>Надеть/снять: окраска — замена; наклейка — toggle до MaxDecals.
    /// Части не переключаются (всегда установлен максимальный купленный тир).</summary>
    public static bool TryEquip(GameProfile p, string id)
    {
        var it = Find(id);
        if (it == null || p == null || !IsOwned(p, id)) return false;
        if (it.Cat == CatPaint)
        {
            p.Paint = id;
            return true;
        }
        if (it.Cat == CatDecal)
        {
            if (p.Decals.Contains(id))
            {
                p.Decals.Remove(id);
                return true;
            }
            if (p.Decals.Count >= MaxDecals) return false;
            p.Decals.Add(id);
            return true;
        }
        return false;
    }

    public static bool IsPart(HangarItem it) =>
        it.Cat is CatMotor or CatProp or CatBattery or CatCamera;

    private static void SetPartTier(GameProfile p, string cat, int tier)
    {
        switch (cat)
        {
            case CatMotor: p.MotorTier = tier; break;
            case CatProp: p.PropTier = tier; break;
            case CatBattery: p.BatteryTier = tier; break;
            case CatCamera: p.CameraTier = tier; break;
        }
    }

    // --- Эффекты -------------------------------------------------------------

    /// <summary>Множитель расхода батареи от пропеллеров.</summary>
    public static float PropDrain(int tier) =>
        1f - 0.08f * Math.Clamp(tier, 0, 3);

    /// <summary>Приглушение звука моторов от пропеллеров (дБ на тир).</summary>
    public static float PropQuietDb(int tier) => -2.5f * Math.Clamp(tier, 0, 3);

    // --- Внешний вид -----------------------------------------------------------

    /// <summary>Цвет корпуса окраски.</summary>
    public static Color PaintColor(string id) => id switch
    {
        "paint_orange" => new Color(0.95f, 0.45f, 0.05f),
        "paint_red" => new Color(0.85f, 0.10f, 0.08f),
        "paint_blue" => new Color(0.10f, 0.35f, 0.85f),
        "paint_green" => new Color(0.20f, 0.62f, 0.25f),
        "paint_black" => new Color(0.07f, 0.07f, 0.08f),
        "paint_yellow" => new Color(0.92f, 0.82f, 0.08f),
        "paint_camo" => new Color(0.30f, 0.38f, 0.22f),
        "paint_gold" => new Color(0.85f, 0.68f, 0.20f),
        _ => new Color(0.16f, 0.18f, 0.22f),        // заводская
    };

    /// <summary>Акцентный цвет (моторы, кант) окраски.</summary>
    public static Color PaintAccent(string id) => id switch
    {
        "paint_orange" => new Color(0.10f, 0.10f, 0.12f),
        "paint_red" => new Color(0.16f, 0.16f, 0.18f),
        "paint_blue" => new Color(0.85f, 0.65f, 0.10f),
        "paint_green" => new Color(0.10f, 0.12f, 0.10f),
        "paint_black" => new Color(0.45f, 0.48f, 0.55f),
        "paint_yellow" => new Color(0.12f, 0.12f, 0.14f),
        "paint_camo" => new Color(0.22f, 0.28f, 0.16f),
        "paint_gold" => new Color(0.30f, 0.22f, 0.05f),
        _ => new Color(0.35f, 0.55f, 0.75f),        // заводская: голубой акцент
    };

    /// <summary>Цвета наклейки (основной + второй).</summary>
    public static (Color c1, Color c2) DecalColors(string id) => id switch
    {
        "decal_stripes" => (new Color(0.90f, 0.90f, 0.92f), new Color(0.10f, 0.10f, 0.10f)),
        "decal_racing" => (new Color(0.95f, 0.30f, 0.10f), new Color(0.95f, 0.85f, 0.10f)),
        "decal_checker" => (new Color(0.95f, 0.95f, 0.95f), new Color(0.08f, 0.08f, 0.08f)),
        "decal_number" => (new Color(0.92f, 0.92f, 0.95f), new Color(0.05f, 0.05f, 0.05f)),
        "decal_warning" => (new Color(0.95f, 0.80f, 0.05f), new Color(0.08f, 0.08f, 0.08f)),
        "decal_star" => (new Color(0.90f, 0.75f, 0.15f), new Color(0.70f, 0.55f, 0.10f)),
        _ => (Colors.White, Colors.Black),
    };

    /// <summary>Строка «что установлено» для HUD/меню ангара.
    /// p может быть null в момент первичной вёрстки HUD — читаемо «—».</summary>
    public static string SummaryText(GameProfile p)
    {
        if (p == null) return "Мотор: — · винты: — · батарея: — · камера: — · боеприпасы: нет";
        Func<string, string> part = c => EquippedOf(p, c)?.Name ?? "—";
        string ammo = p.Ammo == null || p.Ammo.Count == 0
            ? "нет"
            : string.Join(", ", p.Ammo.Where(kv => kv.Value > 0)
                .Select(kv => $"{AmmoCatalog.NameOf(kv.Key)} ×{kv.Value}"));
        return $"Мотор: {part(CatMotor)} · винты: {part(CatProp)} · " +
               $"батарея: {part(CatBattery)} · камера: {part(CatCamera)} · " +
               $"боеприпасы: {ammo}";
    }

    /// <summary>Краткое имя окраски и наклеек для HUD (null-safe).</summary>
    public static string CosmeticText(GameProfile p)
    {
        if (p == null) return "Окраска: — · наклейки: нет";
        var paint = EquippedOf(p, CatPaint)?.Name ?? "—";
        string decals = p.Decals == null || p.Decals.Count == 0
            ? "нет"
            : string.Join(", ", p.Decals.Select(d => Find(d)?.Name ?? d));
        return $"Окраска: {paint} · наклейки: {decals}";
    }
}
