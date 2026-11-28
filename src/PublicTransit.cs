using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;

namespace GodotOsmRender;

/// <summary>
/// Фаза 16.6 «Общественный транспорт: маршруты и движущийся ПТ»:
/// парсинг route-отношений OSM (route=bus|trolleybus|tram, PT v2),
/// склейка полилиний из членов-way, проекция остановок (5–8 с стоянки)
/// и сбор номеров маршрутов для информационных щитов остановок (16.5).
/// </summary>
public static class PublicTransit
{
    public enum TransitKind
    {
        Bus = 0,
        Trolleybus = 1,
        Tram = 2,
    }

    public sealed class TransitRoute
    {
        public long RelId;
        public TransitKind Kind;
        public string Ref;
        public string Name;
        public Vector3[] Points;
        public float[] CumDist;
        public float TotalLen;
        public float[] StopDists;
        public float SpeedMps;
        public float LaneOffset;
    }

    public sealed class TransitData
    {
        public readonly List<TransitRoute> Routes = new();
        public readonly Dictionary<long, List<string>> StopRoutes = new();
    }

    public static bool Enabled
    {
        get
        {
            string v = System.Environment.GetEnvironmentVariable("GOR_PT");
            return string.IsNullOrEmpty(v) || (v != "0" &&
                !v.Equals("false", StringComparison.OrdinalIgnoreCase));
        }
    }

