using Godot;
using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// HUD «Оператора БПЛА»: панель квеста, телеметрия (высота, скорости,
/// батарея, ветер), компас, индикаторы стиков Mode 2, радар с целями,
/// уведомления, вспышка фото, предупреждающие баннеры и доска квестов
/// с магазином апгрейдов. Вся вёрстка — кодом (как OsmInfoPanel).
/// </summary>
public partial class GameHud : CanvasLayer
{
    // Панели
    private PanelContainer _missionPanel;
    private Label _missionTitle, _missionDesc, _missionProgress, _missionTimer;
    private PanelContainer _telemetryPanel;
    private Label _altL, _hdL, _vsL, _batL, _windL, _homeL, _modeL, _viewL;
    private Label _ammoL, _sightL;          // v0.89: боеприпасы и бомбовый прицел
    private StaticNoise _static;            // v0.89: помехи видеолинка в зонах РЭБ
    private SmokeHaze _haze;                // v0.92: дымка завесы в кадре
    public bool Concealed;                  // v0.92: дрон внутри облака дыма
    private ProgressBar _batBar;
    private Label _compass;
    private Label _warnBanner;
    private ColorRect _flash;
    private Label _crosshair;

    // Стики и радар
    private StickIndicator _stickL, _stickR;
    private RadarIndicator _radar;

    // Уведомления
    private VBoxContainer _toasts;
    private readonly List<(Label l, float t)> _toastTimers = new();

    // Доска квестов / магазин
    private PanelContainer _board;
    private VBoxContainer _boardQuests;
    private Label _boardMoney, _boardProfile;
    private ProgressBar _boardXpBar;        // v1.00: прогресс уровня в шапке
    private VBoxContainer _shopBox;
    private Label _shopMoney;   // больше не используется (v0.88: мастерская → ангар)

    // Данные для индикаторов (обновляются GameRoot)
    public Vector3 DronePos, DroneVel = Vector3.Zero;
    public float DroneYaw, GimbalPitch;
    public Vector3 HomePos;
    public string CompassText = "";
    public float Battery = 100f;
    public float WindSpeed;
    public float WindDirRad;
    public string ModeText = "GPS";
    public string ViewText = "ТРЕТЬЕ ЛИЦО";
    public Quest ActiveQuest;
    public List<Quest> Lineup = new();
    public List<QuestTarget> SearchZone;   // зона поиска (круг) для радара
    public float PhotoRadius;
    public GameProfile Profile;

    // v0.89: боевой блок
    public string AmmoText = "";
    public string SightText = "";
    public bool EwActive;

    public event Action<int> QuestSelected;   // индекс линейки
    public event Action HangarRequested;      // v0.88: открыть ангар (G)
    public event Action QuestAbandoned;
    public event Action ProgressRequested;    // v1.00: экран прогресса (ачивки/статы/лидерборд)
    public event Action MenuRequested;        // v0.87: «Меню (пауза)» → главное меню

    private static readonly Color PanelBg = new(0.03f, 0.05f, 0.08f, 0.82f);
    private static readonly Color Accent = new(0.35f, 0.75f, 1f);
    private static readonly Color Warn = new(1f, 0.55f, 0.1f);
    private static readonly Color Bad = new(1f, 0.25f, 0.2f);
    private static readonly Color Good = new(0.4f, 0.9f, 0.5f);

