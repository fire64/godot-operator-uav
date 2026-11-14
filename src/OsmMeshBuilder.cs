using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace GodotOsmRender;

/// <summary>
/// Этап 2b: меши OSM-данных поверх ландшафта.
///
/// - Здания (building=*): плоская кровля + стены, основание по минимальной
///   высоте рельефа под полигоном (чтобы не висели на склонах), высота из
///   тегов height / building:levels, по умолчанию 5 м.
/// - Дороги (highway=*) и водотоки (waterway=*): ленты по рельефу
///   (высота каждой вершины = terrain + подъём), ширина/цвет по классу.
/// - Водоёмы (natural=water, water=*, waterway=riverbank): плоские полигоны.
///
/// Геометрия клиппится по bbox ландшафта: OSM API /map отдаёт пути целиком
/// (узлы могут лежать далеко за рамкой), Overpass — тоже не гарантирует
/// обрезку. Ленты режутся на непрерывные отрезки внутри рамки; полигоны
/// (здания/вода) строятся только если целиком внутри.
///
/// Проекция lat/lon в мир — через OsmGeoFrame, согласованную с мешем
/// ландшафта (та же конвенция Меркатора, см. architecture.md).
/// Winding: вертикальные стены двусторонние (материал без culling),
/// горизонтальные грани — с автоисправлением winding под «вверх».
/// </summary>
public static class OsmMeshBuilder
{
    public sealed class Result
    {
        public ArrayMesh Buildings;
        public ArrayMesh Roads;
        public ArrayMesh Water;
        public int BuildingCount, RoadCount, WaterCount, SkippedPartial;
        public int Vertices;
        public string Summary =>
            $"зданий:{BuildingCount} дорог:{RoadCount} вода:{WaterCount} " +
            $"обрезано частичных:{SkippedPartial}, вершин OSM-мешей:{Vertices}";
    }

    private const float ClosedEps = 0.05f; // допуск замыкания полигона, м

    // ------------------------------------------------------------------
    // Накопитель треугольников (неindexed: вершины в порядке треугольников)
    // ------------------------------------------------------------------

    private sealed class Acc
    {
        public readonly List<Vector3> V = new();
        public readonly List<Vector3> N = new();
        public readonly List<Color> C = new();
        public int VertCount => V.Count;

        public void Tri(Vector3 a, Vector3 na, Vector3 b, Vector3 nb,
            Vector3 c, Vector3 nc, Color col)
        {
            V.Add(a); N.Add(na); C.Add(col);
            V.Add(b); N.Add(nb); C.Add(col);
            V.Add(c); N.Add(nc); C.Add(col);
        }

        /// <summary>Горизонтальная грань «вверх» с исправлением winding.</summary>
        public void TriUp(Vector3 a, Vector3 b, Vector3 c, Color col)
        {
            // Правило из MeshBuilder: up-грань — clockwise в (x,z-вниз):
            // 2D cross (b-a)x(c-a) > 0. Иначе меняем местами b и c.
            float cross = (b.X - a.X) * (c.Z - a.Z) - (b.Z - a.Z) * (c.X - a.X);
            var n = Vector3.Up;
            if (cross >= 0) Tri(a, n, b, n, c, n, col);
            else Tri(a, n, c, n, b, n, col);
        }

        public ArrayMesh Commit()
        {
            if (V.Count == 0) return null;
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = V.ToArray();
            arrays[(int)Mesh.ArrayType.Normal] = N.ToArray();
            arrays[(int)Mesh.ArrayType.Color] = C.ToArray();
            var mesh = new ArrayMesh();
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            return mesh;
        }
    }

    // ------------------------------------------------------------------
    // Клиппинг геометрии по bbox ландшафта
    // ------------------------------------------------------------------

