using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>Плоская точка в мировых координатах сцены (x — восток, z — юг), метры.</summary>
public readonly record struct P2(double X, double Z);

/// <summary>
/// Плоская геометрия для этапа 3: клиппинг колец по рамке (Sutherland–Hodgman),
/// уплотнение рёбер, попадание точки в кольцо и триангуляция полигона
/// с дырками (порт алгоритма earcut, без z-order/хэша).
///
/// Конвенция ориентации (всяду в этом файле): кольцо с положительным
/// шнурком (Σ x_i·z_{i+1} − x_{i+1}·z_i > 0) — «clockwise на экране»
/// (x — восток, z — юг) — и его треугольники смотрят вверх в Godot
/// (см. MeshBuilder). Внешние кольца нормализуются к положительной
/// ориентации, дырки — к отрицательной.
/// </summary>
public static class PolyMath
{
    public const double Eps = 1e-9;

    // ------------------------------------------------------------------
    // Базовые операции
    // ------------------------------------------------------------------

    /// <summary>Удвоенная знаковая площадь кольца. >0 — «clockwise на экране».</summary>
    public static double Shoelace(List<P2> ring)
    {
        double s = 0;
        for (int i = 0; i < ring.Count; i++)
        {
            P2 a = ring[i], b = ring[(i + 1) % ring.Count];
            s += a.X * b.Z - b.X * a.Z;
        }
        return s;
    }

    /// <summary>Знаковый крест (b−a)×(c−a) в плоскости (x,z).</summary>
    public static double Cross(P2 a, P2 b, P2 c) =>
        (b.X - a.X) * (c.Z - a.Z) - (b.Z - a.Z) * (c.X - a.X);

    /// <summary>Центроид (среднее вершин; для колец OSM этого достаточно).</summary>
    public static P2 Centroid(List<P2> ring)
    {
        double x = 0, z = 0;
        foreach (P2 p in ring) { x += p.X; z += p.Z; }
        int n = Math.Max(ring.Count, 1);
        return new P2(x / n, z / n);
    }

