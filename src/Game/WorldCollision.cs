using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace GodotOsmRender;

/// <summary>
/// Простая коллизия мира для дрона: следы зданий из OsmData (полигоны +
/// высота по тегам) в пространственной сетке + рельеф через делегат.
/// Дрон проверяет поверхность под собой и впереди — полноценный рейкаст
/// по 4M вершинам не нужен, а неточные деревья/столбы для игры некритичны.
/// Чистая C#-модель — покрывается самотестом на синтетическом OsmData.
/// </summary>
public sealed class WorldCollision
{
    private const float Cell = 48f;                 // размер ячейки сетки, м

    private readonly Func<float, float, float> _ground;
    private readonly Dictionary<long, List<int>> _cells = new();
    private readonly List<Building> _buildings = new();

    private sealed class Building
    {
        public (float x, float z)[] Poly;
        public float TopY;
        public float MinY;
        public string Name;
        public long WayId;
        public float AreaM2;
    }

    public int BuildingCount => _buildings.Count;

    private readonly Dictionary<long, int> _idxByWay = new();

    public WorldCollision(OsmData osm, OsmGeoFrame frame,
        Func<float, float, float> ground)
    {
        _ground = ground;
        if (osm == null) return;

        foreach (OsmWay w in osm.Ways)
        {
            var tags = w.Tags;
            if (tags == null || w.Geometry == null || w.Geometry.Length < 4) continue;
            if (!tags.ContainsKey("building") && !tags.ContainsKey("building:part"))
                continue;
            // Незамкнутый след — не здание
            var first = w.Geometry[0];
            var last = w.Geometry[^1];
            if (Math.Abs(first[0] - last[0]) > 1e-9 ||
                Math.Abs(first[1] - last[1]) > 1e-9) continue;
            if (IsDegenerateTag(tags)) continue;

            var poly = new (float x, float z)[w.Geometry.Length];
            float minY = float.MaxValue;
            for (int i = 0; i < w.Geometry.Length; i++)
            {
                (float x, float z) = frame.ToWorld(w.Geometry[i][0], w.Geometry[i][1]);
                poly[i] = (x, z);
            }
            foreach (var p in poly)
                minY = MathF.Min(minY, _ground(p.x, p.z));
            float height = ParseHeight(tags);
            var bld = new Building
            {
                Poly = poly,
                MinY = minY,
                TopY = minY + height,
                Name = tags.GetValueOrDefault("name", ""),
                WayId = w.Id,
                AreaM2 = PolyArea(poly),
            };
            _buildings.Add(bld);
            _idxByWay.TryAdd(w.Id, _buildings.Count - 1);
        }

        // Пространственная сетка: bbox следа → ячейки
        for (int i = 0; i < _buildings.Count; i++)
        {
            var b = _buildings[i];
            float minX = float.MaxValue, maxX = float.MinValue;
            float minZ = float.MaxValue, maxZ = float.MinValue;
            foreach (var p in b.Poly)
            {
                minX = MathF.Min(minX, p.x); maxX = MathF.Max(maxX, p.x);
                minZ = MathF.Min(minZ, p.z); maxZ = MathF.Max(maxZ, p.z);
            }
            long c0 = CellKey(minX, minZ), c1 = CellKey(maxX, minZ);
            long c2 = CellKey(minX, maxZ), c3 = CellKey(maxX, maxZ);
            if (c0 == c1 && c0 == c2 && c0 == c3)
            {
                AddToCell(c0, i);
                continue;
            }
            // Диапазон ячеек bbox (здания компактные — обход дешёвый)
            int cx0 = (int)Math.Floor(minX / Cell), cx1 = (int)Math.Floor(maxX / Cell);
            int cz0 = (int)Math.Floor(minZ / Cell), cz1 = (int)Math.Floor(maxZ / Cell);
            cx1 = Math.Min(cx1, cx0 + 16);
            cz1 = Math.Min(cz1, cz0 + 16);
            for (int cx = cx0; cx <= cx1; cx++)
                for (int cz = cz0; cz <= cz1; cz++)
                    AddToCell(((long)cx << 32) ^ (uint)cz, i);
        }
    }

