using GodotOsmRender;
using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;

/// <summary>
/// Фаза 15.2 «Живой город»: трафик (автомобили, трамваи, речной транспорт)
/// через MultiMesh и анимация ориентиров (колесо обозрения, портовые краны,
/// маяки). Полностью работает на процедурных мешах и разделённых OBJ-группах,
/// а при наличии кастомных моделей в res://props/traffic/ автоматически
/// подхватывает их.
/// </summary>
public static partial class LivingCity
{
    public enum TrafficKind
    {
        Car = 0,
        Tram = 1,
        RiverBoat = 2,
        Bus = 3,
        Trolleybus = 4,
    }

    public readonly struct TrafficSegment
    {
        public readonly TrafficKind Kind;
        public readonly Vector3[] Points;
        public readonly float SpeedMps;
        public readonly float LaneOffset;
        public readonly bool OneWay;
        public readonly float[] ForwardLanes;
        public readonly float[] BackwardLanes;
        public readonly string TurnLanes;

        public TrafficSegment(TrafficKind kind, Vector3[] points,
            float speedMps, float laneOffset, bool oneWay,
            float[] forwardLanes = null, float[] backwardLanes = null,
            string turnLanes = null)
        {
            Kind = kind;
            Points = points;
            SpeedMps = speedMps;
            LaneOffset = laneOffset;
            OneWay = oneWay;
            ForwardLanes = forwardLanes;
            BackwardLanes = backwardLanes;
            TurnLanes = turnLanes;
        }
    }

    public sealed class TrafficPath
    {
        public TrafficKind Kind;
        public Vector3[] Points;
        public float[] CumDist;
        public float TotalLen;
        public float SpeedMps;
        public float LaneOffset;
        public bool OneWay;
        public float[] StopDists;
        public float[] ForwardLanes;
        public float[] BackwardLanes;
        public string TurnLanes;
        public float[] SignalDists;
    }

    private sealed class VehicleState
    {
        public TrafficPath Path;
        public float Dist;
        public float Dir; // +1f или -1f
        public float Speed;
        public Color Color;
        public float DwellTimer;
        public int NextStopIdx;
        public int LaneIdx;
        public float CurLaneOffset;
        public float TargetLaneOffset;
        public float CurSpeed;
        public int NextSignalIdx;
    }

