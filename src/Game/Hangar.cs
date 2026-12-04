using Godot;
using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// Ангар (v0.88): полноэкранный интерфейс магазина, инвентаря и модификации
/// БПЛА в одном месте. Слева — категории (моторы, пропеллеры, батареи,
/// камеры, окраска, наклейки), справа — список предметов с ценами, статами
/// и кнопками купить/установить/снять, снизу — сводка установленного и
/// деньги/уровень. В центре экрана виден сам БПЛА: GameRoot ставит камеру
/// рядом с дроном и медленно вращает его (3D-превью всех изменений в реальном
/// времени). Логика покупок — HangarCatalog (покрыт самотестом); профиль
/// сохраняется сразу после каждой покупки.
/// </summary>
public sealed partial class Hangar : CanvasLayer
{
    public event Action Closed;
    /// <summary>После успешной покупки/установки — GameRoot обновляет
    /// конфиг дрона, внешний вид модели и сохраняет профиль.</summary>
    public event Action ProfileChanged;

    private GameProfile _profile;
    private GameAudio _audio;
    private Label _moneyLabel, _status, _summaryParts, _summaryCosmetic;
    private readonly List<Button> _catButtons = new();
    private VBoxContainer _itemsBox;
    private string _cat = HangarCatalog.CatMotor;
    private bool _built;

    public Hangar() => Layer = 45;

    private static Color Accent => new(0.35f, 0.75f, 1f);
    private static Color Good => new(0.4f, 0.95f, 0.5f);
    private static Color Warn => new(1f, 0.62f, 0.15f);
    private static Color Dim => new(0.62f, 0.72f, 0.85f);
    private static Color PanelBg => new(0.03f, 0.05f, 0.09f, 0.90f);

