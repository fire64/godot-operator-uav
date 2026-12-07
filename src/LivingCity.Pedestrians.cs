using GodotOsmRender;
using System;
using System.Collections.Generic;
using Godot;

public static partial class LivingCity
{
    public enum PedHangoutKind
    {
        BusStop = 0,
        Bench = 1,
    }

    public readonly struct PedestrianSegment
    {
        public readonly Vector3[] Points;
        public readonly bool IsCrossing;

        public PedestrianSegment(Vector3[] points, bool isCrossing = false)
        {
            Points = points;
            IsCrossing = isCrossing;
        }
    }

    public readonly struct PedHangout
    {
        public readonly Vector3 Pos;
        public readonly Vector3 Forward;
        public readonly PedHangoutKind Kind;

        public PedHangout(Vector3 pos, Vector3 forward, PedHangoutKind kind)
        {
            Pos = pos;
            Forward = forward;
            Kind = kind;
        }
    }

    /// <summary>Управление пешеходами через GOR_PEDS=1|0 (по умолчанию включено).</summary>
    public static bool PedsEnabled
    {
        get
        {
            string v = System.Environment.GetEnvironmentVariable("GOR_PEDS");
            return string.IsNullOrEmpty(v) || (v != "0" &&
                !v.Equals("false", StringComparison.OrdinalIgnoreCase));
        }
    }

    public static List<TrafficPath> BuildPedestrianPaths(
        List<PedestrianSegment> raw, List<Vector3> pedSignals = null)
    {
        var result = new List<TrafficPath>();
        if (raw == null || raw.Count == 0) return result;

        var segs = new List<TrafficSegment>(raw.Count);
        foreach (var s in raw)
        {
            if (s.Points is { Length: >= 2 })
                segs.Add(new TrafficSegment(TrafficKind.Car, s.Points, 1.35f, 0f, false));
        }
        if (segs.Count == 0) return result;

        var chains = MergeConnectedSegments(segs);
        foreach (var ch in chains)
        {
            var path = CreatePath(TrafficKind.Car, ch.Points, 1.35f, 0f, false);
            if (path != null && path.TotalLen >= 12f)
            {
                if (pedSignals is { Count: > 0 })
                    path.SignalDists = ProjectPedSignals(path, pedSignals);
                result.Add(path);
            }
        }
        return result;
    }

    private static float[] ProjectPedSignals(TrafficPath path, List<Vector3> sigs)
    {
        var dists = new List<float>();
        var pts = path.Points;
        foreach (var s in sigs)
        {
            float bestSq = 10f * 10f;
            float bestD = -1f;
            for (int i = 0; i < pts.Length - 1; i++)
            {
                Vector3 a = pts[i], b = pts[i + 1];
                float dx = b.X - a.X, dz = b.Z - a.Z;
                float len2 = dx * dx + dz * dz;
                if (len2 < 1e-4f) continue;
                float t = Math.Clamp(((s.X - a.X) * dx + (s.Z - a.Z) * dz) / len2, 0f, 1f);
                float px = a.X + t * dx, pz = a.Z + t * dz;
                float d2 = (s.X - px) * (s.X - px) + (s.Z - pz) * (s.Z - pz);
                if (d2 < bestSq)
                {
                    bestSq = d2;
                    bestD = path.CumDist[i] + t * (path.CumDist[i + 1] - path.CumDist[i]);
                }
            }
            if (bestD >= 4f && bestD <= path.TotalLen - 4f)
            {
                bool dup = false;
                foreach (float ex in dists)
                    if (MathF.Abs(ex - bestD) < 18f) { dup = true; break; }
                if (!dup) dists.Add(bestD);
            }
        }
        if (dists.Count == 0) return null;
        dists.Sort();
        return dists.ToArray();
    }

    // --- Процедурные низкополигональные силуэты пешеходов (4 варианта) --------

    private static readonly ArrayMesh[] _pedMeshes = new ArrayMesh[4];

    private static readonly Color[] PedJacketPalette =
    {
        new(0.22f, 0.36f, 0.56f), // синяя куртка
        new(0.68f, 0.24f, 0.22f), // бордовое пальто
        new(0.26f, 0.28f, 0.32f), // графитовый плащ
        new(0.76f, 0.62f, 0.34f), // горчичная куртка
        new(0.24f, 0.46f, 0.36f), // тёмно-зелёная парка
        new(0.84f, 0.84f, 0.86f), // светлая ветровка
        new(0.42f, 0.28f, 0.48f), // сливовое пальто
    };

    public static ArrayMesh GetPedestrianMesh(int variant)
    {
        int v = Math.Clamp(variant, 0, _pedMeshes.Length - 1);
        if (_pedMeshes[v] != null) return _pedMeshes[v];
        _pedMeshes[v] = BuildPedestrianMesh(v);
        return _pedMeshes[v];
    }

