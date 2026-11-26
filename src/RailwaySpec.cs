using System;
using System.Collections.Generic;
using Godot;

/// <summary>
/// Разбор тегов железной дороги (v0.13, Ф1.1 дорожной карты): rail,
/// miniature, disused, platform, turntable. Рельсы — две нити по бокам
/// междупутья, балласт — лента. Значения вне списка — Unknown (nilog).
/// </summary>
public static class RailwaySpec
{
    public enum Kind { Rail, Tram, Miniature, Disused, Platform, Turntable, Ignore, Unknown }

    public sealed class Spec
    {
        public Kind Kind = Kind.Unknown;
        public string Railway;

        // Колея 1520 мм → междупутье 1.52 м; балласт с обочинами.
        public float Gauge = 1.52f;
        public float BallastHalf = 1.9f;
        /// <summary>Балласт над рельефом: выше landuse-полигонов (0.45),
        /// иначе трава у порта прятала насыпь.</summary>
        public float Lift = 0.46f;
        public float RailWidth = 0.09f;
        public float RailRise = 0.10f;

        /// <summary>Контактная сеть на опорах (railway:electrified=
        /// contact_line/overhead_lines): стойки + кронштейны + провод.</summary>
        public bool ContactLine;
        /// <summary>Любая электрификация по тегам (включая 3-й рельс).</summary>
        public bool Electrified;

        public static readonly Color RailColor = new(0.30f, 0.31f, 0.34f);
    }

    public static Spec Parse(Dictionary<string, string> tags)
    {
        var sp = new Spec
        {
            Railway = tags.GetValueOrDefault("railway", ""),
        };
        switch (sp.Railway)
        {
            case "rail":
                sp.Kind = Kind.Rail;
                break;
            case "tram":
                // Ф14.3: трамвайные пути в мостовой (без высокого балласта и шпал)
                sp.Kind = Kind.Tram;
                sp.Gauge = 1.52f;
                sp.BallastHalf = 1.05f;
                sp.Lift = 0.28f;
                sp.RailRise = 0.04f;
                sp.ContactLine = tags.GetValueOrDefault("trolley_wire") != "no" &&
                                 tags.GetValueOrDefault("electrified") != "no";
                sp.Electrified = sp.ContactLine;
                break;
            case "miniature":
                sp.Kind = Kind.Miniature;
                sp.Gauge = 0.45f;
                sp.BallastHalf = 0.7f;
                sp.Lift = 0.30f;
                sp.RailRise = 0.06f;
                break;
            case "disused":
            case "abandoned":
                sp.Kind = Kind.Disused;   // насыпь без рельсов, заросшая
                sp.BallastHalf = 1.4f;
                break;
            case "subway":
                // v0.51 (Ф11.2): подземное метро (tunnel=yes или layer<0) — тихо игнорим;
                // наземные/эстакадные участки (метромост) — рендерим как ЖД.
                bool isUnderground =
                    tags.GetValueOrDefault("tunnel") is "yes" or "true" or "1" ||
                    (int.TryParse((tags.GetValueOrDefault("layer") ?? "0").Split(';')[0], out int lay) && lay < 0);
                sp.Kind = isUnderground ? Kind.Ignore : Kind.Rail;
                break;
            case "proposed":
            case "construction":
            case "radio":
            case "ventilation_shaft":
                sp.Kind = Kind.Ignore;
                break;
            case "platform":
                sp.Kind = Kind.Platform;
                break;
            case "turntable":
                sp.Kind = Kind.Turntable;
                break;
            default:
                sp.Kind = Kind.Unknown;
                break;
        }

        // --- электрификация (railway:electrified, wiki) ---
        string el = (tags.GetValueOrDefault("railway:electrified") ?? "")
            .Trim().ToLowerInvariant();
        switch (el)
        {
            case "contact_line":
            case "overhead_lines":
            case "catenary":
            case "yes":
                sp.ContactLine = true;
                sp.Electrified = true;
                break;
            case "rail":
            case "third_rail":
            case "electrified_rail":
            case "ground_level_power":
                sp.Electrified = true;
                break;
            // "" / "no" / "abandoned" — без опор и провода.
        }
        return sp;
    }
}
