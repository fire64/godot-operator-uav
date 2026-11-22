using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;

namespace GodotOsmRender;

/// <summary>
/// Разбор тегов аэродрома (v0.44, Ф10.1 дорожной карты):
/// runway, taxiway, apron, helipad, parking_position.
/// Покрытие по умолчанию — бетон (roadsurface/concrete),
/// ширины по умолчанию — 60 / 25 / 60 / 15 м.
/// </summary>
public static class AerowaySpec
{
    public enum Kind { Runway, Taxiway, Apron, Helipad, ParkingPosition, Unknown }

    public sealed class Spec
    {
        public Kind Kind = Kind.Unknown;
        public string Aeroway = "";
        public string Ref = "";
        public float Width = 25f;
        public string SurfaceKey = "concrete";
        public Color SurfaceColor = ConcreteColor;
        public float Lift = 0.55f;

        public static readonly Color ConcreteColor = new(0.70f, 0.70f, 0.68f);
        public static readonly Color AsphaltColor = new(0.28f, 0.28f, 0.30f);
        public static readonly Color GrassColor = new(0.36f, 0.46f, 0.28f);
        public static readonly Color MarkingWhite = new(0.95f, 0.95f, 0.93f);
        public static readonly Color MarkingYellow = new(0.95f, 0.80f, 0.14f);
    }

    public static Spec Parse(Dictionary<string, string> tags)
    {
        var sp = new Spec();
        if (tags == null) return sp;
        string aw = (tags.GetValueOrDefault("aeroway") ?? "").Trim().ToLowerInvariant();
        sp.Aeroway = aw;
        sp.Ref = (tags.GetValueOrDefault("ref") ?? "").Trim();

        switch (aw)
        {
            case "runway":
                sp.Kind = Kind.Runway;
                sp.Width = 60f;
                sp.Lift = 0.85f;
                break;
            case "taxiway":
            case "taxilane":
                sp.Kind = Kind.Taxiway;
                sp.Width = 25f;
                sp.Lift = 0.68f;
                break;
            case "apron":
                sp.Kind = Kind.Apron;
                sp.Width = 60f;
                sp.Lift = 0.75f;
                break;
            case "helipad":
                sp.Kind = Kind.Helipad;
                sp.Width = 15f;
                sp.Lift = 0.72f;
                break;
            case "parking_position":
                sp.Kind = Kind.ParkingPosition;
                sp.Width = 14f;
                sp.Lift = 0.62f;
                break;
            default:
                sp.Kind = Kind.Unknown;
                return sp;
        }

        if (tags.TryGetValue("width", out string ws) && TryParseMeters(ws, out float wm))
            sp.Width = Math.Clamp(wm, 3f, 120f);

        string surf = (tags.GetValueOrDefault("surface") ?? "").Trim().ToLowerInvariant();
        switch (surf)
        {
            case "asphalt":
                sp.SurfaceKey = "asphalt";
                sp.SurfaceColor = Spec.AsphaltColor;
                break;
            case "grass":
            case "turf":
                sp.SurfaceKey = "grass";
                sp.SurfaceColor = Spec.GrassColor;
                break;
            case "dirt":
            case "ground":
            case "unpaved":
                sp.SurfaceKey = "dirt";
                sp.SurfaceColor = new Color(0.48f, 0.42f, 0.34f);
                break;
            case "gravel":
            case "compacted":
                sp.SurfaceKey = "gravel";
                sp.SurfaceColor = new Color(0.55f, 0.52f, 0.46f);
                break;
            case "concrete:plates":
                sp.SurfaceKey = "concrete_plates";
                sp.SurfaceColor = Spec.ConcreteColor;
                break;
            default:
                sp.SurfaceKey = "concrete";
                sp.SurfaceColor = Spec.ConcreteColor;
                break;
        }

        return sp;
    }

    /// <summary>Разбирает тег ref ВПП (например "08C/26C" или "08/26") на
    /// обозначения двух порогов. Если ref пуст — возвращает ("", "").</summary>
    public static (string A, string B) ParseRunwayNumbers(string refTag)
    {
        if (string.IsNullOrWhiteSpace(refTag)) return ("", "");
        var parts = refTag.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
            return (parts[0].Trim().ToUpperInvariant(), parts[1].Trim().ToUpperInvariant());
        if (parts.Length == 1)
            return (parts[0].Trim().ToUpperInvariant(), "");
        return ("", "");
    }

    private static bool TryParseMeters(string raw, out float val)
    {
        val = 0f;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim().ToLowerInvariant().Replace(',', '.');
        int end = 0;
        while (end < s.Length && (char.IsDigit(s[end]) || s[end] == '.')) end++;
        if (end == 0) return false;
        return float.TryParse(s[..end], NumberStyles.Float,
            CultureInfo.InvariantCulture, out val) && val > 0f;
    }
}
