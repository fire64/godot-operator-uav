using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>
/// Разбор тегов здания по спецификации OSM (v0.7).
///
/// Высота: building:height → building:levels → building:max_level →
///         max_level → height → levels → тип-по-умолчанию (этаж 3.2 м).
/// Начало: min_height → building:min_level → min_level.
/// Стены:  цвет (building:colour → building:facade:colour → colour) сильнее
///         материала (building:material → building:facade:material →
///         building:cladding → wall:material); без тегов — палитра по типу.
/// Крыша:  roof:shape (flat/gabled/hipped/pyramidal/skillion/dome/…),
///         высота roof:height → building:roof:height → roof:levels →
///         building:roof:levels → roof:angle → умолчание по форме;
///         roof:direction (азимут °, 0=N по часовой), roof:orientation
///         (along/across), цвет roof:colour, материал roof:material /
///         building:roof:material.
/// </summary>
internal static class BuildingSpec
{
    public enum RoofShape
    {
        Flat, Gable, Hip, Pyramid, Cone, Skillion, Dome, Plants,
        HalfHipped, Gambrel, Mansard, Round, Onion, Saltbox,
        Sawtooth, Butterfly,
    }

    public sealed class Spec
    {
        public float Height = 5f;          // полная высота стен от baseY, м
        public float MinHeight = 0f;       // высота начала строения, м
        public Color WallColor = new(0.84f, 0.82f, 0.78f);
        public Color? RoofColor;           // null → Darkened(Wall, 0.28)
        public RoofShape Shape = RoofShape.Flat;
        public bool ShapeExplicit;         // roof:shape задан тегом
        public float? RoofHeight;
    public string WallMatKey = "plaster";   // текстура стен res://materials/buildingwall/
    public string RoofMatKey = "tile";      // текстура крыши buildingroof/          // высота крыши над topY, м
        public float? RoofAngle;           // угол ската, градусы
        public float? RoofDirection;       // азимут, ° (0=N, по часовой)
        public int RoofOrientation;        // 0 — не задано, 1 along, 2 across
        // v0.38: заданы ли OSM-теги (иначе ApplyVernacular ставит
        // «народный набор» фасадов/крыш частного сектора)
        public bool WallTagged;            // building:colour / material
        public bool RoofTagged;            // roof:colour / roof:material
    }

    public const float LevelsPerMeter = 3.2f;

    private static readonly HashSet<string> HouseLike = new()
    {
        "house", "detached", "residential", "semidetached_house", "bungalow",
        "terrace", "terrace_house", "cottage", "villa", "yes",
    };

    // ------------------------------------------------------------------
    // Парсер цветов OSM: #RGB, #RRGGBB, rgb(r,g,b), имена X11 (осн. набор)
    // ------------------------------------------------------------------