    public override void _Ready()
    {
        // --- Панель квеста (верх-лево) ---
        _missionPanel = MakePanel(12f, 46f, 330f, 0f, false);
        var mv = new VBoxContainer();
        _missionPanel.AddChild(mv);
        _missionTitle = MakeLabel("Квест не выбран", 16, Accent);
        mv.AddChild(_missionTitle);
        _missionDesc = MakeLabel("", 12, new Color(0.85f, 0.9f, 1f), wrap: true);
        mv.AddChild(_missionDesc);
        _missionProgress = MakeLabel("", 13, Colors.White);
        mv.AddChild(_missionProgress);
        _missionTimer = MakeLabel("", 13, Warn);
        mv.AddChild(_missionTimer);
        AddChild(_missionPanel);

        // --- Телеметрия (верх-право) ---
        _telemetryPanel = MakePanel(-250f, 46f, 238f, 0f, right: true);
        var tv = new VBoxContainer();
        _telemetryPanel.AddChild(tv);
        _altL = MakeLabel("ALT 0 м (AGL 0)", 13, Colors.White);
        _hdL = MakeLabel("Скорость 0 м/с", 13, Colors.White);
        _vsL = MakeLabel("Верт. 0.0 м/с", 13, Colors.White);
        _windL = MakeLabel("Ветер 0 м/с", 13, new Color(0.7f, 0.85f, 1f));
        _homeL = MakeLabel("До базы 0 м", 13, new Color(0.85f, 0.9f, 1f));
        _modeL = MakeLabel("Режим GPS", 13, Good);
        _viewL = MakeLabel("V: вид от 3-го лица", 11, new Color(0.6f, 0.7f, 0.8f));
        tv.AddChild(_altL); tv.AddChild(_hdL); tv.AddChild(_vsL);
        tv.AddChild(_windL); tv.AddChild(_homeL); tv.AddChild(_modeL);
        tv.AddChild(_viewL);
        _ammoL = MakeLabel("", 12, new Color(1f, 0.75f, 0.35f));
        _sightL = MakeLabel("", 12, new Color(1f, 0.55f, 0.2f));
        tv.AddChild(_ammoL); tv.AddChild(_sightL);
        var batRow = new HBoxContainer();
        _batBar = new ProgressBar
        {
            MinValue = 0, MaxValue = 100, Value = 100,
            ShowPercentage = false,
            CustomMinimumSize = new Vector2(150f, 14f),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        _batBar.AddThemeStyleboxOverride("background", new StyleBoxFlat
        {
            BgColor = new Color(0.1f, 0.12f, 0.16f),
            CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3,
            CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3,
        });
        _batBar.AddThemeStyleboxOverride("fill", new StyleBoxFlat
        {
            BgColor = Good,
            CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3,
            CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3,
        });
        batRow.AddChild(_batBar);
        _batL = MakeLabel("100%", 13, Good);
        batRow.AddChild(_batL);
        tv.AddChild(batRow);
        AddChild(_telemetryPanel);

        // --- Компас (верх-центр) ---
        _compass = MakeLabel("N", 15, Colors.White);
        _compass.SetAnchorsPreset(Control.LayoutPreset.CenterTop);
        _compass.Position = new Vector2(-40f, 12f);
        _compass.CustomMinimumSize = new Vector2(80f, 20f);
        _compass.HorizontalAlignment = HorizontalAlignment.Center;
        AddChild(_compass);

        // --- Предупреждение (центр-верх) ---
        _warnBanner = MakeLabel("", 18, Colors.White);
        _warnBanner.SetAnchorsPreset(Control.LayoutPreset.CenterTop);
        _warnBanner.Position = new Vector2(-260f, 110f);
        _warnBanner.CustomMinimumSize = new Vector2(520f, 30f);
        _warnBanner.HorizontalAlignment = HorizontalAlignment.Center;
        _warnBanner.Visible = false;
        AddChild(_warnBanner);

        // --- Стики (низ-лево) ---
        _stickL = new StickIndicator { LabelText = "ГАЗ/РЫСКАНИЕ" };
        _stickL.Position = new Vector2(16f, -160f);
        _stickL.SetAnchorsPreset(Control.LayoutPreset.BottomLeft);
        AddChild(_stickL);
        _stickR = new StickIndicator { LabelText = "ТАНГАЖ/КРЕН" };
        _stickR.Position = new Vector2(140f, -160f);
        _stickR.SetAnchorsPreset(Control.LayoutPreset.BottomLeft);
        AddChild(_stickR);

        // --- Радар (низ-право) ---
        _radar = new RadarIndicator();
        _radar.Position = new Vector2(-210f, -210f);
        _radar.SetAnchorsPreset(Control.LayoutPreset.BottomRight);
        AddChild(_radar);

        // --- Уведомления (низ-центр) ---
        _toasts = new VBoxContainer();
        _toasts.SetAnchorsPreset(Control.LayoutPreset.CenterBottom);
        _toasts.Position = new Vector2(-200f, -170f);
        _toasts.CustomMinimumSize = new Vector2(400f, 0f);
        AddChild(_toasts);

        // --- Вспышка фото + прицел ---
        _flash = new ColorRect { Color = new Color(1, 1, 1, 0), MouseFilter = Control.MouseFilterEnum.Ignore };
        _flash.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(_flash);
        _crosshair = MakeLabel("+", 22, new Color(1f, 1f, 1f, 0.75f));
        _crosshair.SetAnchorsPreset(Control.LayoutPreset.Center);
        _crosshair.Position = new Vector2(-10f, -16f);
        AddChild(_crosshair);

        // --- v0.89: помехи РЭБ поверх картинки (включаются GameRoot) ---
        _static = new StaticNoise();
        _static.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _static.Visible = false;
        AddChild(_static);
        _haze = new SmokeHaze();
        _haze.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _haze.Visible = false;
        AddChild(_haze);

        BuildBoard();
    }

    // ------------------------------------------------------------------
    // Доска квестов + магазин
    // ------------------------------------------------------------------

    private void BuildBoard()
    {
        _board = MakePanel(-330f, 0f, 660f, 0f, center: true);
        _board.Visible = false;
        var root = new VBoxContainer { CustomMinimumSize = new Vector2(0f, 400f) };
        root.AddThemeConstantOverride("separation", 8);
        _board.AddChild(root);

        // Шапка: заголовок + деньги
        var head = new HBoxContainer();
        head.AddChild(MakeLabel("ДОСКА ЗАДАНИЙ", 20, Accent));
        var hs = new Control { SizeFlagsHorizontal = Control.SizeFlags.Expand };
        head.AddChild(hs);
        _boardMoney = MakeLabel("", 17, Good);
        head.AddChild(_boardMoney);
        root.AddChild(head);

        _boardProfile = MakeLabel("", 12, new Color(0.7f, 0.8f, 0.9f));
        root.AddChild(_boardProfile);

        // v1.00: XP-бар уровня (текущий уровень → следующий)
        _boardXpBar = new ProgressBar
        {
            MinValue = 0, MaxValue = 1, Value = 0,
            ShowPercentage = false,
            CustomMinimumSize = new Vector2(0f, 6f),
        };
        _boardXpBar.AddThemeStyleboxOverride("background", new StyleBoxFlat
        {
            BgColor = new Color(0.12f, 0.16f, 0.22f),
            CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3,
            CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3,
        });
        _boardXpBar.AddThemeStyleboxOverride("fill", new StyleBoxFlat
        {
            BgColor = Accent,
            CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3,
            CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3,
        });
        root.AddChild(_boardXpBar);

        root.AddChild(MakeLabel("ЗАДАНИЯ", 12, new Color(0.55f, 0.7f, 0.85f)));
        var scroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            CustomMinimumSize = new Vector2(0f, 170f),
        };
        _boardQuests = new VBoxContainer();
        _boardQuests.AddThemeConstantOverride("separation", 8);
        scroll.AddChild(_boardQuests);
        root.AddChild(scroll);

        // Мастерская (компактно: одна кнопка + сводка)
        _shopBox = new VBoxContainer();
        root.AddChild(_shopBox);

        var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        var close = new Button { Text = "Закрыть [Tab]" };
        close.AddThemeFontSizeOverride("font_size", 13);
        close.Pressed += () => ShowBoard(false);
        row.AddChild(close);
        var prog = new Button { Text = "Прогресс" };   // v1.00: ачивки/статы/лидерборд
        prog.AddThemeFontSizeOverride("font_size", 13);
        prog.Pressed += () => ProgressRequested?.Invoke();
        row.AddChild(prog);
        var menuBtn = new Button { Text = "Меню (пауза)" };
        menuBtn.AddThemeFontSizeOverride("font_size", 13);
        menuBtn.Pressed += () =>
        {
            ShowBoard(false);
            MenuRequested?.Invoke();
        };
        row.AddChild(menuBtn);
        root.AddChild(row);
        AddChild(_board);
        RefreshWorkshop();
    }

