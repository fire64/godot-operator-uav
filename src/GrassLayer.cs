using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;

namespace GodotOsmRender;

/// <summary>
/// Фаза 9.1 (v0.25): трава-билборды вместо плоского зелёного полигона.
/// Плотность кольцами вокруг поз камеры (референсной в приоритете),
/// проплешины и сухие пятна — value-noise маской, исключения — дороги,
/// парковки, здания, вода, причалы. Чанки 150 м, VisibilityRangeEnd,
/// ветер и дистанционный fade в шейдере. Камни-валуны отдельной
/// мультимешем.
/// v0.68 (баг-фикс «трава не рисуется»): слой строился ОДИН раз вокруг
/// точки спавна (кольца ≤165 м), в полёте дальше пучков не было. Добавлено
/// динамическое следование за камерой (GOR_GRASS_FOLLOW=1 по умолчанию):
/// FollowTick перестраивает слой, когда камера ушла дальше
/// GOR_GRASS_FOLLOW_DIST (90 м), выборка — в фоновом потоке (чистый C#),
/// подмена нод — на главном.
/// </summary>
public static class GrassLayer
{
    // --- Настройка колец плотности (м, пучков на м²) ---
    // Песочница рендерит на llvmpipe (софт-растеризатор): каждый
    // инстанс — дорогие вершинные преобразования в CPU-памяти. Потолок
    // стабильности ~150k пучков (230k+ → SIGKILL/segv на аэро-пресетах,
    // фрустум которого накрывает все чанки). Плотность — к камере.
    private static readonly (float r0, float r1, float density)[] Rings =
    {
        (0f, 35f, 15f),
        (35f, 110f, 2.6f),
        (110f, 165f, 0.8f),
    };
    private const int ChunkSize = 150;
    private const float FadeStart = 125f, FadeEnd = 160f;

    // --- Шейдер ковра: плоский quad на земле (без билборда) ---
    private const string CoverShader = @"
shader_type spatial;
render_mode cull_disabled;

uniform sampler2D cover_tex : source_color, filter_linear_mipmap;
uniform float fade_start = 110.0;
uniform float fade_end = 150.0;

varying vec3 v_wpos;

void vertex() {
    v_wpos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
    float d = length(CAMERA_POSITION_WORLD - v_wpos);
    vec4 c = texture(cover_tex, UV);
    float fade = 1.0 - clamp((d - fade_start) / (fade_end - fade_start), 0.0, 1.0);
    if (c.a * fade < 0.4) discard;
    ALBEDO = c.rgb * (0.78 + 0.22 * c.a);
    ROUGHNESS = 1.0;
}
";

    // --- Шейдер травы: цилиндрический билборд + ветер + fade ---
    // model-space: Godot сам применяет MODEL_MATRIX (= нода × инстанс)
    // к VERTEX после vertex(). Basis инстанса — identity, scale идёт
    // через per-instance COLOR (r=sx, g=sy), dry/tile в b/a.
    // world_vertex_coords НЕ используем: в 4.7 compat он не применяет
    // инстанс-трансформы к входному VERTEX — инстансы «стаканом».
    private const string GrassShader = @"
shader_type spatial;
render_mode cull_disabled;

uniform sampler2D atlas : source_color, filter_linear_mipmap;
uniform float wind_strength = 0.11;
uniform vec2 wind_dir = vec2(0.85, 0.5);
uniform float fade_start = 125.0;
uniform float fade_end = 160.0;

varying vec4 v_custom;
varying vec3 v_wpos;
varying float v_y;

void vertex() {
    vec3 origin = (MODEL_MATRIX * vec4(0.0, 0.0, 0.0, 1.0)).xyz;
    float sx = COLOR.r;
    float sy = COLOR.g;
    float latlen = abs(VERTEX.x) * sx;
    float h = VERTEX.y * sy;
    float relY = clamp(h / max(sy, 0.05), 0.0, 1.0);
    float side = VERTEX.x >= 0.0 ? 1.0 : -1.0;
    vec2 to_cam = CAMERA_POSITION_WORLD.xz - origin.xz;
    float cd_ = length(to_cam);
    to_cam = cd_ > 0.001 ? to_cam / cd_ : vec2(0.0, -1.0);
    vec2 right = vec2(to_cam.y, -to_cam.x);
    float sway = sin(TIME * 1.9 + INSTANCE_CUSTOM.x + origin.x * 0.13 + origin.z * 0.11)
                 * wind_strength * relY * relY;
    VERTEX = vec3(right.x * latlen * side + wind_dir.x * sway,
                  h,
                  right.y * latlen * side + wind_dir.y * sway);
    NORMAL = vec3(0.0, 1.0, 0.0);
    v_wpos = origin + VERTEX;
    v_y = relY;
    v_custom = vec4(INSTANCE_CUSTOM.x, COLOR.b, floor(COLOR.a + 0.5), sy);
}

void fragment() {
    float d = length(CAMERA_POSITION_WORLD - v_wpos);
    vec2 uv = UV;
    uv.x = (uv.x + v_custom.z) * 0.25;
    vec4 c = texture(atlas, uv);
    float fade = 1.0 - clamp((d - fade_start) / (fade_end - fade_start), 0.0, 1.0);
    if (c.a * fade < 0.45) discard;
    vec3 tint = mix(vec3(0.84, 0.90, 0.60), vec3(1.10, 1.02, 0.62), v_custom.y);
    ALBEDO = c.rgb * tint * (0.62 + 0.38 * v_y);
    ROUGHNESS = 1.0;
}
";

