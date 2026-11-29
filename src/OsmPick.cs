using Godot;
using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// Описание одного OSM-объекта в собранном меше (для отладочного выделения).
/// Геометрия — диапазон вершин в общем неиндексированном массиве поверхности
/// (Src — индекс источника: 0 здания, 1 дороги, 2 вода, 3 landuse, 4 барьеры,
/// 5 подписи).
/// </summary>
public sealed class OsmPickInfo
{
    public string OsmType = "";                 // "node" | "way" | "relation"
    public long Id;
    public string Category = "";                // building/road/water/landuse/label
    public string Name;
    public Dictionary<string, string> Tags;
    public int Src, Start, Count;               // диапазон вершин (кратен 3)
    public Aabb Box;                            // заполняет OsmPicker при инициализации
    // v0.68: прокси-записи инстансированных OBJ-пропов (Src=-1 до назначения
    // индекса в Main). Подсветка строится из реального меша модели,
    // трансформированного инстансом, а не из прокси-бокса.
    public string Model;
    public Transform3D InstXf = Transform3D.Identity;

    public string Url => $"https://www.openstreetmap.org/{OsmType}/{Id}";
}

/// <summary>
/// Отладочный пикер OSM-объектов: CPU-рейкаст луча камеры по треугольникам
/// записей (броадфаза по AABB, узкая фаза — Мёллер–Трумбор). Рельеф учитывается
/// как перекрытие: объект за склоном выбрать нельзя.
/// Создаётся один раз после сборки мира, кликовый сценарий — единичные вызовы.
/// </summary>
public sealed class OsmPicker
{
    private readonly List<OsmPickInfo> _recs;
    private readonly List<Vector3[]> _sources;

    public OsmPicker(List<OsmPickInfo> records, List<Vector3[]> sources)
    {
        _recs = records ?? new List<OsmPickInfo>();
        _sources = sources ?? new List<Vector3[]>();
        foreach (OsmPickInfo r in _recs)
            r.Box = ComputeBox(r);
    }

    private Aabb ComputeBox(OsmPickInfo r)
    {
        if (r.Src < 0 || r.Src >= _sources.Count || r.Count <= 0)
            return new Aabb(Vector3.Zero, Vector3.Zero);
        Vector3[] v = _sources[r.Src];
        if (r.Start < 0 || r.Start >= v.Length)
            return new Aabb(Vector3.Zero, Vector3.Zero);
        var box = new Aabb(v[r.Start], Vector3.Zero);
        int end = Math.Min(r.Start + r.Count, v.Length);
        for (int i = r.Start + 1; i < end; i++)
            box = box.Expand(v[i]);
        return box;
    }

    /// <summary>Ближайший к лучу объект, не перекрытый рельефом; null — мимо.</summary>
    public OsmPickInfo Pick(Vector3 o, Vector3 d, TerrainData terrain)
    {
        float terrainT = terrain != null ? TerrainHitT(terrain, o, d) : float.MaxValue;

        OsmPickInfo best = null;
        float bestT = terrainT;
        foreach (OsmPickInfo r in _recs)
        {
            if (r.Count <= 0 || !RayAabbT(o, d, r.Box, out float tMin) || tMin > bestT)
                continue;
            Vector3[] v = _sources[r.Src];
            int end = r.Start + r.Count;
            for (int i = r.Start; i + 2 < end && i + 2 < v.Length; i += 3)
            {
                float t = RayTriT(o, d, v[i], v[i + 1], v[i + 2]);
                if (t > 0f && t < bestT)
                {
                    bestT = t;
                    best = r;
                }
            }
        }
        return best;
    }