    private void RefreshWorkshop()
    {
        foreach (var c in _shopBox.GetChildren())
            c.QueueFree();
        var b = new Button { Text = "Открыть ангар (G)" };
        b.AddThemeFontSizeOverride("font_size", 13);
        b.Pressed += () => HangarRequested?.Invoke();
        _shopBox.AddChild(b);
        var sum = MakeLabel(HangarCatalog.SummaryText(Profile) + " · " +
            HangarCatalog.CosmeticText(Profile), 11,
            new Color(0.6f, 0.7f, 0.8f));
        sum.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        sum.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _shopBox.AddChild(sum);
    }

    public void ShowBoard(bool on)
    {
        _board.Visible = on;
        if (on) RefreshBoard();
        Input.MouseMode = on
            ? Input.MouseModeEnum.Visible
            : Input.MouseModeEnum.Captured;
    }

    public bool BoardVisible => _board != null && _board.Visible;

    public void RefreshBoard()
    {
        if (Profile == null) return;
        _boardMoney.Text = $"{Profile.Money:N0} ₽";
        _boardProfile.Text =
            $"Уровень {Profile.Level} · опыт {Profile.Xp} · до следующего {GameProfile.XpToNext(Profile.Xp)} XP · " +
            $"миссий {Profile.MissionsDone} · фото {Profile.PhotosTotal} · крашей {Profile.Crashes} · " +
            $"репутация {Profile.Reputation}/100 ({Profile.ReputationLabel})";
        int lvl = Profile.Level;
        float lo = GameProfile.XpForLevel(lvl);
        float hi = GameProfile.XpForLevel(lvl + 1);
        _boardXpBar.Value = Math.Clamp((Profile.Xp - lo) / Math.Max(1f, hi - lo), 0f, 1f);

        foreach (var c in _boardQuests.GetChildren())
            c.QueueFree();
        for (int i = 0; i < Lineup.Count; i++)
            _boardQuests.AddChild(QuestCard(Lineup[i], i));
        if (ActiveQuest is { Done: false, Failed: false })
        {
            var ab = new Button { Text = "Отменить текущий квест (без штрафа)" };
            ab.AddThemeFontSizeOverride("font_size", 12);
            ab.Pressed += () => QuestAbandoned?.Invoke();
            _boardQuests.AddChild(ab);
        }
        RefreshWorkshop();
    }

