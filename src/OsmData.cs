using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace GodotOsmRender;

// ---------------------------------------------------------------------------
// Модель OSM-данных (минимум для рендера: узлы, пути, отношения)
// ---------------------------------------------------------------------------

public sealed class OsmNode
{
    public long Id;
    public double Lat, Lon;
    public Dictionary<string, string> Tags;
}

public sealed class OsmWay
{
    public long Id;
    public long[] NodeIds;                       // ссылки на узлы (как в OSM)
    public double[][] Geometry;                  // [lat,lon] по точкам (для рендера)
    public Dictionary<string, string> Tags;
}

public sealed class OsmMember
{
    public string Type;                          // "node" | "way" | "relation"
    public long Ref;
    public string Role;
}

public sealed class OsmRelation
{
    public long Id;
    public List<OsmMember> Members;
    public Dictionary<string, string> Tags;
}

/// <summary>Гео-рамка выборки: юг, запад, север, восток (градусы).</summary>
public sealed class OsmBBox
{
    public OsmBBox(double south, double west, double north, double east)
    {
        South = south; West = west; North = north; East = east;
    }

    public double South { get; }
    public double West { get; }
    public double North { get; }
    public double East { get; }

    /// <summary>Площадь в квадратных градусах (лимит OSM API — 0.25).</summary>
    public double AreaSqDeg => (East - West) * (North - South);

    /// <summary>Четыре квадранта (для дробления больших выборок).</summary>
    public OsmBBox[] Quadrants()
    {
        double midLat = (South + North) / 2.0, midLon = (West + East) / 2.0;
        return new[]
        {
            new OsmBBox(South, West, midLat, midLon),
            new OsmBBox(South, midLon, midLat, East),
            new OsmBBox(midLat, West, North, midLon),
            new OsmBBox(midLat, midLon, North, East),
        };
    }
}

/// <summary>Результат загрузки: элементы + метаданные источника.</summary>
public sealed class OsmData
{
    public double South, West, North, East;
    public string Source = "";
    public DateTime FetchedUtc;
    public bool FromCache;
    public List<OsmNode> Nodes = new();
    public List<OsmWay> Ways = new();
    public List<OsmRelation> Relations = new();

    /// <summary>Краткая статистика по ключевым категориям (для лога).</summary>
    public string StatsSummary()
    {
        int buildings = 0, waterways = 0, railways = 0, landuse = 0,
            natural = 0, leisure = 0, amenity = 0, barrier = 0, taggedNodes = 0;
        int roads = 0;
        var hwClasses = new SortedDictionary<string, int>();

        foreach (OsmWay w in Ways)
        {
            if (w.Tags == null) continue;
            if (w.Tags.ContainsKey("building")) buildings++;
            if (w.Tags.TryGetValue("highway", out string hw))
            {
                roads++;
                hwClasses[hw] = hwClasses.GetValueOrDefault(hw) + 1;
            }
            if (w.Tags.ContainsKey("waterway")) waterways++;
            if (w.Tags.ContainsKey("railway")) railways++;
            if (w.Tags.ContainsKey("landuse")) landuse++;
            if (w.Tags.ContainsKey("natural")) natural++;
            if (w.Tags.ContainsKey("leisure")) leisure++;
            if (w.Tags.ContainsKey("amenity")) amenity++;
            if (w.Tags.ContainsKey("barrier")) barrier++;
        }
        foreach (OsmNode n in Nodes)
            if (n.Tags is { Count: > 0 }) taggedNodes++;

        string hwTop = string.Join(" ",
            hwClasses.OrderByDescending(kv => kv.Value).Take(8)
                     .Select(kv => $"{kv.Key}:{kv.Value}"));
        return $"зданий:{buildings} дорог:{roads} ({hwTop}) водотоков:{waterways} " +
               $"ж-д:{railways} landuse:{landuse} natural:{natural} leisure:{leisure} " +
               $"amenity:{amenity} barrier:{barrier} тегированных узлов:{taggedNodes}";
    }
}

// ---------------------------------------------------------------------------
// Проекция: Web Mercator -> мировые метры сцены
// ---------------------------------------------------------------------------