    public static TransitData BuildTransitData(OsmData osm, TerrainData grid,
        OsmGeoFrame frame, float extent)
    {
        var data = new TransitData();
        if (!Enabled || osm == null || grid == null || osm.Relations == null)
            return data;

        var nodeById = new Dictionary<long, OsmNode>(osm.Nodes.Count);
        foreach (var n in osm.Nodes) nodeById[n.Id] = n;

        var wayById = new Dictionary<long, OsmWay>(osm.Ways.Count);
        foreach (var w in osm.Ways) wayById[w.Id] = w;

        var stopSets = new Dictionary<long, HashSet<string>>();

        foreach (OsmRelation rel in osm.Relations)
        {
            if (rel.Tags == null || rel.Members == null || rel.Members.Count == 0)
                continue;
            if (!rel.Tags.TryGetValue("route", out string routeRaw))
                continue;
            string rType = routeRaw.Trim().ToLowerInvariant();
            TransitKind kind;
            if (rType == "bus") kind = TransitKind.Bus;
            else if (rType == "trolleybus") kind = TransitKind.Trolleybus;
            else if (rType == "tram") kind = TransitKind.Tram;
            else continue;

            string routeRef = rel.Tags.GetValueOrDefault("ref", "").Trim();
            string routeName = rel.Tags.GetValueOrDefault("name", "").Trim();
            string badge = routeRef.Length > 0 ? kind switch
            {
                TransitKind.Trolleybus => "Тб" + routeRef,
                TransitKind.Tram => "Тм" + routeRef,
                _ => routeRef,
            } : "";

            // 1. Собираем узлы остановок маршрута.
            var stopWorld = new List<Vector3>();
            foreach (var mem in rel.Members)
            {
                if (mem.Type != "node" || !nodeById.TryGetValue(mem.Ref, out OsmNode sn))
                    continue;
                string role = (mem.Role ?? "").Trim().ToLowerInvariant();
                bool isStop = role.Contains("stop") || role.Contains("platform") ||
                    (sn.Tags != null && (
                        sn.Tags.GetValueOrDefault("highway") == "bus_stop" ||
                        sn.Tags.GetValueOrDefault("railway") == "tram_stop" ||
                        sn.Tags.ContainsKey("public_transport")));
                if (!isStop) continue;

                var (sx, sz) = frame.ToWorld(sn.Lat, sn.Lon);
                if (sx >= 0f && sz >= 0f && sx <= extent && sz <= extent)
                    stopWorld.Add(new Vector3(sx, 0f, sz));

                if (badge.Length > 0)
                {
                    if (!stopSets.TryGetValue(sn.Id, out var set))
                        stopSets[sn.Id] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    set.Add(badge);
                }
            }

            // 2. Склеиваем way-члены маршрута в связные полилинии.
            var chains = new List<List<Vector3>>();
            List<Vector3> cur = null;

            foreach (var mem in rel.Members)
            {
                if (mem.Type != "way" || !wayById.TryGetValue(mem.Ref, out OsmWay mw))
                    continue;
                string role = (mem.Role ?? "").Trim().ToLowerInvariant();
                if (role.Contains("platform") || mw.Geometry is not { Length: >= 2 })
                    continue;

                var seg = new List<Vector3>(mw.Geometry.Length);
                float lift = kind == TransitKind.Tram ? 0.34f : 0.42f;
                for (int i = 0; i < mw.Geometry.Length; i++)
                {
                    var (wx, wz) = frame.ToWorld(mw.Geometry[i][0], mw.Geometry[i][1]);
                    if (wx < -50f || wz < -50f || wx > extent + 50f || wz > extent + 50f)
                        continue;
                    float wy = grid.SampleClamped(
                        Math.Clamp(wx, 0f, extent),
                        Math.Clamp(wz, 0f, extent)) + lift;
                    seg.Add(new Vector3(wx, wy, wz));
                }
                if (seg.Count < 2) continue;

                if (cur == null)
                {
                    cur = seg;
                    continue;
                }

                Vector3 tail = cur[^1];
                float dFwd = DistXZ(tail, seg[0]);
                float dRev = DistXZ(tail, seg[^1]);
                if (Math.Min(dFwd, dRev) > 85f)
                {
                    if (cur.Count >= 2) chains.Add(cur);
                    cur = seg;
                    continue;
                }
                if (dRev < dFwd) seg.Reverse();
                for (int k = 1; k < seg.Count; k++) cur.Add(seg[k]);
            }
            if (cur is { Count: >= 2 }) chains.Add(cur);

            foreach (var ptsList in chains)
            {
                var pts = ptsList.ToArray();
                var cum = new float[pts.Length];
                float total = 0f;
                for (int i = 1; i < pts.Length; i++)
                {
                    total += pts[i - 1].DistanceTo(pts[i]);
                    cum[i] = total;
                }
                if (total < 60f) continue;

                // Проекция остановок на маршрут с шагом не чаще 25 м.
                var stopDists = new List<float>();
                foreach (var sw in stopWorld)
                {
                    float bestSq = 40f * 40f;
                    float bestD = -1f;
                    for (int i = 1; i < pts.Length; i++)
                    {
                        float d = ProjectDistXZ(sw, pts[i - 1], pts[i], cum[i - 1], cum[i], out float dSq);
                        if (dSq < bestSq) { bestSq = dSq; bestD = d; }
                    }
                    if (bestD >= 5f && bestD <= total - 5f)
                        stopDists.Add(bestD);
                }
                stopDists.Sort();
                var dedupStops = new List<float>();
                foreach (float sd in stopDists)
                    if (dedupStops.Count == 0 || sd - dedupStops[^1] >= 25f)
                        dedupStops.Add(sd);

                data.Routes.Add(new TransitRoute
                {
                    RelId = rel.Id,
                    Kind = kind,
                    Ref = routeRef,
                    Name = routeName,
                    Points = pts,
                    CumDist = cum,
                    TotalLen = total,
                    StopDists = dedupStops.ToArray(),
                    SpeedMps = kind == TransitKind.Tram ? 9.5f : 11.0f,
                    LaneOffset = kind == TransitKind.Tram ? 0f : 1.75f,
                });
            }
        }

        foreach (var kv in stopSets)
        {
            var sorted = new List<string>(kv.Value);
            sorted.Sort(StringComparer.OrdinalIgnoreCase);
            data.StopRoutes[kv.Key] = sorted;
        }

        return data;
    }

    private static float DistXZ(Vector3 a, Vector3 b)
    {
        float dx = a.X - b.X, dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    private static float ProjectDistXZ(Vector3 p, Vector3 a, Vector3 b,
        float cumA, float cumB, out float distSq)
    {
        float dx = b.X - a.X, dz = b.Z - a.Z;
        float lenSq = dx * dx + dz * dz;
        float t = lenSq > 1e-4f
            ? Math.Clamp(((p.X - a.X) * dx + (p.Z - a.Z) * dz) / lenSq, 0f, 1f)
            : 0f;
        float px = a.X + dx * t, pz = a.Z + dz * t;
        float ex = p.X - px, ez = p.Z - pz;
        distSq = ex * ex + ez * ez;
        return cumA + (cumB - cumA) * t;
    }
}
