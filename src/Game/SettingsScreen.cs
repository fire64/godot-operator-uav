using Godot;
using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// Экран настроек главного меню (v0.99): вкладки Видео / Аудио /
/// Геймплей / Клавиши. Видео редактирует RenderSettings (применяется
/// через Main.OnApplySettings — как модалка F10 в полёте), остальное —
/// GameSettings (settings.json в user://). Любое изменение применяется
/// сразу и сохраняется; событие Applied — для рантайма (шины аудио,
/// чувствительность мыши, биндинги). Вся вёрстка — кодом.
/// </summary>
public sealed partial class SettingsScreen : CanvasLayer
{
    public event Action Applied;                       // аудио/геймплей/биндинги изменились
    public event Action<RenderSettings> VideoApplied;  // видео изменилось
    public event Action Closed;

    private readonly GameSettings _settings;
    private readonly RenderSettings _render;
    private readonly Action _onSaveVideo;              // сохранить render_settings.json + применить

    private TabBar _tabs;
    private Control[] _pages;
    private Label _toast;
    private string _capturingAction;                   // «нажмите клавишу…»
    private readonly List<Button> _keyButtons = new();
    private readonly List<string> _keyActions = new();
    private VBoxContainer _root;                       // корневой VBox панели

    public SettingsScreen(GameSettings settings, RenderSettings render, Action onSaveVideo)
    {
        _settings = settings;
        _render = render;
        _onSaveVideo = onSaveVideo;
        Layer = 45;
        Visible = false;
    }