    private static readonly Dictionary<string, (byte r, byte g, byte b)> Named =
        new()
        {
            ["red"] = (220, 38, 38), ["darkred"] = (139, 0, 0),
            ["orange"] = (255, 165, 0), ["orangered"] = (255, 69, 0),
            ["yellow"] = (255, 221, 51), ["lightyellow"] = (255, 255, 224),
            ["gold"] = (255, 215, 0), ["cream"] = (255, 253, 208),
            ["beige"] = (245, 245, 220), ["tan"] = (210, 180, 140),
            ["wheat"] = (245, 222, 179), ["khaki"] = (240, 230, 140),
            ["brown"] = (139, 69, 19), ["chocolate"] = (210, 105, 30),
            ["maroon"] = (128, 0, 0), ["coral"] = (255, 127, 80),
            ["salmon"] = (250, 128, 114), ["peachpuff"] = (255, 218, 185),
            ["green"] = (60, 130, 60), ["lightgreen"] = (144, 238, 144),
            ["darkgreen"] = (0, 100, 0), ["lime"] = (50, 205, 50),
            ["olive"] = (128, 128, 0), ["mint"] = (152, 255, 152),
            ["teal"] = (0, 128, 128), ["cyan"] = (0, 200, 220),
            ["aqua"] = (0, 200, 220), ["turquoise"] = (64, 224, 208),
            ["blue"] = (60, 90, 220), ["lightblue"] = (173, 216, 230),
            ["darkblue"] = (0, 0, 139), ["navy"] = (0, 0, 128),
            ["skyblue"] = (135, 206, 235), ["steelblue"] = (70, 130, 180),
            ["indigo"] = (75, 0, 130), ["purple"] = (128, 60, 160),
            ["violet"] = (238, 130, 238), ["magenta"] = (220, 60, 200),
            ["plum"] = (221, 160, 221), ["orchid"] = (218, 112, 214),
            ["pink"] = (255, 192, 203), ["rose"] = (255, 120, 150),
            ["sienna"] = (160, 82, 45), ["cadetblue"] = (95, 158, 160),
            ["maroon"] = (128, 40, 40),
            ["white"] = (245, 245, 245), ["ivory"] = (255, 255, 240),
            ["silver"] = (192, 192, 192), ["grey"] = (128, 128, 128),
            ["gray"] = (128, 128, 128), ["lightgrey"] = (211, 211, 211),
            // Ф14.1: расширенная палитра CSS/X11 из Красной площади, Казани и Минска
            ["firebrick"] = (178, 34, 34), ["darksalmon"] = (233, 150, 122),
            ["floralwhite"] = (255, 250, 240), ["palegoldenrod"] = (238, 232, 170),
            ["burlywood"] = (222, 184, 135), ["palegreen"] = (152, 251, 152),
            ["lemonchiffon"] = (255, 250, 205), ["darkseagreen"] = (143, 188, 143),
            ["lightcyan"] = (224, 255, 255), ["cornsilk"] = (255, 248, 220),
            ["lightcoral"] = (240, 128, 128), ["linen"] = (250, 240, 230),
            ["dimgray"] = (105, 105, 105), ["dimgrey"] = (105, 105, 105),
            ["darkslategrey"] = (47, 79, 79), ["darkslategray"] = (47, 79, 79),
            ["seagreen"] = (46, 139, 87), ["aquamarine"] = (127, 255, 212),
            ["slategray"] = (112, 128, 144), ["slategrey"] = (112, 128, 144),
            ["lightslategray"] = (119, 136, 153), ["lightslategrey"] = (119, 136, 153),
            ["darkgray"] = (169, 169, 169), ["darkgrey"] = (169, 169, 169),
            ["gainsboro"] = (220, 220, 220), ["whitesmoke"] = (245, 245, 245),
            ["snow"] = (255, 250, 250), ["honeydew"] = (240, 255, 240),
            ["mintcream"] = (245, 255, 250), ["azure"] = (240, 255, 255),
            ["aliceblue"] = (240, 248, 255), ["ghostwhite"] = (248, 248, 255),
            ["seashell"] = (255, 245, 238), ["oldlace"] = (253, 245, 230),
            ["antiquewhite"] = (250, 235, 215), ["bisque"] = (255, 228, 196),
            ["blanchedalmond"] = (255, 235, 205), ["navajowhite"] = (255, 222, 173),
            ["moccasin"] = (255, 228, 181), ["papayawhip"] = (255, 239, 213),
            ["mistyrose"] = (255, 228, 225), ["lavender"] = (230, 230, 250),
            ["lavenderblush"] = (255, 240, 245), ["thistle"] = (216, 191, 216),
            ["darkkhaki"] = (189, 183, 107), ["yellowgreen"] = (154, 205, 50),
            ["darkolivegreen"] = (85, 107, 47), ["forestgreen"] = (34, 139, 34),
            ["limegreen"] = (50, 205, 50), ["springgreen"] = (0, 255, 127),
            ["mediumaquamarine"] = (102, 205, 170), ["lightseagreen"] = (32, 178, 170),
            ["darkturquoise"] = (0, 206, 209), ["deepskyblue"] = (0, 191, 255),
            ["dodgerblue"] = (30, 144, 255), ["cornflowerblue"] = (100, 149, 237),
            ["royalblue"] = (65, 105, 225), ["mediumblue"] = (0, 0, 205),
            ["slateblue"] = (106, 90, 205), ["darkslateblue"] = (72, 61, 139),
            ["midnightblue"] = (25, 25, 112), ["peru"] = (205, 133, 63),
            ["sandybrown"] = (244, 164, 96), ["rosybrown"] = (188, 143, 143),
            ["indianred"] = (205, 92, 92), ["crimson"] = (220, 20, 60),
            ["tomato"] = (255, 99, 71), ["darkorange"] = (255, 140, 0),
            ["goldenrod"] = (218, 165, 32), ["darkgoldenrod"] = (184, 134, 11),
            ["olivedrab"] = (107, 142, 35), ["saddlebrown"] = (139, 69, 19),
            ["lightgray"] = (211, 211, 211), ["darkgrey"] = (105, 105, 105),
            ["darkgray"] = (105, 105, 105), ["black"] = (30, 30, 30),
            ["sand"] = (219, 205, 160), ["lavender"] = (200, 190, 230),
        };