    // ------------------------------------------------------------------
    // v1.00: карточка квеста — бейдж типа, награды, чипы, прогресс
    // ------------------------------------------------------------------

    private static (string Text, Color Color) QuestBadge(Quest q) => q.Type switch
    {
        "photo" => ("ФОТО", new Color(0.30f, 0.70f, 0.95f)),
        "delivery" => ("ГРУЗ", new Color(0.95f, 0.62f, 0.25f)),
        "search" => ("ПОИСК", new Color(0.85f, 0.78f, 0.35f)),
        "patrol" => ("ПАТРУЛЬ", new Color(0.45f, 0.80f, 0.50f)),
        "race" => ("ГОНКА", new Color(0.72f, 0.50f, 0.92f)),
        "kamikaze" => ("FPV", new Color(0.85f, 0.30f, 0.30f)),
        _ => ("БОЙ", new Color(0.90f, 0.42f, 0.38f)),
    };

    /// <summary>Доля выполнения квеста 0..1 для прогресс-бара карточки.</summary>
    private static float QuestProgressFrac(Quest q) => Math.Clamp(q.Type switch
    {
        "photo" => q.RequireLanding && q.PhotosPhaseDone
            ? 0.85f
            : (float)q.PhotosTaken / Math.Max(1, q.Targets.Count),
        "delivery" => (q.NextTarget + Math.Clamp(q.HoverProgress, 0f, 1f)) / 2f,
        "patrol" or "race" => (float)q.NextTarget / Math.Max(1, q.Targets.Count),
        "strike" => q.Combat?.Phase switch
        {
            "recon" => 0.25f,
            "fire" => 0.5f,
            "damage" => 0.75f,
            _ => 0.1f,
        },
        "kamikaze" => 0.5f,
        _ => 0f,
    }, 0f, 1f);

    private static StyleBoxFlat CardStyle(Color bg, Color border) => new()
    {
        BgColor = bg,
        BorderColor = border,
        BorderWidthLeft = 2, BorderWidthRight = 2,
        BorderWidthTop = 2, BorderWidthBottom = 2,
        CornerRadiusTopLeft = 9, CornerRadiusTopRight = 9,
        CornerRadiusBottomLeft = 9, CornerRadiusBottomRight = 9,
        ContentMarginLeft = 12, ContentMarginRight = 12,
        ContentMarginTop = 8, ContentMarginBottom = 8,
    };