    // --- Классы дорог для исключения и их ширины ---
    private static readonly Dictionary<string, float> RoadWidth = new()
    {
        ["motorway"] = 12f, ["motorway_link"] = 8f,
        ["trunk"] = 11f, ["trunk_link"] = 7f,
        ["primary"] = 11f, ["primary_link"] = 7f,
        ["secondary"] = 9.5f, ["secondary_link"] = 6f,
        ["tertiary"] = 8f, ["tertiary_link"] = 5.5f,
        ["residential"] = 7f, ["unclassified"] = 6.5f,
        ["living_street"] = 6f, ["service"] = 4.5f,
        ["pedestrian"] = 4f, ["track"] = 4f,
    };

    private static readonly HashSet<string> GreenLanduse = new()
    {
        "grass", "meadow", "village_green", "recreation_ground",
        "forest", "greenfield", "farmland",
    };

    private struct Ring2 { public List<P2> Poly; public float Margin; }

    private sealed class Excluder
    {
        // сетка 64 м: ключ ячейки → индексы полигонов/дорог
        private readonly Dictionary<long, List<int>> _polyBuckets = new();
        private readonly Dictionary<long, List<int>> _roadBuckets = new();
        public readonly List<(List<P2> ring, float margin)> Polys = new();
        public readonly List<(P2 a, P2 b, float half)> Segs = new();

        private static long CellKey(int cx, int cz) => ((long)cx << 32) ^ (uint)cz;
        private static int CellOf(float v) => (int)Math.Floor(v / 64f);

        public void AddPoly(List<P2> ring, float margin)
        {
            int idx = Polys.Count;
            Polys.Add((ring, margin));
            float minx = float.MaxValue, minz = float.MaxValue,
                  maxx = float.MinValue, maxz = float.MinValue;
            foreach (var p in ring)
            {
                minx = Math.Min(minx, (float)(p.X - margin)); minz = Math.Min(minz, (float)(p.Z - margin));
                maxx = Math.Max(maxx, (float)(p.X + margin)); maxz = Math.Max(maxz, (float)(p.Z + margin));
            }
            for (int cx = CellOf(minx); cx <= CellOf(maxx); cx++)
                for (int cz = CellOf(minz); cz <= CellOf(maxz); cz++)
                {
                    var k = CellKey(cx, cz);
                    if (!_polyBuckets.TryGetValue(k, out var l))
                        _polyBuckets[k] = l = new List<int>();
                    l.Add(idx);
                }
        }

        public void AddSeg(P2 a, P2 b, float half)
        {
            int idx = Segs.Count;
            Segs.Add((a, b, half));
            float minx = (float)Math.Min(a.X, b.X) - half, minz = (float)Math.Min(a.Z, b.Z) - half;
            float maxx = (float)Math.Max(a.X, b.X) + half, maxz = (float)Math.Max(a.Z, b.Z) + half;
            for (int cx = CellOf(minx); cx <= CellOf(maxx); cx++)
                for (int cz = CellOf(minz); cz <= CellOf(maxz); cz++)
                {
                    var k = CellKey(cx, cz);
                    if (!_roadBuckets.TryGetValue(k, out var l))
                        _roadBuckets[k] = l = new List<int>();
                    l.Add(idx);
                }
        }

        public bool Blocked(P2 p)
        {
            var k = CellKey(CellOf((float)p.X), CellOf((float)p.Z));
            if (_polyBuckets.TryGetValue(k, out var pl))
                foreach (int i in pl)
                {
                    var (ring, margin) = Polys[i];
                    // margin: точка внутри кольца или близко к его краю —
                    // проверяем расстояние до рёбер для точек вне кольца
                    if (PolyMath.PointInRing(p, ring)) return true;
                    if (margin <= 0f) continue;
                    for (int s = 0; s < ring.Count; s++)
                    {
                        var a = ring[s];
                        var b = ring[(s + 1) % ring.Count];
                        if (SegDist(p, a, b) < margin) return true;
                    }
                }
            if (_roadBuckets.TryGetValue(k, out var rl))
                foreach (int i in rl)
                {
                    var (a, b, half) = Segs[i];
                    if (SegDist(p, a, b) < half) return true;
                }
            return false;
        }

