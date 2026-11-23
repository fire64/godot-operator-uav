using Godot;
using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// Боковая панель отладки: сведения о выделенном OSM-объекте —
/// тип (Node/Way/Relation), OSM ID, имя, ссылка на openstreetmap.org, теги.
/// </summary>
public partial class OsmInfoPanel : PanelContainer
{
    private Label _title;
    private Label _sub;
    private RichTextLabel _url;
    private RichTextLabel _tags;

    private static readonly Dictionary<string, string> CatRu = new()
    {
        ["building"] = "здание",
        ["road"] = "дорога",
        ["water"] = "вода",
        ["landuse"] = "ландшафт",
        ["label"] = "подпись (place/peak)",
        ["barrier"] = "барьер",
        ["railway"] = "ж/д",
        ["aeroway"] = "аэродром",
        ["parking"] = "парковка",
        ["poi"] = "объект (POI)",
        ["man_made"] = "сооружение",
        ["power"] = "энергетика",
        ["tank"] = "резервуар",
    };

    /// <summary>v0.50 (Ф10.10): извлекает структурированные поля для шапки
    /// панели — адрес (addr:*), часы работы (opening_hours), телефон и сайт.</summary>
    public static (string Address, string Hours, string Phone, string Website) ExtractDetails(
        Dictionary<string, string> tags)
    {
        if (tags == null || tags.Count == 0)
            return ("", "", "", "");

        string street = tags.GetValueOrDefault("addr:street", "").Trim();
        string house = tags.GetValueOrDefault("addr:housenumber", "").Trim();
        string city = tags.GetValueOrDefault("addr:city", "").Trim();
        string addr = "";
        if (street.Length > 0 && house.Length > 0) addr = $"{street}, {house}";
        else if (street.Length > 0) addr = street;
        else if (house.Length > 0) addr = $"д. {house}";
        if (city.Length > 0 && addr.Length > 0) addr = $"{city}, {addr}";

        string hours = tags.GetValueOrDefault("opening_hours", "").Trim();
        string phone = tags.GetValueOrDefault("phone", "").Trim();
        if (phone.Length == 0) phone = tags.GetValueOrDefault("contact:phone", "").Trim();

        string web = tags.GetValueOrDefault("website", "").Trim();
        if (web.Length == 0) web = tags.GetValueOrDefault("contact:website", "").Trim();
        if (web.Length > 0 && !web.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !web.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            web = "https://" + web;

        return (addr, hours, phone, web);
    }

    public OsmInfoPanel()
    {
        Visible = false;
        // Правый верхний угол, растёт влево/вниз.
        AnchorLeft = 1f; AnchorRight = 1f; AnchorTop = 0f; AnchorBottom = 0f;
        OffsetLeft = -386; OffsetRight = -12; OffsetTop = 48; OffsetBottom = 48;
        GrowHorizontal = GrowDirection.Begin;
        GrowVertical = GrowDirection.End;

        AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.04f, 0.06f, 0.09f, 0.86f),
            CornerRadiusTopLeft = 8, CornerRadiusTopRight = 8,
            CornerRadiusBottomLeft = 8, CornerRadiusBottomRight = 8,
            ContentMarginLeft = 12, ContentMarginRight = 12,
            ContentMarginTop = 10, ContentMarginBottom = 10,
        });

        var vb = new VBoxContainer();
        vb.AddThemeConstantOverride("separation", 4);
        AddChild(vb);

        _title = MakeLabel(19, new Color(1f, 0.84f, 0.3f));
        vb.AddChild(_title);

        _sub = MakeLabel(13, new Color(0.85f, 0.89f, 0.94f));
        _sub.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        vb.AddChild(_sub);

        _url = new RichTextLabel
        {
            BbcodeEnabled = true,
            FitContent = true,
            ScrollActive = false,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        _url.AddThemeFontSizeOverride("normal_font_size", 13);
        _url.AddThemeColorOverride("default_color", new Color(0.55f, 0.75f, 1f));
        _url.MetaClicked += m => OS.ShellOpen(m.AsString());
        vb.AddChild(_url);

        _tags = new RichTextLabel
        {
            BbcodeEnabled = true,
            CustomMinimumSize = new Vector2(0, 300),
            ScrollActive = true,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        _tags.AddThemeFontSizeOverride("normal_font_size", 13);
        vb.AddChild(_tags);
    }

    public void ShowRecord(OsmPickInfo r)
    {
        string typeRu = r.OsmType switch
        {
            "node" => "Node (узел)",
            "way" => "Way (линия/полигон)",
            "relation" => "Relation (отношение)",
            _ => r.OsmType,
        };
        _title.Text = $"{typeRu} · {r.Id}";

        string cat = CatRu.GetValueOrDefault(r.Category, r.Category);
        var (addr, hours, phone, web) = ExtractDetails(r.Tags);
        var subLines = new List<string> { $"категория: {cat}" };
        if (!string.IsNullOrEmpty(r.Name)) subLines.Add($"имя: {r.Name}");
        if (!string.IsNullOrEmpty(addr)) subLines.Add($"адрес: {addr}");
        string brand = r.Tags?.GetValueOrDefault("brand", "").Trim() ?? "";
        string cuisine = r.Tags?.GetValueOrDefault("cuisine", "").Trim() ?? "";
        string email = r.Tags?.GetValueOrDefault("contact:email", "").Trim() ?? "";
        if (email.Length == 0) email = r.Tags?.GetValueOrDefault("email", "").Trim() ?? "";
        if (!string.IsNullOrEmpty(brand) && brand != r.Name) subLines.Add($"бренд: {brand}");
        if (!string.IsNullOrEmpty(cuisine)) subLines.Add($"кухня: {cuisine}");
        if (!string.IsNullOrEmpty(hours)) subLines.Add($"часы работы: {hours}");
        if (!string.IsNullOrEmpty(phone)) subLines.Add($"тел.: {phone}");
        if (!string.IsNullOrEmpty(email)) subLines.Add($"e-mail: {email}");
        _sub.Text = string.Join("\n", subLines);

        _url.Text = $"[url={r.Url}]{r.Url}[/url]" +
            (string.IsNullOrEmpty(web) ? "" : $"\nсайт: [url={web}]{Escape(web)}[/url]");

        var sb = new System.Text.StringBuilder();
        if (r.Tags is { Count: > 0 })
        {
            int shown = 0;
            foreach (var kv in SortedTags(r.Tags))
            {
                sb.Append($"[color=#8fd08f]{Escape(kv.Key)}[/color]  {Escape(kv.Value)}\n");
                shown++;
                if (shown >= 25)
                {
                    sb.Append($"[color=#888]… ещё {r.Tags.Count - shown}[/color]\n");
                    break;
                }
            }
        }
        _tags.Text = sb.Length > 0 ? sb.ToString() : "[color=#888]тегов нет[/color]";
        Visible = true;
    }

    public void Clear() => Visible = false;

    private static List<KeyValuePair<string, string>> SortedTags(Dictionary<string, string> tags)
    {
        var list = new List<KeyValuePair<string, string>>(tags);
        list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        return list;
    }

    private static string Escape(string s) =>
        string.IsNullOrEmpty(s) ? "" : s.Replace("[", "[lb]");

    private static Label MakeLabel(int size, Color col)
    {
        var l = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        l.AddThemeFontSizeOverride("font_size", size);
        l.AddThemeColorOverride("font_color", col);
        l.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.85f));
        l.AddThemeConstantOverride("outline_size", 6);
        return l;
    }
}

/// <summary>Прицел по центру экрана — видно при захваченной мыши (режим выделения).</summary>
public partial class CrosshairOverlay : Control
{
    public CrosshairOverlay()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsPreset(LayoutPreset.FullRect);
        Resized += QueueRedraw;
    }

    public override void _Draw()
    {
        Vector2 c = Size / 2f;
        var col = new Color(1f, 1f, 1f, 0.9f);
        DrawLine(c + new Vector2(-12, 0), c + new Vector2(-4, 0), col, 2f);
        DrawLine(c + new Vector2(4, 0), c + new Vector2(12, 0), col, 2f);
        DrawLine(c + new Vector2(0, -12), c + new Vector2(0, -4), col, 2f);
        DrawLine(c + new Vector2(0, 4), c + new Vector2(0, 12), col, 2f);
        DrawCircle(c, 1.5f, col);
    }
}