/// <summary>
/// Рамка проецирования: та же конвенция, что у меша ландшафта —
/// начало координат в северо-западном углу bbox, X на восток, Z на юг.
/// Масштаб: наземные метры на меркаторский метр = cos(lat центра региона).
/// Тогда lat/lon OSM ложатся на ландшафт пиксель-в-пиксель (см. architecture.md).
/// </summary>
public struct OsmGeoFrame
{
    public double West;    // lon северо-западного угла bbox
    public double North;   // lat северо-западного угла bbox
    public double Scale;   // cos(широты центра) — м наземных / м меркаторских

    private const double Earth = 40075016.686;     // длина экватора, м
    private static double Rad(double d) => d * Math.PI / 180.0;

    private static double MercX(double lon) => (lon + 180.0) / 360.0 * Earth;

    private static double MercY(double lat) =>
        Earth / (2 * Math.PI) * Math.Log(Math.Tan(Math.PI / 4.0 + Rad(lat) / 2.0));

    /// <summary>Мировые координаты (x — восток, z — юг) точки в метрах сцены.</summary>
    public (float x, float z) ToWorld(double lat, double lon)
    {
        double x = (MercX(lon) - MercX(West)) * Scale;
        double z = (MercY(North) - MercY(lat)) * Scale;
        return ((float)x, (float)z);
    }
}

// ---------------------------------------------------------------------------
// Загрузчик: Overpass (несколько инстансов) -> OSM API (фолбэк), кэш на диске
// ---------------------------------------------------------------------------

public static class OsmLoader
{
    // --- Канонический формат кэша ---

    private sealed class CacheNode
    {
        [JsonPropertyName("i")] public long Id { get; set; }
        [JsonPropertyName("la")] public double Lat { get; set; }
        [JsonPropertyName("lo")] public double Lon { get; set; }
        [JsonPropertyName("t")] public Dictionary<string, string> Tags { get; set; }
    }

    private sealed class CacheWay
    {
        [JsonPropertyName("i")] public long Id { get; set; }
        [JsonPropertyName("n")] public long[] NodeIds { get; set; }
        [JsonPropertyName("g")] public double[][] Geometry { get; set; }
        [JsonPropertyName("t")] public Dictionary<string, string> Tags { get; set; }
    }

    private sealed class CacheMember
    {
        [JsonPropertyName("t")] public string Type { get; set; }
        [JsonPropertyName("r")] public long Ref { get; set; }
        [JsonPropertyName("o")] public string Role { get; set; }
    }

    private sealed class CacheRelation
    {
        [JsonPropertyName("i")] public long Id { get; set; }
        [JsonPropertyName("m")] public List<CacheMember> Members { get; set; }
        [JsonPropertyName("t")] public Dictionary<string, string> Tags { get; set; }
    }

    private sealed class CacheFile
    {
        [JsonPropertyName("v")] public int Version { get; set; } = 2;
        [JsonPropertyName("source")] public string Source { get; set; }
        [JsonPropertyName("fetched")] public DateTime FetchedUtc { get; set; }
        [JsonPropertyName("bbox")] public double[] BBox { get; set; } // s,w,n,e
        [JsonPropertyName("nodes")] public List<CacheNode> Nodes { get; set; }
        [JsonPropertyName("ways")] public List<CacheWay> Ways { get; set; }
        [JsonPropertyName("rels")] public List<CacheRelation> Relations { get; set; }
    }

    /// <summary>
    /// Загружает OSM-данные по bbox: из кэша, из Overpass или из OSM API.
    /// srcPref: "auto" | "overpass" | "osmapi".
    /// </summary>
    public static async Task<OsmData> LoadAsync(
        OsmBBox bbox, string cacheDir, string srcPref,
        string[] overpassUrls, int timeoutSec)
    {
        Directory.CreateDirectory(cacheDir);
        string cachePath = Path.Combine(cacheDir, CacheFileName(bbox));

        if (File.Exists(cachePath))
        {
            var cached = FromCacheJson(File.ReadAllText(cachePath), cachePath);
            return cached;
        }

        var errors = new List<string>();
        OsmData data = null;

        if (srcPref is "auto" or "overpass")
        {
            foreach (string url in overpassUrls)
            {
                try
                {
                    data = await FetchOverpassAsync(url, bbox, timeoutSec).ConfigureAwait(false);
                    break;
                }
                catch (Exception e)
                {
                    errors.Add($"overpass({HostOf(url)}): {e.Message}");
                    Console.WriteLine($"[OsmLoader] {HostOf(url)} не удался: {e.Message}");
                }
            }
        }

        if (data == null && srcPref is "auto" or "osmapi")
        {
            try
            {
                data = await FetchOsmApiAsync(bbox, timeoutSec).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                errors.Add($"osmapi: {e.Message}");
                Console.WriteLine($"[OsmLoader] OSM API не удался: {e.Message}");
            }
        }

        if (data == null)
            throw new Exception(
                "Все источники OSM недоступны: " + string.Join("; ", errors));

        data.South = bbox.South; data.West = bbox.West;
        data.North = bbox.North; data.East = bbox.East;
        File.WriteAllText(cachePath, ToCacheJson(data));
        Console.WriteLine($"[OsmLoader] кэш записан: {cachePath}");
        return data;
    }

