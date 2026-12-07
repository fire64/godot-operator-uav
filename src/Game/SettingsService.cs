using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Godot;

namespace GodotOsmRender;

/// <summary>
/// Пользовательские настройки игры v0.99 (settings.json в user://):
/// аудио (4 шины), геймплей (мышь/тряска/подсказки) и биндинг клавиш
/// (реестр действий → Godot.Key). Видео-настройки живут отдельно в
/// RenderSettings (render_settings.json) — экран настроек редактирует оба.
/// Класс data-only: без Godot-вызовов (Key — простой enum), покрыт
/// самотестом. Esc и клавиши-альтернаты стрелок не переназначаются.
/// </summary>
public sealed class GameSettings
{
    public int Version { get; set; } = 1;
    public AudioSettings Audio { get; set; } = new();
    public GameplaySettings Gameplay { get; set; } = new();
    public KeyBindings Bindings { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    /// <summary>Путь settings.json рядом с профилем (user://drone_save.json).
    /// UserDirResolver переопределяем в самотесте (tmp-каталог).</summary>
    public static string DefaultPath() =>
        Path.Combine(GameProfile.UserDirResolver(), "settings.json");

    public static GameSettings Load(string path)
    {
        var s = new GameSettings();
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<GameSettings>(File.ReadAllText(path));
                if (loaded != null)
                {
                    s = loaded;
                    // Частичный JSON: отсутствующие секции — дефолтные (прямая
                    // совместимость со старыми/будущими версиями settings.json).
                    s.Audio ??= new AudioSettings();
                    s.Gameplay ??= new GameplaySettings();
                    s.Bindings ??= new KeyBindings();
                }
            }
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[settings] ошибка чтения {path}: {ex.Message}");
        }
        s.Audio.Clamp();
        s.Gameplay.Clamp();
        s.Bindings.Normalize();
        return s;
    }

    public static GameSettings Load() => Load(DefaultPath());

    public void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[settings] ошибка записи {path}: {ex.Message}");
        }
    }

    public void Save() => Save(DefaultPath());
}

/// <summary>Громкости 0..100 по шинам AudioServer (Master/Music/Sfx/Ui).
/// 100 = 0 дБ; 0 = тишина (−80 дБ). Mute глушит всё.</summary>
public sealed class AudioSettings
{
    public int Master { get; set; } = 100;
    public int Music { get; set; } = 80;
    public int Sfx { get; set; } = 90;
    public int Ui { get; set; } = 90;
    public bool Mute { get; set; }

    public void Clamp()
    {
        Master = Math.Clamp(Master, 0, 100);
        Music = Math.Clamp(Music, 0, 100);
        Sfx = Math.Clamp(Sfx, 0, 100);
        Ui = Math.Clamp(Ui, 0, 100);
    }

    /// <summary>Линейная громкость шины 0..1 (для AudioServer).</summary>
    public static float BusLinear(int v, bool mute) =>
        mute ? 0f : Math.Clamp(v, 0, 100) / 100f;

    /// <summary>0 → −80 дБ (тишина), 100 → 0 дБ; ≤ 0.001 → −80.</summary>
    public static float LinearToDbSafe(float linear)
    {
        if (linear <= 0.001f) return -80f;
        return Math.Clamp(20f * MathF.Log10(linear), -80f, 6f);
    }
}

/// <summary>Геймплей: чувствительность мыши/стабилизатора (множитель
/// 0.2..3 к константам GameRoot), инверсия наклона камеры, тряска при
/// взрывах, подсказки управления в меню. Значение 1 = как раньше.</summary>
public sealed class GameplaySettings
{
    public float MouseSensitivity { get; set; } = 1.0f;
    public float GimbalSensitivity { get; set; } = 1.0f;
    public bool InvertMouseY { get; set; }
    public bool CameraShake { get; set; } = true;
    public bool ShowHints { get; set; } = true;

    public void Clamp()
    {
        MouseSensitivity = Math.Clamp(MouseSensitivity, 0.2f, 3f);
        GimbalSensitivity = Math.Clamp(GimbalSensitivity, 0.2f, 3f);
    }
}