        public static float SegDist(P2 p, P2 a, P2 b)
        {
            float dx = (float)(b.X - a.X), dz = (float)(b.Z - a.Z);
            float len2 = dx * dx + dz * dz;
            float t = len2 > 1e-9f
                ? Math.Clamp(((float)(p.X - a.X) * dx + (float)(p.Z - a.Z) * dz) / len2, 0f, 1f)
                : 0f;
            float px = (float)(a.X + dx * t) - (float)p.X, pz = (float)(a.Z + dz * t) - (float)p.Z;
            return MathF.Sqrt(px * px + pz * pz);
        }
    }

    // --- детерминированный RNG (локальный для выборки — v0.68:
    // выборка может идти в фоновом потоке, общий static нельзя) ---
    private static float RndL(ref uint state)
    {
        state = state * 747796405u + 2891336453u;
        uint r = state;
        r = ((r >> ((int)(r >> 28) + 4)) ^ r) * 277803737u;
        r = (r >> 22) ^ r;
        return r / 4294967296f;
    }

    // --- value noise (маска плотности/сухости) ---
    private static float Hash2(int x, int z)
    {
        uint h = (uint)(x * 374761393 + z * 668265263);
        h = (h ^ (h >> 13)) * 1274126177u;
        return ((h ^ (h >> 16)) & 0xFFFF) / 65535f;
    }
    private static float VNoise(float x, float z, float scale)
    {
        float fx = x / scale, fz = z / scale;
        int ix = (int)Math.Floor(fx), iz = (int)Math.Floor(fz);
        float tx = fx - ix, tz = fz - iz;
        tx = tx * tx * (3 - 2 * tx); tz = tz * tz * (3 - 2 * tz);
        float a = Hash2(ix, iz), b = Hash2(ix + 1, iz);
        float c = Hash2(ix, iz + 1), d2 = Hash2(ix + 1, iz + 1);
        return MathF.Sqrt((a * (1 - tx) + b * tx) * (1 - tz) +
                          (c * (1 - tx) + d2 * tx) * tz);
    }

    // --- Ноды травы по владельцам (v0.68: слой может принадлежать Main
    // или корню стриминг-тайла; тайл выгружается вместе с травой) ---
    private static readonly Dictionary<object, List<Node>> _grassByOwner = new();

    /// <summary>Число живых травяных нод (selftest).</summary>
    public static int NodeCount
    {
        get
        {
            int n = 0;
            foreach (var l in _grassByOwner.Values) n += l.Count;
            return n;
        }
    }

    private static void AddGrassNode(object owner, Node n)
    {
        if (!_grassByOwner.TryGetValue(owner, out var l))
            _grassByOwner[owner] = l = new List<Node>();
        l.Add(n);
    }

    private static void ClearOwnerNodes(object owner)
    {
        if (!_grassByOwner.TryGetValue(owner, out var l)) return;
        foreach (var n in l)
            if (GodotObject.IsInstanceValid(n))
                n.QueueFree();
        _grassByOwner.Remove(owner);
    }

    private static void PruneOwners()
    {
        List<object> dead = null;
        foreach (var kv in _grassByOwner)
        {
            kv.Value.RemoveAll(n => !GodotObject.IsInstanceValid(n));
            if (kv.Value.Count == 0)
                (dead ??= new List<object>()).Add(kv.Key);
        }
        if (dead != null)
            foreach (var o in dead) _grassByOwner.Remove(o);
    }

    // v0.68: трава хранится максимум для трёх последних владельцев
    // (текущий тайл + два соседа) — дальний полёт не накапливает слои;
    // дальше 160 м пучки всё равно не видны (fade/VisibilityRangeEnd)
    private static readonly List<object> _ownerMru = new();
    private const int MaxOwners = 3;

    private static void RememberOwner(object owner)
    {
        _ownerMru.Remove(owner);
        _ownerMru.Insert(0, owner);
        while (_ownerMru.Count > MaxOwners)
        {
            var old = _ownerMru[^1];
            _ownerMru.RemoveAt(_ownerMru.Count - 1);
            ClearOwnerNodes(old);
        }
    }

    /// <summary>Скрыть/показать все травяные ноды (аэро-пресеты
    /// не должны рендерить 150k инстансов на софт-растеризаторе).</summary>
    public static void SetVisible(bool visible)
    {
        foreach (var l in _grassByOwner.Values)
            foreach (var n in l)
                if (n is Node3D n3) n3.Visible = visible;
    }