    private static string CacheFileName(OsmBBox b) =>
        $"osm_s{b.South:F4}_w{b.West:F4}_n{b.North:F4}_e{b.East:F4}.json";

    private static string HostOf(string url)
    {
        try { return new Uri(url).Host; } catch { return url; }
    }

    // --- Overpass ---

    private static async Task<OsmData> FetchOverpassAsync(
        string url, OsmBBox b, int timeoutSec)
    {
        // Внутренний таймаут Overpass чуть меньше клиентского.
        int ovTimeout = Math.Clamp(timeoutSec - 10, 25, 300);
        string query =
            $"[out:json][timeout:{ovTimeout}];" +
            $"(node({b.South},{b.West},{b.North},{b.East});" +
            $"way({b.South},{b.West},{b.North},{b.East});" +
            $"relation({b.South},{b.West},{b.North},{b.East}););out geom;";

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSec) };
        using var content = new FormUrlEncodedContent(
            new Dictionary<string, string> { ["data"] = query });
        using var resp = await http.PostAsync(url, content).ConfigureAwait(false);
        int code = (int)resp.StatusCode;
        if (code != 200)
            throw new Exception($"HTTP {code}");
        string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (json.Length == 0)
            throw new Exception("пустой ответ");
        return ParseOverpassJson(json);
    }

    private static OsmData ParseOverpassJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var data = new OsmData { Source = "overpass", FetchedUtc = DateTime.UtcNow };

        foreach (JsonElement el in root.GetProperty("elements").EnumerateArray())
        {
            string type = el.GetProperty("type").GetString();
            long id = el.GetProperty("id").GetInt64();
            Dictionary<string, string> tags = null;
            if (el.TryGetProperty("tags", out JsonElement t) && t.ValueKind == JsonValueKind.Object)
                tags = t.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());

            switch (type)
            {
                case "node":
                    data.Nodes.Add(new OsmNode
                    {
                        Id = id,
                        Lat = el.GetProperty("lat").GetDouble(),
                        Lon = el.GetProperty("lon").GetDouble(),
                        Tags = tags,
                    });
                    break;

                case "way":
                    var geo = new List<double[]>();
                    if (el.TryGetProperty("geometry", out JsonElement g) &&
                        g.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement pt in g.EnumerateArray())
                        {
                            // null-координаты бывают у узлов за краем bbox
                            if (pt.ValueKind != JsonValueKind.Object) continue;
                            if (!pt.TryGetProperty("lat", out JsonElement la) ||
                                la.ValueKind == JsonValueKind.Null) continue;
                            if (!pt.TryGetProperty("lon", out JsonElement lo) ||
                                lo.ValueKind == JsonValueKind.Null) continue;
                            geo.Add(new[] { la.GetDouble(), lo.GetDouble() });
                        }
                    }
                    long[] nodeIds = null;
                    if (el.TryGetProperty("nodes", out JsonElement nd) &&
                        nd.ValueKind == JsonValueKind.Array)
                    {
                        nodeIds = nd.EnumerateArray().Select(n => n.GetInt64()).ToArray();
                    }
                    data.Ways.Add(new OsmWay
                    {
                        Id = id, NodeIds = nodeIds,
                        Geometry = geo.ToArray(),
                        Tags = tags,
                    });
                    break;

                case "relation":
                    var members = new List<OsmMember>();
                    if (el.TryGetProperty("members", out JsonElement m) &&
                        m.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement mm in m.EnumerateArray())
                        {
                            members.Add(new OsmMember
                            {
                                Type = mm.GetProperty("type").GetString(),
                                Ref = mm.GetProperty("ref").GetInt64(),
                                Role = mm.TryGetProperty("role", out JsonElement r)
                                    ? r.GetString() : "",
                            });
                        }
                    }
                    data.Relations.Add(new OsmRelation
                    {
                        Id = id, Members = members, Tags = tags,
                    });
                    break;
            }
        }
        return data;
    }

    // --- OSM API (фолбэк): /api/0.6/map с дроблением по лимитам ---
    // Лимиты /map: площадь ≤ 0.25 кв. градуса ИЛИ HTTP 400 при >50k узлов
    // (плотный город). При отказе рекурсивно делим bbox на квадранты;
    // узлы копим в общий словарь, геометрию путей резолвим в конце —
    // тогда пути не распадаются на границах квадрантов.

    private sealed class OsmApiAccum
    {
        public readonly Dictionary<long, OsmNode> Nodes = new();
        public readonly List<OsmWay> Ways = new();          // NodeIds заданы, Geometry=null
        public readonly List<OsmRelation> Relations = new();
        private readonly HashSet<long> _wayIds = new();
        private readonly HashSet<long> _relIds = new();

        public void AddWay(OsmWay w)
        {
            if (_wayIds.Add(w.Id)) Ways.Add(w);
        }

        public void AddRelation(OsmRelation r)
        {
            if (_relIds.Add(r.Id)) Relations.Add(r);
        }
    }

    private static async Task<OsmData> FetchOsmApiAsync(OsmBBox b, int timeoutSec)
    {
        var acc = new OsmApiAccum();
        await FetchOsmApiRecursive(b, timeoutSec, acc).ConfigureAwait(false);

        foreach (OsmWay w in acc.Ways)
        {
            if (w.NodeIds == null) continue;
            var geo = new List<double[]>(w.NodeIds.Length);
            foreach (long id in w.NodeIds)
                if (acc.Nodes.TryGetValue(id, out OsmNode n))
                    geo.Add(new[] { n.Lat, n.Lon });
            w.Geometry = geo.ToArray();
        }

        return new OsmData
        {
            Source = "osmapi",
            FetchedUtc = DateTime.UtcNow,
            South = b.South, West = b.West, North = b.North, East = b.East,
            Nodes = acc.Nodes.Values.ToList(),
            Ways = acc.Ways,
            Relations = acc.Relations,
        };
    }

    private static async Task FetchOsmApiRecursive(
        OsmBBox b, int timeoutSec, OsmApiAccum acc)
    {
        const double maxArea = 0.25;   // лимит /map, кв. градусов
        // Плотный центр Москвы: ~30-40k узлов на км² — кусок в 5 км²
        // (0.0008 кв.град) уже превышает лимит /map в 50k узлов, поэтому
        // дробим глубже (0.00012 ≈ 0.7 км², ~25k узлов в худшем случае).
        const double minArea = 0.00012;

        int code = 0;
        string xml = null;
        if (b.AreaSqDeg <= maxArea)
            (code, xml) = await FetchOsmApiOne(b, timeoutSec).ConfigureAwait(false);
        if (xml != null)
        {
            ParseOsmApiXml(xml, acc);
            return;
        }

        // Большая площадь или 400 (перебор узлов) — дробим на квадранты.
        if (b.AreaSqDeg > minArea)
        {
            Console.WriteLine(
                $"[OsmLoader] OSM API: HTTP {code}, дроблю bbox " +
                $"({b.AreaSqDeg:F4} кв.град) на 4 квадранта");
            foreach (OsmBBox q in b.Quadrants())
                await FetchOsmApiRecursive(q, timeoutSec, acc).ConfigureAwait(false);
            return;
        }

        throw new Exception($"HTTP {code}");
    }

    private static async Task<(int code, string xml)> FetchOsmApiOne(
        OsmBBox b, int timeoutSec)
    {
        string url =
            $"https://api.openstreetmap.org/api/0.6/map" +
            $"?bbox={Fmt(b.West)},{Fmt(b.South)},{Fmt(b.East)},{Fmt(b.North)}";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSec) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "godot_osm_render/0.2 (Godot 4 C# demo; demo renderer)");
        using var resp = await http.GetAsync(url).ConfigureAwait(false);
        int code = (int)resp.StatusCode;
        if (code != 200)
            return (code, null);
        string xml = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        return (xml.Length == 0 ? 0 : 200, xml);
    }

    private static string Fmt(double d) =>
        d.ToString("0.0000000", CultureInfo.InvariantCulture);

    private static void ParseOsmApiXml(string xml, OsmApiAccum acc)
    {
        XDocument doc = XDocument.Parse(xml);

        foreach (XElement el in doc.Root.Elements())
        {
            switch (el.Name.LocalName)
            {
                case "node":
                {
                    var n = new OsmNode
                    {
                        Id = (long)el.Attribute("id"),
                        Lat = (double)el.Attribute("lat"),
                        Lon = (double)el.Attribute("lon"),
                        Tags = ReadXmlTags(el),
                    };
                    acc.Nodes[n.Id] = n;
                    break;
                }
                case "way":
                {
                    acc.AddWay(new OsmWay
                    {
                        Id = (long)el.Attribute("id"),
                        NodeIds = el.Elements("nd")
                            .Select(nd => (long)nd.Attribute("ref")).ToArray(),
                        Tags = ReadXmlTags(el),
                    });
                    break;
                }
                case "relation":
                {
                    var members = el.Elements("member").Select(m => new OsmMember
                    {
                        Type = (string)m.Attribute("type"),
                        Ref = (long)m.Attribute("ref"),
                        Role = (string)m.Attribute("role") ?? "",
                    }).ToList();
                    acc.AddRelation(new OsmRelation
                    {
                        Id = (long)el.Attribute("id"),
                        Members = members,
                        Tags = ReadXmlTags(el),
                    });
                    break;
                }
            }
        }
    }

    private static Dictionary<string, string> ReadXmlTags(XElement el)
    {
        var tags = el.Elements("tag")
            .ToDictionary(t => (string)t.Attribute("k"), t => (string)t.Attribute("v"));
        return tags.Count > 0 ? tags : null;
    }

    // --- Кэш: сериализация/десериализация канонического JSON ---

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static string ToCacheJson(OsmData d)
    {
        var cf = new CacheFile
        {
            Source = d.Source,
            FetchedUtc = d.FetchedUtc,
            BBox = new[] { d.South, d.West, d.North, d.East },
            Nodes = d.Nodes.Select(n => new CacheNode
            {
                Id = n.Id, Lat = n.Lat, Lon = n.Lon, Tags = n.Tags,
            }).ToList(),
            Ways = d.Ways.Select(w => new CacheWay
            {
                Id = w.Id, NodeIds = w.NodeIds,
                Geometry = w.Geometry?.Select(p => new[] { p[0], p[1] }).ToArray(),
                Tags = w.Tags,
            }).ToList(),
            Relations = d.Relations.Select(r => new CacheRelation
            {
                Id = r.Id,
                Members = r.Members?.Select(m => new CacheMember
                {
                    Type = m.Type, Ref = m.Ref, Role = m.Role,
                }).ToList(),
                Tags = r.Tags,
            }).ToList(),
        };
        return JsonSerializer.Serialize(cf, JsonOpts);
    }

    private static OsmData FromCacheJson(string json, string path)
    {
        var cf = JsonSerializer.Deserialize<CacheFile>(json, JsonOpts);
        if (cf is not { Version: 2 })
            throw new Exception($"Неизвестная версия кэша OSM: {path}");
        return new OsmData
        {
            Source = cf.Source,
            FetchedUtc = cf.FetchedUtc,
            FromCache = true,
            South = cf.BBox[0], West = cf.BBox[1],
            North = cf.BBox[2], East = cf.BBox[3],
            Nodes = cf.Nodes?.Select(n => new OsmNode
            {
                Id = n.Id, Lat = n.Lat, Lon = n.Lon, Tags = n.Tags,
            }).ToList() ?? new List<OsmNode>(),
            Ways = cf.Ways?.Select(w => new OsmWay
            {
                Id = w.Id, NodeIds = w.NodeIds,
                Geometry = w.Geometry?.Select(p => new[] { p[0], p[1] }).ToArray(),
                Tags = w.Tags,
            }).ToList() ?? new List<OsmWay>(),
            Relations = cf.Relations?.Select(r => new OsmRelation
            {
                Id = r.Id,
                Members = r.Members?.Select(m => new OsmMember
                {
                    Type = m.Type, Ref = m.Ref, Role = m.Role,
                }).ToList(),
                Tags = r.Tags,
            }).ToList() ?? new List<OsmRelation>(),
        };
    }
}