    /// <summary>v0.67 (Ф15.5): частые опечатки имён цветов в OSM
    /// (wall:colour/roof:colour, логи Казани/Минска) → канонические
    /// имена палитры Named; парсятся вместо записи в nilog.</summary>
    private static readonly Dictionary<string, string> ColourTypos = new()
    {
        ["rgey"] = "grey",
        ["lihgtgrey"] = "lightgrey",
        ["greeny"] = "green",
    };

    /// <summary>Разбор значения OSM-тега цвета: #RGB/#RRGGBB, rgb(r,g,b),
    /// имена (X11-подмножество); «a;b» — берём первое. false — не распознано.</summary>
    public static bool TryParseColor(string raw, out Color col)
    {
        col = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string s = raw.Trim().ToLowerInvariant();
        int sep = s.IndexOfAny(new[] { ';', '/' });
        if (sep > 0) s = s[..sep].Trim();

        if (s[0] == '#')
        {
            string hex = s[1..];
            if (hex.Length == 3)
                hex = $"{hex[0]}{hex[0]}{hex[1]}{hex[1]}{hex[2]}{hex[2]}";
            if (hex.Length == 6 && IsHex(hex))
            {
                col = FromRgb(
                    Convert.ToInt32(hex[..2], 16),
                    Convert.ToInt32(hex[2..4], 16),
                    Convert.ToInt32(hex[4..6], 16));
                return true;
            }
            return false;
        }

        if (s.StartsWith("rgb(") && s.EndsWith(")"))
        {
            var parts = s[4..^1].Split(',', ';');
            if (parts.Length >= 3 &&
                byte.TryParse(parts[0].Trim(), out byte r) &&
                byte.TryParse(parts[1].Trim(), out byte g) &&
                byte.TryParse(parts[2].Trim(), out byte b))
            {
                col = FromRgb(r, g, b);
                return true;
            }
            return false;
        }

        string name = s.Replace(' ', '_').Replace('-', '_');
        // v0.67 (Ф15.5): нормализация опечаток до поиска в палитре
        if (ColourTypos.TryGetValue(name, out string fixedName))
            name = fixedName;
        if (Named.TryGetValue(name, out var c))
        {
            col = FromRgb(c.r, c.g, c.b);
            return true;
        }
        // «светло-жёлтый» многословный: пробуем последнее слово
        int sp = name.LastIndexOf('_');
        if (sp > 0 && Named.TryGetValue(name[(sp + 1)..], out c))
        {
            col = FromRgb(c.r, c.g, c.b);
            return true;
        }
        return false;
    }

    private static bool IsHex(string s)
    {
        foreach (char ch in s)
            if (!Uri.IsHexDigit(ch)) return false;
        return true;
    }

    private static Color FromRgb(int r, int g, int b) =>
        new(r / 255f, g / 255f, b / 255f);

    // ------------------------------------------------------------------
    // Материалы → базовые цвета
    // ------------------------------------------------------------------

    private static readonly Dictionary<string, Color> WallMaterial = new()
    {
        ["brick"] = new(0.72f, 0.44f, 0.35f),
        ["bricks"] = new(0.72f, 0.44f, 0.35f),
        ["plaster"] = new(0.88f, 0.86f, 0.80f),
        ["concrete"] = new(0.72f, 0.72f, 0.71f),
        ["cement_block"] = new(0.68f, 0.67f, 0.65f),
        ["block"] = new(0.68f, 0.67f, 0.65f),
        ["stone"] = new(0.66f, 0.64f, 0.60f),
        ["wood"] = new(0.62f, 0.48f, 0.33f),
        ["timber"] = new(0.62f, 0.48f, 0.33f),
        ["wood_panel"] = new(0.75f, 0.70f, 0.62f),
        ["panel"] = new(0.75f, 0.72f, 0.66f),
        ["metal"] = new(0.63f, 0.66f, 0.70f),
        ["steel"] = new(0.60f, 0.64f, 0.70f),
        ["aluminium"] = new(0.68f, 0.70f, 0.73f),
        ["aluminum"] = new(0.68f, 0.70f, 0.73f),
        ["glass"] = new(0.55f, 0.68f, 0.74f),
        ["tile"] = new(0.78f, 0.74f, 0.68f),
        ["reinf_concrete"] = new(0.71f, 0.71f, 0.70f),
    };

