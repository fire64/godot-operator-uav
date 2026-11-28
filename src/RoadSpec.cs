using Godot;
using System;
using System.Collections.Generic;

/// <summary>
/// Разбор тегов дороги по спецификации OSM (v0.8).
///
/// Ширина проезда: width → est_width → lanes·3.5+1 (обочины) → класс
///   (motorway 12, trunk 10, primary 9, … residential 5.6, footway 1.8).
/// Покрытие: surface (asphalt/concrete/paved/gravel/dirt/…, ~20 значений)
///   → цвет; без тега — цвет класса.
/// Тротуары: sidewalk / sidewalk:both / :left / :right (yes/both/left/right,
///   separate → нет отдельного), ширина sidewalk:*:width (умолчание 1.6).
/// Разметка: lane_markings=yes/no; без тега — эвристика (асфальт/бетон,
///   полос ≥ 2 или ширина ≥ 5.5, класс не service/living_street).
///   Линии (offset от центра, м; dashed): центральная штриховая (двусторонняя),
///   делители полос при lanes ≥ 3, крайние сплошные у major-классов.
/// </summary>
internal static class RoadSpec
{
    public sealed class Spec
    {
        public float FullWidth = 6f;      // ширина проезда, м
        public float Lift = 0.3f;         // подъём над рельефом
        public Color SurfaceColor = new(0.36f, 0.36f, 0.38f);
        public string SurfaceKey = "asphalt";  // текстура materials/roadsurface/
        public int Lanes;                 // полос всего (обе стороны), 0 — нет тега
        public int LanesForward, LanesBackward;
        public string TurnLanes;
        public bool OneWay;
        public bool Markings;
        public bool SidewalkLeft, SidewalkRight;
        public float SwLeftWidth = 1.6f, SwRightWidth = 1.6f;
        /// <summary>Линии разметки: смещение от центра (+влево) и штрих/сплошная.</summary>
        public List<(float Offset, bool Dashed)> Lines = new();
        public int Layer;                     // layer=-1: полотно утоплено
        public bool InclineSm;                // incline: сглаженная хорда Y
    }

    /// <summary>Штрих разметки: 3 м штрих / 6 м пробел (период 9 м).</summary>
    public const float DashLen = 3f, GapLen = 6f;
    public const float MarkingHalfWidth = 0.10f;   // полоса 20 см (ГОСТ)
    public static readonly Color MarkingColor = new(0.80f, 0.80f, 0.78f);
    public static readonly Color SidewalkColor = new(0.58f, 0.58f, 0.57f);

    // --- классы: (полная ширина по умолчанию, цвет, подъём) -----------------
    private static readonly Dictionary<string, (float w, Color c, float lift)> Class =
        new()
        {
            ["motorway"] = (12f, new(0.20f, 0.20f, 0.23f), 0.45f),
            ["motorway_link"] = (8f, new(0.22f, 0.22f, 0.25f), 0.45f),
            ["trunk"] = (10f, new(0.22f, 0.22f, 0.25f), 0.45f),
            ["trunk_link"] = (7f, new(0.24f, 0.24f, 0.27f), 0.45f),
            ["primary"] = (9f, new(0.24f, 0.24f, 0.27f), 0.40f),
            ["primary_link"] = (6f, new(0.26f, 0.26f, 0.29f), 0.40f),
            ["secondary"] = (8f, new(0.28f, 0.28f, 0.31f), 0.35f),
            ["secondary_link"] = (5.6f, new(0.30f, 0.30f, 0.33f), 0.35f),
            ["tertiary"] = (6.4f, new(0.34f, 0.34f, 0.36f), 0.30f),
            ["tertiary_link"] = (4.4f, new(0.36f, 0.36f, 0.38f), 0.30f),
            ["residential"] = (5.6f, new(0.38f, 0.38f, 0.40f), 0.30f),
            ["unclassified"] = (5f, new(0.38f, 0.38f, 0.40f), 0.30f),
            ["living_street"] = (5f, new(0.42f, 0.42f, 0.44f), 0.30f),
            ["service"] = (3.6f, new(0.42f, 0.42f, 0.44f), 0.25f),
            ["pedestrian"] = (4f, new(0.55f, 0.52f, 0.48f), 0.25f),
            ["track"] = (3.6f, new(0.47f, 0.38f, 0.27f), 0.22f),
            ["footway"] = (1.8f, new(0.62f, 0.53f, 0.40f), 0.18f),
            ["path"] = (1.5f, new(0.62f, 0.53f, 0.40f), 0.15f),
            ["steps"] = (1.6f, new(0.72f, 0.67f, 0.60f), 0.15f),
            ["cycleway"] = (2.2f, new(0.55f, 0.48f, 0.38f), 0.18f),
            ["bridleway"] = (1.8f, new(0.60f, 0.50f, 0.38f), 0.15f),
        };
    private const float DefaultW = 4f;
    private static readonly Color DefaultCol = new(0.36f, 0.36f, 0.38f);
    private const float DefaultLift = 0.25f;