    /// <summary>Карточка квеста: бейдж типа + название/описание + чипы
    /// условий + награды + строка статуса/прогресса. Вся карточка —
    /// кликабельная кнопка (кроме заблокированных).</summary>
    private Control QuestCard(Quest q, int index)
    {
        bool done = q.Done, failed = q.Failed;
        bool active = ActiveQuest == q && !done && !failed;
        bool locked = ActiveQuest is { Done: false, Failed: false } && !active && !done && !failed;

        Color bg = done ? new Color(0.07f, 0.14f, 0.09f, 0.95f)
            : failed ? new Color(0.14f, 0.07f, 0.07f, 0.95f)
            : active ? new Color(0.08f, 0.13f, 0.20f, 0.97f)
            : new Color(0.06f, 0.09f, 0.13f, 0.95f);
        Color border = active ? Accent
            : done ? Good : failed ? Bad
            : new Color(0.18f, 0.25f, 0.35f, 0.9f);

        // v1.00: карточка — PanelContainer (Button не контейнер: контент
        // не учитывался в размере и наезжал на соседние карточки). Клик —
        // через GuiInput, подсветка — через MouseEntered/Exited.
        var card = new PanelContainer();
        var style = CardStyle(bg, border);
        card.AddThemeStyleboxOverride("panel", style);
        card.MouseFilter = Control.MouseFilterEnum.Stop;
        card.MouseDefaultCursorShape = locked
            ? Control.CursorShape.Arrow : Control.CursorShape.PointingHand;
        if (!locked)
        {
            var hoverStyle = CardStyle(
                new Color(bg.R + 0.04f, bg.G + 0.04f, bg.B + 0.05f, 0.98f), Accent);
            card.MouseEntered += () => card.AddThemeStyleboxOverride("panel", hoverStyle);
            card.MouseExited += () => card.AddThemeStyleboxOverride("panel", style);
            int idx = index;
            card.GuiInput += e =>
            {
                if (e is InputEventMouseButton mb && mb.Pressed &&
                    mb.ButtonIndex == MouseButton.Left)
                    QuestSelected?.Invoke(idx);
            };
        }

        var v = new VBoxContainer();
        v.AddThemeConstantOverride("separation", 4);
        card.AddChild(v);

        // Верх: бейдж + название + награды
        var top = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        top.AddThemeConstantOverride("separation", 10);
        var (badgeText, badgeColor) = QuestBadge(q);
        var badge = new PanelContainer();
        badge.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = badgeColor,
            CornerRadiusTopLeft = 5, CornerRadiusTopRight = 5,
            CornerRadiusBottomLeft = 5, CornerRadiusBottomRight = 5,
            ContentMarginLeft = 7, ContentMarginRight = 7,
            ContentMarginTop = 2, ContentMarginBottom = 2,
        });
        var bl = MakeLabel(badgeText, 11, new Color(0.03f, 0.06f, 0.1f));
        bl.HorizontalAlignment = HorizontalAlignment.Center;
        badge.AddChild(bl);
        top.AddChild(badge);
        top.AddChild(MakeLabel($"{index + 1}. {q.Title}", 15, Colors.White));
        var ts = new Control { SizeFlagsHorizontal = Control.SizeFlags.Expand };
        top.AddChild(ts);
        top.AddChild(MakeLabel($"+{q.RewardMoney:F0} ₽", 14, new Color(1f, 0.85f, 0.35f)));
        top.AddChild(MakeLabel($"+{q.RewardXp:F0} XP", 13, Accent));
        v.AddChild(top);

        // Описание + чипы условий
        var desc = MakeLabel(q.Description, 11, new Color(0.62f, 0.72f, 0.85f));
        desc.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        desc.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        v.AddChild(desc);
        var chips = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Begin };
        chips.AddThemeConstantOverride("separation", 4);
        string chip = $"ур. {q.Level}";
        if (q.Night) chip += " · ночь";
        if (q.WindSpeed >= 0.5f) chip += $" · ветер {q.WindSpeed:F0} м/с";
        if (q.TimeLimitSec > 0) chip += $" · лимит {q.TimeLimitSec:F0} с";
        if (q.RequireLanding) chip += " · нужна посадка";
        chips.AddChild(MakeLabel(chip, 10, new Color(0.5f, 0.62f, 0.78f)));
        v.AddChild(chips);

        // Низ: статус или прогресс (для активного)
        var foot = new HBoxContainer();
        foot.AddThemeConstantOverride("separation", 8);
        string status = done ? "✓ выполнено"
            : failed ? "✗ провалено"
            : active ? "▶ выполняется"
            : locked ? "— завершите текущее" : "нажмите, чтобы взять";
        var sl = MakeLabel(status, 11,
            done ? Good : failed ? Bad : active ? Accent
            : locked ? new Color(0.45f, 0.55f, 0.68f) : new Color(0.6f, 0.75f, 0.9f));
        foot.AddChild(sl);
        if (active)
        {
            var ps = new Control { SizeFlagsHorizontal = Control.SizeFlags.Expand };
            foot.AddChild(ps);
            var pb = new ProgressBar
            {
                MinValue = 0, MaxValue = 1, Value = QuestProgressFrac(q),
                ShowPercentage = false,
                CustomMinimumSize = new Vector2(220f, 8f),
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            };
            pb.AddThemeStyleboxOverride("background", new StyleBoxFlat
            {
                BgColor = new Color(0.12f, 0.16f, 0.22f),
                CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3,
                CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3,
            });
            pb.AddThemeStyleboxOverride("fill", new StyleBoxFlat
            {
                BgColor = Accent,
                CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3,
                CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3,
            });
            foot.AddChild(pb);
            foot.AddChild(MakeLabel($"{QuestProgressFrac(q) * 100f:F0}%", 11, Accent));
        }
        v.AddChild(foot);
        return card;
    }

    // ------------------------------------------------------------------
    // Обновление кадров
    // ------------------------------------------------------------------

    public override void _Process(double delta)
    {
        float dt = (float)delta;

        // Телеметрия
        float ground = GroundSample?.Invoke(DronePos.X, DronePos.Z) ?? 0f;
        float agl = DronePos.Y - ground;
        _altL.Text = $"ALT {DronePos.Y:F0} м (AGL {agl:F0})";
        _hdL.Text = $"Скорость {new Vector2(DroneVel.X, DroneVel.Z).Length():F1} м/с";
        _vsL.Text = $"Верт. {(DroneVel.Y >= 0 ? "+" : "")}{DroneVel.Y:F1} м/с";
        _windL.Text = $"Ветер {WindSpeed:F1} м/с {WindArrow()}";
        float distHome = new Vector2(DronePos.X - HomePos.X, DronePos.Z - HomePos.Z).Length();
        _homeL.Text = $"До базы {distHome:F0} м";
        _modeL.Text = $"Режим {ModeText}";
        _viewL.Text = $"V: {ViewText} · Q/E подвес {GimbalPitch:F0}°";
        _ammoL.Text = AmmoText;
        _ammoL.Visible = !string.IsNullOrEmpty(AmmoText);
        _sightL.Text = SightText;
        _sightL.Visible = !string.IsNullOrEmpty(SightText);
        // Помехи РЭБ: дрожат каждый кадр, пока активны
        _static.Visible = EwActive;
        if (EwActive) _static.QueueRedraw();
        // Дымка завесы: клубы дыма между камерой и миром, пока дрон скрыт
        _haze.Visible = Concealed;
        if (Concealed) _haze.QueueRedraw();
        _batBar.Value = Battery;
        _batL.Text = $"{Battery:F0}%";
        var batCol = Battery > 40f ? Good : Battery > 15f ? Warn : Bad;
        _batL.AddThemeColorOverride("font_color", batCol);
        ((StyleBoxFlat)_batBar.GetThemeStylebox("fill")).BgColor = batCol;
        _compass.Text = CompassText;

        // Стики/радар
        var inp = LastInput;
        _stickL.SetValues(inp.Climb, inp.Yaw);
        _stickR.SetValues(inp.Pitch, inp.Roll);
        _radar.DronePos = DronePos;
        _radar.DroneYaw = DroneYaw;
        _radar.HomePos = HomePos;
        _radar.Quest = ActiveQuest;
        _radar.Lineup = Lineup;
        _radar.QueueRedraw();
        _stickL.QueueRedraw();
        _stickR.QueueRedraw();

        // Панель квеста
        if (ActiveQuest is { } q)
        {
            _missionTitle.Text = q.Title;
            _missionDesc.Text = q.Description;
            _missionProgress.Text = q.ProgressText();
            _missionTimer.Text = q.TimeLimitSec > 0
                ? $"Время: {MathF.Max(0f, q.TimeLimitSec - q.Elapsed):F0} с"
                    + (q.TimeLimitSec - q.Elapsed < 0 ? " — ПРОВАЛ" : "")
                : "";
            _missionTimer.Visible = q.TimeLimitSec > 0;
            _missionPanel.Visible = true;
        }
        else
        {
            _missionTitle.Text = "Нет активного задания [Tab]";
            _missionDesc.Text = "Откройте доску заданий и выберите заказ.";
            _missionProgress.Text = "";
            _missionTimer.Visible = false;
        }

        // Таймеры уведомлений
        for (int i = _toastTimers.Count - 1; i >= 0; i--)
        {
            var (l, t) = _toastTimers[i];
            t -= dt;
            if (t <= 0f)
            {
                _toasts.RemoveChild(l);
                l.QueueFree();
                _toastTimers.RemoveAt(i);
            }
            else if (t < 1.2f)
                l.Modulate = new Color(1, 1, 1, t / 1.2f);
        }
    }

    public Func<float, float, float> GroundSample;
    public FlightInput LastInput;

    private string WindArrow()
    {
        // Стрелка по экрану: север = −Z,yaw дрона не важен (метео)
        float deg = WindDirRad * 180f / MathF.PI;
        string a = deg switch
        {
            >= -22.5f and < 22.5f => "↑",      // южный ветер (дует к северу)
            >= 22.5f and < 67.5f => "↗",
            >= 67.5f and < 112.5f => "→",
            >= 112.5f and < 157.5f => "↘",
            >= 157.5f or < -157.5f => "↓",
            >= -157.5f and < -112.5f => "↙",
            >= -112.5f and < -67.5f => "←",
            _ => "↖",
        };
        return a;
    }

    // ------------------------------------------------------------------
    // События
    // ------------------------------------------------------------------

    /// <summary>След полёта на радаре (v0.95): список мировых точек трека,
    /// обновляется раз в секунду из GPX-записи GameRoot.</summary>
    public void SetTrack(List<Vector3> pts) => _radar.TrackWorld = pts;

    public void Toast(string text, Color? color = null)
    {
        var l = MakeLabel(text, 14, color ?? Colors.White);
        l.HorizontalAlignment = HorizontalAlignment.Center;
        l.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.9f));
        l.AddThemeConstantOverride("outline_size", 6);
        _toasts.AddChild(l);
        _toastTimers.Add((l, 4.5f));
        if (_toastTimers.Count > 5)
        {
            var (l0, _) = _toastTimers[0];
            _toasts.RemoveChild(l0);
            l0.QueueFree();
            _toastTimers.RemoveAt(0);
        }
    }

    public void SetWarning(string text, Color? color = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            _warnBanner.Visible = false;
            return;
        }
        _warnBanner.Text = text;
        _warnBanner.AddThemeColorOverride("font_color", color ?? Colors.White);
        _warnBanner.Visible = true;
    }

    public void PhotoFlash()
    {
        _flash.Color = new Color(1, 1, 1, 0.85f);
        var tw = CreateTween();
        tw.TweenProperty(_flash, "color:a", 0f, 0.35f);
    }

    // ------------------------------------------------------------------
    // Хелперы вёрстки
    // ------------------------------------------------------------------

    private static PanelContainer MakePanel(float x, float y, float width, float height,
        bool right = false, bool center = false)
    {
        var p = new PanelContainer();
        p.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = PanelBg,
            CornerRadiusTopLeft = 8, CornerRadiusTopRight = 8,
            CornerRadiusBottomLeft = 8, CornerRadiusBottomRight = 8,
            ContentMarginLeft = 12, ContentMarginRight = 12,
            ContentMarginTop = 10, ContentMarginBottom = 10,
        });
        p.MouseFilter = Control.MouseFilterEnum.Ignore;
        if (center)
        {
            p.SetAnchorsPreset(Control.LayoutPreset.Center);
            p.Position = new Vector2(x, y);
            p.CustomMinimumSize = new Vector2(width, height);
        }
        else
        {
            p.AnchorLeft = right ? 1f : 0f;
            p.AnchorRight = right ? 1f : 0f;
            p.AnchorTop = 0f;
            p.AnchorBottom = 0f;
            p.OffsetLeft = right ? x : x;
            p.OffsetRight = right ? x + width : x + width;
            p.OffsetTop = y;
            p.OffsetBottom = y + MathF.Max(height, 40f);
            p.GrowHorizontal = right ? Control.GrowDirection.Begin : Control.GrowDirection.End;
        }
        return p;
    }

    private static Label MakeLabel(string text, int size, Color color, bool wrap = false)
    {
        var l = new Label { Text = text };
        l.AddThemeFontSizeOverride("font_size", size);
        l.AddThemeColorOverride("font_color", color);
        l.MouseFilter = Control.MouseFilterEnum.Ignore;
        if (wrap)
        {
            l.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            l.CustomMinimumSize = new Vector2(300f, 0f);
        }
        return l;
    }
}