    /// <summary>Quad в XY (X∈±0.5, Y∈0..1) с UV — меш пучка травы.
    /// Без него MultiMesh не рисует ничего.</summary>
    private static Mesh BladeMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        var v = new (Vector3 p, Vector2 uv)[]
        {
            (new Vector3(-0.5f, 0f, 0f), new Vector2(0f, 1f)),
            (new Vector3(0.5f, 0f, 0f), new Vector2(1f, 1f)),
            (new Vector3(0.5f, 1f, 0f), new Vector2(1f, 0f)),
            (new Vector3(-0.5f, 1f, 0f), new Vector2(0f, 0f)),
        };
        for (int i = 0; i < v.Length; i++)
        {
            st.SetNormal(Vector3.Up);
            st.SetUV(v[i].uv);
            st.AddVertex(v[i].p);
        }
        st.AddIndex(0); st.AddIndex(1); st.AddIndex(2);
        st.AddIndex(0); st.AddIndex(2); st.AddIndex(3);
        return st.Commit();
    }

    // --- кешы мешей/материалов (v0.68: перестройки следования
    // не должны пересоздавать шейдеры и текстуры) ---
    private static Mesh _bladeMeshCache;
    private static ShaderMaterial _grassMatCache;
    private static bool _grassMatUnshaded;
    private static ShaderMaterial _coverMatCache;
    private static Mesh _rockMeshCache;
    private static StandardMaterial3D _rockMatCache;

    private static ShaderMaterial GrassMaterial(bool unshaded)
    {
        if (_grassMatCache != null && _grassMatUnshaded == unshaded)
            return _grassMatCache;
        var mat = new ShaderMaterial { Shader = new Shader { Code = GrassShader } };
        string atlasPath = ProjectSettings.GlobalizePath("res://assets/grass_atlas.png");
        var img = Image.LoadFromFile(atlasPath);
        if (img != null)
        {
            if (!img.HasMipmaps()) img.GenerateMipmaps();
            mat.SetShaderParameter("atlas", ImageTexture.CreateFromImage(img));
        }
        else
            GD.PrintErr("[grass] атлас не найден: ", atlasPath);
        if (unshaded) mat.SetShaderParameter("wind_strength", 0f);
        _grassMatCache = mat;
        _grassMatUnshaded = unshaded;
        return mat;
    }

    private static ShaderMaterial CoverMaterial()
    {
        if (_coverMatCache != null) return _coverMatCache;
        var cmat = new ShaderMaterial
        {
            Shader = new Shader { Code = CoverShader },
        };
        string coverPath = ProjectSettings.GlobalizePath("res://assets/grass_cover.png");
        var cimg = Image.LoadFromFile(coverPath);
        if (cimg != null)
        {
            if (!cimg.HasMipmaps()) cimg.GenerateMipmaps();
            cmat.SetShaderParameter("cover_tex", ImageTexture.CreateFromImage(cimg));
        }
        else
            GD.PrintErr("[grass] ковровая текстура не найдена: ", coverPath);
        _coverMatCache = cmat;
        return cmat;
    }

    // --- Результат фоновой выборки (чистые данные, без нод Godot) ---
    private sealed class SampleResult
    {
        public Dictionary<(int, int), List<(Transform3D xf, Color cd, Color cc)>> Chunks = new();
        public Dictionary<(int, int), List<(Transform3D xf, Color cd)>> CoverChunks = new();
        public List<(Transform3D xf, float s)> RockXfs = new();
        public int Placed, Tried, Covers;
        public float Cx, Cz;
    }

    /// <summary>Построить слой травы. centers — точки камер (референсная
    /// первая). Возвращает (пучков, чанков, камней). Перестройки
    /// следования освобождают прежние ноды владельца.</summary>
    public static (int tufts, int chunks, int rocks) Build(
        OsmData osm, OsmGeoFrame frame, float extent, TerrainData grid,
        List<(float x, float z)> centers, Node parent, int budget,
        bool withRocks, bool unshaded)
    {
        if (osm == null || centers == null || centers.Count == 0) return (0, 0, 0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var s = SampleAll(osm, frame, extent, grid, centers, budget,
            withRocks, 25011977u);
        ClearOwnerNodes(parent);
        int rocks = PlaceNodes(parent, s, unshaded);
        RememberOwner(parent);
        _lastOwner = parent;
        _lastCX = centers[0].x;
        _lastCZ = centers[0].z;
        GD.Print($"[grass] пучков {s.Placed} / чанков {s.Chunks.Count} / " +
                 $"ковров {s.Covers} / камней {rocks}, " +
                 $"кандидатов {s.Tried}, за {sw.ElapsedMilliseconds} мс");
        return (s.Placed, s.Chunks.Count, rocks);
    }

    // ------------------------------------------------------------------
    // v0.68: динамическое следование травы за камерой
    // ------------------------------------------------------------------

    /// <summary>Следовать за камерой в полёте (по умолчанию вкл:
    /// раньше слой строился один раз у спавна — «трава не рисуется»).</summary>
    public static readonly bool FollowEnabled =
        System.Environment.GetEnvironmentVariable("GOR_GRASS_FOLLOW") != "0";
    private static readonly float FollowDist =
        ParseEnvF("GOR_GRASS_FOLLOW_DIST", 90f);
    /// <summary>Выше этой высоты над рельефом трава не видна (fade 160 м)
    /// — не тратим бюджет на перестройки при перелётах.</summary>
    private static readonly float FollowMaxAlt =
        ParseEnvF("GOR_GRASS_FOLLOW_MAXALT", 250f);

    private static float ParseEnvF(string name, float def)
    {
        string s = System.Environment.GetEnvironmentVariable(name);
        return s != null && float.TryParse(s, NumberStyles.Float,
            CultureInfo.InvariantCulture, out float v) && v > 1f ? v : def;
    }

    private static object _lastOwner;
    private static float _lastCX = float.NaN, _lastCZ;
    private static bool _sampleBusy, _sampleReady;
    private static object _pendingOwner;
    private static bool _pendingUnshaded;
    private static (float x, float z) _pendingC;
    private static SampleResult _pendingSample;

    /// <summary>Перестроить слой под камеру, если та ушла от последнего
    // центра дальше FollowDist (или владелец сменился — новый тайл
    // стриминга). Выборка — в фоновом потоке; подмена нод — на главном
    /// при очередном тике. sync=true — немедленно (selftest).
    /// Возвращает (пучков, чанков, камней) только при синхронном пути.</summary>
    public static (int tufts, int chunks, int rocks) FollowTick(
        Node owner, float cx, float cz, float altAboveGround,
        OsmData osm, OsmGeoFrame frame, TerrainData grid, int budget,
        bool withRocks, bool unshaded, bool sync = false)
    {
        if (!FollowEnabled || budget <= 0 || osm == null || owner == null)
            return (0, 0, 0);
        PruneOwners();
        FinishPending(owner, unshaded);

        bool ownerChanged = !ReferenceEquals(owner, _lastOwner);
        float dx = cx - _lastCX, dz = cz - _lastCZ;
        bool need = ownerChanged ||
                    !(dx * dx + dz * dz < FollowDist * FollowDist);
        if (!need || _sampleBusy)
            return (0, 0, 0);
        // на большой высоте трава не видна — не перестраиваем
        if (!ownerChanged && altAboveGround > FollowMaxAlt)
            return (0, 0, 0);

        _pendingOwner = owner;
        _pendingUnshaded = unshaded;
        _pendingC = (cx, cz);
        if (sync)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var s = SampleAll(osm, frame, grid.StepX * (grid.W - 1), grid,
                new List<(float, float)> { _pendingC }, budget, withRocks,
                (uint)System.HashCode.Combine(cx, cz));
            ClearOwnerNodes(owner);
            PlaceNodes(owner, s, unshaded);
            RememberOwner(owner);
            _lastOwner = owner;
            _lastCX = cx; _lastCZ = cz;
            GD.Print($"[grass] follow: пучков {s.Placed} / чанков {s.Chunks.Count} " +
                     $"за {sw.ElapsedMilliseconds} мс");
            return (s.Placed, s.Chunks.Count, s.RockXfs.Count);
        }
        _sampleBusy = true;
        uint seed = (uint)System.HashCode.Combine(cx, cz);
        var cArgs = (osm, frame, grid, cx, cz, budget, withRocks);
        Task.Run(() =>
        {
            try
            {
                _pendingSample = SampleAll(cArgs.osm, cArgs.frame,
                    cArgs.grid.StepX * (cArgs.grid.W - 1), cArgs.grid,
                    new List<(float, float)> { (cArgs.cx, cArgs.cz) },
                    cArgs.budget, cArgs.withRocks, seed);
                _sampleReady = true;
            }
            catch (Exception e)
            {
                GD.PushError($"[grass] follow: {e.GetType().Name}: {e.Message}");
                _sampleBusy = false;
            }
        });
        return (0, 0, 0);
    }

    private static void FinishPending(Node owner, bool unshaded)
    {
        if (!_sampleReady) return;
        _sampleReady = false;
        _sampleBusy = false;
        var po = _pendingOwner;
        var ps = _pendingSample;
        var pu = _pendingUnshaded;
        _pendingSample = null;
        if (po == null || ps == null) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        ClearOwnerNodes(po);
        PlaceNodes(po, ps, pu);
        RememberOwner(po);
        _lastOwner = po;
        _lastCX = _pendingC.x;
        _lastCZ = _pendingC.z;
        GD.Print($"[grass] follow: пучков {ps.Placed} / чанков {ps.Chunks.Count} " +
                 $"за {sw.ElapsedMilliseconds} мс");
    }

    // ------------------------------------------------------------------
    // Выборка (чистый C#, безопасна в фоновом потоке)
    // ------------------------------------------------------------------

    private static SampleResult SampleAll(OsmData osm, OsmGeoFrame frame,
        float extent, TerrainData grid, List<(float x, float z)> centers,
        int budget, bool withRocks, uint seed)
    {
        var s = new SampleResult { Cx = centers[0].x, Cz = centers[0].z };
        uint rng = seed == 0 ? 25011977u : seed;

        // --- 1. Индекс исключений и зелёных полигонов из OSM ---
        var ex = new Excluder();
        var greenPolys = new List<List<P2>>();
        foreach (var w in osm.Ways)
        {
            if (w.Tags == null || w.Geometry is not { Length: >= 2 }) continue;
            var t = w.Tags;
            try
            {
                if (t.ContainsKey("building") && t["building"] != "no")
                {
                    ex.AddPoly(RingOf(w.Geometry, frame, extent), 0.6f);
                    continue;
                }
                if (t.TryGetValue("amenity", out string am) && am == "parking")
                {
                    ex.AddPoly(RingOf(w.Geometry, frame, extent, closed: true), 0.8f);
                    continue;
                }
                if (t.TryGetValue("natural", out string nat) &&
                    (nat == "water" || nat == "wetland"))
                {
                    ex.AddPoly(RingOf(w.Geometry, frame, extent, closed: true), 0.8f);
                    continue;
                }
                if (t.TryGetValue("landuse", out string lu) &&
                    (lu == "basin" || lu == "reservoir"))
                {
                    ex.AddPoly(RingOf(w.Geometry, frame, extent, closed: true), 0.8f);
                    continue;
                }
                if (t.TryGetValue("man_made", out string mm) &&
                    (mm == "pier" || mm == "breakwater" || mm == "groyne"))
                {
                    ex.AddPoly(RingOf(w.Geometry, frame, extent, closed: true), 0.5f);
                    continue;
                }
                if (t.TryGetValue("highway", out string hw) &&
                    RoadWidth.TryGetValue(hw, out float rw))
                {
                    AddRoadSegs(w.Geometry, frame, extent, rw / 2f + 0.7f, ex);
                    continue;
                }
                // зелёные зоны: повышенная плотность/высота
                bool green = false;
                if (t.TryGetValue("landuse", out string lu2) && GreenLanduse.Contains(lu2))
                    green = true;
                if (t.TryGetValue("leisure", out string le) &&
                    (le == "park" || le == "garden")) green = true;
                if (t.TryGetValue("natural", out string nat2) &&
                    (nat2 == "meadow" || nat2 == "scrub")) green = true;
                if (green)
                    greenPolys.Add(RingOf(w.Geometry, frame, extent, closed: true));
            }
            catch { /* кривая геометрия — пропускаем */ }
        }
        var greenIndex = new Excluder(); // только для PointInRing-поиска
        foreach (var g in greenPolys)
            greenIndex.AddPoly(g, 0f);

        // --- 2. Сэмплирование колец ---
        // прикинуть полный план, чтобы ужать до бюджета
        double planned = 0;
        foreach (var (cx, cz) in centers)
            foreach (var (r0, r1, dens) in Rings)
                planned += Math.PI * ((double)r1 * r1 - r0 * r0) * dens;
        float factor = planned > budget ? (float)(budget / planned) : 1f;

        var chunks = s.Chunks;
        var coverChunks = s.CoverChunks;
        int placed = 0, tried = 0, covers = 0;

        foreach (var (cx, cz) in centers)
        {
            if (placed >= budget) break;
            foreach (var (r0, r1, dens) in Rings)
            {
                if (placed >= budget) break;
                float area = MathF.PI * (r1 * r1 - r0 * r0);
                int target = (int)(area * dens * factor);
                for (int i = 0; i < target * 2 && placed < budget; i++)
                {
                    float r = r0 + (r1 - r0) * MathF.Sqrt(RndL(ref rng));
                    float a = RndL(ref rng) * MathF.PI * 2f;
                    float px = cx + MathF.Cos(a) * r;
                    float pz = cz + MathF.Sin(a) * r;
                    if (px < 2 || pz < 2 || px > extent - 2 || pz > extent - 2)
                        continue;
                    tried++;
                    var p = new P2(px, pz);
                    float mask = VNoise(px, pz, 20f);
                    if (mask < 0.08f) continue;                 // проплешина
                    if (ex.Blocked(p)) continue;
                    float boost = greenIndex.Blocked(p) ? 1.7f : 1f;
                    if (RndL(ref rng) > boost * (0.25f + 0.75f * mask) * 1.5f) continue;

                    float gy = grid.SampleClamped(px, pz);
                    float dry = Math.Clamp((0.34f - mask) * 2.4f, 0f, 1f) * 0.75f;
                    // тайл: 0/1 зелёные, 2 сухие колосья, 3 цветы
                    float tr = RndL(ref rng);
                    float tile = tr < 0.28f ? 0f : tr < 0.56f ? 1f
                               : tr < 0.70f ? 2f : 3f;
                    if (dry > 0.55f && tile == 3f) tile = 2f;
                    float sx = 1.5f + RndL(ref rng) * 0.7f;
                    float sy = (0.7f + RndL(ref rng) * 0.5f) *
                        (greenIndex.Blocked(p) ? 1.15f : 1f);
                    // basis identity: scale пучка передаётся через
                    // per-instance COLOR, билборд делает шейдер
                    var basis = Basis.Identity;
                    var xf = new Transform3D(basis,
                        new Vector3(px, gy - 0.04f, pz));
                    var cd = new Color(sx, sy, dry, tile);
                    var cdCustom = new Color(RndL(ref rng) * 6.28f, 0f, 0f, 0f);
                    var key = ((int)(px / ChunkSize), (int)(pz / ChunkSize));
                    if (!chunks.TryGetValue(key, out var l))
                        chunks[key] = l = new List<(Transform3D, Color, Color)>();
                    l.Add((xf, cd, cdCustom));
                    placed++;
                    // «ковёр»: крупный плоский quad-пятно под пучками —
                    // даёт сплошной зелёный фон без тысяч инстансов
                    if (RndL(ref rng) < 0.045f)
                    {
                        float cs = 3.5f + RndL(ref rng) * 3.5f;
                        var cxf = new Transform3D(
                            Basis.FromScale(new Vector3(cs, 1f, cs)),
                            new Vector3(px, gy + 0.05f, pz));
                        var ckey = ((int)(px / ChunkSize), (int)(pz / ChunkSize));
                        if (!coverChunks.TryGetValue(ckey, out var cl))
                            coverChunks[ckey] = cl = new List<(Transform3D, Color)>();
                        cl.Add((cxf, new Color((float)(int)(RndL(ref rng) * 4f), 0f, 0f, 0f)));
                        covers++;
                    }
                }
            }
        }
        s.Placed = placed;
        s.Tried = tried;
        s.Covers = covers;

        // --- 4а. Сэмплирование камней-валунов (чистое) ---
        if (withRocks)
        {
            foreach (var (cx, cz) in centers)
            {
                for (int i = 0; i < 26; i++)
                {
                    float a = RndL(ref rng) * MathF.PI * 2f;
                    float r = 8f + 115f * MathF.Sqrt(RndL(ref rng));
                    float px = cx + MathF.Cos(a) * r;
                    float pz = cz + MathF.Sin(a) * r;
                    if (px < 3 || pz < 3 || px > extent - 3 || pz > extent - 3)
                        continue;
                    var p = new P2(px, pz);
                    if (VNoise(px, pz, 34f) < 0.2f || ex.Blocked(p)) continue;
                    float sc = 0.22f + RndL(ref rng) * RndL(ref rng) * 0.95f;
                    var basis = new Basis(new Vector3(1, 0, 0), RndL(ref rng) * 6.28f)
                        .Scaled(new Vector3(sc, sc * (0.6f + RndL(ref rng) * 0.5f), sc));
                    float gy = grid.SampleClamped(px, pz);
                    s.RockXfs.Add((new Transform3D(basis,
                        new Vector3(px, gy - sc * 0.25f, pz)), sc));
                }
            }
        }
        return s;
    }

    // ------------------------------------------------------------------
    // Создание нод Godot (только главный поток)
    // ------------------------------------------------------------------

    private static int PlaceNodes(object owner, SampleResult s, bool unshaded)
    {
        var chunks = s.Chunks;
        var coverChunks = s.CoverChunks;

        // --- 3. Материал и чанки ---
        var mat = GrassMaterial(unshaded);
        _bladeMeshCache ??= BladeMesh();
        foreach (var kv in chunks)
        {
            if (kv.Value.Count == 0) continue;
            var mm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                Mesh = _bladeMeshCache,
                UseColors = true,
                UseCustomData = true,
                InstanceCount = kv.Value.Count,
            };
            // Set* паттерн (как AddPoiLayers — SetBuffer в этом билде
            // молча не рендерится). Инстанс-координаты ОТНОСИТЕЛЬНЫ к
            // ноде чанка, поэтому вычитаем центр чанка из origin.
            float ccx = (kv.Key.Item1 + 0.5f) * ChunkSize;
            float ccz = (kv.Key.Item2 + 0.5f) * ChunkSize;
            for (int i = 0; i < kv.Value.Count; i++)
            {
                var (xf, cd, cc) = kv.Value[i];
                mm.SetInstanceTransform(i, new Transform3D(xf.Basis,
                    new Vector3(xf.Origin.X - ccx, xf.Origin.Y, xf.Origin.Z - ccz)));
                mm.SetInstanceColor(i, cd);
                mm.SetInstanceCustomData(i, cc);
            }
            var node = new MultiMeshInstance3D
            {
                Name = $"grass_c{kv.Key.Item1}_{kv.Key.Item2}",
                Multimesh = mm,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                VisibilityRangeEnd = FadeEnd + 40f,                // центр чанка: VisibilityRange меряет дистанцию до ноды
                Position = new Vector3(
                    (kv.Key.Item1 + 0.5f) * ChunkSize, 0f,
                    (kv.Key.Item2 + 0.5f) * ChunkSize),
            };
            ((Node)owner).AddChild(node, true);
            AddGrassNode(owner, node);
        }

        // --- 3b. Ковры: те же чанки, плоские quads ---
        if (s.Covers > 0)
        {
            var cmat = CoverMaterial();
            var plane = new PlaneMesh { Size = new Vector2(1f, 1f) };
            foreach (var kv in coverChunks)
            {
                if (kv.Value.Count == 0) continue;
                var mm = new MultiMesh
                {
                    TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                    Mesh = plane,
                    UseCustomData = true,
                    InstanceCount = kv.Value.Count,
                };
                float ccx = (kv.Key.Item1 + 0.5f) * ChunkSize;
                float ccz = (kv.Key.Item2 + 0.5f) * ChunkSize;
                for (int i = 0; i < kv.Value.Count; i++)
                {
                    var (xf, cd) = kv.Value[i];
                    mm.SetInstanceTransform(i, new Transform3D(xf.Basis,
                        new Vector3(xf.Origin.X - ccx, xf.Origin.Y, xf.Origin.Z - ccz)));
                    mm.SetInstanceCustomData(i, cd);
                }
                var node = new MultiMeshInstance3D
                {
                    Name = $"grass_cover_c{kv.Key.Item1}_{kv.Key.Item2}",
                    Multimesh = mm,
                    MaterialOverride = cmat,
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                    VisibilityRangeEnd = 190f,
                    Position = new Vector3(
                        (kv.Key.Item1 + 0.5f) * ChunkSize, 0f,
                        (kv.Key.Item2 + 0.5f) * ChunkSize),
                };
                ((Node)owner).AddChild(node, true);
                AddGrassNode(owner, node);
            }
        }

        // --- 4. Камни-валуны ---
        int rocks = 0;
        if (s.RockXfs.Count > 0)
        {
            _rockMeshCache ??= BuildRockMesh();
            _rockMatCache ??= new StandardMaterial3D
            {
                AlbedoColor = new Color(0.52f, 0.50f, 0.46f),
                Roughness = 0.95f,
            };
            var mm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                Mesh = _rockMeshCache,
                InstanceCount = s.RockXfs.Count,
            };
            for (int i = 0; i < s.RockXfs.Count; i++)
                mm.SetInstanceTransform(i, s.RockXfs[i].xf);
            var node = new MultiMeshInstance3D
            {
                Name = "grass_rocks",
                Multimesh = mm,
                MaterialOverride = _rockMatCache,
            };
            ((Node)owner).AddChild(node, true);
            AddGrassNode(owner, node);
            rocks = s.RockXfs.Count;
        }
        return rocks;
    }

    /// <summary>Деформированный меш валуна (кеш, v0.68).</summary>
    private static Mesh BuildRockMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        var sph = new SphereMesh
        {
            Radius = 1f, Height = 2f,
            RadialSegments = 14, Rings = 7,
        };
        var arr = sph.GetMeshArrays();
        var verts = (Vector3[])arr[(int)Mesh.ArrayType.Vertex];
        var idx = (int[])arr[(int)Mesh.ArrayType.Index];
        for (int i = 0; i < verts.Length; i++)
        {
            var v = verts[i];
            float n = VNoise(v.X * 3f + 10f, v.Z * 3f + v.Y * 2f, 1.1f);
            st.AddVertex(v * (0.82f + 0.36f * n));
        }
        for (int i = 0; i < idx.Length; i++)
            st.AddIndex(idx[i]);
        st.GenerateNormals();
        return st.Commit();
    }

    private static List<P2> RingOf(double[][] geo, OsmGeoFrame frame,
        float extent, bool closed = false)
    {
        var ring = new List<P2>(geo.Length);
        foreach (var g in geo)
        {
            var (x, z) = frame.ToWorld(g[0], g[1]);
            ring.Add(new P2(x, z));
        }
        if (closed && ring.Count > 2 && ring[0].X != ring[^1].X)
            ring.Add(ring[0]);
        return ring;
    }

    private static void AddRoadSegs(double[][] geo, OsmGeoFrame frame,
        float extent, float half, Excluder ex)
    {
        P2? prev = null;
        foreach (var g in geo)
        {
            var (x, z) = frame.ToWorld(g[0], g[1]);
            if (x < -40 || z < -40 || x > extent + 40 || z > extent + 40)
            {
                prev = null; continue;
            }
            var cur = new P2(x, z);
            if (prev.HasValue && (prev.Value.X != cur.X || prev.Value.Z != cur.Z))
                ex.AddSeg(prev.Value, cur, half);
            prev = cur;
        }
    }
}