/// <summary>
/// Реестр биндингов: действие → Godot.Key. Каталог — единый источник
/// правды для UI и рантайма: дефолты 1:1 с прежними захардкоженными
/// клавишами GameRoot (v0.93). Conflicts — семантика обмена: новый ключ
/// забирает себе действие, старое действие получает прежний ключ.
/// </summary>
public sealed class KeyBindings
{
    /// <summary>(действие, подпись в UI, клавиша по умолчанию).
    /// Дефолты уникальны — проверяется самотестом.</summary>
    public static readonly (string Action, string Label, Key Def)[] Catalog =
    {
        ("throttle_up",   "Газ +",                 Key.W),
        ("throttle_down", "Газ −",                 Key.S),
        ("yaw_left",      "Рыскание влево",        Key.A),
        ("yaw_right",     "Рыскание вправо",       Key.D),
        ("pitch_up",      "Наклон вперёд",         Key.Up),
        ("pitch_down",    "Наклон назад",          Key.Down),
        ("roll_left",     "Крен влево",            Key.Left),
        ("roll_right",    "Крен вправо",           Key.Right),
        ("sport",         "Спортивный режим",      Key.Shift),
        ("gimbal_up",     "Камера вверх",          Key.Q),
        ("gimbal_down",   "Камера вниз",           Key.E),
        ("photo",         "Снимок",                Key.Space),
        ("view",          "Вид (FPV/3-е/станция)", Key.V),
        ("home",          "Возврат на базу (RTH)", Key.H),
        ("combat",        "Боевое действие",       Key.F),
        ("ammo",          "Смена боеприпаса",      Key.X),
        ("tasks",         "Задания (доска)",       Key.Tab),
        ("replay",        "Реплей трека",          Key.P),
        ("hangar",        "Ангар",                 Key.G),
    };

    /// <summary>Клавиша → код (JSON-словарь). Отсутствующее действие —
    /// дефолт каталога (прямая совместимость старых settings.json).</summary>
    public Dictionary<string, int> Keys { get; set; } = new();

    public Key KeyOf(string action)
    {
        foreach (var (a, _, def) in Catalog)
            if (a == action)
                return Keys.TryGetValue(action, out int k) ? (Key)k : def;
        return Key.None;
    }

    public static string LabelOf(string action)
    {
        foreach (var (a, label, _) in Catalog)
            if (a == action) return label;
        return action;
    }

    public static string KeyLabel(Key k) => k switch
    {
        Key.None => "—",
        Key.Space => "Пробел",
        Key.Tab => "Tab",
        Key.Shift => "Shift",
        Key.Escape => "Esc",
        Key.Up => "↑",
        Key.Down => "↓",
        Key.Left => "←",
        Key.Right => "→",
        _ => k.ToString(),
    };

    /// <summary>Назначить клавишу действию. Если ключ занят другим действием —
    /// обмен: то действие получает прежнюю клавишу этого. Возвращает
    /// действие, с которым произошёл обмен (null — конфликтов не было).
    /// Клавиши None/Escape не назначаются (false).</summary>
    public bool Set(string action, Key key, out string swappedWith)
    {
        swappedWith = null;
        if (key is Key.None or Key.Escape) return false;
        if (KeyOf(action) == key) return true;

        // найти действие, уже занимающее этот ключ
        string conflict = null;
        foreach (var (a, _, _) in Catalog)
        {
            if (a != action && KeyOf(a) == key) { conflict = a; break; }
        }

        Key oldKey = KeyOf(action);          // прежняя клавиша action
        Keys[action] = (int)key;
        if (conflict != null)
        {
            Keys[conflict] = (int)oldKey;    // обмен: ему — прежняя action
            swappedWith = conflict;
        }
        return true;
    }

    /// <summary>Сброс всех действий к клавишам каталога.</summary>
    public void ResetDefaults() => Keys.Clear();

    /// <summary>Чистка мусора из JSON: неизвестные действия/клавиши.
    /// Нормализация после загрузки.</summary>
    public void Normalize()
    {
        var valid = new HashSet<string>();
        foreach (var (a, _, _) in Catalog) valid.Add(a);
        var dead = new List<string>();
        foreach (var (k, v) in Keys)
            if (!valid.Contains(k) || v < 0)   // F-клавиши > Key.Special — не резать
                dead.Add(k);
        foreach (var k in dead) Keys.Remove(k);
    }

    /// <summary>Есть ли в каталоге дублирующиеся дефолты (самотест).</summary>
    public static bool UniqueDefaults()
    {
        var seen = new HashSet<int>();
        foreach (var (_, _, def) in Catalog)
            if (!seen.Add((int)def)) return false;
        return true;
    }
}
