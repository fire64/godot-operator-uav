using Godot;
using System;

namespace GodotOsmRender;

/// <summary>
/// Главное меню игры «Оператор БПЛА» (v0.88): сгенерированный фон
/// (assets/menu/menu_bg.png), название, профиль пилота, кнопки
/// «Начать полёт / Продолжить», «Ангар» (магазин/инвентарь/модификация)
/// и «Выход». Показывается при запуске игры (GOR_GAME=1, кроме
/// GOR_GAME_AUTO) и по «Меню (пауза)» с доски квестов.
/// Вся вёрстка — кодом (как GameHud).
/// </summary>
public sealed partial class MainMenu : CanvasLayer
{
    public event Action StartRequested;
    public event Action HangarRequested;
    public event Action SettingsRequested;   // v0.99: экран настроек
    public event Action ProgressRequested;   // v1.00: ачивки/статистика/лидерборд
    public event Action QuitRequested;
    /// <summary>Звук UI (назначается GameRoot, может быть null).</summary>
    public GameAudio Audio;

    private TextureRect _bg;
    private ColorRect _dim;
    private Label _title, _subtitle, _profileLine;
    private Label _locLabel, _locHint;                  // v0.93: выбор локации
    private string _selectedLocation = "gorno-altaysk";
    private Button _start, _hangar, _settings, _progress, _quit;
    private Label _hint;                                // v0.99: скрываемая подсказка

    /// <summary>Выбранный в меню ключ локации (LocationCatalog.Presets).</summary>
    public string SelectedLocation => _selectedLocation;
    private bool _firstStart = true;

    public MainMenu() => Layer = 40;

