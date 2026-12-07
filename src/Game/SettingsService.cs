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
    public DisplaySettings Display { get; set; } = new();   // v1.00: экран/антиалиасинг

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
                    s.Display ??= new DisplaySettings();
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
        s.Display.Clamp();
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

/// <summary>Экран/рендер v1.00 (вкладка «Видео»): разрешение, режим окна,
/// vsync, антиалиасинг (MSAA 3D + FXAA + TAA), масштаб рендера 3D и лимит
/// FPS. Width=Height=0 — «Авто» (текущее разрешение). Применяется при
/// старте игры и сразу при изменении (DisplaySettings.Apply).</summary>
public sealed class DisplaySettings
{
    public int Width { get; set; }          // 0 = авто
    public int Height { get; set; }         // 0 = авто
    public string WindowMode { get; set; } = "windowed"; // windowed|fullscreen|borderless
    public string VSync { get; set; } = "enabled";       // disabled|enabled|adaptive
    public string Msaa { get; set; } = "off";            // off|msaa2|msaa4|msaa8
    public bool Fxaa { get; set; }
    public bool Taa { get; set; }
    public float RenderScale { get; set; } = 1.0f;       // 0.5..2.0
    public int FpsCap { get; set; }                      // 0 = без лимита

    public void Clamp()
    {
        RenderScale = Math.Clamp(RenderScale, 0.5f, 2f);
        FpsCap = FpsCap < 0 ? 0 : Math.Min(FpsCap, 1000);
        if (Width < 0) Width = 0;
        if (Height < 0) Height = 0;
        WindowMode = WindowMode is "fullscreen" or "borderless" ? WindowMode : "windowed";
        VSync = VSync is "disabled" or "adaptive" ? VSync : "enabled";
        Msaa = Msaa is "msaa2" or "msaa4" or "msaa8" ? Msaa : "off";
    }

    public static readonly string[] WindowModeKeys = { "windowed", "borderless", "fullscreen" };
    public static readonly string[] WindowModeNames = { "Оконный", "Полноэкр. (без рамки)", "Полноэкранный" };
    public static readonly string[] VSyncKeys = { "disabled", "enabled", "adaptive" };
    public static readonly string[] VSyncNames = { "Выкл", "Вкл", "Адаптивный" };
    public static readonly string[] MsaaKeys = { "off", "msaa2", "msaa4", "msaa8" };
    public static readonly string[] MsaaNames = { "Выкл", "MSAA 2×", "MSAA 4×", "MSAA 8×" };
    public static readonly int[] FpsCapChoices = { 0, 30, 60, 90, 120, 144, 165, 240 };

    /// <summary>Список разрешений для UI: авто + нативное + ходовые,
    /// отфильтрованные по экрану. (w, h, подпись).</summary>
    public static List<(int W, int H, string Label)> ResolutionChoices()
    {
        var list = new List<(int, int, string)> { (0, 0, "Авто (текущее)") };
        int sw = DisplayServer.ScreenGetSize(0).X, sh = DisplayServer.ScreenGetSize(0).Y;
        if (sw <= 0) { sw = 1920; sh = 1080; }   // headless/CI — экрана нет
        int[][] common =
        {
            new[] { sw, sh },
            new[] { 1280, 720 }, new[] { 1600, 900 }, new[] { 1920, 1080 },
            new[] { 2560, 1440 }, new[] { 3840, 2160 },
        };
        var seen = new HashSet<string>();
        foreach (var m in common)
        {
            if (m[0] > sw || m[1] > sh) continue;
            string key = $"{m[0]}x{m[1]}";
            if (!seen.Add(key)) continue;
            list.Add((m[0], m[1], m[0] == sw && m[1] == sh ? $"{key} (нативное)" : key));
        }
        return list;
    }

    // --- Чистые маппинги (самотест) ----------------------------------------

    public static DisplayServer.WindowMode MapWindowMode(string s) => s switch
    {
        "fullscreen" => DisplayServer.WindowMode.ExclusiveFullscreen,
        "borderless" => DisplayServer.WindowMode.Fullscreen,
        _ => DisplayServer.WindowMode.Windowed,
    };

    public static DisplayServer.VSyncMode MapVSync(string s) => s switch
    {
        "disabled" => DisplayServer.VSyncMode.Disabled,
        "adaptive" => DisplayServer.VSyncMode.Adaptive,
        _ => DisplayServer.VSyncMode.Enabled,
    };

    public static Viewport.Msaa MapMsaa(string s) => s switch
    {
        "msaa2" => Viewport.Msaa.Msaa2X,
        "msaa4" => Viewport.Msaa.Msaa4X,
        "msaa8" => Viewport.Msaa.Msaa8X,
        _ => Viewport.Msaa.Disabled,
    };

    /// <summary>Применить к окну и 3D-вьюпорту (вызывается в игре — при
    /// старте и при каждом изменении на вкладке). Хедлесс CI: DisplayServer
    /// фиктивный — вызовы безопасны.</summary>
    public static void Apply(DisplaySettings d, Viewport vp)
    {
        d.Clamp();
        DisplayServer.WindowSetMode(MapWindowMode(d.WindowMode));
        if (d.Width > 0 && d.Height > 0)
        {
            var size = new Vector2I(d.Width, d.Height);
            DisplayServer.WindowSetSize(size);
            var sp = DisplayServer.ScreenGetPosition(0);
            var ss = DisplayServer.ScreenGetSize(0);
            DisplayServer.WindowSetPosition(
                sp + new Vector2I((ss.X - size.X) / 2, (ss.Y - size.Y) / 2));
        }
        DisplayServer.WindowSetVsyncMode(MapVSync(d.VSync));
        vp.Msaa3D = MapMsaa(d.Msaa);
        vp.ScreenSpaceAA = d.Fxaa
            ? Viewport.ScreenSpaceAAEnum.Fxaa : Viewport.ScreenSpaceAAEnum.Disabled;
        vp.UseTaa = d.Taa;
        vp.Scaling3DScale = d.RenderScale;
        Engine.MaxFps = d.FpsCap > 0 ? d.FpsCap : 0;
        GD.Print($"[display] {d.Width}x{d.Height} {d.WindowMode} vsync={d.VSync} " +
                 $"msaa={d.Msaa} fxaa={d.Fxaa} taa={d.Taa} scale={d.RenderScale:F2} fps={d.FpsCap}");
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