    /// <summary>
    /// Переводит геометрию пути в мировые координаты и режет на непрерывные
    /// отрезки из точек внутри bbox (с допуском margin). Возвращает false,
    /// если хотя бы одна точка была вне рамки (для полигонов — сигнал
    /// «полигон частичный, не строить»).
    /// </summary>
    private static List<List<Vector3>> ClipToWorldRuns(
        double[][] geo, TerrainData grid, OsmGeoFrame frame,
        float extent, float margin, out bool fullyInside)
    {
        fullyInside = true;
        var runs = new List<List<Vector3>>();
        List<Vector3> cur = null;

        foreach (double[] p in geo)
        {
            var (x, z) = frame.ToWorld(p[0], p[1]);
            bool inside = x >= -margin && x <= extent + margin &&
                          z >= -margin && z <= extent + margin;
            if (!inside) fullyInside = false;

            if (inside)
            {
                cur ??= new List<Vector3>();
                var v = new Vector3(x, 0, z);
                if (cur.Count == 0 || cur[^1].DistanceTo(v) > ClosedEps)
                    cur.Add(v);
            }
            else if (cur is { Count: >= 2 })
            {
                runs.Add(cur);
                cur = null;
            }
            else
            {
                cur = null;
            }
        }
        if (cur is { Count: >= 2 })
            runs.Add(cur);
        return runs;
    }

    // ------------------------------------------------------------------
    // Точка входа
    // ------------------------------------------------------------------

    public static Result Build(OsmData osm, TerrainData grid, OsmGeoFrame frame)
    {
        var res = new Result();
        var bAcc = new Acc();
        var rAcc = new Acc();
        var wAcc = new Acc();
        float extent = grid.StepX * (grid.W - 1);
        const float margin = 25f;

        foreach (OsmWay w in osm.Ways)
        {
            if (w.Tags == null || w.Geometry is not { Length: >= 2 }) continue;

            bool isWaterArea = IsWaterArea(w.Tags);
            bool isRiverbank =
                w.Tags.TryGetValue("waterway", out string wwb) && wwb == "riverbank";
            bool isPolygon = w.Tags.ContainsKey("building") || isWaterArea || isRiverbank;

            List<List<Vector3>> runs =
                ClipToWorldRuns(w.Geometry, grid, frame, extent, margin, out bool full);

            if (isPolygon)
            {
                // Частичные полигоны пропускаем: обрезка полигона по рамке
                // требует достройки границы — кандидат в этап 3+.
                if (!full) { res.SkippedPartial++; continue; }
                if (runs.Count != 1) { res.SkippedPartial++; continue; }

                if (w.Tags.ContainsKey("building"))
                    BuildBuilding(w, runs[0], grid, bAcc, res);
                else
                    BuildWaterPolygon(runs[0], grid, wAcc, res);
                continue;
            }

            foreach (var run in runs)
            {
                if (w.Tags.TryGetValue("highway", out string hw))
                    BuildRibbonRun(run, RoadStyle(hw), grid, rAcc, res, "hw:" + hw);
                else if (w.Tags.TryGetValue("waterway", out string ww))
                    BuildRibbonRun(run, WaterStyle(ww), grid, wAcc, res, "ww:" + ww);
            }
        }

        res.Buildings = bAcc.Commit();
        res.Roads = rAcc.Commit();
        res.Water = wAcc.Commit();
        res.Vertices = bAcc.VertCount + rAcc.VertCount + wAcc.VertCount;
        return res;
    }

    private static bool IsWaterArea(Dictionary<string, string> tags) =>
        (tags.TryGetValue("natural", out string n) && n == "water") ||
        tags.ContainsKey("water") ||
        (tags.TryGetValue("landuse", out string l) &&
         (l == "reservoir" || l == "basin"));

    // ------------------------------------------------------------------
    // Здания
    // ------------------------------------------------------------------

    private static readonly Color WallColor = new(0.84f, 0.82f, 0.78f);
    private static readonly Color RoofColor = new(0.62f, 0.60f, 0.57f);