    private static ArrayMesh BuildPedestrianMesh(int variant)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        Color coatCol = new Color(0.95f, 0.95f, 0.95f);
        Color pantsCol = variant switch
        {
            1 => new Color(0.18f, 0.22f, 0.30f),
            2 => new Color(0.24f, 0.24f, 0.26f),
            _ => new Color(0.20f, 0.22f, 0.26f),
        };
        Color skinCol = new Color(0.88f, 0.72f, 0.62f);
        Color hairCol = variant switch
        {
            1 => new Color(0.55f, 0.40f, 0.26f),
            2 => new Color(0.15f, 0.12f, 0.10f),
            _ => new Color(0.26f, 0.20f, 0.16f),
        };

        // Ноги (слегка разведены в шаге по Z)
        Box(st, -0.09f, 0.04f, 0.0f, 0.78f, 0.065f, 0.07f, pantsCol);
        Box(st, 0.09f, -0.04f, 0.0f, 0.78f, 0.065f, 0.07f, pantsCol);

        // Торс / пальто / куртка
        float torsoY0 = variant == 1 ? 0.64f : 0.78f;
        float torsoY1 = 1.42f;
        float torsoHx = variant == 2 ? 0.21f : 0.19f;
        Box(st, 0f, 0f, torsoY0, torsoY1, torsoHx, 0.11f, coatCol);

        // Руки
        Box(st, -torsoHx - 0.055f, -0.02f, 0.80f, 1.36f, 0.05f, 0.055f, coatCol);
        Box(st, torsoHx + 0.055f, 0.02f, 0.80f, 1.36f, 0.05f, 0.055f, coatCol);

        // Рюкзак у варианта 3
        if (variant == 3)
            Box(st, 0f, 0.16f, 0.95f, 1.29f, 0.13f, 0.06f, new Color(0.32f, 0.34f, 0.38f));

        // Голова + волосы
        Box(st, 0f, 0f, 1.43f, 1.64f, 0.09f, 0.095f, skinCol);
        Box(st, 0f, 0.01f, 1.60f, 1.67f, 0.095f, 0.10f, hairCol);