    /// <summary>Меш выделенного объекта (вершины+нормали его диапазона) для подсветки.
    /// Нормали подключаются только при точном совпадении длины с вершинами
    /// источника: подсветка — unshaded-материал, без нормалей она просто
    /// не «разбухает» (Grow), но не должна и ронять рендер.</summary>
    public ArrayMesh BuildHighlightMesh(OsmPickInfo r)
    {
        // v0.68: прокси-запись инстанса — подсвечиваем реальный меш модели,
        // трансформированный инстансом (бокс служит только CPU-рейкасту)
        if (!string.IsNullOrEmpty(r.Model))
        {
            var om = ObjLoader.Get(r.Model);
            if (om != null)
            {
                int total = 0;
                foreach (var g in om.Groups) total += g.V.Count;
                if (total > 0)
                {
                    var hlVerts = new Vector3[total];
                    var hlNorms = new Vector3[total];
                    var b = r.InstXf.Basis;
                    var org = r.InstXf.Origin;
                    int o = 0;
                    foreach (var g in om.Groups)
                        for (int i = 0; i < g.V.Count; i++)
                        {
                            hlVerts[o] = b * g.V[i] + org;
                            hlNorms[o] = (b * g.N[i]).Normalized();
                            o++;
                        }
                    var mArrays = new Godot.Collections.Array();
                    mArrays.Resize((int)Mesh.ArrayType.Max);
                    mArrays[(int)Mesh.ArrayType.Vertex] = hlVerts;
                    mArrays[(int)Mesh.ArrayType.Normal] = hlNorms;
                    var am = new ArrayMesh();
                    am.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, mArrays);
                    return am;
                }
            }
        }
        if (r.Src < 0 || r.Src >= _sources.Count || r.Count <= 0)
            return null;
        Vector3[] v = _sources[r.Src];
        int start = Math.Clamp(r.Start, 0, v.Length);
        int end = Math.Min(r.Start + r.Count, v.Length);
        if (end <= start) return null;
        var verts = new Vector3[end - start];
        Array.Copy(v, start, verts, 0, end - start);

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts;
        if (r.Src < _normals?.Count && _normals[r.Src] is { } n &&
            n.Length == v.Length)
        {
            var norms = new Vector3[end - start];
            for (int i = 0; i < norms.Length; i++)
                norms[i] = n[start + i];
            arrays[(int)Mesh.ArrayType.Normal] = norms;
        }

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    /// <summary>Проверка всех записей против источников (диапазоны внутри
    /// буферов, нормали согласованной длины). Вызывается после сборки пикера;
    /// пустой список — всё согласовано.</summary>
    public List<string> ValidateAll()
    {
        var problems = new List<string>();
        for (int i = 0; i < _recs.Count; i++)
        {
            OsmPickInfo r = _recs[i];
            if (r.Src < 0 || r.Src >= _sources.Count)
            {
                problems.Add($"#{i} {r.OsmType}/{r.Id}: источник {r.Src} вне диапазона");
                continue;
            }
            int vLen = _sources[r.Src].Length;
            if (r.Start < 0 || r.Start + r.Count > vLen)
                problems.Add($"#{i} {r.OsmType}/{r.Id} ({r.Category}): " +
                             $"диапазон {r.Start}+{r.Count} вне буфера {vLen} вершин");
            if (_normals != null && r.Src < _normals.Count &&
                _normals[r.Src] is { } nn && nn.Length != 0 && nn.Length != vLen)
                problems.Add($"#{i} {r.OsmType}/{r.Id} ({r.Category}): " +
                             $"нормалей {nn.Length} против {vLen} вершин");
        }
        return problems;
    }

    private List<Vector3[]> _normals; // заполняется отдельно (см. SetNormals)

    /// <summary>Нормали поверхностей — нужны для Grow-подсветки выделения.</summary>
    public void SetNormals(List<Vector3[]> normals) => _normals = normals;

    // ------------------------------------------------------------------
    // Рейкаст-примитивы
    // ------------------------------------------------------------------

    /// <summary>Диагностика: сколько треугольников записи пересекает луч.</summary>
    public int DebugRayHits(OsmPickInfo r, Vector3 o, Vector3 d, out float tNearest)
    {
        tNearest = float.MaxValue;
        if (r.Src < 0 || r.Src >= _sources.Count) return 0;
        Vector3[] v = _sources[r.Src];
        int end = Math.Min(r.Start + r.Count, v.Length);
        int hits = 0;
        for (int i = Math.Max(0, r.Start); i + 2 < end; i += 3)
        {
            float t = RayTriT(o, d, v[i], v[i + 1], v[i + 2]);
            if (t > 0f && t < tNearest) { tNearest = t; hits++; }
        }
        return hits;
    }