    public override void _Ready()
    {
        var dim = new ColorRect { Color = new Color(0.01f, 0.02f, 0.05f, 0.70f) };
        dim.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(dim);

        // Заголовок
        var title = MkLabel("АНГАР", 40, Accent, outline: 10);
        title.Position = new Vector2(28f, 14f);
        AddChild(title);
        var sub = MkLabel("Модификация БПЛА · магазин · инвентарь", 14, Dim);
        sub.Position = new Vector2(30f, 66f);
        AddChild(sub);

        // Деньги/уровень — правый верх
        _moneyLabel = MkLabel("", 17, Good);
        _moneyLabel.AnchorLeft = _moneyLabel.AnchorRight = 1f;
        _moneyLabel.OffsetLeft = -420f;
        _moneyLabel.OffsetRight = -24f;
        _moneyLabel.OffsetTop = 20f;
        _moneyLabel.HorizontalAlignment = HorizontalAlignment.Right;
        AddChild(_moneyLabel);

        // Категории — левая колонка
        var catPanel = MakePanel(new Vector2(24f, 116f), new Vector2(216f, 336f));
        var catBox = new VBoxContainer();
        catBox.AddThemeConstantOverride("separation", 10);
        catPanel.AddChild(catBox);
        foreach (string cat in HangarCatalog.Categories)
        {
            var b = new Button { Text = HangarCatalog.CatTitle(cat) };
            b.AddThemeFontSizeOverride("font_size", 15);
            b.CustomMinimumSize = new Vector2(0f, 40f);
            string c = cat;
            b.Pressed += () =>
            {
                _cat = c;
                _audio?.UiClick();
                RefreshAll();
            };
            catBox.AddChild(b);
            _catButtons.Add(b);
        }
        AddChild(catPanel);

        // Предметы — правая колонка (скролл)
        var scroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        scroll.AnchorLeft = 1f; scroll.AnchorRight = 1f;
        scroll.AnchorTop = 0f; scroll.AnchorBottom = 1f;
        scroll.OffsetLeft = -540f; scroll.OffsetRight = -24f;
        scroll.OffsetTop = 116f; scroll.OffsetBottom = -150f;
        AddChild(scroll);
        _itemsBox = new VBoxContainer();
        _itemsBox.AddThemeConstantOverride("separation", 10);
        _itemsBox.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        scroll.AddChild(_itemsBox);

        // Статусная строка (результаты действий) — над нижней панелью, справа
        _status = MkLabel("", 14, Dim);
        _status.AnchorLeft = 1f; _status.AnchorRight = 1f;
        _status.AnchorTop = 1f; _status.AnchorBottom = 1f;
        _status.OffsetLeft = -760f; _status.OffsetRight = -24f;
        _status.OffsetTop = -134f; _status.OffsetBottom = -110f;
        _status.HorizontalAlignment = HorizontalAlignment.Right;
        AddChild(_status);

        // Нижняя панель: сводка + «Готово»
        var bottom = new PanelContainer();
        bottom.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = PanelBg,
            CornerRadiusTopLeft = 10, CornerRadiusTopRight = 10,
            CornerRadiusBottomLeft = 10, CornerRadiusBottomRight = 10,
            ContentMarginLeft = 14, ContentMarginRight = 14,
            ContentMarginTop = 12, ContentMarginBottom = 12,
        });
        bottom.AnchorLeft = 0f; bottom.AnchorRight = 1f;
        bottom.AnchorTop = 1f; bottom.AnchorBottom = 1f;
        bottom.OffsetLeft = 24f; bottom.OffsetRight = -24f;
        bottom.OffsetTop = -106f; bottom.OffsetBottom = -16f;
        var hb = new HBoxContainer();
        hb.AddThemeConstantOverride("separation", 18);
        bottom.AddChild(hb);
        var sumBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _summaryParts = MkLabel("", 14, Colors.White);
        _summaryCosmetic = MkLabel("", 12, Dim);
        sumBox.AddChild(_summaryParts);
        sumBox.AddChild(_summaryCosmetic);
        hb.AddChild(sumBox);
        var done = new Button { Text = "ГОТОВО", CustomMinimumSize = new Vector2(170f, 46f) };
        done.AddThemeFontSizeOverride("font_size", 17);
        done.Pressed += () =>
        {
            _audio?.UiClick();
            Closed?.Invoke();
        };
        hb.AddChild(done);
        AddChild(bottom);

        _built = true;
    }

    // Хелперы вёрстки ---------------------------------------------------------

    private static PanelContainer MakePanel(Vector2 pos, Vector2 size)
    {
        var p = new PanelContainer();
        p.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = PanelBg,
            CornerRadiusTopLeft = 10, CornerRadiusTopRight = 10,
            CornerRadiusBottomLeft = 10, CornerRadiusBottomRight = 10,
            ContentMarginLeft = 14, ContentMarginRight = 14,
            ContentMarginTop = 12, ContentMarginBottom = 12,
        });
        p.Position = pos;
        p.Size = size;
        return p;
    }

    private static Label MkLabel(string text, int size, Color color,
        int outline = 0, bool wrap = false)
    {
        var l = new Label { Text = text };
        l.AddThemeFontSizeOverride("font_size", size);
        l.AddThemeColorOverride("font_color", color);
        l.MouseFilter = Control.MouseFilterEnum.Ignore;
        if (outline > 0)
        {
            l.AddThemeColorOverride("font_outline_color", new Color(0, 0.03f, 0.08f, 0.95f));
            l.AddThemeConstantOverride("outline_size", outline);
        }
        if (wrap)
        {
            l.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            l.CustomMinimumSize = new Vector2(240f, 0f);
        }
        return l;
    }

    private static PanelContainer RowPanel()
    {
        var p = new PanelContainer();
        p.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.08f, 0.13f, 0.92f),
            CornerRadiusTopLeft = 8, CornerRadiusTopRight = 8,
            CornerRadiusBottomLeft = 8, CornerRadiusBottomRight = 8,
            ContentMarginLeft = 12, ContentMarginRight = 12,
            ContentMarginTop = 8, ContentMarginBottom = 8,
        });
        return p;
    }

    // Открытие/закрытие ---------------------------------------------------------

    public void Open(GameProfile profile, GameAudio audio)
    {
        _profile = profile;
        _audio = audio;
        if (!_built)
        {
            // _Ready ещё не отработал (узел только добавлен) — валидно:
            // подписки делаем при первом RefreshAll после _Ready.
            CallDeferred(nameof(AfterOpen));
            Visible = true;
            return;
        }
        AfterOpen();
    }

    private void AfterOpen()
    {
        Visible = true;
        _status.Text = "";
        RefreshAll();
    }

    public void Close() => Visible = false;

    public bool IsOpen => Visible;

    // Логика покупки/установки ---------------------------------------------------

    private void OnItemButton(string id)
    {
        var it = HangarCatalog.Find(id);
        if (it == null || _profile == null) return;

        if (HangarCatalog.TryPurchase(_profile, id))
        {
            _audio?.UiClick();
            var itA = it.Cat == HangarCatalog.CatAmmo
                ? AmmoCatalog.Find(id)
                : default;
            Status(it.Cat == HangarCatalog.CatAmmo
                    ? $"Куплено: {it.Name} ×{itA.perBuy} (на складе {_profile.AmmoCount(id)})"
                    : $"Куплено: {it.Name}" +
                      (it.Cat == HangarCatalog.CatPaint ? " — надета" :
                       it.Cat == HangarCatalog.CatDecal ? " — в инвентаре (надеть — кнопкой)" : " — установлено"),
                Good);
            ProfileChanged?.Invoke();
            return;
        }
        if (HangarCatalog.TryEquip(_profile, id))
        {
            _audio?.UiClick();
            Status(HangarCatalog.IsPart(it) || it.Cat == HangarCatalog.CatPaint
                ? $"Установлено: {it.Name}"
                : (_profile.Decals.Contains(id) ? $"Наклейка надета: {it.Name}" : $"Наклейка снята: {it.Name}"),
                Accent);
            ProfileChanged?.Invoke();
            return;
        }

        // Отказ — человеческая причина
        string why;
        if (_profile.Level < it.MinLevel)
            why = $"Нужен уровень {it.MinLevel}";
        else if (it.Price > 0 && _profile.Money < it.Price && !HangarCatalog.IsOwned(_profile, id))
            why = $"Не хватает денег (нужно {it.Price} ₽)";
        else if (HangarCatalog.IsPart(it) && it.Tier > HangarCatalog.PartTierOf(_profile, it.Cat) + 1)
            why = "Сначала купите предыдущий тир";
        else if (it.Cat == HangarCatalog.CatDecal && _profile.Decals.Count >= HangarCatalog.MaxDecals
                 && !_profile.Decals.Contains(id) && HangarCatalog.IsOwned(_profile, id))
            why = $"Максимум {HangarCatalog.MaxDecals} наклейки — снимите одну";
        else if (it.Price == 0)
            why = "Базовый предмет";
        else
            why = "Недоступно";
        Status(why, Warn);
    }

    private void Status(string text, Color color)
    {
        _status.Text = text;
        _status.AddThemeColorOverride("font_color", color);
    }

    // Отрисовка списков ------------------------------------------------------------

    /// <summary>Перестроить всё: деньги, категории, список предметов, сводку.</summary>
    public void RefreshAll()
    {
        if (!_built || _profile == null) return;

        _moneyLabel.Text = $"{_profile.Money} ₽ · уровень {_profile.Level} " +
                           $"· опыт до ур. {_profile.Level + 1}: {GameProfile.XpToNext(_profile.Xp)}";

        for (int i = 0; i < _catButtons.Count && i < HangarCatalog.Categories.Length; i++)
        {
            string cat = HangarCatalog.Categories[i];
            _catButtons[i].Text = (cat == _cat ? "▸ " : "") + HangarCatalog.CatTitle(cat);
        }

        foreach (var c in _itemsBox.GetChildren()) c.QueueFree();
        foreach (var it in HangarCatalog.ByCat(_cat))
            _itemsBox.AddChild(BuildRow(it));

        _summaryParts.Text = HangarCatalog.SummaryText(_profile);
        _summaryCosmetic.Text = HangarCatalog.CosmeticText(_profile);
    }

    private Control BuildRow(HangarItem it)
    {
        var row = RowPanel();
        var hb = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        hb.AddThemeConstantOverride("separation", 12);
        row.AddChild(hb);

        var info = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        info.AddChild(MkLabel(it.Name, 15, Colors.White));
        info.AddChild(MkLabel(it.Desc, 12, Dim));
        bool isOwnedRow = HangarCatalog.IsOwned(_profile, it.Id);
        string owned = it.Cat == HangarCatalog.CatAmmo
            ? $" · на складе {_profile.AmmoCount(it.Id)}"
            : isOwnedRow ? " · есть" : "";
        string lvl = it.MinLevel > _profile.Level ? $" · нужен ур. {it.MinLevel}" : "";
        Color priceColor = !isOwnedRow && it.Price > _profile.Money ? Warn : Dim;
        info.AddChild(MkLabel($"{(it.Price > 0 ? $"{it.Price} ₽" : "базовый")}{owned}{lvl}",
            12, priceColor, wrap: true));
        hb.AddChild(info);

        bool equipped = it.Cat switch
        {
            HangarCatalog.CatMotor or HangarCatalog.CatProp or
                HangarCatalog.CatBattery or HangarCatalog.CatCamera
                => HangarCatalog.PartTierOf(_profile, it.Cat) == it.Tier,
            HangarCatalog.CatPaint => _profile.Paint == it.Id,
            HangarCatalog.CatDecal => _profile.Decals.Contains(it.Id),
            _ => false,
        };
        bool isOwned = HangarCatalog.IsOwned(_profile, it.Id);

        var btn = new Button { CustomMinimumSize = new Vector2(172f, 0f) };
        btn.AddThemeFontSizeOverride("font_size", 13);

        if (it.Cat == HangarCatalog.CatAmmo)
        {
            // Боеприпасы: закупка партиями — кнопка всегда активна при деньгах/уровне
            var a = AmmoCatalog.Find(it.Id);
            btn.Text = $"Купить ×{a.perBuy} · {it.Price} ₽";
            if (_profile.Level < it.MinLevel)
            {
                btn.Text = $"Ур. {it.MinLevel}";
                btn.Disabled = true;
            }
            else if (_profile.Money < it.Price)
            {
                btn.Disabled = true;
            }
            string aid = it.Id;
            btn.Pressed += () => OnItemButton(aid);
            hb.AddChild(btn);
            return row;
        }

        if (equipped && it.Cat != HangarCatalog.CatDecal)
        {
            btn.Text = it.Cat == HangarCatalog.CatPaint ? "Надета ✓" : "Установлено ✓";
            btn.Disabled = true;
        }
        else if (it.Cat == HangarCatalog.CatDecal && equipped)
            btn.Text = "Снять";
        else if (isOwned)
            btn.Text = it.Cat == HangarCatalog.CatPaint ? "Надеть" : "Надеть";
        else if (it.Price == 0)
        {
            btn.Text = "Базовый";
            btn.Disabled = true;
        }
        else if (HangarCatalog.IsPart(it) && it.Tier > HangarCatalog.PartTierOf(_profile, it.Cat) + 1)
        {
            btn.Text = "Тир закрыт";
            btn.Disabled = true;
        }
        else if (_profile.Level < it.MinLevel)
        {
            btn.Text = $"Ур. {it.MinLevel}";
            btn.Disabled = true;
        }
        else
            btn.Text = $"Купить · {it.Price} ₽";

        string id = it.Id;
        btn.Pressed += () => OnItemButton(id);
        hb.AddChild(btn);
        return row;
    }
}
