using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace GodotOsmRender;

/// <summary>
/// Профиль оператора БПЛА: деньги, опыт, уровень и апгрейды дрона.
/// Сохраняется в JSON (user://drone_save.json) между сессиями.
/// Вся математика (кривая уровня, награды, цены) — здесь, чтобы покрывалась
/// численным самотестом GOR_SELFTEST без мира и рендера.
/// </summary>
public sealed class GameProfile
{
    public int Money { get; set; } = 500;
    public int Xp { get; set; }
    public int MissionsDone { get; set; }
    public int QuestsFailed { get; set; }       // v1.00: провалы для статистики
    public int PhotosTotal { get; set; }
    public int Crashes { get; set; }
    public double DistanceKm { get; set; }      // v0.97: суммарный налёт (Steam ach_10km)

    // --- Прогресс пилота (v1.00) -------------------------------------------

    /// <summary>Разблокированные ачивки (id из AchievementCatalog.All):
    /// персистятся локально, Steam-бэкенду доставляет SteamService.Achieve.</summary>
    public List<string> Achievements { get; set; } = new();

    /// <summary>Личные рекорды по лидербордам: id борда → лучший счёт
    /// (KeepBest, как на стороне Steam). Онлайн-борд требует Steam.</summary>
    public Dictionary<string, int> LeaderboardBest { get; set; } = new();
    public int BatteryTier { get; set; }      // 0..3 — ёмкость батареи
    public int MotorTier { get; set; }        // 0..3 — тяга/скорость
    public int CameraTier { get; set; }       // 0..3 — радиус засчитываемой съёмки
    public int PropTier { get; set; }         // 0..3 — пропеллеры: расход/шум (v0.88)

    /// <summary>Выбранная локация (v0.93): ключ из LocationCatalog.Presets.
    /// Меняется кнопками ◀/▶ в главном меню; применяется при перезапуске.</summary>
    public string LocationKey { get; set; } = "gorno-altaysk";

    // --- Боевой блок (v0.89) ------------------------------------------------

    /// <summary>Репутация оператора 0..100 (старт 50): нарушений ROE — минус,
    /// чистые удары — плюс. Влияет на выплаты и статус на доске.</summary>
    public int Reputation { get; set; } = 50;
    /// <summary>Боеприпасы на складе: id → количество (bomb_small, bomb_he, …).</summary>
    public Dictionary<string, int> Ammo { get; set; } = new();
    public int CombatMissionsDone { get; set; }
    public int StrikesTotal { get; set; }
    public int RoeViolations { get; set; }

    /// <summary>Множитель выплат от репутации: 0.80 (реп. 0) … 1.20 (реп. 100).</summary>
    public float ReputationFactor =>
        0.8f + 0.4f * Math.Clamp(Reputation, 0, 100) / 100f;

    public int AmmoCount(string id) => Ammo.TryGetValue(id, out int n) ? n : 0;

    /// <summary>Израсходовать боеприпас (true — был запас).</summary>
    public bool ConsumeAmmo(string id)
    {
        if (AmmoCount(id) <= 0) return false;
        Ammo[id]--;
        return true;
    }

    public void AddAmmo(string id, int count) =>
        Ammo[id] = AmmoCount(id) + count;

    /// <summary>Сместить репутацию в пределах 0..100.</summary>
    public void ApplyReputation(int delta) =>
        Reputation = Math.Clamp(Reputation + delta, 0, 100);

    /// <summary>Статусная строка репутации для доски заданий.</summary>
    public string ReputationLabel => Reputation switch
    {
        >= 80 => "надёжный оператор",
        >= 60 => "проверенный оператор",
        >= 40 => "без особых отличий",
        >= 20 => "сомнительная репутация",
        _ => "подозрительный оператор",
    };

    // --- Ангар (v0.88): косметика и владение -------------------------------

    /// <summary>Купленные предметы ангара: краски и наклейки (части хранятся
    /// тир-системой MotorTier/PropTier/BatteryTier/CameraTier).</summary>
    public List<string> OwnedItems { get; set; } = new();
    /// <summary>Установленная окраска (id из HangarCatalog).</summary>
    public string Paint { get; set; } = "paint_stock";
    /// <summary>Надетые наклейки (≤ HangarCatalog.MaxDecals).</summary>
    public List<string> Decals { get; set; } = new();

    public bool Owns(string id) => OwnedItems.Contains(id);

    /// <summary>Множитель расхода батареи от пропеллеров: тир 0 → 1.0,
    /// тир 3 → 0.76 (v0.88).</summary>
    public float PropDrainFactor => HangarCatalog.PropDrain(PropTier);