    private static bool IsDegenerateTag(Dictionary<string, string> tags) =>
        tags.GetValueOrDefault("building") is "roof" or "entrance" or "door";

    private void AddToCell(long key, int idx)
    {
        if (!_cells.TryGetValue(key, out var list))
            _cells[key] = list = new List<int>();
        list.Add(idx);
    }

    private static long CellKey(float x, float z) =>
        ((long)MathF.Floor(x / Cell) << 32) ^ (uint)MathF.Floor(z / Cell);

    /// <summary>Высота здания по тегам: height → levels·3.2 → 5 м.
    /// Значения с «м»/мусором парсятся аккуратно (см. самотест).</summary>
    public static float ParseHeight(Dictionary<string, string> tags)
    {
        float h = ParseMeters(tags.GetValueOrDefault("height"));
        if (h < 1.5f) h = 0f;
        if (h <= 0f)
        {
            float lv = ParseMeters(tags.GetValueOrDefault("building:levels"));
            if (lv > 0) h = MathF.Min(lv, 120f) * 3.2f;
        }
        if (h <= 0f) h = 5f;
        return MathF.Min(h, 560f);
    }

    /// <summary>«24», «24.5 м», «24 m» → 24.0; мусор → 0.</summary>
    public static float ParseMeters(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0f;
        s = s.Trim().ToLowerInvariant().Replace("м", "").Replace("m", "").Trim();
        return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v)
            && v > 0f && v < 10000f ? v : 0f;
    }

    /// <summary>Точка (x,z) внутри полигона следа (пересечения рёбер).</summary>
    public static bool PointInPoly((float x, float z)[] poly, float x, float z)
    {
        bool inside = false;
        int n = poly.Length;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            var a = poly[i];
            var b = poly[j];
            if ((a.z > z) != (b.z > z) &&
                x < (b.x - a.x) * (z - a.z) / (b.z - a.z) + a.x)
                inside = !inside;
        }
        return inside;
    }

    /// <summary>Верхняя поверхность в точке: рельеф или крыша здания.
    /// Здание учитывается, если точка в следе и y ниже крыши.
    /// В зоне FPV-пробоины (v0.90) стены цели пропускаются — проверка
    /// ПОЗИЦИОННАЯ (по точке запроса), поэтому не зависит от частоты кадров:
    /// подшаги физики и «взгляд вперёд» видят проём там же, где дрон.</summary>
    public (float top, bool building) SurfaceAt(float x, float z, float y)
    {
        float top = _ground?.Invoke(x, z) ?? 0f;
        bool isBuilding = false;
        if (_cells.TryGetValue(CellKey(x, z), out var list))
        {
            foreach (int i in list)
            {
                var b = _buildings[i];
                if (_ghostActive && b.WayId == _ghostWay &&
                    new Vector2(x - _ghostCenter.X, z - _ghostCenter.Z).Length() < _ghostR)
                    continue;
                if (y > b.TopY + 0.5f) continue;
                if (!PointInPoly(b.Poly, x, z)) continue;
                if (b.TopY > top)
                {
                    top = b.TopY;
                    isBuilding = true;
                }
            }
        }
        return (top, isBuilding);
    }

    /// <summary>Столкнулся ли дрон (радиус 0.5 м) с поверхностью в точке.</summary>
    public bool HitsSurface(Vector3 pos, float clearance = 0.5f)
    {
        var (top, _) = SurfaceAt(pos.X, pos.Z, pos.Y);
        return pos.Y - clearance <= top;
    }

    /// <summary>Сближение по курсу: поверхность на дистанции вперёд (для
    /// предупреждения оператора и авто-стопа в AUTO-режиме).</summary>
    public float AheadSurface(Vector3 pos, Vector3 dir, float dist)
    {
        var (top, _) = SurfaceAt(pos.X + dir.X * dist, pos.Z + dir.Z * dist, pos.Y);
        return top;
    }

    // ------------------------------------------------------------------
    // Боевой блок (v0.89): запросы зданий и руины
    // ------------------------------------------------------------------

    private long _ghostWay;
    private Vector3 _ghostCenter;
    private float _ghostR;
    private bool _ghostActive;

    /// <summary>Зона FPV-пробоины (v0.90): стены цели пропускаются для точек
    /// запроса в радиусе radius от входа — дрон влетает внутрь и взрывается
    /// под крышей. Позиционное правило — честно для подшагов физики.</summary>
    public void SetGhostZone(long wayId, Vector3 center, float radius)
    {
        _ghostWay = wayId;
        _ghostCenter = center;
        _ghostR = radius;
        _ghostActive = true;
    }

    /// <summary>Снять все призраки (завершение боевой миссии).</summary>
    public void ClearGhosts() => _ghostActive = false;

    public bool IsGhost(long wayId) => _ghostActive && _ghostWay == wayId;

    /// <summary>Индекс здания по way-id (−1 — нет).</summary>
    public int IndexOfWay(long wayId) =>
        _idxByWay.TryGetValue(wayId, out int i) ? i : -1;

    /// <summary>Площадь следа по формуле шнурков (м², |знак|).</summary>
    public static float PolyArea((float x, float z)[] poly)
    {
        float a = 0;
        for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
            a += (poly[j].x + poly[i].x) * (poly[j].z - poly[i].z);
        return MathF.Abs(a) * 0.5f;
    }

    /// <summary>Центроид следа.</summary>
    public static (float x, float z) PolyCentroid((float x, float z)[] poly)
    {
        float cx = 0, cz = 0;
        foreach (var p in poly) { cx += p.x; cz += p.z; }
        return (cx / poly.Length, cz / poly.Length);
    }

    /// <summary>Индексы зданий, чей bbox-поиск попадает в круг (x,z,r).
    /// Точная проверка — по следу или близости к нему: возвращает кандидатов
    /// в радиусе r от bbox (дёшево, клеток немного).</summary>
    public List<int> BuildingsNear(float x, float z, float r)
    {
        var res = new List<int>();
        var seen = new HashSet<int>();
        int cx0 = (int)MathF.Floor((x - r) / Cell), cx1 = (int)MathF.Floor((x + r) / Cell);
        int cz0 = (int)MathF.Floor((z - r) / Cell), cz1 = (int)MathF.Floor((z + r) / Cell);
        for (int cx = cx0; cx <= cx1; cx++)
            for (int cz = cz0; cz <= cz1; cz++)
                if (_cells.TryGetValue(((long)cx << 32) ^ (uint)cz, out var list))
                    foreach (int i in list)
                        if (seen.Add(i))
                            res.Add(i);
        return res;
    }

    /// <summary>Информация о здании по индексу (след, крыша, площадь, way-id, имя).</summary>
    public ((float x, float z)[] poly, float topY, float minG, long wayId,
        float area, string name)? BuildingInfo(int idx)
    {
        if (idx < 0 || idx >= _buildings.Count) return null;
        var b = _buildings[idx];
        return (b.Poly, b.TopY, b.MinY, b.WayId, b.AreaM2, b.Name);
    }

    /// <summary>Понизить крышу здания (руина): дрон и боеприпасы взаимодействуют
    /// с обломками, а не с исчезнувшими стенами. Возвращает true — найдено.</summary>
    public bool SetRuinTop(long wayId, float newTop)
    {
        if (!_idxByWay.TryGetValue(wayId, out int i)) return false;
        var b = _buildings[i];
        b.TopY = MathF.Max(b.MinY + 1.5f, newTop);
        return true;
    }

    /// <summary>Быстрый тест точки «в следе здания с индексом idx».</summary>
    public bool PointInBuilding(int idx, float x, float z)
    {
        if (idx < 0 || idx >= _buildings.Count) return false;
        return PointInPoly(_buildings[idx].Poly, x, z);
    }
}
