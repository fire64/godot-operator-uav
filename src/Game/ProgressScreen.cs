using Godot;
using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// Экран прогресса пилота (v1.00): вкладки Ачивки / Статистика /
/// Лидерборд. Открывается из главного меню и с доски квестов (кнопка
/// «Прогресс»). Ачивки — AchievementCatalog + GameProfile.Achievements;
/// статистика — ProgressService.StatRows (реальные поля профиля);
/// лидерборд — личные рекорды (KeepBest) + очки последней сессии,
/// онлайн-таблица требует Steam-клиент. Вся вёрстка — кодом.
/// </summary>
public sealed partial class ProgressScreen : CanvasLayer
{
    public event Action Closed;

    private readonly GameProfile _profile;
    private readonly int _lastSessionScore;

    private TabBar _tabs;
    private Control[] _pages;
    private VBoxContainer _root;

    public ProgressScreen(GameProfile profile, int lastSessionScore)
    {
        _profile = profile;
        _lastSessionScore = lastSessionScore;
        Layer = 46;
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
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.06f, 0.09f, 0.13f, 0.97f),
            BorderColor = new Color(0.28f, 0.45f, 0.65f, 0.9f),
            BorderWidthLeft = 2, BorderWidthRight = 2,
            BorderWidthTop = 2, BorderWidthBottom = 2,
            CornerRadiusTopLeft = 12, CornerRadiusTopRight = 12,
            CornerRadiusBottomLeft = 12, CornerRadiusBottomRight = 12,
            ContentMarginLeft = 22, ContentMarginRight = 22,
            ContentMarginTop = 16, ContentMarginBottom = 16,
        });
        center.AddChild(panel);

        _root = new VBoxContainer { CustomMinimumSize = new Vector2(900f, 580f) };
        _root.AddThemeConstantOverride("separation", 10);
        panel.AddChild(_root);

        var title = MakeLabel("ПРОГРЕСС ПИЛОТА", 26, new Color(0.45f, 0.85f, 1f));
        title.HorizontalAlignment = HorizontalAlignment.Center;
        _root.AddChild(title);

        _tabs = new TabBar();
        foreach (var n in new[] { "Ачивки", "Статистика", "Лидерборд" })
            _tabs.AddTab(n);
        _tabs.TabSelected += i => ShowPage((int)i);
        _root.AddChild(_tabs);

        _pages = new Control[3];
        _pages[0] = BuildAchievements();
        _pages[1] = BuildStats();
        _pages[2] = BuildLeaderboard();
        foreach (var p in _pages)
        {
            _root.AddChild(p);
            p.Visible = false;
        }

        var buttons = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        var close = new Button { Text = "ЗАКРЫТЬ", CustomMinimumSize = new Vector2(180f, 36f) };
        close.Pressed += Close;
        buttons.AddChild(close);
        _root.AddChild(buttons);

        ShowPage(0);
    }

    private ScrollContainer MakePage(int minH = 430)
    {
        return new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            CustomMinimumSize = new Vector2(0f, minH),
        };
    }

    // --- Ачивки ------------------------------------------------------------

    private Control BuildAchievements()
    {
        var page = MakePage();
        var box = new VBoxContainer { CustomMinimumSize = new Vector2(860f, 0f) };
        page.AddChild(box);

        int unlocked = 0;
        foreach (var a in AchievementCatalog.All)
            if (_profile.Achievements.Contains(a.Id)) unlocked++;
        var head = new HBoxContainer();
        head.AddChild(MakeLabel(
            $"Открыто: {unlocked} из {AchievementCatalog.All.Length}", 16,
            unlocked > 0 ? new Color(0.85f, 0.7f, 0.3f) : new Color(0.7f, 0.8f, 0.9f)));
        var hs = new Control { SizeFlagsHorizontal = Control.SizeFlags.Expand };
        head.AddChild(hs);
        head.AddChild(MakeLabel(
            unlocked == AchievementCatalog.All.Length ? "ВСЕ ОТКРЫТЫ" : "", 13,
            new Color(0.85f, 0.7f, 0.3f)));
        box.AddChild(head);

        var bar = new ProgressBar
        {
            MinValue = 0, MaxValue = 1, Value = (float)unlocked / AchievementCatalog.All.Length,
            ShowPercentage = false, CustomMinimumSize = new Vector2(0f, 8f),
        };
        bar.AddThemeStyleboxOverride("background", new StyleBoxFlat
        {
            BgColor = new Color(0.12f, 0.16f, 0.22f),
            CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4,
            CornerRadiusBottomLeft = 4, CornerRadiusBottomRight = 4,
        });
        bar.AddThemeStyleboxOverride("fill", new StyleBoxFlat
        {
            BgColor = new Color(0.85f, 0.7f, 0.3f),
            CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4,
            CornerRadiusBottomLeft = 4, CornerRadiusBottomRight = 4,
        });
        box.AddChild(bar);

        var grid = new GridContainer { Columns = 3 };
        grid.AddThemeConstantOverride("h_separation", 10);
        grid.AddThemeConstantOverride("v_separation", 10);
        box.AddChild(grid);

        foreach (var a in AchievementCatalog.All)
            grid.AddChild(AchievementCard(a));
        return page;
    }

    private Control AchievementCard(AchievementCatalog.Def a)
    {
        bool got = _profile.Achievements.Contains(a.Id);
        var card = new PanelContainer();
        card.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = got ? new Color(0.13f, 0.11f, 0.04f, 0.95f)
                          : new Color(0.07f, 0.09f, 0.12f, 0.92f),
            BorderColor = got ? new Color(0.85f, 0.7f, 0.3f, 0.9f)
                              : new Color(0.18f, 0.24f, 0.32f, 0.9f),
            BorderWidthLeft = 2, BorderWidthRight = 2,
            BorderWidthTop = 2, BorderWidthBottom = 2,
            CornerRadiusTopLeft = 9, CornerRadiusTopRight = 9,
            CornerRadiusBottomLeft = 9, CornerRadiusBottomRight = 9,
            ContentMarginLeft = 12, ContentMarginRight = 12,
            ContentMarginTop = 10, ContentMarginBottom = 10,
        });
        var v = new VBoxContainer { CustomMinimumSize = new Vector2(0f, 92f) };
        var st = got ? "✓" : "—";
        var stl = MakeLabel(st, 20, got ? new Color(0.95f, 0.8f, 0.35f) : new Color(0.35f, 0.42f, 0.52f));
        v.AddChild(stl);
        var name = MakeLabel(a.NameRu, 14, got ? new Color(0.95f, 0.85f, 0.55f) : new Color(0.55f, 0.62f, 0.72f));
        name.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        name.CustomMinimumSize = new Vector2(250f, 0f);
        v.AddChild(name);
        var hint = MakeLabel(a.HintRu, 11, got ? new Color(0.7f, 0.68f, 0.55f) : new Color(0.42f, 0.5f, 0.6f));
        hint.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        hint.CustomMinimumSize = new Vector2(250f, 0f);
        v.AddChild(hint);
        card.AddChild(v);
        return card;
    }

    // --- Статистика --------------------------------------------------------

    private Control BuildStats()
    {
        var page = MakePage();
        var box = new VBoxContainer { CustomMinimumSize = new Vector2(860f, 0f) };
        box.AddThemeConstantOverride("separation", 6);
        page.AddChild(box);

        var grid = new GridContainer { Columns = 2 };
        grid.AddThemeConstantOverride("h_separation", 34);
        grid.AddThemeConstantOverride("v_separation", 7);
        box.AddChild(grid);

        foreach (var r in ProgressService.StatRows(_profile))
        {
            var v = new VBoxContainer();
            v.AddChild(MakeLabel(r.Label, 13, new Color(0.62f, 0.72f, 0.85f)));
            if (!string.IsNullOrEmpty(r.Note))
                v.AddChild(MakeLabel(r.Note, 10, new Color(0.45f, 0.55f, 0.68f)));
            grid.AddChild(v);
            grid.AddChild(MakeLabel(r.Value, 17, Colors.White));
        }

        box.AddChild(MakeLabel(
            "Показатели копятся по всем сессиям и хранятся в профиле " +
            "(drone_save.json). Боевые данные учитываются с v0.89.",
            11, new Color(0.45f, 0.55f, 0.68f)));
        return page;
    }

    // --- Лидерборд ---------------------------------------------------------

    private Control BuildLeaderboard()
    {
        var page = MakePage();
        var box = new VBoxContainer { CustomMinimumSize = new Vector2(860f, 0f) };
        box.AddThemeConstantOverride("separation", 10);
        page.AddChild(box);

        box.AddChild(MakeLabel("Личные рекорды (KeepBest)", 15,
            new Color(0.45f, 0.85f, 1f)));

        foreach (var b in ProgressService.Boards)
        {
            var card = new PanelContainer();
            card.AddThemeStyleboxOverride("panel", new StyleBoxFlat
            {
                BgColor = new Color(0.07f, 0.10f, 0.15f, 0.95f),
                BorderColor = new Color(0.2f, 0.3f, 0.42f, 0.9f),
                BorderWidthLeft = 2, BorderWidthRight = 2,
                BorderWidthTop = 2, BorderWidthBottom = 2,
                CornerRadiusTopLeft = 9, CornerRadiusTopRight = 9,
                CornerRadiusBottomLeft = 9, CornerRadiusBottomRight = 9,
                ContentMarginLeft = 14, ContentMarginRight = 14,
                ContentMarginTop = 10, ContentMarginBottom = 10,
            });
            var v = new VBoxContainer();
            v.AddChild(MakeLabel(b.Label, 15, Colors.White));
            var h = new HBoxContainer();
            var best = ProgressService.BestScore(_profile, b.Id);
            h.AddChild(MakeLabel(
                best > 0 ? $"{best:N0} {b.Unit}" : "нет результата", 20,
                best > 0 ? new Color(1f, 0.85f, 0.35f) : new Color(0.5f, 0.6f, 0.72f)));
            var hs = new Control { SizeFlagsHorizontal = Control.SizeFlags.Expand };
            h.AddChild(hs);
            if (b.Id == "mission_score" && _lastSessionScore > 0)
                h.AddChild(MakeLabel($"последняя сессия: {_lastSessionScore:N0} очк.", 13,
                    new Color(0.45f, 0.85f, 1f)));
            v.AddChild(h);
            var hint = MakeLabel(b.Hint, 11, new Color(0.5f, 0.6f, 0.74f));
            hint.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            hint.CustomMinimumSize = new Vector2(800f, 0f);
            v.AddChild(hint);
            card.AddChild(v);
            box.AddChild(card);
        }

        box.AddChild(MakeLabel(
            "Онлайн-таблица лидеров доступна через Steam (борды mission_score, " +
            "flight_distance_m; KeepBest). Без Steam показываются только личные " +
            "рекорды этого профиля.",
            11, new Color(0.45f, 0.55f, 0.68f)));
        return page;
    }

    // --- Общее -------------------------------------------------------------

    /// <summary>Переключить вкладку программно (CI-снимки).</summary>
    public void SelectTab(int idx)
    {
        idx = Math.Clamp(idx, 0, _pages.Length - 1);
        _tabs.CurrentTab = idx;
        ShowPage(idx);
    }

    private void ShowPage(int idx)
    {
        for (int i = 0; i < _pages.Length; i++)
            _pages[i].Visible = i == idx;
    }

    public void Open() => Visible = true;

    public void Close()
    {
        Visible = false;
        Closed?.Invoke();
    }

    private static Label MakeLabel(string text, int size, Color color)
    {
        var l = new Label { Text = text };
        l.AddThemeFontSizeOverride("font_size", size);
        l.AddThemeColorOverride("font_color", color);
        return l;
    }
}