    private static void BuildBuilding(OsmWay w, List<Vector3> pts,
        TerrainData grid, Acc acc, Result res)
    {
        if (pts.Count < 3) return;

        float area2 = 0f;
        for (int i = 0; i < pts.Count; i++)
        {
            Vector3 p0 = pts[i], p1 = pts[(i + 1) % pts.Count];
            area2 += p0.X * p1.Z - p1.X * p0.Z;
        }
        if (Math.Abs(area2) / 2f < 2f) return; // мельче 2 м² — мусор

        // Основание: минимум рельефа по полигону (погружение в склон на 1 м).
        float baseY = float.MaxValue;
        float cx = 0, cz = 0;
        foreach (var p in pts)
        {
            baseY = Math.Min(baseY, grid.SampleClamped(p.X, p.Z));
            cx += p.X; cz += p.Z;
        }
        cx /= pts.Count; cz /= pts.Count;
        baseY -= 1.0f;

        float height = BuildingHeight(w.Tags);
        float topY = baseY + height;

        var center = new Vector3(cx, baseY, cz);
        var walls = WallColor;
        var roof = RoofColor;

        for (int i = 0; i < pts.Count; i++)
        {
            Vector3 p0 = pts[i], p1 = pts[(i + 1) % pts.Count];

            // Нормаль стены — наружу от центра полигона.
            var outN = new Vector3(p1.Z - p0.Z, 0, -(p1.X - p0.X));
            if (outN.LengthSquared() > 1e-8f)
            {
                var toMid = new Vector3((p0.X + p1.X) / 2f, 0, (p0.Z + p1.Z) / 2f) - center;
                if (outN.Dot(toMid) < 0) outN = -outN;
                outN = outN.Normalized();
            }
            else
            {
                outN = Vector3.Forward;
            }

            var a0 = new Vector3(p0.X, baseY, p0.Z);
            var b0 = new Vector3(p1.X, baseY, p1.Z);
            var a1 = new Vector3(p0.X, topY, p0.Z);
            var b1 = new Vector3(p1.X, topY, p1.Z);
            // Стены двусторонние (материал CullMode=Disabled) — winding любой.
            acc.Tri(a0, outN, b0, outN, b1, outN, walls);
            acc.Tri(a0, outN, b1, outN, a1, outN, walls);
        }

        // Плоская кровля веером от первой вершины.
        Vector3 first = new(pts[0].X, topY, pts[0].Z);
        for (int i = 1; i < pts.Count - 1; i++)
        {
            var p1 = new Vector3(pts[i].X, topY, pts[i].Z);
            var p2 = new Vector3(pts[i + 1].X, topY, pts[i + 1].Z);
            acc.TriUp(first, p1, p2, roof);
        }

        res.BuildingCount++;
    }

    /// <summary>Высота здания из тегов: height > building:levels·3.2 > 5 м.</summary>
    private static float BuildingHeight(Dictionary<string, string> tags)
    {
        if (tags.TryGetValue("height", out string h))
        {
            float v = ParseLeadingFloat(h);
            if (v > 0.5f) return Math.Min(v, 120f);
        }
        if (tags.TryGetValue("building:levels", out string l))
        {
            float v = ParseLeadingFloat(l);
            if (v > 0) return Math.Min(v * 3.2f, 120f);
        }
        if (tags.TryGetValue("building", out string b) &&
            (b == "garage" || b == "garages" || b == "shed" || b == "hut" ||
             b == "roof" || b == "carport"))
            return 2.8f;
        return 5f;
    }

    private static float ParseLeadingFloat(string s)
    {
        s = s.Trim().Replace(',', '.');
        int end = 0;
        while (end < s.Length &&
               (char.IsDigit(s[end]) || s[end] == '.' || s[end] == '-'))
            end++;
        return float.TryParse(s[..end], NumberStyles.Any,
            CultureInfo.InvariantCulture, out float v) ? v : 0f;
    }

    // ------------------------------------------------------------------
    // Ленты: дороги и линейные водотоки
    // ------------------------------------------------------------------

    private readonly record struct RibbonStyle(float HalfWidth, Color Col, float Lift);

    private static RibbonStyle RoadStyle(string hw) => hw switch
    {
        "motorway" => new(6.0f, new Color(0.20f, 0.20f, 0.23f), 0.45f),
        "motorway_link" => new(4.0f, new Color(0.22f, 0.22f, 0.25f), 0.45f),
        "trunk" => new(5.0f, new Color(0.22f, 0.22f, 0.25f), 0.45f),
        "trunk_link" => new(3.5f, new Color(0.24f, 0.24f, 0.27f), 0.45f),
        "primary" => new(4.5f, new Color(0.24f, 0.24f, 0.27f), 0.40f),
        "primary_link" => new(3.0f, new Color(0.26f, 0.26f, 0.29f), 0.40f),
        "secondary" => new(4.0f, new Color(0.28f, 0.28f, 0.31f), 0.35f),
        "secondary_link" => new(2.8f, new Color(0.30f, 0.30f, 0.33f), 0.35f),
        "tertiary" => new(3.2f, new Color(0.34f, 0.34f, 0.36f), 0.30f),
        "tertiary_link" => new(2.2f, new Color(0.36f, 0.36f, 0.38f), 0.30f),
        "residential" => new(2.8f, new Color(0.38f, 0.38f, 0.40f), 0.30f),
        "unclassified" => new(2.5f, new Color(0.38f, 0.38f, 0.40f), 0.30f),
        "living_street" => new(2.5f, new Color(0.42f, 0.42f, 0.44f), 0.30f),
        "service" => new(1.8f, new Color(0.42f, 0.42f, 0.44f), 0.25f),
        "pedestrian" => new(2.0f, new Color(0.55f, 0.52f, 0.48f), 0.25f),
        "track" => new(1.8f, new Color(0.47f, 0.38f, 0.27f), 0.22f),
        "footway" => new(0.9f, new Color(0.62f, 0.53f, 0.40f), 0.18f),
        "path" => new(0.75f, new Color(0.62f, 0.53f, 0.40f), 0.15f),
        "steps" => new(0.8f, new Color(0.72f, 0.67f, 0.60f), 0.15f),
        "cycleway" => new(1.1f, new Color(0.55f, 0.48f, 0.38f), 0.18f),
        "bridleway" => new(0.9f, new Color(0.60f, 0.50f, 0.38f), 0.15f),
        _ => new(2.0f, new Color(0.36f, 0.36f, 0.38f), 0.25f),
    };