    /// <summary>Диагностика: вершины записи строкой (первые N).</summary>
    public string DebugVerts(OsmPickInfo r, int max)
    {
        if (r.Src < 0 || r.Src >= _sources.Count) return "нет источника";
        Vector3[] v = _sources[r.Src];
        var sb = new System.Text.StringBuilder();
        int end = Math.Min(r.Start + r.Count, v.Length);
        for (int i = Math.Max(0, r.Start); i < end && i < r.Start + max; i++)
            sb.Append($"{v[i]:F1} ");
        return sb.ToString();
    }

    private static bool RayAabbT(Vector3 o, Vector3 d, Aabb box, out float tMin)
    {
        tMin = 0f;
        float tMax = float.MaxValue;
        for (int a = 0; a < 3; a++)
        {
            float lo = box.Position[a], hi = lo + box.Size[a];
            if (Math.Abs(d[a]) < 1e-9f)
            {
                if (o[a] < lo || o[a] > hi) return false;
            }
            else
            {
                float t1 = (lo - o[a]) / d[a], t2 = (hi - o[a]) / d[a];
                if (t1 > t2) (t1, t2) = (t2, t1);
                tMin = Math.Max(tMin, t1);
                tMax = Math.Min(tMax, t2);
                if (tMin > tMax) return false;
            }
        }
        return tMax > 0f;
    }

    /// <summary>Мёллер–Трумбор, двусторонний; возвращает t попадания или −1.</summary>
    private static float RayTriT(Vector3 o, Vector3 d, Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 e1 = b - a, e2 = c - a;
        Vector3 p = d.Cross(e2);
        float det = e1.Dot(p);
        if (Math.Abs(det) < 1e-9f) return -1f;
        float inv = 1f / det;
        Vector3 s = o - a;
        float u = s.Dot(p) * inv;
        if (u < 0f || u > 1f) return -1f;
        Vector3 q = s.Cross(e1);
        float v = d.Dot(q) * inv;
        if (v < 0f || u + v > 1f) return -1f;
        float t = e2.Dot(q) * inv;
        return t > 0.01f ? t : -1f;
    }

    /// <summary>Шаговый поиск пересечения луча с рельефом (высотное поле), с уточнением.</summary>
    private const float TerrainMargin = 25f;

    private static float TerrainHitT(TerrainData g, Vector3 o, Vector3 d)
    {
        float extent = g.StepX * (g.W - 1);
        const float maxT = 30000f;
        float t = 2f;
        float prevT = 0f;
        float prevDelta = o.Y - g.SampleClamped(o.X, o.Z);
        if (prevDelta <= 0f) return 0f;

        while (t < maxT)
        {
            Vector3 p = o + d * t;
            if (p.X < -TerrainMargin || p.X > extent + TerrainMargin ||
                p.Z < -TerrainMargin || p.Z > extent + TerrainMargin)
                return float.MaxValue; // луч ушёл за рамку рельефа
            float delta = p.Y - g.SampleClamped(p.X, p.Z);
            if (delta <= 0f)
            {
                // бинарное уточнение между prevT и t
                float lo = prevT, hi = t;
                for (int i = 0; i < 12; i++)
                {
                    float mid = (lo + hi) / 2f;
                    Vector3 m = o + d * mid;
                    delta = m.Y - g.SampleClamped(m.X, m.Z);
                    if (delta <= 0f) hi = mid; else lo = mid;
                }
                return (lo + hi) / 2f;
            }
            prevT = t;
            prevDelta = delta;
            t += Math.Max(3f, t * 0.02f); // шаг растёт с дистанцией
        }
        return float.MaxValue;
    }
}