    public override void _Ready()
    {
        // Фон: сгенерированная картинка (если импортирована) — во весь экран.
        const string bgPath = "res://assets/menu/menu_bg.png";
        if (ResourceLoader.Exists(bgPath))
        {
            _bg = new TextureRect
            {
                Texture = GD.Load<Texture2D>(bgPath),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _bg.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            AddChild(_bg);
        }

        _dim = new ColorRect
        {
            Color = new Color(0.01f, 0.03f, 0.06f, 0.55f),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _dim.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(_dim);

        // Центральный блок
        var center = new CenterContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(center);

        var box = new VBoxContainer
        {
            CustomMinimumSize = new Vector2(420f, 0f),
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        center.AddChild(box);

        _title = MakeLabel("ОПЕРАТОР БПЛА", 54, new Color(0.45f, 0.85f, 1f), 10);
        _title.HorizontalAlignment = HorizontalAlignment.Center;
        box.AddChild(_title);

        _subtitle = MakeLabel("Симулятор пилотирования дрона в живом мире OpenStreetMap",
            15, new Color(0.85f, 0.92f, 1f, 0.9f));
        _subtitle.HorizontalAlignment = HorizontalAlignment.Center;
        box.AddChild(_subtitle);

        var pad = new Control { CustomMinimumSize = new Vector2(0f, 26f) };
        box.AddChild(pad);

        _start = new Button { Text = "НАЧАТЬ ПОЛЁТ", CustomMinimumSize = new Vector2(360f, 48f) };
        _start.AddThemeFontSizeOverride("font_size", 20);
        _start.Pressed += OnStartPressed;
        box.AddChild(_start);

        var pad2 = new Control { CustomMinimumSize = new Vector2(0f, 10f) };
        box.AddChild(pad2);

        _hangar = new Button { Text = "АНГАР", CustomMinimumSize = new Vector2(360f, 38f) };
        _hangar.AddThemeFontSizeOverride("font_size", 15);
        _hangar.Pressed += OnHangarPressed;
        box.AddChild(_hangar);

        var pad2a = new Control { CustomMinimumSize = new Vector2(0f, 10f) };
        box.AddChild(pad2a);

        // v0.99: экран настроек (видео/аудио/геймплей/биндинги)
        _settings = new Button { Text = "НАСТРОЙКИ", CustomMinimumSize = new Vector2(360f, 38f) };
        _settings.AddThemeFontSizeOverride("font_size", 15);
        _settings.Pressed += OnSettingsPressed;
        box.AddChild(_settings);

        var pad2b = new Control { CustomMinimumSize = new Vector2(0f, 10f) };
        box.AddChild(pad2b);

        // v1.00: прогресс пилота (ачивки/статистика/лидерборд)
        _progress = new Button { Text = "ПРОГРЕСС", CustomMinimumSize = new Vector2(360f, 38f) };
        _progress.AddThemeFontSizeOverride("font_size", 15);
        _progress.Pressed += OnProgressPressed;
        box.AddChild(_progress);

        var pad2c = new Control { CustomMinimumSize = new Vector2(0f, 10f) };
        box.AddChild(pad2c);

        _quit = new Button { Text = "ВЫХОД", CustomMinimumSize = new Vector2(360f, 38f) };
        _quit.AddThemeFontSizeOverride("font_size", 15);
        _quit.Pressed += OnQuitPressed;
        box.AddChild(_quit);

        var pad3 = new Control { CustomMinimumSize = new Vector2(0f, 16f) };
        box.AddChild(pad3);

        _profileLine = MakeLabel("", 13, new Color(0.6f, 0.85f, 1f, 0.9f));
        _profileLine.HorizontalAlignment = HorizontalAlignment.Center;
        box.AddChild(_profileLine);

        // v0.93: выбор локации — ◀ / ▶ перебирают пресеты LocationCatalog.
        // Применяется при «НАЧАТЬ ПОЛЁТ»: мир пересобирается на новом центре.
        var locRow = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        box.AddChild(locRow);
        var locPrev = new Button { Text = "◀", CustomMinimumSize = new Vector2(46f, 34f) };
        locPrev.Pressed += OnLocPrev;
        locRow.AddChild(locPrev);
        _locLabel = MakeLabel("Локация: Горно-Алтайск", 15, new Color(0.85f, 0.95f, 1f));
        _locLabel.CustomMinimumSize = new Vector2(280f, 34f);
        _locLabel.HorizontalAlignment = HorizontalAlignment.Center;
        _locLabel.VerticalAlignment = VerticalAlignment.Center;
        locRow.AddChild(_locLabel);
        var locNext = new Button { Text = "▶", CustomMinimumSize = new Vector2(46f, 34f) };
        locNext.Pressed += OnLocNext;
        locRow.AddChild(locNext);
        _locHint = MakeLabel("выбранная локация применится при запуске полёта", 11,
            new Color(0.55f, 0.65f, 0.78f, 0.85f));
        _locHint.HorizontalAlignment = HorizontalAlignment.Center;
        box.AddChild(_locHint);

        // Подсказка по управлению (низ экрана) и версия (левый низ)
        _hint = MakeLabel(
            "W/S — газ · A/D — рыскание · стрелки / IJKL — наклон · мышь — камера · " +
            "Space — фото · V — вид (FPV/3-е лицо/станция) · H — возврат · Tab — задания · Esc — пауза",
            12, new Color(0.75f, 0.85f, 0.95f, 0.8f), wrap: true);
        _hint.SetAnchorsPreset(Control.LayoutPreset.CenterBottom);
        _hint.OffsetLeft = -430f;
        _hint.OffsetRight = 430f;
        _hint.OffsetTop = -66f;
        _hint.OffsetBottom = -14f;
        _hint.HorizontalAlignment = HorizontalAlignment.Center;
        AddChild(_hint);

        var ver = MakeLabel("v1.00.0 · Godot 4.7 · данные OpenStreetMap (ODbL)", 11,
            new Color(0.55f, 0.65f, 0.78f, 0.8f));
        ver.SetAnchorsPreset(Control.LayoutPreset.BottomLeft);
        ver.Position = new Vector2(14f, -26f);
        AddChild(ver);
    }

    private void OnStartPressed()
    {
        Audio?.UiClick();
        StartRequested?.Invoke();
    }

    private void OnHangarPressed()
    {
        Audio?.UiClick();
        HangarRequested?.Invoke();
    }

    private void OnSettingsPressed()
    {
        Audio?.UiClick();
        SettingsRequested?.Invoke();
    }

    private void OnProgressPressed()
    {
        Audio?.UiClick();
        ProgressRequested?.Invoke();
    }

    /// <summary>v0.99: видимость подсказки управления (настройки → геймплей).</summary>
    public void SetHintsVisible(bool on)
    {
        if (_hint != null) _hint.Visible = on;
    }

    private void OnQuitPressed()
    {
        Audio?.UiClick();
        QuitRequested?.Invoke();
    }

    // v0.93: перебор пресетов локаций по кругу
    private void OnLocPrev()
    {
        Audio?.UiClick();
        _selectedLocation = LocationCatalog.Prev(_selectedLocation).Key;
        UpdateLocationLabel();
    }

    private void OnLocNext()
    {
        Audio?.UiClick();
        _selectedLocation = LocationCatalog.Next(_selectedLocation).Key;
        UpdateLocationLabel();
    }

    private void UpdateLocationLabel()
    {
        _locLabel.Text = $"Локация: {LocationCatalog.Find(_selectedLocation).NameRu}";
    }

    /// <summary>Открыть меню: first=true — старт игры («НАЧАТЬ ПОЛЁТ»),
    /// иначе пауза («ПРОДОЛЖИТЬ»). profile — строка профиля пилота.</summary>
    public void Open(bool first, GameProfile profile)
    {
        _firstStart = first;
        Visible = true;
        _start.Text = first ? "НАЧАТЬ ПОЛЁТ" : "ПРОДОЛЖИТЬ";
        _profileLine.Text = profile == null ? "" :
            $"Пилот: уровень {profile.Level} · {profile.Money} ₽ · " +
            $"миссий {profile.MissionsDone} · фото {profile.PhotosTotal} · крашей {profile.Crashes}";
        // v0.93: локация — из профиля (или дефолт для нового сейва)
        _selectedLocation = profile?.LocationKey ?? "gorno-altaysk";
        UpdateLocationLabel();
    }

    public void Close() => Visible = false;

    public bool IsFirstStart => _firstStart;

    private static Label MakeLabel(string text, int size, Color color,
        int outline = 0, bool wrap = false)
    {
        var l = new Label { Text = text };
        l.AddThemeFontSizeOverride("font_size", size);
        l.AddThemeColorOverride("font_color", color);
        l.MouseFilter = Control.MouseFilterEnum.Ignore;
        if (outline > 0)
        {
            l.AddThemeColorOverride("font_outline_color", new Color(0, 0.05f, 0.1f, 0.95f));
            l.AddThemeConstantOverride("outline_size", outline);
        }
        if (wrap)
        {
            l.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        }
        return l;
    }
}