    /// <summary>Управление через GOR_TRAFFIC=1|0 (по умолчанию включено).</summary>
    public static bool Enabled
    {
        get
        {
            string v = System.Environment.GetEnvironmentVariable("GOR_TRAFFIC");
            return string.IsNullOrEmpty(v) || (v != "0" &&
                !v.Equals("false", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static int EnvInt(string name, int defVal)
    {
        string v = System.Environment.GetEnvironmentVariable(name);
        return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture,
            out int n) && n >= 0 ? n : defVal;
    }

    // --- классификаторы подвижных частей OBJ -----------------------------

    public static bool IsWheelRotatingPart(string objName)
    {
        if (string.IsNullOrEmpty(objName)) return false;
        return !(objName.StartsWith("aframe_", StringComparison.OrdinalIgnoreCase) ||
                 objName.StartsWith("pad_", StringComparison.OrdinalIgnoreCase) ||
                 objName.Equals("main_axle", StringComparison.OrdinalIgnoreCase) ||
                 objName.Equals("boarding_deck", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsCraneRotatingPart(string objName)
    {
        if (string.IsNullOrEmpty(objName)) return false;
        return !(objName.StartsWith("bogie_", StringComparison.OrdinalIgnoreCase) ||
                 objName.StartsWith("portal_", StringComparison.OrdinalIgnoreCase) ||
                 objName.Equals("slewing_ring", StringComparison.OrdinalIgnoreCase));
    }

    // --- построение и слияние маршрутов трафика ---------------------------

    public static List<TrafficPath> BuildTrafficPaths(List<TrafficSegment> raw,
        List<Vector3> stopNodes = null)
    {
        var result = new List<TrafficPath>();
        if (raw == null || raw.Count == 0) return result;

        // Группируем по виду транспорта, чтобы не склеивать автодороги с реками.
        foreach (TrafficKind kind in Enum.GetValues<TrafficKind>())
        {
            var pool = new List<TrafficSegment>();
            foreach (var s in raw)
            {
                if (s.Kind == kind && s.Points is { Length: >= 2 })
                    pool.Add(s);
            }
            if (pool.Count == 0) continue;

            var chains = MergeConnectedSegments(pool);
            float minLen = kind == TrafficKind.RiverBoat ? 40f : 25f;
            foreach (var ch in chains)
            {
                var path = CreatePath(kind, ch.Points, ch.SpeedMps,
                    ch.LaneOffset, ch.OneWay, ch.ForwardLanes, ch.BackwardLanes, ch.TurnLanes);
                if (path != null && path.TotalLen >= minLen)
                {
                    if (kind == TrafficKind.Car && stopNodes is { Count: > 0 })
                        path.SignalDists = ProjectSignals(path, stopNodes);
                    result.Add(path);
                }
            }
        }
        return result;
    }

    private static float[] ProjectSignals(TrafficPath path, List<Vector3> stopNodes)
    {
        var dists = new List<float>();
        var pts = path.Points;
        var cum = path.CumDist;
        foreach (var sn in stopNodes)
        {
            float bestSq = 14f * 14f;
            float bestD = -1f;
            for (int i = 1; i < pts.Length; i++)
            {
                float dx = pts[i].X - pts[i - 1].X, dz = pts[i].Z - pts[i - 1].Z;
                float lenSq = dx * dx + dz * dz;
                float t = lenSq > 1e-4f
                    ? Math.Clamp(((sn.X - pts[i - 1].X) * dx + (sn.Z - pts[i - 1].Z) * dz) / lenSq, 0f, 1f)
                    : 0f;
                float px = pts[i - 1].X + dx * t, pz = pts[i - 1].Z + dz * t;
                float ex = sn.X - px, ez = sn.Z - pz;
                float dSq = ex * ex + ez * ez;
                if (dSq < bestSq) { bestSq = dSq; bestD = cum[i - 1] + (cum[i] - cum[i - 1]) * t; }
            }
            if (bestD >= 8f && bestD <= path.TotalLen - 4f)
                dists.Add(bestD);
        }
        if (dists.Count == 0) return null;
        dists.Sort();
        var dedup = new List<float>();
        foreach (float d in dists)
            if (dedup.Count == 0 || d - dedup[^1] >= 25f)
                dedup.Add(d);
        return dedup.ToArray();
    }

    private static List<TrafficSegment> MergeConnectedSegments(
        List<TrafficSegment> pool)
    {
        // Пространственный индекс концов (квантование 1.5 м) для O(N) слияния.
        const float snapSq = 2.25f; // 1.5 м
        var used = new bool[pool.Count];
        var startBuckets = new Dictionary<(int, int), List<int>>();
        var endBuckets = new Dictionary<(int, int), List<int>>();

        static (int, int) Cell(Vector3 p) =>
            ((int)MathF.Floor(p.X / 2f), (int)MathF.Floor(p.Z / 2f));

        for (int i = 0; i < pool.Count; i++)
        {
            var pts = pool[i].Points;
            var cs = Cell(pts[0]);
            if (!startBuckets.TryGetValue(cs, out var ls))
                startBuckets[cs] = ls = new List<int>();
            ls.Add(i);

            var ce = Cell(pts[^1]);
            if (!endBuckets.TryGetValue(ce, out var le))
                endBuckets[ce] = le = new List<int>();
            le.Add(i);
        }

        var outList = new List<TrafficSegment>(pool.Count);
        for (int i = 0; i < pool.Count; i++)
        {
            if (used[i]) continue;
            used[i] = true;

            var s0 = pool[i];
            var pts = new List<Vector3>(s0.Points);
            bool oneWay = s0.OneWay;
            float speed = s0.SpeedMps;
            float lane = s0.LaneOffset;

            // Продление вперёд от конца цепочки.
            for (int hop = 0; hop < 32; hop++)
            {
                Vector3 tail = pts[^1];
                int nextIdx = FindMatch(tail, oneWay, true, pool, used,
                    startBuckets, endBuckets, snapSq, out bool reverse);
                if (nextIdx < 0) break;
                used[nextIdx] = true;
                var np = pool[nextIdx].Points;
                if (!reverse)
                {
                    for (int k = 1; k < np.Length; k++) pts.Add(np[k]);
                }
                else
                {
                    for (int k = np.Length - 2; k >= 0; k--) pts.Add(np[k]);
                }
                if (pool[nextIdx].OneWay) oneWay = true;
            }

            // Продление назад от начала цепочки.
            for (int hop = 0; hop < 32; hop++)
            {
                Vector3 head = pts[0];
                int prevIdx = FindMatch(head, oneWay, false, pool, used,
                    startBuckets, endBuckets, snapSq, out bool reverse);
                if (prevIdx < 0) break;
                used[prevIdx] = true;
                var pp = pool[prevIdx].Points;
                var prefix = new List<Vector3>(pp.Length);
                if (!reverse)
                {
                    for (int k = 0; k < pp.Length - 1; k++) prefix.Add(pp[k]);
                }
                else
                {
                    for (int k = pp.Length - 1; k >= 1; k--) prefix.Add(pp[k]);
                }
                prefix.AddRange(pts);
                pts = prefix;
                if (pool[prevIdx].OneWay) oneWay = true;
            }

            outList.Add(new TrafficSegment(s0.Kind, pts.ToArray(),
                speed, lane, oneWay, s0.ForwardLanes, s0.BackwardLanes, s0.TurnLanes));
        }
        return outList;
    }

    private static int FindMatch(Vector3 anchor, bool chainOneWay,
        bool forwardExt, List<TrafficSegment> pool, bool[] used,
        Dictionary<(int, int), List<int>> startBuckets,
        Dictionary<(int, int), List<int>> endBuckets,
        float snapSq, out bool reverse)
    {
        reverse = false;
        int cx = (int)MathF.Floor(anchor.X / 2f);
        int cz = (int)MathF.Floor(anchor.Z / 2f);
        float bestSq = snapSq;
        int bestIdx = -1;
        bool bestRev = false;

        for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
            {
                var cell = (cx + dx, cz + dz);
                if (forwardExt)
                {
                    // Хвост -> начало другого (прямо) или конец двустороннего (разворот).
                    if (startBuckets.TryGetValue(cell, out var ls))
                    {
                        foreach (int j in ls)
                        {
                            if (used[j]) continue;
                            float d2 = DistXZSq(anchor, pool[j].Points[0]);
                            if (d2 < bestSq) { bestSq = d2; bestIdx = j; bestRev = false; }
                        }
                    }
                    if (!chainOneWay && endBuckets.TryGetValue(cell, out var le))
                    {
                        foreach (int j in le)
                        {
                            if (used[j] || pool[j].OneWay) continue;
                            float d2 = DistXZSq(anchor, pool[j].Points[^1]);
                            if (d2 < bestSq) { bestSq = d2; bestIdx = j; bestRev = true; }
                        }
                    }
                }
                else
                {
                    // Голова <- конец другого (прямо) или начало двустороннего (разворот).
                    if (endBuckets.TryGetValue(cell, out var le))
                    {
                        foreach (int j in le)
                        {
                            if (used[j]) continue;
                            float d2 = DistXZSq(anchor, pool[j].Points[^1]);
                            if (d2 < bestSq) { bestSq = d2; bestIdx = j; bestRev = false; }
                        }
                    }
                    if (!chainOneWay && startBuckets.TryGetValue(cell, out var ls))
                    {
                        foreach (int j in ls)
                        {
                            if (used[j] || pool[j].OneWay) continue;
                            float d2 = DistXZSq(anchor, pool[j].Points[0]);
                            if (d2 < bestSq) { bestSq = d2; bestIdx = j; bestRev = true; }
                        }
                    }
                }
            }
        reverse = bestRev;
        return bestIdx;
    }

    private static float DistXZSq(Vector3 a, Vector3 b)
    {
        float dx = a.X - b.X, dz = a.Z - b.Z;
        return dx * dx + dz * dz;
    }

    private static TrafficPath CreatePath(TrafficKind kind, Vector3[] points,
        float speedMps, float laneOffset, bool oneWay,
        float[] forwardLanes = null, float[] backwardLanes = null,
        string turnLanes = null)
    {
        if (points == null || points.Length < 2) return null;
        var cum = new float[points.Length];
        float total = 0f;
        for (int i = 1; i < points.Length; i++)
        {
            total += points[i - 1].DistanceTo(points[i]);
            cum[i] = total;
        }
        if (total < 1f) return null;
        return new TrafficPath
        {
            Kind = kind,
            Points = points,
            CumDist = cum,
            TotalLen = total,
            SpeedMps = speedMps,
            LaneOffset = laneOffset,
            OneWay = oneWay,
            ForwardLanes = forwardLanes,
            BackwardLanes = backwardLanes,
            TurnLanes = turnLanes,
        };
    }

    /// <summary>Сэмплирует позицию и единичный вектор направления вдоль маршрута.</summary>
    public static Vector3 SamplePath(TrafficPath path, float dist,
        bool reverseDir, out Vector3 forward, float? laneOffsetOverride = null)
    {
        float d = dist % path.TotalLen;
        if (d < 0f) d += path.TotalLen;

        int lo = 0, hi = path.CumDist.Length - 2;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (path.CumDist[mid] <= d) lo = mid;
            else hi = mid - 1;
        }

        float d0 = path.CumDist[lo];
        float d1 = path.CumDist[lo + 1];
        float segLen = MathF.Max(d1 - d0, 1e-4f);
        float t = Math.Clamp((d - d0) / segLen, 0f, 1f);

        Vector3 a = path.Points[lo];
        Vector3 b = path.Points[lo + 1];
        Vector3 pos = a.Lerp(b, t);
        Vector3 dir = b - a;
        if (reverseDir) dir = -dir;
        forward = dir.LengthSquared() > 1e-6f ? dir.Normalized() : Vector3.Forward;

        // Правостороннее смещение по полосе в горизонтальной плоскости.
        float laneOff = laneOffsetOverride ?? path.LaneOffset;
        if (MathF.Abs(laneOff) > 0.01f)
        {
            Vector3 right = new Vector3(-forward.Z, 0f, forward.X);
            if (right.LengthSquared() > 1e-6f)
                pos += right.Normalized() * laneOff;
        }
        return pos;
    }

    /// <summary>Базис транспорта: локальная ось -Z направлена по движению, Y вверх.</summary>
    public static Basis BuildVehicleBasis(Vector3 forward)
    {
        Vector3 fwd = forward.LengthSquared() > 1e-6f
            ? forward.Normalized() : Vector3.Forward;
        Vector3 zAxis = -fwd;
        Vector3 xAxis = Vector3.Up.Cross(zAxis);
        if (xAxis.LengthSquared() < 1e-6f) xAxis = Vector3.Right;
        else xAxis = xAxis.Normalized();
        Vector3 yAxis = zAxis.Cross(xAxis).Normalized();
        return new Basis(xAxis, yAxis, zAxis);
    }

    // --- процедурные стилизованные меши транспорта -----------------------

    private static ArrayMesh _carMeshDay, _carMeshNight;
    private static ArrayMesh _tramMeshDay, _tramMeshNight;
    private static ArrayMesh _boatMeshDay, _boatMeshNight;
    private static ArrayMesh _busMeshDay, _busMeshNight;
    private static ArrayMesh _trolleyMeshDay, _trolleyMeshNight;

    public static ArrayMesh GetVehicleMesh(TrafficKind kind, bool night)
    {
        string objName = kind switch
        {
            TrafficKind.Car => "traffic/car",
            TrafficKind.Tram => "traffic/tram",
            TrafficKind.Bus => "traffic/bus",
            TrafficKind.Trolleybus => "traffic/trolleybus",
            _ => "traffic/riverboat",
        };
        if (ObjLoader.Exists(objName) && ObjLoader.Get(objName) != null)
            return OsmMeshBuilder.GetOrBuildObjArrayMesh(objName);

        return kind switch
        {
            TrafficKind.Car => night
                ? (_carMeshNight ??= BuildCarMesh(true))
                : (_carMeshDay ??= BuildCarMesh(false)),
            TrafficKind.Tram => night
                ? (_tramMeshNight ??= BuildTramMesh(true))
                : (_tramMeshDay ??= BuildTramMesh(false)),
            TrafficKind.Bus => night
                ? (_busMeshNight ??= BuildBusMesh(true, false))
                : (_busMeshDay ??= BuildBusMesh(false, false)),
            TrafficKind.Trolleybus => night
                ? (_trolleyMeshNight ??= BuildBusMesh(true, true))
                : (_trolleyMeshDay ??= BuildBusMesh(false, true)),
            _ => night
                ? (_boatMeshNight ??= BuildRiverBoatMesh(true))
                : (_boatMeshDay ??= BuildRiverBoatMesh(false)),
        };
    }

    private static ArrayMesh BuildCarMesh(bool night)
    {
        // Длина 4.2 м (-Z вперёд), ширина 1.76 м, высота 1.48 м.
        var body = new SurfaceTool();
        body.Begin(Mesh.PrimitiveType.Triangles);
        Color w = Colors.White; // тинтится per-instance цветом кузова
        Box(body, 0f, 0f, 0.22f, 0.78f, 0.86f, 2.05f, w);         // кузов
        Box(body, 0f, 0.25f, 0.78f, 1.38f, 0.72f, 1.02f, w);       // крыша/стойки
        var tire = new Color(0.10f, 0.10f, 0.12f);
        foreach (float sx in new[] { -0.82f, 0.82f })
            foreach (float sz in new[] { -1.32f, 1.32f })
                Box(body, sx, sz, 0.0f, 0.36f, 0.12f, 0.34f, tire);
        var glass = night ? new Color(0.12f, 0.15f, 0.22f) : new Color(0.18f, 0.24f, 0.32f);
        Box(body, 0f, 0.25f, 0.84f, 1.28f, 0.74f, 0.84f, glass);   // остекление
        body.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.42f,
            Metallic = 0.25f,
        });
        ArrayMesh mesh = body.Commit();

        // Светотехника отдельным сурфейсом (эмиссия в сумерки/ночь).
        var lights = new SurfaceTool();
        lights.Begin(Mesh.PrimitiveType.Triangles);
        Color headCol = new Color(1.0f, 0.96f, 0.82f);
        Color tailCol = new Color(0.95f, 0.15f, 0.12f);
        Box(lights, -0.58f, -2.06f, 0.44f, 0.60f, 0.16f, 0.03f, headCol);
        Box(lights, 0.58f, -2.06f, 0.44f, 0.60f, 0.16f, 0.03f, headCol);
        Box(lights, -0.58f, 2.06f, 0.46f, 0.60f, 0.16f, 0.03f, tailCol);
        Box(lights, 0.58f, 2.06f, 0.46f, 0.60f, 0.16f, 0.03f, tailCol);
        lights.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = night,
            Emission = new Color(1.0f, 0.88f, 0.70f),
            EmissionEnergyMultiplier = night ? 2.6f : 0f,
            Roughness = 0.2f,
        });
        AddSurfaceTo(mesh, lights);
        return mesh;
    }

    private static ArrayMesh BuildTramMesh(bool night)
    {
        // Трамвай ~13.2 м длиной, 2.4 м шириной, пантограф до 5.45 м.
        var body = new SurfaceTool();
        body.Begin(Mesh.PrimitiveType.Triangles);
        Color w = Colors.White;
        Color skirt = new Color(0.18f, 0.19f, 0.22f);
        Color roof = new Color(0.78f, 0.78f, 0.80f);
        Box(body, 0f, 0f, 0.28f, 0.95f, 1.18f, 6.5f, w);           // нижний пояс
        Box(body, 0f, 0f, 0.06f, 0.28f, 0.98f, 6.1f, skirt);       // тележки
        Box(body, 0f, 0f, 2.55f, 3.05f, 1.14f, 6.4f, w);           // верхний пояс
        Box(body, 0f, 0f, 3.05f, 3.22f, 0.96f, 6.0f, roof);        // крыша
        // Пантограф до контактного провода (~5.45 м)
        Box(body, 0f, -1.6f, 3.22f, 5.45f, 0.06f, 0.06f, skirt);
        Box(body, 0f, -1.6f, 5.38f, 5.46f, 0.72f, 0.08f, skirt);
        body.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.45f,
            Metallic = 0.15f,
        });
        ArrayMesh mesh = body.Commit();