/// <summary>Дымка завесы (v0.92): серо-белые клубы между камерой и миром +
/// лёгкая вуаль поверх кадра, пока дрон внутри облака. Управляется через
/// HUD.Concealed (GameRoot). Мягкая альтернатива статике РЭБ.</summary>
public partial class SmokeHaze : Control
{
    private readonly Random _rng = new();

    public override void _Draw()
    {
        var size = GetViewportRect().Size;
        // Клубы: крупные полупрозрачные пятна с мягким белым ядром
        for (int i = 0; i < 16; i++)
        {
            float r = 70f + _rng.NextSingle() * 190f;
            var c = new Vector2(_rng.NextSingle() * size.X, _rng.NextSingle() * size.Y);
            float a = 0.10f + _rng.NextSingle() * 0.18f;
            DrawCircle(c, r, new Color(0.86f, 0.87f, 0.9f, a));
            DrawCircle(c, r * 0.55f, new Color(0.94f, 0.94f, 0.96f, a * 0.9f));
        }
        // Вуаль по всему кадру
        DrawRect(new Rect2(Vector2.Zero, size), new Color(0.83f, 0.84f, 0.87f, 0.20f));
    }
}

/// <summary>Помехи видеолинка в зоне РЭБ (v0.89): дрожащая серая рябь
/// поверх картинки. Управляется GameRoot через HUD.EwActive.</summary>
public partial class StaticNoise : Control
{
    private readonly Random _rng = new();