    public override void _Ready()
    {
        var dim = new ColorRect { Color = new Color(0.01f, 0.03f, 0.06f, 0.72f) };
        dim.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(dim);

        var center = new CenterContainer();
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(center);

        var panel = new PanelContainer();
        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.06f, 0.09f, 0.13f, 0.97f),
            BorderColor = new Color(0.28f, 0.45f, 0.65f, 0.9f),
            BorderWidthLeft = 2, BorderWidthRight = 2,
            BorderWidthTop = 2, BorderWidthBottom = 2,
            CornerRadiusTopLeft = 12, CornerRadiusTopRight = 12,
            CornerRadiusBottomLeft = 12, CornerRadiusBottomRight = 12,
            ContentMarginLeft = 22, ContentMarginRight = 22,
            ContentMarginTop = 16, ContentMarginBottom = 16,
        };
        panel.AddThemeStyleboxOverride("panel", style);
        center.AddChild(panel);

        var root = new VBoxContainer { CustomMinimumSize = new Vector2(880f, 560f) };
        root.AddThemeConstantOverride("separation", 10);
        panel.AddChild(root);
        _root = root;

        var title = MakeLabel("НАСТРОЙКИ", 26, new Color(0.45f, 0.85f, 1f));
        title.HorizontalAlignment = HorizontalAlignment.Center;
        root.AddChild(title);

        _tabs = new TabBar();
        foreach (var n in new[] { "Видео", "Аудио", "Геймплей", "Клавиши" })
            _tabs.AddTab(n);
        _tabs.TabSelected += i => ShowPage((int)i);
        root.AddChild(_tabs);

        _pages = new Control[4];
        _pages[0] = BuildVideoPage();
        _pages[1] = BuildAudioPage();
        _pages[2] = BuildGameplayPage();
        _pages[3] = BuildKeysPage();
        foreach (var p in _pages)
        {
            root.AddChild(p);
            p.Visible = false;
        }

        _toast = MakeLabel("", 12, new Color(0.55f, 0.95f, 0.6f, 0.9f));
        _toast.HorizontalAlignment = HorizontalAlignment.Center;
        root.AddChild(_toast);

        var buttons = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        root.AddChild(buttons);
        var reset = new Button { Text = "СБРОСИТЬ ВСЁ", CustomMinimumSize = new Vector2(180f, 36f) };
        reset.Pressed += OnResetAll;
        buttons.AddChild(reset);
        var pad = new Control { CustomMinimumSize = new Vector2(24f, 0f) };
        buttons.AddChild(pad);
        var close = new Button { Text = "ЗАКРЫТЬ", CustomMinimumSize = new Vector2(180f, 36f) };
        close.Pressed += Close;
        buttons.AddChild(close);

        _tabs.CurrentTab = 0;
        ShowPage(0);
    }

    private Control BuildVideoPage()
    {
        var scroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            CustomMinimumSize = new Vector2(0f, 430f),   // без min-высоты VBox схлопывает контент в ноль
        };
        var page = new VBoxContainer { CustomMinimumSize = new Vector2(860f, 0f) };
        page.AddThemeConstantOverride("separation", 10);
        scroll.AddChild(page);

        // --- СЕКЦИЯ «ЭКРАН» (v1.00): разрешение/окно/vsync/антиалиасинг ------
        var ds = _settings.Display;
        page.AddChild(MakeLabel("ЭКРАН", 13, Color(0.45f, 0.85f, 1f)));

        var dgrid = new GridContainer { Columns = 3 };
        dgrid.AddThemeConstantOverride("h_separation", 26);
        dgrid.AddThemeConstantOverride("v_separation", 8);
        page.AddChild(dgrid);

        void DOpt(string label, string[] keys, string[] names, string val, Action<string> set)
        {
            var cell = new VBoxContainer();
            cell.AddChild(MakeLabel(label, 13, Color(0.85f, 0.92f, 1f)));
            var ob = new OptionButton { CustomMinimumSize = new Vector2(250f, 30f) };
            foreach (var n in names) ob.AddItem(n);
            ob.Selected = Math.Max(Array.IndexOf(keys, val), 0);
            ob.ItemSelected += i => { set(keys[(int)i]); OnDisplayChanged(); };
            cell.AddChild(ob);
            dgrid.AddChild(cell);
        }

        // Разрешение: список из DisplaySettings (авто + нативное + ходовые)
        var resCell = new VBoxContainer();
        resCell.AddChild(MakeLabel("Разрешение", 13, Color(0.85f, 0.92f, 1f)));
        var resOb = new OptionButton { CustomMinimumSize = new Vector2(250f, 30f) };
        var choices = DisplaySettings.ResolutionChoices();
        int resSel = 0;
        for (int i = 0; i < choices.Count; i++)
        {
            resOb.AddItem(choices[i].Label);
            if (choices[i].W == ds.Width && choices[i].H == ds.Height) resSel = i;
        }
        resOb.Selected = resSel;
        resOb.ItemSelected += i =>
        {
            var c = choices[(int)i];
            _settings.Display.Width = c.W;
            _settings.Display.Height = c.H;
            OnDisplayChanged();
        };
        resCell.AddChild(resOb);
        dgrid.AddChild(resCell);

        DOpt("Режим окна", DisplaySettings.WindowModeKeys, DisplaySettings.WindowModeNames,
            ds.WindowMode, v => _settings.Display.WindowMode = v);
        DOpt("Вертикальная синхр.", DisplaySettings.VSyncKeys, DisplaySettings.VSyncNames,
            ds.VSync, v => _settings.Display.VSync = v);
        DOpt("Сглаживание (MSAA 3D)", DisplaySettings.MsaaKeys, DisplaySettings.MsaaNames,
            ds.Msaa, v => _settings.Display.Msaa = v);

        void DCb(string label, bool val, Action<bool> set)
        {
            var cb = new CheckBox { ButtonPressed = val, Text = label };
            cb.Toggled += on => { set(on); OnDisplayChanged(); };
            dgrid.AddChild(cb);
        }
        DCb("FXAA (быстрое сглаживание)", ds.Fxaa, v => _settings.Display.Fxaa = v);
        DCb("TAA (временное сглаживание)", ds.Taa, v => _settings.Display.Taa = v);

        // Масштаб рендера
        var scaleCell = new VBoxContainer();
        var scaleLbl = MakeLabel($"Масштаб рендера 3D: ×{ds.RenderScale:F2}", 13, Color(0.85f, 0.92f, 1f));
        scaleCell.AddChild(scaleLbl);
        var scaleSl = new HSlider
        {
            MinValue = 0.5, MaxValue = 2.0, Step = 0.05, Value = ds.RenderScale,
            CustomMinimumSize = new Vector2(250f, 22f),
        };
        scaleSl.ValueChanged += v =>
        {
            _settings.Display.RenderScale = (float)v;
            scaleLbl.Text = $"Масштаб рендера 3D: ×{v:F2}";
            OnDisplayChanged();
        };
        scaleCell.AddChild(scaleSl);
        dgrid.AddChild(scaleCell);

        // Лимит FPS
        var fpsCell = new VBoxContainer();
        fpsCell.AddChild(MakeLabel("Лимит FPS", 13, Color(0.85f, 0.92f, 1f)));
        var fpsOb = new OptionButton { CustomMinimumSize = new Vector2(250f, 30f) };
        foreach (var f in DisplaySettings.FpsCapChoices)
            fpsOb.AddItem(f == 0 ? "Без лимита" : $"{f}");
        int fpsSel = Array.IndexOf(DisplaySettings.FpsCapChoices, ds.FpsCap);
        fpsOb.Selected = Math.Max(fpsSel, 0);
        fpsOb.ItemSelected += i =>
        {
            _settings.Display.FpsCap = DisplaySettings.FpsCapChoices[(int)i];
            OnDisplayChanged();
        };
        fpsCell.AddChild(fpsOb);
        dgrid.AddChild(fpsCell);

        // --- СЕКЦИЯ «МИР И РЕНДЕР» (RenderSettings) --------------------------
        page.AddChild(MakeLabel("МИР И РЕНДЕР", 13, Color(0.45f, 0.85f, 1f)));
        var grid = new GridContainer { Columns = 2 };
        grid.AddThemeConstantOverride("h_separation", 40);
        grid.AddThemeConstantOverride("v_separation", 8);
        page.AddChild(grid);

        // ЛЕВАЯ КОЛОНКА: переключатели
        var left = new VBoxContainer { CustomMinimumSize = new Vector2(380f, 0f) };
        grid.AddChild(left);
        void Cb(string label, bool val, Action<bool> set)
        {
            var cb = new CheckBox { ButtonPressed = val, Text = label };
            cb.Toggled += on => { set(on); OnVideoChanged(); };
            left.AddChild(cb);
        }
        Cb("Стриминг тайлов (большой мир)", _render.StreamingEnabled, v => _render.StreamingEnabled = v);
        Cb("Трава", _render.GrassEnabled, v => _render.GrassEnabled = v);
        Cb("Подписи объектов", _render.LabelsEnabled, v => _render.LabelsEnabled = v);
        Cb("Дорожные знаки", _render.SignsEnabled, v => _render.SignsEnabled = v);
        Cb("Транспорт", _render.TrafficEnabled, v => _render.TrafficEnabled = v);
        Cb("Общественный транспорт", _render.TransitEnabled, v => _render.TransitEnabled = v);
        Cb("Пешеходы", _render.PedsEnabled, v => _render.PedsEnabled = v);
        Cb("Тени", _render.ShadowsEnabled, v => _render.ShadowsEnabled = v);
        Cb("Туман", _render.FogEnabled, v => _render.FogEnabled = v);

        // ПРАВАЯ КОЛОНКА: слайдеры и режимы
        var right = new VBoxContainer { CustomMinimumSize = new Vector2(380f, 0f) };
        grid.AddChild(right);
        void Sl(string label, float val, float min, float max, int step, Action<float> set, string fmt)
        {
            right.AddChild(MakeLabel($"{label}: {string.Format(fmt, val)}", 14, Color(0.85f, 0.92f, 1f)));
            var sl = new HSlider { MinValue = min, MaxValue = max, Step = step, Value = val,
                CustomMinimumSize = new Vector2(340f, 22f) };
            var lbl = (Label)right.GetChild(right.GetChildCount() - 1);
            sl.ValueChanged += v => { set((float)v); lbl.Text = $"{label}: {string.Format(fmt, v)}"; OnVideoChanged(); };
            right.AddChild(sl);
        }
        Sl("Плотность травы", _render.GrassBudget, 1000, 40000, 500, v => _render.GrassBudget = (int)v, "{0:F0}");
        Sl("Дальность травы, м", _render.GrassDistance, 60, 400, 10, v => _render.GrassDistance = v, "{0:F0}");
        Sl("Зум спутника", _render.SatelliteZoom, 13, 17, 1, v => _render.SatelliteZoom = (int)v, "{0:F0}");

        void Opt(string label, string[] keys, string[] names, string val, Action<string> set)
        {
            right.AddChild(MakeLabel(label, 14, Color(0.85f, 0.92f, 1f)));
            var ob = new OptionButton { CustomMinimumSize = new Vector2(340f, 30f) };
            int sel = Array.IndexOf(keys, val);
            foreach (var n in names) ob.AddItem(n);
            ob.Selected = Math.Max(sel, 0);
            ob.ItemSelected += i => { set(keys[(int)i]); OnVideoChanged(); };
            right.AddChild(ob);
        }
        Opt("Время суток", new[] { "15", "dusk", "night", "auto" },
            new[] { "День", "Закат", "Ночь", "Авто" }, _render.TimeMode, v => _render.TimeMode = v);
        Opt("Погода", new[] { "clear", "overcast", "rain", "fog" },
            new[] { "Ясно", "Облачно", "Дождь", "Туман" }, _render.Weather, v => _render.Weather = v);
        Opt("Небо", new[] { "layered", "volumetric", "static", "physical" },
            new[] { "Многослойное", "Объёмное", "Статичное", "Физическое" }, _render.SkyMode, v => _render.SkyMode = v);
        return scroll;
    }

    private Control BuildAudioPage()
    {
        var scroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            CustomMinimumSize = new Vector2(0f, 430f),   // без min-высоты VBox схлопывает контент в ноль
        };
        var box = new VBoxContainer { CustomMinimumSize = new Vector2(780f, 0f) };
        box.AddThemeConstantOverride("separation", 6);
        scroll.AddChild(box);

        var mute = new CheckBox { ButtonPressed = _settings.Audio.Mute, Text = "Без звука (mute)" };
        mute.Toggled += on => { _settings.Audio.Mute = on; OnAudioChanged(); };
        box.AddChild(mute);

        void Sl(string label, int val, Action<int> set)
        {
            var lbl = MakeLabel($"{label}: {val} %", 14, Color(0.85f, 0.92f, 1f));
            box.AddChild(lbl);
            var sl = new HSlider { MinValue = 0, MaxValue = 100, Step = 1, Value = val,
                CustomMinimumSize = new Vector2(760f, 24f) };
            sl.ValueChanged += v =>
            {
                set((int)v);
                lbl.Text = $"{label}: {v:F0} %";
                OnAudioChanged();
            };
            box.AddChild(sl);
        }
        Sl("Общая громкость", _settings.Audio.Master, v => _settings.Audio.Master = v);
        Sl("Музыка (меню)", _settings.Audio.Music, v => _settings.Audio.Music = v);
        Sl("Эффекты (мотор, ветер, взрывы)", _settings.Audio.Sfx, v => _settings.Audio.Sfx = v);
        Sl("Интерфейс", _settings.Audio.Ui, v => _settings.Audio.Ui = v);
        box.AddChild(MakeLabel("Громкость применяется на шины AudioServer: Master / Music / Sfx / Ui.",
            12, Color(0.55f, 0.65f, 0.78f, 0.9f)));
        return scroll;
    }

    private Control BuildGameplayPage()
    {
        var scroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            CustomMinimumSize = new Vector2(0f, 430f),   // без min-высоты VBox схлопывает контент в ноль
        };
        var box = new VBoxContainer { CustomMinimumSize = new Vector2(780f, 0f) };
        box.AddThemeConstantOverride("separation", 6);
        scroll.AddChild(box);

        var gp = _settings.Gameplay;
        void Sl(string label, float val, Action<float> set)
        {
            var lbl = MakeLabel($"{label}: ×{val:F2}", 14, Color(0.85f, 0.92f, 1f));
            box.AddChild(lbl);
            var sl = new HSlider { MinValue = 0.2, MaxValue = 3.0, Step = 0.05, Value = val,
                CustomMinimumSize = new Vector2(760f, 24f) };
            sl.ValueChanged += v =>
            {
                set((float)v);
                lbl.Text = $"{label}: ×{v:F2}";
                OnApplied();
            };
            box.AddChild(sl);
        }
        Sl("Чувствительность мыши (рыскание)", gp.MouseSensitivity, v => gp.MouseSensitivity = v);
        Sl("Чувствительность камеры (наклон)", gp.GimbalSensitivity, v => gp.GimbalSensitivity = v);

        void Cb(string label, bool val, Action<bool> set)
        {
            var cb = new CheckBox { ButtonPressed = val, Text = label };
            cb.Toggled += on => { set(on); OnApplied(); };
            box.AddChild(cb);
        }
        Cb("Инверсия наклона камеры (мышь по Y)", gp.InvertMouseY, v => gp.InvertMouseY = v);
        Cb("Тряска камеры при взрывах", gp.CameraShake, v => gp.CameraShake = v);
        Cb("Подсказки управления в меню", gp.ShowHints, v => gp.ShowHints = v);
        box.AddChild(MakeLabel("×1.00 — значения по умолчанию; стрелки остаются " +
            "альтернативой наклона/крена при любом биндинге.",
            12, Color(0.55f, 0.65f, 0.78f, 0.9f)));
        return scroll;
    }

    private Control BuildKeysPage()
    {
        var scroll = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            CustomMinimumSize = new Vector2(0f, 360f) };
        var grid = new GridContainer { Columns = 2 };
        grid.AddThemeConstantOverride("h_separation", 24);
        grid.AddThemeConstantOverride("v_separation", 4);
        scroll.AddChild(grid);
        _keyButtons.Clear();

        foreach (var (action, label, def) in KeyBindings.Catalog)
        {
            var lbl = MakeLabel(label, 14, Color(0.85f, 0.92f, 1f));
            lbl.VerticalAlignment = VerticalAlignment.Center;
            grid.AddChild(lbl);

            string act = action;   // замыкание
            var btn = new Button { CustomMinimumSize = new Vector2(220f, 30f) };
            btn.Pressed += () => StartCapture(act);
            _keyButtons.Add(btn);
            _keyActions.Add(act);
            grid.AddChild(btn);
        }
        RefreshKeyButtons();
        return scroll;
    }

    private void RefreshKeyButtons()
    {
        for (int i = 0; i < _keyButtons.Count && i < _keyActions.Count; i++)
        {
            string action = _keyActions[i];
            string keyText = _capturingAction == action
                ? "…" : KeyBindings.KeyLabel(_settings.Bindings.KeyOf(action));
            _keyButtons[i].Text = keyText;
        }
    }

    private void StartCapture(string action)
    {
        _capturingAction = action;
        RefreshKeyButtons();
        Toast("Нажмите клавишу… (Esc — отмена)", new Color(0.95f, 0.85f, 0.4f));
    }

    public override void _UnhandledKeyInput(InputEvent e)
    {
        if (_capturingAction == null || e is not InputEventKey k || !k.Pressed || k.Echo)
            return;
        GetViewport().SetInputAsHandled();
        string action = _capturingAction;
        _capturingAction = null;
        if (k.Keycode == Key.Escape)
        {
            Toast("Назначение отменено", Color(0.6f, 0.7f, 0.85f));
        }
        else if (_settings.Bindings.Set(action, k.Keycode, out string swapped))
        {
            OnApplied();
            Toast(swapped == null
                ? $"{KeyBindings.LabelOf(action)}: {KeyBindings.KeyLabel(k.Keycode)}"
                : $"Обмен: «{KeyBindings.LabelOf(swapped)}» ↔ «{KeyBindings.LabelOf(action)}»",
                Color(0.55f, 0.95f, 0.6f));
        }
        else
        {
            Toast("Эта клавиша не назначается (Esc/None)", Color(1f, 0.6f, 0.5f));
        }
        RefreshKeyButtons();
    }

    private void OnVideoChanged()
    {
        _onSaveVideo?.Invoke();       // Main: сохранить render_settings.json + применить к миру
        VideoApplied?.Invoke(_render);
    }

    private void OnAudioChanged()
    {
        _settings.Audio.Clamp();
        _settings.Save();
        Applied?.Invoke();
    }

    /// <summary>v1.00: экран/антиалиасинг — сохранить и применить сразу
    /// (GameRoot в Applied вызывает DisplaySettings.Apply).</summary>
    private void OnDisplayChanged()
    {
        _settings.Display.Clamp();
        _settings.Save();
        Applied?.Invoke();
    }

    private void OnApplied()
    {
        _settings.Gameplay.Clamp();
        _settings.Save();
        Applied?.Invoke();
    }

    private void OnResetAll()
    {
        _settings.Audio = new AudioSettings();
        _settings.Gameplay = new GameplaySettings();
        _settings.Bindings.ResetDefaults();
        _settings.Save();
        Applied?.Invoke();
        Toast("Настройки сброшены к значениям по умолчанию", Color(0.55f, 0.95f, 0.6f));
        // пересобрать вкладки аудио/геймплея/клавиш (видео не трогаем):
        // RemoveChild отсоединяет сразу, MoveChild возвращает на прежнее место
        int cur = _tabs.CurrentTab;
        for (int i = 1; i <= 3; i++)
        {
            var old = _pages[i];
            _root.RemoveChild(old);
            old.QueueFree();
            _pages[i] = i == 1 ? BuildAudioPage() : i == 2 ? BuildGameplayPage() : BuildKeysPage();
            _root.AddChild(_pages[i]);
            _root.MoveChild(_pages[i], 2 + i);
            _pages[i].Visible = i == cur;
        }
        ShowPage(cur);
    }

    /// <summary>Переключить вкладку программно (CI-снимки вкладок).</summary>
    public void SelectTab(int idx)
    {
        idx = Math.Clamp(idx, 0, _pages.Length - 1);
        _tabs.CurrentTab = idx;
        ShowPage(idx);
    }

    private void ShowPage(int idx)
    {
        for (int i = 0; i < _pages.Length; i++)
            if (_pages[i] != null) _pages[i].Visible = i == idx;
        _capturingAction = null;
        RefreshKeyButtons();
    }

    private void Toast(string text, Color c)
    {
        _toast.Text = text;
        _toast.AddThemeColorOverride("font_color", c);
    }

    public void Open()
    {
        Visible = true;
        _tabs.CurrentTab = 0;
        ShowPage(0);
    }

    public void Close()
    {
        _capturingAction = null;
        Visible = false;
        Closed?.Invoke();
    }

    private static Color Color(float r, float g, float b) => new(r, g, b);
    private static Color Color(float r, float g, float b, float a) => new(r, g, b, a);

    private static Label MakeLabel(string text, int size, Color color)
    {
        var l = new Label { Text = text };
        l.AddThemeFontSizeOverride("font_size", size);
        l.AddThemeColorOverride("font_color", color);
        return l;
    }
}