    // --- покрытия: surface → цвет -------------------------------------------
    /// <summary>Покрытие дороги → имя текстуры materials/roadsurface/.</summary>
    public static string SurfaceTextureKey(string s) => s switch
    {
        "asphalt" or "chipseal" => "asphalt",
        "paved" => "paved",                  // v0.21: своя текстура
        "tartan" or "rubber" => "tartan",      // v0.52/v0.62: тартан и резиновое покрытие
        "concrete" => "concrete",
        "concrete:plates" or "concrete:lanes" => "concrete_plates",
        "paving_stones" or "bricks" or "brick" or "tiles" => "paving",
        "granite" or "stone" => "granite",
        "grass_paver" => "grass_paver",
        "cobblestone" or "unhewn_cobblestone" => "cobblestone",
        "sett" => "sett",                    // v0.21: отдельный сетт
        "wood" or "timber" or "woodchips" => "wood",       // настилы (Ф4.3)
        "metal" or "metal_grating" or "metal_grid" => "metal", // плиты (Ф4.3/Ф14.1)
        "gravel" => "gravel",
        // v0.21: дробление обобщённых ведёр на свои текстуры (ASSETS.md)
        "fine_gravel" => "fine_gravel",
        "pebblestone" => "pebblestone",
        "compacted" => "compacted",
        "ground" or "earth" or "unpaved" => "ground",
        "dirt" => "dirt",
        "sand" => "sand",
        "mud" => "dirt",
        "grass" => "grass",
        _ => "asphalt",
    };

    private static readonly Dictionary<string, Color> Surface = new()
    {
        ["asphalt"] = new(0.23f, 0.23f, 0.26f),
        ["chipseal"] = new(0.28f, 0.28f, 0.30f),
        ["concrete"] = new(0.55f, 0.55f, 0.56f),
        ["concrete:lanes"] = new(0.55f, 0.55f, 0.56f),
        ["concrete:plates"] = new(0.52f, 0.52f, 0.53f),
        ["paved"] = new(0.33f, 0.33f, 0.36f),
        ["cobblestone"] = new(0.42f, 0.40f, 0.38f),
        ["unhewn_cobblestone"] = new(0.44f, 0.42f, 0.40f),
        ["sett"] = new(0.40f, 0.39f, 0.37f),
        ["paving_stones"] = new(0.45f, 0.44f, 0.42f),
        ["gravel"] = new(0.55f, 0.48f, 0.38f),
        ["fine_gravel"] = new(0.58f, 0.52f, 0.42f),
        ["pebblestone"] = new(0.52f, 0.48f, 0.40f),
        ["compacted"] = new(0.52f, 0.46f, 0.36f),
        ["dirt"] = new(0.48f, 0.40f, 0.30f),
        ["earth"] = new(0.44f, 0.38f, 0.30f),
        ["ground"] = new(0.44f, 0.38f, 0.30f),
        ["mud"] = new(0.38f, 0.30f, 0.22f),
        ["sand"] = new(0.72f, 0.65f, 0.48f),
        ["grass"] = new(0.35f, 0.48f, 0.25f),
        ["wood"] = new(0.55f, 0.42f, 0.26f),
        ["woodchips"] = new(0.58f, 0.50f, 0.34f),
        ["metal"] = new(0.50f, 0.50f, 0.55f),
        ["unpaved"] = new(0.46f, 0.40f, 0.32f),
        ["grass_paver"] = new(0.42f, 0.50f, 0.34f),
        ["bricks"] = new(0.56f, 0.38f, 0.32f),
        ["brick"] = new(0.56f, 0.38f, 0.32f),
        ["tartan"] = new(0.68f, 0.28f, 0.22f),
        ["rubber"] = new(0.62f, 0.30f, 0.26f),
        ["metal_grid"] = new(0.55f, 0.58f, 0.62f),
    };