    public override void _Draw()
    {
        var size = GetViewportRect().Size;
        for (int i = 0; i < 110; i++)
        {
            float w = 30f + _rng.NextSingle() * 190f;
            float h = 3f + _rng.NextSingle() * 22f;
            var p = new Vector2(_rng.NextSingle() * size.X, _rng.NextSingle() * size.Y);
            float a = 0.05f + _rng.NextSingle() * 0.22f;
            var gray = new Color(0.8f, 0.82f, 0.85f, a);
            DrawRect(new Rect2(p, new Vector2(w, h)), gray);
        }
        // Тонкие полосы-срывы синхронизации
        for (int i = 0; i < 3; i++)
        {
            float y = _rng.NextSingle() * size.Y;
            DrawRect(new Rect2(new Vector2(0f, y), new Vector2(size.X, 2f + _rng.NextSingle() * 7f)),
                new Color(1f, 1f, 1f, 0.10f));
        }
    }
}

/// <summary>Индикатор стика: рамка + точка положения, подпись.</summary>
public partial class StickIndicator : Control
{
    public string LabelText;
    public float Vx, Vy;   // −1..1

    public void SetValues(float x, float y)
    {
        Vx = x;
        Vy = y;
    }

    public override void _Draw()
    {
        var s = new Vector2(104f, 104f);
        DrawRect(new Rect2(Vector2.Zero, s), new Color(0.03f, 0.05f, 0.08f, 0.82f));
        DrawRect(new Rect2(Vector2.Zero, s), new Color(0.35f, 0.75f, 1f, 0.5f), false, 1.5f);
        DrawLine(new Vector2(s.X / 2, 0), new Vector2(s.X / 2, s.Y),
            new Color(1, 1, 1, 0.15f), 1f);
        DrawLine(new Vector2(0, s.Y / 2), new Vector2(s.X, s.Y / 2),
            new Color(1, 1, 1, 0.15f), 1f);
        var pos = new Vector2(s.X / 2 + Vx * s.X / 2 * 0.9f,
                              s.Y / 2 - Vy * s.Y / 2 * 0.9f);
        DrawCircle(pos, 7f, new Color(0.4f, 0.9f, 1f, 0.95f));
        var font = ThemeDB.FallbackFont;
        DrawString(font, new Vector2(2f, -6f), LabelText,
            HorizontalAlignment.Left, s.X, 10, new Color(0.7f, 0.8f, 0.9f));
    }
}

