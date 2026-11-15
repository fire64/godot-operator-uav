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
    public enum Kind { Rail, Miniature, Disused, Platform, Turntable, Unknown }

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
            case "miniature":
                sp.Kind = Kind.Miniature;
                sp.Gauge = 0.45f;
                sp.BallastHalf = 0.7f;
                sp.Lift = 0.30f;
                sp.RailRise = 0.06f;
                break;
            case "disused":
                sp.Kind = Kind.Disused;   // насыпь без рельсов, заросшая
                sp.BallastHalf = 1.4f;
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
        return sp;
    }
}