    private static readonly HashSet<string> Vehicular = new()
    {
        "motorway", "motorway_link", "trunk", "trunk_link", "primary",
        "primary_link", "secondary", "secondary_link", "tertiary",
        "tertiary_link", "residential", "unclassified", "living_street",
        "service",
    };

    /// <summary>Классы, у которых по умолчанию рисуем крайние сплошные линии.</summary>
    private static readonly HashSet<string> MajorClass = new()
    {
        "motorway", "trunk", "primary", "secondary",
        "motorway_link", "trunk_link", "primary_link", "secondary_link",
    };

    private static bool True_(string v) =>
        v == "yes" || v == "true" || v == "1";

    private static bool SwPresent(string v) =>
        !string.IsNullOrWhiteSpace(v) && v != "no" && v != "none" &&
        v != "separate" && v != "unknown";

    internal static float ParseLeadingFloat(string s)
    {
        s = s.Trim().Replace(',', '.');
        int end = 0;
        while (end < s.Length &&
               (char.IsDigit(s[end]) || s[end] == '.' || s[end] == '-'))
            end++;
        return float.TryParse(s[..end], System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out float v) ? v : 0f;
    }

    private static float? Num(Dictionary<string, string> tags, params string[] keys)
    {
        foreach (string k in keys)
            if (tags.TryGetValue(k, out string v) &&
                !string.IsNullOrWhiteSpace(v))
            {
                float f = ParseLeadingFloat(v);
                if (f > 0.05f) return f;
            }
        return null;
    }