    private static readonly Dictionary<string, Color> RoofMaterial = new()
    {
        ["roof_tiles"] = new(0.66f, 0.32f, 0.26f),
        ["tiles"] = new(0.66f, 0.32f, 0.26f),
        ["metal"] = new(0.60f, 0.64f, 0.70f),
        ["metal_sheet"] = new(0.62f, 0.66f, 0.72f),
        ["concrete"] = new(0.68f, 0.68f, 0.67f),
        ["tar_paper"] = new(0.34f, 0.34f, 0.35f),
        ["asphalt"] = new(0.30f, 0.30f, 0.32f),
        ["bitumen"] = new(0.32f, 0.32f, 0.33f),
        ["glass"] = new(0.55f, 0.68f, 0.74f),
        ["wood"] = new(0.55f, 0.42f, 0.30f),
        ["copper"] = new(0.42f, 0.62f, 0.55f),
        ["slate"] = new(0.35f, 0.38f, 0.42f),
        ["eternit"] = new(0.55f, 0.58f, 0.55f),
        ["shingles"] = new(0.42f, 0.40f, 0.38f),
        ["grass"] = new(0.45f, 0.55f, 0.28f),
        ["plastic"] = new(0.62f, 0.64f, 0.60f),
        ["thatch"] = new(0.72f, 0.60f, 0.34f),
    };

    private static string FirstTag(Dictionary<string, string> tags, params string[] keys)
    {
        foreach (string k in keys)
            if (tags.TryGetValue(k, out string v) && !string.IsNullOrWhiteSpace(v))
                return v;
        return null;
    }

    // ------------------------------------------------------------------
    // Числа
    // ------------------------------------------------------------------

    internal static float ParseLeadingFloat(string s)
    {
        s = s.Trim().Replace(',', '.');
        int end = 0;
        while (end < s.Length &&
               (char.IsDigit(s[end]) || s[end] == '.' || s[end] == '-'))
            end++;
        return float.TryParse(s[..end], NumberStyles.Any,
            CultureInfo.InvariantCulture, out float v) ? v : 0f;
    }

    private static float? Num(Dictionary<string, string> tags, params string[] keys)
    {
        string v = FirstTag(tags, keys);
        if (v == null) return null;
        float f = ParseLeadingFloat(v);
        return f > 0.01f ? f : null;
    }

    // ------------------------------------------------------------------
    // Главный разбор
    // ------------------------------------------------------------------

