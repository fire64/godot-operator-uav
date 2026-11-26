using Godot;
using System;
using System.Collections.Generic;

/// <summary>
/// Разбор тегов барьеров по спецификации OSM (v0.9, wiki Key:barrier +
/// Key:fence_type). Линейные типы (ways): fence, wall, city_wall, hedge,
/// retaining_wall, guard_rail, jersey_barrier, chain, handrail, cable_barrier,
/// log. Узловые (gate, bollard, …) и канавы/бордюры (ditch, kerb) — не рендерим.
///
/// Высота: height (м, 0.2–10) → умолчание типа (fence 1.7, wall 2.0,
/// city_wall 3.0, hedge 1.5, …). Толщина: тип → материал.
/// Цвет: material (wood/brick/stone/concrete/metal/steel/plastic/glass) →
/// fence_type (chain_link/wire — сталь, paling/post_and_rail — дерево,
/// concrete — бетон, …) → цвет типа.
/// </summary>
internal static class BarrierSpec
{
    public enum Kind { Solid, Rail, Hedge, Unknown }

    public sealed class Spec
    {
        public Kind Kind = Kind.Unknown;
        public string MatKey;                  // текстура materials/barriersurface/
        public float Height = 1.7f;
        public float Thickness = 0.06f;
        public Color Color = new(0.45f, 0.30f, 0.18f);
        public bool Posts;               // столбы поверх полотна (fence)
    }

    /// <summary>Шаг столбов забора, м; высота столба = Height + 0.1.</summary>
    public const float PostSpacing = 3f, PostExtra = 0.1f, PostSide = 0.12f;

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

    private static readonly Color Wood = new(0.45f, 0.30f, 0.18f);
    private static readonly Color Brick = new(0.55f, 0.32f, 0.22f);
    private static readonly Color Stone = new(0.52f, 0.52f, 0.50f);
    private static readonly Color Concrete = new(0.55f, 0.55f, 0.54f);
    private static readonly Color Steel = new(0.55f, 0.56f, 0.58f);
    private static readonly Color Glass = new(0.62f, 0.72f, 0.78f);
    private static readonly Color Green = new(0.25f, 0.42f, 0.18f);
    private static readonly Color DarkMetal = new(0.35f, 0.36f, 0.38f);

    /// <summary>Цвет по material=* (wiki: material уточняет и fence_type).</summary>
    public static Color MaterialColor(string m) => m switch
    {
        "wood" => Wood,
        "brick" or "wall" => Brick,
        "stone" or "granite" => Stone,
        "gabion" => new(0.50f, 0.49f, 0.47f),
        "concrete" => Concrete,
        "metal" or "steel" or "iron" or "aluminium" or "metal_bars" => Steel,
        "corrugated_metal" => Steel,      // Ф4.4 (nilog-хвост)
        "timber" => Wood,                 // Ф4.4
        "plastic" => new(0.60f, 0.60f, 0.60f),
        "glass" => Glass,
        _ => default,
    };

    /// <summary>Цвет по fence_type=* для barrier=fence (сплошные типы —
    /// свой цвет, сетчатые — сталь).</summary>
    public static Color FenceTypeColor(string ft) => ft switch
    {
        "chain_link" or "wire" or "net" or "welded_diamond_mesh" or
        "barbed_wire" or "electric" or "temporary" or "krest" or
        "bars" or "railing" or "railings" or "mb" or "metal_bars" or "wire_mesh" => Steel,
        "fence" => Wood,
        "concrete" or "panel" => Concrete,
        "corrugated_metal" => new(0.44f, 0.46f, 0.50f),
        "stone" => Stone,
        "brick" or "wall" => Brick,
        "glass" => Glass,
        "paling" or "post_and_rail" or "roundpole" or "slatted" or
        "split_rail" or "pole" or "knee_rail" or "rope" => Wood,
        "wood" => Wood,                                    // Ф4.4
        "metal" => Steel,                                  // Ф4.4
        "chain" => Steel,                                  // Ф4.4 (nilog-хвост)
        _ => default,
    };

    /// <summary>barrier:material → текстура barriersurface/ (Ф4.4).</summary>
    private static string BMaterialKey(string m) => m switch
    {
        "metal" or "corrugated_metal" or "steel" or "metal_bars" => "metal",
        "wood" or "timber" => "wood",
        "brick" or "bricks" => "brick",
        "stone" => "stone",
        "granite" or "marble" => "granite",
        "concrete" or "cement_block" or "plaster" => "concrete",
        _ => null,
    };