    public static Spec Parse(Dictionary<string, string> tags, string hw)
    {
        var sp = new Spec();
        var def = Class.GetValueOrDefault(hw,
            (w: DefaultW, c: DefaultCol, lift: DefaultLift));
        sp.Lift = def.lift;
        sp.SurfaceColor = def.c;
        // Дефолтная фактура по классу: грунтовки/тропы — не асфальт.
        sp.SurfaceKey = hw == "track" || hw == "bridleway" ? "gravel"
            : hw == "footway" || hw == "path" ? "dirt"
            : hw == "steps" ? "paving"
            : "asphalt";
        sp.FullWidth = def.w;

        // --- ширина проезда ---
        float? w = Num(tags, "width", "est_width");
        if (w != null) sp.FullWidth = Math.Clamp(w.Value, 1.2f, 40f);

        // --- полосы ---
        bool lanesExplicit = false;
        if (tags.TryGetValue("lanes", out string lRaw))
        {
            int lanes = (int)Math.Round(ParseLeadingFloat(lRaw));
            if (lanes > 0) { sp.Lanes = Math.Min(lanes, 16); lanesExplicit = true; }
        }
        if (sp.Lanes == 0 && sp.FullWidth >= 3f)
            sp.Lanes = Math.Max(1, (int)Math.Round((sp.FullWidth - 1f) / 3.5f));
        // Явный lanes расширяет проезд (width нет): lanes·3.5 + обочины.
        if (lanesExplicit && Num(tags, "width", "est_width") == null &&
            Vehicular.Contains(hw))
            sp.FullWidth = Math.Clamp(sp.Lanes * 3.5f + 1f, 3f, 40f);

        // --- односторонняя ---
        sp.OneWay = True_(tags.GetValueOrDefault("oneway", "")) ||
                    tags.GetValueOrDefault("oneway", "") == "-1";

        // --- покрытие ---
        if (tags.TryGetValue("surface", out string sRaw) &&
            !string.IsNullOrWhiteSpace(sRaw))
        {
            string key = sRaw.Trim().ToLowerInvariant();
            int colon = key.IndexOf(':'); // «asphalt|gravel» → первое значение
            int pipe = key.IndexOf('|');
            if (pipe > 0) key = key[..pipe].Trim();
            else if (colon > 0 && !Surface.ContainsKey(key)) key = key[..colon].Trim();
            if (Surface.TryGetValue(key, out Color sc))
            {
                sp.SurfaceColor = sc;
                sp.SurfaceKey = SurfaceTextureKey(key);
            }
            else NotImplementedLog.Note("road:surface", key);
        }

        // --- тротуары (только для уличных классов) ---
        if (Vehicular.Contains(hw) || hw == "pedestrian")
        {
            string sAll = tags.GetValueOrDefault("sidewalk", "");
            string sBoth = tags.GetValueOrDefault("sidewalk:both", "");
            string sL = tags.GetValueOrDefault("sidewalk:left", "");
            string sR = tags.GetValueOrDefault("sidewalk:right", "");
            bool anyTagged = sAll.Length > 0 || sBoth.Length > 0 ||
                             sL.Length > 0 || sR.Length > 0;
            foreach (string sw in new[] { sAll, sBoth, sL, sR })
                if (sw.Length > 0 && !SwPresent(sw) && sw != "no" && sw != "separate")
                    NotImplementedLog.Note("road:sidewalk", sw);
            if (anyTagged)
            {
                sp.SidewalkLeft = SwPresent(sL) || SwPresent(sBoth) ||
                    (sL.Length == 0 && sBoth.Length == 0 &&
                     (sAll == "both" || sAll == "left"));
                sp.SidewalkRight = SwPresent(sR) || SwPresent(sBoth) ||
                    (sL.Length == 0 && sBoth.Length == 0 &&
                     (sAll == "both" || sAll == "right"));
            }
            float? swL = Num(tags, "sidewalk:left:width", "sidewalk:both:width",
                "sidewalk:width");
            float? swR = Num(tags, "sidewalk:right:width", "sidewalk:both:width",
                "sidewalk:width");
            if (swL != null) sp.SwLeftWidth = Math.Clamp(swL.Value, 0.6f, 5f);
            if (swR != null) sp.SwRightWidth = Math.Clamp(swR.Value, 0.6f, 5f);
        }

        // --- разметка ---
        string lm = tags.GetValueOrDefault("lane_markings", "");
        if (lm == "yes") sp.Markings = true;
        else if (lm == "no") sp.Markings = false;
        else
        {
            bool paved = !tags.ContainsKey("surface") ||
                         Surface.ContainsKey(NormalizeSurface(tags));
            sp.Markings = Vehicular.Contains(hw) && paved && hw != "service" &&
                          hw != "living_street" &&
                          (sp.Lanes >= 2 || sp.FullWidth >= 5.5f);
        }

        // Ф4.2: layer=-1 — утапливать полотно; incline — сглаженная хорда
        // Y; service=driveway — сужение проезда до 3 м.
        if (tags.TryGetValue("layer", out string layRaw) &&
            int.TryParse(layRaw.Trim(), out int layVal))
            sp.Layer = layVal;
        sp.InclineSm = tags.ContainsKey("incline");
        if (hw == "service" &&
            tags.GetValueOrDefault("service") == "driveway" &&
            sp.FullWidth > 3f)
            sp.FullWidth = 3f;

        if (tags.TryGetValue("lanes:forward", out string lfRaw))
        {
            int lf = (int)Math.Round(ParseLeadingFloat(lfRaw));
            if (lf > 0) sp.LanesForward = Math.Min(lf, 8);
        }
        if (tags.TryGetValue("lanes:backward", out string lbRaw))
        {
            int lb = (int)Math.Round(ParseLeadingFloat(lbRaw));
            if (lb > 0) sp.LanesBackward = Math.Min(lb, 8);
        }
        sp.TurnLanes = tags.GetValueOrDefault("turn:lanes") ?? tags.GetValueOrDefault("turn:lanes:forward");
        if (sp.Markings)
            ComputeLines(sp, hw);
        return sp;
    }

