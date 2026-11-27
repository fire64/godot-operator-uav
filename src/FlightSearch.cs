using System;
using System.Collections.Generic;
using Godot;

namespace GodotOsmRender;

/// <summary>
/// Фаза 15.4 «Интерактив полёта»: поисковый индекс по OSM (названия + адреса)
/// и расчёт азимута компаса для HUD.
/// </summary>
public static class FlightSearch
{
    public readonly struct SearchEntry
    {
        public readonly string Title;
        public readonly string Subtitle;
        public readonly Vector3 WorldPos;

        public SearchEntry(string title, string subtitle, Vector3 worldPos)
        {
            Title = title;
            Subtitle = subtitle;
            WorldPos = worldPos;
        }
    }

    private static readonly string[] CompassDirs =
        { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };

    /// <summary>Форматирует азимут по вектору взгляда (-Z = 0° N, +X = 90° E).</summary>
    public static string FormatCompass(Vector3 forward)
    {
        float lenSq = forward.X * forward.X + forward.Z * forward.Z;
        if (lenSq < 1e-6f) return "000° N";
        // В Godot: север = -Z, восток = +X.
        float rad = MathF.Atan2(forward.X, -forward.Z);
        float deg = (rad * 180f / MathF.PI + 360f) % 360f;
        int idx = ((int)MathF.Round(deg / 45f)) % 8;
        return $"{(int)MathF.Round(deg) % 360:D3}° {CompassDirs[idx]}";
    }

    public static List<SearchEntry> BuildIndex(OsmData osm, TerrainData grid,
        OsmGeoFrame frame, float extent, Vector3 tileOffset = default)
    {
        var list = new List<SearchEntry>();
        if (osm == null || grid == null) return list;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(Dictionary<string, string> tags, double lat, double lon)
        {
            if (tags == null || tags.Count == 0) return;
            tags.TryGetValue("name", out string name);
            tags.TryGetValue("addr:street", out string street);
            tags.TryGetValue("addr:housenumber", out string house);

            string title = null;
            string sub = "";
            if (!string.IsNullOrWhiteSpace(name))
            {
                title = name.Trim();
                if (!string.IsNullOrWhiteSpace(street) && !string.IsNullOrWhiteSpace(house))
                    sub = $"{street.Trim()}, {house.Trim()}";
                else
                    sub = DescribeTags(tags);
            }
            else if (!string.IsNullOrWhiteSpace(street) && !string.IsNullOrWhiteSpace(house))
            {
                title = $"{street.Trim()}, {house.Trim()}";
                sub = "адрес";
            }
            if (title == null) return;

            var (wx, wz) = frame.ToWorld(lat, lon);
            if (wx < 0f || wz < 0f || wx > extent || wz > extent) return;

            // Грубая дедупликация сегментов одной улицы в радиусе ~64 м.
            string key = $"{title}|{(int)(wx / 64f)}|{(int)(wz / 64f)}";
            if (!seen.Add(key)) return;

            float wy = grid.SampleClamped(wx, wz);
            list.Add(new SearchEntry(title, sub,
                new Vector3(wx + tileOffset.X, wy + tileOffset.Y, wz + tileOffset.Z)));
        }

        foreach (var n in osm.Nodes)
            TryAdd(n.Tags, n.Lat, n.Lon);

        foreach (var w in osm.Ways)
        {
            if (w.Geometry is not { Length: >= 1 }) continue;
            double slat = 0, slon = 0;
            for (int i = 0; i < w.Geometry.Length; i++)
            {
                slat += w.Geometry[i][0];
                slon += w.Geometry[i][1];
            }
            TryAdd(w.Tags, slat / w.Geometry.Length, slon / w.Geometry.Length);
        }

        return list;
    }

    private static string DescribeTags(Dictionary<string, string> tags)
    {
        if (tags.TryGetValue("place", out string pl))
            return pl == "square" ? "площадь" : pl;
        if (tags.TryGetValue("tourism", out string tr)) return tr;
        if (tags.TryGetValue("historic", out string hi)) return hi;
        if (tags.TryGetValue("amenity", out string am)) return am;
        if (tags.TryGetValue("railway", out string rw)) return rw;
        if (tags.TryGetValue("highway", out _)) return "улица";
        if (tags.ContainsKey("building")) return "здание";
        return "объект";
    }

    public static List<SearchEntry> Query(IReadOnlyList<SearchEntry> index,
        string query, int maxResults = 10)
    {
        var res = new List<SearchEntry>(maxResults);
        if (index == null || index.Count == 0) return res;
        string q = (query ?? "").Trim();
        if (q.Length == 0)
        {
            for (int i = 0; i < index.Count && res.Count < maxResults; i++)
                res.Add(index[i]);
            return res;
        }

        var prefix = new List<SearchEntry>();
        var titleHit = new List<SearchEntry>();
        var subHit = new List<SearchEntry>();

        for (int i = 0; i < index.Count; i++)
        {
            var e = index[i];
            if (e.Title.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                prefix.Add(e);
            else if (e.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
                titleHit.Add(e);
            else if (e.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase))
                subHit.Add(e);
        }

        foreach (var e in prefix) { if (res.Count >= maxResults) break; res.Add(e); }
        foreach (var e in titleHit) { if (res.Count >= maxResults) break; res.Add(e); }
        foreach (var e in subHit) { if (res.Count >= maxResults) break; res.Add(e); }
        return res;
    }
}