        // Панорамные окна + фары (ночью тёплый свет салона).
        var win = new SurfaceTool();
        win.Begin(Mesh.PrimitiveType.Triangles);
        Color winCol = night ? new Color(1.0f, 0.82f, 0.48f) : new Color(0.16f, 0.24f, 0.34f);
        Box(win, 0f, 0f, 0.95f, 2.55f, 1.19f, 6.2f, winCol);
        Box(win, 0f, -6.52f, 0.50f, 0.75f, 0.42f, 0.04f, new Color(1f, 0.95f, 0.8f));
        win.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = night,
            Emission = new Color(1.0f, 0.80f, 0.45f),
            EmissionEnergyMultiplier = night ? 1.8f : 0f,
            Roughness = 0.2f,
        });
        AddSurfaceTo(mesh, win);
        return mesh;
    }

    private static ArrayMesh BuildBusMesh(bool night, bool trolleybus)
    {
        // Автобус/троллейбус ~11.2 м длиной, 2.5 м шириной; штанги до 5.55 м.
        var body = new SurfaceTool();
        body.Begin(Mesh.PrimitiveType.Triangles);
        Color w = Colors.White;
        Color skirt = new Color(0.16f, 0.17f, 0.20f);
        Color roof = new Color(0.84f, 0.85f, 0.86f);
        Box(body, 0f, 0f, 0.34f, 1.05f, 1.22f, 5.5f, w);
        Box(body, 0f, 0f, 2.55f, 3.00f, 1.18f, 5.4f, w);
        Box(body, 0f, 0f, 3.00f, 3.12f, 1.04f, 5.1f, roof);
        foreach (float sx in new[] { -1.10f, 1.10f })
            foreach (float sz in new[] { -3.4f, 3.2f })
                Box(body, sx, sz, 0f, 0.48f, 0.15f, 0.46f, skirt);
        if (trolleybus)
        {
            // Две токоприёмные штанги к контактной сети 5.6 м
            Box(body, -0.35f, 1.5f, 3.12f, 5.55f, 0.04f, 0.04f, skirt);
            Box(body, 0.35f, 1.5f, 3.12f, 5.55f, 0.04f, 0.04f, skirt);
        }
        body.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.44f,
            Metallic = 0.15f,
        });
        ArrayMesh mesh = body.Commit();

        var win = new SurfaceTool();
        win.Begin(Mesh.PrimitiveType.Triangles);
        Color winCol = night ? new Color(1.0f, 0.86f, 0.56f) : new Color(0.16f, 0.24f, 0.34f);
        Box(win, 0f, 0f, 1.05f, 2.55f, 1.23f, 5.25f, winCol);
        Box(win, -0.82f, -5.52f, 0.52f, 0.72f, 0.20f, 0.04f, new Color(1f, 0.96f, 0.82f));
        Box(win, 0.82f, -5.52f, 0.52f, 0.72f, 0.20f, 0.04f, new Color(1f, 0.96f, 0.82f));
        Box(win, 0f, -5.52f, 2.65f, 2.90f, 0.75f, 0.04f, new Color(1.0f, 0.65f, 0.15f)); // табло маршрута
        win.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = night,
            Emission = new Color(1.0f, 0.82f, 0.48f),
            EmissionEnergyMultiplier = night ? 1.8f : 0f,
        });
        AddSurfaceTo(mesh, win);
        return mesh;
    }

    private static ArrayMesh BuildRiverBoatMesh(bool night)
    {
        // Речной теплоход/катер ~14 м длиной, 3.5 м шириной.
        var body = new SurfaceTool();
        body.Begin(Mesh.PrimitiveType.Triangles);
        Color hull = Colors.White; // тинтится на белый/тёмно-синий
        Color deck = new Color(0.76f, 0.72f, 0.64f);
        Color navy = new Color(0.16f, 0.24f, 0.38f);
        Box(body, 0f, 0.5f, 0.0f, 0.95f, 1.65f, 5.4f, hull);       // корпус
        Box(body, 0f, -5.6f, 0.1f, 0.95f, 1.05f, 1.2f, hull);      // носовая часть
        Box(body, 0f, 0.2f, 0.95f, 1.08f, 1.58f, 5.2f, deck);      // палуба
        Box(body, 0f, 0.8f, 1.08f, 2.35f, 1.28f, 3.6f, hull);      // салон
        Box(body, 0f, -1.6f, 2.35f, 2.95f, 0.92f, 1.1f, navy);     // рубка
        Box(body, 0f, 0.8f, 2.35f, 3.75f, 0.05f, 0.05f, navy);     // мачта
        body.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.5f,
        });
        ArrayMesh mesh = body.Commit();

        var win = new SurfaceTool();
        win.Begin(Mesh.PrimitiveType.Triangles);
        Color winCol = night ? new Color(1.0f, 0.85f, 0.52f) : new Color(0.18f, 0.28f, 0.38f);
        Box(win, 0f, 0.8f, 1.35f, 2.10f, 1.30f, 3.3f, winCol);
        Box(win, 0f, 0.8f, 3.70f, 3.92f, 0.14f, 0.14f, Colors.White);
        win.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            EmissionEnabled = night,
            Emission = new Color(1.0f, 0.82f, 0.48f),
            EmissionEnergyMultiplier = night ? 2.0f : 0f,
        });
        AddSurfaceTo(mesh, win);
        return mesh;
    }

    private static void AddSurfaceTo(ArrayMesh dst, SurfaceTool st)
    {
        var tmp = st.Commit();
        if (tmp != null && tmp.GetSurfaceCount() > 0)
        {
            dst.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles,
                tmp.SurfaceGetArrays(0));
            dst.SurfaceSetMaterial(dst.GetSurfaceCount() - 1,
                tmp.SurfaceGetMaterial(0));
        }
    }

    private static void Box(SurfaceTool st, float cx, float cz, float y0,
        float y1, float hx, float hz, Color col)
    {
        float x0 = cx - hx, x1 = cx + hx, z0 = cz - hz, z1 = cz + hz;
        void Tri(Vector3 a, Vector3 b, Vector3 c)
        {
            var n = (b - a).Cross(c - a);
            n = n.LengthSquared() > 1e-10f ? n.Normalized() : Vector3.Up;
            st.SetNormal(n); st.SetColor(col); st.AddVertex(a);
            st.SetNormal(n); st.SetColor(col); st.AddVertex(b);
            st.SetNormal(n); st.SetColor(col); st.AddVertex(c);
        }
        Vector3 P(float x, float y, float z) => new(x, y, z);
        Tri(P(x0, y1, z0), P(x0, y1, z1), P(x1, y1, z1));
        Tri(P(x0, y1, z0), P(x1, y1, z1), P(x1, y1, z0));
        Tri(P(x0, y0, z0), P(x1, y0, z1), P(x0, y0, z1));
        Tri(P(x0, y0, z0), P(x1, y0, z0), P(x1, y0, z1));
        Tri(P(x0, y0, z1), P(x1, y0, z1), P(x1, y1, z1));
        Tri(P(x0, y0, z1), P(x1, y1, z1), P(x0, y1, z1));
        Tri(P(x1, y0, z0), P(x0, y0, z0), P(x0, y1, z0));
        Tri(P(x1, y0, z0), P(x0, y1, z0), P(x1, y1, z0));
        Tri(P(x1, y0, z1), P(x1, y0, z0), P(x1, y1, z0));
        Tri(P(x1, y0, z1), P(x1, y1, z0), P(x1, y1, z1));
        Tri(P(x0, y0, z0), P(x0, y0, z1), P(x0, y1, z1));
        Tri(P(x0, y0, z0), P(x0, y1, z1), P(x0, y1, z0));
    }

    // --- рантайм-узел живого города ---------------------------------------

    private static readonly Color[] CarPalette =
    {
        new(0.82f, 0.83f, 0.85f), // серебристый
        new(0.22f, 0.24f, 0.28f), // графитовый
        new(0.92f, 0.92f, 0.90f), // белый
        new(0.16f, 0.24f, 0.40f), // тёмно-синий
        new(0.58f, 0.16f, 0.16f), // бордовый
        new(0.86f, 0.68f, 0.16f), // жёлтый (такси)
        new(0.20f, 0.34f, 0.26f), // тёмно-зелёный
        new(0.46f, 0.42f, 0.36f), // бежево-серый
    };

    private static readonly Color[] TramPalette =
    {
        new(0.74f, 0.16f, 0.16f), // классический красный
        new(0.16f, 0.38f, 0.66f), // синий (Москва)
        new(0.86f, 0.64f, 0.14f), // жёлто-оранжевый
    };

    private static readonly Color[] BoatPalette =
    {
        new(0.92f, 0.93f, 0.95f),
        new(0.20f, 0.32f, 0.48f),
        new(0.75f, 0.24f, 0.20f),
    };

    public static LivingCityNode Mount(OsmMeshBuilder.Result res, Node parent,
        bool night)
    {
        if (res == null || parent == null) return null;

        bool hasTraffic = Enabled && ((res.TrafficPaths is { Count: > 0 }) ||
                          (res.Transit?.Routes is { Count: > 0 }));
        bool hasProps = Enabled && ((res.AnimatedWheels?.Count ?? 0) +
                        (res.AnimatedCranes?.Count ?? 0) +
                        (res.BeaconTops?.Count ?? 0) > 0);
        bool hasPeds = PedsEnabled && ((res.PedPaths is { Count: > 0 }) ||
                       (res.PedHangouts is { Count: > 0 }));
        if (!hasTraffic && !hasProps && !hasPeds) return null;

        var node = new LivingCityNode { Name = "living_city" };
        node.Initialize(res, night);
        parent.AddChild(node);

        GD.Print($"[living] авто:{node.CarCount} автоб:{node.BusCount} тролл:{node.TrolleyCount} " +
                 $"трамв:{node.TramCount} реч:{node.BoatCount} пеш:{node.PedCount} | колеса:{node.WheelCount} " +
                 $"краны:{node.CraneCount} маяки:{node.BeaconCount}");
        return node;
    }

    public sealed partial class LivingCityNode : Node3D
    {
        private readonly List<(MultiMesh Mm, List<VehicleState> States)> _groups = new();
        private readonly List<Node3D> _wheels = new();
        private readonly List<(Node3D Pivot, float Phase)> _cranes = new();
        private readonly List<(OmniLight3D Light, MeshInstance3D Bulb, float Phase, bool Night)> _beacons = new();
        private float _time;

        public int CarCount { get; private set; }
        public int BusCount { get; private set; }
        public int TrolleyCount { get; private set; }
        public int TramCount { get; private set; }
        public int BoatCount { get; private set; }
        public int WheelCount => _wheels.Count;
        public int CraneCount => _cranes.Count;
        public int BeaconCount => _beacons.Count;

        public void Initialize(OsmMeshBuilder.Result res, bool night)
        {
            var cars = SpawnVehicles(res.TrafficPaths, TrafficKind.Car,
                EnvInt("GOR_TRAFFIC_CARS", 220), CarPalette, night, "traffic_cars");
            CarCount = cars;

            var ptPaths = new List<TrafficPath>();
            if (PublicTransit.Enabled && res.Transit?.Routes is { Count: > 0 })
            {
                foreach (var r in res.Transit.Routes)
                {
                    ptPaths.Add(new TrafficPath
                    {
                        Kind = r.Kind switch
                        {
                            PublicTransit.TransitKind.Bus => TrafficKind.Bus,
                            PublicTransit.TransitKind.Trolleybus => TrafficKind.Trolleybus,
                            _ => TrafficKind.Tram,
                        },
                        Points = r.Points,
                        CumDist = r.CumDist,
                        TotalLen = r.TotalLen,
                        SpeedMps = r.SpeedMps,
                        LaneOffset = r.LaneOffset,
                        OneWay = true,
                        StopDists = r.StopDists,
                    });
                }
            }

            var busPalette = new Color[]
            {
                new(0.14f, 0.44f, 0.78f),
                new(0.88f, 0.88f, 0.90f),
                new(0.18f, 0.56f, 0.34f),
            };
            BusCount = SpawnVehicles(ptPaths, TrafficKind.Bus,
                EnvInt("GOR_PT_BUSES", 48), busPalette, night, "pt_buses");
            TrolleyCount = SpawnVehicles(ptPaths, TrafficKind.Trolleybus,
                EnvInt("GOR_PT_TROLLEYS", 24), busPalette, night, "pt_trolleys");

            var tramSource = ptPaths.Exists(p => p.Kind == TrafficKind.Tram) ? ptPaths : res.TrafficPaths;
            var trams = SpawnVehicles(tramSource, TrafficKind.Tram,
                EnvInt("GOR_TRAFFIC_TRAMS", 32), TramPalette, night, "traffic_trams");
            TramCount = trams;

            var boats = SpawnVehicles(res.TrafficPaths, TrafficKind.RiverBoat,
                EnvInt("GOR_TRAFFIC_BOATS", 16), BoatPalette, night, "traffic_boats");
            BoatCount = boats;

            // Вращающиеся колёса обозрения (ступенчатый пивот на оси Y=18.35).
            if (res.AnimatedWheels is { Count: > 0 })
            {
                ArrayMesh wheelMesh = OsmMeshBuilder.GetOrBuildObjArrayMesh(
                    "park/big_wheel#rot");
                if (wheelMesh != null)
                {
                    foreach (Transform3D baseXf in res.AnimatedWheels)
                    {
                        var holder = new Node3D { Transform = baseXf };
                        var pivot = new Node3D { Position = new Vector3(0f, 18.35f, 0f) };
                        var mi = new MeshInstance3D
                        {
                            Mesh = wheelMesh,
                            Position = new Vector3(0f, -18.35f, 0f),
                            VisibilityRangeEnd = 1600f,
                        };
                        pivot.AddChild(mi);
                        holder.AddChild(pivot);
                        AddChild(holder);
                        _wheels.Add(pivot);
                    }
                }
            }

            // Поворачивающиеся стрелы портовых кранов (вокруг Y).
            if (res.AnimatedCranes is { Count: > 0 })
            {
                ArrayMesh craneMesh = OsmMeshBuilder.GetOrBuildObjArrayMesh(
                    "port/crane#rot");
                if (craneMesh != null)
                {
                    int idx = 0;
                    foreach (Transform3D baseXf in res.AnimatedCranes)
                    {
                        var holder = new Node3D { Transform = baseXf };
                        var pivot = new Node3D();
                        pivot.AddChild(new MeshInstance3D
                        {
                            Mesh = craneMesh,
                            VisibilityRangeEnd = 1400f,
                        });
                        holder.AddChild(pivot);
                        AddChild(holder);
                        _cranes.Add((pivot, idx++ * 1.37f));
                    }
                }
            }

            // Мигающие маяки.
            if (res.BeaconTops is { Count: > 0 })
            {
                var bulbMesh = new SphereMesh { Radius = 0.48f, Height = 0.96f };
                int idx = 0;
                foreach (Vector3 top in res.BeaconTops)
                {
                    var mat = new StandardMaterial3D
                    {
                        AlbedoColor = new Color(1.0f, 0.92f, 0.65f),
                        EmissionEnabled = true,
                        Emission = new Color(1.0f, 0.85f, 0.40f),
                        EmissionEnergyMultiplier = night ? 5.0f : 1.5f,
                    };
                    var bulb = new MeshInstance3D
                    {
                        Mesh = bulbMesh,
                        MaterialOverride = mat,
                        Position = top,
                    };
                    AddChild(bulb);
                    var light = new OmniLight3D
                    {
                        Position = top,
                        OmniRange = night ? 45f : 12f,
                        LightEnergy = night ? 6.0f : 0.8f,
                        LightColor = new Color(1.0f, 0.86f, 0.45f),
                        ShadowEnabled = false,
                    };
                    AddChild(light);
                    _beacons.Add((light, bulb, idx++ * 1.9f, night));
                }
            }

            PedObstacles.Reset();   // v0.98: новый мир — чистый индекс стен
            InitPedestrians(res);
            Step(0f);
        }

        private int SpawnVehicles(List<TrafficPath> allPaths, TrafficKind kind,
            int maxCount, Color[] palette, bool night, string nodeName)
        {
            if (maxCount <= 0 || allPaths == null) return 0;
            var paths = new List<TrafficPath>();
            float totalLen = 0f;
            foreach (var p in allPaths)
            {
                if (p.Kind == kind)
                {
                    paths.Add(p);
                    totalLen += p.TotalLen;
                }
            }
            if (paths.Count == 0 || totalLen < 1f) return 0;

            float avgSpacing = kind switch
            {
                TrafficKind.Car => 48f,
                TrafficKind.Tram => 110f,
                _ => 180f,
            };
            int count = Math.Clamp((int)(totalLen / avgSpacing), 1, maxCount);

            // Сортируем длинные магистрали первыми для равномерного покрытия.
            paths.Sort((a, b) => b.TotalLen.CompareTo(a.TotalLen));
            var states = new List<VehicleState>(count);
            for (int i = 0; i < count; i++)
            {
                var path = paths[i % paths.Count];
                uint h = (uint)((i * 2654435761u) ^ ((uint)kind * 97u));
                float frac = ((h & 0xFFFF) / 65536f);
                bool rev = !path.OneWay && ((h >> 16) & 1) == 1;
                float speedScale = 0.88f + ((h >> 17) & 31) / 31f * 0.24f;
                float[] laneArr = rev ? path.BackwardLanes : path.ForwardLanes;
                int laneIdx = laneArr is { Length: > 0 } ? (int)((h >> 22) % (uint)laneArr.Length) : 0;
                float laneOff = laneArr is { Length: > 0 } ? laneArr[laneIdx] : path.LaneOffset;
                float spd = path.SpeedMps * speedScale;
                states.Add(new VehicleState
                {
                    Path = path,
                    Dist = frac * path.TotalLen,
                    Dir = rev ? -1f : 1f,
                    Speed = spd,
                    CurSpeed = spd,
                    LaneIdx = laneIdx,
                    CurLaneOffset = laneOff,
                    TargetLaneOffset = laneOff,
                    Color = palette[h % (uint)palette.Length],
                });
            }

            var mesh = GetVehicleMesh(kind, night);
            if (mesh == null) return 0;

            var mm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                UseColors = true,
                Mesh = mesh,
                InstanceCount = states.Count,
            };
            for (int i = 0; i < states.Count; i++)
                mm.SetInstanceColor(i, states[i].Color);

            AddChild(new MultiMeshInstance3D
            {
                Name = nodeName,
                Multimesh = mm,
                VisibilityRangeEnd = kind == TrafficKind.Car ? 950f : 1500f,
            });
            _groups.Add((mm, states));
            return states.Count;
        }

        public override void _Process(double delta) => Step((float)delta);

        public void Step(float dt)
        {
            _time += dt;

            foreach (var (mm, states) in _groups)
            {
                for (int i = 0; i < states.Count; i++)
                {
                    var st = states[i];
                    // Ф16.8: плавное перестроение по turn:lanes ближе к концу маршрута
                    if (st.Path.Kind == TrafficKind.Car && !string.IsNullOrEmpty(st.Path.TurnLanes) &&
                        st.Dist > st.Path.TotalLen * 0.78f && st.Dir > 0f &&
                        st.Path.ForwardLanes is { Length: >= 2 } fl)
                    {
                        int targetLane = st.Path.TurnLanes.Contains("right") ? fl.Length - 1
                            : st.Path.TurnLanes.Contains("left") ? 0 : st.LaneIdx;
                        st.TargetLaneOffset = fl[Math.Clamp(targetLane, 0, fl.Length - 1)];
                    }
                    st.CurLaneOffset = Mathf.Lerp(st.CurLaneOffset, st.TargetLaneOffset,
                        Math.Clamp(dt * 2.5f, 0f, 1f));

                    // Ф16.8: проверка дистанции до впереди идущего транспорта в той же полосе
                    float desiredSpeed = st.Speed;
                    for (int j = 0; j < states.Count; j++)
                    {
                        if (j == i) continue;
                        var other = states[j];
                        if (other.Path != st.Path || other.Dir != st.Dir || other.LaneIdx != st.LaneIdx)
                            continue;
                        float gap = st.Dir > 0f
                            ? (other.Dist - st.Dist + st.Path.TotalLen) % st.Path.TotalLen
                            : (st.Dist - other.Dist + st.Path.TotalLen) % st.Path.TotalLen;
                        if (gap > 0.1f && gap < 10.5f)
                        {
                            desiredSpeed = MathF.Min(desiredSpeed, other.CurSpeed * 0.6f);
                            if (gap < 6.5f) desiredSpeed = 0f;
                        }
                    }

                    if (st.DwellTimer > 0f)
                    {
                        st.DwellTimer = MathF.Max(0f, st.DwellTimer - dt);
                        st.CurSpeed = 0f;
                    }
                    else
                    {
                        st.CurSpeed = Mathf.Lerp(st.CurSpeed, desiredSpeed, Math.Clamp(dt * 4f, 0f, 1f));
                        float prevDist = st.Dist;
                        st.Dist += st.Dir * st.CurSpeed * dt;
                        if (st.Path.StopDists is { Length: > 0 } stops && st.Dir > 0f)
                        {
                            float targetStop = stops[st.NextStopIdx % stops.Length];
                            if (prevDist < targetStop && st.Dist >= targetStop)
                            {
                                st.Dist = targetStop;
                                st.DwellTimer = 6.0f;
                                st.CurSpeed = 0f;
                                st.NextStopIdx = (st.NextStopIdx + 1) % stops.Length;
                            }
                        }
                        if (st.Path.SignalDists is { Length: > 0 } sigs && st.Dir > 0f)
                        {
                            float targetSig = sigs[st.NextSignalIdx % sigs.Length];
                            if (prevDist < targetSig && st.Dist >= targetSig)
                            {
                                st.NextSignalIdx = (st.NextSignalIdx + 1) % sigs.Length;
                                // Детерминированная фаза светофора/знака stop
                                if (((int)(_time * 0.25f + st.NextSignalIdx) % 3) == 0)
                                {
                                    st.Dist = targetSig;
                                    st.DwellTimer = 3.5f;
                                    st.CurSpeed = 0f;
                                }
                            }
                        }
                        if (st.Dist >= st.Path.TotalLen)
                        {
                            st.Dist -= st.Path.TotalLen;
                            st.NextStopIdx = 0;
                            st.NextSignalIdx = 0;
                        }
                        else if (st.Dist < 0f) st.Dist += st.Path.TotalLen;
                    }

                    Vector3 pos = SamplePath(st.Path, st.Dist, st.Dir < 0f,
                        out Vector3 fwd, st.CurLaneOffset);
                    Basis b = BuildVehicleBasis(fwd);
                    mm.SetInstanceTransform(i, new Transform3D(b, pos));
                }
            }

            StepPedestrians(dt);

            for (int i = 0; i < _wheels.Count; i++)
                _wheels[i].Rotation = new Vector3(0f, 0f, _time * 0.14f);

            for (int i = 0; i < _cranes.Count; i++)
            {
                var (pivot, phase) = _cranes[i];
                pivot.Rotation = new Vector3(0f,
                    MathF.Sin(_time * 0.18f + phase) * 0.55f, 0f);
            }

            for (int i = 0; i < _beacons.Count; i++)
            {
                var (light, bulb, phase, night) = _beacons[i];
                float pulse = 0.25f + 0.75f * (0.5f + 0.5f * MathF.Sin(_time * 2.6f + phase));
                light.LightEnergy = (night ? 7.5f : 1.0f) * pulse;
                if (bulb.MaterialOverride is StandardMaterial3D sm)
                    sm.EmissionEnergyMultiplier = (night ? 5.5f : 1.6f) * pulse;
            }
        }
    }
}