        st.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            Roughness = 0.85f,
        });
        return st.Commit();
    }

    private sealed class PedState
    {
        public TrafficPath Path;
        public float Dist;
        public float Dir;
        public float Speed;
        public float DwellTimer;
        public int NextSignalIdx;
        public float Phase;
    }

    private sealed class HangoutPed
    {
        public Vector3 Pos;
        public float Yaw;
        public float Phase;
    }

    public sealed partial class LivingCityNode
    {
        private readonly List<(MultiMesh Mm, List<PedState> States)> _pedGroups = new();
        private MultiMesh _hangoutMm;
        private readonly List<HangoutPed> _hangoutPeds = new();

        public int PedCount { get; private set; }

        private void InitPedestrians(OsmMeshBuilder.Result res)
        {
            if (!PedsEnabled) return;
            int totalBudget = EnvInt("GOR_PED_COUNT", 260);
            if (totalBudget <= 0) return;

            int spawned = 0;

            // 1. Ходячие пешеходы по тротуарам и пешеходным дорожкам
            if (res.PedPaths is { Count: > 0 })
            {
                int walkTarget = Math.Min(totalBudget, Math.Max(12, res.PedPaths.Count * 3));
                int perVariant = Math.Max(1, walkTarget / 4);
                var paths = new List<TrafficPath>(res.PedPaths);
                paths.Sort((a, b) => b.TotalLen.CompareTo(a.TotalLen));

                for (int v = 0; v < 4; v++)
                {
                    var states = new List<PedState>(perVariant);
                    for (int i = 0; i < perVariant && spawned < totalBudget; i++)
                    {
                        int gi = v * perVariant + i;
                        var path = paths[gi % paths.Count];
                        uint h = (uint)((gi * 2654435761u) ^ 0x517cc1b7u);
                        float frac = (h & 0xFFFF) / 65536f;
                        bool rev = ((h >> 16) & 1) == 1;
                        float spd = 1.10f + ((h >> 17) & 31) / 31f * 0.50f;
                        states.Add(new PedState
                        {
                            Path = path,
                            Dist = frac * path.TotalLen,
                            Dir = rev ? -1f : 1f,
                            Speed = spd,
                            Phase = (h & 255) * 0.05f,
                        });
                        spawned++;
                    }
                    if (states.Count == 0) continue;

                    var mesh = GetPedestrianMesh(v);
                    if (mesh == null) continue;
                    var mm = new MultiMesh
                    {
                        TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                        UseColors = true,
                        Mesh = mesh,
                        InstanceCount = states.Count,
                    };
                    for (int i = 0; i < states.Count; i++)
                    {
                        uint hc = (uint)((i * 2246822519u) + (uint)v * 31u);
                        mm.SetInstanceColor(i, PedJacketPalette[hc % (uint)PedJacketPalette.Length]);
                    }
                    AddChild(new MultiMeshInstance3D
                    {
                        Name = $"peds_walk_{v}",
                        Multimesh = mm,
                        VisibilityRangeEnd = 420f,
                    });
                    _pedGroups.Add((mm, states));
                }
            }

            // 2. Стоячие группы у остановок и скамеек
            if (res.PedHangouts is { Count: > 0 })
            {
                int hangBudget = Math.Min(90, res.PedHangouts.Count * 2);
                for (int i = 0; i < res.PedHangouts.Count && _hangoutPeds.Count < hangBudget; i++)
                {
                    var ho = res.PedHangouts[i];
                    uint h = (uint)(i * 2654435761u);
                    int nInGroup = ho.Kind == PedHangoutKind.BusStop
                        ? 1 + (int)(h % 3)
                        : 1 + (int)(h % 2);
                    float baseYaw = MathF.Atan2(-ho.Forward.X, -ho.Forward.Z);
                    for (int k = 0; k < nInGroup && _hangoutPeds.Count < hangBudget; k++)
                    {
                        uint hk = h ^ (uint)(k * 374761393u);
                        float ang = ((hk & 255) / 255f) * MathF.Tau;
                        float rad = 0.55f + ((hk >> 8) & 63) / 63f * 0.95f;
                        Vector3 p = ho.Pos + new Vector3(MathF.Cos(ang) * rad, 0f, MathF.Sin(ang) * rad);
                        if (PedObstacles.Blocked(p.X, p.Z)) continue;   // v0.98: не в стене
                        float yaw = baseYaw + (((hk >> 16) & 63) / 63f - 0.5f) * 0.7f;
                        _hangoutPeds.Add(new HangoutPed
                        {
                            Pos = p,
                            Yaw = yaw,
                            Phase = (hk & 255) * 0.04f,
                        });
                    }
                }
                if (_hangoutPeds.Count > 0)
                {
                    var mesh = GetPedestrianMesh(1);
                    if (mesh != null)
                    {
                        _hangoutMm = new MultiMesh
                        {
                            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                            UseColors = true,
                            Mesh = mesh,
                            InstanceCount = _hangoutPeds.Count,
                        };
                        for (int i = 0; i < _hangoutPeds.Count; i++)
                        {
                            uint hc = (uint)(i * 1597334677u);
                            _hangoutMm.SetInstanceColor(i, PedJacketPalette[hc % (uint)PedJacketPalette.Length]);
                        }
                        AddChild(new MultiMeshInstance3D
                        {
                            Name = "peds_hangout",
                            Multimesh = _hangoutMm,
                            VisibilityRangeEnd = 360f,
                        });
                        spawned += _hangoutPeds.Count;
                    }
                }
            }

            PedCount = spawned;
        }

        private void StepPedestrians(float dt)
        {
            foreach (var (mm, states) in _pedGroups)
            {
                for (int i = 0; i < states.Count; i++)
                {
                    var st = states[i];
                    float prevDist = st.Dist;   // v0.98: для отката у стены
                    bool walking = true;
                    if (st.DwellTimer > 0f)
                    {
                        st.DwellTimer = MathF.Max(0f, st.DwellTimer - dt);
                        walking = false;
                    }
                    else
                    {
                        st.Dist += st.Dir * st.Speed * dt;
                        if (st.Path.SignalDists is { Length: > 0 } sigs && st.Dir > 0f)
                        {
                            float targetSig = sigs[st.NextSignalIdx % sigs.Length];
                            if (prevDist < targetSig && st.Dist >= targetSig)
                            {
                                st.NextSignalIdx = (st.NextSignalIdx + 1) % sigs.Length;
                                if (((int)(_time * 0.25f + st.NextSignalIdx) % 3) == 0)
                                {
                                    st.Dist = targetSig;
                                    st.DwellTimer = 4.0f;
                                    walking = false;
                                }
                            }
                        }
                        if (st.Dist >= st.Path.TotalLen)
                        {
                            st.Dist -= st.Path.TotalLen;
                            st.NextSignalIdx = 0;
                        }
                        else if (st.Dist < 0f) st.Dist += st.Path.TotalLen;
                    }

                    Vector3 pos = SamplePath(st.Path, st.Dist, st.Dir < 0f, out Vector3 fwd);
                    // v0.98 (17.3): стены зданий — разворот вместо прохода сквозь
                    if (PedObstacles.Blocked(pos.X, pos.Z))
                    {
                        st.Dist = prevDist;
                        st.Dir = -st.Dir;
                        st.NextSignalIdx = 0;
                        pos = SamplePath(st.Path, st.Dist, st.Dir < 0f, out fwd);
                    }
                    if (walking)
                        pos.Y += MathF.Abs(MathF.Sin(_time * 6.5f + st.Phase)) * 0.035f;
                    Basis b = BuildVehicleBasis(fwd);
                    mm.SetInstanceTransform(i, new Transform3D(b, pos));
                }
            }

            if (_hangoutMm != null)
            {
                for (int i = 0; i < _hangoutPeds.Count; i++)
                {
                    var hp = _hangoutPeds[i];
                    float sway = MathF.Sin(_time * 1.1f + hp.Phase) * 0.06f;
                    Basis b = Basis.FromEuler(new Vector3(0f, hp.Yaw + sway, 0f));
                    _hangoutMm.SetInstanceTransform(i, new Transform3D(b, hp.Pos));
                }
            }
        }
    }
}