    private static RibbonStyle WaterStyle(string ww) => ww switch
    {
        "river" => new(3.5f, new Color(0.24f, 0.42f, 0.62f), 0.20f),
        "canal" => new(3.0f, new Color(0.24f, 0.42f, 0.62f), 0.20f),
        "stream" => new(1.3f, new Color(0.26f, 0.44f, 0.63f), 0.15f),
        "ditch" => new(1.0f, new Color(0.28f, 0.44f, 0.62f), 0.12f),
        "drain" => new(1.0f, new Color(0.28f, 0.44f, 0.62f), 0.12f),
        _ => new(1.5f, new Color(0.26f, 0.44f, 0.63f), 0.15f),
    };

    private static void BuildRibbonRun(List<Vector3> pts, RibbonStyle st,
        TerrainData grid, Acc acc, Result res, string kind)
    {
        int m = pts.Count;
        if (m < 2) return;

        var left = new Vector3[m];
        var right = new Vector3[m];
        for (int i = 0; i < m; i++)
        {
            // Направление по соседям (усреднённое), перпендикуляр в плане.
            Vector3 prev = pts[Math.Max(i - 1, 0)];
            Vector3 next = pts[Math.Min(i + 1, m - 1)];
            var dir = next - prev;
            if (dir.LengthSquared() < 1e-8f) dir = Vector3.Forward;
            dir = dir.Normalized();
            var perp = new Vector3(-dir.Z, 0, dir.X) * st.HalfWidth;
            Vector3 p = pts[i];
            var lp = p + perp;
            var rp = p - perp;
            // Каждая кромка следует рельефу — лента не проваливается в склон.
            lp.Y = grid.SampleClamped(lp.X, lp.Z) + st.Lift;
            rp.Y = grid.SampleClamped(rp.X, rp.Z) + st.Lift;
            left[i] = lp;
            right[i] = rp;
        }

        for (int i = 0; i < m - 1; i++)
        {
            acc.TriUp(left[i], left[i + 1], right[i + 1], st.Col);
            acc.TriUp(left[i], right[i + 1], right[i], st.Col);
        }

        if (kind.StartsWith("hw:")) res.RoadCount++;
        else res.WaterCount++;
    }

    // ------------------------------------------------------------------
    // Плоские полигоны воды
    // ------------------------------------------------------------------

    private static readonly Color WaterAreaColor = new(0.22f, 0.40f, 0.60f);

    private static void BuildWaterPolygon(List<Vector3> pts,
        TerrainData grid, Acc acc, Result res)
    {
        if (pts.Count < 3) return;

        // Высота — минимум по полигону с небольшим подъёмом (вода плоская).
        float y = float.MaxValue;
        foreach (var p in pts)
            y = Math.Min(y, grid.SampleClamped(p.X, p.Z));
        y += 0.3f;

        Vector3 first = new(pts[0].X, y, pts[0].Z);
        for (int i = 1; i < pts.Count - 1; i++)
        {
            var p1 = new Vector3(pts[i].X, y, pts[i].Z);
            var p2 = new Vector3(pts[i + 1].X, y, pts[i + 1].Z);
            acc.TriUp(first, p1, p2, WaterAreaColor);
        }
        res.WaterCount++;
    }
}