/// <summary>Радар: дрон в центре, север вверх, база и цели квеста.</summary>
public partial class RadarIndicator : Control
{
    public Vector3 DronePos;
    public float DroneYaw;
    public Vector3 HomePos;
    public Quest Quest;
    public List<Quest> Lineup;
    public List<Vector3> TrackWorld;   // v0.95: след полёта (мировые точки, 1/с)
    private const float R = 95f;
    private const float RangeM = 1600f;

    public override void _Draw()
    {
        var c = new Vector2(R, R);
        DrawCircle(c, R, new Color(0.03f, 0.05f, 0.08f, 0.8f));
        DrawArc(c, R, 0, MathF.Tau, 48, new Color(0.35f, 0.75f, 1f, 0.6f), 1.5f);
        DrawArc(c, R / 2f, 0, MathF.Tau, 32, new Color(1, 1, 1, 0.12f), 1f);
        var font = ThemeDB.FallbackFont;
        DrawString(font, new Vector2(R - 6f, 14f), "N", HorizontalAlignment.Left,
            20f, 12, new Color(0.8f, 0.9f, 1f));

        Vector2 Map(Vector3 w)
        {
            Vector3 d = w - DronePos;
            float k = R / RangeM;
            // мир: x — восток (вправо), z — юг (вниз); радар север вверх
            return c + new Vector2(d.X * k, d.Z * k);
        }

        // База
        var hp = Map(HomePos);
        DrawCircle(hp, 4f, new Color(0.4f, 0.9f, 0.5f));
        DrawString(font, hp + new Vector2(6f, -6f), "H", HorizontalAlignment.Left,
            20f, 11, new Color(0.4f, 0.9f, 0.5f));

        // Цели линейки (неактивные — точки) и активного квеста
        if (Lineup != null)
            foreach (var q in Lineup)
                if (q is { Done: false, Failed: false } && Quest != q)
                    foreach (var t in q.Targets)
                        DrawCircle(Map(t.WorldPos), 2.5f, new Color(1, 1, 1, 0.35f));
        if (Quest is { Done: false, Failed: false } act)
        {
            var cur = act.CurrentTarget();
            foreach (var t in act.Targets)
            {
                bool isCur = cur == t;
                if (act.Type == "search")
                {
                    // Зона поиска: пунктирный круг
                    DrawArc(Map(t.WorldPos), 240f * R / RangeM, 0, MathF.Tau, 40,
                        new Color(1f, 0.7f, 0.15f, 0.8f), 2f);
                }
                DrawCircle(Map(t.WorldPos), isCur ? 5f : 3.5f,
                    isCur ? new Color(1f, 0.8f, 0.2f) : new Color(0.35f, 0.75f, 1f));
            }
        }

        // Дрон: треугольник направления в центре
        var fwd = new Vector2(-MathF.Sin(DroneYaw), -MathF.Cos(DroneYaw));
        var left = new Vector2(-fwd.Y, fwd.X);
        DrawColoredPolygon(new[]
        {
            c + fwd * 9f, c + fwd * -5f + left * 6f, c + fwd * -5f - left * 6f,
        }, new Color(0.4f, 0.9f, 1f));

        // v0.95: след полёта — отрезки внутри радиуса радара (Control без
        // клипа: точки вне радиуса разрывают линию; сегмент ≤16 м при
        // скорости 16 м/с — разрывы редки). DrawLine вместо DrawPolyline —
        // polyline с antialiasing на gl_compatibility молча роняет _Draw.
        if (TrackWorld is { Count: > 1 })
        {
            var traceCol = new Color(0.4f, 0.9f, 1f, 0.45f);
            Vector2? prev = null;
            foreach (var w in TrackWorld)
            {
                var p = Map(w);
                if ((p - c).Length() <= R + 8f)
                {
                    if (prev.HasValue)
                        DrawLine(prev.Value, p, traceCol, 1.5f, true);
                    prev = p;
                }
                else
                    prev = null;
            }
        }
    }
}