    /// <summary>Попадание точки в кольцо (even-odd лучом по +X).</summary>
    public static bool PointInRing(P2 p, List<P2> ring)
    {
        bool inside = false;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            P2 a = ring[j], b = ring[i];
            if ((b.Z > p.Z) != (a.Z > p.Z) &&
                p.X < (a.X - b.X) * (p.Z - b.Z) / (a.Z - b.Z) + b.X)
                inside = !inside;
        }
        return inside;
    }

    /// <summary>
    /// Уплотняет замкнутое кольцо: рёбра длиннее maxSeg делятся,
    /// чтобы поверхность following-рельефа не провисала.
    /// </summary>
    public static List<P2> Densify(List<P2> ring, double maxSeg)
    {
        var res = new List<P2>(ring.Count * 2);
        int n = ring.Count;
        for (int i = 0; i < n; i++)
        {
            P2 a = ring[i], b = ring[(i + 1) % n];
            res.Add(a);
            double len = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Z - a.Z) * (b.Z - a.Z));
            int k = (int)Math.Ceiling(len / maxSeg);
            if (k > 1 && len > 1e-9)
            {
                for (int s = 1; s < k; s++)
                {
                    double t = s / (double)k;
                    res.Add(new P2(a.X + (b.X - a.X) * t, a.Z + (b.Z - a.Z) * t));
                }
            }
        }
        return res;
    }

    // ------------------------------------------------------------------
    // Клиппинг кольца прямоугольником (Sutherland–Hodgman)
    // ------------------------------------------------------------------

    /// <summary>Обрезает кольцо по прямоугольнику. Пустой результат — если кольцо целиком вне.</summary>
    public static List<P2> ClipToRect(
        List<P2> ring, double minX, double minZ, double maxX, double maxZ)
    {
        List<P2> poly = ring;
        poly = ClipHalf(poly, p => p.X - minX);
        poly = ClipHalf(poly, p => maxX - p.X);
        poly = ClipHalf(poly, p => p.Z - minZ);
        poly = ClipHalf(poly, p => maxZ - p.Z);
        return CleanupRing(poly);
    }

    private static List<P2> ClipHalf(List<P2> poly, Func<P2, double> dist)
    {
        if (poly.Count == 0) return poly;
        var res = new List<P2>(poly.Count);
        for (int i = 0; i < poly.Count; i++)
        {
            P2 a = poly[i], b = poly[(i + 1) % poly.Count];
            double da = dist(a), db = dist(b);
            bool inA = da >= 0, inB = db >= 0;
            if (inA) res.Add(a);
            if (inA != inB)
            {
                double t = da / (da - db);
                res.Add(new P2(a.X + (b.X - a.X) * t, a.Z + (b.Z - a.Z) * t));
            }
        }
        return res;
    }

    /// <summary>Убирает дубли подряд и совпадающую последнюю точку; дегенераты → пусто.</summary>
    public static List<P2> CleanupRing(List<P2> ring)
    {
        var res = new List<P2>(ring.Count);
        foreach (P2 p in ring)
            if (res.Count == 0 ||
                Math.Abs(p.X - res[^1].X) > Eps || Math.Abs(p.Z - res[^1].Z) > Eps)
                res.Add(p);
        if (res.Count > 1 &&
            Math.Abs(res[0].X - res[^1].X) <= Eps &&
            Math.Abs(res[0].Z - res[^1].Z) <= Eps)
            res.RemoveAt(res.Count - 1);
        if (res.Count < 3 || Math.Abs(Shoelace(res)) < 1e-6)
            return new List<P2>();
        return res;
    }

    // ------------------------------------------------------------------
    // Триангуляция полигона с дырками (порт earcut)
    // ------------------------------------------------------------------

    private sealed class Node
    {
        public int I;              // индекс вершины в выходном списке verts
        public double X, Z;
        public Node Prev, Next;
        public bool Steiner;       // копии-мосты, которые нельзя схлопывать
        public Node(int i, double x, double z) { I = i; X = x; Z = z; }
    }

    /// <summary>
    /// Триангулирует полигон с дырками. Возвращает плоский список индексов
    /// (тройками) в out verts. Плохой полигон → пустой список.
    /// </summary>
    public static List<int> Triangulate(
        List<P2> outerIn, List<List<P2>> holesIn, out List<P2> verts)
    {
        verts = new List<P2>();

        var outer = CleanupRing(outerIn);
        if (outer.Count < 3) return new List<int>();
        if (Shoelace(outer) < 0) outer.Reverse();

        var holes = new List<List<P2>>();
        if (holesIn != null)
        {
            foreach (List<P2> h in holesIn)
            {
                var c = CleanupRing(h);
                if (c.Count < 3) continue;
                if (Shoelace(c) > 0) c.Reverse();
                holes.Add(c);
            }
        }

        // Индексы: сначала внешнее кольцо, затем дырки в порядке обработки.
        int idx = 0;
        foreach (P2 p in outer) verts.Add(p);
        idx = outer.Count;
        var holeStart = new List<int>(holes.Count);
        foreach (List<P2> h in holes)
        {
            holeStart.Add(idx);
            foreach (P2 p in h) verts.Add(p);
            idx += h.Count;
        }

        Node outerNode = LinkedRing(outer, 0);
        var holeNodes = new List<Node>(holes.Count);
        for (int k = 0; k < holes.Count; k++)
            holeNodes.Add(Leftmost(LinkedRing(holes[k], holeStart[k])));

        // Дырки вшиваются слева направо (как в earcut).
        holeNodes.Sort((a, b) =>
        {
            int c = a.X.CompareTo(b.X);
            return c != 0 ? c : a.Z.CompareTo(b.Z);
        });
        foreach (Node hn in holeNodes)
            EliminateHole(hn, outerNode);

        outerNode = FilterPoints(outerNode, outerNode.Next);

        // Контроль полноты: корректная триангуляция связного кольца из N узлов
        // (с учётом мостовых дублей дырок) даёт ровно N − 2 треугольников.
        // Недобор — результат негоден, вызывающий код уходит в веерный фолбэк.
        int nodes = CountRing(outerNode);

        var tris = new List<int>();
        EarcutLinked(outerNode, tris);
        if (tris.Count < 3 * (nodes - 2))
            return new List<int>();
        return tris;
    }

    private static int CountRing(Node start)
    {
        int n = 1;
        Node p = start.Next;
        while (p != start) { n++; p = p.Next; }
        return n;
    }

    private static Node LinkedRing(List<P2> ring, int idxBase)
    {
        Node last = null, first = null;
        for (int i = 0; i < ring.Count; i++)
        {
            var n = new Node(idxBase + i, ring[i].X, ring[i].Z);
            if (last == null) { first = last = n; continue; }
            last.Next = n; n.Prev = last; last = n;
        }
        last.Next = first; first.Prev = last;
        return first;
    }

    private static Node Leftmost(Node ring)
    {
        Node m = ring, p = ring.Next;
        while (p != ring)
        {
            if (p.X < m.X || (p.X == m.X && p.Z < m.Z)) m = p;
            p = p.Next;
        }
        return m;
    }

    private static bool Same(P2 a, P2 b) =>
        Math.Abs(a.X - b.X) <= Eps && Math.Abs(a.Z - b.Z) <= Eps;

    private static bool Same(Node a, Node b) => Same(new P2(a.X, a.Z), new P2(b.X, b.Z));

    private static void RemoveNode(Node n)
    {
        n.Next.Prev = n.Prev;
        n.Prev.Next = n.Next;
        // Ссылки не зануляем — earcut тоже оставляет (защита от повторных обходов).
    }

    private static Node FilterPoints(Node start, Node end) =>
        FilterPoints(start, end, out _);

    private static Node FilterPoints(Node start, Node end, out bool removed)
    {
        removed = false;
        if (start == null) return start;
        end ??= start;
        Node p = start;
        bool again;
        do
        {
            again = false;
            if (!p.Steiner &&
                (Same(p, p.Next) || Math.Abs(Cross(new P2(p.Prev.X, p.Prev.Z),
                    new P2(p.X, p.Z), new P2(p.Next.X, p.Next.Z))) < 1e-12))
            {
                RemoveNode(p);
                removed = true;
                p = end = p.Prev;
                if (p == p.Next) break;
                again = true;
            }
            else
            {
                p = p.Next;
            }
        } while (again || p != end);
        return end;
    }

    // --- основной цикл срезания ушей ---

    private static void EarcutLinked(Node ear, List<int> tris)
    {
        if (ear == null) return;
        Node stop = ear;
        bool cured = false;
        while (ear.Prev != ear.Next)
        {
            Node prev = ear.Prev, next = ear.Next;
            if (IsEar(ear))
            {
                tris.Add(prev.I);
                tris.Add(ear.I);
                tris.Add(next.I);
                RemoveNode(ear);
                ear = next;
                stop = next;
                continue;
            }

            // Не ухо — идём дальше; восстановление — только после ПОЛНОГО
            // обхода кольца (ear == stop), семантика актуального earcut:
            // фильтровать (пока удаляет вершины) -> лечить пересечения (один
            // раз) -> splitEarcut и выход. (Ранняя версия порта запускала
            // проходы после трёх подряд неудач — кольца с рефлексными
            // вершинами недотриангулировались.)
            ear = next;
            if (ear != stop) continue;

            ear = FilterPoints(ear, null, out bool filtered);
            if (filtered)
            {
                stop = ear;
                continue;
            }

            if (!cured)
            {
                ear = CureLocalIntersections(ear, tris);
                stop = ear;
                cured = true;
                continue;
            }

            SplitEarcut(ear, tris);
            break;
        }
    }

    private static bool IsEar(Node ear)
    {
        var a = new P2(ear.Prev.X, ear.Prev.Z);
        var b = new P2(ear.X, ear.Z);
        var c = new P2(ear.Next.X, ear.Next.Z);
        if (Cross(a, b, c) <= Eps) return false; // не выпуклый

        // Любая другая вершина строго внутри треугольника блокирует ухо
        // (классическое правило; точки на границе не мешают — важно для
        // мостовых дублей дырок).
        double x0 = Math.Min(a.X, Math.Min(b.X, c.X));
        double z0 = Math.Min(a.Z, Math.Min(b.Z, c.Z));
        double x1 = Math.Max(a.X, Math.Max(b.X, c.X));
        double z1 = Math.Max(a.Z, Math.Max(b.Z, c.Z));

        Node p = ear.Next.Next;
        while (p != ear.Prev)
        {
            if (p.X >= x0 && p.X <= x1 && p.Z >= z0 && p.Z <= z1)
            {
                var q = new P2(p.X, p.Z);
                if (InTriStrict(q, a, b, c)) return false;
            }
            p = p.Next;
        }
        return true;
    }

    private static bool InTriStrict(P2 p, P2 a, P2 b, P2 c)
    {
        return Cross(a, b, p) > Eps && Cross(b, c, p) > Eps && Cross(c, a, p) > Eps;
    }

    private static bool PointInTriInclusive(P2 p, P2 a, P2 b, P2 c)
    {
        double s = Cross(a, b, c);
        if (Math.Abs(s) < Eps) return false;
        double d1 = Cross(a, b, p), d2 = Cross(b, c, p), d3 = Cross(c, a, p);
        return s > 0
            ? d1 >= -Eps && d2 >= -Eps && d3 >= -Eps
            : d1 <= Eps && d2 <= Eps && d3 <= Eps;
    }

    private static Node CureLocalIntersections(Node start, List<int> tris)
    {
        // Guard: поздний cure может вырезать сам узел-якорь start, и обход
        // while (p != start) никогда не замкнётся (реальное зависание на
        // плотных кольцах после клиппинга). Ограничиваем число шагов.
        int maxSteps = 4 * CountRing(start) + 16;
        int steps = 0;
        Node p = start;
        do
        {
            if (++steps > maxSteps) break;
            Node a = p.Prev, b = p.Next.Next;
            if (!Same(a, b) &&
                SegsIntersect(new P2(a.X, a.Z), new P2(p.X, p.Z),
                    new P2(p.Next.X, p.Next.Z), new P2(b.X, b.Z)) &&
                LocallyInside(a, b) && LocallyInside(b, a))
            {
                tris.Add(a.I);
                tris.Add(p.I);
                tris.Add(b.I);
                RemoveNode(p);
                RemoveNode(p.Next);
                p = start = b;
            }
            p = p.Next;
        } while (p != start);
        return FilterPoints(p, null);
    }

    private static void SplitEarcut(Node start, List<int> tris)
    {
        int maxSteps = 4 * CountRing(start) + 16;
        int steps = 0;
        Node a = start;
        do
        {
            if (++steps > maxSteps) return; // guard: см. CureLocalIntersections
            Node b = a.Next.Next;
            while (b != a.Prev)
            {
                if (a.I != b.I && IsValidDiagonal(a, b))
                {
                    Node c = SplitPolygon(a, b);
                    FilterPoints(a, a.Next);
                    FilterPoints(c, c.Next);
                    EarcutLinked(a, tris);
                    EarcutLinked(c, tris);
                    return;
                }
                b = b.Next;
            }
            a = a.Next;
        } while (a != start);
    }

    // --- вшивание дырок мостами ---

    private static void EliminateHole(Node hole, Node outerNode)
    {
        Node bridge = FindHoleBridge(hole, outerNode);
        if (bridge == null) return;
        Node nodeReverse = SplitPolygon(bridge, hole);
        FilterPoints(nodeReverse, nodeReverse.Next);
    }

    private static Node FindHoleBridge(Node hole, Node outerNode)
    {
        Node p = outerNode;
        double hx = hole.X, hz = hole.Z;
        double qx = double.NegativeInfinity;
        Node m = null;

        do
        {
            if (hz <= p.Z && hz >= p.Next.Z && p.Next.Z != p.Z)
            {
                double x = p.X + (hz - p.Z) * (p.Next.X - p.X) / (p.Next.Z - p.Z);
                if (x <= hx && x > qx)
                {
                    qx = x;
                    if (x == hx)
                    {
                        if (hz == p.Z) return p;
                        if (hz == p.Next.Z) return p.Next;
                    }
                    m = p.X < p.Next.X ? p : p.Next;
                }
            }
            p = p.Next;
        } while (p != outerNode);

        if (m == null) return null;

        // Ищем видимую вершину в треугольнике (дырка, пересечение, m).
        // earcut: advance-at-top — тело не выполняется для стартового узла,
        // а stop-узел проверяется ровно один раз в конце оборота.
        Node stop = m;
        double mx = m.X, mz = m.Z;
        double tanMin = double.PositiveInfinity;
        p = m;
        do
        {
            p = p.Next;
            var pa = new P2(hz < mz ? hx : qx, hz);
            var pb = new P2(mx, mz);
            var pc = new P2(hz < mz ? qx : hx, hz);
            var pp = new P2(p.X, p.Z);
            if (hx >= p.X && p.X >= mx && hx != p.X && PointInTriInclusive(pp, pa, pb, pc))
            {
                double tan = Math.Abs(hz - p.Z) / (hx - p.X);
                if (LocallyInside(p, hole) &&
                    (tan < tanMin ||
                     (tan == tanMin && (p.X > m.X || (p.X == m.X && SectorContainsSector(m, p))))))
                {
                    m = p;
                    tanMin = tan;
                }
            }
        } while (p != stop);

        return m;
    }

    private static bool SectorContainsSector(Node m, Node p) =>
        Cross(new P2(m.Prev.X, m.Prev.Z), new P2(m.X, m.Z), new P2(p.Prev.X, p.Prev.Z)) > 0 &&
        Cross(new P2(p.Next.X, p.Next.Z), new P2(m.X, m.Z), new P2(m.Next.X, m.Next.Z)) > 0;

    // --- вспомогательные предикаты (конвенция: выпуклый = Cross > 0) ---

    private static bool LocallyInside(Node a, Node b)
    {
        bool convex = Cross(new P2(a.Prev.X, a.Prev.Z), new P2(a.X, a.Z),
            new P2(a.Next.X, a.Next.Z)) > 0;
        var av = new P2(a.X, a.Z);
        var bv = new P2(b.X, b.Z);
        if (convex)
            // earcut: area(a,b,a.next) >= 0 && area(a,a.prev,b) >= 0
            // их area = −2·наш Cross ⇒ >= 0 ⇒ <= 0
            return Cross(av, bv, new P2(a.Next.X, a.Next.Z)) <= Eps &&
                   Cross(av, new P2(a.Prev.X, a.Prev.Z), bv) <= Eps;
        return Cross(av, bv, new P2(a.Prev.X, a.Prev.Z)) <= Eps ||
               Cross(av, new P2(a.Next.X, a.Next.Z), bv) <= Eps;
    }

    /// <summary>Середина диагонали a–b внутри текущего кольца (луч по кольцу).</summary>
    private static bool MiddleInside(Node a, Node b)
    {
        double px = (a.X + b.X) / 2.0, pz = (a.Z + b.Z) / 2.0;
        bool inside = false;
        Node p = a;
        do
        {
            if ((p.Z > pz) != (p.Next.Z > pz) &&
                px < (p.Next.X - p.X) * (pz - p.Z) / (p.Next.Z - p.Z) + p.X)
                inside = !inside;
            p = p.Next;
        } while (p != a);
        return inside;
    }

    private static int Sign(double v) => v > Eps ? 1 : v < -Eps ? -1 : 0;

    private static bool SegsIntersect(P2 p1, P2 q1, P2 p2, P2 q2)
    {
        int o1 = Sign(Cross(p1, q1, p2));
        int o2 = Sign(Cross(p1, q1, q2));
        int o3 = Sign(Cross(p2, q2, p1));
        int o4 = Sign(Cross(p2, q2, q1));
        if (o1 != o2 && o3 != o4) return true;
        if (o1 == 0 && OnSegment(p1, p2, q1)) return true;
        if (o2 == 0 && OnSegment(p1, q2, q1)) return true;
        if (o3 == 0 && OnSegment(p2, p1, q2)) return true;
        if (o4 == 0 && OnSegment(p2, q1, q2)) return true;
        return false;
    }

    private static bool OnSegment(P2 p, P2 q, P2 r) =>
        q.X <= Math.Max(p.X, r.X) && q.X >= Math.Min(p.X, r.X) &&
        q.Z <= Math.Max(p.Z, r.Z) && q.Z >= Math.Min(p.Z, r.Z);

    private static bool IntersectsPolygon(Node a, Node b)
    {
        var av = new P2(a.X, a.Z);
        var bv = new P2(b.X, b.Z);
        Node p = a;
        do
        {
            if (p.I != a.I && p.Next.I != a.I && p.I != b.I && p.Next.I != b.I &&
                SegsIntersect(av, bv, new P2(p.X, p.Z), new P2(p.Next.X, p.Next.Z)))
                return true;
            p = p.Next;
        } while (p != a);
        return false;
    }

    private static bool IsValidDiagonal(Node a, Node b)
    {
        return a.Next.I != b.I && a.Prev.I != b.I && !IntersectsPolygon(a, b) &&
               (LocallyInside(a, b) && LocallyInside(b, a) && MiddleInside(a, b) &&
                (Cross(new P2(a.Prev.X, a.Prev.Z), new P2(a.X, a.Z),
                     new P2(b.Prev.X, b.Prev.Z)) != 0 ||
                 Cross(new P2(a.X, a.Z), new P2(b.Prev.X, b.Prev.Z),
                     new P2(a.X, a.Z)) != 0) &&
                (Cross(new P2(a.Prev.X, a.Prev.Z), new P2(a.X, a.Z),
                     new P2(b.Next.X, b.Next.Z)) != 0 ||
                 Cross(new P2(a.X, a.Z), new P2(b.Next.X, b.Next.Z),
                     new P2(a.X, a.Z)) != 0) ||
                (Same(a, b) &&
                 Cross(new P2(a.Prev.X, a.Prev.Z), new P2(a.X, a.Z),
                     new P2(a.Next.X, a.Next.Z)) < 0 &&
                 Cross(new P2(b.Prev.X, b.Prev.Z), new P2(b.X, b.Z),
                     new P2(b.Next.X, b.Next.Z)) < 0));
    }

    private static Node SplitPolygon(Node a, Node b)
    {
        var a2 = new Node(a.I, a.X, a.Z) { Steiner = true };
        var b2 = new Node(b.I, b.X, b.Z) { Steiner = true };
        Node an = a.Next, bp = b.Prev;

        a.Next = b; b.Prev = a;
        a2.Next = an; an.Prev = a2;
        b2.Next = a2; a2.Prev = b2;
        bp.Next = b2; b2.Prev = bp;
        return b2;
    }
}