    // --- Кривая прогрессии -------------------------------------------------

    /// <summary>Уровень оператора из опыта: 1 + floor(sqrt(xp / 120)).
    /// Монотонная, без «плато» — каждый следующий уровень дороже.</summary>
    public static int LevelFromXp(int xp) => 1 + (int)Math.Sqrt(Math.Max(0, xp) / 120);

    /// <summary>Опыт до следующего уровня (0 — уже на пороге).</summary>
    public static int XpToNext(int xp)
    {
        int lvl = LevelFromXp(xp);
        int next = XpForLevel(lvl + 1);
        return Math.Max(0, next - xp);
    }

    public static int XpForLevel(int level) => (level - 1) * (level - 1) * 120;

    public int Level => LevelFromXp(Xp);
    public int XpToNextLevel => XpToNext(Xp);

    // --- Апгрейды ----------------------------------------------------------

    public static readonly int[] UpgradeCost = { 400, 900, 1600 };  // тир 1..3

    /// <summary>Множитель ёмкости батареи: +20 % за тир (до 1.6).</summary>
    public float BatteryFactor => 1f + 0.2f * BatteryTier;

    /// <summary>Множитель тяги/скоростей: +8 % за тир (до 1.24).</summary>
    public float MotorFactor => 1f + 0.08f * MotorTier;

    /// <summary>Бонус радиуса засчитываемой съёмки: +6 м за тир.</summary>
    public float CameraRadiusBonus => 6f * CameraTier;

    /// <summary>Покупка апгрейда: true — куплено (сняты деньги).</summary>
    public bool TryBuy(string kind, int currentCostTier)
    {
        int tier = kind switch
        {
            "battery" => BatteryTier,
            "motor" => MotorTier,
            "camera" => CameraTier,
            _ => 3,
        };
        if (tier >= 3) return false;
        int cost = UpgradeCost[Math.Clamp(currentCostTier, 0, 2)];
        if (Money < cost) return false;
        Money -= cost;
        switch (kind)
        {
            case "battery": BatteryTier++; break;
            case "motor": MotorTier++; break;
            case "camera": CameraTier++; break;
        }
        return true;
    }

    // --- Награды -----------------------------------------------------------

    /// <summary>Базовая выплата за квест по типу и уровню сложности.
    /// Сложность = уровень оператора (растут радиусы/ветер/ночь).</summary>
    public static (int money, int xp) QuestReward(string type, int level)
    {
        int baseMoney = type switch
        {
            "photo" => 180,
            "delivery" => 240,
            "search" => 300,
            "patrol" => 340,
            "race" => 380,
            "strike" => 440,       // v0.89: боевые миссии
            "bombing" => 480,
            "kamikaze" => 520,
            _ => 150,
        };
        int baseXp = type switch
        {
            "photo" => 60,
            "delivery" => 80,
            "search" => 100,
            "patrol" => 110,
            "race" => 130,
            "strike" => 150,
            "bombing" => 160,
            "kamikaze" => 170,
            _ => 50,
        };
        float scale = 1f + 0.15f * (level - 1);
        return ((int)MathF.Round(baseMoney * scale / 10f) * 10,
                (int)MathF.Round(baseXp * scale / 5f) * 5);
    }

    public void ApplyReward(int money, int xp)
    {
        Money += money;
        Xp += xp;
        MissionsDone++;
    }

    // --- Сохранение --------------------------------------------------------

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

    public static GameProfile FromJson(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<GameProfile>(json) ?? new GameProfile();
        }
        catch
        {
            return new GameProfile();
        }
    }

    // v0.97-фикс: раньше DefaultPath вкладывал drone_save.json внутрь
    // drone_save.json (path существовал, но никогда не использовался; первым
    // потребителем стал cloud-push Steam — CI поймал FileNotFoundException)
    public static string DefaultPath() =>
        Path.Combine(UserDirResolver(), "drone_save.json");

    /// <summary>Каталог пользовательских данных Godot (user://) без Godot-вызовов
    /// в тестах: в рантайме — ProjectSettings.GlobalizePath("user://").</summary>
    public static Func<string> UserDirResolver = () =>
        Godot.ProjectSettings.GlobalizePath("user://");

    private static string ProjectSettingsUserDir() =>
        Path.Combine(UserDirResolver(), "drone_save.json");

    public void Save() =>
        File.WriteAllText(ProjectSettingsUserDir(), ToJson());

    public static GameProfile Load()
    {
        string path = ProjectSettingsUserDir();
        return File.Exists(path) ? FromJson(File.ReadAllText(path)) : new GameProfile();
    }
}