    private static string NormalizeSurface(Dictionary<string, string> tags)
    {
        string key = tags.GetValueOrDefault("surface", "").Trim().ToLowerInvariant();
        int pipe = key.IndexOf('|');
        if (pipe > 0) key = key[..pipe].Trim();
        return key;
    }

    /// <summary>Линии разметки по полосам: центральная штриховая (двусторонние),
    /// делители полос (lanes ≥ 3), крайние сплошные у major-классов.</summary>
    public static void ComputeLines(Spec sp, string hw)
    {
        float half = sp.FullWidth / 2f;
        const float edge = 0.3f;      // отступ крайних линий от кромки
        float perDir = half - edge;   // ширина проезда в одну сторону

        if (sp.OneWay)
        {
            int lanes = Math.Max(sp.Lanes, 1);
            float laneW = perDir / lanes;
            for (int k = 1; k < lanes; k++)
                sp.Lines.Add((-half + edge + k * laneW, true));
        }
        else
        {
            if (sp.Lanes >= 4)
            {
                int perDirLanes = sp.Lanes / 2;
                float dirLaneW = perDir / perDirLanes;
                for (int k = 1; k < perDirLanes; k++)
                {
                    float off = k * dirLaneW;
                    sp.Lines.Add((off, true));
                    sp.Lines.Add((-off, true));
                }
            }
            sp.Lines.Add((0f, true)); // центральная штриховая
        }

        if (MajorClass.Contains(hw))
        {
            sp.Lines.Add((perDir, false));  // крайняя сплошная, лево
            sp.Lines.Add((-perDir, false)); // крайняя сплошная, право
        }
    }

    /// <summary>Ф16.8: центры полос движения, согласованные с разметкой ComputeLines.</summary>
    public static (float[] Forward, float[] Backward) ComputeLaneCenters(Spec sp)
    {
        float half = sp.FullWidth / 2f;
        const float edge = 0.3f;
        float perDir = Math.Max(0.8f, half - edge);
        if (sp.OneWay)
        {
            int n = Math.Max(1, sp.Lanes);
            var fwd = new float[n];
            if (n == 1) fwd[0] = 0f;
            else
            {
                float laneW = (perDir * 2f) / n;
                for (int k = 0; k < n; k++)
                    fwd[k] = -perDir + (k + 0.5f) * laneW;
            }
            return (fwd, Array.Empty<float>());
        }
        int fN = sp.LanesForward > 0 ? sp.LanesForward : Math.Max(1, sp.Lanes / 2);
        int bN = sp.LanesBackward > 0 ? sp.LanesBackward : Math.Max(1, sp.Lanes / 2);
        float fW = perDir / fN;
        float bW = perDir / bN;
        var fwdArr = new float[fN];
        var bwdArr = new float[bN];
        for (int k = 0; k < fN; k++) fwdArr[k] = (k + 0.5f) * fW;
        for (int k = 0; k < bN; k++) bwdArr[k] = (k + 0.5f) * bW;
        return (fwdArr, bwdArr);
    }
}