    public static Spec Parse(Dictionary<string, string> tags, Color typeFallback)
    {
        var sp = new Spec { WallColor = typeFallback };

        // --- полная высота (м): приоритет по спецификации OSM ---
        // Метровая высота (building:height / height) всегда сильнее этажности
        // (building:levels / levels / max_level): в противном случае части зданий
        // вроде 3-этажного яруса с height="27 m" и building:levels="3" сжимаются
        // до 9.6 м и проваливаются внутрь нижнего яруса.
        float? h = Num(tags, "building:height", "height");
        if (h == null)
        {
            float? lv = Num(tags, "building:levels", "levels");
            if (lv != null) h = lv * LevelsPerMeter;
        }
        if (h == null)
        {
            float? ml = Num(tags, "building:max_level", "max_level");
            if (ml != null) h = ml * LevelsPerMeter;
        }
        // Ограничение максимальной высоты снято (высотки реальных OSM-тегов).
        if (h != null) sp.Height = h.Value;

        // --- высота начала строения (м) ---
        float? mh = Num(tags, "building:min_height", "min_height");
        if (mh == null)
        {
            float? mlv = Num(tags, "building:min_level", "min_level");
            if (mlv != null) mh = mlv * LevelsPerMeter;
        }
        if (mh != null && mh.Value > 0.1f)
            // Без height у части здания дефолт высоты < 1 м — не валиден
            // как max для clamp, обнуляем min_height.
            sp.MinHeight = Math.Clamp(mh.Value, 0f, Math.Max(sp.Height - 1f, 0f));

        // --- цвет и материал стен ---
        string wallColRaw = FirstTag(tags, "building:colour", "building:facade:colour", "colour");
        bool wallTagged = wallColRaw != null;
        if (wallColRaw != null)
        {
            if (TryParseColor(wallColRaw, out Color wc)) sp.WallColor = wc;
            else NotImplementedLog.Note("wall:colour", wallColRaw);
        }
        else
        {
            string mat = FirstTag(tags, "building:material", "building:facade:material",
                "building:cladding", "wall:material");
            wallTagged = mat != null;
            if (mat != null)
            {
                // v0.51 (Ф11.1): составные материалы через ';' (cement_block;glass)
                bool matched = false;
                foreach (string part in mat.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    string key = part.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
                    if (WallMaterial.TryGetValue(key, out Color mc))
                    {
                        sp.WallColor = mc;
                        sp.WallMatKey = WallTextureKey(key);
                        matched = true;
                        break;
                    }
                }
                if (!matched)
                    NotImplementedLog.Note("wall:material", mat);
            }
        }

        sp.WallTagged = wallTagged;
        if (!wallTagged)
        {
            string bKind = tags.GetValueOrDefault("building", "").Trim().ToLowerInvariant();
            if (bKind == "greenhouse") { sp.WallMatKey = "glass"; sp.RoofMatKey = "glass"; }
            else if (bKind is "container" or "railway_car") sp.WallMatKey = "metal_plates";
            else if (bKind is "boathouse" or "houseboat") sp.WallMatKey = "wood";
            else if (bKind == "grandstand") sp.WallMatKey = "concrete";
        }

        // --- цвет и материал крыши ---
        bool roofMatExplicit = false;
        string roofColRaw = FirstTag(tags, "roof:colour", "building:roof:colour");
        if (roofColRaw != null)
        {
            if (TryParseColor(roofColRaw, out Color rc)) sp.RoofColor = rc;
            else NotImplementedLog.Note("roof:colour", roofColRaw);
        }
        else
        {
            string rmat = FirstTag(tags, "roof:material", "building:roof:material");
            if (rmat != null)
            {
                string key = rmat.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
                if (RoofMaterial.TryGetValue(key, out Color mc))
                {
                    sp.RoofColor = mc;
                    sp.RoofMatKey = RoofTextureKey(key);
                    roofMatExplicit = true;
                }
                else
                    NotImplementedLog.Note("roof:material", rmat);
            }
        }

        sp.RoofTagged = roofColRaw != null || roofMatExplicit;

        // --- форма крыши ---
        string shape = FirstTag(tags, "roof:shape", "building:roof:shape");
        if (shape != null)
        {
            sp.ShapeExplicit = true;
            sp.Shape = ShapeFromTag(shape);
            // Неизвестные формы тихо падают в Flat — логируем для доработки.
            string shLow = shape.Trim().ToLowerInvariant();
            if (sp.Shape == RoofShape.Flat && shLow != "flat" && shLow != "many")
                NotImplementedLog.Note("roof:shape", shape);
        }
        else
        {
            // Эвристика прежних версий: «домовым» типам при высоте 3.5–14 м —
            // двускатная крыша по умолчанию (на 4-угольниках; см. BuildBuilding).
            string b = tags.GetValueOrDefault("building", "");
            if (HouseLike.Contains(b) && sp.Height is >= 3.5f and <= 14f)
                sp.Shape = RoofShape.Gable;
        }

        // --- параметры крыши ---
        sp.RoofHeight = Num(tags, "roof:height", "building:roof:height");
        if (sp.RoofHeight == null)
        {
            float? rl = Num(tags, "roof:levels", "building:roof:levels");
            if (rl != null) sp.RoofHeight = Math.Min(rl.Value * LevelsPerMeter, 8f);
        }
        sp.RoofAngle = Num(tags, "roof:angle", "building:roof:angle");
        sp.RoofDirection = Num(tags, "roof:direction", "building:roof:direction");
        string orient = FirstTag(tags, "roof:orientation", "building:roof:orientation");
        sp.RoofOrientation = orient == null ? 0
            : orient.Trim().ToLowerInvariant() == "across" ? 2
            : orient.Trim().ToLowerInvariant() == "along" ? 1 : 0;

        // Дефолт текстуры крыши — по итоговой форме (flat → рубероид,
        // купола → фальц); roof:material, если задан, уже применился выше.
        if (sp.Shape == RoofShape.Plants)
        {
            if (!roofMatExplicit) sp.RoofMatKey = "grass";
            sp.RoofColor ??= new Color(0.32f, 0.50f, 0.24f);
        }
        else if (!roofMatExplicit)
            sp.RoofMatKey = RoofDefaultTexKey(sp.Shape);

        return sp;
    }

