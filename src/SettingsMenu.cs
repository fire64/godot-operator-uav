using Godot;
using System;

namespace GodotOsmRender;

/// <summary>
/// Модальное окно настроек рендера (клавиша O / F10 или кнопка в HUD).
/// Сохраняет параметры в RenderSettings и применяет к сцене.
/// </summary>
public sealed partial class SettingsMenu : PanelContainer
{
    private readonly RenderSettings _settings;
    private readonly Action<RenderSettings, bool> _onApply;
    private readonly Action _onClose;

    private CheckBox _cbStream, _cbGrass, _cbLabels, _cbSigns,
        _cbTraffic, _cbTransit, _cbPeds, _cbShadows, _cbFog;
    private HSlider _slGrassBudget, _slGrassDist, _slSatZoom;
    private Label _lblBudget, _lblDist, _lblSatZoom;
    private OptionButton _optTime, _optWeather, _optSky;

    private static readonly string[] TimeKeys = { "15", "dusk", "night", "auto" };
    private static readonly string[] WeatherKeys = { "clear", "overcast", "rain", "fog" };
    private static readonly string[] SkyKeys = { "layered", "volumetric", "static", "physical" };

    public SettingsMenu(RenderSettings settings,
        Action<RenderSettings, bool> onApply, Action onClose)
    {
        _settings = settings;
        _onApply = onApply;
        _onClose = onClose;

        Name = "settings_menu";
        ProcessMode = ProcessModeEnum.Always;
        AnchorLeft = 0.5f; AnchorRight = 0.5f;
        AnchorTop = 0.5f; AnchorBottom = 0.5f;
        OffsetLeft = -270; OffsetRight = 270;
        OffsetTop = -285; OffsetBottom = 285;

        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.08f, 0.10f, 0.14f, 0.94f),
            BorderColor = new Color(0.28f, 0.45f, 0.65f, 0.85f),
            BorderWidthLeft = 2, BorderWidthRight = 2,
            BorderWidthTop = 2, BorderWidthBottom = 2,
            CornerRadiusTopLeft = 10, CornerRadiusTopRight = 10,
            CornerRadiusBottomLeft = 10, CornerRadiusBottomRight = 10,
            ContentMarginLeft = 18, ContentMarginRight = 18,
            ContentMarginTop = 14, ContentMarginBottom = 14,
        };
        AddThemeStyleboxOverride("panel", style);
        BuildUi();
        SyncFromSettings();
    }

    private void BuildUi()
    {
        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 8);
        AddChild(root);

        var title = new Label
        {
            Text = "Настройки рендера (O — открыть/закрыть)",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        title.AddThemeFontSizeOverride("font_size", 18);
        root.AddChild(title);

        var scroll = new ScrollContainer
        {
            SizeFlagsVertical = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(480, 420),
        };
        root.AddChild(scroll);

        var body = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        body.AddThemeConstantOverride("separation", 6);
        scroll.AddChild(body);

        _cbStream = AddCheck(body, "Динамическая подгрузка тайлов (GOR_STREAM)");
        _cbGrass = AddCheck(body, "Трава и кусты (GOR_GRASS)");

        (_slGrassBudget, _lblBudget) = AddSlider(body, "Плотность травы", 1000, 40000, 1000);
        (_slGrassDist, _lblDist) = AddSlider(body, "Дальность травы (м)", 60, 400, 10);
        (_slSatZoom, _lblSatZoom) = AddSlider(body, "Зум спутника (z12–z17)", 12, 17, 1);

        _cbLabels = AddCheck(body, "Плавающие подписи (улицы, площади, POI)");
        _cbSigns = AddCheck(body, "3D-вывески и адресные таблички (GOR_SIGNS)");
        _cbTraffic = AddCheck(body, "Автомобильный/трамвайный/речной трафик");
        _cbTransit = AddCheck(body, "Общественный транспорт (автобусы/троллейбусы)");
        _cbPeds = AddCheck(body, "Жители города / пешеходы (GOR_PEDS)");
        _cbShadows = AddCheck(body, "Тени от солнца (GOR_SHADOWS)");
        _cbFog = AddCheck(body, "Атмосферный туман (GOR_FOG)");

        _optTime = AddOption(body, "Время суток:", new[] { "День (15:00)", "Закат / сумерки", "Ночь", "Авто-цикл (GOR_DAYTIME=auto)" });
        _optWeather = AddOption(body, "Погода:", new[] { "Ясно", "Пасмурно", "Дождь", "Туман" });
        _optSky = AddOption(body, "Небо:", new[] { "Слоистые облака (layered)", "Объёмные облака (volumetric)", "Статическое (static)", "Физическое (physical)" });

        var btns = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        btns.AddThemeConstantOverride("separation", 8);
        root.AddChild(btns);

        var btnReset = new Button { Text = "Сброс" };
        btnReset.Pressed += () => { SyncValues(new RenderSettings()); };
        btns.AddChild(btnReset);

        var btnApply = new Button { Text = "Применить" };
        btnApply.Pressed += () => { CollectTo(_settings); _onApply?.Invoke(_settings, false); };
        btns.AddChild(btnApply);

        var btnReload = new Button { Text = "Сохранить и перезагрузить" };
        btnReload.Pressed += () => { CollectTo(_settings); _onApply?.Invoke(_settings, true); };
        btns.AddChild(btnReload);

        var btnClose = new Button { Text = "Закрыть" };
        btnClose.Pressed += () => _onClose?.Invoke();
        btns.AddChild(btnClose);
    }

    private static CheckBox AddCheck(VBoxContainer parent, string text)
    {
        var cb = new CheckBox { Text = text };
        parent.AddChild(cb);
        return cb;
    }

    private static (HSlider, Label) AddSlider(VBoxContainer parent, string caption,
        double min, double max, double step)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        parent.AddChild(row);
        var lbl = new Label { Text = caption, CustomMinimumSize = new Vector2(180, 0) };
        row.AddChild(lbl);
        var sl = new HSlider
        {
            MinValue = min, MaxValue = max, Step = step,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        row.AddChild(sl);
        var valLbl = new Label { CustomMinimumSize = new Vector2(64, 0), HorizontalAlignment = HorizontalAlignment.Right };
        row.AddChild(valLbl);
        sl.ValueChanged += v => valLbl.Text = ((int)v).ToString();
        return (sl, valLbl);
    }

    private static OptionButton AddOption(VBoxContainer parent, string caption, string[] items)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        parent.AddChild(row);
        row.AddChild(new Label { Text = caption, CustomMinimumSize = new Vector2(150, 0) });
        var opt = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        foreach (string it in items) opt.AddItem(it);
        row.AddChild(opt);
        return opt;
    }

    public void SyncFromSettings() => SyncValues(_settings);

    private void SyncValues(RenderSettings s)
    {
        _cbStream.ButtonPressed = s.StreamingEnabled;
        _cbGrass.ButtonPressed = s.GrassEnabled;
        _slGrassBudget.Value = s.GrassBudget;
        _lblBudget.Text = s.GrassBudget.ToString();
        _slGrassDist.Value = s.GrassDistance;
        _lblDist.Text = ((int)s.GrassDistance).ToString();
        _slSatZoom.Value = Math.Clamp(s.SatelliteZoom, 12, 17);
        _lblSatZoom.Text = Math.Clamp(s.SatelliteZoom, 12, 17).ToString();
        _cbLabels.ButtonPressed = s.LabelsEnabled;
        _cbSigns.ButtonPressed = s.SignsEnabled;
        _cbTraffic.ButtonPressed = s.TrafficEnabled;
        _cbTransit.ButtonPressed = s.TransitEnabled;
        _cbPeds.ButtonPressed = s.PedsEnabled;
        _cbShadows.ButtonPressed = s.ShadowsEnabled;
        _cbFog.ButtonPressed = s.FogEnabled;

        _optTime.Selected = Math.Max(0, Array.IndexOf(TimeKeys, s.TimeMode));
        _optWeather.Selected = Math.Max(0, Array.IndexOf(WeatherKeys, s.Weather));
        _optSky.Selected = Math.Max(0, Array.IndexOf(SkyKeys, s.SkyMode));
    }

    private void CollectTo(RenderSettings s)
    {
        s.StreamingEnabled = _cbStream.ButtonPressed;
        s.GrassEnabled = _cbGrass.ButtonPressed;
        s.GrassBudget = (int)_slGrassBudget.Value;
        s.GrassDistance = (float)_slGrassDist.Value;
        s.SatelliteZoom = (int)_slSatZoom.Value;
        s.LabelsEnabled = _cbLabels.ButtonPressed;
        s.SignsEnabled = _cbSigns.ButtonPressed;
        s.TrafficEnabled = _cbTraffic.ButtonPressed;
        s.TransitEnabled = _cbTransit.ButtonPressed;
        s.PedsEnabled = _cbPeds.ButtonPressed;
        s.ShadowsEnabled = _cbShadows.ButtonPressed;
        s.FogEnabled = _cbFog.ButtonPressed;
        s.TimeMode = TimeKeys[Math.Clamp(_optTime.Selected, 0, TimeKeys.Length - 1)];
        s.Weather = WeatherKeys[Math.Clamp(_optWeather.Selected, 0, WeatherKeys.Length - 1)];
        s.SkyMode = SkyKeys[Math.Clamp(_optSky.Selected, 0, SkyKeys.Length - 1)];
    }
}