    /// <summary>Разбор тегов линейного барьера; Unknown — не рендерим.</summary>
    public static Spec Parse(Dictionary<string, string> tags)
    {
        var sp = new Spec();
        string b = tags.GetValueOrDefault("barrier", "");
        switch (b)
        {
            case "fence":
                sp.Kind = Kind.Solid;
                sp.Height = 1.7f;
                sp.Thickness = 0.06f;
                sp.Color = Wood;
                sp.MatKey = "wood";
                sp.Posts = true;
                if (tags.TryGetValue("fence_type", out string ft))
                {
                    Color c = FenceTypeColor(ft);
                    if (c != default) sp.Color = c;
                    else NotImplementedLog.Note("fence_type", ft);
                    // Сеточные заборы — материал сетки-рабицы (Ф4.4).
                    if (ft is "chain_link" or "wire" or "net" or "chain" or
                        "welded_diamond_mesh" or "barbed_wire" or "wire_mesh")
                        sp.MatKey = "chainlink";
                }
                break;
            case "wall":
                sp.Kind = Kind.Solid; sp.Height = 2.0f; sp.Thickness = 0.3f;
                sp.Color = Brick;
                sp.MatKey = "brick";
                // Валунная набережная (Ф4.4): толще, выше, камень.
                if (tags.GetValueOrDefault("wall") == "seawall")
                {
                    sp.Height = 2.5f;
                    sp.Thickness = 0.5f;
                    sp.Color = Stone;
                    sp.MatKey = "stone";
                }
                break;
            case "city_wall":
                sp.Kind = Kind.Solid; sp.Height = 3.0f; sp.Thickness = 0.5f;
                sp.Color = Stone;
                sp.MatKey = "stone";
                break;
            case "hedge":
                sp.Kind = Kind.Hedge; sp.Height = 1.5f; sp.Thickness = 0.8f;
                sp.Color = Green;
                sp.MatKey = "hedge";
                break;
            case "retaining_wall":
                sp.Kind = Kind.Solid; sp.Height = 1.5f; sp.Thickness = 0.4f;
                sp.Color = Concrete;
                sp.MatKey = "concrete";
                break;
            case "guard_rail":
                sp.Kind = Kind.Rail; sp.Height = 0.75f; sp.Thickness = 0.1f;
                sp.Color = Steel;
                sp.MatKey = "metal";
                break;
            case "jersey_barrier":
                sp.Kind = Kind.Solid; sp.Height = 0.8f; sp.Thickness = 0.4f;
                sp.Color = Concrete;
                sp.MatKey = "concrete";
                break;
            case "chain" or "handrail":
                sp.Kind = Kind.Rail; sp.Height = 1.0f; sp.Thickness = 0.05f;
                sp.Color = DarkMetal;
                sp.MatKey = "metal";
                break;
            case "cable_barrier":
                sp.Kind = Kind.Rail; sp.Height = 0.7f; sp.Thickness = 0.05f;
                sp.Color = Steel;
                sp.MatKey = "metal";
                break;
            case "log":
                sp.Kind = Kind.Solid; sp.Height = 0.4f; sp.Thickness = 0.25f;
                sp.Color = Wood;
                sp.MatKey = "wood";
                break;
            case "gate":
                // Линейные ворота: тонкая металлическая полотнина со столбами
                // (узловые gate рендерит EmitPointBarrier).
                sp.Kind = Kind.Solid; sp.Height = 1.15f; sp.Thickness = 0.08f;
                sp.Color = DarkMetal; sp.MatKey = "metal"; sp.Posts = true;
                break;
            case "lift_gate":
                sp.Kind = Kind.Rail; sp.Height = 0.95f; sp.Thickness = 0.06f;
                sp.Color = DarkMetal; sp.MatKey = "metal";
                break;
            case "kerb":
                // v0.51 (Ф11.2): гранитный/бетонный бордюр (271 в Москва-Сити)
                sp.Kind = Kind.Solid; sp.Height = 0.16f; sp.Thickness = 0.18f;
                sp.Color = Concrete; sp.MatKey = "kerb";
                break;
            case "bollard":
                // v0.51 (Ф11.2): линейный ряд столбиков
                sp.Kind = Kind.Rail; sp.Height = 0.75f; sp.Thickness = 0.14f;
                sp.Color = DarkMetal; sp.MatKey = "metal"; sp.Posts = true;
                break;
            case "yes":
                sp.Kind = Kind.Solid; sp.Height = 1.5f; sp.Thickness = 0.08f;
                sp.Color = Steel; sp.MatKey = "metal"; sp.Posts = true;
                break;
            default:
                // gate/bollard/stile — узловые; ditch/kerb — не объёмные;
                // tank_trap/tyres — нестандартная геометрия.
                return sp;
        }

        if (tags.TryGetValue("material", out string mat))
        {
            Color c = MaterialColor(mat);
            if (c != default) sp.Color = c;
            else NotImplementedLog.Note("barrier:material", mat);
            sp.MatKey = mat switch
            {
                "wood" => "wood",
                "brick" => "brick",
                "stone" => "stone",
        "granite" => "granite",
                "concrete" => "concrete",
                "metal" or "steel" or "corrugated_metal" or "metal_bars"
                    or "iron" or "aluminium" => "metal",
                // v0.21: свои текстуры из Unity-архива (ASSETS.md)
                "gabion" => "gabion",
                "plastic" => "plastic",
                "glass" => "glass",
                "timber" => "wood",              // Ф4.4
                _ => null,
            };
        }

        if (tags.TryGetValue("height", out string hRaw) &&
            !string.IsNullOrWhiteSpace(hRaw))
        {
            float h = ParseLeadingFloat(hRaw);
            if (h > 0.05f) sp.Height = Math.Clamp(h, 0.2f, 10f);
        }
        // barrier:material перекрывает материал по умолчанию (Ф4.4).
        string bmat = tags.GetValueOrDefault("barrier:material");
        if (bmat != null)
        {
            string mk = BMaterialKey(bmat.Trim().ToLowerInvariant());
            if (mk != null) sp.MatKey = mk;
            else NotImplementedLog.Note("barrier:material", bmat);
        }
        return sp;
    }
}