    /// <summary>«Домовой» тип здания (частная застройка, v0.38).</summary>
    public static bool IsHouseLike(string building) =>
        building != null && HouseLike.Contains(building);

    /// <summary>Материал стен → имя текстуры materials/buildingwall/.</summary>
    public static string WallTextureKey(string mat) => mat switch
    {
        "brick" or "bricks" => "brick",
        "concrete" or "reinf_concrete" => "concrete",
        // v0.21: новые типы — текстуры из Unity-архива (ASSETS.md)
        "cement_block" or "block" => "cement_block",
        "brick_plaster" or "brickplaster" => "brickplaster",
        "granite" => "granite",
        "limestone" => "limestone",
        "marble" => "marble",
        "metal_plates" => "metal_plates",
        "tiles" or "ceramic" or "porcelain_stoneware" => "tiles",
        "timber_framing" => "timber_framing",
        "vinyl" => "vinyl",
        "wood" or "timber" or "wood_panel" => "wood",
        "stone" => "stone",
        "metal" or "steel" or "aluminium" or "aluminum" => "metal",
        "glass" => "glass",
        "panel" => "concrete",
        _ => "plaster",
    };

    /// <summary>Материал крыши → имя текстуры materials/buildingroof/.</summary>
    public static string RoofTextureKey(string mat) => mat switch
    {
        "roof_tiles" or "tiles" => "tile",
        "metal" or "metal_sheet" => "metal_seam",
        // v0.21: свои текстуры (ASSETS.md): copper/zinc/lead/gravel…
        "copper" => "copper",
        "zinc" => "zinc",
        "lead" => "lead",
        "gravel" => "gravel",
        "plastic" => "plastic",
        "glass" => "glass",
        "grass" => "grass",                  // зелёная крыша
        "wood" => "wood",
        "concrete" => "concrete",
        "tar_paper" or "asphalt" or "bitumen" => "tar_paper",
        "thatch" => "bitumen",
        "slate" or "eternit" => "slate",
        "shingles" => "shingle",
        _ => "tile",
    };

    /// <summary>Дефолтная текстура крыши по форме roof:shape.</summary>
    public static string RoofDefaultTexKey(RoofShape s) => s switch
    {
        RoofShape.Flat => "tar_paper",       // v0.21: фактура вместо цвета
        RoofShape.Dome or RoofShape.Onion or RoofShape.Round or RoofShape.Cone => "metal_seam",
        RoofShape.Plants => "grass",
        _ => "tile",
    };

    public static RoofShape ShapeFromTag(string raw)
    {
        string s = raw.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
        return s switch
        {
            "gabled" or "gabled2" or "cross_gabled" or "apse_gabled"
                or "many" or "mixed" => RoofShape.Gable,
            "sawtooth" => RoofShape.Sawtooth,
            "butterfly" => RoofShape.Butterfly,
            "half_hipped" or "halfhipped" => RoofShape.HalfHipped,
            "gambrel" or "double_saltbox" => RoofShape.Gambrel,
            "mansard" or "gambrel_high" or "quadruple_saltbox" => RoofShape.Mansard,
            "round" or "cylindrical" or "half_cylinder" or "half_dome"
                or "round_skillion" or "zakomar" or "zacomara" => RoofShape.Round,
            "onion" => RoofShape.Onion,
            "saltbox" or "catslide" or "crosspitched" or "one_side_hipped"
                or "one_sided_hipped" => RoofShape.Saltbox,
            "hipped" or "hipped2" or "side_hipped" => RoofShape.Hip,
            "pyramidal" or "pyramid" => RoofShape.Pyramid,
            "cone" or "conical" => RoofShape.Cone,
            "plants" or "green" => RoofShape.Plants,
            "skillion" or "flat_slope" or "shed" => RoofShape.Skillion,
            "dome" or "halfonion" or "salient" or "quatrefoil"
                or "funnel" => RoofShape.Dome,
            _ => RoofShape.Flat, // flat и asciishape-мусор
        };
    }

    /// <summary>Высота крыши по умолчанию для формы (нет roof:height/angle):
    /// вычисляется от площади поверхности основания крыши (areaScale = sqrt(baseArea))
    /// с клампом по минимальной высоте.</summary>
    public static float DefaultRoofHeight(RoofShape shape, float buildingH, float span,
        float baseArea = 0f)
    {
        if (baseArea <= 0f)
        {
            return shape switch
            {
                RoofShape.Gable => Math.Clamp(buildingH * 0.22f, 1.2f, 2.6f),
                RoofShape.Hip => Math.Clamp(buildingH * 0.18f, 1.0f, 2.2f),
                RoofShape.Pyramid => Math.Clamp(span * 0.30f, 1.5f, 4f),
                RoofShape.Skillion => Math.Clamp(span * 0.12f, 0.8f, 2.5f),
                RoofShape.Dome => Math.Clamp(span * 0.32f, 1.5f, 5f),
                RoofShape.HalfHipped => Math.Clamp(buildingH * 0.18f, 1.0f, 2.2f),
                RoofShape.Gambrel => Math.Clamp(buildingH * 0.24f, 1.4f, 3.0f),
                RoofShape.Mansard => Math.Clamp(buildingH * 0.20f, 1.2f, 2.6f),
                RoofShape.Round => Math.Clamp(span * 0.30f, 1.5f, 4f),
                RoofShape.Onion => Math.Clamp(span * 0.45f, 2.0f, 6f),
                RoofShape.Saltbox => Math.Clamp(buildingH * 0.22f, 1.2f, 2.6f),
                RoofShape.Sawtooth => Math.Clamp(span * 0.22f, 1.0f, 2.4f),
                RoofShape.Butterfly => Math.Clamp(buildingH * 0.18f, 1.0f, 2.2f),
                _ => 0f,
            };
        }
        float areaScale = MathF.Sqrt(MathF.Max(baseArea, 1f));
        return shape switch
        {
            RoofShape.Gable => Math.Clamp(areaScale * 0.16f, 1.2f, 6.5f),
            RoofShape.Hip => Math.Clamp(areaScale * 0.14f, 1.0f, 5.5f),
            RoofShape.Pyramid => Math.Clamp(areaScale * 0.18f, 1.5f, 6.0f),
            RoofShape.Skillion => Math.Clamp(areaScale * 0.08f, 0.8f, 3.5f),
            RoofShape.Dome => Math.Clamp(areaScale * 0.20f, 1.5f, 7.0f),
            RoofShape.HalfHipped => Math.Clamp(areaScale * 0.14f, 1.0f, 5.5f),
            RoofShape.Gambrel => Math.Clamp(areaScale * 0.18f, 1.4f, 7.0f),
            RoofShape.Mansard => Math.Clamp(areaScale * 0.15f, 1.2f, 6.0f),
            RoofShape.Round => Math.Clamp(areaScale * 0.17f, 1.5f, 5.5f),
            RoofShape.Onion => Math.Clamp(areaScale * 0.26f, 2.0f, 8.0f),
            RoofShape.Saltbox => Math.Clamp(areaScale * 0.16f, 1.2f, 6.5f),
            RoofShape.Sawtooth => Math.Clamp(areaScale * 0.12f, 1.0f, 4.0f),
            RoofShape.Butterfly => Math.Clamp(areaScale * 0.13f, 1.0f, 4.5f),
            _ => 0f,
        };
    }

    /// <summary>Высота крыши из spec: roof:height → roof:angle → умолчание (от площади основания).</summary>
    public static float ResolveRoofHeight(Spec sp, RoofShape shape, float buildingH,
        float span, float baseArea = 0f)
    {
        float cap = Math.Max(16f, buildingH * 1.5f);
        if (sp.RoofHeight != null)
            return Math.Clamp(sp.RoofHeight.Value, 0.4f, cap);
        if (sp.RoofAngle != null)
        {
            float tan = (float)Math.Tan(
                Math.Clamp(sp.RoofAngle.Value, 5f, 60f) * Math.PI / 180.0);
            return Math.Clamp(tan * span, 0.4f, cap);
        }
        return DefaultRoofHeight(shape, buildingH, span, baseArea);
    }
}
