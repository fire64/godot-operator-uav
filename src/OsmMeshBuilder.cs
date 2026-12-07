using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace GodotOsmRender;

/// <summary>
/// Этапы 2b/3: меши OSM-данных поверх ландшафта.
///
/// - Здания (building=*): стены + плоская или двускатная кровля (этап 3:
///   двускатная для «домовых» типов при 4 углах), основание по минимальной
///   высоте рельефа под полигоном, высота из height / building:levels,
///   цвета по назначению (этап 3).
/// - Дороги (highway=*): ленты по рельефу, ширина/цвет по классу; тоннели
///   не рендерятся, мосты — палуба по хорде между концами + перила (этап 3).
/// - Вода: ленты водотоков + плоские полигоны водоёмов (в т.ч. дырки).
/// - Landuse/natural/leisure (этап 3): растровая заливка по рельефу
///   (лес, луг, пустошь и т.п.).
/// - Мультиполигоны-отношения (этап 3): сборка колец из членов по общим
///   узлам, классификация «внешнее/дырка» по вложенности, триангуляция
///   PolyMath.Triangulate (earcut-порт) или растровая заливка.
/// - Частичные полигоны обрезаются по рамке bbox (этап 3,
///   PolyMath.ClipToRect) — раньше они пропускались.
///
/// Проекция lat/lon в мир — через OsmGeoFrame, согласованную с мешем
/// ландшафта (см. architecture.md). Горизонтальные грани — TriUp
/// (автоисправление winding под «вверх»), вертикальные двусторонние
/// (материал без culling).
/// </summary>
public static class OsmMeshBuilder
{
    public sealed class Result
    {
        public ArrayMesh Buildings;
        public ArrayMesh Roads;
        public ArrayMesh Water;
        public ArrayMesh Landuse;
        public ArrayMesh Barriers;
        // Единые vertex-color буферы — источники отладочного пикера.
        public ArrayMesh BuildingsPick, RoadsPick, BarriersPick;
        public int BuildingCount, RoadCount, WaterCount, LanduseCount, BarrierCount;
        public int RailwayCount, AerowayCount, ParkingCount, SeaCount;
        public int PortCount, TankCount, PowerCount, ServiceCount;
        public int PoiCount, TreeCount;
        public int PlayEquipPlaced;              // v0.39: предметы площадок
        public int RestrictionCount;             // v0.47 (Ф10.4): знаков ограничений
        public int RestrictionSkipped;           // v0.47 (Ф10.4): скипнуто (via-way/нет текстуры)
        public int HumpCount;                    // v0.49 (Ф10.5): лежачих полицейских
        public int HumpSkipped;                  // v0.49 (Ф10.5): скипнуто (узел не на дороге)
        public int CanopyCount, PedAreaCount;
        public List<ChunkOut> BuildingChunks, RoadChunks, BarrierChunks;
        // Ф16.1: отложенные буферы (GOR_ASYNC_TILE=1) — геометрия собирается
        // в фоновом потоке как чистый C#; ArrayMesh/материалы/POI-прототипы
        // создаёт CommitPending на главном потоке (Godot-объекты из фона
        // создавать нельзя).
        public List<SurfBuf> DefBuildings, DefRoads, DefWater, DefWaterPlain,
            DefLanduse, DefBarriers;
        public List<SurfBuf> DefBuildingsPick, DefRoadsPick, DefBarriersPick;
        public List<ChunkBufOut> DefBuildingChunks, DefRoadChunks, DefBarrierChunks;
        /// <summary>Есть незакоммиченные отложенные буферы (до CommitPending).</summary>
        public bool HasDeferredBufs =>
            DefBuildings != null || DefRoads != null || DefWater != null ||
            DefWaterPlain != null || DefLanduse != null || DefBarriers != null ||
            DefBuildingsPick != null || DefRoadsPick != null ||
            DefBarriersPick != null || DefBuildingChunks != null ||
            DefRoadChunks != null || DefBarrierChunks != null;
        public int PowerPoleCount, PowerSpanCount;
        public List<Vector3> LampHeads = new();   // головки фонарей (Ф5.3)
        public List<Vector3> ChimneyTops = new(); // верха труб (v0.36: дым)
        internal List<Vector2> DoorPositions = new();
        internal Dictionary<long, (float YawRad, bool IsStela)> MonumentAnchors = new();
        // Ф15.2: маршруты трафика и динамические ориентиры
        public List<LivingCity.TrafficPath> TrafficPaths = new();
        public List<LivingCity.TrafficPath> PedPaths = new();
        public List<LivingCity.PedHangout> PedHangouts = new();
        public List<Transform3D> AnimatedWheels = new();
        public List<Transform3D> AnimatedCranes = new();
        public List<Vector3> BeaconTops = new();
        internal RoadSpatialIndex RoadIndex;
        public PublicTransit.TransitData Transit;
        public int RoadLampCount;                 // фонари lit=yes (v0.36)
        public List<PoiGroup> Poi = new();
        internal readonly Dictionary<string, PoiGroup> PoiMap = new();
        public int InstancedPropCount, UndergroundHydrantCount, SeamarkCount, TactileCount, IslandCrossingCount;
        public int MultipolygonCount, OpenRingsSkipped, TunnelsSkipped;
        public int WaterSkipped;
        // v0.57.5: журнал крыш — оформлено с формой / отклонено в плоские.
        public int RoofShapedCount, RoofRejectedCount;
        public readonly Dictionary<string, int> RoofRejectReasons = new();
        public int Bridges, BridgePiers, BridgePolygons, PartialsClipped, PartialsDropped, TriFallbacks;
        public int Vertices;
        /// <summary>Записи объектов для отладочного выделения (GOR_PICK=1).</summary>
        public List<OsmPickInfo> Pickables = new();

        // v0.68: прокси-пикер инстансированных OBJ-пропов (v0.48). Инстансы
        // не попадают в вершины acc — Record молчал, и пропы не выделялись
        // кликом. Каждый инстанс получает 12-треугольный бокс по мировому
        // AABB в отдельном источнике; подсветка — реальный меш модели
        // (OsmPickInfo.Model/InstXf). Src записей = -1, реальный индекс
        // назначает Main при добавлении источника.
        internal readonly List<(Transform3D Xf, Vector3 Min, Vector3 Max,
            string Model)> PoiInstLog = new();
        internal int PoiInstConsumed;
        internal Acc PickProxyAcc;
        public Vector3[] PickProxyVerts = Array.Empty<Vector3>();
        public Vector3[] PickProxyNormals = Array.Empty<Vector3>();

        /// <summary>Кольца landuse-полигонов (с bbox для предфильтра):
        /// поверхность полигонов поднята на LanduseLiftLevel — точечные
        /// объекты (скамейки/лежаки) внутри них поднимаем на ту же высоту,
        /// иначе они погружаются в «траву».</summary>
        public List<(List<P2> Ring, float MinX, float MinZ,
            float MaxX, float MaxZ)> LanduseRings = new();
        public string Summary =>
            $"зданий:{BuildingCount} дорог:{RoadCount} вода:{WaterCount} фонари-lit:{RoadLampCount}  " +
            $"окна-ряды:{OsmMeshBuilder.WinRowsTotal} " +
            $"ландшафт:{LanduseCount} барьеры:{BarrierCount} | мультиполигонов:{MultipolygonCount} " +
            $"мостов:{Bridges} тоннелей-пропущено:{TunnelsSkipped} " +
            $"обрезано частичных:{PartialsClipped} отброшено:{PartialsDropped} " +
            $"разомкнутых колец:{OpenRingsSkipped} вода-скипнуто:{WaterSkipped} " +
            $"фолбэков-трианг:{TriFallbacks} жд:{RailwayCount} аэро:{AerowayCount} " +
            $"парковок:{ParkingCount} море:{SeaCount} порт:{PortCount} " +
            $"ёмк:{TankCount} power:{PowerCount} спец:{ServiceCount} " +
            $"POI:{PoiCount} (деревья:{TreeCount}, инвентарь площадок:{PlayEquipPlaced}) навесы:{CanopyCount} " +
            $"знаки-ограничений:{RestrictionCount} (скипнуто:{RestrictionSkipped}) " +
            $"лежачих:{HumpCount} (скипнуто:{HumpSkipped}) " +
            $"площади:{PedAreaCount}, " +
            $"вершин OSM-мешей:{Vertices}" +
            (InstancedPropCount > 0 ? $" | инстансов-пропов:{InstancedPropCount} ({Poi.Count} групп)" : "") +
            (UndergroundHydrantCount + SeamarkCount + TactileCount + IslandCrossingCount > 0
                ? $" | ПГ-люк:{UndergroundHydrantCount} такт:{TactileCount} остр:{IslandCrossingCount} seamark:{SeamarkCount}" : "") +
            (PlinthSegs + LitWins + PhotoWins + FoamSegs + ShopfrontWins > 0
                ? $" | цоколь:{PlinthSegs} горящих окон:{LitWins} фото-окон:{PhotoWins} витрин:{ShopfrontWins} пена:{FoamSegs}" : "") +
            (BridgePiers + BridgePolygons > 0
                ? $" | опоры-мостов:{BridgePiers} настилы-мостов:{BridgePolygons}" : "");
    }

    /// <summary>
    /// Уровни слоёв над рельефом: вода выше ландшафта, чтобы пруды внутри
    /// парков/лесов не прятались под landuse-полигоном (баг Москвы).
    /// </summary>
    public const float WaterLiftLevel = 0.55f;
    public const float LanduseLiftLevel = 0.45f;

    // ------------------------------------------------------------------
    // Текстурированные поверхности: материал каждого surface — .tres из
    // res://materials/<категория>/<ключ>.tres; нет файла → фолбэк на
    // vertex-color материал. Цвет OSM сохраняется (умножается на текстуру).
    // ------------------------------------------------------------------
    private static readonly Dictionary<string, Material> MatCache = new();
    private static StandardMaterial3D _fallbackMat;

    private static Material FallbackMat()
    {
        if (_fallbackMat == null)
            _fallbackMat = new StandardMaterial3D
            {
                VertexColorUseAsAlbedo = true,
                Roughness = 1.0f,
                Metallic = 0.0f,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            };
        return _fallbackMat;
    }

    private static Material LoadSurfaceMat(string matPath)
    {
        // v0.23: OBJ-пропы — материал строится из .mtl модели.
        if (matPath.StartsWith("prop/")) return PropMat(matPath);
        // v0.24: ночная засветка окон — см. GlassNightMat().
        if (matPath is "buildingwindow/glass" or "buildingwindow/glass_lit")
            return GlassNightMat(matPath);
        // v0.43 (Ф10.7): фото-витражи окон (window1/2.png) с ночной засветкой.
        if (matPath is "buildingwindow/photo1" or "buildingwindow/photo1_lit"
            or "buildingwindow/photo2" or "buildingwindow/photo2_lit")
            return WindowPhotoMat(matPath);
        if (matPath == "buildingwindow/shopfront")
            return ShopfrontMat();
        // v0.26: кроны деревьев — alpha-квады с текстурой листвы и
        // ветром (шейдер, sway-weight в COLOR.a, тон в COLOR.rgb)
        if (matPath.StartsWith("tree/leaves_")) return LeavesMat(matPath);
        // v0.30 (Ф9.6): вода — процедурные нормали волн + fresnel;
        // пена у кромки — мерцающий alpha-discard
        if (matPath == "sea") return WaterMat();
        if (matPath == "sea/foam") return FoamMat();
        if (MatCache.TryGetValue(matPath, out Material m)) return m;
        string path = "res://materials/" + matPath + ".tres";
        if (ResourceLoader.Exists(path))
            m = GD.Load<Material>(path);
        if (m == null) m = FallbackMat();   // headless/без импорта текстур
        // Ф15.3: мокрый асфальт и брусчатка в дождь (GOR_WEATHER=rain)
        if (GfxEnvironment.ActiveWeather == GfxEnvironment.WeatherPreset.Rain &&
            matPath.StartsWith("roadsurface/") &&
            m is StandardMaterial3D rsm)
        {
            var wet = (StandardMaterial3D)rsm.Duplicate();
            bool unpaved = matPath.EndsWith("dirt") || matPath.EndsWith("gravel") ||
                           matPath.EndsWith("sand");
            wet.Roughness = unpaved ? Math.Min(wet.Roughness, 0.42f) : Math.Min(wet.Roughness, 0.22f);
            wet.Metallic = unpaved ? Math.Max(wet.Metallic, 0.05f) : Math.Max(wet.Metallic, 0.14f);
            wet.AlbedoColor = wet.AlbedoColor.Darkened(0.14f);
            m = wet;
        }
        MatCache[matPath] = m;
        return m;
    }

    private const string WaterShader = @"
shader_type spatial;
render_mode cull_disabled;

uniform vec3 deep_col : source_color = vec3(0.10, 0.20, 0.26);
uniform vec3 sky_col : source_color = vec3(0.46, 0.62, 0.78);
uniform float ripple_scale : hint_range(0.5, 2.5) = 1.0;

varying vec3 v_wpos;
varying vec3 v_col;

void vertex() {
    v_col = COLOR.rgb;
    vec3 wpos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    float wave = sin(wpos.x * 0.85 + TIME * 1.55) * 0.03
               + sin(wpos.z * 1.25 + TIME * 2.05) * 0.025
               + cos((wpos.x + wpos.z) * 0.45 - TIME * 1.1) * 0.02;
    wpos.y += wave;
    VERTEX.y += wave;
    v_wpos = wpos;
}

void fragment() {
    float t = TIME;
    float dx = (0.065 * cos(v_wpos.x * 1.1 + t * 1.7)
              + 0.040 * cos((v_wpos.x + v_wpos.z) * 2.3 - t * 2.4)
              + 0.022 * sin(v_wpos.x * 4.7 - v_wpos.z * 3.1 + t * 3.3)) * ripple_scale;
    float dz = (0.065 * cos(v_wpos.z * 1.4 + t * 1.3)
              + 0.040 * cos((v_wpos.x - v_wpos.z) * 2.7 + t * 2.0)
              + 0.022 * cos(v_wpos.z * 5.1 + v_wpos.x * 2.9 - t * 3.1)) * ripple_scale;
    vec3 N = normalize(vec3(dx, 1.0, dz));
    float fres = pow(1.0 - clamp(dot(normalize(N), VIEW), 0.0, 1.0), 3.2);
    vec3 base = deep_col * (0.82 + 0.36 * v_col.r);
    ALBEDO = mix(base, sky_col, fres * 0.56);
    ROUGHNESS = 0.14;
    METALLIC = 0.08;
    SPECULAR = 0.72;
    NORMAL = normalize((VIEW_MATRIX * vec4(N, 0.0)).xyz);
}
";

    private const string FoamShader = @"
shader_type spatial;
render_mode cull_disabled, depth_draw_never;

uniform sampler2D foam_tex : source_color, filter_linear_mipmap, repeat_enable;

void vertex() {
    VERTEX.y += 0.03;
}

void fragment() {
    float wave = sin(TIME * 0.75 + UV.x * 2.1) * 0.05;
    vec2 uv = vec2(UV.x * 0.7 + wave, UV.y * 0.9 - TIME * 0.05);
    vec4 c = texture(foam_tex, uv);
    float shoreFade = smoothstep(0.0, 0.16, UV.y);
    float seaFade = 1.0 - smoothstep(0.52, 1.0, UV.y);
    float a = c.a * shoreFade * seaFade * 0.82;
    if (a < 0.02) discard;
    ALBEDO = mix(vec3(0.86, 0.92, 0.96), vec3(0.97, 0.98, 1.0), c.r);
    ROUGHNESS = 0.85;
    ALPHA = a;
}
";

    private static readonly Dictionary<string, Material> _waterMats = new();

    internal static Material WaterMat()
    {
        if (_waterMats.TryGetValue("sea", out Material m)) return m;
        var sm = new ShaderMaterial { Shader = new Shader { Code = WaterShader } };
        var tp = GfxEnvironment.ActivePreset;
        var wp = GfxEnvironment.ActiveWeather;
        Color deep = tp == GfxEnvironment.TimePreset.Night
            ? new Color(0.03f, 0.06f, 0.12f)
            : tp == GfxEnvironment.TimePreset.Dusk
                ? new Color(0.08f, 0.13f, 0.20f)
                : new Color(0.10f, 0.20f, 0.26f);
        Color sky = tp == GfxEnvironment.TimePreset.Night
            ? new Color(0.08f, 0.12f, 0.22f)
            : tp == GfxEnvironment.TimePreset.Dusk
                ? new Color(0.74f, 0.42f, 0.34f)
                : new Color(0.46f, 0.62f, 0.78f);
        if (wp != GfxEnvironment.WeatherPreset.Clear)
        {
            Color slate = tp == GfxEnvironment.TimePreset.Night
                ? new Color(0.07f, 0.09f, 0.13f)
                : new Color(0.48f, 0.53f, 0.58f);
            sky = sky.Lerp(slate, 0.72f);
            deep = deep.Lerp(new Color(0.10f, 0.14f, 0.18f), 0.55f);
        }
        sm.SetShaderParameter("deep_col", new Vector3(deep.R, deep.G, deep.B));
        sm.SetShaderParameter("sky_col", new Vector3(sky.R, sky.G, sky.B));
        sm.SetShaderParameter("ripple_scale",
            wp == GfxEnvironment.WeatherPreset.Rain ? 1.65f : 1.0f);
        _waterMats["sea"] = sm;
        return sm;
    }

    internal static Material FoamMat()
    {
        if (_waterMats.TryGetValue("foam", out Material m)) return m;
        var sm = new ShaderMaterial { Shader = new Shader { Code = FoamShader } };
        var img = Image.LoadFromFile(ProjectSettings.GlobalizePath(
            "res://materials/sea/foam.png"));
        if (img != null)
        {
            if (!img.HasMipmaps()) img.GenerateMipmaps();
            sm.SetShaderParameter("foam_tex", ImageTexture.CreateFromImage(img));
        }
        else
            GD.PrintErr("[foam] текстура не найдена: materials/sea/foam.png");
        _waterMats["foam"] = sm;
        return sm;
    }

    private const string LeavesShader = @"
shader_type spatial;
render_mode cull_disabled;

uniform sampler2D tex : source_color, filter_linear_mipmap;
uniform float wind_strength = 0.075;

varying vec3 v_col;

void vertex() {
    v_col = COLOR.rgb;
    vec3 wpos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
    float ph = wpos.x * 0.11 + wpos.z * 0.09;
    float sw = sin(TIME * 1.35 + ph) * wind_strength * COLOR.a;
    VERTEX.x += sw;
    VERTEX.z += cos(TIME * 0.9 + ph * 1.3) * wind_strength * COLOR.a * 0.7;
}

void fragment() {
    vec4 c = texture(tex, UV);
    if (c.a < 0.5) discard;
    ALBEDO = c.rgb * v_col;
    ROUGHNESS = 1.0;
}
";

    private static readonly Dictionary<string, Material> _leavesMats = new();

    private static Material LeavesMat(string key)
    {
        if (_leavesMats.TryGetValue(key, out Material m)) return m;
        string texName = key switch
        {
            "tree/leaves_a" => "leaf_deciduous.png",
            "tree/leaves_b" => "leaf_poplar.png",
            _ => "leaf_pine.png",
        };
        var mat = new ShaderMaterial
        {
            Shader = new Shader { Code = LeavesShader },
        };
        var img = Image.LoadFromFile(ProjectSettings.GlobalizePath(
            "res://assets/" + texName));
        if (img != null)
        {
            if (!img.HasMipmaps()) img.GenerateMipmaps();
            mat.SetShaderParameter("tex", ImageTexture.CreateFromImage(img));
        }
        else
            GD.PrintErr("[leaves] текстура не найдена: ", texName);
        _leavesMats[key] = mat;
        return mat;
    }

    private static readonly Dictionary<string, Material> _propMats = new();

    /// <summary>Вечер/ночь (GOR_TIME=dusk|night или GOR_NIGHT=1) — засветка окон, витрин и фонарей.</summary>
    private static readonly bool NightMode =
        GfxEnvironment.IsLitMode(GfxEnvironment.ActivePreset);

    private static readonly Dictionary<string, Material> _glassNight = new();

    /// <summary>Стекло окон (v0.24): днём — обычное тёмное стекло (tres),
    /// ночью — почти чёрное; «зажжённые» окна (glass_lit, ~35% по хэшу
    /// стены) получают тёплый emissive — видны светящиеся окна.</summary>
    private static Material GlassNightMat(string key)
    {
        if (_glassNight.TryGetValue(key, out Material m)) return m;
        if (!key.EndsWith("_lit") && !NightMode)
        {
            m = GD.Load<Material>("res://materials/buildingwindow/glass.tres");
        }
        else
        {
            var sm = new StandardMaterial3D
            {
                AlbedoColor = NightMode ? new Color(0.05f, 0.06f, 0.08f) : new Color(0.16f, 0.22f, 0.28f),
                Roughness = 0.2f,
                Metallic = 0.1f,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            };
            if (key.EndsWith("_lit"))
            {
                sm.EmissionEnabled = NightMode;
                sm.Emission = new Color(1.0f, 0.72f, 0.38f);
                sm.EmissionEnergyMultiplier = NightMode ? 2.3f : 0f;
            }
            m = sm;
        }
        _glassNight[key] = m;
        return m;
    }

    private const string WindowLitShader = @"
shader_type spatial;
render_mode cull_disabled;

uniform sampler2D tex : source_color, filter_linear_mipmap;
uniform vec3 glow_col : source_color = vec3(1.0, 0.72, 0.38);
uniform float glow_energy = 2.1;

void fragment() {
    vec4 c = texture(tex, UV);
    if (c.a < 0.45) discard;
    float lum = dot(c.rgb, vec3(0.299, 0.587, 0.114));
    float glass = 1.0 - smoothstep(0.18, 0.48, lum);
    ALBEDO = c.rgb * mix(0.60, 0.35, glass);
    EMISSION = glow_col * (glow_energy * glass);
    ROUGHNESS = mix(0.55, 0.22, glass);
}
";

    private static readonly Dictionary<string, Material> _windowPhotoMats = new();

    /// <summary>v0.43 (Ф10.7): фото-витражи окон (window1/2.png) с alpha-scissor
    /// и тёплой ночной засветкой тёмной области стекла (рама не светится).</summary>
    internal static Material WindowPhotoMat(string key)
    {
        if (_windowPhotoMats.TryGetValue(key, out Material m)) return m;
        bool is2 = key.Contains("photo2");
        bool lit = key.EndsWith("_lit");
        string file = is2 ? "window2.png" : "window1.png";
        Texture2D tex = null;
        var img = Image.LoadFromFile(ProjectSettings.GlobalizePath(
            "res://materials/buildingwindow/" + file));
        if (img != null)
        {
            if (!img.HasMipmaps()) img.GenerateMipmaps();
            tex = ImageTexture.CreateFromImage(img);
        }
        else if (ResourceLoader.Exists("res://materials/buildingwindow/" + file))
        {
            tex = GD.Load<Texture2D>("res://materials/buildingwindow/" + file);
        }
        if (lit && tex != null)
        {
            var sh = new ShaderMaterial
            {
                Shader = new Shader { Code = WindowLitShader },
            };
            sh.SetShaderParameter("tex", tex);
            sh.SetShaderParameter("glow_energy", NightMode ? 2.1f : 0.0f);
            m = sh;
        }
        else
        {
            var sm = new StandardMaterial3D
            {
                AlbedoTexture = tex,
                AlbedoColor = NightMode
                    ? new Color(0.55f, 0.58f, 0.65f)
                    : new Color(1f, 1f, 1f),
                Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor,
                AlphaScissorThreshold = 0.45f,
                Roughness = 0.35f,
                Metallic = 0.05f,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            };
            m = sm;
        }
        _windowPhotoMats[key] = m;
        return m;
    }

    private static Material _shopfrontMat;

    /// <summary>v0.46 (Ф10.8): витрины первых этажей (магазины, кафе, коммерция) —
    /// днём тёмное витринное стекло, в сумерки/ночью тёплая яркая засветка.</summary>
    internal static Material ShopfrontMat()
    {
        if (_shopfrontMat != null) return _shopfrontMat;
        var sm = new StandardMaterial3D
        {
            AlbedoColor = NightMode
                ? new Color(0.95f, 0.86f, 0.68f)
                : new Color(0.18f, 0.24f, 0.30f),
            Roughness = 0.20f,
            Metallic = 0.15f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
        };
        sm.EmissionEnabled = NightMode;
        sm.Emission = new Color(1.0f, 0.84f, 0.55f);
        sm.EmissionEnergyMultiplier = NightMode ? 2.6f : 0f;
        _shopfrontMat = sm;
        return sm;
    }

    /// <summary>Ф16.10/fix: динамически включает или отключает ночную подсветку
    /// кэшированных материалов окон и витрин при смене времени суток.</summary>
    internal static void SetNightEmission(bool lit, float factor = -1f)
    {
        float f = factor >= 0f ? Math.Clamp(factor, 0f, 1f) : (lit ? 1f : 0f);
        bool on = f > 0.02f;
        foreach (var kv in _glassNight)
        {
            if (kv.Value is StandardMaterial3D sm)
            {
                sm.AlbedoColor = on ? new Color(0.05f, 0.06f, 0.08f) : new Color(0.16f, 0.22f, 0.28f);
                if (kv.Key.EndsWith("_lit"))
                {
                    sm.EmissionEnabled = on;
                    sm.EmissionEnergyMultiplier = 2.3f * f;
                }
            }
        }
        foreach (var kv in _windowPhotoMats)
        {
            if (kv.Value is ShaderMaterial sh)
                sh.SetShaderParameter("glow_energy", 2.1f * f);
            else if (kv.Value is StandardMaterial3D sm)
                sm.AlbedoColor = on ? new Color(0.55f, 0.58f, 0.65f) : new Color(1f, 1f, 1f);
        }
        if (_shopfrontMat is StandardMaterial3D sfm)
        {
            sfm.AlbedoColor = on ? new Color(0.95f, 0.86f, 0.68f) : new Color(0.18f, 0.24f, 0.30f);
            sfm.EmissionEnabled = on;
            sfm.EmissionEnergyMultiplier = 2.6f * f;
        }
    }

    internal static bool IsShopfrontBuilding(Dictionary<string, string> tags)
    {
        if (tags == null) return false;
        if (tags.ContainsKey("shop")) return true;
        string b = (tags.GetValueOrDefault("building") ?? "").ToLowerInvariant();
        if (b is "retail" or "commercial" or "supermarket" or "kiosk") return true;
        string am = (tags.GetValueOrDefault("amenity") ?? "").ToLowerInvariant();
        return am is "cafe" or "restaurant" or "bar" or "fast_food" or "pharmacy" or "bank";
    }

    /// <summary>Материалы OBJ-пропов (v0.23): ключ "prop/&lt;obj&gt;/&lt;mat&gt;".
    /// Альбедо — Kd из .mtl, текстура map_Kd, прозрачность по d.
    /// v0.39: obj-имя с группой ("trees/deciduous") — разбираем с конца;
    /// vertex color (тинт листвы) умножается на альбедо; map_d → scissor;
    /// головка фонаря ночью — эмиссия.</summary>
    private static Material PropMat(string key)
    {
        if (_propMats.TryGetValue(key, out Material m)) return m;
        // v0.47 (Ф10.4): ключ "prop/<obj>/<mat>@<tex>.png" — геометрия
        // базовой модели, альбедо группы перегружено чужой текстурой
        // (клоны sign_parking с табличками restriction-знаков).
        string texOverride = null;
        int at = key.IndexOf('@');
        if (at >= 0) texOverride = key[(at + 1)..];
        string core = at >= 0 ? key[..at] : key;
        var parts = core.Split('/');
        var objName = string.Join('/', parts[1..^1]);
        var g = ObjLoader.Get(objName)?.Groups.Find(gr => gr.Mat == parts[^1]);
        var sm = new StandardMaterial3D
        {
            AlbedoColor = g?.Kd ?? new Color(0.8f, 0.8f, 0.8f),
            Roughness = g != null ? Math.Clamp(1f - g.Ns / 100f, 0.25f, 1f) : 1f,
            Metallic = 0f,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            VertexColorUseAsAlbedo = true,
        };
        if (texOverride != null && g != null)
        {
            // Текстура лежит рядом с базовой моделью (objName — путь папки
            // без "res://props/" префикса); RGBA-альфа (прозрачные углы
            // круглых табличек) — alpha-scissor, как у листвы.
            string tp = texOverride.Contains('/')
                ? texOverride : $"res://props/{objName}/{texOverride}";
            if (ResourceLoader.Exists(tp))
            {
                sm.AlbedoTexture = GD.Load<Texture2D>(tp);
                sm.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
                sm.AlphaScissorThreshold = 0.45f;
            }
        }
        else if (g?.TexPath != null && ResourceLoader.Exists(g.TexPath))
            sm.AlbedoTexture = GD.Load<Texture2D>(g.TexPath);
        if (g is { HasAlphaTex: true } && texOverride == null)
        {
            // v0.39: alpha-scissor вместо Alpha — без сортировки (лес из
            // сотен крон), вырез листвы бинарный.
            sm.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
            sm.AlphaScissorThreshold = 0.45f;
        }
        else if (g is { Alpha: < 1f })
        {
            sm.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
            sm.AlbedoColor = new Color(sm.AlbedoColor, g.Alpha);
        }
        if (NightMode)
        {
            if (key == "prop/infra/lamp/head")
            {
                sm.EmissionEnabled = true;
                sm.Emission = new Color(1.0f, 0.86f, 0.55f);
                sm.EmissionEnergyMultiplier = 2.0f;
            }
            else if (key == "prop/infra/subway_entrance/sign_m")
            {
                sm.EmissionEnabled = true;
                sm.Emission = new Color(0.95f, 0.12f, 0.12f);
                sm.EmissionEnergyMultiplier = 2.4f;
            }
            else if (key == "prop/infra/info_map/screen")
            {
                sm.EmissionEnabled = true;
                sm.Emission = Colors.White;
                sm.EmissionTexture = sm.AlbedoTexture;
                sm.EmissionEnergyMultiplier = 1.3f;
            }
            else if (key == "prop/infra/video_wall/screen")
            {
                sm.EmissionEnabled = true;
                sm.Emission = Colors.White;
                sm.EmissionTexture = sm.AlbedoTexture;
                sm.EmissionEnergyMultiplier = 1.8f;
            }
        }
        _propMats[key] = sm;
        return sm;
    }

    private static Material _plainMat;

    /// <summary>Материал «чистого vertex color» (разметка дорог, линии
    /// парковок). Прежде эти поверхности выбрасывались из текстурированных
    /// мешей — разметка была видна только в подсветке (Pick-буферы).</summary>
    private static Material PlainMat() => _plainMat ??= new StandardMaterial3D
    {
        VertexColorUseAsAlbedo = true,
        Roughness = 1f,
        Metallic = 0f,
        // Шпалы/боковины box-геометрии: winding не гарантируем —
        // двусторонний рендер дешевле и надёжнее.
        CullMode = BaseMaterial3D.CullModeEnum.Disabled,
    };

    /// <summary>Меш с поверхностью на каждый материал (текстуры triplanar).
    /// Вершины дублируют главный буфер Acc — порядок пикера не трогаем.</summary>
    private static ArrayMesh CommitTextured(Acc acc)
    {
        var bufs = acc.MatBuffers();
        if (bufs.Count == 0) return null;
        var mesh = new ArrayMesh();
        foreach (var kv in bufs)
        {
            // "_plain" рендерим (разметка/парковочные линии); прежде
            // поверхность молча выбрасывалась.
            if (kv.Value.V.Count == 0) continue;
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = kv.Value.V.ToArray();
            arrays[(int)Mesh.ArrayType.Normal] = kv.Value.N.ToArray();
            arrays[(int)Mesh.ArrayType.Color] = kv.Value.C.ToArray();
            if (kv.Value.Uv.Count == kv.Value.V.Count)
                arrays[(int)Mesh.ArrayType.TexUV] = kv.Value.Uv.ToArray();
            int idx = mesh.GetSurfaceCount();
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            mesh.SurfaceSetMaterial(idx, kv.Key == "_plain"
                ? PlainMat() : LoadSurfaceMat(kv.Key));
        }
        return mesh.GetSurfaceCount() > 0 ? mesh : null;
    }

    private sealed class ChunkBuf
    {
        public string Mat;
        public List<Vector3> V = new(), N = new();
        public List<Color> C = new();
        public List<Vector2> Uv = new();   // v0.23: UV пропов
    }

    /// <summary>Чанк сцены (Ф5.1): меш-сегмент с дистанцией отсечения.</summary>
    public sealed class ChunkOut
    {
        public ArrayMesh Mesh;
        public Vector3 Center;
        public float RangeEnd;
        // Ф16.1: исходные буферы (deferred-коммит) — для кеша v3
        public List<SurfBuf> Bufs;
    }

    // ------------------------------------------------------------------
    // Ф16.1: отложенный билд (GOR_ASYNC_TILE) — фон без Godot-объектов
    // ------------------------------------------------------------------

    /// <summary>Данные одной поверхности: чистый C# (массивы), безопасно
    /// создаётся в фоновом потоке. Mat=null — без материала (vertex-color,
    /// пикерные меши); "_plain" — PlainMat(); иначе LoadSurfaceMat(mat).</summary>
    public sealed class SurfBuf
    {
        public string Mat;
        public Vector3[] V, N;
        public Color[] C;
        public Vector2[] Uv;
    }

    /// <summary>Чанк (Ф5.1) в отложенном виде: поверхности + центр/радиус.</summary>
    public sealed class ChunkBufOut
    {
        public List<SurfBuf> Surfs = new();
        public Vector3 Center;
        public float RangeEnd;
    }

    private static bool _deferred;

    /// <summary>Единый буфер без per-material сплита — пикерные меши и
    /// landuse (аналог Acc.Commit).</summary>
    private static List<SurfBuf> CommitPlainBufs(Acc acc)
    {
        if (acc.V.Count == 0) return null;
        var buf = new SurfBuf
        {
            Mat = null,
            V = acc.V.ToArray(),
            N = acc.N.ToArray(),
            C = acc.C.Count == acc.V.Count ? acc.C.ToArray() : null,
        };
        return new List<SurfBuf> { buf };
    }

    /// <summary>Per-material буферы (аналог CommitTextured без ArrayMesh).</summary>
    private static List<SurfBuf> CommitTexturedBufs(Acc acc)
    {
        var bufs = acc.MatBuffers();
        var list = new List<SurfBuf>(bufs.Count);
        foreach (var kv in bufs)
        {
            if (kv.Value.V.Count == 0) continue;
            list.Add(new SurfBuf
            {
                Mat = kv.Key,
                V = kv.Value.V.ToArray(),
                N = kv.Value.N.ToArray(),
                C = kv.Value.C.ToArray(),
                Uv = kv.Value.Uv.Count == kv.Value.V.Count
                    ? kv.Value.Uv.ToArray() : null,
            });
        }
        return list;
    }

    /// <summary>Чанковый коммит в отложенном виде (аналог CommitChunked):
    /// та же сетка 8×8 и формула RangeEnd, но без создания ArrayMesh.</summary>
    private static List<ChunkBufOut> CommitChunkedBufs(Acc acc, float extent)
    {
        var bufs = acc.MatBuffers();
        if (bufs.Count == 0) return null;
        int grid = 8;
        float cell = extent / grid;
        var cells = new Dictionary<(int, int, bool), List<ChunkBuf>>();
        foreach (var kv in bufs)
        {
            if (kv.Value.V.Count == 0) continue;
            var V = kv.Value.V;
            var N = kv.Value.N;
            var C = kv.Value.C;
            var UV = kv.Value.Uv;
            bool win = kv.Key.StartsWith("buildingwindow");
            for (int t = 0; t + 2 < V.Count; t += 3)
            {
                var cen = (V[t] + V[t + 1] + V[t + 2]) / 3f;
                int cx = Math.Clamp((int)(cen.X / cell), 0, grid - 1);
                int cz = Math.Clamp((int)(cen.Z / cell), 0, grid - 1);
                if (!cells.TryGetValue((cx, cz, win), out var mats))
                    cells[(cx, cz, win)] = mats = new List<ChunkBuf>();
                var buf = mats.Find(m => m.Mat == kv.Key);
                if (buf == null)
                {
                    buf = new ChunkBuf { Mat = kv.Key };
                    mats.Add(buf);
                }
                for (int k = 0; k < 3; k++)
                {
                    buf.V.Add(V[t + k]);
                    buf.N.Add(N[t + k]);
                    buf.C.Add(C[t + k]);
                    if (UV.Count == V.Count) buf.Uv.Add(UV[t + k]);
                }
            }
        }
        var sceneCen = new Vector3(extent / 2f, 0, extent / 2f);
        float diag = cell * 1.4142f;
        var list = new List<ChunkBufOut>();
        foreach (var kv in cells)
        {
            var outBuf = new ChunkBufOut
            {
                Center = new Vector3((kv.Key.Item1 + 0.5f) * cell, 0,
                    (kv.Key.Item2 + 0.5f) * cell),
            };
            // v0.35 (Ф7.6): оконные чанки скрываются дальше 800 м
            float range = outBuf.Center.DistanceTo(sceneCen) + diag + 250f;
            if (kv.Key.Item3) range = MathF.Min(range, 800f);
            outBuf.RangeEnd = range;
            foreach (var buf in kv.Value)
            {
                if (buf.V.Count == 0) continue;
                outBuf.Surfs.Add(new SurfBuf
                {
                    Mat = buf.Mat,
                    V = buf.V.ToArray(),
                    N = buf.N.ToArray(),
                    C = buf.C.ToArray(),
                    Uv = buf.Uv.Count == buf.V.Count ? buf.Uv.ToArray() : null,
                });
            }
            if (outBuf.Surfs.Count > 0) list.Add(outBuf);
        }
        return list.Count > 0 ? list : null;
    }

    /// <summary>ArrayMesh из буферов поверхностей — ТОЛЬКО главный поток
    /// (материалы: null → без материала, "_plain" → PlainMat(), иначе
    /// LoadSurfaceMat). Используется CommitPending и загрузкой кеша v3.</summary>
    internal static ArrayMesh MeshFromSurfs(List<SurfBuf> bufs)
    {
        if (bufs == null || bufs.Count == 0) return null;
        var mesh = new ArrayMesh();
        foreach (var b in bufs)
        {
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = b.V;
            arrays[(int)Mesh.ArrayType.Normal] = b.N;
            if (b.C != null && b.C.Length == b.V.Length)
                arrays[(int)Mesh.ArrayType.Color] = b.C;
            if (b.Uv != null && b.Uv.Length == b.V.Length)
                arrays[(int)Mesh.ArrayType.TexUV] = b.Uv;
            int idx = mesh.GetSurfaceCount();
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            if (b.Mat != null)
                mesh.SurfaceSetMaterial(idx, b.Mat == "_plain"
                    ? PlainMat() : LoadSurfaceMat(b.Mat));
        }
        return mesh.GetSurfaceCount() > 0 ? mesh : null;
    }

    private static List<ChunkOut> ChunksFromBufs(List<ChunkBufOut> bufChunks)
    {
        if (bufChunks == null) return null;
        var list = new List<ChunkOut>(bufChunks.Count);
        foreach (var cb in bufChunks)
        {
            var mesh = MeshFromSurfs(cb.Surfs);
            if (mesh == null) continue;
            list.Add(new ChunkOut
            {
                Mesh = mesh,
                Center = cb.Center,
                RangeEnd = cb.RangeEnd,
                Bufs = cb.Surfs,
            });
        }
        return list.Count > 0 ? list : null;
    }

    /// <summary>
    /// Ф16.1: коммит отложенных буферов на главном потоке — ArrayMesh,
    /// материалы и POI-прототипы (Godot-объекты нельзя создавать из
    /// фонового потока). Вызывается до первого потребления Result
    /// (узлы/пикер/сохранение кеша). После коммита буферы остаются в res
    /// для сохранения кеша v3 — освобождает DropDeferredBufs.
    /// </summary>
    internal static void CommitPending(Result res)
    {
        if (res == null || !res.HasDeferredBufs) return;
        res.BuildingsPick = MeshFromSurfs(res.DefBuildingsPick);
        res.RoadsPick = MeshFromSurfs(res.DefRoadsPick);
        res.BarriersPick = MeshFromSurfs(res.DefBarriersPick);
        if (res.DefBuildingChunks != null)
            res.BuildingChunks = ChunksFromBufs(res.DefBuildingChunks);
        if (res.DefRoadChunks != null)
            res.RoadChunks = ChunksFromBufs(res.DefRoadChunks);
        if (res.DefBarrierChunks != null)
            res.BarrierChunks = ChunksFromBufs(res.DefBarrierChunks);
        res.Buildings = res.DefBuildings != null
            ? (MeshFromSurfs(res.DefBuildings) ?? res.BuildingsPick) : null;
        res.Roads = res.DefRoads != null
            ? (MeshFromSurfs(res.DefRoads) ?? res.RoadsPick) : null;
        res.Water = MeshFromSurfs(res.DefWater) ??
            MeshFromSurfs(res.DefWaterPlain);
        res.Landuse = MeshFromSurfs(res.DefLanduse);
        res.Barriers = res.DefBarriers != null
            ? (MeshFromSurfs(res.DefBarriers) ?? res.BarriersPick) : null;
        // POI-прототипы: процедурные (PoiMesh.Bake) и OBJ (кеш ArrayMesh).
        foreach (var g in res.Poi)
            if (g.Mesh == null)
                g.Mesh = g.ProtoName == null
                    ? PoiMesh.Bake(g.Name)
                    : GetOrBuildObjArrayMesh(g.ProtoName, g.ProtoTex,
                        g.ProtoTint, g.ProtoOnlyTint);
    }

    /// <summary>Освободить отложенные буферы (после монтирования нод и
    /// сохранения кеша) — экономия ~двойного объёма массивов тайла.</summary>
    public static void DropDeferredBufs(Result res)
    {
        if (res == null) return;
        res.DefBuildings = res.DefRoads = res.DefWater = null;
        res.DefWaterPlain = res.DefLanduse = res.DefBarriers = null;
        res.DefBuildingsPick = res.DefRoadsPick = res.DefBarriersPick = null;
        res.DefBuildingChunks = res.DefRoadChunks = res.DefBarrierChunks = null;
    }

    /// <summary>Дескриптор прототипа OBJ-пропа. В отложенном билде ArrayMesh
    /// не создаётся (нельзя из фона) — хранится ключ для CommitPending и
    /// AABB из сырых вершин ObjLoader (равен ArrayMesh.GetAabb).</summary>
    internal sealed class PoiProto
    {
        public ArrayMesh Mesh;   // null в отложенном билде
        public Aabb Box;
        public string Name, Tex, Tint;
        public bool OnlyTint;
        public bool Empty => Mesh == null && Box.Size.LengthSquared() <= 0f;
    }

    internal static PoiProto GetOrBuildObjProto(string name,
        string texOverride = null, string tintMat = null, bool onlyTint = false)
    {
        var proto = new PoiProto
        {
            Name = name, Tex = texOverride, Tint = tintMat, OnlyTint = onlyTint,
        };
        if (!_deferred)
        {
            proto.Mesh = GetOrBuildObjArrayMesh(name, texOverride, tintMat, onlyTint);
            if (proto.Mesh != null) proto.Box = proto.Mesh.GetAabb();
            return proto;
        }
        var obj = ObjLoader.Get(name);
        if (obj == null) return proto;
        // Фильтр групп — как в GetOrBuildObjArrayMesh (tint-логика).
        var mn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
        var mx = new Vector3(float.MinValue, float.MinValue, float.MinValue);
        bool have = false;
        foreach (var g in obj.Groups)
        {
            if (tintMat != null && onlyTint != (g.Mat == tintMat)) continue;
            if (g.V.Count == 0) continue;
            have = true;
            foreach (var v in g.V)
            {
                if (v.X < mn.X) mn.X = v.X;
                if (v.Y < mn.Y) mn.Y = v.Y;
                if (v.Z < mn.Z) mn.Z = v.Z;
                if (v.X > mx.X) mx.X = v.X;
                if (v.Y > mx.Y) mx.Y = v.Y;
                if (v.Z > mx.Z) mx.Z = v.Z;
            }
        }
        if (have) proto.Box = new Aabb(mn, mx - mn);
        return proto;
    }

    /// <summary>Чанковый коммит (Ф5.1): разбивает текстурированный Acc на
    /// сетку 8×8 по центроидам треугольников; узел на чанк получает
    /// frustum-отсечение Godot и visibility-range по дистанции камеры.</summary>
    private static List<ChunkOut> CommitChunked(Acc acc, float extent)
    {
        var bufs = acc.MatBuffers();
        if (bufs.Count == 0) return null;
        int grid = 8;
        float cell = extent / grid;
        // v0.35 (Ф7.6): окна (стекло/рамы) — в СВОИ чанки: у их узлов
        // RangeEnd 800 м — за 800 м стены видны, окна исчезают (LOD).
        var cells = new Dictionary<(int, int, bool), List<ChunkBuf>>();
        foreach (var kv in bufs)
        {
            // "_plain" (разметка) — тоже рендерим: vertex-color материал.
            if (kv.Value.V.Count == 0) continue;
            var V = kv.Value.V;
            var N = kv.Value.N;
            var C = kv.Value.C;
            var UV = kv.Value.Uv;
            bool win = kv.Key.StartsWith("buildingwindow");
            for (int t = 0; t + 2 < V.Count; t += 3)
            {
                var cen = (V[t] + V[t + 1] + V[t + 2]) / 3f;
                int cx = Math.Clamp((int)(cen.X / cell), 0, grid - 1);
                int cz = Math.Clamp((int)(cen.Z / cell), 0, grid - 1);
                if (!cells.TryGetValue((cx, cz, win), out var mats))
                    cells[(cx, cz, win)] = mats = new List<ChunkBuf>();
                var buf = mats.Find(m => m.Mat == kv.Key);
                if (buf == null)
                {
                    buf = new ChunkBuf { Mat = kv.Key };
                    mats.Add(buf);
                }
                for (int k = 0; k < 3; k++)
                {
                    buf.V.Add(V[t + k]);
                    buf.N.Add(N[t + k]);
                    buf.C.Add(C[t + k]);
                    if (UV.Count == V.Count) buf.Uv.Add(UV[t + k]);
                }
            }
        }
        var sceneCen = new Vector3(extent / 2f, 0, extent / 2f);
        float diag = cell * 1.4142f;
        var list = new List<ChunkOut>();
        foreach (var kv in cells)
        {
            var mesh = new ArrayMesh();
            foreach (var buf in kv.Value)
            {
                if (buf.V.Count == 0) continue;
                var arrays = new Godot.Collections.Array();
                arrays.Resize((int)Mesh.ArrayType.Max);
                arrays[(int)Mesh.ArrayType.Vertex] = buf.V.ToArray();
                arrays[(int)Mesh.ArrayType.Normal] = buf.N.ToArray();
                arrays[(int)Mesh.ArrayType.Color] = buf.C.ToArray();
                if (buf.Uv.Count == buf.V.Count)
                    arrays[(int)Mesh.ArrayType.TexUV] = buf.Uv.ToArray();
                int idx = mesh.GetSurfaceCount();
                mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles,
                    arrays);
                mesh.SurfaceSetMaterial(idx, buf.Mat == "_plain"
                    ? PlainMat() : LoadSurfaceMat(buf.Mat));
            }
            if (mesh.GetSurfaceCount() == 0) continue;
            var center = new Vector3((kv.Key.Item1 + 0.5f) * cell, 0,
                (kv.Key.Item2 + 0.5f) * cell);
            // v0.35 (Ф7.6): оконные чанки скрываются дальше 800 м
            float range = center.DistanceTo(sceneCen) + diag + 250f;
            if (kv.Key.Item3) range = MathF.Min(range, 800f);
            list.Add(new ChunkOut
            {
                Mesh = mesh,
                Center = center,
                RangeEnd = range,
            });
        }
        return list.Count > 0 ? list : null;
    }

    /// <summary>Собирать записи объектов для пикера (ставит Main до Build).</summary>
    public static bool CollectPicks;

    private const float ClosedEps = 0.05f; // допуск замыкания/дублей, м
    private const float ClipMargin = 25f;  // допуск клиппинга у рамки bbox, м

    /// <summary>
    /// Записывает диапазон вершин [start, acc.VertCount) как один OSM-объект.
    /// Пустой диапазон пропускает; несколько порций подряд одного объекта
    /// (обрезанные "run"ы пути, кольца мультиполигона) склеиваются в одну запись.
    /// </summary>
    /// <summary>Отладочный журнал в файл (переживает SIGKILL — stdout буферизуется).</summary>
    internal static void DbgFile(string msg)
    {
        try
        {
            File.AppendAllText("/tmp/gor_dbg.log",
                $"{DateTime.Now:HH:mm:ss.fff} {msg}\n");
        }
        catch { /* отладка не критична */ }
    }

    private static void Record(Result res, Acc acc, int start, int src,
        string osmType, long id, Dictionary<string, string> tags, string category)
    {
        RecordInstancedProxies(res, osmType, id, tags, category); // v0.68
        if (!CollectPicks) return;
        int end = acc.VertCount;
        if (end == start) return;
        var last = res.Pickables.Count > 0 ? res.Pickables[^1] : null;
        if (last != null && last.Src == src && last.OsmType == osmType &&
            last.Id == id && last.Category == category &&
            last.Start + last.Count == start)
        {
            last.Count = end - last.Start;
            return;
        }
        res.Pickables.Add(new OsmPickInfo
        {
            Src = src, Start = start, Count = end - start,
            OsmType = osmType, Id = id, Category = category,
            Tags = tags, Name = tags?.GetValueOrDefault("name"),
        });
    }

    /// <summary>v0.68 (баг-фикс): инстансированные OBJ-пропы (v0.48, через
    /// MultiMesh) не растят VertCount acc — Record молчал, пропы не
    /// выделялись. Каждый инстанс, накопленный с прошлого Record, получает
    /// прокси-запись: бокс по мировому AABB в источнике PickProxyAcc.
    /// Вызывается в начале Record — поэтому инстансы приписываются
    /// первому же Record-вызову после эмиссии (тот же узел/way).</summary>
    private static void RecordInstancedProxies(Result res,
        string osmType, long id, Dictionary<string, string> tags,
        string category)
    {
        if (!CollectPicks) return;
        int end = res.PoiInstLog.Count;
        if (end == res.PoiInstConsumed) return;
        res.PickProxyAcc ??= new Acc { SkipMainColor = true };
        var acc = res.PickProxyAcc;
        var white = new Color(1f, 1f, 1f);
        for (int i = res.PoiInstConsumed; i < end; i++)
        {
            var (xf, mn, mx, model) = res.PoiInstLog[i];
            int start = acc.VertCount;
            EmitProxyBox(acc, mn, mx, white);
            res.Pickables.Add(new OsmPickInfo
            {
                Src = -1, Start = start, Count = acc.VertCount - start,
                OsmType = osmType, Id = id, Category = category,
                Tags = tags, Name = tags?.GetValueOrDefault("name"),
                Model = model, InstXf = xf,
            });
        }
        res.PoiInstConsumed = end;
    }

    /// <summary>v0.68: 12-треугольный бокс по мировому AABB (нормали по
    /// граням; двусторонний CPU-рейкаст пикера — winding не критичен).</summary>
    private static void EmitProxyBox(Acc acc, Vector3 mn, Vector3 mx,
        Color col)
    {
        var a = new Vector3(mn.X, mn.Y, mn.Z);
        var b = new Vector3(mx.X, mn.Y, mn.Z);
        var c = new Vector3(mx.X, mn.Y, mx.Z);
        var d = new Vector3(mn.X, mn.Y, mx.Z);
        var e = new Vector3(mn.X, mx.Y, mn.Z);
        var f = new Vector3(mx.X, mx.Y, mn.Z);
        var g = new Vector3(mx.X, mx.Y, mx.Z);
        var h = new Vector3(mn.X, mx.Y, mx.Z);
        void Quad(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, Vector3 n)
        {
            acc.Tri(p0, n, p1, n, p2, n, col);
            acc.Tri(p0, n, p2, n, p3, n, col);
        }
        Quad(a, d, c, b, Vector3.Down);
        Quad(e, f, g, h, Vector3.Up);
        Quad(a, b, f, e, new Vector3(0, 0, -1));
        Quad(d, h, g, c, new Vector3(0, 0, 1));
        Quad(a, e, h, d, new Vector3(-1, 0, 0));
        Quad(b, c, g, f, new Vector3(1, 0, 0));
    }

    // ------------------------------------------------------------------
    // Накопитель треугольников (неindexed: вершины в порядке треугольников)
    // ------------------------------------------------------------------

    internal sealed class Acc
    {
        public readonly List<Vector3> V = new();
        public readonly List<Vector3> N = new();
        public readonly List<Color> C = new();
        // v0.23: UV для OBJ-пропов (текстурированные стены их не читают —
        // triplanar, поэтому для не-пропов остаются нулевые).
        public readonly List<Vector2> Uv = new();

        /// <summary>v0.40: пресайз под финальный объём вершин — исключает
        /// удвоение списков 4M→8M (транзиентный пик ~+0.4 ГБ, OOM).</summary>
        public Acc(int capHint = 0)
        {
            if (capHint > 0)
            {
                V.Capacity = capHint;
                N.Capacity = capHint;
                C.Capacity = capHint;
                Uv.Capacity = capHint;
            }
        }

        /// <summary>v0.40: не дублировать цвета/UV в главных списках — для
        /// acc, которые уходят ТОЛЬКО в текстурированные чанки (барьеры/
        /// пропы/деревья): пикерный меш читает позиции+нормали, цвета
        /// рендерятся из per-material буферов. Экономия ~0.24 ГБ.</summary>
        public bool SkipMainColor;

        public int VertCount => V.Count;

        // --- per-material буферы (текстурированные поверхности) ---
        private string _matKey = "_plain";
        private readonly Dictionary<string, List<Vector3>> _matV = new();
        private readonly Dictionary<string, List<Vector3>> _matN = new();
        private readonly Dictionary<string, List<Color>> _matC = new();
        private readonly Dictionary<string, List<Vector2>> _matUv = new();

        /// <summary>Ключ материала последующих треугольников — путь текстуры
        /// от res://materials/ (например "buildingwall/brick"); null → без
        /// материала (чистый vertex color).</summary>
        public void SetMaterial(string key)
        {
            _matKey = string.IsNullOrEmpty(key) ? "_plain" : key;
            if (!_matV.ContainsKey(_matKey))
            {
                _matV[_matKey] = new List<Vector3>();
                _matN[_matKey] = new List<Vector3>();
                _matC[_matKey] = new List<Color>();
                _matUv[_matKey] = new List<Vector2>();
            }
        }

        /// <summary>Буферы по материалам — для CommitTextured.</summary>
        /// <summary>Ф15.1: освобождает управляемые списки вершин сразу после Commit/CommitChunked.</summary>
        public void Release()
        {
            V.Clear(); V.TrimExcess();
            N.Clear(); N.TrimExcess();
            C.Clear(); C.TrimExcess();
            Uv.Clear(); Uv.TrimExcess();
            foreach (var l in _matV.Values) { l.Clear(); l.TrimExcess(); }
            foreach (var l in _matN.Values) { l.Clear(); l.TrimExcess(); }
            foreach (var l in _matC.Values) { l.Clear(); l.TrimExcess(); }
            foreach (var l in _matUv.Values) { l.Clear(); l.TrimExcess(); }
            _matV.Clear(); _matN.Clear(); _matC.Clear(); _matUv.Clear();
        }

        public Dictionary<string, (List<Vector3> V, List<Vector3> N,
            List<Color> C, List<Vector2> Uv)> MatBuffers()
        {
            var d = new Dictionary<string, (List<Vector3>, List<Vector3>,
                List<Color>, List<Vector2>)>();
            foreach (var kv in _matV)
                d[kv.Key] = (kv.Value, _matN[kv.Key], _matC[kv.Key],
                    _matUv[kv.Key]);
            return d;
        }

        public void Tri(Vector3 a, Vector3 na, Vector3 b, Vector3 nb,
            Vector3 c, Vector3 nc, Color col,
            Vector2 uva = default, Vector2 uvb = default, Vector2 uvc = default)
        {
            V.Add(a); N.Add(na);
            V.Add(b); N.Add(nb);
            V.Add(c); N.Add(nc);
            if (!SkipMainColor)
            {
                C.Add(col); C.Add(col); C.Add(col);
                Uv.Add(uva); Uv.Add(uvb); Uv.Add(uvc);
            }
            if (_matV.TryGetValue(_matKey, out var mv))
            {
                mv.Add(a); mv.Add(b); mv.Add(c);
                _matN[_matKey].Add(na); _matN[_matKey].Add(nb);
                _matN[_matKey].Add(nc);
                _matC[_matKey].Add(col); _matC[_matKey].Add(col);
                _matC[_matKey].Add(col);
                _matUv[_matKey].Add(uva); _matUv[_matKey].Add(uvb);
                _matUv[_matKey].Add(uvc);
            }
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

        /// <summary>Наклонная грань (скаты крыш) с нормалью по геометрии;
        /// winding исправляется так, чтобы нормаль смотрела вверх.</summary>
        public void TriUpN(Vector3 a, Vector3 b, Vector3 c, Color col)
        {
            var n = (b - a).Cross(c - a);
            if (n.LengthSquared() > 1e-10f) n = n.Normalized();
            else n = Vector3.Up;
            if (n.Y >= 0f)
                Tri(a, n, b, n, c, n, col);
            else
            {
                n = -n;
                Tri(a, n, c, n, b, n, col);
            }
        }

        public ArrayMesh Commit()
        {
            if (V.Count == 0) return null;
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = V.ToArray();
            arrays[(int)Mesh.ArrayType.Normal] = N.ToArray();
            // v0.40: при SkipMainColor цветов меньше вершин — пикерный
            // меш без цвета (используется только для луча)
            if (C.Count == V.Count)
                arrays[(int)Mesh.ArrayType.Color] = C.ToArray();
            var mesh = new ArrayMesh();
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            return mesh;
        }
    }

    // ------------------------------------------------------------------
    // Точка входа
    // ------------------------------------------------------------------

    /// <summary>v0.48 (Ф10.9): инстансинг OBJ-пропов через MultiMesh вместо
    /// впекания в barAcc. GOR_PROP_INSTANCING=0 возвращает прежнее впекание.</summary>
    internal static readonly bool PropInstancingEnabled =
        System.Environment.GetEnvironmentVariable("GOR_PROP_INSTANCING") != "0";

    private static Result _activeRes;

    /// <summary>
    /// v0.57.2 (GOR_DEDUP_PARTS=1): дедуп детализированных корпусов —
    /// «нехорошая практика OSM», когда поверх детального здания
    /// (building:part) начерчен отдельный грубый корпус (building=*),
    /// и при рендере грубый бокс режет/прячет детальные части.
    /// Порт ClearPartsedBuilding/IsUseInParts из Unity-рендера
    /// пользователя (BuildingMaker.cs): корпус БЕЗ building:part
    /// удаляется из выборки, если его состав полностью повторяется
    /// building:part-объектами:
    ///  - way-корпус: part-way повторяет его точный набор узлов
    ///    (равные количества, все узлы part содержатся в main);
    ///  - relation-корпус: part-relation имеет общий way-член.
    /// Outline/parts корректных type=building отношений (Simple 3D)
    /// не трогаются — билдер и так не рендерит их outline.
    /// </summary>
    /// <returns>число удалённых way- и relation-корпусов</returns>
    public static (int Ways, int Relations) DeduplicatePartedBuildings(OsmData osm)
    {
        if (osm?.Ways == null) return (0, 0);

        static bool HasPart(Dictionary<string, string> t) =>
            t != null && t.ContainsKey("building:part");
        static bool IsBuilding(Dictionary<string, string> t) =>
            t != null && t.TryGetValue("building", out string b) && b != "no";

        // Защита членов type=building отношений (way и relation — их outline скрывает BuildCore при наличии parts,
        // сохраняя объект в OsmData для адресных табличек и пикера)
        var outlineIds = new HashSet<long>();
        var outlineRelIds = new HashSet<long>();
        foreach (OsmRelation rel in osm.Relations)
        {
            if (rel.Tags == null ||
                !rel.Tags.TryGetValue("type", out string rt) || rt != "building")
                continue;
            foreach (OsmMember m in rel.Members ?? new List<OsmMember>())
            {
                if (m.Type == "way") outlineIds.Add(m.Ref);
                else if (m.Type == "relation") outlineRelIds.Add(m.Ref);
            }
        }

        // Предрасчёт геометрии только для наземных (MinHeight <= 0.5 м) building:part
        static double PolyAreaDeg2(double[][] g)
        {
            if (g == null || g.Length < 3) return 0;
            double s = 0;
            for (int i = 0; i < g.Length; i++)
            {
                int j = (i + 1) % g.Length;
                s += g[i][1] * g[j][0] - g[j][1] * g[i][0];
            }
            return Math.Abs(s) * 0.5;
        }
        static bool PointInGeoPoly(double lat, double lon, double[][] g)
        {
            bool inside = false;
            for (int i = 0, j = g.Length - 1; i < g.Length; j = i++)
            {
                double yi = g[i][0], xi = g[i][1];
                double yj = g[j][0], xj = g[j][1];
                if (((yi > lat) != (yj > lat)) &&
                    (lon < (xj - xi) * (lat - yi) / ((yj - yi) == 0 ? 1e-12 : (yj - yi)) + xi))
                    inside = !inside;
            }
            return inside;
        }

        List<(OsmWay w, double area, double cLat, double cLon, bool ground)> partWays = new();
        foreach (OsmWay w in osm.Ways)
        {
            if (!HasPart(w.Tags)) continue;
            bool ground = BuildingSpec.Parse(w.Tags, Colors.White).MinHeight <= 0.5f;
            double area = 0, cLat = 0, cLon = 0;
            if (w.Geometry is { Length: >= 3 })
            {
                area = PolyAreaDeg2(w.Geometry);
                int n = w.Geometry.Length;
                for (int i = 0; i < n; i++) { cLat += w.Geometry[i][0]; cLon += w.Geometry[i][1]; }
                cLat /= n; cLon /= n;
            }
            partWays.Add((w, area, cLat, cLon, ground));
        }
        List<(OsmRelation r, bool ground)> partRels = new();
        foreach (OsmRelation r in osm.Relations)
        {
            if (!HasPart(r.Tags)) continue;
            bool ground = BuildingSpec.Parse(r.Tags, Colors.White).MinHeight <= 0.5f;
            partRels.Add((r, ground));
        }
        if (partWays.Count == 0 && partRels.Count == 0) return (0, 0);

        var dropWays = new List<OsmWay>();
        foreach (OsmWay w in osm.Ways)
        {
            if (outlineIds.Contains(w.Id)) continue;
            if (!IsBuilding(w.Tags) || HasPart(w.Tags)) continue;
            bool drop = false;
            if (w.NodeIds is { Length: > 0 })
            {
                HashSet<long> mainNodes = null;
                foreach (var (p, _, _, _, ground) in partWays)
                {
                    if (!ground || p.NodeIds == null || p.NodeIds.Length != w.NodeIds.Length)
                        continue;
                    mainNodes ??= new HashSet<long>(w.NodeIds);
                    bool all = true;
                    foreach (long id in p.NodeIds)
                        if (!mainNodes.Contains(id)) { all = false; break; }
                    if (all) { drop = true; break; }
                }
            }
            if (!drop && w.Geometry is { Length: >= 3 })
            {
                double areaW = PolyAreaDeg2(w.Geometry);
                if (areaW > 0)
                {
                    double minLat = double.MaxValue, maxLat = double.MinValue;
                    double minLon = double.MaxValue, maxLon = double.MinValue;
                    foreach (var pt in w.Geometry)
                    {
                        if (pt[0] < minLat) minLat = pt[0]; if (pt[0] > maxLat) maxLat = pt[0];
                        if (pt[1] < minLon) minLon = pt[1]; if (pt[1] > maxLon) maxLon = pt[1];
                    }
                    double covered = 0;
                    foreach (var (p, pArea, cLat, cLon, ground) in partWays)
                    {
                        if (!ground || pArea <= 0) continue;
                        if (cLat < minLat || cLat > maxLat || cLon < minLon || cLon > maxLon) continue;
                        if (PointInGeoPoly(cLat, cLon, w.Geometry))
                            covered += pArea;
                    }
                    if (covered >= areaW * 0.45)
                        drop = true;
                }
            }
            if (drop) dropWays.Add(w);
        }

        var dropRels = new List<OsmRelation>();
        foreach (OsmRelation rel in osm.Relations)
        {
            if (outlineRelIds.Contains(rel.Id)) continue;
            if (!IsBuilding(rel.Tags) || HasPart(rel.Tags)) continue;
            var mainIds = new HashSet<long>();
            foreach (OsmMember m in rel.Members ?? new List<OsmMember>())
                if (m.Type == "way") mainIds.Add(m.Ref);
            if (mainIds.Count == 0) continue;
            foreach (var (pr, ground) in partRels)
            {
                if (!ground) continue;
                bool hit = false;
                foreach (OsmMember m in pr.Members ?? new List<OsmMember>())
                    if (m.Type == "way" && mainIds.Contains(m.Ref))
                    { hit = true; break; }
                if (hit) { dropRels.Add(rel); break; }
            }
        }

        if (dropWays.Count > 0)
        {
            var ids = new HashSet<long>(dropWays.Select(x => x.Id));
            osm.Ways.RemoveAll(x => ids.Contains(x.Id));
        }
        if (dropRels.Count > 0)
        {
            var ids = new HashSet<long>(dropRels.Select(x => x.Id));
            osm.Relations.RemoveAll(x => ids.Contains(x.Id));
        }
        return (dropWays.Count, dropRels.Count);
    }

    public static Result Build(OsmData osm, TerrainData grid, OsmGeoFrame frame,
        bool defer = false)
    {
        PlinthSegs = 0; LitWins = 0; PhotoWins = 0; FoamSegs = 0; ShopfrontWins = 0;
        var res = new Result();
        _activeRes = res;
        _deferred = defer;
        try
        {
            return BuildCore(osm, grid, frame, res);
        }
        finally
        {
            _activeRes = null;
            _deferred = false;
        }
    }

    private static Result BuildCore(OsmData osm, TerrainData grid, OsmGeoFrame frame, Result res)
    {
        CurrentBudgetTier = 0;
        var bAcc = new Acc();
        var rAcc = new Acc();
        // v0.48 (Ф10.9): OBJ-пропы ушли в MultiMesh (osm_poi_obj_*), поэтому
        // barAcc содержит только линейные барьеры/пирсы — пресайз 500k вместо 4.6M.
        var barAcc = new Acc(PropInstancingEnabled ? 500_000 : 4_600_000)
        {
            SkipMainColor = true,
        };
        var wAcc = new Acc();
        var lAcc = new Acc();
        float extent = grid.StepX * (grid.W - 1);

        var wayById = new Dictionary<long, OsmWay>(osm.Ways.Count);
        foreach (OsmWay w in osm.Ways) wayById[w.Id] = w;

        _curDoorPositions = res.DoorPositions;
        // --- предварительный сбор узлов entrance=* для разведения окон и дверей ---
        foreach (OsmNode ndD in osm.Nodes)
        {
            if (ndD.Tags != null && (ndD.Tags.ContainsKey("entrance") || ndD.Tags.ContainsKey("door")))
            {
                var (dx, dz) = frame.ToWorld(ndD.Lat, ndD.Lon);
                res.DoorPositions.Add(new Vector2((float)dx, (float)dz));
            }
        }

        // --- простые пути ---
        // Отношения type=building (Simple 3D): outline (way или relation) не рендерим,
        // ЕСЛИ в данных присутствует хотя бы один его part; parts (way и relation) рендерим.
        var waySet = new HashSet<long>(osm.Ways.Count);
        foreach (var w in osm.Ways)
            if (w.Geometry is { Length: >= 3 }) waySet.Add(w.Id);
        var relSet = new HashSet<long>(osm.Relations.Count);
        foreach (var r in osm.Relations)
            relSet.Add(r.Id);

        var relOutlineIds = new HashSet<long>();
        var relPartIds = new HashSet<long>();
        var relOutlineRelIds = new HashSet<long>();
        var relPartRelIds = new HashSet<long>();
        foreach (OsmRelation rel in osm.Relations)
        {
            if (rel.Tags == null ||
                !rel.Tags.TryGetValue("type", out string rType) ||
                rType != "building") continue;
            bool hasPart = false;
            foreach (var m in rel.Members ?? new List<OsmMember>())
            {
                if (m.Role != "part") continue;
                if (m.Type == "way" && waySet.Contains(m.Ref)) { hasPart = true; break; }
                if (m.Type == "relation" && relSet.Contains(m.Ref)) { hasPart = true; break; }
            }
            foreach (var m in rel.Members ?? new List<OsmMember>())
            {
                if (m.Type == "way")
                {
                    if (m.Role == "outline" && hasPart) relOutlineIds.Add(m.Ref);
                    else if (m.Role == "part") relPartIds.Add(m.Ref);
                }
                else if (m.Type == "relation")
                {
                    if (m.Role == "outline" && hasPart) relOutlineRelIds.Add(m.Ref);
                    else if (m.Role == "part") relPartRelIds.Add(m.Ref);
                }
            }
        }

        var swBuild = System.Diagnostics.Stopwatch.StartNew();
        int wayIdx = 0;
        var coastWays = new List<OsmWay>();   // море строим после цикла (Ф1.2)
        var trafficSegs = new List<LivingCity.TrafficSegment>();
        var stopNodes = new List<Vector3>();
        var pedSegs = new List<LivingCity.PedestrianSegment>();
        var pedSignals = new List<Vector3>();
        // v0.20: вся вода — материал sea.tres (roughness 0.12, метал. 0.05):
        // отражение неба/солнца вместо матовой краски. Цвет остаётся
        // vertex-color (albedo).
        wAcc.SetMaterial("sea");
        foreach (OsmWay w in osm.Ways)
        {
            wayIdx++;
            if (wayIdx % 20000 == 0)
                GD.Print($"[bld] ways {wayIdx}/{osm.Ways.Count} " +
                         $"t={swBuild.ElapsedMilliseconds} мс");
            res.PoiInstConsumed = res.PoiInstLog.Count; // v0.68: сброс чужих прокси
            if (w.Tags == null || w.Geometry is not { Length: >= 2 }) continue;
            NotImplementedLog.Begin($"way {w.Id}");
            try
            {
            bool bPart = w.Tags.ContainsKey("building:part") ||
                relPartIds.Contains(w.Id);
            if ((w.Tags.ContainsKey("building") &&
                    !relOutlineIds.Contains(w.Id)) || bPart)
            {
                var ring = PolygonToWorld(w.Geometry, frame, extent, res, out bool full);
                if (ring == null) continue;
                // v0.14 (Ф2.2): резервуар/силос — цилиндр, а не
                // параллелепипед. В Ейске все танки тегированы
                // man_made=* + building=yes, поэтому перехват по обоим.
                bool isTankShape =
                    (w.Tags.TryGetValue("building", out string btT) &&
                     btT == "storage_tank") ||
                    (w.Tags.TryGetValue("man_made", out string mmB) &&
                     (mmB == "storage_tank" || mmB == "silo"));
                if (isTankShape)
                {
                    int sT = bAcc.VertCount;
                    EmitTank(ring, w.Tags, grid, bAcc,
                        w.Tags.GetValueOrDefault("man_made") == "silo"
                            ? ManMadeSpec.SiloDefaultH
                            : ManMadeSpec.TankDefaultH);
                    Record(res, bAcc, sT, 0, "way", w.Id, w.Tags, "tank");
                    res.TankCount++;
                    continue;
                }
                int s = bAcc.VertCount;
                BuildBuilding(w.Tags, ring, null, grid, bAcc, res, w.Id, isPart: bPart);
                Record(res, bAcc, s, 0, "way", w.Id, w.Tags, "building");
            }
            else if (w.Tags.TryGetValue("highway", out string hw))
            {
                if (IsTunnel(w.Tags)) { res.TunnelsSkipped++; continue; }
                bool bridge = IsBridge(w.Tags);
                var runs = ClipToWorldRuns(w.Geometry, frame, extent);
                // Пешеходная площадь (area=yes) — полигоном, не лентой (Ф4.2).
                if (w.Tags.GetValueOrDefault("area") == "yes" &&
                    hw is "pedestrian" or "footway" or "plaza")
                {
                    BuildPedArea(w, frame, grid, rAcc, res);
                    continue;
                }
                var rspec = RoadSpec.Parse(w.Tags, hw);
                float roadLift = rspec.Layer < 0
                    ? UndergroundDepth(rspec.Layer) : rspec.Lift;
                var st = new RibbonStyle(rspec.FullWidth / 2f,
                    rspec.SurfaceColor,
                    roadLift,
                    rspec.InclineSm,
                    rspec.Layer);
                int s = rAcc.VertCount;
                // v0.29: изношенный асфальт с трещинами/заплатками —
                // ~45% дорог по hash (детерминировано по way id)
                string surfKey = rspec.SurfaceKey;
                if (surfKey == "asphalt" && Hash01(w.Id, 71) < 0.45f)
                    surfKey = "asphalt_worn";
                rAcc.SetMaterial("roadsurface/" + surfKey);
                foreach (var rawRun in runs)
                {
                    // Ф13.1: адаптивная тесселяция полотна по рельефу (защита от проваливания на склонах)
                    var run = (!bridge && !rspec.InclineSm)
                        ? TessellateRoadRun(rawRun, grid) : rawRun;
                    BuildRibbonRun(run, st, grid, rAcc, res, true, bridge, barAcc);
                    // v0.36: lit=yes — процедурные фонари вдоль дороги
                    if (!bridge && rspec.Layer >= 0 &&
                        w.Tags.GetValueOrDefault("lit") is "yes" or "true" or "1")
                        EmitRoadLamps(run, rspec.FullWidth / 2f, grid,
                            barAcc, res);
                    // Ф14.3: контактная сеть троллейбуса (trolley_wire=yes) на высоте 5.6 м
                    if (!bridge && rspec.Layer >= 0 &&
                        w.Tags.GetValueOrDefault("trolley_wire") is "yes" or "true" or "1")
                        EmitTrolleyWire(run, grid, barAcc);
                    if (!bridge)
                    {
                        float half = rspec.FullWidth / 2f;
                        bool urban = hw is "residential" or "unclassified"
                            or "living_street" or "service" or "tertiary"
                            or "secondary" or "primary" or "track";
                        if (urban)
                        {
                            rAcc.SetMaterial(Hash01(w.Id, 93) < 0.5f
                                ? "roadsurface/gravel" : "roadsurface/dirt");
                            if (!rspec.SidewalkLeft)
                                BuildShoulderRun(run, 1, half, 0.45f,
                                    roadLift, grid, rAcc);
                            if (!rspec.SidewalkRight)
                                BuildShoulderRun(run, -1, half, 0.45f,
                                    roadLift, grid, rAcc);
                        }
                        rAcc.SetMaterial("roadsurface/prom_slabs");
                        if (rspec.SidewalkLeft)
                            BuildSidewalkRun(run, 1, half, rspec.SwLeftWidth,
                                roadLift, grid, rAcc);
                        if (rspec.SidewalkRight)
                            BuildSidewalkRun(run, -1, half, rspec.SwRightWidth,
                                roadLift, grid, rAcc);
                        // Разметка по lane_markings / lanes (v0.8).
                        rAcc.SetMaterial(null);   // разметка — чистый цвет
                        if (rspec.Markings && rspec.Layer >= 0)
                            BuildRoadMarkings(run, rspec, grid, rAcc);
                    }
                    if (LivingCity.Enabled && rspec.Layer >= 0 && run.Count >= 2 &&
                        hw is "motorway" or "motorway_link" or "trunk" or "trunk_link"
                            or "primary" or "primary_link" or "secondary" or "secondary_link"
                            or "tertiary" or "tertiary_link")
                    {
                        float speedMps = hw.StartsWith("motorway") || hw.StartsWith("trunk") ? 21f
                            : hw.StartsWith("primary") ? 15f : 11.5f;
                        float laneOff = Math.Clamp(rspec.FullWidth * 0.23f, 1.25f, 2.3f);
                        float bridgeY = bridge ? BridgeClearance(rspec.Layer) : 0f;
                        var pts = new Vector3[run.Count];
                        for (int k = 0; k < run.Count; k++)
                        {
                            float px = (float)run[k].X, pz = (float)run[k].Z;
                            pts[k] = new Vector3(px, grid.SampleClamped(px, pz) + rspec.Lift + bridgeY + 0.04f, pz);
                        }
                        var (fwdLanes, bwdLanes) = RoadSpec.ComputeLaneCenters(rspec);
                        float firstLane = fwdLanes.Length > 0 ? fwdLanes[0] : laneOff;
                        trafficSegs.Add(new LivingCity.TrafficSegment(
                            LivingCity.TrafficKind.Car, pts, speedMps, firstLane, rspec.OneWay,
                            fwdLanes, bwdLanes, rspec.TurnLanes));
                    }
                    if (LivingCity.PedsEnabled && rspec.Layer >= 0 && run.Count >= 2)
                    {
                        float bridgeY = bridge ? BridgeClearance(rspec.Layer) : 0f;
                        if (hw is "footway" or "pedestrian" or "path" or "steps" or "living_street")
                        {
                            var ppts = new Vector3[run.Count];
                            for (int k = 0; k < run.Count; k++)
                            {
                                float px = (float)run[k].X, pz = (float)run[k].Z;
                                ppts[k] = new Vector3(px, grid.SampleClamped(px, pz) + rspec.Lift + bridgeY + 0.02f, pz);
                            }
                            bool isCr = w.Tags.GetValueOrDefault("footway") == "crossing";
                            pedSegs.Add(new LivingCity.PedestrianSegment(ppts, isCr));
                        }
                        else if (!bridge && (rspec.SidewalkLeft || rspec.SidewalkRight))
                        {
                            float half = rspec.FullWidth / 2f;
                            for (int side = -1; side <= 1; side += 2)
                            {
                                if (side == 1 && !rspec.SidewalkLeft) continue;
                                if (side == -1 && !rspec.SidewalkRight) continue;
                                float swW = side == 1 ? rspec.SwLeftWidth : rspec.SwRightWidth;
                                float off = half + swW * 0.5f;
                                var ppts = new Vector3[run.Count];
                                for (int k = 0; k < run.Count; k++)
                                {
                                    int k0 = Math.Max(k - 1, 0), k1 = Math.Min(k + 1, run.Count - 1);
                                    float dx = (float)(run[k1].X - run[k0].X);
                                    float dz = (float)(run[k1].Z - run[k0].Z);
                                    float len = MathF.Sqrt(dx * dx + dz * dz);
                                    float nx = len > 1e-4f ? -dz / len : 0f;
                                    float nz = len > 1e-4f ? dx / len : 1f;
                                    float px = (float)run[k].X + nx * side * off;
                                    float pz = (float)run[k].Z + nz * side * off;
                                    ppts[k] = new Vector3(px, grid.SampleClamped(px, pz) + roadLift + 0.14f, pz);
                                }
                                pedSegs.Add(new LivingCity.PedestrianSegment(ppts, false));
                            }
                        }
                    }
                }
                Record(res, rAcc, s, 1, "way", w.Id, w.Tags, "road");
            }
            else if (w.Tags.TryGetValue("waterway", out string ww))
            {
                // Ф16.4/WP-C: верфь/стапель — кильблоки на слипе, не вода
                if (ww == "boatyard")
                {
                    EmitMilitaryArea(w.Tags, w.Id, w.Geometry, frame, extent,
                        grid, lAcc, barAcc, res);
                    continue;
                }
                int wLay = ParseLayer(w.Tags);
                bool wUnder = wLay < 0 || IsTunnel(w.Tags) ||
                    w.Tags.GetValueOrDefault("location", "") == "underground";
                float wLift = wUnder ? UndergroundDepth(wLay < 0 ? wLay : -1) : WaterLiftLevel;
                if (ww == "riverbank")
                {
                    var ring = PolygonToWorld(w.Geometry, frame, extent, res, out _);
                    if (ring == null) continue;
                    int s = wAcc.VertCount;
                    BuildWaterArea(ring, null, grid, wAcc, res, wLift);
                    Record(res, wAcc, s, 2, "way", w.Id, w.Tags, "water");
                }
                else
                {
                    var runs = ClipToWorldRuns(w.Geometry, frame, extent);
                    int s = wAcc.VertCount;
                    var wst = WaterStyle(ww);
                    if (wUnder) wst = wst with { Lift = wLift };
                    if (ww == "fairway")
                    {
                        barAcc.SetMaterial(null);
                        var buoyRed = new Color(0.84f, 0.18f, 0.16f);
                        var buoyWht = new Color(0.95f, 0.95f, 0.95f);
                        foreach (var run in runs)
                        {
                            double cumB = 20.0;
                            for (int bi = 1; bi < run.Count; bi++)
                            {
                                double sl = Math.Sqrt((run[bi].X - run[bi - 1].X) * (run[bi].X - run[bi - 1].X) +
                                    (run[bi].Z - run[bi - 1].Z) * (run[bi].Z - run[bi - 1].Z));
                                if (sl < 1e-3) continue;
                                while (cumB <= sl)
                                {
                                    double t = cumB / sl;
                                    float bx = (float)(run[bi - 1].X + (run[bi].X - run[bi - 1].X) * t);
                                    float bz = (float)(run[bi - 1].Z + (run[bi].Z - run[bi - 1].Z) * t);
                                    float by = MathF.Max(grid.SampleClamped(bx, bz) + WaterLiftLevel, SeaLevelY);
                                    EmitCylinder(barAcc, bx, bz, 0.45f, 0.30f, by - 0.1f, by + 1.1f,
                                        ((int)(cumB / 45.0) & 1) == 0 ? buoyRed : buoyWht, 8);
                                    cumB += 45.0;
                                }
                                cumB -= sl;
                            }
                        }
                        res.WaterCount++;
                        continue;
                    }
                    if (ww == "waterfall")
                        wst = new RibbonStyle(2.8f, new Color(0.86f, 0.94f, 1.0f), 0.35f);
                    foreach (var run in runs)
                    {
                        BuildRibbonRun(run, wst, grid, wAcc, res, false, false);
                        if (!wUnder && LivingCity.Enabled && run.Count >= 2 &&
                            (ww == "river" || ww == "canal"))
                        {
                            var pts = new Vector3[run.Count];
                            for (int k = 0; k < run.Count; k++)
                            {
                                float px = (float)run[k].X, pz = (float)run[k].Z;
                                float wy = MathF.Max(grid.SampleClamped(px, pz) + WaterLiftLevel, SeaLevelY) + 0.05f;
                                pts[k] = new Vector3(px, wy, pz);
                            }
                            trafficSegs.Add(new LivingCity.TrafficSegment(
                                LivingCity.TrafficKind.RiverBoat, pts, 5.2f, 0f, false));
                        }
                    }
                    Record(res, wAcc, s, 2, "way", w.Id, w.Tags, "water");
                }
            }
            else if (w.Tags.TryGetValue("natural", out string natC) &&
                     natC == "coastline")
            {
                coastWays.Add(w);
            }
            else if (w.Tags.TryGetValue("railway", out string rw))
            {
                // ЖД-слой (Ф1.1, v0.19.2): балласт + шпалы + 3D-рельсы +
                // контактная сеть по railway:electrified; платформы и
                // поворотный круг — плоские полигоны бетона.
                var rsp = RailwaySpec.Parse(w.Tags);
                if (rsp.Kind == RailwaySpec.Kind.Ignore)
                {
                    // Подземное метро / планируемые / технические ЖД — тихо пропускаем
                }
                else if (rsp.Kind == RailwaySpec.Kind.Unknown)
                {
                    NotImplementedLog.Skip($"жд '{rw}': тип не поддержан");
                }
                else if (rsp.Kind == RailwaySpec.Kind.Platform ||
                         rsp.Kind == RailwaySpec.Kind.Turntable)
                {
                    var ring = PolygonToWorld(EnsureClosed(w.Geometry),
                        frame, extent, res, out _);
                    if (ring != null)
                    {
                        int s = rAcc.VertCount;
                        rAcc.SetMaterial("roadsurface/concrete");
                        int rLayP = ParseLayer(w.Tags);
                        float platOff = rLayP < 0 ? UndergroundDepth(rLayP) : 0.60f;
                        BuildFlatArea(ring, grid, rAcc,
                            rsp.Kind == RailwaySpec.Kind.Platform
                                ? PlatformColor : TurntableColor,
                            MinTerrainY(ring, grid) + platOff, res, false);
                        rAcc.SetMaterial(null);
                        Record(res, rAcc, s, 1, "way", w.Id, w.Tags, "railway");
                        res.RailwayCount++;
                    }
                }
                else
                {
                    var runs = ClipToWorldRuns(w.Geometry, frame, extent);
                    int s = rAcc.VertCount;
                    // v0.41 (заявка №5): фото-балласт; заброшка — земля.
                    rAcc.SetMaterial(rsp.Kind == RailwaySpec.Kind.Disused
                        ? "roadsurface/dirt" : "rail/ballast");
                    int rLay = ParseLayer(w.Tags);
                    foreach (var run in runs)
                    {
                        BuildRailwayRun(run, rsp, grid, rAcc, rLay);
                        if (LivingCity.Enabled && rsp.Kind == RailwaySpec.Kind.Tram && run.Count >= 2 &&
                            (!int.TryParse(w.Tags.GetValueOrDefault("layer"), out int tLay) || tLay >= 0))
                        {
                            bool oneWayTram = w.Tags.GetValueOrDefault("oneway") is "yes" or "true" or "1";
                            var pts = new Vector3[run.Count];
                            for (int k = 0; k < run.Count; k++)
                            {
                                float px = (float)run[k].X, pz = (float)run[k].Z;
                                pts[k] = new Vector3(px, grid.SampleClamped(px, pz) + 0.34f, pz);
                            }
                            trafficSegs.Add(new LivingCity.TrafficSegment(
                                LivingCity.TrafficKind.Tram, pts, 9.5f, 0f, oneWayTram));
                        }
                    }
                    Record(res, rAcc, s, 1, "way", w.Id, w.Tags, "railway");
                    res.RailwayCount++;
                }
            }
            else if (w.Tags.TryGetValue("aeroway", out string aeroW) &&
                     !w.Tags.ContainsKey("building"))
            {
                // Аэродром (v0.44, Ф10.1): ВПП, рулёжки, перрон, вертолётные площадки.
                var asp = AerowaySpec.Parse(w.Tags);
                if (asp.Kind == AerowaySpec.Kind.Apron ||
                    (asp.Kind == AerowaySpec.Kind.Runway &&
                     w.Tags.GetValueOrDefault("area") == "yes"))
                {
                    var ring = PolygonToWorld(EnsureClosed(w.Geometry),
                        frame, extent, res, out _);
                    if (ring != null)
                    {
                        int s = rAcc.VertCount;
                        rAcc.SetMaterial("roadsurface/" + asp.SurfaceKey);
                        BuildFlatArea(ring, grid, rAcc, asp.SurfaceColor,
                            MinTerrainY(ring, grid) + asp.Lift, res, false);
                        rAcc.SetMaterial(null);
                        Record(res, rAcc, s, 1, "way", w.Id, w.Tags, "aeroway");
                        res.AerowayCount++;
                    }
                }
                else if (asp.Kind == AerowaySpec.Kind.Helipad)
                {
                    var ring = PolygonToWorld(EnsureClosed(w.Geometry),
                        frame, extent, res, out _);
                    if (ring != null && ring.Count > 0)
                    {
                        double cx = 0, cz = 0;
                        foreach (var p in ring) { cx += p.X; cz += p.Z; }
                        cx /= ring.Count; cz /= ring.Count;
                        int s = rAcc.VertCount;
                        EmitHelipad((float)cx, (float)cz, asp, grid, rAcc);
                        Record(res, rAcc, s, 1, "way", w.Id, w.Tags, "aeroway");
                        res.AerowayCount++;
                    }
                }
                else if (asp.Kind == AerowaySpec.Kind.Runway ||
                         asp.Kind == AerowaySpec.Kind.Taxiway)
                {
                    var runs = ClipToWorldRuns(w.Geometry, frame, extent);
                    if (runs.Count > 0)
                    {
                        int s = rAcc.VertCount;
                        var st = new RibbonStyle(asp.Width, asp.SurfaceColor, asp.Lift);
                        rAcc.SetMaterial("roadsurface/" + asp.SurfaceKey);
                        foreach (var run in runs)
                            BuildRibbonRun(run, st, grid, rAcc, res, true, false);
                        rAcc.SetMaterial(null);
                        if (asp.Kind == AerowaySpec.Kind.Runway)
                        {
                            foreach (var run in runs)
                                BuildRunwayMarkings(run, asp, grid, rAcc);
                        }
                        else
                        {
                            foreach (var run in runs)
                                BuildTaxiwayCenterline(run, asp, grid, rAcc);
                        }
                        Record(res, rAcc, s, 1, "way", w.Id, w.Tags, "aeroway");
                        res.AerowayCount++;
                    }
                }
                else if (asp.Kind == AerowaySpec.Kind.ParkingPosition)
                {
                    var runs = ClipToWorldRuns(w.Geometry, frame, extent);
                    if (runs.Count > 0 && runs[0].Count >= 2)
                    {
                        var r0 = runs[0];
                        var mid = (r0[0] + r0[^1]) * 0.5f;
                        var dv = new Vector2(r0[^1].X - r0[0].X, r0[^1].Z - r0[0].Z);
                        var dir = dv.LengthSquared() > 1e-6f ? dv.Normalized() : Vector2.Right;
                        int s = rAcc.VertCount;
                        EmitParkingPosition(mid.X, mid.Z, dir, grid, rAcc);
                        Record(res, rAcc, s, 1, "way", w.Id, w.Tags, "aeroway");
                        res.AerowayCount++;
                    }
                }
            }
            else if (w.Tags.TryGetValue("leisure", out string leP) &&
                     leP == "swimming_pool")
            {
                // Бассейн — вода над landuse (Ф1.3).
                var ring = PolygonToWorld(EnsureClosed(w.Geometry),
                    frame, extent, res, out _);
                if (ring != null)
                {
                    int s = wAcc.VertCount;
                    BuildFlatArea(ring, grid, wAcc, WaterAreaColor,
                        MinTerrainY(ring, grid) + WaterLiftLevel, res, true);
                    Record(res, wAcc, s, 2, "way", w.Id, w.Tags, "water");
                }
            }
            else if (w.Tags.TryGetValue("amenity", out string amP) &&
                     amP == "parking" &&
                     w.Tags.GetValueOrDefault("location", "") != "underground")
            {
                // Парковка (Ф1.3): асфальт + разметка мест.
                var ring = PolygonToWorld(EnsureClosed(w.Geometry),
                    frame, extent, res, out _);
                if (ring != null)
                {
                    int s = rAcc.VertCount;
                    rAcc.SetMaterial("roadsurface/asphalt");
                    BuildFlatArea(ring, grid, rAcc, ParkingColor,
                        MinTerrainY(ring, grid) + 0.50f, res, false);
                    rAcc.SetMaterial(null);
                    BuildParkingMarkings(ring, grid, rAcc);
                    Record(res, rAcc, s, 1, "way", w.Id, w.Tags, "parking");
                    res.ParkingCount++;
                }
            }
            else if (w.Tags.TryGetValue("attraction", out string atM) &&
                     (atM == "big_wheel" || atM == "carousel" ||
                      (atM == "animal" && !w.Tags.ContainsKey("building"))))
            {
                // v0.41 (заявка №5): аттракционы без корпуса — колесо
                // обозрения, карусель, загоны с фигурами животных.
                // Вольеры/павильоны с building=* рендерятся как здания.
                EmitAttraction(barAcc, w, frame, extent, grid, res);
            }
            else if (w.Tags.TryGetValue("natural", out string ntwRow) &&
                     ntwRow == "tree_row")
            {
                // Ряд деревьев вдоль линии (Ф3.1).
                foreach (var run in ClipToWorldRuns(w.Geometry, frame, extent))
                {
                    double cum = 0, nextTree = 0;
                    Vector3 last = new((float)run[0].X, 0, (float)run[0].Z);
                    for (int i = 1; i < run.Count; i++)
                    {
                        var p = new Vector3((float)run[i].X, 0, (float)run[i].Z);
                        cum += p.DistanceTo(last);
                        last = p;
                        if (cum < nextTree) continue;
                        nextTree = cum + 7.0;
                        AddTree(barAcc, res, p.X, p.Z, grid, w.Id + i);
                        res.TreeCount++;
                        res.PoiCount++;
                    }
                }
            }
            else if (w.Tags.TryGetValue("man_made", out string mm) &&
                     (mm == "pier" || mm == "breakwater" || mm == "groyne" ||
                      mm == "dyke" || mm == "goods_conveyor" ||
                      mm == "pipeline" || mm == "storage_tank" ||
                      mm == "silo" || mm == "pumping_station" ||
                      mm == "wastewater_plant" || mm == "water_works" ||
                      mm == "ventilation_shaft" || mm == "bridge"))
            {
                // Порт и промышленность (Фаза 2).
                if (mm == "storage_tank" || mm == "silo")
                {
                    var ring = PolygonToWorld(EnsureClosed(w.Geometry),
                        frame, extent, res, out _);
                    if (ring != null)
                    {
                        int sT = bAcc.VertCount;
                        EmitTank(ring, w.Tags, grid, bAcc,
                            mm == "silo" ? ManMadeSpec.SiloDefaultH
                                : ManMadeSpec.TankDefaultH);
                        Record(res, bAcc, sT, 0, "way", w.Id, w.Tags, "tank");
                        res.TankCount++;
                    }
                }
                else if (mm == "pier")
                {
                    int sP = barAcc.VertCount;
                    foreach (var run in ClipToWorldRuns(w.Geometry, frame, extent))
                        BuildPierRun(run, w.Tags, grid, barAcc);
                    Record(res, barAcc, sP, 4, "way", w.Id, w.Tags, "man_made");
                    res.PortCount++;
                }
                else if (mm == "breakwater" || mm == "groyne" || mm == "dyke")
                {
                    int sR = barAcc.VertCount;
                    barAcc.SetMaterial("barriersurface/stone");
                    foreach (var run in ClipToWorldRuns(w.Geometry, frame, extent))
                        BuildRiprapRun(run, grid, barAcc);
                    Record(res, barAcc, sR, 4, "way", w.Id, w.Tags, "man_made");
                    res.PortCount++;
                }
                else if (mm == "goods_conveyor" || mm == "pipeline")
                {
                    int sC = barAcc.VertCount;
                    barAcc.SetMaterial("barriersurface/metal");
                    bool isPipe = mm == "pipeline";
                    foreach (var run in ClipToWorldRuns(w.Geometry, frame, extent))
                        BuildTubeRun(run,
                            isPipe ? ManMadeSpec.PipelineHalf : ManMadeSpec.ConveyorHalf,
                            isPipe ? ManMadeSpec.PipelineLift : ManMadeSpec.ConveyorLift,
                            isPipe ? ManMadeSpec.PipelineHeight : ManMadeSpec.ConveyorHeight,
                            isPipe ? ManMadeSpec.PipelinePostStep : ManMadeSpec.ConveyorPostStep,
                            grid, barAcc, MetalGray);
                    Record(res, barAcc, sC, 4, "way", w.Id, w.Tags, "man_made");
                    res.PortCount++;
                }
                else if (mm == "bridge")
                {
                    var ring = PolygonToWorld(EnsureClosed(w.Geometry),
                        frame, extent, res, out _);
                    if (ring != null)
                    {
                        int sBr = rAcc.VertCount;
                        EmitBridgePolygon(w.Tags, ring, null, grid, rAcc, barAcc, res);
                        Record(res, rAcc, sBr, 1, "way", w.Id, w.Tags, "bridge");
                    }
                }
                else if (mm == "ventilation_shaft")
                {
                    var ring = PolygonToWorld(EnsureClosed(w.Geometry),
                        frame, extent, res, out _);
                    if (ring != null && ObjLoader.Get("infra/ventilation_shaft") != null)
                    {
                        var cV = PolyMath.Centroid(ring);
                        float gyV = grid.SampleClamped((float)cV.X, (float)cV.Z);
                        var tV = Transform3D.Identity
                            .Rotated(Vector3.Up, Hash01(w.Id, 91) * MathF.Tau)
                            .Translated(new Vector3((float)cV.X, gyV, (float)cV.Z));
                        EmitObj(barAcc, "infra/ventilation_shaft", tV);
                        res.ServiceCount++;
                    }
                }
                else // pumping_station / wastewater_plant / water_works
                {
                    var ring = PolygonToWorld(EnsureClosed(w.Geometry),
                        frame, extent, res, out _);
                    if (ring != null)
                    {
                        int sI = lAcc.VertCount;
                        BuildFlatArea(ring, grid, lAcc, ConcretePadColor,
                            MinTerrainY(ring, grid) + 0.45f, res, false);
                        Record(res, lAcc, sI, 3, "way", w.Id, w.Tags, "industrial");
                        res.TankCount++;
                    }
                }
            }
            else if (w.Tags.TryGetValue("power", out string pw) &&
                     (pw == "substation" || pw == "plant" || pw == "line"))
            {
                // Power (Ф2.3): подстанция/электростанция — площадка,
                // ограда, у подстанций — трансформаторные короба; ЛЭП — опоры.
                if (pw == "line")
                {
                    foreach (var run in ClipToWorldRuns(w.Geometry, frame, extent))
                        BuildPowerLineRun(run, grid, barAcc);
                    res.PowerCount++;
                }
                else
                {
                    var ring = PolygonToWorld(EnsureClosed(w.Geometry),
                        frame, extent, res, out _);
                    if (ring != null)
                    {
                        int sS = rAcc.VertCount;
                        rAcc.SetMaterial("roadsurface/gravel");
                        BuildFlatArea(ring, grid, rAcc, SubstationColor,
                            MinTerrainY(ring, grid) + 0.35f, res, false);
                        Record(res, rAcc, sS, 1, "way", w.Id, w.Tags, "power");
                        var fencePts = new List<Vector3>(ring.Count);
                        foreach (var p in ring)
                            fencePts.Add(new Vector3((float)p.X, 0, (float)p.Z));
                        int sF = barAcc.VertCount;
                        barAcc.SetMaterial("barriersurface/metal");
                        BuildBarrierRun(fencePts, new BarrierSpec.Spec
                        {
                            Kind = BarrierSpec.Kind.Solid,
                            Height = 2f,
                            Thickness = 0.06f,
                            Color = GateMetal,
                            MatKey = "metal",
                            Posts = true,
                        }, grid, barAcc);
                        if (pw == "substation")
                            EmitTransformerBoxes(ring, grid, barAcc);
                        Record(res, barAcc, sF, 4, "way", w.Id, w.Tags, "power");
                        res.PowerCount++;
                    }
                }
            }
            else if (w.Tags.GetValueOrDefault("natural") == "earth_bank" &&
                     w.Geometry is { Length: >= 2 })
            {
                var runs = ClipToWorldRuns(w.Geometry, frame, extent);
                int s = lAcc.VertCount;
                var bankSt = new RibbonStyle(1.4f, new Color(0.46f, 0.36f, 0.25f), 0.10f);
                lAcc.SetMaterial("roadsurface/dirt");
                foreach (var run in runs)
                    BuildRibbonRun(run, bankSt, grid, lAcc, res, false, false);
                lAcc.SetMaterial(null);
                Record(res, lAcc, s, 3, "way", w.Id, w.Tags, "landuse");
                res.LanduseCount++;
            }
            else if (w.Tags.GetValueOrDefault("natural") == "shrubbery" &&
                     w.Geometry is { Length: >= 3 })
            {
                var ring = PolygonToWorld(EnsureClosed(w.Geometry), frame, extent, res, out _);
                if (ring != null)
                {
                    int s = lAcc.VertCount;
                    BuildAreaPolygon(ring, null, grid, new Color(0.24f, 0.45f, 0.20f), lAcc, res);
                    Record(res, lAcc, s, 3, "way", w.Id, w.Tags, "landuse");
                }
            }
            else if (w.Tags.GetValueOrDefault("amenity") == "parking_space" &&
                     w.Geometry is { Length: >= 3 })
            {
                var ring = PolygonToWorld(EnsureClosed(w.Geometry), frame, extent, res, out _);
                if (ring != null)
                {
                    int s = rAcc.VertCount;
                    rAcc.SetMaterial("roadsurface/asphalt");
                    BuildFlatArea(ring, grid, rAcc, ParkingColor,
                        MinTerrainY(ring, grid) + 0.18f, res, false);
                    rAcc.SetMaterial(null);
                    Record(res, rAcc, s, 1, "way", w.Id, w.Tags, "parking");
                    res.ParkingCount++;
                }
            }
            else if (IsWaterArea(w.Tags))
            {
                // Одиночный way-водоём иногда приходит незамкнутым —
                // замыкаем (полигон воды обязан быть циклом).
                var geo = w.Geometry;
                if (geo.Length >= 3 && (geo[0][0] != geo[^1][0] ||
                                        geo[0][1] != geo[^1][1]))
                {
                    var closedGeo = new double[geo.Length + 1][];
                    Array.Copy(geo, closedGeo, geo.Length);
                    closedGeo[^1] = geo[0];
                    geo = closedGeo;
                }
                var ring = PolygonToWorld(geo, frame, extent, res, out _);
                if (ring == null)
                {
                    res.WaterSkipped++;
                    NotImplementedLog.Skip(
                        $"вода: кольцо не построено ({geo.Length} точек)");
                    continue;
                }
                int wLay = ParseLayer(w.Tags);
                bool wUnder = wLay < 0 || IsTunnel(w.Tags) ||
                    w.Tags.GetValueOrDefault("location", "") == "underground";
                float wLift = wUnder ? UndergroundDepth(wLay < 0 ? wLay : -1) : WaterLiftLevel;
                int s = wAcc.VertCount;
                BuildWaterArea(ring, null, grid, wAcc, res, wLift);
                Record(res, wAcc, s, 2, "way", w.Id, w.Tags, "water");
            }
            else if (w.Tags.TryGetValue("barrier", out string bar))
            {
                // v0.40 (Ф8): цепь на столбиках — тайлы модели вдоль линии
                if (bar == "chain" &&
                    EmitChainLine(barAcc, w, frame, grid, res))
                    continue;
                // Линейные барьеры (v0.9): заборы, стены, изгороди.
                var spec = BarrierSpec.Parse(w.Tags);
                if (spec.Kind == BarrierSpec.Kind.Unknown)
                {
                    NotImplementedLog.Skip($"барьер '{bar}': тип не поддержан");
                    continue;
                }
                // v0.38: забор без уточнений — 45% профлист
                // (частный сектор; цвет вшит в текстуру)
                if (bar == "fence" && spec.MatKey == "wood" &&
                    !w.Tags.ContainsKey("fence_type") &&
                    !w.Tags.ContainsKey("material") &&
                    Hash01(w.Id, 77) < 0.45f)
                {
                    spec.MatKey = "proflist";
                    spec.Color = new Color(1f, 1f, 1f);
                }
                var pts = new List<double[]>(w.Geometry);
                if (pts.Count > 3 && pts[0][0] == pts[^1][0] &&
                    pts[0][1] == pts[^1][1])
                    pts.Add(pts[0]); // замкнутый контур — замыкаем
                var runs = ClipToWorldRuns(pts.ToArray(), frame, extent);
                int s = barAcc.VertCount;
                barAcc.SetMaterial(spec.MatKey == null
                    ? null : "barriersurface/" + spec.MatKey);
                foreach (var run in runs)
                    BuildBarrierRun(run, spec, grid, barAcc);
                res.BarrierCount++;
                Record(res, barAcc, s, 4, "way", w.Id, w.Tags, "barrier");
            }
            else if (EmitMilitaryArea(w.Tags, w.Id, w.Geometry, frame, extent,
                grid, lAcc, barAcc, res))
            {
                // Ф16.4/WP-C: военные/портовые/пром-площадки обработаны
            }
            else if (LanduseStyle(w.Tags, out Color col))
            {
                var ring = PolygonToWorld(w.Geometry, frame, extent, res, out _);
                if (ring == null) continue;
                StoreLanduseRing(res, ring);
                int s = lAcc.VertCount;
                // v0.38: пляжи — фото-песок вместо плоского цвета
                bool sandy = (w.Tags.TryGetValue("natural", out string natS) &&
                              natS is "sand" or "beach") ||
                             (w.Tags.TryGetValue("landuse", out string luS) &&
                              luS == "sand");
                if (sandy)
                {
                    lAcc.SetMaterial("terrain/sand");
                    col = new Color(1f, 1f, 1f);
                }
                int lLay = ParseLayer(w.Tags);
                if (ShouldRenderLanduse(w.Tags))
                    BuildAreaPolygon(ring, null, grid, col, lAcc, res,
                        lLay < 0 ? UndergroundDepth(lLay) : LanduseLiftLevel);
                if (sandy) lAcc.SetMaterial(null);
                // v0.39 (Ф7.3): лодки на пляже / инвентарь на детских
                // площадках — по хешу полигона
                if (sandy)
                    EmitBeachBoats(barAcc, ring, grid, w.Id, res);
                else if (w.Tags.TryGetValue("leisure", out string lp) &&
                         lp == "playground")
                    EmitPlaygroundEquip(barAcc, ring, grid, w.Id, res);
                else if (w.Tags.TryGetValue("attraction", out string atW) &&
                         atW == "amusement_ride")
                    EmitAmusementRide(barAcc, ring, grid, w.Id, res);
                // Ф16.4/WP-B: инвентарь зон — гаражные сетки, стройплощадки,
                // павильоны коммерции, пром-объекты
                EmitLanduseInventory(w.Tags, w.Id, ring, grid, barAcc, res);
                Record(res, lAcc, s, 3, "way", w.Id, w.Tags, "landuse");
            }
            // Ф16.4/WP-D: кемпинг — прицепы-дачи (полигон не красится)
            else if (w.Tags.GetValueOrDefault("leisure") == "caravan_site")
            {
                var ringCV = PolygonToWorld(EnsureClosed(w.Geometry),
                    frame, extent, res, out _);
                if (ringCV != null)
                    EmitLanduseInventory(w.Tags, w.Id, ringCV, grid,
                        barAcc, res);
            }
            }
            finally { NotImplementedLog.End(); }
        }

        // --- море по coastline (Ф1.2) ---
        if (coastWays.Count > 0)
            BuildSea(coastWays, frame, extent, grid, wAcc, res);

        // --- точечные барьеры (Ф1.4): gate/lift_gate/bollard/cycle_barrier/block ---
        var ownerWay = new Dictionary<long, OsmWay>();
        foreach (OsmWay w in osm.Ways)
            if (w.NodeIds != null)
                foreach (long id in w.NodeIds)
                    ownerWay.TryAdd(id, w);
        // Ф13.2: пространственный индекс ближайших дорог для ориентации знаков,
        // шлагбаумов, остановок и скамеек, стоящих рядом с проезжей частью.
        var roadIndex = BuildRoadSpatialIndex(osm.Ways, frame);
        res.RoadIndex = roadIndex;
        int nodeIdx = 0;
        foreach (OsmNode n in osm.Nodes)
        {
            nodeIdx++;
            if (nodeIdx % 20000 == 0)
                GD.Print($"[bld] nodes {nodeIdx}/{osm.Nodes.Count} " +
                         $"t={swBuild.ElapsedMilliseconds} мс");
            // v0.68: несъеденные прокси прошлой итерации не приписываем
            // чужому объекту (спаны без Record — как и раньше без пикера)
            res.PoiInstConsumed = res.PoiInstLog.Count;
            if (n.Tags == null) continue;
            // v0.59.0: игнорируемые значения тегов точечных объектов —
            // в notimplemented.txt (запрос пользователя: работа-список
            // неподдерживаемых типов точечных объектов).
            NotImplementedLog.LogIgnoredPointTags(n.Tags, n.Id);
            // v0.14 (Ф2): точечные man_made (мачты, краны, трубы, маяк)
            // и power (трансформаторные короба) рядом с барьерами.
            bool isBarrier = n.Tags.TryGetValue("barrier", out string nb) &&
                (nb == "gate" || nb == "lift_gate" || nb == "bollard" ||
                 nb == "cycle_barrier" || nb == "block" ||
                 nb == "turnstile" ||
                 // v0.60 (заявка №8): раздвижной шлагбаум, калитка,
                 // турникет входа, цепь на столбиках
                 nb == "sliding_beam" || nb == "wicket_gate" ||
                 nb == "entrance" || nb == "chain" ||
                 // v0.67 (Ф15.5): бетонная клумба
                 nb == "swing_gate" || nb == "sliding_gate" ||
                 nb == "planter" || nb == "metal_detector" || nb == "sally_port");
            // v0.49 (Ф10.5): лежачие полицейские — точечные узлы на дорогах
            bool isCalming = n.Tags.TryGetValue("traffic_calming", out string tcN) &&
                (tcN == "bump" || tcN == "hump" || tcN == "cushion" ||
                 tcN == "table" || tcN == "chicane" || tcN == "dip" ||
                 tcN == "rumble_strip");
            bool isManMade = n.Tags.TryGetValue("man_made", out string mmN) &&
                (mmN == "mast" || mmN == "crane" || mmN == "column" ||
                 mmN == "flagpole" || mmN == "chimney" || mmN == "tower" ||
                 mmN == "lighthouse" || mmN == "antenna" || mmN == "beacon" ||
                 mmN == "storage_tank" || mmN == "water_tower" ||
                 mmN == "surveillance" || mmN == "street_cabinet" || mmN == "cross" ||
                 mmN == "ventilation_shaft" || mmN == "video_wall" ||
                 // v0.61 (заявка №9): люк и сити-формат (man_made=advertising)
                 mmN == "manhole" || mmN == "advertising" ||
                 // Ф16.4/WP-D: колодец, голубятня, колокольня, метео-будка
                 mmN == "water_well" || mmN == "dovecote" ||
                 mmN == "campanile" || mmN == "weather_station" ||
                 mmN == "monitoring_station");
            bool isPower = n.Tags.TryGetValue("power", out string pwN) &&
                (pwN == "transformer" || pwN == "substation" ||
                 // v0.60 (заявка №8): опоры ЛЭП на узлах (pylon_35/pole_power)
                 pwN == "tower" || pwN == "pole" ||
                 // v0.61 (заявка №9): опора контактной сети
                 pwN == "catenary_mast" ||
                 // Ф16.4/WP-C: РТП/конвертер/компенсатор/дизель-генератор
                 pwN == "switchgear" || pwN == "converter" ||
                 pwN == "compensator" || pwN == "generator");
            bool isPoiTag = n.Tags.ContainsKey("amenity") ||
                n.Tags.ContainsKey("emergency") ||
                n.Tags.ContainsKey("historic") ||
                n.Tags.ContainsKey("tourism") ||
                n.Tags.ContainsKey("leisure") ||
                n.Tags.ContainsKey("entrance") ||
                // v0.60 (заявка №8): кусты, инвентарь площадок без leisure,
                // остановки МТС, ЖД-объекты узлов, стенды, знаки, ёлки
                n.Tags.ContainsKey("playground") ||
                n.Tags.ContainsKey("public_transport") ||
                n.Tags.ContainsKey("xmas:feature") ||
                n.Tags.ContainsKey("traffic_sign") ||
                (n.Tags.TryGetValue("natural", out string ntN) &&
                 (ntN == "tree" || ntN == "shrub" ||
                  // v0.67 (Ф15.5): валун; Ф16.4/WP-E: пень
                  ntN == "stone" || ntN == "tree_stump")) ||
                (n.Tags.TryGetValue("highway", out string hwN) &&
                 (hwN == "crossing" || hwN == "street_lamp" ||
                  hwN == "bus_stop" || hwN == "traffic_signals" ||
                  hwN == "give_way" || hwN == "stop" ||
                  hwN == "speed_camera" || hwN == "traffic_mirror" ||
                  // v0.67 (Ф15.5): лифтовой павильон
                  hwN == "elevator")) ||
                (n.Tags.TryGetValue("railway", out string rwN) &&
                 (rwN == "level_crossing" || rwN == "buffer_stop" ||
                  rwN == "subway_entrance" || rwN == "train_station_entrance" ||
                  rwN == "switch" || rwN == "milestone" || rwN == "stop" ||
                  rwN == "crossing" || rwN == "railway_crossing" ||
                  rwN == "station" ||
                  rwN == "tram_stop" || rwN == "signal" ||
                  // v0.67 (Ф15.5): узловая платформа — бетонная площадка
                  rwN == "platform" ||
                  rwN == "tram_crossing" || rwN == "tram_level_crossing" ||
                  rwN == "halt" || rwN == "derail")) ||
                (n.Tags.TryGetValue("advertising", out string adN) &&
                 (adN == "column" || adN == "totem" ||
                  adN == "billboard" || adN == "screen" ||
                  adN == "poster_box" || adN == "board")) ||
                (n.Tags.TryGetValue("attraction", out string atN) &&
                 atN == "amusement_ride") ||
                (n.Tags.TryGetValue("information", out string infN) &&
                 (infN == "guidepost" || infN == "map" || infN == "board")) ||
                (n.Tags.TryGetValue("sport", out string spN) &&
                 spN == "table_tennis") ||
                // Ф16.4/WP-A: узлы магазинов без полигона здания (ПВЗ 295,
                // shop=* 4 889 в кешах) — киоск-боксы и павильоны
                n.Tags.ContainsKey("shop");
            bool isAerowayNode = n.Tags.TryGetValue("aeroway", out string aeroN) &&
                (aeroN == "helipad" || aeroN == "parking_position");
            bool isSeamark = n.Tags.TryGetValue("seamark:type", out string smType) &&
                (smType is "buoy_lateral" or "beacon_lateral" or "buoy_cardinal"
                    or "buoy_safe_water" or "light_minor" or "light_major");
            if (!isBarrier && !isManMade && !isPower && !isPoiTag &&
                !isAerowayNode && !isCalming && !isSeamark) continue;
            var (nx, nz) = frame.ToWorld(n.Lat, n.Lon);
            if (LivingCity.Enabled && n.Tags.GetValueOrDefault("highway") is "traffic_signals" or "stop")
                stopNodes.Add(new Vector3((float)nx, 0f, (float)nz));
            if (LivingCity.PedsEnabled && n.Tags.GetValueOrDefault("highway") is "traffic_signals" or "crossing")
                pedSignals.Add(new Vector3((float)nx, 0f, (float)nz));
            // Ориентация: у дороги — створ поперёк, у забора — вдоль линии;
            // для отдельно стоящих знаков/остановок/скамеек/шлагбаумов — по ближайшей дороге (Ф13.2).
            Vector2 lineDir = Vector2.Right;
            Vector2 toRoad = Vector2.Zero;
            float roadDist = float.MaxValue;
            bool hasLineDir = false;
            bool acrossWay = false;
            if (ownerWay.TryGetValue(n.Id, out OsmWay ow) &&
                ow.Geometry is { Length: >= 2 })
            {
                acrossWay = ow.Tags != null && ow.Tags.ContainsKey("highway");
                int idx = ow.NodeIds != null
                    ? Array.IndexOf(ow.NodeIds, n.Id) : -1;
                if (idx < 0) idx = 0;
                idx = Math.Min(idx, ow.Geometry.Length - 1);
                int i0 = Math.Max(idx - 1, 0);
                int i1 = Math.Min(idx + 1, ow.Geometry.Length - 1);
                var (x0, z0) = frame.ToWorld(ow.Geometry[i0][0], ow.Geometry[i0][1]);
                var (x1, z1) = frame.ToWorld(ow.Geometry[i1][0], ow.Geometry[i1][1]);
                var d = new Vector2((float)(x1 - x0), (float)(z1 - z0));
                if (d.LengthSquared() > 1e-8f)
                {
                    lineDir = d.Normalized();
                    hasLineDir = true;
                }
            }
            if (!hasLineDir || (isPoiTag && !acrossWay))
            {
                var nr = roadIndex.FindNearest((float)nx, (float)nz, 40f);
                if (nr.Found)
                {
                    if (!hasLineDir)
                    {
                        lineDir = nr.Tangent;
                        hasLineDir = true;
                        if (isBarrier && nr.Dist <= 6f) acrossWay = true;
                    }
                    toRoad = nr.ToRoad;
                    roadDist = nr.Dist;
                }
            }
            NotImplementedLog.Begin($"node {n.Id}");
            try
            {
                int sN = barAcc.VertCount;
                if (isBarrier)
                {
                    barAcc.SetMaterial("barriersurface/metal");
                    EmitPointBarrier(nb, (float)nx, (float)nz, lineDir,
                        acrossWay, grid, barAcc);
                    Record(res, barAcc, sN, 4, "node", n.Id, n.Tags, "barrier");
                    res.BarrierCount++;
                }
                else if (isCalming)
                {
                    // v0.49 (Ф10.5): лежачий полицейский — полоса поперёк
                    // проезда; ширина и Lift — от дороги-владельца узла
                    if (ownerWay.TryGetValue(n.Id, out OsmWay cw) &&
                        cw.Tags != null && cw.Tags.ContainsKey("highway"))
                    {
                        EmitSpeedHump(rAcc, (float)nx, (float)nz, lineDir,
                            grid, RoadSpec.Parse(cw.Tags, cw.Tags["highway"]));
                        res.HumpCount++;
                    }
                    else
                    {
                        res.HumpSkipped++;
                    }
                }
                else if (isManMade)
                {
                    barAcc.SetMaterial(mmN == "chimney"
                        ? "barriersurface/brick" : "barriersurface/metal");
                    EmitManMadeNode(mmN, (float)nx, (float)nz, lineDir,
                        grid, barAcc, TagHeight(n.Tags), res, n.Tags);
                    Record(res, barAcc, sN, 4, "node", n.Id, n.Tags, "man_made");
                    if (mmN == "storage_tank") res.TankCount++;
                    else res.ServiceCount++;
                }
                else if (isPower)
                {
                    barAcc.SetMaterial("barriersurface/metal");
                    EmitPowerNode(pwN, (float)nx, (float)nz, lineDir,
                        grid, barAcc);
                    Record(res, barAcc, sN, 4, "node", n.Id, n.Tags, "power");
                    res.PowerCount++;
                }
                else if (isSeamark)
                {
                    int sSM = barAcc.VertCount;
                    EmitSeamark(barAcc, (float)nx, (float)nz, n.Tags, grid);
                    if (barAcc.VertCount > sSM)
                        Record(res, barAcc, sSM, 4, "node", n.Id, n.Tags, "man_made");
                    res.SeamarkCount++;
                }
                else if (isAerowayNode)
                {
                    var asp = AerowaySpec.Parse(n.Tags);
                    int sA = rAcc.VertCount;
                    if (asp.Kind == AerowaySpec.Kind.Helipad)
                        EmitHelipad((float)nx, (float)nz, asp, grid, rAcc);
                    else if (asp.Kind == AerowaySpec.Kind.ParkingPosition)
                        EmitParkingPosition((float)nx, (float)nz, lineDir, grid, rAcc);
                    if (rAcc.VertCount > sA)
                    {
                        Record(res, rAcc, sA, 1, "node", n.Id, n.Tags, "aeroway");
                        res.AerowayCount++;
                    }
                }
                else if (isPoiTag)
                {
                    if (LivingCity.PedsEnabled)
                    {
                        string hwH = n.Tags.GetValueOrDefault("highway");
                        string rwH = n.Tags.GetValueOrDefault("railway");
                        string amH = n.Tags.GetValueOrDefault("amenity");
                        if (hwH == "bus_stop" || rwH == "tram_stop" || amH == "bench")
                        {
                            Vector2 fd = toRoad.LengthSquared() > 1e-4f ? toRoad.Normalized() : lineDir;
                            float hy = grid.SampleClamped((float)nx, (float)nz) + 0.04f;
                            res.PedHangouts.Add(new LivingCity.PedHangout(
                                new Vector3((float)nx, hy, (float)nz),
                                new Vector3(fd.X, 0f, fd.Y),
                                amH == "bench" ? LivingCity.PedHangoutKind.Bench : LivingCity.PedHangoutKind.BusStop));
                        }
                    }
                    int sP = barAcc.VertCount;
                    int sPInst = res.InstancedPropCount;
                    // Ф16.7: RoadSpec дороги-владельца узла — для выноса
                    // светофоров/знаков за кромку проезда на обеих сторонах
                    RoadSpec.Spec poiRoad = null;
                    if (ownerWay.TryGetValue(n.Id, out OsmWay rw16) &&
                        rw16.Tags != null &&
                        rw16.Tags.TryGetValue("highway", out string rw16Hw))
                        poiRoad = RoadSpec.Parse(rw16.Tags, rw16Hw);
                    BuildPoiNode(n.Tags, n.Id, (float)nx, (float)nz, lineDir,
                        grid, barAcc, rAcc, res, toRoad, roadDist, poiRoad);
                    // v0.68: инстансированные OBJ-пропы не растят VertCount —
                    // Record нужен и ради прокси-пикера
                    if (barAcc.VertCount > sP ||
                        res.InstancedPropCount > sPInst)
                        Record(res, barAcc, sP, 4, "node", n.Id, n.Tags, "poi");
                }
            }
            finally { NotImplementedLog.End(); }
        }

        // --- v0.47 (Ф10.4): via-узлы restriction-отношений → координаты.
        // Словарь строится до цикла отношений; позиция — из списка узлов.
        var viaPos = new Dictionary<long, (float x, float z)>();
        foreach (OsmRelation relV in osm.Relations)
        {
            if (relV.Tags == null ||
                relV.Tags.GetValueOrDefault("type") != "restriction" ||
                !relV.Tags.ContainsKey("restriction")) continue;
            foreach (OsmMember memV in relV.Members ?? new List<OsmMember>())
                if (memV.Role == "via" && memV.Type == "node" &&
                    !viaPos.ContainsKey(memV.Ref))
                    viaPos[memV.Ref] = (0f, 0f);
        }
        if (viaPos.Count > 0)
            foreach (OsmNode ndV in osm.Nodes)
                if (viaPos.ContainsKey(ndV.Id))
                {
                    var (vx, vz) = frame.ToWorld(ndV.Lat, ndV.Lon);
                    viaPos[ndV.Id] = (vx, vz);
                }
        var viaStack = new Dictionary<long, int>();   // v0.47.1: стопка знаков

        // --- отношения-мультиполигоны (включая вложенные relation members) ---
        var relById = new Dictionary<long, OsmRelation>(osm.Relations.Count);
        foreach (OsmRelation r in osm.Relations) relById[r.Id] = r;
        int relIdx = 0;
        foreach (OsmRelation rel in osm.Relations)
        {
            relIdx++;
            if (relIdx % 2000 == 0)
                GD.Print($"[bld] rels {relIdx}/{osm.Relations.Count} " +
                         $"t={swBuild.ElapsedMilliseconds} мс");
            res.PoiInstConsumed = res.PoiInstLog.Count; // v0.68: сброс чужих прокси
            if (rel.Tags == null) continue;
            // v0.47 (Ф10.4): restriction-отношения — знак на via-узле
            // (первый обработчик отношений, до мультиполигонов);
            // v0.47.1: несколько ограничений на одном узле — стопка
            if (rel.Tags.TryGetValue("type", out string rtR) &&
                rtR == "restriction")
            {
                long viaRefR = 0;
                foreach (OsmMember mmR in rel.Members ??
                         new List<OsmMember>())
                    if (mmR.Role == "via" && mmR.Type == "node")
                    { viaRefR = mmR.Ref; break; }
                viaStack.TryGetValue(viaRefR, out int stackR);
                viaStack[viaRefR] = stackR + 1;
                EmitRestrictionSign(rel, wayById, viaPos, frame, extent,
                    grid, barAcc, res, stackR);
                continue;
            }
            if (rel.Tags.TryGetValue("type", out string rtB) && rtB == "building")
                continue; // parts отрендерены в way/relation циклах
            if (relOutlineRelIds.Contains(rel.Id))
                continue; // внешний outline-контур type=building (например, Останкинская башня rel 3440930)
            // v0.42: building:part-мультиполигоны (части соборов Лавры:
            // height/min_height на отношении) — строим как здания.
            // v0.45.0 (Ф10.2): классификатор роли МП (AreaRelKind) —
            // outer-кольца уходят в существующие way-диспетчеры
            // (parking/aeroway/площади-мощение/landuse), inner — дырки
            // площадей и дворы зданий.
            bool isPartRel = rel.Tags.ContainsKey("building:part") ||
                relPartRelIds.Contains(rel.Id);
            var kind = isPartRel ? AreaRelKind.Building : ClassifyAreaRel(rel.Tags);
            if (kind == AreaRelKind.None) continue;
            bool isBuilding = kind == AreaRelKind.Building;
            bool isWater = kind == AreaRelKind.Water;

            var outerWays = new List<OsmWay>();
            var innerWays = new List<OsmWay>();
            var visitedRels = new HashSet<long> { rel.Id };
            CollectRelationWays(rel, relById, wayById, outerWays, innerWays, visitedRels, false, 0);
            if (outerWays.Count == 0)
            {
                NotImplementedLog.Skip($"{(isBuilding ? "здание" : isWater ? "вода" : "area")}: " +
                    $"relation без outer-членов (members {rel.Members?.Count ?? 0})");
                continue;
            }

            var outerRings = StitchRings(outerWays, frame, extent, res);
            var innerRings = StitchRings(innerWays, frame, extent, res);

            // Каждая дырка — к содержащему её внешнему кольцу (наименьшему);
            // дырки внутри дырок (острова) становятся внешними кольцами.
            var holesByOuter = new Dictionary<int, List<List<P2>>>();
            var promoted = new List<List<P2>>();
            foreach (var hole in innerRings)
            {
                int best = -1;
                double bestArea = double.MaxValue;
                for (int i = 0; i < outerRings.Count; i++)
                {
                    if (!PolyMath.PointInRing(Representative(hole), outerRings[i])) continue;
                    double a = Math.Abs(PolyMath.Shoelace(outerRings[i]));
                    if (a < bestArea) { bestArea = a; best = i; }
                }
                if (best >= 0)
                {
                    if (!holesByOuter.TryGetValue(best, out var list))
                        holesByOuter[best] = list = new List<List<P2>>();
                    list.Add(hole);
                }
                else
                {
                    promoted.Add(hole); // остров внутри дырки
                }
            }

            // v0.45.0 (Ф10.2): единый план (outer, дырки) — острова promoted
            // идут как внешние кольца; диспетчер по роли МП (AreaRelKind).
            var plan = new List<(List<P2> outer, List<List<P2>> holes)>();
            for (int i = 0; i < outerRings.Count; i++)
                plan.Add((outerRings[i],
                    holesByOuter.TryGetValue(i, out var h) ? h : null));
            foreach (var island in promoted)
                plan.Add((island, null));

            bool anyBuilt = false;
            foreach (var (outer, holes) in plan)
            {
                if (outer == null || outer.Count < 3) continue;
                string cat = kind switch
                {
                    AreaRelKind.Building => "building",
                    AreaRelKind.Bridge => "bridge",
                    AreaRelKind.Water => "water",
                    AreaRelKind.Parking => "parking",
                    AreaRelKind.Aeroway => "aeroway",
                    AreaRelKind.Paving => "area:highway",
                    _ => "landuse",
                };
                int sb = bAcc.VertCount, sw = wAcc.VertCount,
                    sr = rAcc.VertCount, sl = lAcc.VertCount;
                switch (kind)
                {
                    case AreaRelKind.Building:
                        BuildBuilding(rel.Tags, outer, holes, grid, bAcc, res,
                            rel.Id, isPart: isPartRel);
                        break;
                    case AreaRelKind.Bridge:
                        EmitBridgePolygon(rel.Tags, outer, holes, grid, rAcc, barAcc, res);
                        break;
                    case AreaRelKind.Water:
                        int rwLay = ParseLayer(rel.Tags);
                        bool rwUnder = rwLay < 0 || IsTunnel(rel.Tags) ||
                            rel.Tags.GetValueOrDefault("location", "") == "underground";
                        float rwLift = rwUnder ? UndergroundDepth(rwLay < 0 ? rwLay : -1) : WaterLiftLevel;
                        BuildWaterArea(outer, holes, grid, wAcc, res, rwLift);
                        break;
                    case AreaRelKind.Parking:
                        EmitAreaParking(outer, holes, grid, rAcc, res);
                        break;
                    case AreaRelKind.Aeroway:
                        EmitAreaAeroway(rel.Tags, outer, grid, rAcc, res);
                        break;
                    case AreaRelKind.Paving:
                        EmitAreaPaving(rel.Tags, outer, holes, grid, rAcc, res);
                        break;
                    default:
                        StoreLanduseRing(res, outer);
                        EmitAreaLanduse(rel.Tags, outer, holes, grid,
                            barAcc, lAcc, res, rel.Id);
                        break;
                }
                anyBuilt = true;
                Record(res, bAcc, sb, 0, "relation", rel.Id, rel.Tags, cat);
                Record(res, wAcc, sw, 2, "relation", rel.Id, rel.Tags, cat);
                Record(res, rAcc, sr, 1, "relation", rel.Id, rel.Tags, cat);
                Record(res, lAcc, sl, 3, "relation", rel.Id, rel.Tags, cat);
            }
            if (anyBuilt) res.MultipolygonCount++;
        }

        if (_deferred)
        {
            // Ф16.1: фоновый билд — только чистые C#-буферы (без Godot-объектов);
            // ArrayMesh/материалы/прототипы POI собирает CommitPending на главном.
            res.DefBuildingsPick = CollectPicks ? CommitPlainBufs(bAcc) : null;
            res.DefRoadsPick = CollectPicks ? CommitPlainBufs(rAcc) : null;
            // v0.27 (Ф9.3): провода — до коммита barAcc (как в sync-пути)
            BuildPowerLines(osm, frame, extent, grid, barAcc, res);
            res.DefBarriersPick = CollectPicks ? CommitPlainBufs(barAcc) : null;
            bool chunkB = bAcc.VertCount > 150000;
            bool chunkR = rAcc.VertCount > 150000;
            bool chunkBar = barAcc.VertCount > 150000;
            if (chunkB) res.DefBuildingChunks = CommitChunkedBufs(bAcc, extent);
            if (chunkR) res.DefRoadChunks = CommitChunkedBufs(rAcc, extent);
            if (chunkBar) res.DefBarrierChunks = CommitChunkedBufs(barAcc, extent);
            res.DefBuildings = chunkB ? null : CommitTexturedBufs(bAcc);
            res.DefRoads = chunkR ? null : CommitTexturedBufs(rAcc);
            res.DefWater = CommitTexturedBufs(wAcc);
            if (res.DefWater is { Count: 0 })
            {
                // фолбэк как в sync-пути: CommitTextured(wAcc) ?? wAcc.Commit()
                res.DefWater = null;
                res.DefWaterPlain = CommitPlainBufs(wAcc);
            }
            res.DefLanduse = CommitPlainBufs(lAcc);
            res.DefBarriers = chunkBar ? null : CommitTexturedBufs(barAcc);
        }
        else
        {
            // v0.40: пикерные меши — только при включённом пикере
            // (GOR_PICK=0 экономит ~0.13 ГБ копий позиций/нормалей)
            res.BuildingsPick = CollectPicks
                ? bAcc.Commit() : null;   // единый буфер для пикера
            res.RoadsPick = CollectPicks ? rAcc.Commit() : null;
            // v0.27 (Ф9.3): провода — OSM power=line + процедурные уличные
            // линии вдоль дорог жилой зоны (в OSM Ейска низковольтных нет)
            BuildPowerLines(osm, frame, extent, grid, barAcc, res);
            res.BarriersPick = CollectPicks ? barAcc.Commit() : null;
            // Ф5.1: крупные категории — чанковый коммит (отсечение чанков);
            // Ф5.4: чанковая категория НЕ дублирует единый меш (пик памяти).
            bool chunkB = bAcc.VertCount > 150000;
            bool chunkR = rAcc.VertCount > 150000;
            bool chunkBar = barAcc.VertCount > 150000;
            if (chunkB) res.BuildingChunks = CommitChunked(bAcc, extent);
            if (chunkR) res.RoadChunks = CommitChunked(rAcc, extent);
            if (chunkBar) res.BarrierChunks = CommitChunked(barAcc, extent);
            res.Buildings = chunkB ? null : (CommitTextured(bAcc) ?? res.BuildingsPick);
            res.Roads = chunkR ? null : (CommitTextured(rAcc) ?? res.RoadsPick);
            res.Water = CommitTextured(wAcc) ?? wAcc.Commit();
            res.Landuse = lAcc.Commit();
            res.Barriers = chunkBar ? null : (CommitTextured(barAcc) ?? res.BarriersPick);
        }
        // v0.40: диагностика памяти acc (пресайз vs удвоения)
        System.Console.WriteLine(
            $"[dbg] accs: bld={bAcc.VertCount} roads={rAcc.VertCount} " +
            $"bar={barAcc.VertCount} water={wAcc.VertCount} " +
            $"land={lAcc.VertCount}");
        res.Vertices = bAcc.VertCount + rAcc.VertCount + wAcc.VertCount +
            lAcc.VertCount + barAcc.VertCount;
        if (LivingCity.Enabled && trafficSegs.Count > 0)
            res.TrafficPaths = LivingCity.BuildTrafficPaths(trafficSegs, stopNodes);
        if (LivingCity.PedsEnabled && pedSegs.Count > 0)
            res.PedPaths = LivingCity.BuildPedestrianPaths(pedSegs, pedSignals);
        if (PublicTransit.Enabled)
            res.Transit = PublicTransit.BuildTransitData(osm, grid, frame, extent);
        // v0.68: извлекаем прокси-боксы инстансов ДО Release
        if (CollectPicks && res.PickProxyAcc is { VertCount: > 0 })
        {
            res.PickProxyVerts = res.PickProxyAcc.V.ToArray();
            res.PickProxyNormals = res.PickProxyAcc.N.ToArray();
        }
        // Ф15.1: освобождаем промежуточные буферы сразу после подсчёта вершин
        bAcc.Release();
        rAcc.Release();
        wAcc.Release();
        lAcc.Release();
        barAcc.Release();
        return res;
    }

    // ------------------------------------------------------------------
    // Геометрия: конверсия и клиппинг
    // ------------------------------------------------------------------

    /// <summary>Геометрия пути → мировое кольцо, обрезанное по bbox (этап 3).</summary>
    private static List<P2> PolygonToWorld(double[][] geo, OsmGeoFrame frame,
        float extent, Result res, out bool fullyInside)
    {
        fullyInside = true;
        var pts = new List<P2>(geo.Length);
        foreach (double[] p in geo)
        {
            var (x, z) = frame.ToWorld(p[0], p[1]);
            if (x < -ClipMargin || x > extent + ClipMargin ||
                z < -ClipMargin || z > extent + ClipMargin)
                fullyInside = false;
            pts.Add(new P2(x, z));
        }
        var ring = PolyMath.CleanupRing(pts);
        if (ring.Count < 3) return null;
        var clipped = PolyMath.ClipToRect(ring, -ClipMargin, -ClipMargin,
            extent + ClipMargin, extent + ClipMargin);
        if (clipped.Count < 3)
        {
            res.PartialsDropped++;
            return null;
        }
        if (!fullyInside) res.PartialsClipped++;
        return clipped;
    }

    /// <summary>
    /// Линейные пути → непрерывные отрезки точек внутри bbox (с margin).
    /// Используется для лент (дороги/водотоки).
    /// </summary>
    private static List<List<Vector3>> ClipToWorldRuns(
        double[][] geo, OsmGeoFrame frame, float extent)
    {
        var runs = new List<List<Vector3>>();
        List<Vector3> cur = null;
        foreach (double[] p in geo)
        {
            var (x, z) = frame.ToWorld(p[0], p[1]);
            bool inside = x >= -ClipMargin && x <= extent + ClipMargin &&
                          z >= -ClipMargin && z <= extent + ClipMargin;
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

    private static P2 Representative(List<P2> ring)
    {
        // Вершина с максимальным отступом от центроида — надёжнее для
        // point-in-ring теста вложенности (не лежит на общей границе).
        var c = PolyMath.Centroid(ring);
        P2 best = ring[0];
        double bestD = -1;
        foreach (P2 p in ring)
        {
            double d = (p.X - c.X) * (p.X - c.X) + (p.Z - c.Z) * (p.Z - c.Z);
            if (d > bestD) { bestD = d; best = p; }
        }
        return best;
    }

    // ------------------------------------------------------------------
    // Сборка колец из членов мультиполигона
    // ------------------------------------------------------------------

    private sealed class Piece
    {
        public long FirstId, LastId;
        public List<P2> Pts;
        public bool Used;
    }

    /// <summary>Склеивает члены мультиполигона в замкнутые кольца (по узлам/координатам).</summary>
    private static void CollectRelationWays(OsmRelation rel,
        Dictionary<long, OsmRelation> relById, Dictionary<long, OsmWay> wayById,
        List<OsmWay> outerWays, List<OsmWay> innerWays, HashSet<long> visited,
        bool invertRole, int depth)
    {
        if (rel?.Members == null || depth > 4) return;
        foreach (OsmMember mem in rel.Members)
        {
            if (mem.Type == "way")
            {
                if (!wayById.TryGetValue(mem.Ref, out OsmWay mw) || mw.Geometry is not { Length: >= 2 })
                    continue;
                bool isInner = mem.Role == "inner";
                if (invertRole) isInner = !isInner;
                if (isInner) innerWays.Add(mw);
                else outerWays.Add(mw);
            }
            else if (mem.Type == "relation" && relById.TryGetValue(mem.Ref, out OsmRelation sub) &&
                     visited.Add(sub.Id))
            {
                bool subInvert = invertRole ^ (mem.Role == "inner");
                CollectRelationWays(sub, relById, wayById, outerWays, innerWays,
                    visited, subInvert, depth + 1);
            }
        }
    }

    private static List<List<P2>> StitchRings(List<OsmWay> ways, OsmGeoFrame frame,
        float extent, Result res)
    {
        var pieces = new List<Piece>();
        var rings = new List<List<P2>>();

        foreach (OsmWay w in ways)
        {
            var pts = new List<P2>(w.Geometry.Length);
            foreach (double[] p in w.Geometry)
            {
                var (x, z) = frame.ToWorld(p[0], p[1]);
                if (pts.Count == 0 ||
                    Math.Abs(x - pts[^1].X) > ClosedEps ||
                    Math.Abs(z - pts[^1].Z) > ClosedEps)
                    pts.Add(new P2(x, z));
            }
            if (pts.Count < 2) continue;
            bool hasIds = w.NodeIds is { Length: >= 2 };
            var piece = new Piece
            {
                Pts = pts,
                FirstId = hasIds ? w.NodeIds[0] : 0,
                LastId = hasIds ? w.NodeIds[^1] : 0,
            };
            // Уже замкнутый сам по себе путь — готовое кольцо.
            if ((piece.FirstId != 0 && piece.FirstId == piece.LastId) ||
                (piece.FirstId == 0 &&
                 Math.Abs(pts[0].X - pts[^1].X) < ClosedEps &&
                 Math.Abs(pts[0].Z - pts[^1].Z) < ClosedEps))
            {
                var ringPts = new List<P2>(pts);
                ringPts.RemoveAt(ringPts.Count - 1);
                var clipped = ClipRing(ringPts, extent);
                if (clipped != null) rings.Add(clipped);
                continue;
            }
            pieces.Add(piece);
        }

        // Соединяем открытые куски в цепочки (в обе стороны).
        foreach (Piece startPiece in pieces)
        {
            if (startPiece.Used) continue;
            startPiece.Used = true;
            var chain = new List<P2>(startPiece.Pts);
            long endId = startPiece.LastId;
            P2 endPos = chain[^1];
            long startId = startPiece.FirstId;
            P2 startPos = chain[0];

            bool extended = true;
            bool closed = false;
            while (extended && !closed)
            {
                extended = false;
                foreach (Piece q in pieces)
                {
                    if (q.Used) continue;
                    // к концу цепочки
                    if (EndsMatch(endId, endPos, q.FirstId, q.Pts[0]))
                    {
                        chain.AddRange(q.Pts);
                        endId = q.LastId; endPos = chain[^1]; q.Used = true; extended = true;
                    }
                    else if (EndsMatch(endId, endPos, q.LastId, q.Pts[^1]))
                    {
                        chain.AddRange(q.Pts.AsEnumerable().Reverse().Skip(1));
                        endId = q.FirstId; endPos = chain[^1]; q.Used = true; extended = true;
                    }
                    // к началу цепочки
                    else if (EndsMatch(startId, startPos, q.LastId, q.Pts[^1]))
                    {
                        var prep = new List<P2>(q.Pts);
                        prep.RemoveAt(prep.Count - 1);
                        prep.AddRange(chain);
                        chain = prep;
                        startId = q.FirstId; startPos = chain[0]; q.Used = true; extended = true;
                    }
                    else if (EndsMatch(startId, startPos, q.FirstId, q.Pts[0]))
                    {
                        var prep = q.Pts.AsEnumerable().Reverse().ToList();
                        prep.RemoveAt(prep.Count - 1);
                        prep.AddRange(chain);
                        chain = prep;
                        startId = q.LastId; startPos = chain[0]; q.Used = true; extended = true;
                    }

                    if (extended)
                    {
                        if (EndsMatch(startId, startPos, endId, endPos) &&
                            (startId != 0 ||
                             Math.Abs(startPos.X - endPos.X) + Math.Abs(startPos.Z - endPos.Z) < 1.0))
                        {
                            closed = true;
                        }
                        break;
                    }
                }
            }

            if (closed)
            {
                chain.RemoveAt(chain.Count - 1); // снимаем дубль смыкающей точки
                var clipped = ClipRing(chain, extent);
                if (clipped != null) rings.Add(clipped);
            }
            else if (chain.Count >= 2)
            {
                res.OpenRingsSkipped++;
                NotImplementedLog.Skip(
                    $"полигон: незамкнутое кольцо ({chain.Count} точек, " +
                    $"кусков {pieces.Count(p => p.Used)})");
            }
        }

        return rings;
    }

    private static bool EndsMatch(long idA, P2 posA, long idB, P2 posB)
    {
        if (idA != 0 && idB != 0) return idA == idB;
        return Math.Abs(posA.X - posB.X) < 0.5 && Math.Abs(posA.Z - posB.Z) < 0.5;
    }

    private static List<P2> ClipRing(List<P2> ring, float extent)
    {
        var cleaned = PolyMath.CleanupRing(ring);
        if (cleaned.Count < 3) return null;
        var clipped = PolyMath.ClipToRect(cleaned, -ClipMargin, -ClipMargin,
            extent + ClipMargin, extent + ClipMargin);
        return clipped.Count >= 3 ? clipped : null;
    }

    // ------------------------------------------------------------------
    // Здания
    // ------------------------------------------------------------------

    /// <summary>
    /// Контроль качества триангуляции: сумма модулей площадей треугольников
    /// должна совпадать с площадью полигона (минус дырки). Расхождение —
    /// недотриангуляция (дырки в меше) или перекрёстные треугольники
    /// («зигзаги» по кромкам). При GOR_DUMP_BAD=1 кольцо пишется в файл.
    /// </summary>
    internal static bool TriangulationIsBad(List<P2> outer, List<List<P2>> holes,
        List<int> tris, List<P2> verts, string tag)
    {
        double expected = Math.Abs(PolyMath.Shoelace(outer)) / 2.0;
        if (holes != null)
            foreach (var h in holes)
                expected -= Math.Abs(PolyMath.Shoelace(h)) / 2.0;
        double sum = 0;
        for (int t = 0; t + 2 < tris.Count; t += 3)
        {
            P2 a = verts[tris[t]], b = verts[tris[t + 1]], c = verts[tris[t + 2]];
            sum += Math.Abs((b.X - a.X) * (c.Z - a.Z) - (b.Z - a.Z) * (c.X - a.X)) / 2.0;
        }
        if (expected < 1.0) return false;
        bool bad = sum < expected * 0.985 || sum > expected * 1.015;
        if (bad && System.Environment.GetEnvironmentVariable("GOR_DUMP_BAD") == "1")
        {
            try
            {
                Directory.CreateDirectory("/tmp/bad_tris");
                string path = $"/tmp/bad_tris/{tag}_{outer.Count}v_{sum:F0}of{expected:F0}.txt";
                var sb = new System.Text.StringBuilder();
                foreach (var p in outer)
                    sb.Append(FormattableString.Invariant($"{p.X:F3} {p.Z:F3}\n"));
                File.WriteAllText(path, sb.ToString());
            }
            catch { /* дамп не критичен */ }
        }
        return bad;
    }

    /// <summary>Демо-сцена крыш (GOR_TEST_ROOFS=1): ряд зданий с разными
    /// roof:shape / цветами / материалами / min_height — визуальная проверка
    /// разбора тегов v0.7. Возвращает меш для добавления в сцену.</summary>
    public static ArrayMesh BuildDemoBuildings(TerrainData grid, float cx, float cz)
    {
        var acc = new Acc();
        var res = new Result();
        var demos = new (string tags, float w, float d)[]
        {
            ("building|house,building:levels|2", 16f, 11f),
            ("building|house,building:levels|2,roof:orientation|across,roof:height|3.2", 16f, 11f),
            ("building|house,building:levels|2,roof:direction|45,roof:angle|40", 14f, 14f),
            ("building|yes,building:levels|2,roof:shape|hipped,roof:colour|#8b3a2a,roof:height|3.5", 16f, 11f),
            ("building|retail,building:levels|2,roof:shape|pyramidal,building:colour|#cc4444,roof:height|4.5", 14f, 14f),
            ("building|residential,building:levels|2,roof:shape|skillion,roof:direction|180,roof:height|3,building:material|brick", 16f, 11f),
            ("building|church,building:levels|1,roof:shape|dome,roof:height|5,building:colour|#88aacc", 14f, 14f),
            ("building|office,building:height|9,min_height|3.5,building:colour|#ddbb44", 16f, 11f),
            ("building|apartments,building:levels|6,roof:shape|gabled,roof:orientation|across,roof:material|copper", 16f, 11f),
            ("building|house,building:levels|2,roof:shape|half-hipped,roof:colour|#7a5230,roof:height|2.8", 16f, 11f),
            ("building|barn,building:levels|2,roof:shape|gambrel,roof:colour|#6b4423,roof:height|4", 14f, 14f),
            ("building|residential,building:levels|3,roof:shape|mansard,roof:colour|#445566,roof:height|3.4,building:colour|#ccbb99", 16f, 11f),
            ("building|shed,building:levels|1,roof:shape|round,roof:colour|#8899aa,roof:height|2.6", 12f, 10f),
            ("building|church,building:levels|1,roof:shape|onion,roof:colour|#3a7d44,roof:height|6,building:colour|#d8d0c0", 12f, 12f),
            ("building|house,building:levels|2,roof:shape|saltbox,roof:colour|#8b3a2a,roof:height|2.6", 16f, 11f),
            ("building|tower,building:levels|2,roof:shape|cone,roof:colour|#2e6f40,roof:height|5.5", 12f, 12f),
            ("building|industrial,building:levels|2,roof:shape|sawtooth,roof:colour|#556677,roof:height|2.4", 18f, 12f),
            ("building|public,building:levels|2,roof:shape|butterfly,roof:colour|#774433,roof:height|2.4", 16f, 11f),
            ("building|apartments,building:levels|2,roof:shape|plants,roof:height|0", 16f, 11f),
        };

        int cols = 10;
        for (int idx = 0; idx < demos.Length; idx++)
        {
            var (tagsRaw, w, d) = demos[idx];
            int row = idx / cols, col = idx % cols;
            float x = cx + (col - (cols - 1) * 0.5f) * 22f;
            float z = cz + (row - 0.5f) * 24f;
            var tags = new Dictionary<string, string>();
            foreach (string kv in tagsRaw.Split(','))
            {
                string[] p = kv.Split('|');
                tags[p[0]] = p[1];
            }
            var ring = new List<P2>
            {
                new(x - w / 2, z - d / 2), new(x + w / 2, z - d / 2),
                new(x + w / 2, z + d / 2), new(x - w / 2, z + d / 2),
            };
            BuildBuilding(tags, ring, null, grid, acc, res, 0);
            var chk = BuildingSpec.Parse(tags, new Color(0.8f, 0.8f, 0.8f));
            GD.Print($"[demo] #{idx + 1} shape={chk.Shape} explicit={chk.ShapeExplicit} " +
                     $"H={chk.Height:F1} roofH={chk.RoofHeight?.ToString() ?? "авто"}");
        }
        GD.Print($"[demo] зданий-демо: {res.BuildingCount}, " +
                 $"фолбэков: {res.TriFallbacks}");
        return CommitTextured(acc) ?? acc.Commit();
    }

    /// <summary>Демо-сцена барьеров (GOR_TEST_BARRIERS=1): параллельные
    /// участки заборов/стен/изгородей с разными материалами и высотами.</summary>
    public static ArrayMesh BuildDemoBarriers(TerrainData grid, float cx, float cz)
    {
        var acc = new Acc();
        var res = new Result();
        var demos = new (string tags, int len)[]
        {
            ("barrier|fence", 70),
            ("barrier|fence,material|metal", 70),
            ("barrier|fence,fence_type|chain_link,height|2.2", 70),
            ("barrier|fence,fence_type|concrete,height|2.5", 70),
            ("barrier|wall,material|brick,height|2.4", 70),
            ("barrier|city_wall,height|4", 70),
            ("barrier|hedge,height|1.8", 70),
            ("barrier|retaining_wall,height|2", 70),
            ("barrier|guard_rail", 70),
            ("barrier|fence,height|1.2,material|wood", 70),
        };

        int k = 0;
        foreach (var (tagsRaw, len) in demos)
        {
            var tags = new Dictionary<string, string>();
            foreach (string kv in tagsRaw.Split(','))
            {
                string[] pr = kv.Split('|');
                tags[pr[0]] = pr[1];
            }
            float z = cz + (k - (demos.Length - 1) / 2.0f) * 9f;
            var run = new List<Vector3>();
            for (int i = 0; i <= 14; i++)
            {
                float x = cx - len / 2 + len * i / 14f;
                float zz = z + (float)Math.Sin(i / 14.0 * Math.PI) * 1.5f;
                run.Add(new Vector3(x, grid.SampleClamped(x, zz), zz));
            }
            var spec = BarrierSpec.Parse(tags);
            if (spec.Kind != BarrierSpec.Kind.Unknown)
                BuildBarrierRun(run, spec, grid, acc);
            k++;
        }
        GD.Print($"[demo] барьеров-демо: {res.BarrierCount}, " +
                 $"вершин: {acc.VertCount}");
        return acc.Commit();
    }

    /// <summary>Демо-сцена дорог (GOR_TEST_ROADS=1): параллельные тестовые
    /// участки с разной разметкой/покрытием/тротуарами для визуальной
    /// проверки разбора тегов v0.8.</summary>
    public static ArrayMesh BuildDemoRoads(TerrainData grid, float cx, float cz)
    {
        var acc = new Acc();
        var res = new Result();
        var demos = new (string tags, int len)[]
        {
            ("highway|primary,lanes|4,surface|concrete", 110),
            ("highway|motorway,lanes|4", 110),
            ("highway|residential,lanes|3,lane_markings|yes,sidewalk|both", 110),
            ("highway|secondary,oneway|yes,lanes|3,lane_markings|yes", 110),
            ("highway|residential,sidewalk|left,surface|paving_stones", 110),
            ("highway|track,surface|ground", 110),
            ("highway|service,surface|cobblestone", 110),
            ("highway|residential,surface|asphalt", 110),
        };

        int k = 0;
        foreach (var (tagsRaw, len) in demos)
        {
            var tags = new Dictionary<string, string>();
            foreach (string kv in tagsRaw.Split(','))
            {
                string[] pr = kv.Split('|');
                tags[pr[0]] = pr[1];
            }
            float z = cz + (k - (demos.Length - 1) / 2.0f) * 16f;
            var run = new List<Vector3>();
            for (int i = 0; i <= 26; i++)
            {
                float x = cx - len / 2 + len * i / 26f;
                float zz = z + (float)Math.Sin(i / 26.0 * Math.PI) * 2.5f;
                run.Add(new Vector3(x, grid.SampleClamped(x, zz), zz));
            }
            var spec = RoadSpec.Parse(tags, tags["highway"]);
            var st = new RibbonStyle(spec.FullWidth / 2f, spec.SurfaceColor,
                spec.Lift);
            if (System.Environment.GetEnvironmentVariable("GOR_DIAG_ROADS") == "1")
            {
                float g0 = grid.SampleClamped(run[0].X, run[0].Z);
                GD.Print($"[diag] road {k}: surf={spec.SurfaceKey} " +
                    $"col={spec.SurfaceColor} lift={spec.Lift:F2} " +
                    $"runY={run[0].Y:F2} grid={g0:F2}");
            }
            acc.SetMaterial("roadsurface/" + spec.SurfaceKey);
            BuildRibbonRun(run, st, grid, acc, res, true, false);
            acc.SetMaterial("roadsurface/prom_slabs");
            if (spec.SidewalkLeft)
                BuildSidewalkRun(run, 1, spec.FullWidth / 2f, spec.SwLeftWidth,
                    spec.Lift, grid, acc);
            if (spec.SidewalkRight)
                BuildSidewalkRun(run, -1, spec.FullWidth / 2f, spec.SwRightWidth,
                    spec.Lift, grid, acc);
            acc.SetMaterial(null);   // разметка — чистый цвет
            if (spec.Markings)
                BuildRoadMarkings(run, spec, grid, acc);
            k++;
        }
        GD.Print($"[demo] дорог-демо: {res.RoadCount}, " +
                 $"вершин: {acc.VertCount}");
        // Текстурированный меш: у лент свои материалы (asphalt/concrete/…),
        // пик-буфер остаётся vertex-color.
        return CommitTextured(acc) ?? acc.Commit();
    }

    private static void BuildBuilding(Dictionary<string, string> tags, List<P2> outer,
        List<List<P2>> holes, TerrainData grid, Acc acc, Result res, long id = 0,
        bool isPart = false)
    {
        if (outer.Count < 3) return;
        double area = Math.Abs(PolyMath.Shoelace(outer)) / 2.0;
        bool part = isPart || tags.ContainsKey("building:part");
        // Для архитектурных деталей (building:part: пилястры, колонны, главки) порог 0.05 м²,
        // для целых зданий сохраняем 2.0 м² для отсева геометрий-сливеров.
        if (area < (part ? 0.05 : 2.0)) return;

        // building=roof — навес: плита-крыша на колоннах, без стен (Ф4.1).
        if (tags.GetValueOrDefault("building") == "roof")
        {
            BuildCanopy(tags, outer, holes, grid, acc, res);
            return;
        }

        // v0.42 (регион Сергиев Посад): на склонах стены следуют рельефу —
        // низ каждой вершины = местная земля − 0.6 м, крыша плоская над
        // самой высокой точкой + height. Прежний «минимум кольца − 1 м»
        // закапывал постройки в склоны Лавры: купола торчали из земли
        // без стен, дома-«монолиты» на косогорах.
        // v0.98 (17.3): bbox контура → препятствие пешеходов (навесы/roof
        // на колоннах walkable — регистрация выше, до return).
        {
            float bMinX = float.MaxValue, bMinZ = float.MaxValue,
                  bMaxX = float.MinValue, bMaxZ = float.MinValue;
            foreach (var p in outer)
            {
                float px = (float)p.X, pz = (float)p.Z;
                if (px < bMinX) bMinX = px;
                if (px > bMaxX) bMaxX = px;
                if (pz < bMinZ) bMinZ = pz;
                if (pz > bMaxZ) bMaxZ = pz;
            }
            PedObstacles.AddBox(bMinX, bMinZ, bMaxX, bMaxZ);
        }
        int vn = outer.Count;
        var grounds = new float[vn];
        float minG = float.MaxValue, maxG = float.MinValue;
        float cx = 0, cz = 0;
        for (int i = 0; i < vn; i++)
        {
            float gy = grid.SampleClamped((float)outer[i].X, (float)outer[i].Z);
            grounds[i] = gy;
            if (gy < minG) minG = gy;
            if (gy > maxG) maxG = gy;
            cx += (float)outer[i].X; cz += (float)outer[i].Z;
        }
        if (holes != null)
            foreach (var h in holes)
                foreach (var p in h)
                {
                    float gy = grid.SampleClamped((float)p.X, (float)p.Z);
                    if (gy < minG) minG = gy;
                    if (gy > maxG) maxG = gy;
                }
        float baseY = minG - 0.6f;
        cx /= vn; cz /= vn;

        // Полная спецификация здания по тегам OSM (v0.7).
        var spec = BuildingSpec.Parse(tags, BuildingColor(tags));
        int bLay = ParseLayer(tags);
        if (bLay < 0 && spec.MinHeight <= 0f)
        {
            float estRoof = spec.RoofHeight ?? BuildingSpec.DefaultRoofHeight(spec.Shape, spec.Height, 10f, (float)area);
            float shift = spec.Height + estRoof + Math.Abs(UndergroundDepth(bLay));
            baseY -= shift;
            maxG -= shift;
            for (int i = 0; i < vn; i++) grounds[i] -= shift;
        }
        // Культовое здание без height/levels: стены собора много выше
        // бытового дефолта 5 м — иначе барабаны с min_height «висят».
        bool worship =
            (tags.GetValueOrDefault("building") is string bld &&
                (bld == "cathedral" || bld == "church" || bld == "temple" ||
                 bld == "monastery" || bld == "basilica")) ||
            tags.GetValueOrDefault("amenity") == "place_of_worship";
        if (worship &&
            !(tags.ContainsKey("height") || tags.ContainsKey("levels") ||
              tags.ContainsKey("building:levels") ||
              tags.ContainsKey("building:height")))
            spec.Height = 22f;
        // v0.42.1 (регион-тест СП, правила окон — запрос пользователя):
        // башни, крепостные стены (barrier=* / building=city_wall) и
        // культовые здания с их частями — оконная сетка не рисуется
        // (городская стена с окнами жилого дома — артефакт).
        bool windowless = worship ||
            (tags.GetValueOrDefault("building") is string bldW &&
                (bldW == "tower" || bldW == "city_wall")) ||
            tags.ContainsKey("barrier") ||
            (tags.GetValueOrDefault("building:part") is string bpW &&
                (bpW == "apse" || bpW == "tower" || bpW == "dome" ||
                 bpW == "drum" || bpW == "bell_tower"));
        float height = spec.Height;
        float topY = maxG + height;
        // Высота начала строения НАД МЕСТНОЙ землёй: min_height / min_level.
        // У навесов/мусорных контуров height < 1 — clamp снизу не валиден.
        float mhLocal = height > 1f
            ? Math.Clamp(spec.MinHeight, 0f, height - 1f)
            : 0f;
        // Пер-вершинные низы стен: местная земля − 0.6 м + min_height.
        var bottoms = new float[vn];
        for (int i = 0; i < vn; i++)
            bottoms[i] = grounds[i] - 0.6f + mhLocal;

        var center = new P2(cx, cz);
        // v0.38: безтеговые жилые дома — «народный набор» Ейска
        ApplyVernacular(spec, tags, center);
        var roofCol = spec.RoofColor ?? spec.WallColor.Darkened(0.28f);

        // Стены: внешнее кольцо — наружу, дырки — внутрь дырки (от полигона).
        // v0.22: высота этажа из building:levels / высоты — для окон.
        float floorH = MathF.Max(2.4f,
            height / Math.Max(1, (int)MathF.Round(height / 3.2f)));
        // v0.52 (Ф11.1): небоскрёбы (>=45 м) и стеклянные башни (>=18 м) —
        // единый тайловый фасад curtain_wall вместо миллионов пооконных квадов.
        if (AutoBudgetEnabled)
        {
            int tier = ComputeBudgetTier(acc.VertCount, AutoBudgetSoftCap, AutoBudgetHardCap);
            if (tier > CurrentBudgetTier)
            {
                CurrentBudgetTier = tier;
                GD.Print($"[budget] авто-бюджет Tier {tier} активирован (bld={acc.VertCount})");
            }
        }
        bool budgetCurtain = AutoBudgetEnabled && CurrentBudgetTier >= 2 && height >= 9f;
        bool curtainWall = !windowless &&
            (height >= 45f || (spec.WallMatKey == "glass" && height >= 18f));
        string wallMat = curtainWall
            ? "buildingwall/curtain_wall"
            : "buildingwall/" + spec.WallMatKey;
        bool shopfront = !windowless && IsShopfrontBuilding(tags);
        // v0.22/v0.84: дверь ставим ДО AddRingWalls, чтобы окна знали её координаты и не пересекались.
        if (height > 2.4f)
            AddDoor(acc, outer, baseY + mhLocal, center, topY);
        AddRingWalls(outer, bottoms, topY, center, spec.WallColor, acc,
            hole: false, wallMat: wallMat,
            spec: (windowless || curtainWall || budgetCurtain) ? null : spec, floorH: floorH,
            shopfront: shopfront);
        if (holes != null)
            foreach (var h in holes)
            {
                var hb = new float[h.Count];
                for (int i = 0; i < h.Count; i++)
                    hb[i] = grid.SampleClamped((float)h[i].X, (float)h[i].Z)
                        - 0.6f + mhLocal;
                AddRingWalls(h, hb, topY, PolyMath.Centroid(h),
                    spec.WallColor, acc, hole: true, wallMat: wallMat);
            }

        // Кровля: формы roof:shape на простых кольцах без дырок.
        // v0.58.0: требование «строго выпуклый 4-угольник, ≥ 40 м²»
        // убрано — квады обслуживают прежние специализированные
        // билдеры, остальные контуры (3+ вершин, вогнутые включительно)
        // — N-угольный BuildPolygonRoof; купольные формы — как прежде
        // на кольцах N >= 4 (веер/полусфера валидны на вогнутых).
        // Купола/пирамиды/луковицы/цилиндры ставятся и на многоугольные
        // ротонды (N >= 4): раньше требовался строго 4-угольник и купол
        // молча падал в плоскую. v0.42.1: Onion и Round тоже — апсиды и
        // барабаны соборов Лавры (17-угольные кольца, roof:shape=onion,
        // way 447825212) прежде получали плоскую крышу.
        bool domeLike = spec.Shape is BuildingSpec.RoofShape.Dome
            or BuildingSpec.RoofShape.Pyramid
            or BuildingSpec.RoofShape.Cone
            or BuildingSpec.RoofShape.Onion
            or BuildingSpec.RoofShape.Round;
        bool hasHoles = holes != null && holes.Count > 0;
        double minDomeArea = part ? 0.25 : 2.0;
        bool roofable = spec.Shape == BuildingSpec.RoofShape.Plants
            ? outer.Count >= 3
            : domeLike
                ? !hasHoles && outer.Count >= 4 && area >= minDomeArea
                // Ф14.2: скатные крыши строятся и на зданиях с внутренними дворами-колодцами
                : outer.Count >= 3;
            // v0.58.0: скатные формы — любой простой контур от 3 вершин,
            // без порога 40 м² и требования 4 вершин: N-угольники (гейты
            // отсекали ×1099 в Ейске/Москве: 5–217 вершин) уходят в
            // N-угольный BuildPolygonRoof, малые quads 2–39.9 м² (×834) —
            // в прежние квад-билдеры.
        // v0.57.5: журнал решений по крышам. Счётчики/причины — всегда
        // (сводка по сцене печатается в [8]); построчные [rooflog] с id —
        // под GOR_ROOF_LOG=1 (просмотр лога пользователем для разбора).
        bool roofBuilt = roofable && spec.Shape != BuildingSpec.RoofShape.Flat;
        string rawShapeTag = tags.GetValueOrDefault("roof:shape") ??
            tags.GetValueOrDefault("building:roof:shape");
        string flatReason = RoofFlatReason(spec.Shape, rawShapeTag,
            holes != null && holes.Count > 0, outer.Count, area, minDomeArea);
        if (roofBuilt)
            res.RoofShapedCount++;
        else if (flatReason != null)
        {
            res.RoofRejectedCount++;
            // Ключ сводки: категория причины без конкретных чисел — иначе
            // «площадь 24.8 м² < 40» даёт сотни несравнимых ключей.
            // Неизвестные значения тега оставляем целиком: это работный
            // список для маппинга в ShapeFromTag.
            string key;
            if (flatReason.StartsWith("неизвестное"))
                key = flatReason;
            else if (flatReason.StartsWith("площадь"))
                key = flatReason.Contains("< 5")
                    ? "площадь < 5 (купол. формы)"
                    : "площадь < 40 (скатные)";
            else
                key = flatReason.Contains('(')
                    ? flatReason.Substring(0, flatReason.IndexOf('(')).Trim()
                    : flatReason;
            res.RoofRejectReasons[key] =
                res.RoofRejectReasons.GetValueOrDefault(key) + 1;
        }
        if (RoofLogEnabled && (flatReason != null ||
            spec.Shape != BuildingSpec.RoofShape.Flat))
            GD.Print($"[rooflog] {(roofBuilt ? "ok   " : "FLAT ")}way={id} " +
                     $"\"{rawShapeTag ?? "-"}\"→{spec.Shape} area={area:F1} " +
                     $"верш={outer.Count}" +
                     (holes != null && holes.Count > 0
                         ? $" дырок={holes.Count}" : "") +
                     (flatReason != null ? $" причина='{flatReason}'" : ""));
        acc.SetMaterial("buildingroof/" + spec.RoofMatKey); // крыша (и плоская)
        if (roofable && spec.Shape != BuildingSpec.RoofShape.Flat && spec.Shape != BuildingSpec.RoofShape.Plants)
        {
            if (System.Environment.GetEnvironmentVariable("GOR_TEST_ROOFS") == "1")
                GD.Print($"[bld] shape={spec.Shape} topY={topY:F1} " +
                         $"roofH={(spec.RoofHeight?.ToString() ?? "авто")}");
            switch (spec.Shape)
            {
                // v0.58.0: квады — специализированные билдеры (точная
                // геометрия прежних версий), остальные контуры (3+ вершин,
                // вогнутые включительно) — генерализованный
                // BuildPolygonRoof: полосы «карниз → колено → конёк».
                case BuildingSpec.RoofShape.Gable:
                    if (!hasHoles && outer.Count == 4)
                        BuildGableRoof(outer, topY, spec, roofCol,
                            spec.WallColor, acc);
                    else
                        BuildPolygonRoof(spec.Shape, outer, topY, spec,
                            roofCol, spec.WallColor, acc);
                    break;
                case BuildingSpec.RoofShape.Hip:
                    if (!hasHoles && outer.Count == 4)
                        BuildHipRoof(outer, topY, spec, roofCol, acc);
                    else
                        BuildPolygonRoof(spec.Shape, outer, topY, spec,
                            roofCol, spec.WallColor, acc);
                    break;
                case BuildingSpec.RoofShape.Pyramid:
                    BuildPyramidRoof(outer, topY, spec, roofCol, acc);
                    break;
                case BuildingSpec.RoofShape.Cone:
                    BuildConeRoof(outer, topY, spec, roofCol, acc);
                    break;
                case BuildingSpec.RoofShape.Skillion:
                    if (!hasHoles && outer.Count == 4)
                        BuildSkillionRoof(outer, topY, spec, roofCol,
                            spec.WallColor, acc);
                    else
                        BuildPolygonRoof(spec.Shape, outer, topY, spec,
                            roofCol, spec.WallColor, acc);
                    break;
                case BuildingSpec.RoofShape.Dome:
                    BuildDomeRoof(outer, topY, spec, roofCol, acc);
                    break;
                case BuildingSpec.RoofShape.HalfHipped:
                    if (!hasHoles && outer.Count == 4)
                        BuildHalfHippedRoof(outer, topY, spec, roofCol, spec.WallColor, acc);
                    else
                        BuildPolygonRoof(spec.Shape, outer, topY, spec,
                            roofCol, spec.WallColor, acc);
                    break;
                case BuildingSpec.RoofShape.Gambrel:
                    if (!hasHoles && outer.Count == 4)
                        BuildGambrelRoof(outer, topY, spec, roofCol,
                            spec.WallColor, acc);
                    else
                        BuildPolygonRoof(spec.Shape, outer, topY, spec,
                            roofCol, spec.WallColor, acc);
                    break;
                case BuildingSpec.RoofShape.Mansard:
                    if (!hasHoles && outer.Count == 4)
                        BuildMansardRoof(outer, topY, spec, roofCol, acc);
                    else
                        BuildPolygonRoof(spec.Shape, outer, topY, spec,
                            roofCol, spec.WallColor, acc);
                    break;
                case BuildingSpec.RoofShape.Round:
                    // v0.42.2: контуры из 5+ вершин (барабаны-ротонды,
                    // N-угольники башен) — полусферой (N-независимый
                    // BuildDomeRoof); прежний свод BuildRoundRoof рассчитан
                    // на 4-угольник и на барабанах давал «паруса».
                    if (outer.Count >= 5)
                        BuildDomeRoof(outer, topY, spec, roofCol, acc);
                    else
                        BuildRoundRoof(outer, topY, spec, roofCol, acc);
                    break;
                case BuildingSpec.RoofShape.Onion:
                    BuildOnionRoof(outer, topY, spec, roofCol, acc);
                    break;
                case BuildingSpec.RoofShape.Saltbox:
                    if (!hasHoles && outer.Count == 4)
                        BuildSaltboxRoof(outer, topY, spec, roofCol,
                            spec.WallColor, acc);
                    else
                        BuildPolygonRoof(spec.Shape, outer, topY, spec,
                            roofCol, spec.WallColor, acc);
                    break;
                case BuildingSpec.RoofShape.Sawtooth:
                    if (!hasHoles && outer.Count == 4)
                        BuildSawtoothRoof(outer, topY, spec, roofCol,
                            spec.WallColor, acc);
                    else
                        BuildPolygonRoof(spec.Shape, outer, topY, spec,
                            roofCol, spec.WallColor, acc);
                    break;
                case BuildingSpec.RoofShape.Butterfly:
                    if (!hasHoles && outer.Count == 4)
                        BuildButterflyRoof(outer, topY, spec, roofCol,
                            spec.WallColor, acc);
                    else
                        BuildPolygonRoof(spec.Shape, outer, topY, spec,
                            roofCol, spec.WallColor, acc);
                    break;
            }
        }
        else
        {
            var tris = PolyMath.Triangulate(outer, holes, out var verts);
            if (tris.Count == 0 || TriangulationIsBad(outer, holes, tris, verts, "bld"))
            {
                res.TriFallbacks++;
                if (System.Environment.GetEnvironmentVariable("GOR_DUMP_BAD") == "1")
                    GD.Print($"[fallback] кольцо {outer.Count}в, дырок " +
                             $"{holes?.Count ?? 0}, площадь {area:F0}");
                FanFallback(outer, topY, roofCol, acc);
            }
            else
            {
                EmitFlatTris(tris, verts, topY, roofCol, acc);
            }
            // v0.22: труба + вент-блоки на плоских крышах
            if (RoofPropsEnabled && spec.Shape != BuildingSpec.RoofShape.Plants && area > 80 && height > 2.5f &&
                (holes == null || holes.Count == 0) &&
                (!AutoBudgetEnabled || CurrentBudgetTier == 0 || (CurrentBudgetTier == 1 && area > 250)))
                if (bLay >= 0) AddRoofProps(acc, center, topY);
        }

        res.BuildingCount++;
    }

    /// <summary>Раздвижка совпадающих стен: смежные части мультиполигона и
    /// соседние здания рисуют стены вдоль общего ребра с противоположными
    /// нормалями — без раздвижки они совпадают и Z-файтят (зигзаги-зубцы).
    /// 8 см наружу для каждой стороны — глазом не видно, артефакт уходит.</summary>
    private const float WallSeparation = 0.08f;

    // v0.22 (Фаза 7.2): окна/двери на фасадах и трубы на плоских крышах.
    /// <summary>v0.22: отладка — сколько рядов окон построено.</summary>
    internal static int WinRowsTotal;

    /// <summary>GOR_WINDOWS=0 — отключить окна и двери.</summary>
    internal static readonly bool WindowsEnabled =
        System.Environment.GetEnvironmentVariable("GOR_WINDOWS") != "0";
    /// <summary>Ф15.1: GOR_AUTO_BUDGET=1 (по умолчанию) — адаптивное упрощение
    /// пооконных квадов на сверхплотных центрах (Красная пл. / Москва-Сити).</summary>
    internal static readonly bool AutoBudgetEnabled =
        System.Environment.GetEnvironmentVariable("GOR_AUTO_BUDGET") != "0";
    internal static int AutoBudgetSoftCap =>
        int.TryParse(System.Environment.GetEnvironmentVariable("GOR_AUTO_BUDGET_SOFT"), out int v) && v > 0
            ? v : 1_800_000;
    internal static int AutoBudgetHardCap =>
        int.TryParse(System.Environment.GetEnvironmentVariable("GOR_AUTO_BUDGET_HARD"), out int v) && v > 0
            ? v : 2_600_000;
    internal static int CurrentBudgetTier;

    internal static int ComputeBudgetTier(int bldVerts, int softCap, int hardCap) =>
        bldVerts >= hardCap ? 2 : bldVerts >= softCap ? 1 : 0;
    /// <summary>GOR_ROOFPROPS=0 — отключить трубы/вентиляцию.</summary>
    internal static readonly bool RoofPropsEnabled =
        System.Environment.GetEnvironmentVariable("GOR_ROOFPROPS") != "0";
    /// <summary>GOR_ROOF_LOG=1 — детальный журнал решений по крышам
    /// ([rooflog]: id, тег, тип, причина отклонения).</summary>
    internal static readonly bool RoofLogEnabled =
        System.Environment.GetEnvironmentVariable("GOR_ROOF_LOG") == "1";

    /// <summary>v0.58.0: причина, по которой крыша здания с явной формой
    /// уйдёт в плоские (null — оформится или плоская задана тегом).
    /// Зеркалит гейт roofable: дырки → вершины → площадь. С v0.58.0
    /// отсечения по вогнутости/4-угольности/порогу 40 м² убраны.
    /// Чистая функция — покрыта самтестами.</summary>
    internal static string RoofFlatReason(BuildingSpec.RoofShape shape,
        string rawShape, bool hasHoles, int vertCount, double area,
        double minDomeArea = 2.0)
    {
        if (shape == BuildingSpec.RoofShape.Flat)
            return rawShape != null &&
                   rawShape.Trim().ToLowerInvariant() != "flat"
                ? $"неизвестное roof:shape '{rawShape}'"
                : null; // плоская по умолчанию или задана тегом flat
        if (shape == BuildingSpec.RoofShape.Plants)
            return vertCount < 3 ? $"меньше 3 вершин ({vertCount})" : null;
        bool domeLike = shape is BuildingSpec.RoofShape.Dome
            or BuildingSpec.RoofShape.Pyramid
            or BuildingSpec.RoofShape.Cone
            or BuildingSpec.RoofShape.Onion
            or BuildingSpec.RoofShape.Round;
        if (domeLike && hasHoles) return "внутренние кольца (дырки)";
        if (domeLike)
        {
            if (vertCount < 4) return $"меньше 4 вершин ({vertCount})";
            if (area < minDomeArea) return $"площадь {area:F1} м² < {minDomeArea:0.#}";
        }
        else
        {
            if (vertCount < 3) return $"меньше 3 вершин ({vertCount})";
        }
        return null;
    }

    /// <summary>Стены кольца: низ по пер-вершинным высотам bottoms[i]
    /// (v0.42 — следование склону), верх плоский topY. Для дырок spec
    /// не передаётся — окна только на наружных стенах. wallMat — материал
    /// стен: v0.42.1 восстанавливается НА КАЖДОМ ребре, потому что окна
    /// предыдущего ребра (AddWallWindows) переключали буфер на стекло,
    /// и стены уезжали в «стеклянный» материал — тёмно-синие фасады
    /// («половина здания чёрная», городская стена Лавры).</summary>
    private static void AddRingWalls(List<P2> ring, float[] bottoms, float topY,
        P2 center, Color col, Acc acc, bool hole, string wallMat,
        BuildingSpec.Spec spec = null, float floorH = 3.2f, bool shopfront = false)
    {
        int n = ring.Count;
        for (int i = 0; i < n; i++)
        {
            acc.SetMaterial(wallMat);
            P2 p0 = ring[i], p1 = ring[(i + 1) % n];
            var outN = new Vector3((float)(p1.Z - p0.Z), 0, -(float)(p1.X - p0.X));
            // Наружу от центра кольца (outer) / внутрь двора (дырка);
            // у вырожденных рёбер — Forward, ребро считаем «флипнутым».
            bool flip;
            if (outN.LengthSquared() > 1e-8f)
            {
                var toMid = new Vector3(
                    (float)((p0.X + p1.X) / 2 - center.X), 0,
                    (float)((p0.Z + p1.Z) / 2 - center.Z));
                bool away = outN.Dot(toMid) >= 0;
                flip = hole ? !away : away;
            }
            else
            {
                flip = true;
            }
            if (flip) outN = -outN;
            outN = outN.Normalized();

            var off = outN * WallSeparation;
            // v0.42.1 (регион-тест СП): на ВОГНУТЫХ контурах (Г- и
            // П-образные дома, крепостная стена 551734630) часть рёбер
            // не флипается (outN уже наружу) — прежняя обмотка делала их
            // лицевой стороной ВНУТРЬ здания. Материалы стен —
            // cull_disabled, так что это было не заметно, но согласуем
            // обмотку треугольников с направлением нормали.
            float b0v = bottoms[i], b1v = bottoms[(i + 1) % n];
            float wallLow = Math.Min(b0v, b1v);
            float wallHigh = Math.Max(b0v, b1v);
            var a0 = new Vector3((float)p0.X, b0v, (float)p0.Z) + off;
            var b0 = new Vector3((float)p1.X, b1v, (float)p1.Z) + off;
            var a1 = new Vector3((float)p0.X, topY, (float)p0.Z) + off;
            var b1 = new Vector3((float)p1.X, topY, (float)p1.Z) + off;
            if (flip)
            {
                acc.Tri(a0, outN, b0, outN, b1, outN, col);
                acc.Tri(a0, outN, b1, outN, a1, outN, col);
            }
            else
            {
                acc.Tri(b0, outN, a0, outN, a1, outN, col);
                acc.Tri(b0, outN, a1, outN, b1, outN, col);
            }
            // v0.24: цокольная полоса — тёмная нижняя полоса по периметру.
            // На крутом склоне (перепад в стене > 1.2 м) горизонтальный
            // цоколь «висит» — не рисуем.
            if (topY - wallLow > 2.2f && wallHigh - wallLow < 1.2f)
            {
                acc.SetMaterial("buildingwall/plinth");
                AddStrip(acc, a0, b0, wallLow, wallLow + 0.55f, outN, 0.03f,
                    new Color(0.55f, 0.54f, 0.52f));
                PlinthSegs++;
            }
            // v0.22: окна на фасадах — только наружные стены (не дырки).
            // Нормаль стен после коррекции смотрит ВНУТРЬ кольца, окнам
            // нужен наружный бок: смещаем по -outN (наружу от стены).
            // Низ окон — верхняя точка фундамента (угол с местной землёй
            // выше), иначе на склоне ряды «висят» в воздухе.
            // v0.46 (Ф10.8): витрины на первом этаже магазинов/кафе/коммерции
            if (WindowsEnabled && shopfront && !hole &&
                wallHigh - wallLow < 1.2f && topY - wallHigh > 2.6f)
            {
                AddShopfronts(acc, a0, b0, -outN, wallHigh, topY, _curDoorPositions);
            }
            if (WindowsEnabled && spec != null && !hole &&
                topY - wallLow > 4.2f)
            {
                long wseed = (long)(a0.X * 73856093f)
                           ^ (long)(a0.Z * 19349663f);
                long bseed = (long)(center.X * 73856093.0)
                           ^ (long)(center.Z * 19349663.0);
                float winBottom = shopfront ? MathF.Min(wallHigh + 3.0f, topY - 1.5f) : wallHigh;
                if (topY - winBottom > 2.2f)
                    AddWallWindows(acc, a0, b0, -outN, winBottom, topY, spec,
                        floorH, wseed, bseed, _curDoorPositions);
            }
        }
    }

    // ------------------------------------------------------------------
    // Фаза 7.2 (v0.22): окна, двери, крышные трубы
    // ------------------------------------------------------------------

    /// <summary>Вертикальный квад: p00/p10 — низ, p01/p11 — верх.</summary>
    private static void AddVQuad(Acc acc, Vector3 p00, Vector3 p10,
        Vector3 p11, Vector3 p01, Vector3 n, Color c)
    {
        acc.Tri(p00, n, p10, n, p11, n, c);
        acc.Tri(p00, n, p11, n, p01, n, c);
    }

    /// <summary>Вертикальная полоса между основаниями a..b на y0..y1,
    /// смещённая на off вдоль n. Внимание: y0 задан явно — высота базы
    /// точек a/b (baseY стены) не используется.</summary>
    private static void AddStrip(Acc acc, Vector3 a, Vector3 b,
        float y0, float y1, Vector3 n, float off, Color c)
    {
        var A = new Vector3(a.X, y0, a.Z) + n * off;
        var B = new Vector3(b.X, y0, b.Z) + n * off;
        var A1 = new Vector3(a.X, y1, a.Z) + n * off;
        var B1 = new Vector3(b.X, y1, b.Z) + n * off;
        AddVQuad(acc, A, B, B1, A1, n, c);
    }

    /// <summary>Вертикальный квад с явными UV (u0..u1 слева направо, v0 верх..v1 низ).</summary>
    private static void AddVQuadUV(Acc acc, Vector3 p00, Vector3 p10,
        Vector3 p11, Vector3 p01, Vector3 n, Color c,
        float u0, float v0, float u1, float v1)
    {
        var uv00 = new Vector2(u0, v1);
        var uv10 = new Vector2(u1, v1);
        var uv11 = new Vector2(u1, v0);
        var uv01 = new Vector2(u0, v0);
        acc.Tri(p00, n, p10, n, p11, n, c, uv00, uv10, uv11);
        acc.Tri(p00, n, p11, n, p01, n, c, uv00, uv11, uv01);
    }

    private static void AddStripUV(Acc acc, Vector3 a, Vector3 b,
        float y0, float y1, Vector3 n, float off, Color c,
        float u0, float v0, float u1, float v1)
    {
        var A = new Vector3(a.X, y0, a.Z) + n * off;
        var B = new Vector3(b.X, y0, b.Z) + n * off;
        var A1 = new Vector3(a.X, y1, a.Z) + n * off;
        var B1 = new Vector3(b.X, y1, b.Z) + n * off;
        AddVQuadUV(acc, A, B, B1, A1, n, c, u0, v0, u1, v1);
    }

    private static readonly Color WindowFrameCol = new(0.93f, 0.93f, 0.90f);

    // v0.24/v0.43: счётчики для отладки (печать после сборки).
    internal static int PlinthSegs, LitWins, PhotoWins, FoamSegs, ShopfrontWins;
    [ThreadStatic] private static List<Vector2> _curDoorPositions;

    /// <summary>Широкие витринные окна на первом этаже (магазины, кафе, коммерция).</summary>
    internal static bool IsNearDoor(Vector3 c0, Vector3 c1, List<Vector2> doors)
    {
        if (doors == null || doors.Count == 0) return false;
        Vector2 p0 = new(c0.X, c0.Z);
        Vector2 p1 = new(c1.X, c1.Z);
        Vector2 seg = p1 - p0;
        float len2 = seg.LengthSquared();
        if (len2 < 1e-4f) return false;
        float len = MathF.Sqrt(len2);
        Vector2 dir = seg / len;
        foreach (Vector2 d in doors)
        {
            Vector2 rel = d - p0;
            float proj = rel.Dot(dir);
            if (proj < -0.90f || proj > len + 0.90f) continue;
            float perp = MathF.Abs(rel.X * dir.Y - rel.Y * dir.X);
            if (perp < 0.95f) return true;
        }
        return false;
    }

    private static void AddShopfronts(Acc acc, Vector3 a0, Vector3 b0,
        Vector3 n, float bottomY, float topY, List<Vector2> doors = null)
    {
        Vector3 h = b0 - a0; h.Y = 0;
        float L = h.Length();
        if (L < 4.0f) return;
        float y0 = bottomY + 0.65f;
        float y1 = MathF.Min(bottomY + 2.75f, topY - 0.45f);
        if (y1 - y0 < 1.1f) return;
        const float paneW = 2.4f, step = 3.1f;
        int count = Math.Max(1, (int)((L - 1.4f) / step));
        float start = (L - (count - 1) * step - paneW) * 0.5f;
        if (start < 0.5f) start = 0.5f;
        var dir = h / L;
        acc.SetMaterial("buildingwindow/shopfront");
        var white = new Color(1f, 1f, 1f);
        for (int k = 0; k < count; k++)
        {
            float t = start + k * step;
            if (t + paneW > L - 0.4f) break;
            var c0 = a0 + dir * t;
            var c1 = a0 + dir * (t + paneW);
            if (IsNearDoor(c0, c1, doors)) continue;
            AddStrip(acc, c0, c1, y0, y1, n, 0.035f, white);
            ShopfrontWins++;
        }
    }

    /// <summary>v0.43 (Ф10.7): выбор типа окон здания — 0 процедурные,
    /// 1 photo1 (window1.png), 2 photo2 (window2.png). Детерминирован по bseed.</summary>
    internal static int SelectWindowPhotoStyle(BuildingSpec.Spec spec,
        int floors, long bseed)
    {
        float h = Hash01(bseed, 73);
        if (spec != null && spec.WallMatKey == "glass")
            return h < 0.55f ? 1 : 2;
        if (floors < 2)
            return h < 0.35f ? 2 : 0;
        if (h < 0.30f) return 1;
        if (h < 0.55f) return 2;
        return 0;
    }

    /// <summary>Окна по краю стены: ряды по этажам; v0.43 (Ф10.7) —
    /// часть зданий получает фото-витражи (window1/2.png) 1 квадом на окно,
    /// остальные — классическую раму + отлив + стекло.</summary>
    private static void AddWallWindows(Acc acc, Vector3 a0, Vector3 b0,
        Vector3 n, float bottomY, float topY, BuildingSpec.Spec spec,
        float floorH, long wseed, long bseed = 0, List<Vector2> doors = null)
    {
        Vector3 h = b0 - a0; h.Y = 0;
        float L = h.Length();
        if (L < 3.0f) return;
        float wallH = topY - bottomY;
        int floors = Math.Max(1,
            (int)MathF.Round(wallH / MathF.Max(floorH, 2.4f)));
        bool tier1 = AutoBudgetEnabled && CurrentBudgetTier >= 1;
        int maxRows = tier1 ? 8 : (wallH > 50f ? 14 : 12);
        int rows = Math.Clamp(floors - 1, 1, maxRows);
        // v0.51 (Ф11.1): на высотках (>45 м) укрупняем шаг окон, чтобы небоскрёбы
        // не раздували bld до 5.5M+ вершин (экономия ~2–3M вершин на 4-ГиБ стенде).
        float step = wallH > 90f ? 6.0f : (wallH > 45f ? 4.8f : (tier1 ? 5.2f : 3.4f));
        var dir = h / L;
        float w = Math.Min(1.4f, Math.Min(L * 0.24f, step - 0.35f));
        int count = Math.Max(1, (int)((L - 1.6f) / step));
        float start = MathF.Max(0.45f, (L - ((count - 1) * step + w)) * 0.5f);
        float yStep = (topY - bottomY) / (rows + 1);
        float wh = Math.Min(1.35f, yStep * 0.48f);
        WinRowsTotal += rows;
        if (System.Environment.GetEnvironmentVariable("GOR_DBG_WIN") == "1")
            GD.Print($"[win] L={L:F1} floors={floors} rows={rows} " +
                     $"count={count} bottom={bottomY:F1} top={topY:F1}");
        // v0.43 (Ф10.7): фото-витражи (window1/2.png) — 1 квад с альфа-вырезом
        int photoStyle = SelectWindowPhotoStyle(spec, floors,
            bseed != 0 ? bseed : wseed);
        // v0.51 (Ф11.1): на высотках > 40 м всегда 1-квадовые фото-окна (вместо 6 квадов на окно)
        if (photoStyle == 0 && (wallH > 40f || (tier1 && wallH >= 8.5f)))
            photoStyle = Hash01(bseed != 0 ? bseed : wseed, 79) < 0.5f ? 1 : 2;
        if (photoStyle > 0)
        {
            string baseMat = photoStyle == 1
                ? "buildingwindow/photo1" : "buildingwindow/photo2";
            string litMat = baseMat + "_lit";
            // Точные UV-границы непрозрачного окна в window1.png / window2.png
            float u0 = photoStyle == 1 ? 0.110f : 0.254f;
            float v0 = photoStyle == 1 ? 0.058f : 0.062f;
            float u1 = photoStyle == 1 ? 0.890f : 0.745f;
            float v1 = photoStyle == 1 ? 0.942f : 0.936f;
            var white = new Color(1f, 1f, 1f);
            for (int r = 1; r <= rows; r++)
            {
                float yc = bottomY + yStep * r;
                float y0 = yc - wh / 2 - 0.09f;
                float y1 = yc + wh / 2 + 0.09f;
                for (int k = 0; k < count; k++)
                {
                    float t = start + k * step;
                    if (t + w > L - 0.3f) continue;
                    var e0 = a0 + dir * (t - 0.09f);
                    var e1 = a0 + dir * (t + w + 0.09f);
                    if (y0 < bottomY + 3.0f && IsNearDoor(e0, e1, doors)) continue;
                    bool isLit = Hash01(wseed + r * 61 + k * 131, 17) < 0.35f;
                    acc.SetMaterial(isLit ? litMat : baseMat);
                    if (isLit) LitWins++;
                    PhotoWins++;
                    AddStripUV(acc, e0, e1, y0, y1, n, 0.045f, white,
                        u0, v0, u1, v1);
                }
            }
            return;
        }
        // проход 1: рамы (4 полосы на окно)
        acc.SetMaterial("buildingwindow/frame");
        for (int r = 1; r <= rows; r++)
        {
            float yc = bottomY + yStep * r;
            float y0 = yc - wh / 2, y1 = yc + wh / 2;
            for (int k = 0; k < count; k++)
            {
                float t = start + k * step;
                if (t + w > L - 0.3f) continue;
                var c0 = a0 + dir * t;
                var c1 = a0 + dir * (t + w);
                var e0 = c0 - dir * 0.09f;
                var e1 = c1 + dir * 0.09f;
                if (y0 - 0.09f < bottomY + 3.0f && IsNearDoor(e0, e1, doors)) continue;
                AddStrip(acc, e0, e1, y1, y1 + 0.09f, n, 0.06f, WindowFrameCol);
                AddStrip(acc, e0, e1, y0 - 0.09f, y0, n, 0.06f, WindowFrameCol);
                AddStrip(acc, e0, c0, y0 - 0.09f, y1 + 0.09f, n, 0.06f,
                    WindowFrameCol);
                AddStrip(acc, c1, e1, y0 - 0.09f, y1 + 0.09f, n, 0.06f,
                    WindowFrameCol);
            }
        }
        // v0.28 (Ф9.4): подоконники-отливы под окнами (вылет 9.5 см)
        acc.SetMaterial("buildingwall/concrete");
        var sillCol = new Color(0.72f, 0.72f, 0.70f);
        for (int r = 1; r <= rows; r++)
        {
            float yc = bottomY + yStep * r;
            float y0 = yc - wh / 2;
            for (int k = 0; k < count; k++)
            {
                float t = start + k * step;
                if (t + w > L - 0.3f) continue;
                var c0 = a0 + dir * t;
                var c1 = a0 + dir * (t + w);
                var e0 = c0 - dir * 0.11f;
                var e1 = c1 + dir * 0.11f;
                if (y0 - 0.17f < bottomY + 3.0f && IsNearDoor(e0, e1, doors)) continue;
                AddStrip(acc, e0, e1, y0 - 0.17f, y0 - 0.10f, n, 0.095f,
                    sillCol);
            }
        }
        // проход 2: стекло — v0.24: часть окон «горит» ночью (glass_lit).
        for (int r = 1; r <= rows; r++)
        {
            float yc = bottomY + yStep * r;
            float y0 = yc - wh / 2, y1 = yc + wh / 2;
            for (int k = 0; k < count; k++)
            {
                float t = start + k * step;
                if (t + w > L - 0.3f) continue;
                var c0 = a0 + dir * t;
                var c1 = a0 + dir * (t + w);
                if (y0 - 0.09f < bottomY + 3.0f && IsNearDoor(c0, c1, doors)) continue;
                acc.SetMaterial(
                    Hash01(wseed + r * 61 + k * 131, 17) < 0.35f
                        ? "buildingwindow/glass_lit"
                        : "buildingwindow/glass");
                if (acc != null && Hash01(wseed + r * 61 + k * 131, 17) < 0.35f)
                    LitWins++;
                AddStrip(acc, c0, c1, y0, y1, n, 0.015f, new Color(1f, 1f, 1f));
            }
        }
    }

    /// <summary>Дверь на самом длинном крае здания: тёмная панель +
    /// светлая наличник (рама). Точка входа из OSM — v0.23.</summary>
    private static void AddDoor(Acc acc, List<P2> ring, float baseY,
        P2 center, float topY)
    {
        int n = ring.Count;
        int best = -1;
        float bl = 0;
        for (int i = 0; i < n; i++)
        {
            var p0 = ring[i];
            var p1 = ring[(i + 1) % n];
            float dx = (float)(p1.X - p0.X), dz = (float)(p1.Z - p0.Z);
            float l = MathF.Sqrt(dx * dx + dz * dz);
            if (l > bl) { bl = l; best = i; }
        }
        if (best < 0 || bl < 2.0f) return;
        var q0 = ring[best];
        var q1 = ring[(best + 1) % n];
        var outN = new Vector3((float)(q1.Z - q0.Z), 0, -(float)(q1.X - q0.X));
        if (outN.LengthSquared() < 1e-8f) return;
        var toMid = new Vector3((float)((q0.X + q1.X) / 2 - center.X), 0,
            (float)((q0.Z + q1.Z) / 2 - center.Z));
        if (outN.Dot(toMid) < 0) outN = -outN;
        outN = outN.Normalized();
        var a0 = new Vector3((float)q0.X, baseY, (float)q0.Z) +
                 outN * WallSeparation;
        var b0 = new Vector3((float)q1.X, baseY, (float)q1.Z) +
                 outN * WallSeparation;
        var dir = (b0 - a0) / bl;
        dir.Y = 0;
        float dw = Math.Min(1.1f, bl * 0.35f);
        float t = bl / 2 - dw / 2;
        var c0 = a0 + dir * t;
        var c1 = a0 + dir * (t + dw);
        // v0.36: земля ≈ baseY + 1.1 м; дверь не выше стены — верх на
        // 0.3 м ниже topY, у низких одноэтажек дверь укорачивается
        // (мин 1.4 м, ниже — не рисуем: торчала над крышей, скрин теста)
        float gy = baseY + 1.1f;
        float dh = MathF.Min(2.0f, (topY - 0.3f) - gy);
        if (dh < 1.4f) return;
        float y1 = gy + dh;
        acc.SetMaterial("buildingwindow/frame");
        var e0 = c0 - dir * 0.10f;
        var e1 = c1 + dir * 0.10f;
        AddStrip(acc, e0, e1, y1, y1 + 0.10f, outN, 0.05f, WindowFrameCol);
        AddStrip(acc, e0, c0, gy - 0.10f, y1 + 0.10f, outN, 0.05f,
            WindowFrameCol);
        AddStrip(acc, c1, e1, gy - 0.10f, y1 + 0.10f, outN, 0.05f,
            WindowFrameCol);
        acc.SetMaterial("buildingwall/wood");
        AddStrip(acc, c0, c1, gy, y1, outN, 0.02f, new Color(0.30f, 0.24f, 0.20f));
        _curDoorPositions?.Add(new Vector2((c0.X + c1.X) * 0.5f, (c0.Z + c1.Z) * 0.5f));
    }

    /// <summary>v0.38: «народная застройка» — жилые дома без OSM-тегов
    /// цвета/материала получают детерминированный (по центру) набор
    /// фасадов и крыш Ейска: силикатный/оранжевый кирпич, штукатурка
    /// беж/жёлт/серый; шифер, профлист, фальц. Цвета вшиты в текстуры —
    /// tint белый.</summary>
    private static readonly Color VernWhite = new(1f, 1f, 1f);
    private static readonly Color VernRoofTint = new(0.88f, 0.90f, 0.92f);

    private static void ApplyVernacular(BuildingSpec.Spec spec,
        Dictionary<string, string> tags, P2 center)
    {
        if (!spec.WallTagged && BuildingSpec.IsHouseLike(
                tags.GetValueOrDefault("building", "")))
        {
            float h1 = Hash01((long)center.X * 73856093 +
                              (long)center.Z * 19349663, 41);
            if (h1 < 0.28f)
            { spec.WallMatKey = "plaster_beige"; spec.WallColor = VernWhite; }
            else if (h1 < 0.40f)
            { spec.WallMatKey = "plaster_yellow"; spec.WallColor = VernWhite; }
            else if (h1 < 0.50f)
            { spec.WallMatKey = "plaster_grey"; spec.WallColor = VernWhite; }
            else if (h1 < 0.72f)
            { spec.WallMatKey = "brick_white"; spec.WallColor = VernWhite; }
            else if (h1 < 0.82f)
            { spec.WallMatKey = "brick_orange"; spec.WallColor = VernWhite; }
            // остальные ~18% — прежняя палитра + plaster
        }
        if (!spec.RoofTagged && spec.Shape is
                BuildingSpec.RoofShape.Gable or BuildingSpec.RoofShape.Hip
                or BuildingSpec.RoofShape.HalfHipped
                or BuildingSpec.RoofShape.Gambrel
                or BuildingSpec.RoofShape.Mansard
                or BuildingSpec.RoofShape.Saltbox)
        {
            float h2 = Hash01((long)center.X * 19349663 +
                              (long)center.Z * 83492791, 43);
            if (h2 < 0.38f)
            { spec.RoofMatKey = "slate"; spec.RoofColor = VernRoofTint; }
            else if (h2 < 0.56f)
            { spec.RoofMatKey = "proflist"; spec.RoofColor = VernRoofTint; }
            else if (h2 < 0.66f)
            { spec.RoofMatKey = "falz"; spec.RoofColor = VernRoofTint; }
            // остальные — прежняя черепица с tint палитры
        }
    }

    /// <summary>Труба + вент-блоки на плоской крыше (детерминированно
    /// по координатам центра — сцена воспроизводима).</summary>
    private static void AddRoofProps(Acc acc, P2 center, float topY)
    {
        int seed = ((int)(center.X * 73856093.0) ^ (int)(center.Z * 19349663.0)) &
                   0x7fffffff;
        var rnd = new System.Random(seed);
        float r1 = (float)rnd.NextDouble() * 8 - 4;
        float r2 = (float)rnd.NextDouble() * 8 - 4;
        acc.SetMaterial("buildingwall/concrete");
        AddBoxY(acc, (float)center.X + r1, (float)center.Z + r2,
            0.65f, 0.65f, topY, topY + 1.7f, new Color(0.58f, 0.57f, 0.55f));
        acc.SetMaterial("buildingwall/metal");
        for (int v = 0; v < 2; v++)
        {
            float vx = (float)center.X + (float)rnd.NextDouble() * 14 - 7;
            float vz = (float)center.Z + (float)rnd.NextDouble() * 14 - 7;
            AddBoxY(acc, vx, vz, 0.5f, 0.4f, topY, topY + 0.55f,
                new Color(0.55f, 0.56f, 0.58f));
        }
    }

    /// <summary>Вертикальный параллелепипед: 4 стороны + крышка.</summary>
    private static void AddBoxY(Acc acc, float cx, float cz,
        float w, float d, float y0, float y1, Color c)
    {
        float hx = w / 2, hz = d / 2;
        var p00 = new Vector3(cx - hx, y0, cz - hz);
        var p10 = new Vector3(cx + hx, y0, cz - hz);
        var p11 = new Vector3(cx + hx, y0, cz + hz);
        var p01 = new Vector3(cx - hx, y0, cz + hz);
        var t00 = new Vector3(cx - hx, y1, cz - hz);
        var t10 = new Vector3(cx + hx, y1, cz - hz);
        var t11 = new Vector3(cx + hx, y1, cz + hz);
        var t01 = new Vector3(cx - hx, y1, cz + hz);
        AddVQuad(acc, p00, p10, t10, t00, Vector3.Back, c);
        AddVQuad(acc, p11, p01, t01, t11, Vector3.Forward, c);
        AddVQuad(acc, p10, p11, t11, t10, Vector3.Right, c);
        AddVQuad(acc, p01, p00, t00, t01, Vector3.Left, c);
        acc.TriUpN(t00, t10, t11, c);
        acc.TriUpN(t00, t11, t01, c);
    }

    // ------------------------------------------------------------------
    // Кровли roof:shape (v0.7): gable/hip/pyramid/skillion/dome
    // ------------------------------------------------------------------

    /// <summary>Выпуклый ли четырёхугольник (в мировых координатах):
    /// все четыре поворота одного знака. Невыпуклые/вырожденные не получают
    /// шатровых крыш — конёк/вершина вышли бы за контур.</summary>
    /// <summary>Выпуклый ли N-угольник (все повороты одного знака).</summary>
    private static bool IsConvexPoly(List<P2> pts)
    {
        int pos = 0, neg = 0, n = pts.Count;
        for (int i = 0; i < n; i++)
        {
            P2 a = pts[i], b = pts[(i + 1) % n], c = pts[(i + 2) % n];
            double cr = (b.X - a.X) * (c.Z - a.Z) - (b.Z - a.Z) * (c.X - a.X);
            if (cr > 1e-9) pos++;
            else if (cr < -1e-9) neg++;
        }
        return neg == 0 || pos == 0;
    }

    private static bool IsConvexQuad(List<P2> pts)
    {
        int pos = 0, neg = 0;
        for (int i = 0; i < 4; i++)
        {
            P2 a = pts[i], b = pts[(i + 1) % 4], c = pts[(i + 2) % 4];
            double cr = (b.X - a.X) * (c.Z - a.Z) - (b.Z - a.Z) * (c.X - a.X);
            if (cr > 1e-9) pos++;
            else if (cr < -1e-9) neg++;
        }
        return pos == 4 || neg == 4;
    }

    private static double Len(int i, int j, List<P2> pts)
    {
        double dx = pts[i].X - pts[j].X, dz = pts[i].Z - pts[j].Z;
        return Math.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>Азимут вектора (dx, dz), °: 0 = север (−Z), 90 = восток (+X),
    /// по часовой. Мировые координаты: X — восток, Z — юг.</summary>
    private static double Azimuth(double dx, double dz) =>
        (Math.Atan2(dx, -dz) * 180.0 / Math.PI + 360.0) % 360.0;

    private static double AzDiff(double a, double b)
    {
        double d = Math.Abs(a - b) % 360.0;
        return d > 180.0 ? 360.0 - d : d;
    }

    /// <summary>Выбор оси конька для 4-угольника: индекс стороны, через
    /// середины которой проходит конёк (0 → стороны 01/23, 1 → стороны 12/30).
    /// Учтены roof:orientation (along/across) и roof:direction (азимут конька).
    /// Без тегов — вдоль более длинной оси (как у реальных домов).</summary>
    private static int PickRidgeSide(List<P2> pts, BuildingSpec.Spec spec)
    {
        bool ridge01 = Len(0, 1, pts) + Len(2, 3, pts) <= Len(1, 2, pts) + Len(3, 0, pts);
        if (spec.RoofOrientation == 2) ridge01 = !ridge01; // across — поперёк

        double dAz = spec.RoofDirection ?? double.NaN;
        if (!double.IsNaN(dAz))
        {
            // Конёк, чей азимут ближе к roof:direction (оси перпендикулярны,
            // поэтому достаточно сравнения с 45°).
            Vector2 mA, mB;
            if (ridge01) { mA = Mid(0, 1, pts); mB = Mid(2, 3, pts); }
            else { mA = Mid(1, 2, pts); mB = Mid(3, 0, pts); }
            double azRidge = Azimuth(mB.X - mA.X, mB.Y - mA.Y);
            if (AzDiff(azRidge, dAz) > 45.0) ridge01 = !ridge01;
        }
        return ridge01 ? 0 : 1;
    }

    private static Vector2 V2Lerp(Vector2 a, Vector2 b, float t) => a + (b - a) * t;

    private static Vector2 Mid(int i, int j, List<P2> pts) => new(
        (float)((pts[i].X + pts[j].X) / 2), (float)((pts[i].Z + pts[j].Z) / 2));

    /// <summary>Ф16.3: промышленная пилообразная крыша (roof:shape=sawtooth, 3 зубца).</summary>
    private static void BuildSawtoothRoof(List<P2> pts, float topY,
        BuildingSpec.Spec spec, Color roofCol, Color wallCol, Acc acc)
    {
        int side = PickRidgeSide(pts, spec);
        // Ось зубцов поперёк выбранного конька
        Vector3 P(int i) => new((float)pts[i].X, topY, (float)pts[i].Z);
        Vector3 a0 = side == 0 ? P(0) : P(1), b0 = side == 0 ? P(1) : P(2);
        Vector3 a1 = side == 0 ? P(3) : P(0), b1 = side == 0 ? P(2) : P(3);
        float span = (a0 - b0).Length() * 0.5f;
        float roofH = BuildingSpec.ResolveRoofHeight(spec,
            BuildingSpec.RoofShape.Sawtooth, spec.Height, span, (float)(Math.Abs(PolyMath.Shoelace(pts)) * 0.5));
        const int bays = 3;
        for (int b = 0; b < bays; b++)
        {
            float t0 = (float)b / bays, t1 = (float)(b + 1) / bays;
            float tPeak = t0 + (t1 - t0) * 0.85f;
            Vector3 l0 = a0.Lerp(b0, t0), r0 = a1.Lerp(b1, t0);
            Vector3 lP = a0.Lerp(b0, tPeak) + new Vector3(0, roofH, 0);
            Vector3 rP = a1.Lerp(b1, tPeak) + new Vector3(0, roofH, 0);
            Vector3 l1 = a0.Lerp(b0, t1), r1 = a1.Lerp(b1, t1);
            // Пологий скат и крутой торец зубца
            acc.TriUpN(l0, r0, rP, roofCol);
            acc.TriUpN(l0, rP, lP, roofCol);
            acc.TriUpN(lP, rP, r1, wallCol);
            acc.TriUpN(lP, r1, l1, wallCol);
            AddWallTri(l0, l1, lP, wallCol, acc);
            AddWallTri(r0, r1, rP, wallCol, acc);
        }
    }

    /// <summary>Ф16.3: V-образная крыша-«бабочка» (roof:shape=butterfly).</summary>
    private static void BuildButterflyRoof(List<P2> pts, float topY,
        BuildingSpec.Spec spec, Color roofCol, Color wallCol, Acc acc)
    {
        int side = PickRidgeSide(pts, spec);
        Vector2 mA = side == 0 ? Mid(0, 1, pts) : Mid(1, 2, pts);
        Vector2 mB = side == 0 ? Mid(2, 3, pts) : Mid(3, 0, pts);
        float halfSpan = (float)((side == 0 ? Len(0, 1, pts) : Len(1, 2, pts)) * 0.5);
        float roofH = BuildingSpec.ResolveRoofHeight(spec,
            BuildingSpec.RoofShape.Butterfly, spec.Height, halfSpan, (float)(Math.Abs(PolyMath.Shoelace(pts)) * 0.5));
        float valleyY = topY + 0.08f;
        float outerY = topY + roofH;

        Vector3 P(int i, float y) => new((float)pts[i].X, y, (float)pts[i].Z);
        Vector3 V(Vector2 m) => new(m.X, valleyY, m.Y);
        Vector3 VA = V(mA), VB = V(mB);

        if (side == 0)
        {
            acc.TriUpN(P(0, outerY), P(3, outerY), VB, roofCol);
            acc.TriUpN(P(0, outerY), VB, VA, roofCol);
            acc.TriUpN(VA, VB, P(2, outerY), roofCol);
            acc.TriUpN(VA, P(2, outerY), P(1, outerY), roofCol);
            AddWallTri(P(0, topY), P(0, outerY), VA, wallCol, acc);
            AddWallTri(P(1, topY), P(1, outerY), VA, wallCol, acc);
            AddWallTri(P(2, topY), P(2, outerY), VB, wallCol, acc);
            AddWallTri(P(3, topY), P(3, outerY), VB, wallCol, acc);
            AddWallTri(P(1, topY), P(2, topY), P(2, outerY), wallCol, acc);
            AddWallTri(P(1, topY), P(2, outerY), P(1, outerY), wallCol, acc);
            AddWallTri(P(3, topY), P(0, topY), P(0, outerY), wallCol, acc);
            AddWallTri(P(3, topY), P(0, outerY), P(3, outerY), wallCol, acc);
        }
        else
        {
            acc.TriUpN(P(1, outerY), P(0, outerY), VB, roofCol);
            acc.TriUpN(P(1, outerY), VB, VA, roofCol);
            acc.TriUpN(VA, VB, P(3, outerY), roofCol);
            acc.TriUpN(VA, P(3, outerY), P(2, outerY), roofCol);
            AddWallTri(P(1, topY), P(1, outerY), VA, wallCol, acc);
            AddWallTri(P(2, topY), P(2, outerY), VA, wallCol, acc);
            AddWallTri(P(3, topY), P(3, outerY), VB, wallCol, acc);
            AddWallTri(P(0, topY), P(0, outerY), VB, wallCol, acc);
            AddWallTri(P(0, topY), P(1, topY), P(1, outerY), wallCol, acc);
            AddWallTri(P(0, topY), P(1, outerY), P(0, outerY), wallCol, acc);
            AddWallTri(P(2, topY), P(3, topY), P(3, outerY), wallCol, acc);
            AddWallTri(P(2, topY), P(3, outerY), P(2, outerY), wallCol, acc);
        }
    }

    /// <summary>Двускатная крыша (gabled): конёк между серединами выбранной
    /// пары сторон; фронтоны — вертикальные треугольники-стенки.</summary>
    private static void BuildGableRoof(List<P2> pts, float topY,
        BuildingSpec.Spec spec, Color roofCol, Color wallCol, Acc acc)
    {
        int side = PickRidgeSide(pts, spec);
        Vector2 mA, mB;
        if (side == 0) { mA = Mid(0, 1, pts); mB = Mid(2, 3, pts); }
        else { mA = Mid(1, 2, pts); mB = Mid(3, 0, pts); }

        // Полупролёт ската — от края до конька (для roof:angle).
        float halfSpan = side == 0
            ? (float)(Len(0, 1, pts) / 2) : (float)(Len(1, 2, pts) / 2);
        float gableH = BuildingSpec.ResolveRoofHeight(spec,
            BuildingSpec.RoofShape.Gable, spec.Height, halfSpan, (float)(Math.Abs(PolyMath.Shoelace(pts)) * 0.5));
        float ridgeY = topY + gableH;

        Vector3 P(int i) => new((float)pts[i].X, topY, (float)pts[i].Z);
        Vector3 R(int i) => new((float)((i == 0 ? mA : mB).X), ridgeY,
            (float)((i == 0 ? mA : mB).Y));

        if (side == 0)
        {
            // Конёк над сторонами 01/23: скаты над 12 и 30. Разбиение
            // квадов скатов одной диагональю: скат 12 — (P1,P2,R0)+(P2,R0,R1),
            // скат 30 — (P3,P0,R1)+(P0,R1,R0). Смешанные диагонали давали
            // дыры у концов конька и Z-файт (баг v0.19.0, скрин пользователя).
            acc.TriUpN(P(1), P(2), R(0), roofCol);
            acc.TriUpN(P(2), R(0), R(1), roofCol);
            acc.TriUpN(P(3), P(0), R(1), roofCol);
            acc.TriUpN(P(0), R(1), R(0), roofCol);
            AddWallTri(P(0), P(1), R(0), wallCol, acc);
            AddWallTri(P(2), P(3), R(1), wallCol, acc);
        }
        else
        {
            acc.TriUpN(P(0), P(1), R(0), roofCol);
            acc.TriUpN(P(0), R(0), R(1), roofCol);
            acc.TriUpN(P(2), P(3), R(1), roofCol);
            acc.TriUpN(P(2), R(1), R(0), roofCol);
            AddWallTri(P(1), P(2), R(0), wallCol, acc);
            AddWallTri(P(3), P(0), R(1), wallCol, acc);
        }
    }

    /// <summary>Вальмовая крыша (hipped): конёк укорочен на полширины
    /// торца, четыре ската — 2 трапеции + 2 треугольника, без фронтонов.</summary>
    private static void BuildHipRoof(List<P2> pts, float topY,
        BuildingSpec.Spec spec, Color roofCol, Acc acc)
    {
        int side = PickRidgeSide(pts, spec);
        Vector2 mA, mB;
        float endLen; // длина торца (полуширина для угла)
        if (side == 0)
        {
            mA = Mid(0, 1, pts); mB = Mid(2, 3, pts);
            endLen = (float)(Math.Min(Len(0, 1, pts), Len(2, 3, pts)) / 2);
        }
        else
        {
            mA = Mid(1, 2, pts); mB = Mid(3, 0, pts);
            endLen = (float)(Math.Min(Len(1, 2, pts), Len(3, 0, pts)) / 2);
        }

        float ridgeLen = (mB - mA).Length();
        float u = Math.Min(endLen, ridgeLen / 2 - 0.01f);
        float hipH = BuildingSpec.ResolveRoofHeight(spec,
            BuildingSpec.RoofShape.Hip, spec.Height, u);
        float ridgeY = topY + hipH;
        var dir = ridgeLen > 1e-6f ? (mB - mA) / ridgeLen : Vector2.Right;
        var R1 = mA + dir * u;
        var R2 = mB - dir * u;

        Vector3 P(int i) => new((float)pts[i].X, topY, (float)pts[i].Z);
        Vector3 R(Vector2 r) => new(r.X, ridgeY, r.Y);

        if (side == 0)
        {
            // Торцы: (01 → R1), (23 → R2); трапеции над 12 и 30.
            acc.TriUpN(P(0), P(1), R(R1), roofCol);
            acc.TriUpN(P(2), P(3), R(R2), roofCol);
            acc.TriUpN(P(1), P(2), R(R2), roofCol);
            acc.TriUpN(P(1), R(R2), R(R1), roofCol);
            acc.TriUpN(P(3), P(0), R(R1), roofCol);
            acc.TriUpN(P(3), R(R1), R(R2), roofCol);
        }
        else
        {
            acc.TriUpN(P(1), P(2), R(R1), roofCol);
            acc.TriUpN(P(3), P(0), R(R2), roofCol);
            acc.TriUpN(P(0), P(1), R(R1), roofCol);
            acc.TriUpN(P(0), R(R1), R(R2), roofCol);
            acc.TriUpN(P(2), P(3), R(R2), roofCol);
            acc.TriUpN(P(2), R(R2), R(R1), roofCol);
        }
    }

    /// <summary>Пирамидальная крыша: вершина над центром, 4 скатных
    /// треугольника по сторонам кольца.</summary>
    private static void BuildPyramidRoof(List<P2> pts, float topY,
        BuildingSpec.Spec spec, Color roofCol, Acc acc)
    {
        double cx = 0, cz = 0;
        foreach (var p in pts) { cx += p.X; cz += p.Z; }
        cx /= pts.Count; cz /= pts.Count;

        // Полупролёт — среднее расстояние от центра до середин сторон.
        double span = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            var m = Mid(i, (i + 1) % pts.Count, pts);
            double dx = m.X - cx, dz = m.Y - cz;
            span += Math.Sqrt(dx * dx + dz * dz);
        }
        span /= pts.Count;

        float pyrH = BuildingSpec.ResolveRoofHeight(spec,
            BuildingSpec.RoofShape.Pyramid, spec.Height, (float)span);
        var apex = new Vector3((float)cx, topY + pyrH, (float)cz);

        for (int i = 0; i < pts.Count; i++)
        {
            var a = new Vector3((float)pts[i].X, topY, (float)pts[i].Z);
            var b = new Vector3((float)pts[(i + 1) % pts.Count].X, topY,
                (float)pts[(i + 1) % pts.Count].Z);
            acc.TriUpN(a, b, apex, roofCol);
        }
    }

    /// <summary>Ф14.2: конусная крыша (roof:shape=cone — башни Кремля).</summary>
    private static void BuildConeRoof(List<P2> pts, float topY,
        BuildingSpec.Spec spec, Color roofCol, Acc acc)
    {
        double cx = 0, cz = 0;
        foreach (var p in pts) { cx += p.X; cz += p.Z; }
        cx /= pts.Count; cz /= pts.Count;

        double span = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            double dx = pts[i].X - cx, dz = pts[i].Z - cz;
            span += Math.Sqrt(dx * dx + dz * dz);
        }
        span /= pts.Count;

        float coneH = BuildingSpec.ResolveRoofHeight(spec,
            BuildingSpec.RoofShape.Pyramid, spec.Height, (float)span);
        var apex = new Vector3((float)cx, topY + coneH, (float)cz);

        int n = pts.Count;
        if (n < 12)
        {
            const int segs = 16;
            float r = (float)span;
            for (int i = 0; i < segs; i++)
            {
                float a0 = MathF.Tau * i / segs;
                float a1 = MathF.Tau * (i + 1) / segs;
                var p0 = new Vector3((float)cx + MathF.Cos(a0) * r, topY, (float)cz + MathF.Sin(a0) * r);
                var p1 = new Vector3((float)cx + MathF.Cos(a1) * r, topY, (float)cz + MathF.Sin(a1) * r);
                acc.TriUpN(p0, p1, apex, roofCol);
            }
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                var a = new Vector3((float)pts[i].X, topY, (float)pts[i].Z);
                var b = new Vector3((float)pts[(i + 1) % n].X, topY, (float)pts[(i + 1) % n].Z);
                acc.TriUpN(a, b, apex, roofCol);
            }
        }
    }

    /// <summary>Односкатная крыша (skillion): наклонная плоскость — одна
    /// сторона поднята; под боковыми кромками — «фонарные» треугольники.
    /// Низкая сторона определяется roof:direction (азимут ската вниз) или
    /// roof:orientation (along/across).</summary>
    private static void BuildSkillionRoof(List<P2> pts, float topY,
        BuildingSpec.Spec spec, Color roofCol, Color wallCol, Acc acc)
    {
        // Индекс высокой кромки (0 = 01, 1 = 12, 2 = 23, 3 = 30).
        int highEdge;
        if (spec.RoofDirection != null)
        {
            // Сторона с наружным азимутом, ближайшим к roof:direction, — низкая.
            double dAz = spec.RoofDirection.Value;
            var c = new Vector2(
                (float)pts.Average(p => p.X), (float)pts.Average(p => p.Z));
            double AzEdge(int i, int j)
            {
                double ex = pts[j].X - pts[i].X, ez = pts[j].Z - pts[i].Z;
                double nX = ez, nZ = -ex; // нормаль ребра (справа от обхода)
                var mid = Mid(i, j, pts);
                if ((mid.X - c.X) * nX + (mid.Y - c.Y) * nZ < 0) { nX = -nX; nZ = -nZ; }
                return Azimuth(nX, nZ);
            }
            double[] az =
            {
                AzEdge(0, 1), AzEdge(1, 2), AzEdge(2, 3), AzEdge(3, 0),
            };
            int low = 0;
            for (int i = 1; i < 4; i++)
                if (AzDiff(az[i], dAz) < AzDiff(az[low], dAz)) low = i;
            highEdge = (low + 2) % 4;
        }
        else
        {
            // along — высокая линия вдоль длинной пары сторон, across — короткой.
            bool longPair =
                Len(0, 1, pts) + Len(2, 3, pts) >= Len(1, 2, pts) + Len(3, 0, pts);
            if (spec.RoofOrientation == 2) longPair = !longPair;
            highEdge = longPair ? 0 : 1;
        }

        int lowEdge = (highEdge + 2) % 4;
        // Полупролёт ската — половина кромки, поперечной склону.
        float span = (float)(Len(lowEdge, (lowEdge + 1) % 4, pts) / 2);
        float skH = BuildingSpec.ResolveRoofHeight(spec,
            BuildingSpec.RoofShape.Skillion, spec.Height, span);
        float hiY = topY + skH;

        Vector3 P(int i) => new((float)pts[i].X, topY, (float)pts[i].Z);
        Vector3 H(int i) => new((float)pts[i].X, hiY, (float)pts[i].Z);

        int L = lowEdge, L1 = (L + 1) % 4, L2 = (L + 2) % 4, L3 = (L + 3) % 4;
        // Наклонная плоскость: низкая кромка L..L1, высокая L2..L3.
        acc.TriUpN(P(L), P(L1), H(L2), roofCol);
        acc.TriUpN(P(L), H(L2), H(L3), roofCol);
        // Фонарные треугольники под боковыми кромками (стена ниже скатной грани).
        AddWallTri(P(L1), P(L2), H(L2), wallCol, acc);
        AddWallTri(P(L3), P(L), H(L3), wallCol, acc);
    }

    /// <summary>
    /// Купол: гладкая полусфера, «натянутая» на контур основания (любой
    /// выпуклый N-угольник). Периметр пересемплируется в 16 базовых точек,
    /// кольца сжимаются к центру по cos(θ) и поднимаются по sin(θ) —
    /// прежняя 8-гранная схема с «талией» морщинила вытянутые основания.
    /// </summary>
    private static void BuildDomeRoof(List<P2> pts, float topY,
        BuildingSpec.Spec spec, Color roofCol, Acc acc)
    {
        double cx = 0, cz = 0;
        foreach (var p in pts) { cx += p.X; cz += p.Z; }
        cx /= pts.Count; cz /= pts.Count;

        double rad = 0;
        foreach (var p in pts)
        {
            double dx = p.X - cx, dz = p.Z - cz;
            rad += Math.Sqrt(dx * dx + dz * dz);
        }
        rad /= pts.Count;

        float domeH = BuildingSpec.ResolveRoofHeight(spec,
            BuildingSpec.RoofShape.Dome, spec.Height, (float)rad);
        var c2 = new Vector2((float)cx, (float)cz);

        // Равномерное пересемплирование контура: 16 точек по периметру.
        const int Base = 16;
        int n = pts.Count;
        double[] cum = new double[n + 1];
        for (int i = 0; i < n; i++)
            cum[i + 1] = cum[i] + Len(i, (i + 1) % n, pts);
        double perim = cum[n];
        if (perim < 1e-6) return;

        var ring = new List<(Vector2 p, double d)>(Base + n);
        int seg = 0;
        for (int k = 0; k < Base; k++)
        {
            double target = k / (double)Base * perim;
            while (seg < n - 1 && cum[seg + 1] < target) seg++;
            double segLen = cum[seg + 1] - cum[seg];
            double t = segLen > 1e-9 ? (target - cum[seg]) / segLen : 0;
            var a = new Vector2((float)pts[seg].X, (float)pts[seg].Z);
            var b = new Vector2((float)pts[(seg + 1) % n].X,
                (float)pts[(seg + 1) % n].Z);
            ring.Add((a + (b - a) * (float)t, target));
        }
        // Углы исходного контура обязаны попасть в кольцо: сегмент между
        // точками на смежных рёбрах срезает угол — у основания остаются
        // щели (видны на прямоугольных основаниях).
        for (int i = 0; i < n; i++)
            ring.Add((new Vector2((float)pts[i].X, (float)pts[i].Z), cum[i]));
        ring.Sort((u, v) => u.d.CompareTo(v.d));
        var ringPts = ring.Select(e => e.p).ToArray();
        int ringN = ringPts.Length;

        // Кольца полусферы: θ от 0 (база на контуре) до π/2 (вершина).
        const int Rings = 5;
        var prev = new Vector3[ringN];
        for (int i = 0; i < ringN; i++)
            prev[i] = new Vector3(ringPts[i].X, topY, ringPts[i].Y);
        for (int j = 1; j <= Rings; j++)
        {
            double th = Math.PI / 2.0 * j / Rings;
            float scale = (float)Math.Cos(th);
            float y = topY + domeH * (float)Math.Sin(th);
            var cur = new Vector3[ringN];
            for (int i = 0; i < ringN; i++)
            {
                var p2 = c2 + (ringPts[i] - c2) * scale;
                cur[i] = new Vector3(p2.X, y, p2.Y);
            }
            for (int i = 0; i < ringN; i++)
            {
                int i2 = (i + 1) % ringN;
                if (j < Rings)
                {
                    acc.TriUpN(prev[i], prev[i2], cur[i], roofCol);
                    acc.TriUpN(prev[i2], cur[i2], cur[i], roofCol);
                }
                else
                {
                    // Верхнее кольцо сходится к вершине купола.
                    var apex = new Vector3(c2.X, topY + domeH, c2.Y);
                    acc.TriUpN(prev[i], prev[i2], apex, roofCol);
                }
            }
            prev = cur;
        }
    }

    /// <summary>Полувальмовая крыша (half-hipped): конёк укорочен малым
    /// вальмом (u = 0.3·торца); над каждым торцом — скат до конца конька
    /// и два «ушка» к вершине фронтона.</summary>
    private static void BuildHalfHippedRoof(List<P2> pts, float topY,
        BuildingSpec.Spec spec, Color roofCol, Color wallCol, Acc acc)
    {
        int side = PickRidgeSide(pts, spec);
        Vector2 mA, mB;
        float endLen;
        if (side == 0)
        {
            mA = Mid(0, 1, pts); mB = Mid(2, 3, pts);
            endLen = (float)(Math.Min(Len(0, 1, pts), Len(2, 3, pts)) / 2);
        }
        else
        {
            mA = Mid(1, 2, pts); mB = Mid(3, 0, pts);
            endLen = (float)(Math.Min(Len(1, 2, pts), Len(3, 0, pts)) / 2);
        }
        float ridgeLen = (mB - mA).Length();
        float u = Math.Min(endLen * 0.55f, ridgeLen / 2 - 0.01f);
        float h = BuildingSpec.ResolveRoofHeight(spec,
            BuildingSpec.RoofShape.HalfHipped, spec.Height, endLen);
        float ridgeY = topY + h;
        const float wallFrac = 0.45f;
        float hipEaveY = topY + h * wallFrac;
        var dir = ridgeLen > 1e-6f ? (mB - mA) / ridgeLen : Vector2.Right;
        var R1 = mA + dir * u;
        var R2 = mB - dir * u;

        Vector3 P(int i) => new((float)pts[i].X, topY, (float)pts[i].Z);
        Vector3 R(Vector2 r) => new(r.X, ridgeY, r.Y);
        Vector3 HipCorner(int i, Vector2 m) => new(
            (float)(pts[i].X + (m.X - pts[i].X) * wallFrac), hipEaveY,
            (float)(pts[i].Z + (m.Y - pts[i].Z) * wallFrac));

        // Классический OSM half-hipped: нижние 45% торца — вертикальная трапеция стены,
        // верхние 55% — малый вальмовый треугольник к укороченному коньку.
        if (side == 0)
        {
            var h0 = HipCorner(0, mA); var h1 = HipCorner(1, mA);
            var h2 = HipCorner(2, mB); var h3 = HipCorner(3, mB);
            acc.TriUpN(P(1), P(2), R(R2), roofCol);
            acc.TriUpN(P(1), R(R2), R(R1), roofCol);
            acc.TriUpN(P(1), R(R1), h1, roofCol);
            acc.TriUpN(P(2), h2, R(R2), roofCol);
            acc.TriUpN(P(3), P(0), R(R1), roofCol);
            acc.TriUpN(P(3), R(R1), R(R2), roofCol);
            acc.TriUpN(P(3), R(R2), h3, roofCol);
            acc.TriUpN(P(0), h0, R(R1), roofCol);
            acc.TriUpN(h0, h1, R(R1), roofCol);
            acc.TriUpN(h2, h3, R(R2), roofCol);
            AddWallTri(P(0), P(1), h1, wallCol, acc);
            AddWallTri(P(0), h1, h0, wallCol, acc);
            AddWallTri(P(2), P(3), h3, wallCol, acc);
            AddWallTri(P(2), h3, h2, wallCol, acc);
        }
        else
        {
            var h1 = HipCorner(1, mA); var h2 = HipCorner(2, mA);
            var h3 = HipCorner(3, mB); var h0 = HipCorner(0, mB);
            acc.TriUpN(P(0), P(1), R(R1), roofCol);
            acc.TriUpN(P(0), R(R1), R(R2), roofCol);
            acc.TriUpN(P(0), R(R2), h0, roofCol);
            acc.TriUpN(P(1), h1, R(R1), roofCol);
            acc.TriUpN(P(2), P(3), R(R2), roofCol);
            acc.TriUpN(P(2), R(R2), R(R1), roofCol);
            acc.TriUpN(P(2), R(R1), h2, roofCol);
            acc.TriUpN(P(3), h3, R(R2), roofCol);
            acc.TriUpN(h1, h2, R(R1), roofCol);
            acc.TriUpN(h3, h0, R(R2), roofCol);
            AddWallTri(P(1), P(2), h2, wallCol, acc);
            AddWallTri(P(1), h2, h1, wallCol, acc);
            AddWallTri(P(3), P(0), h0, wallCol, acc);
            AddWallTri(P(3), h0, h3, wallCol, acc);
        }
    }

    /// <summary>Гамбрел (амбарная): скаты с двумя углами — перегиб на 45%
    /// от карниза к коньку на высоте 50% крыши; фронтон-«стена» ниже
    /// перегиба, над ним виден торец верхнего ската.</summary>
    private static void BuildGambrelRoof(List<P2> pts, float topY,
        BuildingSpec.Spec spec, Color roofCol, Color wallCol, Acc acc)
    {
        int side = PickRidgeSide(pts, spec);
        Vector2 mA, mB;
        if (side == 0) { mA = Mid(0, 1, pts); mB = Mid(2, 3, pts); }
        else { mA = Mid(1, 2, pts); mB = Mid(3, 0, pts); }
        float halfSpan = side == 0
            ? (float)(Len(0, 1, pts) / 2) : (float)(Len(1, 2, pts) / 2);
        float gH = BuildingSpec.ResolveRoofHeight(spec,
            BuildingSpec.RoofShape.Gambrel, spec.Height, halfSpan);
        float ridgeY = topY + gH;
        float bendY = topY + gH * 0.5f;

        Vector3 P(int i) => new((float)pts[i].X, topY, (float)pts[i].Z);
        Vector3 Q(Vector2 p) => new(p.X, bendY, p.Y);
        Vector3 R(int i) => new((i == 0 ? mA : mB).X, ridgeY,
            (i == 0 ? mA : mB).Y);
        Vector2 L(Vector2 a, Vector2 b, float t) => a + (b - a) * t;

        // перегибы: 45% от карниза к концу конька на СМЕЖНОМ ребре
        // (side=0: mA на ребре 01 — для P0/P1, mB на 23 — для P2/P3;
        // side=1: mA на 12 — для P1/P2, mB на 30 — для P3/P0). Прежние
        // фиксированные пары у side=1 ломали квад ската (дыры-клинья).
        var n0 = side == 0 ? mA : mB;
        var n2 = side == 0 ? mB : mA;
        var G1 = L(new((float)pts[1].X, (float)pts[1].Z), mA, 0.45f);
        var G2 = L(new((float)pts[2].X, (float)pts[2].Z), n2, 0.45f);
        var G3 = L(new((float)pts[3].X, (float)pts[3].Z), mB, 0.45f);
        var G0 = L(new((float)pts[0].X, (float)pts[0].Z), n0, 0.45f);

        if (side == 0)
        {
            // скаты над 12: карниз P1-P2 → перегибы → конёк mA-mB.
            acc.TriUpN(P(1), P(2), Q(G2), roofCol);
            acc.TriUpN(P(1), Q(G2), Q(G1), roofCol);
            acc.TriUpN(Q(G1), Q(G2), R(1), roofCol);
            acc.TriUpN(Q(G1), R(1), R(0), roofCol);
            // скаты над 30.
            acc.TriUpN(P(3), P(0), Q(G0), roofCol);
            acc.TriUpN(P(3), Q(G0), Q(G3), roofCol);
            acc.TriUpN(Q(G3), Q(G0), R(0), roofCol);
            acc.TriUpN(Q(G3), R(0), R(1), roofCol);
            // торцы: крутая часть — стенка, пологая — торец ската.
            acc.TriUpN(P(0), P(1), Q(G1), wallCol);
            acc.TriUpN(P(0), Q(G1), Q(G0), wallCol);
            acc.TriUpN(Q(G0), R(0), Q(G1), roofCol);
            acc.TriUpN(P(2), P(3), Q(G3), wallCol);
            acc.TriUpN(P(2), Q(G3), Q(G2), wallCol);
            acc.TriUpN(Q(G2), R(1), Q(G3), roofCol);
        }
        else
        {
            // Квады скатов — одной диагональю (как в side=0): иначе клинья.
            acc.TriUpN(P(0), P(1), Q(G0), roofCol);
            acc.TriUpN(P(1), Q(G1), Q(G0), roofCol);
            acc.TriUpN(Q(G1), Q(G0), R(0), roofCol);
            acc.TriUpN(Q(G0), R(0), R(1), roofCol);
            acc.TriUpN(P(2), P(3), Q(G3), roofCol);
            acc.TriUpN(P(2), Q(G3), Q(G2), roofCol);
            acc.TriUpN(Q(G2), Q(G3), R(1), roofCol);
            acc.TriUpN(Q(G2), R(1), R(0), roofCol);
            acc.TriUpN(P(1), P(2), Q(G2), wallCol);
            acc.TriUpN(P(1), Q(G2), Q(G1), wallCol);
            acc.TriUpN(Q(G1), R(0), Q(G2), roofCol);
            acc.TriUpN(P(3), P(0), Q(G0), wallCol);
            acc.TriUpN(P(3), Q(G0), Q(G3), wallCol);
            acc.TriUpN(Q(G3), R(1), Q(G0), roofCol);
        }
    }

    /// <summary>Мансардная крыша: нижний крутой ярус с уступом-полкой
    /// (35% от карниза, 40% высоты) и пологий верх до укороченного конька.</summary>
    private static void BuildMansardRoof(List<P2> pts, float topY,
        BuildingSpec.Spec spec, Color roofCol, Acc acc)
    {
        float endLen = (float)(Math.Min(Len(0, 1, pts), Len(1, 2, pts)) * 0.5);
        float h = BuildingSpec.ResolveRoofHeight(spec,
            BuildingSpec.RoofShape.Mansard, spec.Height, endLen);
        float deckY = topY + h;

        double cx = 0, cz = 0;
        for (int i = 0; i < 4; i++) { cx += pts[i].X; cz += pts[i].Z; }
        cx *= 0.25; cz *= 0.25;

        // Классическая мансарда OSM Wiki: 4 крутых ската от карниза к
        // вложенному контуру (сдвиг 28% к центру) + плоская верхняя площадка.
        const float inset = 0.28f;
        Vector3 P(int i) => new((float)pts[i].X, topY, (float)pts[i].Z);
        Vector3 S(int i) => new(
            (float)(pts[i].X + (cx - pts[i].X) * inset),
            deckY,
            (float)(pts[i].Z + (cz - pts[i].Z) * inset));

        for (int i = 0; i < 4; i++)
        {
            int j = (i + 1) & 3;
            acc.TriUpN(P(i), P(j), S(j), roofCol);
            acc.TriUpN(P(i), S(j), S(i), roofCol);
        }
        acc.TriUpN(S(0), S(1), S(2), roofCol);
        acc.TriUpN(S(0), S(2), S(3), roofCol);
    }

    /// <summary>Круглая крыша (round): полуцилиндр вдоль конька — ленты
    /// по дуге между карнизами, торцы закрыты веером.</summary>
    private static void BuildRoundRoof(List<P2> pts, float topY,
        BuildingSpec.Spec spec, Color roofCol, Acc acc)
    {
        int side = PickRidgeSide(pts, spec);
        float halfSpan = side == 0
            ? (float)(Len(0, 1, pts) / 2) : (float)(Len(1, 2, pts) / 2);
        float rH = BuildingSpec.ResolveRoofHeight(spec,
            BuildingSpec.RoofShape.Round, spec.Height, halfSpan);

        const int Seg = 6;   // сегментов дуги
        const int Bands = 4; // полос вдоль конька

        Vector2 C1(int s) => side == 0
            ? V2Lerp(new((float)pts[1].X, (float)pts[1].Z),
                new((float)pts[2].X, (float)pts[2].Z), s / (float)Bands)
            : V2Lerp(new((float)pts[0].X, (float)pts[0].Z),
                new((float)pts[1].X, (float)pts[1].Z), s / (float)Bands);
        Vector2 C2(int s) => side == 0
            ? V2Lerp(new((float)pts[0].X, (float)pts[0].Z),
                new((float)pts[3].X, (float)pts[3].Z), s / (float)Bands)
            : V2Lerp(new((float)pts[3].X, (float)pts[3].Z),
                new((float)pts[2].X, (float)pts[2].Z), s / (float)Bands);

        Vector3 D(int s, int t)
        {
            float ft = t / (float)Seg;
            var p = C1(s) + (C2(s) - C1(s)) * ft;
            float y = topY + rH * (float)Math.Sin(Math.PI * ft);
            return new Vector3(p.X, y, p.Y);
        }

        // ленты скатов.
        for (int s = 0; s < Bands; s++)
            for (int t = 0; t < Seg; t++)
            {
                acc.TriUpN(D(s, t), D(s, t + 1), D(s + 1, t + 1), roofCol);
                acc.TriUpN(D(s, t), D(s + 1, t + 1), D(s + 1, t), roofCol);
            }
        // торцы: веер от карниза.
        for (int t = 1; t < Seg; t++)
        {
            acc.TriUpN(D(0, 0), D(0, Seg), D(0, t), roofCol);
            acc.TriUpN(D(Bands, 0), D(Bands, Seg), D(Bands, t), roofCol);
        }
    }

    /// <summary>Луковичный купол (onion): три кольца с «талией» и
    /// заострённым шпилем над центром контура.</summary>
    /// <summary>Луковичный купол (onion): N-независимый — контур
    /// пересемплируется по периметру (как в BuildDomeRoof), профиль
    /// «талия → луковица → шпиль». v0.42.2: прежняя версия читала
    /// только pts[0..3], и на 9/17-угольных барабанах башен Лавры
    /// (551897948, 446687178…) давала перекошенные «паруса».</summary>
    private static void BuildOnionRoof(List<P2> pts, float topY,
        BuildingSpec.Spec spec, Color roofCol, Acc acc)
    {
        double cx = 0, cz = 0;
        foreach (var p in pts) { cx += p.X; cz += p.Z; }
        cx /= pts.Count; cz /= pts.Count;

        double rad = 0;
        foreach (var p in pts)
        {
            double dx = p.X - cx, dz = p.Z - cz;
            rad += Math.Sqrt(dx * dx + dz * dz);
        }
        rad /= pts.Count;

        float h = BuildingSpec.ResolveRoofHeight(spec,
            BuildingSpec.RoofShape.Onion, spec.Height, (float)rad);
        var c2 = new Vector2((float)cx, (float)cz);

        // Пересемплирование контура по периметру: базовые точки + все
        // исходные вершины (углы не срезаются — основание без щелей).
        int n = pts.Count;
        double[] cum = new double[n + 1];
        for (int i = 0; i < n; i++)
            cum[i + 1] = cum[i] + Len(i, (i + 1) % n, pts);
        double perim = cum[n];
        if (perim < 1e-6) return;
        const int Base = 20;
        var ring = new List<(Vector2 p, double d)>(Base + n);
        int seg = 0;
        for (int k = 0; k < Base; k++)
        {
            double target = k / (double)Base * perim;
            while (seg < n - 1 && cum[seg + 1] < target) seg++;
            double segLen = cum[seg + 1] - cum[seg];
            double t = segLen > 1e-9 ? (target - cum[seg]) / segLen : 0;
            var a = new Vector2((float)pts[seg].X, (float)pts[seg].Z);
            var b = new Vector2((float)pts[(seg + 1) % n].X,
                (float)pts[(seg + 1) % n].Z);
            ring.Add((a + (b - a) * (float)t, target));
        }
        for (int i = 0; i < n; i++)
            ring.Add((new Vector2((float)pts[i].X, (float)pts[i].Z), cum[i]));
        ring.Sort((u, v) => u.d.CompareTo(v.d));
        int ringN = ring.Count;

        // Профиль луковицы: (доля высоты, множитель радиуса). Перехват
        // («талия») на 40%, максимальный раздува на 72%, дальше сужение.
        (float t, float s)[] prof =
        {
            (0.18f, 0.86f), (0.40f, 0.72f),
            (0.72f, 0.98f), (0.90f, 0.62f), (0.97f, 0.30f),
        };
        var prev = new Vector3[ringN];
        for (int i = 0; i < ringN; i++)
            prev[i] = new Vector3(ring[i].p.X, topY, ring[i].p.Y);
        foreach (var (t, s) in prof)
        {
            var cur = new Vector3[ringN];
            for (int i = 0; i < ringN; i++)
            {
                var p = c2 + (ring[i].p - c2) * s;
                cur[i] = new Vector3(p.X, topY + h * t, p.Y);
            }
            for (int i = 0; i < ringN; i++)
            {
                int j = (i + 1) % ringN;
                acc.TriUpN(prev[i], prev[j], cur[i], roofCol);
                acc.TriUpN(prev[j], cur[j], cur[i], roofCol);
            }
            prev = cur;
        }
        // Шпиль над луковицей.
        var spike = new Vector3((float)cx, topY + h * 1.12f, (float)cz);
        for (int i = 0; i < ringN; i++)
        {
            int j = (i + 1) % ringN;
            acc.TriUpN(prev[i], prev[j], spike, roofCol);
        }
    }

    /// <summary>Saltbox: конёк смещён к одной стороне (25% ширины) —
    /// передний скат длинный и пологий, задний короткий и крутой;
    /// торцы — наклонные треугольники-фронтоны.</summary>
    private static void BuildSaltboxRoof(List<P2> pts, float topY,
        BuildingSpec.Spec spec, Color roofCol, Color wallCol, Acc acc)
    {
        int side = PickRidgeSide(pts, spec);
        Vector2 mA0, mB0;
        if (side == 0) { mA0 = Mid(0, 1, pts); mB0 = Mid(2, 3, pts); }
        else { mA0 = Mid(1, 2, pts); mB0 = Mid(3, 0, pts); }
        // Смещение конька ПЕРПЕНДИКУЛЯРНО самому себе (к одной из длинных
        // сторон); концы — пересечение смещённой линии с торцевыми кромками.
        // Прежнее смещение вдоль вектора mA0→mB0 тащило конец конька за
        // контур — скат нависал за стену («шипы» на крышах).
        var ridgeV = mB0 - mA0;
        float rLen = ridgeV.Length();
        var perp = rLen > 1e-6f
            ? new Vector2(ridgeV.Y / rLen, -ridgeV.X / rLen)
            : Vector2.Right;
        float span = (float)Math.Min(Math.Min(Len(0, 1, pts), Len(1, 2, pts)),
            Math.Min(Len(2, 3, pts), Len(3, 0, pts)));
        Vector2 mA = mA0, mB = mB0;
        foreach (float sgn in new[] { 1f, -1f })
        {
            var a = mA0 + perp * (span * 0.25f * sgn);
            var b = mB0 + perp * (span * 0.25f * sgn);
            var (ca, cb) = ClipRidgeEnds(a, b, pts);
            if (PointInRing(ca, pts) && PointInRing(cb, pts))
            {
                mA = ca; mB = cb;
                break;
            }
        }
        float halfSpan = side == 0
            ? (float)(Len(0, 1, pts) / 2) : (float)(Len(1, 2, pts) / 2);
        float gH = BuildingSpec.ResolveRoofHeight(spec,
            BuildingSpec.RoofShape.Saltbox, spec.Height, halfSpan);
        float ridgeY = topY + gH;

        Vector3 P(int i) => new((float)pts[i].X, topY, (float)pts[i].Z);
        Vector3 R(int i) => new((i == 0 ? mA : mB).X, ridgeY,
            (i == 0 ? mA : mB).Y);

        if (side == 0)
        {
            acc.TriUpN(P(1), P(2), R(1), roofCol);
            acc.TriUpN(P(1), R(1), R(0), roofCol);
            acc.TriUpN(P(3), P(0), R(0), roofCol);
            acc.TriUpN(P(3), R(0), R(1), roofCol);
            acc.TriUpN(P(0), P(1), R(0), roofCol);
            acc.TriUpN(P(2), P(3), R(1), roofCol);
        }
        else
        {
            acc.TriUpN(P(0), P(1), R(0), roofCol);
            acc.TriUpN(P(0), R(0), R(1), roofCol);
            acc.TriUpN(P(2), P(3), R(1), roofCol);
            acc.TriUpN(P(2), R(1), R(0), roofCol);
            acc.TriUpN(P(1), P(2), R(0), roofCol);
            acc.TriUpN(P(3), P(0), R(1), roofCol);
        }
    }

    /// <summary>
    /// v0.58.0: скатная крыша на произвольном простом контуре (N >= 3,
    /// N != 4 — квады обслуживают специализированные билдеры). Конёк —
    /// вдоль главной оси контура (PCA) либо roof:direction; поверхность —
    /// полосы между уровнями профиля «карниз → колено → конёк»: каждое
    /// ребро карниза проводим через цепочку образов (карниз, колени,
    /// конёк) и зашиваем полосами между соседними уровнями. Колени — как
    /// у квад-билдеров: gambrel 45%/50%, mansard 35%/40%; hip/half-hip/
    /// mansard — укороченный конёк (вальмы), saltbox — смещённый конёк
    /// (ClipRidgeEnds). План-вырожденные полосы (фронтоны, фонари) —
    /// вертикальные стенки: у gable/skillion/gambrel(нижний пояс) —
    /// стенка, у остальных — скатный цвет.
    /// </summary>
    private static void BuildPolygonRoof(BuildingSpec.RoofShape shape,
        List<P2> pts, float topY, BuildingSpec.Spec spec,
        Color roofCol, Color wallCol, Acc acc)
    {
        int n = pts.Count;
        // --- ось конька: главная компонента контура (PCA) ---
        double cx = 0, cz = 0;
        foreach (var p in pts) { cx += p.X; cz += p.Z; }
        cx /= n; cz /= n;
        double sxx = 0, szz = 0, sxz = 0;
        foreach (var p in pts)
        {
            double dx = p.X - cx, dz = p.Z - cz;
            sxx += dx * dx; szz += dz * dz; sxz += dx * dz;
        }
        double th = 0.5 * Math.Atan2(2 * sxz, sxx - szz);
        double ax = Math.Cos(th), az = Math.Sin(th); // ось конька (t)
        if (spec.RoofDirection != null)
        {
            // gable/hip/... — roof:direction задаёт азимут КОНЬКА;
            // skillion — азимут СКАТА ВНИЗ, конёк перпендикулярен.
            double off = shape == BuildingSpec.RoofShape.Skillion
                ? 90.0 : 0.0;
            double rad = (spec.RoofDirection.Value + off) * Math.PI / 180.0;
            ax = Math.Sin(rad);
            az = -Math.Cos(rad); // 0° = север (−Z), 90° = восток (+X)
        }
        if (spec.RoofOrientation == 2)
        {
            (ax, az) = (-az, ax); // across — поперёк длинной оси
        }

        // Проекции вершин: t — вдоль конька, s — поперёк.
        var T = new double[n]; var S = new double[n];
        double tmin = double.MaxValue, tmax = double.MinValue,
               smin = double.MaxValue, smax = double.MinValue;
        for (int i = 0; i < n; i++)
        {
            double dx = pts[i].X - cx, dz = pts[i].Z - cz;
            T[i] = dx * ax + dz * az;
            S[i] = dz * ax - dx * az;
            tmin = Math.Min(tmin, T[i]); tmax = Math.Max(tmax, T[i]);
            smin = Math.Min(smin, S[i]); smax = Math.Max(smax, S[i]);
        }
        double L = tmax - tmin;
        double Wp = smax, Wm = -smin;                  // полуширины сторон
        if (L < 1e-6 || Math.Max(Wp, Wm) < 1e-6) return;

        // План → мир: (t, s) → (x, z).
        Vector2 W2P(double t, double s) => new(
            (float)(cx + t * ax - s * az), (float)(cz + t * az + s * ax));
        double P2T(Vector2 w) => (w.X - cx) * ax + (w.Y - cz) * az;

        // Уровни профиля от конька (d=0, h=1) к карнизу (d=W, h=0):
        // (доля полуширины стороны, доля высоты). Колени квад-билдеров.
        (double sf, double hf)[] knees = shape switch
        {
            BuildingSpec.RoofShape.Gambrel => new[] { (0.55, 0.5) },
            BuildingSpec.RoofShape.Mansard => new[] { (0.28, 0.94) },
            _ => Array.Empty<(double, double)>(),
        };

        // Спайн: s-положение линии конька и t-клампы (вальмы/смещение).
        double spineS = 0, u0 = tmin, u1 = tmax;
        switch (shape)
        {
            case BuildingSpec.RoofShape.Hip:
            case BuildingSpec.RoofShape.Mansard:
                double u = Math.Min(Math.Min(Wp, Wm) / 2, L / 2 - 0.01);
                u0 = tmin + u; u1 = tmax - u;
                break;
            case BuildingSpec.RoofShape.HalfHipped:
                double uh = Math.Min(Math.Min(Wp, Wm) * 0.15, L / 2 - 0.01);
                u0 = tmin + uh; u1 = tmax - uh;
                break;
            case BuildingSpec.RoofShape.Skillion:
                // Высокая сторона: roof:direction — азимут низкой стороны.
                spineS = smax;
                if (spec.RoofDirection != null)
                {
                    double azP = Azimuth(-az, ax); // азимут стороны +s
                    if (AzDiff(azP, spec.RoofDirection.Value) < 90.0)
                        spineS = smin; // +s смотрит на низкую — высокая smin
                }
                break;
            case BuildingSpec.RoofShape.Saltbox:
                // Смещение конька поперёк на 0.25 ширины; сторона — та,
                // где смещённые концы конька остаются в контуре.
                foreach (double sgn in new[] { 1.0, -1.0 })
                {
                    double s0 = sgn * 0.25 * Math.Min(Wp, Wm);
                    var (ca, cb) = ClipRidgeEnds(W2P(tmin, s0),
                        W2P(tmax, s0), pts);
                    if (PointInRing(ca, pts) && PointInRing(cb, pts))
                    {
                        spineS = s0;
                        u0 = Math.Min(P2T(ca), P2T(cb));
                        u1 = Math.Max(P2T(ca), P2T(cb));
                        break;
                    }
                }
                break;
        }
        if (u0 >= u1) { u0 = tmin + (tmax - tmin) / 2 - 0.01;
            u1 = tmin + (tmax - tmin) / 2 + 0.01; } // вырожденный конёк

        float roofH = BuildingSpec.ResolveRoofHeight(spec, shape,
            spec.Height, (float)(Math.Min(Wp, Wm) / 2));

        Vector3 V3(Vector2 plan, double y) =>
            new(plan.X, (float)y, plan.Y);
        Vector3 Spine(double t) =>
            V3(W2P(Math.Clamp(t, u0, u1), spineS), topY + roofH);
        // Образ точки карниза на уровне k (d = sf·полуширины стороны).
        Vector3 Knee(Vector2 plan, double sf, double hf, int sigma)
        {
            double t = (plan.X - cx) * ax + (plan.Y - cz) * az;
            double s = (plan.Y - cz) * ax - (plan.X - cx) * az;
            double dSide = sigma > 0 ? Wp : Wm;
            return V3(W2P(t, spineS + sigma * sf * dSide),
                topY + hf * roofH);
        }

        bool clampSpine = u0 > tmin + 1e-9 || u1 < tmax - 1e-9;
        for (int i = 0; i < n; i++)
        {
            int i1 = (i + 1) % n;
            var pa = new Vector2((float)pts[i].X, (float)pts[i].Z);
            var pb = new Vector2((float)pts[i1].X, (float)pts[i1].Z);
            // Изломы поля высот на ребре: спайн, колени, t-клампы.
            var qs = new List<double> { 0.0, 1.0 };
            void Cross(double target)
            {
                double ds = S[i1] - S[i];
                if (Math.Abs(ds) < 1e-12) return;
                double q = (target - S[i]) / ds;
                if (q > 1e-9 && q < 1.0 - 1e-9) qs.Add(q);
            }
            void CrossT(double target)
            {
                double dt = T[i1] - T[i];
                if (Math.Abs(dt) < 1e-12) return;
                double q = (target - T[i]) / dt;
                if (q > 1e-9 && q < 1.0 - 1e-9) qs.Add(q);
            }
            Cross(spineS);
            foreach (var (sf, _) in knees)
            {
                Cross(spineS + sf * Wp);
                Cross(spineS - sf * Wm);
            }
            if (clampSpine) { CrossT(u0); CrossT(u1); }
            qs.Sort();
            for (int k = 1; k < qs.Count; k++)
            {
                double qa = qs[k - 1], qb = qs[k];
                if (qb - qa < 1e-9) continue;
                var A = pa + (pb - pa) * (float)qa;
                var B = pa + (pb - pa) * (float)qb;
                double sa = (A.Y - cz) * ax - (A.X - cx) * az;
                double sb = (B.Y - cz) * ax - (B.X - cx) * az;
                double smid = (sa + sb) / 2;
                if (Math.Abs(smid - spineS) < 1e-9) continue; // на коньке
                int sigma = smid > spineS ? 1 : -1;
                double dSide = sigma > 0 ? Wp : Wm;

                var A3 = V3(A, topY);
                var B3 = V3(B, topY);
                var from = (A3, B3);
                // Цепочка уровней: колени (внешние → внутренние), конёк.
                for (int k2 = knees.Length - 1; k2 >= -1; k2--)
                {
                    Vector3 Ka, Kb;
                    if (k2 >= 0)
                    {
                        var (sf, hf) = knees[k2];
                        Ka = Knee(A, sf, hf, sigma);
                        Kb = Knee(B, sf, hf, sigma);
                    }
                    else
                    {
                        Ka = Spine((A.X - cx) * ax + (A.Y - cz) * az);
                        Kb = Spine((B.X - cx) * ax + (B.Y - cz) * az);
                    }
                    EmitStrip(from.Item1, from.Item2, Kb, Ka, shape, sigma,
                        knees.Length, k2, roofCol, wallCol, acc);
                    from = (Ka, Kb);
                }
            }
        }
    }

    /// <summary>Полоса между двумя уровнями профиля: квад (A,B,B',A')
    /// двумя треугольниками; план-вырожденные полосы — вертикальные
    /// стенки (фронтоны/фонари): gable/skillion — стенка, gambrel —
    /// стенка только в нижнем поясе, остальные — скатный цвет.</summary>
    private static void EmitStrip(Vector3 A, Vector3 B, Vector3 Ub,
        Vector3 Ua, BuildingSpec.RoofShape shape, int sigma,
        int kneeCount, int band, Color roofCol, Color wallCol, Acc acc)
    {
        // План-вырожденность: (B−A) × (Ua−A) в плане ≈ 0 → вертикаль.
        double ex = B.X - A.X, ez = B.Z - A.Z;
        double ux = Ua.X - A.X, uz = Ua.Z - A.Z;
        bool vertical = Math.Abs(ex * uz - ez * ux) <
            1e-6 * ((ex * ex + ez * ez) * (ux * ux + uz * uz) + 1e-12);
        if (vertical)
        {
            Color col = shape == BuildingSpec.RoofShape.Gable ||
                        shape == BuildingSpec.RoofShape.Skillion ||
                        (shape == BuildingSpec.RoofShape.Gambrel &&
                         band == kneeCount - 1) // нижний пояс (у карниза)
                ? wallCol : roofCol;
            if ((B - A).Cross(Ub - A).LengthSquared() > 1e-10)
                AddWallTri(A, B, Ub, col, acc);
            if ((Ub - Ua).Cross(A - Ua).LengthSquared() > 1e-10)
                AddWallTri(Ua, Ub, A, col, acc);
            return;
        }
        if ((Ub - A).Cross(Ub - B).LengthSquared() > 1e-10)
            acc.TriUpN(A, B, Ub, roofCol);
        if ((Ua - A).Cross(Ub - A).LengthSquared() > 1e-10)
            acc.TriUpN(A, Ub, Ua, roofCol);
    }

    private static void AddWallTri(Vector3 a, Vector3 b, Vector3 top, Color col, Acc acc)
    {
        var n = new Vector3(b.Z - a.Z, 0, -(b.X - a.X));
        if (n.LengthSquared() > 1e-8f) n = n.Normalized(); else n = Vector3.Forward;
        acc.Tri(a, n, b, n, top, n, col);
    }

    /// <summary>Точка внутри кольца (включая границу), для выпуклых контуров.</summary>
    private static bool PointInRing(Vector2 p, List<P2> pts)
    {
        int pos = 0, neg = 0, n = pts.Count;
        for (int i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            double cr = (b.X - a.X) * (p.Y - a.Z) - (b.Z - a.Z) * (p.X - a.X);
            if (cr > 1e-9) pos++;
            else if (cr < -1e-9) neg++;
        }
        return neg == 0 || pos == 0;
    }

    /// <summary>Концы отрезка конька, обрезанные по контуру: пересечения
    /// линии mA→mB с непараллельными рёбрами; крайние по t. Если менее
    /// двух пересечений — возвращает исходные точки.</summary>
    private static (Vector2, Vector2) ClipRidgeEnds(Vector2 mA, Vector2 mB,
        List<P2> pts)
    {
        int n = pts.Count;
        var hits = new List<(float t, Vector2 p)>();
        for (int i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            double ex = b.X - a.X, ez = b.Z - a.Z;
            double rx = mB.X - mA.X, rz = mB.Y - mA.Y;
            double den = ex * rz - ez * rx;
            if (Math.Abs(den) < 1e-9) continue;   // ребро параллельно коньку
            double wx = mA.X - a.X, wz = mA.Y - a.Z;
            double t = (wx * rz - wz * rx) / den;      // по ребру
            double s = (ex * wz - ez * wx) / den;      // по коньку
            if (t >= -1e-9 && t <= 1 + 1e-9 && s >= -1e-9 && s <= 1 + 1e-9)
                hits.Add(((float)s, new Vector2(
                    (float)(a.X + ex * t), (float)(a.Z + ez * t))));
        }
        if (hits.Count < 2) return (mA, mB);
        hits.Sort((u, v) => u.t.CompareTo(v.t));
        return (hits[0].p, hits[^1].p);
    }

    private static void EmitFlatTris(List<int> tris, List<P2> verts, float y,
        Color col, Acc acc)
    {
        for (int t = 0; t + 2 < tris.Count; t += 3)
        {
            P2 a = verts[tris[t]], b = verts[tris[t + 1]], c = verts[tris[t + 2]];
            acc.TriUp(new Vector3((float)a.X, y, (float)a.Z),
                      new Vector3((float)b.X, y, (float)b.Z),
                      new Vector3((float)c.X, y, (float)c.Z), col);
        }
    }

    /// <summary>v0.42: те же треугольники с пер-вершинными высотами
    /// (вода на склонах следует рельефу).</summary>
    private static void EmitFlatTris(List<int> tris, List<P2> verts,
        float[] ys, Color col, Acc acc)
    {
        for (int t = 0; t + 2 < tris.Count; t += 3)
        {
            int ia = tris[t], ib = tris[t + 1], ic = tris[t + 2];
            P2 a = verts[ia], b = verts[ib], c = verts[ic];
            acc.TriUp(new Vector3((float)a.X, ys[ia], (float)a.Z),
                      new Vector3((float)b.X, ys[ib], (float)b.Z),
                      new Vector3((float)c.X, ys[ic], (float)c.Z), col);
        }
    }

    private static void FanFallback(List<P2> ring, float y, Color col, Acc acc)
    {
        var first = new Vector3((float)ring[0].X, y, (float)ring[0].Z);
        for (int i = 1; i < ring.Count - 1; i++)
        {
            var p1 = new Vector3((float)ring[i].X, y, (float)ring[i].Z);
            var p2 = new Vector3((float)ring[i + 1].X, y, (float)ring[i + 1].Z);
            acc.TriUp(first, p1, p2, col);
        }
    }

    /// <summary>v0.42: веер по рельефу (вода-фолбэк на склонах).</summary>
    private static void FanFallback(List<P2> ring, TerrainData grid,
        Color col, Acc acc)
    {
        var first = new Vector3((float)ring[0].X,
            Math.Max(grid.SampleClamped((float)ring[0].X, (float)ring[0].Z)
                + WaterLiftLevel, SeaLevelY), (float)ring[0].Z);
        for (int i = 1; i < ring.Count - 1; i++)
        {
            var p1 = new Vector3((float)ring[i].X,
                Math.Max(grid.SampleClamped((float)ring[i].X, (float)ring[i].Z)
                    + WaterLiftLevel, SeaLevelY), (float)ring[i].Z);
            var p2 = new Vector3((float)ring[i + 1].X,
                Math.Max(grid.SampleClamped((float)ring[i + 1].X,
                        (float)ring[i + 1].Z) + WaterLiftLevel, SeaLevelY),
                (float)ring[i + 1].Z);
            acc.TriUp(first, p1, p2, col);
        }
    }

    /// <summary>Палитра стен по назначению — фолбэк, когда нет
    /// building:colour / building:material (этап 3).</summary>
    private static Color BuildingColor(Dictionary<string, string> tags)
    {
        string b = tags.GetValueOrDefault("building", "");
        switch (b)
        {
            case "house": case "residential": case "detached":
            case "semidetached_house": case "apartments": case "bungalow":
            case "terrace": case "terrace_house": case "hotel": case "dormitory":
                return new Color(0.86f, 0.78f, 0.66f);
            case "commercial": case "retail": case "office": case "supermarket":
            case "kiosk": case "mall":
                return new Color(0.74f, 0.78f, 0.82f);
            case "industrial": case "warehouse": case "factory": case "service":
                return new Color(0.70f, 0.70f, 0.73f);
            case "church": case "cathedral": case "chapel":
                return new Color(0.85f, 0.82f, 0.75f);
            case "garage": case "garages": case "carport": case "shed":
            case "hut": case "roof":
                return new Color(0.72f, 0.72f, 0.70f);
            case "school": case "university": case "hospital": case "public":
            case "government": case "civic": case "train_station":
                return new Color(0.82f, 0.80f, 0.74f);
            default:
                return new Color(0.84f, 0.82f, 0.78f);
        }
    }

    // ------------------------------------------------------------------
    // Ленты: дороги и линейные водотоки (этап 3: мосты/тоннели)
    // ------------------------------------------------------------------

    /// <summary>
    /// Ф13.1: адаптивная тесселяция дорожной ленты по рельефу.
    /// На плоских участках оставляет исходные вершины (шаг до maxFlatStep=16 м);
    /// на перегибах и склонах (|hMid - avg| > sagTol или |dh| > 0.45 м) дробит до ~5 м.
    /// </summary>
    internal static List<Vector3> TessellateRoadRun(List<Vector3> pts, TerrainData grid,
        float maxFlatStep = 16f, float minStep = 5.0f, float sagTol = 0.06f)
    {
        if (pts == null || pts.Count < 2 || grid == null) return pts;
        var outPts = new List<Vector3>(pts.Count * 2) { pts[0] };

        void Subdivide(Vector3 a, Vector3 b, int depth)
        {
            float dx = b.X - a.X, dz = b.Z - a.Z;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len <= minStep || depth >= 4)
            {
                outPts.Add(b);
                return;
            }
            Vector3 mid = (a + b) * 0.5f;
            float hA = grid.SampleClamped(a.X, a.Z);
            float hB = grid.SampleClamped(b.X, b.Z);
            float hM = grid.SampleClamped(mid.X, mid.Z);
            float sag = MathF.Abs(hM - 0.5f * (hA + hB));
            if (len > maxFlatStep || sag > sagTol || (len > minStep * 1.8f && MathF.Abs(hB - hA) > 0.45f))
            {
                Subdivide(a, mid, depth + 1);
                Subdivide(mid, b, depth + 1);
            }
            else
            {
                outPts.Add(b);
            }
        }

        for (int i = 0; i < pts.Count - 1; i++)
            Subdivide(pts[i], pts[i + 1], 0);
        return outPts;
    }

    /// <summary>Ф13.2: 2D пространственный индекс дорожных сегментов для быстрой ориентации пропов.</summary>
    internal sealed class RoadSpatialIndex
    {
        private readonly struct Seg
        {
            public readonly float Ax, Az, Bx, Bz, Tx, Tz;
            public readonly bool Vehicular;
            public Seg(float ax, float az, float bx, float bz, float tx, float tz, bool veh)
            {
                Ax = ax; Az = az; Bx = bx; Bz = bz; Tx = tx; Tz = tz; Vehicular = veh;
            }
        }

        private const float CellSize = 32f;
        private readonly List<Seg> _segs = new();
        private readonly Dictionary<(int cx, int cz), List<int>> _cells = new();

        public void AddSegment(float ax, float az, float bx, float bz, bool vehicular)
        {
            float dx = bx - ax, dz = bz - az;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 0.1f) return;
            int idx = _segs.Count;
            _segs.Add(new Seg(ax, az, bx, bz, dx / len, dz / len, vehicular));

            int x0 = (int)MathF.Floor(MathF.Min(ax, bx) / CellSize);
            int x1 = (int)MathF.Floor(MathF.Max(ax, bx) / CellSize);
            int z0 = (int)MathF.Floor(MathF.Min(az, bz) / CellSize);
            int z1 = (int)MathF.Floor(MathF.Max(az, bz) / CellSize);
            for (int cz = z0; cz <= z1; cz++)
                for (int cx = x0; cx <= x1; cx++)
                {
                    if (!_cells.TryGetValue((cx, cz), out var list))
                        _cells[(cx, cz)] = list = new List<int>(4);
                    list.Add(idx);
                }
        }

        public (bool Found, Vector2 Tangent, Vector2 ToRoad, float Dist) FindNearest(
            float x, float z, float maxDist = 40f)
        {
            int cx = (int)MathF.Floor(x / CellSize);
            int cz = (int)MathF.Floor(z / CellSize);
            int r = (int)MathF.Ceiling(maxDist / CellSize);

            float bestVehDistSq = maxDist * maxDist;
            int bestVehIdx = -1;
            Vector2 bestVehTo = Vector2.Zero;

            float bestAnyDistSq = maxDist * maxDist;
            int bestAnyIdx = -1;
            Vector2 bestAnyTo = Vector2.Zero;

            for (int dz = -r; dz <= r; dz++)
                for (int dx = -r; dx <= r; dx++)
                {
                    if (!_cells.TryGetValue((cx + dx, cz + dz), out var list)) continue;
                    foreach (int idx in list)
                    {
                        var sg = _segs[idx];
                        float vx = sg.Bx - sg.Ax, vz = sg.Bz - sg.Az;
                        float lenSq = vx * vx + vz * vz;
                        float t = lenSq > 1e-6f
                            ? Math.Clamp(((x - sg.Ax) * vx + (z - sg.Az) * vz) / lenSq, 0f, 1f)
                            : 0f;
                        float px = sg.Ax + vx * t;
                        float pz = sg.Az + vz * t;
                        float rx = px - x, rz = pz - z;
                        float d2 = rx * rx + rz * rz;
                        if (sg.Vehicular && d2 < bestVehDistSq)
                        {
                            bestVehDistSq = d2;
                            bestVehIdx = idx;
                            bestVehTo = d2 > 1e-6f ? new Vector2(rx, rz) / MathF.Sqrt(d2) : Vector2.Zero;
                        }
                        if (d2 < bestAnyDistSq)
                        {
                            bestAnyDistSq = d2;
                            bestAnyIdx = idx;
                            bestAnyTo = d2 > 1e-6f ? new Vector2(rx, rz) / MathF.Sqrt(d2) : Vector2.Zero;
                        }
                    }
                }

            int chosen = bestVehIdx >= 0 ? bestVehIdx : bestAnyIdx;
            if (chosen < 0) return (false, Vector2.Right, Vector2.Zero, float.MaxValue);
            float dist = MathF.Sqrt(bestVehIdx >= 0 ? bestVehDistSq : bestAnyDistSq);
            var seg = _segs[chosen];
            var toR = bestVehIdx >= 0 ? bestVehTo : bestAnyTo;
            return (true, new Vector2(seg.Tx, seg.Tz), toR, dist);
        }
    }

    internal static RoadSpatialIndex BuildRoadSpatialIndex(List<OsmWay> ways, OsmGeoFrame frame)
    {
        var idx = new RoadSpatialIndex();
        if (ways == null) return idx;
        foreach (OsmWay w in ways)
        {
            if (w.Geometry is not { Length: >= 2 } || w.Tags == null ||
                !w.Tags.TryGetValue("highway", out string hw)) continue;
            bool veh = hw is not ("footway" or "path" or "steps" or "cycleway" or "pedestrian" or "bridleway");
            for (int i = 0; i < w.Geometry.Length - 1; i++)
            {
                var (x0, z0) = frame.ToWorld(w.Geometry[i][0], w.Geometry[i][1]);
                var (x1, z1) = frame.ToWorld(w.Geometry[i + 1][0], w.Geometry[i + 1][1]);
                idx.AddSegment(x0, z0, x1, z1, veh);
            }
        }
        return idx;
    }

    private readonly record struct RibbonStyle(float HalfWidth, Color Col,
        float Lift, bool SmoothY = false, int Layer = 0);

    /// <summary>Ф11.3: клиренс палубы моста/эстакады по тегу layer
    /// (layer≤0 → 1.8 м, layer=1 → 5.5 м, layer=2 → 11.0 м, …).</summary>
    internal static float BridgeClearance(int layer) =>
        layer <= 0 ? 1.8f : 5.5f * Math.Clamp(layer, 1, 4);

    internal static int ParseLayer(Dictionary<string, string> tags)
    {
        if (tags == null || !tags.TryGetValue("layer", out string raw) ||
            string.IsNullOrWhiteSpace(raw))
            return 0;
        string first = raw.Split(';')[0].Trim();
        return int.TryParse(first, NumberStyles.Integer,
            CultureInfo.InvariantCulture, out int v) ? v : 0;
    }

    internal static float UndergroundDepth(int layer) =>
        layer < 0 ? Math.Clamp(layer, -5, -1) * 1.5f : 0f;

    private static bool IsTunnel(Dictionary<string, string> tags) =>
        tags.TryGetValue("tunnel", out string t) &&
        (t == "yes" || t == "true" || t == "1" || t == "culvert" || t == "building_passage");

    private static bool IsBridge(Dictionary<string, string> tags) =>
        tags.TryGetValue("bridge", out string b) &&
        (b == "yes" || b == "true" || b == "1" || b == "viaduct" ||
         b == "aqueduct" || b == "boardwalk" || b == "covered" || b == "low_water_crossing");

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
        TerrainData grid, Acc acc, Result res, bool isRoad, bool bridge,
        Acc pierAcc = null)
    {
        int m = pts.Count;
        if (m < 2) return;

        var left = new Vector3[m];
        var right = new Vector3[m];
        float t0 = bridge || st.SmoothY
            ? grid.SampleClamped(pts[0].X, pts[0].Z) : 0f;
        float t1 = bridge || st.SmoothY
            ? grid.SampleClamped(pts[^1].X, pts[^1].Z) : 0f;

        for (int i = 0; i < m; i++)
        {
            Vector3 prev = pts[Math.Max(i - 1, 0)];
            Vector3 next = pts[Math.Min(i + 1, m - 1)];
            var dir = next - prev;
            if (dir.LengthSquared() < 1e-8f) dir = Vector3.Forward;
            dir = dir.Normalized();
            var perp = new Vector3(-dir.Z, 0, dir.X) * st.HalfWidth;
            Vector3 p = pts[i];
            var lp = p + perp;
            var rp = p - perp;

            if (bridge)
            {
                // Ф11.3: эшелонированная палуба по layer (1 → +5.5 м, 2 → +11.0 м).
                float t = m > 1 ? i / (float)(m - 1) : 0f;
                float clearance = BridgeClearance(st.Layer);
                float deck = Math.Max(
                    grid.SampleClamped(p.X, p.Z) + 0.5f,
                    t0 + (t1 - t0) * t + clearance);
                lp.Y = deck;
                rp.Y = deck;
            }
            else if (st.SmoothY)
            {
                // Пандусы/incline (Ф4.2): плавная хорда между концами, но
                // не глубже рельефа минус 15 см.
                float t = m > 1 ? i / (float)(m - 1) : 0f;
                float y = t0 + (t1 - t0) * t + st.Lift;
                lp.Y = Math.Max(y, grid.SampleClamped(lp.X, lp.Z) - 0.15f);
                rp.Y = Math.Max(y, grid.SampleClamped(rp.X, rp.Z) - 0.15f);
            }
            else
            {
                // Кромки + центр следуют рельефу: защита от проваливания середины полотна на выпуклых гребнях (Ф13.1).
                float hC = grid.SampleClamped(p.X, p.Z);
                float hL = grid.SampleClamped(lp.X, lp.Z);
                float hR = grid.SampleClamped(rp.X, rp.Z);
                lp.Y = MathF.Max(hL, hC - 0.03f) + st.Lift;
                rp.Y = MathF.Max(hR, hC - 0.03f) + st.Lift;
            }
            left[i] = lp;
            right[i] = rp;
        }

        for (int i = 0; i < m - 1; i++)
        {
            acc.TriUp(left[i], left[i + 1], right[i + 1], st.Col);
            acc.TriUp(left[i], right[i + 1], right[i], st.Col);
        }

        if (bridge)
        {
            // Ф11.3: бортики перил + бетонная балка пролёта (толщина 0.65 м вниз).
            var railCol = st.Col.Lightened(0.35f);
            var slabCol = new Color(0.62f, 0.62f, 0.60f);
            const float railH = 0.95f;
            const float slabD = 0.65f;
            for (int i = 0; i < m - 1; i++)
                for (int side = 0; side < 2; side++)
                {
                    Vector3 a = side == 0 ? left[i] : right[i];
                    Vector3 b = side == 0 ? left[i + 1] : right[i + 1];
                    var a2 = new Vector3(a.X, a.Y + railH, a.Z);
                    var b2 = new Vector3(b.X, b.Y + railH, b.Z);
                    acc.Tri(a, Vector3.Up, b, Vector3.Up, b2, Vector3.Up, railCol);
                    acc.Tri(a, Vector3.Up, b2, Vector3.Up, a2, Vector3.Up, railCol);
                    var ab = new Vector3(a.X, a.Y - slabD, a.Z);
                    var bb = new Vector3(b.X, b.Y - slabD, b.Z);
                    acc.Tri(ab, Vector3.Up, bb, Vector3.Up, b, Vector3.Up, slabCol);
                    acc.Tri(ab, Vector3.Up, b, Vector3.Up, a, Vector3.Up, slabCol);
                }
            // Ф11.3: бетонные опоры под пролётами > 25 м до рельефа.
            if (pierAcc != null)
            {
                float totalLen = 0f;
                var segDist = new float[m];
                for (int i = 1; i < m; i++)
                {
                    float dx = pts[i].X - pts[i - 1].X;
                    float dz = pts[i].Z - pts[i - 1].Z;
                    totalLen += MathF.Sqrt(dx * dx + dz * dz);
                    segDist[i] = totalLen;
                }
                if (totalLen > 25f)
                {
                    pierAcc.SetMaterial("barriersurface/concrete");
                    var pierCol = new Color(0.68f, 0.68f, 0.66f);
                    bool twin = st.HalfWidth >= 4.5f;
                    float colHalf = twin ? 0.62f : 0.58f;
                    for (float d = 14f; d <= totalLen - 12f; d += 22f)
                    {
                        int k = 1;
                        while (k < m - 1 && segDist[k] < d) k++;
                        float segL = MathF.Max(1e-4f, segDist[k] - segDist[k - 1]);
                        float f = Math.Clamp((d - segDist[k - 1]) / segL, 0f, 1f);
                        Vector3 lp = left[k - 1].Lerp(left[k], f);
                        Vector3 rp = right[k - 1].Lerp(right[k], f);
                        Vector3 mid = (lp + rp) * 0.5f;
                        float deckY = mid.Y - slabD * 0.8f;
                        if (twin)
                        {
                            Vector3 p1 = mid.Lerp(lp, 0.55f);
                            Vector3 p2 = mid.Lerp(rp, 0.55f);
                            EmitBridgePier(pierAcc, p1.X, p1.Z, deckY, colHalf, grid, pierCol, res);
                            EmitBridgePier(pierAcc, p2.X, p2.Z, deckY, colHalf, grid, pierCol, res);
                        }
                        else
                        {
                            EmitBridgePier(pierAcc, mid.X, mid.Z, deckY, colHalf, grid, pierCol, res);
                        }
                    }
                    pierAcc.SetMaterial(null);
                }
            }
            res.Bridges++;
        }

        if (isRoad) res.RoadCount++;
        else res.WaterCount++;
    }

    // ------------------------------------------------------------------
    // Разметка и тротуары (v0.8): RoadSpec — теги lane_markings/lanes/
    // width/surface/sidewalk. Мосты пропускаются (палуба по хорде).
    // ------------------------------------------------------------------

    /// <summary>Точки линии разметки: смещение offset от оси (+влево),
    /// высота — рельеф + подъём дороги + 0.03 (чуть над покрытием).</summary>
    private static Vector3[] MarkingCenterline(List<Vector3> pts, float offset,
        TerrainData grid, float lift)
    {
        int m = pts.Count;
        var c = new Vector3[m];
        for (int i = 0; i < m; i++)
        {
            Vector3 prev = pts[Math.Max(i - 1, 0)];
            Vector3 next = pts[Math.Min(i + 1, m - 1)];
            var dir = next - prev;
            if (dir.LengthSquared() < 1e-8f) dir = Vector3.Forward;
            dir = dir.Normalized();
            var perp = new Vector3(-dir.Z, 0, dir.X);
            Vector3 p = pts[i] + perp * offset;
            // 0.12 м над полотном: при near/far дальней камеры z-разрешение
            // ~12 см на 1 км — линии в 3 см з-файтились и пропадали издалека.
            p.Y = MathF.Max(grid.SampleClamped(p.X, p.Z),
                grid.SampleClamped(pts[i].X, pts[i].Z) - 0.03f) + lift + 0.12f;
            c[i] = p;
        }
        return c;
    }

    /// <summary>Сплошная линия: лента 0.12 м вдоль centerline.</summary>
    private static void EmitSolidLine(Vector3[] c, Color col, Acc acc)
    {
        for (int i = 0; i + 1 < c.Length; i++)
        {
            var a = c[i];
            var b = c[i + 1];
            var dir = b - a;
            if (dir.LengthSquared() < 1e-8f) continue;
            // v0.29: потёртость — яркость 0.55..0.95 по hash сегмента
            float wear = 0.55f + 0.40f * Hash01(
                (long)(a.X * 7 + a.Z * 13), 5);
            var c2 = new Color(col.R * wear, col.G * wear, col.B * wear);
            dir = dir.Normalized();
            var perp = new Vector3(-dir.Z, 0, dir.X) *
                RoadSpec.MarkingHalfWidth;
            acc.TriUpN(a - perp, b - perp, b + perp, c2);
            acc.TriUpN(a - perp, b + perp, a + perp, c2);
        }
    }

    /// <summary>Число штрихов на отрезке [s0, s1] накопленной длины
    /// (период DashLen+GapLen) — чистая функция, покрывается selftest.</summary>
    internal static int DashWindowsIn(double s0, double s1)
    {
        float period = RoadSpec.DashLen + RoadSpec.GapLen;
        int count = 0;
        long k = (long)Math.Floor(s0 / period);
        while (k * period < s1)
        {
            double a0 = Math.Max(s0, k * period);
            double a1 = Math.Min(s1, k * period + RoadSpec.DashLen);
            if (a1 - a0 > 0.05) count++;
            k++;
        }
        return count;
    }

    /// <summary>Штриховая линия: окна «штрих» по накопленной длине,
    /// период DashLen+GapLen.</summary>
    private static int EmitDashedLine(Vector3[] c, double[] cum, Color col, Acc acc)
    {
        float period = RoadSpec.DashLen + RoadSpec.GapLen;
        int emitted = 0;
        for (int i = 0; i + 1 < c.Length; i++)
        {
            double s0 = cum[i], s1 = cum[i + 1];
            double len = s1 - s0;
            if (len < 1e-6f) continue;
            var dir = c[i + 1] - c[i];
            dir = dir.Normalized();
            var perp = new Vector3(-dir.Z, 0, dir.X) * RoadSpec.MarkingHalfWidth;

            long k = (long)Math.Floor(s0 / period);
            while (k * period < s1)
            {
                double w0 = k * period, w1 = w0 + RoadSpec.DashLen;
                double a0 = Math.Max(s0, w0), a1 = Math.Min(s1, w1);
                if (a1 - a0 > 0.05)
                {
                    double t0 = (a0 - s0) / len, t1 = (a1 - s0) / len;
                    var pa = Lerp(c[i], c[i + 1], (float)t0);
                    var pb = Lerp(c[i], c[i + 1], (float)t1);
                    acc.TriUpN(pa - perp, pb - perp, pb + perp, col);
                    acc.TriUpN(pa - perp, pb + perp, pa + perp, col);
                    emitted++;
                }
                k++;
            }
        }
        return emitted;
    }

    private static Vector3 Lerp(Vector3 a, Vector3 b, float t) =>
        new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);

    /// <summary>Кумулятивная длина по осевым точкам дороги.</summary>
    private static double[] CumulativeLength(List<Vector3> pts)
    {
        var cum = new double[pts.Count];
        for (int i = 1; i < pts.Count; i++)
            cum[i] = cum[i - 1] +
                new Vector2(pts[i].X, pts[i].Z)
                    .DistanceTo(new Vector2(pts[i - 1].X, pts[i - 1].Z));
        return cum;
    }

    /// <summary>Разметка дороги: все линии спека (мосты пропускаются).</summary>
    private static void BuildRoadMarkings(List<Vector3> run, RoadSpec.Spec spec,
        TerrainData grid, Acc acc)
    {
        var cum = CumulativeLength(run);
        foreach (var (offset, dashed) in spec.Lines)
        {
            var c = MarkingCenterline(run, offset, grid, spec.Lift);
            if (dashed) EmitDashedLine(c, cum, RoadSpec.MarkingColor, acc);
            else EmitSolidLine(c, RoadSpec.MarkingColor, acc);
        }
    }

    /// <summary>Тротуар: полоса вдоль дороги на стороне side (+1 лево,
    /// −1 право) от кромки проезда (halfRoad) наружу шириной width;
    /// приподнята на 0.12 м, с бордюром-ступенькой у проезда.</summary>
    /// <summary>Обочина (v0.29): полоса без бордюра-ступеньки,
    /// чуть ниже кромки проезда — пыльные края.</summary>
    private static void BuildShoulderRun(List<Vector3> pts, int side,
        float halfRoad, float width, float lift, TerrainData grid, Acc acc)
    {
        int m = pts.Count;
        if (m < 2 || width <= 0.05f) return;
        float shLift = lift - 0.02f;
        var inner = new Vector3[m];
        var outer = new Vector3[m];
        for (int i = 0; i < m; i++)
        {
            Vector3 prev = pts[Math.Max(i - 1, 0)];
            Vector3 next = pts[Math.Min(i + 1, m - 1)];
            var dir = next - prev;
            if (dir.LengthSquared() < 1e-8f) dir = Vector3.Forward;
            dir = dir.Normalized();
            var perp = new Vector3(-dir.Z, 0, dir.X);
            Vector3 pin = pts[i] + perp * (side * halfRoad);
            Vector3 pout = pts[i] + perp * (side * (halfRoad + width));
            pin.Y = grid.SampleClamped(pin.X, pin.Z) + shLift;
            pout.Y = grid.SampleClamped(pout.X, pout.Z) + shLift;
            inner[i] = pin;
            outer[i] = pout;
        }
        for (int i = 0; i < m - 1; i++)
        {
            acc.TriUpN(inner[i], inner[i + 1], outer[i + 1],
                RoadSpec.SidewalkColor);
            acc.TriUpN(inner[i], outer[i + 1], outer[i],
                RoadSpec.SidewalkColor);
        }
    }

    private static void BuildSidewalkRun(List<Vector3> pts, int side,
        float halfRoad, float width, float lift, TerrainData grid, Acc acc)
    {
        int m = pts.Count;
        if (m < 2 || width <= 0.05f) return;
        float swLift = lift + 0.12f;
        var inner = new Vector3[m];
        var outer = new Vector3[m];
        for (int i = 0; i < m; i++)
        {
            Vector3 prev = pts[Math.Max(i - 1, 0)];
            Vector3 next = pts[Math.Min(i + 1, m - 1)];
            var dir = next - prev;
            if (dir.LengthSquared() < 1e-8f) dir = Vector3.Forward;
            dir = dir.Normalized();
            var perp = new Vector3(-dir.Z, 0, dir.X);
            Vector3 pin = pts[i] + perp * (side * halfRoad);
            Vector3 pout = pts[i] + perp * (side * (halfRoad + width));
            pin.Y = grid.SampleClamped(pin.X, pin.Z) + swLift;
            pout.Y = grid.SampleClamped(pout.X, pout.Z) + swLift;
            inner[i] = pin;
            outer[i] = pout;
        }
        for (int i = 0; i < m - 1; i++)
        {
            acc.TriUpN(inner[i], inner[i + 1], outer[i + 1], RoadSpec.SidewalkColor);
            acc.TriUpN(inner[i], outer[i + 1], outer[i], RoadSpec.SidewalkColor);
            // бордюр: вертикальная ступенька от покрытия к тротуару
            var a = new Vector3(inner[i].X, grid.SampleClamped(inner[i].X, inner[i].Z) + lift, inner[i].Z);
            var b = new Vector3(inner[i + 1].X, grid.SampleClamped(inner[i + 1].X, inner[i + 1].Z) + lift, inner[i + 1].Z);
            acc.Tri(a, Vector3.Up, b, Vector3.Up, inner[i + 1], Vector3.Up, RoadSpec.SidewalkColor.Darkened(0.15f));
            acc.Tri(a, Vector3.Up, inner[i + 1], Vector3.Up, inner[i], Vector3.Up, RoadSpec.SidewalkColor.Darkened(0.15f));
        }
    }

    // ------------------------------------------------------------------
    // Барьеры (v0.9): вертикальные полотна/стены/изгороди по рельефу.
    // ------------------------------------------------------------------

    /// <summary>Барьер: две вертикальные стенки (±толщина/2) + верхняя
    /// крышка; высота от рельефа; для заборов — столбы через PostSpacing.</summary>
    private static void BuildBarrierRun(List<Vector3> pts, BarrierSpec.Spec spec,
        TerrainData grid, Acc acc)
    {
        int m = pts.Count;
        if (m < 2 || spec.Kind == BarrierSpec.Kind.Unknown) return;
        float half = spec.Thickness / 2f;
        float h = spec.Height;
        var bl = new Vector3[m];   // основание, сторона +half
        var tl = new Vector3[m];   // верх, сторона +half
        var br = new Vector3[m];   // основание, сторона −half
        var tr = new Vector3[m];   // верх, сторона −half
        for (int i = 0; i < m; i++)
        {
            Vector3 prev = pts[Math.Max(i - 1, 0)];
            Vector3 next = pts[Math.Min(i + 1, m - 1)];
            var dir = next - prev;
            if (dir.LengthSquared() < 1e-8f) dir = Vector3.Forward;
            dir = dir.Normalized();
            var perp = new Vector3(-dir.Z, 0, dir.X) * half;
            Vector3 p = pts[i];
            float yl = grid.SampleClamped(p.X + perp.X, p.Z + perp.Z);
            float yr = grid.SampleClamped(p.X - perp.X, p.Z - perp.Z);
            bl[i] = new Vector3(p.X + perp.X, yl, p.Z + perp.Z);
            tl[i] = new Vector3(p.X + perp.X, yl + h, p.Z + perp.Z);
            br[i] = new Vector3(p.X - perp.X, yr, p.Z - perp.Z);
            tr[i] = new Vector3(p.X - perp.X, yr + h, p.Z - perp.Z);
        }
        Color cap = spec.Color.Lightened(0.10f);
        for (int i = 0; i < m - 1; i++)
        {
            // Две вертикальные грани + крышка (CullMode выключен).
            acc.Tri(bl[i], Vector3.Up, bl[i + 1], Vector3.Up,
                tl[i + 1], Vector3.Up, spec.Color);
            acc.Tri(bl[i], Vector3.Up, tl[i + 1], Vector3.Up,
                tl[i], Vector3.Up, spec.Color);
            acc.Tri(br[i], Vector3.Up, br[i + 1], Vector3.Up,
                tr[i + 1], Vector3.Up, spec.Color);
            acc.Tri(br[i], Vector3.Up, tr[i + 1], Vector3.Up,
                tr[i], Vector3.Up, spec.Color);
            acc.Tri(tl[i], Vector3.Up, tl[i + 1], Vector3.Up,
                tr[i + 1], Vector3.Up, cap);
            acc.Tri(tl[i], Vector3.Up, tr[i + 1], Vector3.Up,
                tr[i], Vector3.Up, cap);
        }

        if (spec.Posts)
        {
            // Столбы по накопленной длине, чуть выше полотна.
            double cum = 0, nextPost = 0;
            for (int i = 0; i + 1 < m; i++)
            {
                double seg = new Vector2(pts[i + 1].X, pts[i + 1].Z)
                    .DistanceTo(new Vector2(pts[i].X, pts[i].Z));
                while (nextPost <= cum + seg)
                {
                    double t = seg > 1e-6 ? (nextPost - cum) / seg : 0;
                    var pp = Lerp(pts[i], pts[i + 1], (float)t);
                    EmitPost(pp, grid, spec, acc);
                    nextPost += BarrierSpec.PostSpacing;
                }
                cum += seg;
            }
            EmitPost(pts[^1], grid, spec, acc);
        }
    }

    private static void EmitPost(Vector3 p, TerrainData grid,
        BarrierSpec.Spec spec, Acc acc)
    {
        float s = BarrierSpec.PostSide / 2f;
        float baseY = grid.SampleClamped(p.X, p.Z);
        float topY = baseY + spec.Height + BarrierSpec.PostExtra;
        var col = spec.Color.Darkened(0.2f);
        foreach (var (dx, dz) in new[] { (s, 0f), (-s, 0f), (0f, s), (0f, -s) })
        {
            var a = new Vector3(p.X + dx, baseY, p.Z + dz);
            var b = new Vector3(p.X + dx, topY, p.Z + dz);
            var c = new Vector3(p.X - dx, topY, p.Z - dz);
            var d = new Vector3(p.X - dx, baseY, p.Z - dz);
            acc.Tri(a, Vector3.Up, b, Vector3.Up, c, Vector3.Up, col);
            acc.Tri(a, Vector3.Up, c, Vector3.Up, d, Vector3.Up, col);
        }
    }

    // ------------------------------------------------------------------
    // Вода: плоские полигоны (в т.ч. мультиполигоны с дырками)
    // ------------------------------------------------------------------

    private static readonly Color WaterAreaColor = new(0.22f, 0.40f, 0.60f);

    private static void BuildWaterArea(List<P2> outer, List<List<P2>> holes,
        TerrainData grid, Acc acc, Result res, float liftOffset = WaterLiftLevel)
    {
        if (outer.Count < 3) return;

        // v0.42 (регион Сергиев Посад): вода полигона следует рельефу —
        // реки на склонах текут вниз. Прежний «плоский минимум берега»
        // топил водоёмы: на косогорах зеркало оставалось у нижней точки.
        // Морская поверхность (coastline) — отдельный путь, плоская.
        var tris = PolyMath.Triangulate(outer, holes, out var verts);
        int n = verts.Count;
        var ys = new float[n];
        for (int i = 0; i < n; i++)
        {
            float gy = grid.SampleClamped((float)verts[i].X, (float)verts[i].Z)
                + liftOffset;
            // Подземные водоёмы (layer < 0 / culvert / underground) не задираем до SeaLevelY.
            ys[i] = liftOffset < 0f ? gy : Math.Max(gy, SeaLevelY);
        }
        if (tris.Count == 0 || TriangulationIsBad(outer, holes, tris, verts, "wat"))
        {
            res.TriFallbacks++;
            if (System.Environment.GetEnvironmentVariable("GOR_DUMP_BAD") == "1")
                GD.Print($"[fallback-wat] кольцо {outer.Count}в");

            FanFallback(outer, grid, WaterAreaColor, acc);
        }
        else
        {
            EmitFlatTris(tris, verts, ys, WaterAreaColor, acc);
        }

        res.WaterCount++;
    }

    private static bool IsWaterArea(Dictionary<string, string> tags) =>
        (tags.TryGetValue("natural", out string n) && n == "water") ||
        tags.ContainsKey("water") ||
        (tags.TryGetValue("landuse", out string l) &&
         (l == "reservoir" || l == "basin"));

    // ------------------------------------------------------------------
    // Landuse/natural/leisure: полигоны по рельефу (v0.6; раньше была
    // растровая заливка клетками 30 м — диагональные границы «лестницей»).
    // ------------------------------------------------------------------

    /// <summary>Роль отношения-мультиполигона (v0.45.0, Ф10.2): какой
    /// диспетчер получает outer-кольца. None — МП не красим (place=*,
    /// landuse=industrial/residential — как way-ветка).</summary>
    internal enum AreaRelKind { None, Building, Bridge, Water, Parking, Aeroway, Paving, Landuse }

    /// <summary>Классификатор тегов МП: приоритет building &gt; water &gt;
    /// parking &gt; aeroway &gt; area:highway &gt; landuse. Чистая функция
    /// для selftest.</summary>
    internal static AreaRelKind ClassifyAreaRel(Dictionary<string, string> tags)
    {
        if (tags == null) return AreaRelKind.None;
        if (tags.ContainsKey("building") || tags.ContainsKey("building:part"))
            return AreaRelKind.Building;
        if (tags.TryGetValue("man_made", out string mmBr) && mmBr == "bridge")
            return AreaRelKind.Bridge;
        if (IsWaterArea(tags) ||
            (tags.TryGetValue("waterway", out string wwb) && wwb == "riverbank"))
            return AreaRelKind.Water;
        if (tags.TryGetValue("amenity", out string amR) && amR == "parking" &&
            tags.GetValueOrDefault("location", "") != "underground")
            return AreaRelKind.Parking;
        if (tags.ContainsKey("aeroway")) return AreaRelKind.Aeroway;
        if (tags.TryGetValue("area:highway", out string ahR) &&
            ahR is "footway" or "pedestrian" or "path" or "cycleway" or "steps")
            return AreaRelKind.Paving;
        if (LanduseStyle(tags, out _)) return AreaRelKind.Landuse;
        return AreaRelKind.None;
    }

    /// <summary>Рендерим полигон местности только для природных зон, пляжей и спорта;
    /// остальные (residential, industrial, commercial и др.) обрабатываются в StoreLanduseRing/EmitLanduseInventory без покраски.</summary>
    internal static bool ShouldRenderLanduse(Dictionary<string, string> tags)
    {
        if (tags == null) return false;
        if (tags.ContainsKey("natural")) return true;
        if (tags.TryGetValue("leisure", out string le))
        {
            return le is "park" or "garden" or "pitch" or "playground" or "track"
                or "stadium" or "golf_course" or "recreation_ground"
                or "bleachers" or "fitness_station" or "fitness_centre"
                or "sports_centre" or "water_park" or "beach_resort" or "resort";
        }
        if (tags.TryGetValue("landuse", out string lu))
        {
            return lu is "forest" or "grass" or "meadow" or "village_green"
                or "recreation_ground" or "plant_nursery";
        }
        return false;
    }

    internal static bool LanduseStyle(Dictionary<string, string> tags, out Color col)
    {
        col = default;
        string v = null;
        if (tags.TryGetValue("landuse", out string lu)) v = lu;
        else if (tags.TryGetValue("natural", out string na)) v = na;
        else if (tags.TryGetValue("leisure", out string le))
            v = le;   // v0.13: все leisure (garden/pitch/playground/track/…)
        if (v == null) return false;

        col = v switch
        {
            "forest" or "wood" => new Color(0.13f, 0.32f, 0.12f),
            "scrub" => new Color(0.30f, 0.42f, 0.18f),
            "grass" or "meadow" or "grassland" or "park" or "village_green"
                or "golf_course" => new Color(0.45f, 0.60f, 0.28f),
            "farmland" or "farm" or "orchard" or "vineyard" or "allotments"
                => new Color(0.62f, 0.58f, 0.30f),
            "heath" => new Color(0.55f, 0.50f, 0.28f),
            "cemetery" => new Color(0.35f, 0.45f, 0.32f),
            "quarry" => new Color(0.55f, 0.50f, 0.45f),
            "sand" or "beach" => new Color(0.78f, 0.72f, 0.55f),
            "bare_rock" or "scree" or "shingle" => new Color(0.55f, 0.53f, 0.50f),
            "wetland" or "marsh" => new Color(0.35f, 0.45f, 0.35f),
            "glacier" or "snow" => new Color(0.86f, 0.89f, 0.93f),
            "mud" => new Color(0.42f, 0.37f, 0.30f),
            // v0.13 (Ф1.3): объекты отдыха и спорта Ейска.
            "garden" => new Color(0.40f, 0.52f, 0.25f),
            "flowerbed" => new Color(0.62f, 0.28f, 0.30f),
            "recreation_ground" => new Color(0.45f, 0.60f, 0.28f),
            "brownfield" => new Color(0.46f, 0.42f, 0.36f),
            "military" => new Color(0.52f, 0.52f, 0.48f),
            // Ф16.4/WP-B: зонирование кварталов — подложки застройки
            "residential" => new Color(0.58f, 0.54f, 0.47f),
            "commercial" or "retail" => new Color(0.53f, 0.54f, 0.56f),
            "industrial" => new Color(0.48f, 0.45f, 0.42f),
            "garages" => new Color(0.55f, 0.52f, 0.48f),
            "construction" => new Color(0.60f, 0.53f, 0.42f),
            "religious" => new Color(0.58f, 0.56f, 0.52f),
            "institutional" => new Color(0.55f, 0.55f, 0.53f),
            "plant_nursery" => new Color(0.40f, 0.50f, 0.28f),
            "pitch" => PitchColor(tags),
            "playground" => new Color(0.66f, 0.50f, 0.32f),
            "track" => new Color(0.70f, 0.42f, 0.30f),
            "stadium" => new Color(0.44f, 0.50f, 0.34f),
            "bleachers" or "bandstand" or "fitness_station" or
            "fitness_centre" or "sports_centre" or "outdoor_seating" or
            "water_park" or "beach_resort" or "resort" =>
                new Color(0.58f, 0.55f, 0.50f),
            _ => default, // неизвестное не красим
        };
        return col != default;
    }

    // ------------------------------------------------------------------
    // Ф16.4/WP-B: инвентарь зон landuse — гаражные сетки, стройплощадки,
    // торговые павильоны в коммерческих зонах, пром-объекты.
    // ------------------------------------------------------------------
    private static void EmitLanduseInventory(Dictionary<string, string> tags,
        long id, List<P2> ring, TerrainData grid, Acc acc, Result res)
    {
        string lu = tags.GetValueOrDefault("landuse");
        string le = tags.GetValueOrDefault("leisure");
        bool caravan = le == "caravan_site";
        if (!caravan &&
            lu is not ("garages" or "construction" or "commercial"
                or "retail" or "industrial"))
            return;
        double minX = 1e18, minZ = 1e18, maxX = -1e18, maxZ = -1e18;
        foreach (var p in ring)
        {
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Z < minZ) minZ = p.Z;
            if (p.Z > maxZ) maxZ = p.Z;
        }

        if (caravan)
        {
            // автокемпинг: 1–3 прицепа-дачи рядком по хешу
            if (ObjLoader.Get("beach/caravan_trailer") == null) return;
            double areaC = Math.Abs(PolyMath.Shoelace(ring)) / 2.0;
            if (areaC < 200) return;
            int wantC = Math.Clamp((int)(areaC / 2500) + 1, 1, 3);
            var alongC = new Vector2(1, 0);
            for (int c = 0; c < wantC; c++)
            {
                float fx = (float)(minX + (maxX - minX) *
                    (0.3f + 0.18f * c) * (0.9f + 0.1f * Hash01(id + c, 82)));
                float fz = (float)(minZ + (maxZ - minZ) *
                    Hash01(id * 3 + c, 83));
                if (!PolyMath.PointInRing(new P2(fx, fz), ring)) continue;
                float gyC = grid.SampleClamped(fx, fz);
                var tC = Transform3D.Identity
                    .Rotated(Vector3.Up,
                        MathF.Atan2(-alongC.Y, alongC.X))
                    .Translated(new Vector3(fx, gyC - 0.05f, fz));
                EmitObj(acc, "beach/caravan_trailer", tC);
            }
            return;
        }

        if (lu == "garages")
        {
            // сетка гаражных боксов 3.4×5.6×2.4 м, шаг 7×6.2 м, ориентация
            // рядов по хешу полигона; 12% ячеек пустые (проезды)
            acc.SetMaterial("buildingwall/metal");
            float yawG = Hash01(id, 34) < 0.5f ? 0f : MathF.PI / 2f;
            var dirG = Vector3.Forward.Rotated(Vector3.Up, yawG);
            int placed = 0;
            for (float gx = (float)minX + 3.5f; gx < maxX; gx += 7f)
                for (float gz = (float)minZ + 3.1f; gz < maxZ; gz += 6.2f)
                {
                    if (placed >= 120) return;
                    float jx = gx + (Hash01(id ^ (long)gx, 31) - 0.5f) * 0.7f;
                    float jz = gz + (Hash01(id ^ (long)gz, 32) - 0.5f) * 0.6f;
                    if (!PolyMath.PointInRing(new P2(jx, jz), ring)) continue;
                    if (Hash01(id ^ (long)(jx * 7 + jz * 13), 33) < 0.12f)
                        continue;
                    float gyG = grid.SampleClamped(jx, jz);
                    EmitBox(acc, new Vector3(jx, gyG, jz), dirG, 5.6f, 3.4f,
                        2.4f, gyG,
                        new Color(0.70f + 0.08f * Hash01(id ^ (long)jx, 35),
                            0.68f, 0.64f));
                    placed++;
                }
            return;
        }

        if (lu == "construction")
        {
            // стройка: сетчатый забор по периметру (плита — сама подложка)
            var fsp = BarrierSpec.Parse(new Dictionary<string, string>
            {
                ["barrier"] = "fence",
                ["fence_type"] = "chain_link",
            });
            var fpts = new List<Vector3>(ring.Count + 1);
            foreach (var p in ring)
                fpts.Add(new Vector3((float)p.X, 0, (float)p.Z));
            if (fpts.Count > 2)
                fpts.Add(fpts[0]);   // замкнуть контур
            acc.SetMaterial(fsp.MatKey == null
                ? null : "barriersurface/" + fsp.MatKey);
            BuildBarrierRun(fpts, fsp, grid, acc);
            return;
        }

        // коммерция: 1–2 торговых павильона-киоска на пустых местах;
        // промзона: дизель-генератор / РТП-будка по хешу
        string model = lu == "industrial"
            ? (Hash01(id, 41) < 0.5f
                ? "infra/genset_container" : "infra/switchgear_box")
            : "amenity/kiosk_retail";
        if (ObjLoader.Get(model) == null) return;
        double area = Math.Abs(PolyMath.Shoelace(ring)) / 2.0;
        if (area < 400) return;   // павильоны — только на крупных лотах
        int want = area > 3000 ? 2 : 1;
        int placedInv = 0;
        for (int t = 0; t < 14 && placedInv < want; t++)
        {
            float fx = (float)(minX + (maxX - minX) * Hash01(id * 7 + t, 43));
            float fz = (float)(minZ + (maxZ - minZ) * Hash01(id * 11 + t, 44));
            if (!PolyMath.PointInRing(new P2(fx, fz), ring)) continue;
            float gyI = grid.SampleClamped(fx, fz);
            var tI = Transform3D.Identity
                .Rotated(Vector3.Up, Hash01(id + t, 45) * MathF.Tau)
                .Translated(new Vector3(fx, gyI - 0.05f, fz));
            EmitObj(acc, model, tI);
            placedInv++;
        }
    }

    // ------------------------------------------------------------------
    // Ф16.4/WP-C: военные и портовые площадки — плац с разметкой, полоса
    // препятствий, тир, КПП, базы, верфи, причальные стенки.
    // true — теги обработаны веткой.
    // ------------------------------------------------------------------
    private static bool EmitMilitaryArea(Dictionary<string, string> tags,
        long id, double[][] geom, OsmGeoFrame frame, float extent,
        TerrainData grid, Acc lAcc, Acc barAcc, Result res)
    {
        string mil = tags.GetValueOrDefault("military");
        string mmW = tags.GetValueOrDefault("man_made");
        string wby = tags.GetValueOrDefault("waterway");
        bool isQuay = mmW == "quay";
        if (mil == null && !isQuay && wby != "boatyard") return false;
        bool closed = geom.Length >= 4 &&
            geom[0][0] == geom[^1][0] && geom[0][1] == geom[^1][1];

        if (isQuay)
        {
            // причальная стенка: бетонная лента вдоль линии + кнехты
            var fspQ = BarrierSpec.Parse(new Dictionary<string, string>
                { ["barrier"] = "jersey_barrier" });
            barAcc.SetMaterial(fspQ.MatKey == null
                ? null : "barriersurface/" + fspQ.MatKey);
            int sQ = barAcc.VertCount;
            var runsQ = ClipToWorldRuns(geom, frame, extent);
            int vQ = 0;
            foreach (var run in runsQ)
            {
                BuildBarrierRun(run, fspQ, grid, barAcc);
                // кнехты — на каждой 3-й вершине линии
                for (int i = 0; i < run.Count; i += 3, vQ++)
                {
                    if (ObjLoader.Get("port/mooring_bollard") == null) break;
                    Vector3 pq = run[i];
                    float gyQ = grid.SampleClamped(pq.X, pq.Z);
                    var tQ = Transform3D.Identity
                        .Rotated(Vector3.Up, Hash01(id + i, 51) * MathF.Tau)
                        .Translated(new Vector3(pq.X, gyQ - 0.05f, pq.Z));
                    EmitObj(barAcc, "port/mooring_bollard", tQ);
                }
            }
            Record(res, barAcc, sQ, 4, "way", id, tags, "quay");
            res.BarrierCount++;
            return true;
        }

        if (!closed) return mil != null;   // военная линия — перехвачено
        var ringM = PolygonToWorld(geom, frame, extent, res, out bool fullM);
        if (ringM == null || ringM.Count < 3) return true;
        double minX = 1e18, minZ = 1e18, maxX = -1e18, maxZ = -1e18;
        foreach (var p in ringM)
        {
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Z < minZ) minZ = p.Z;
            if (p.Z > maxZ) maxZ = p.Z;
        }
        float cxM = (float)((minX + maxX) / 2);
        float czM = (float)((minZ + maxZ) / 2);

        if (mil == "parade_ground")
        {
            // плац: бетонная плита + белые полосы «строя»
            int sPL = lAcc.VertCount;
            BuildAreaPolygon(ringM, null, grid, new Color(0.47f, 0.47f, 0.46f),
                lAcc, res);
            double longX = maxX - minX, longZ = maxZ - minZ;
            var across = longX >= longZ
                ? new Vector2(0, 1) : new Vector2(1, 0);
            var along = new Vector2(-across.Y, across.X);
            float lenS = (float)Math.Max(longX, longZ) * 0.6f;
            lAcc.SetMaterial("roadsurface/markings");
            for (int sQ = 0; sQ < 6; sQ++)
            {
                float off = (sQ - 2.5f) * 3f;
                float px = cxM + across.X * off, pz = czM + across.Y * off;
                EmitFlatQuad(lAcc, px, pz, along, lenS, 0.24f, grid,
                    new Color(0.9f, 0.9f, 0.88f), LanduseLiftLevel + 0.04f);
            }
            lAcc.SetMaterial(null);
            Record(res, lAcc, sPL, 3, "way", id, tags, "military");
            return true;
        }

        // верфь/стапель: кильблоки (пары) под корпус на слипе
        if (wby == "boatyard")
        {
            Place("port/keel_blocks", 1, true);
            Place("port/keel_blocks", 2, Hash01(id, 66) < 0.7f);
            Place("port/keel_blocks", 3, Hash01(id, 67) < 0.4f);
            return true;
        }

        // точки инвентаря внутри полигона: jitter по хешу, PointInRing
        void PointIn(long salt, out float fx, out float fz)
        {
            fx = (float)(minX + (maxX - minX) * Hash01(id * 7 + salt, 61));
            fz = (float)(minZ + (maxZ - minZ) * Hash01(id * 11 + salt, 62));
            if (!PolyMath.PointInRing(new P2(fx, fz), ringM))
            { fx = cxM; fz = czM; }
            float gy0 = grid.SampleClamped(fx, fz);
            if (gy0 < -0.5f) { fx = cxM; fz = czM; }
        }
        void Place(string model, long salt, bool okToPlace)
        {
            if (!okToPlace || ObjLoader.Get(model) == null) return;
            PointIn(salt, out float fx, out float fz);
            float gyP = grid.SampleClamped(fx, fz);
            var tP = Transform3D.Identity
                .Rotated(Vector3.Up, Hash01(id + salt, 63) * MathF.Tau)
                .Translated(new Vector3(fx, gyP - 0.05f, fz));
            EmitObj(barAcc, model, tP);
        }

        switch (mil)
        {
            case "obstacle_course":
                // полоса препятствий: стенка-бревно-сетка, два круга
                Place("park/obstacle_wall", 1, true);
                Place("park/obstacle_log", 2, true);
                Place("park/obstacle_net", 3, true);
                Place("park/obstacle_wall", 4, true);
                Place("park/obstacle_log", 5, true);
                Place("park/obstacle_net", 6, true);
                break;
            case "range":
                // тир: земляной вал (подложка серо-бурая) + мишени + вышка
                int sRG = lAcc.VertCount;
                BuildAreaPolygon(ringM, null, grid,
                    new Color(0.52f, 0.47f, 0.38f), lAcc, res);
                Record(res, lAcc, sRG, 3, "way", id, tags, "military");
                Place("industry/target_board", 1, true);
                Place("industry/target_board", 2, true);
                Place("industry/watchtower", 3, true);
                break;
            case "checkpoint":
                // КПП: будка + шлагбаум + пара блоков
                Place("infra/guard_booth", 1, true);
                Place("infra/lift_gate", 2, true);
                Place("infra/block_barrier", 3, true);
                Place("infra/block_barrier", 4, Hash01(id, 64) < 0.6f);
                break;
            case "base" or "training_area" or "barracks" or "naval_base"
                or "dump" or "depot" or "airfield":
                // военный городок/склад/депо: сетка по периметру +
                // вышки + будка охраны
                var fspM = BarrierSpec.Parse(new Dictionary<string, string>
                {
                    ["barrier"] = "fence",
                    ["fence_type"] = "chain_link",
                });
                int sFM = barAcc.VertCount;
                var rpts = new List<Vector3>(ringM.Count + 1);
                foreach (var p in ringM)
                    rpts.Add(new Vector3((float)p.X, 0, (float)p.Z));
                if (rpts.Count > 2) rpts.Add(rpts[0]);
                barAcc.SetMaterial(fspM.MatKey == null
                    ? null : "barriersurface/" + fspM.MatKey);
                BuildBarrierRun(rpts, fspM, grid, barAcc);
                Record(res, barAcc, sFM, 4, "way", id, tags, "military");
                Place("industry/watchtower", 1, true);
                Place("industry/watchtower", 2, Hash01(id, 65) < 0.6f);
                Place("infra/guard_booth", 3, true);
                break;
            default:
                break;
        }
        return true;
    }

    private const float LanduseStep = 30f;      // шаг уплотнения рёбер, м
    private const int MaxLanduseRingVerts = 5000;

    /// <summary>
    /// Полигон landuse как меш: рёбра уплотняются (Densify), вершины
    /// опускаются на рельеф (+lift), триангуляция earcut. Границы — прямые
    /// линии (точки уплотнения лежат на ребре), поверхность следует рельефу.
    /// </summary>
    private static void BuildAreaPolygon(List<P2> outer, List<List<P2>> holes,
        TerrainData grid, Color col, Acc acc, Result res, float lift = LanduseLiftLevel)
    {
        if (outer.Count < 3) return;
        double area = Math.Abs(PolyMath.Shoelace(outer)) / 2.0;
        if (area < 50.0) return;

        List<P2> Dense(List<P2> ring)
        {
            double perim = 0;
            for (int i = 0; i < ring.Count; i++)
            {
                P2 a = ring[i], b = ring[(i + 1) % ring.Count];
                perim += Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Z - a.Z) * (b.Z - a.Z));
            }
            double step = Math.Max(LanduseStep, perim / MaxLanduseRingVerts);
            return PolyMath.Densify(ring, step);
        }

        var denseOuter = Dense(outer);
        var denseHoles = holes?.Select(Dense).ToList();
        Vector3 Sampled(P2 p) => new(
            (float)p.X, grid.SampleClamped((float)p.X, (float)p.Z) + lift, (float)p.Z);

        var tris = PolyMath.Triangulate(denseOuter, denseHoles, out var verts);
        bool bad = tris.Count == 0 || TriangulationIsBad(denseOuter, denseHoles, tris, verts, "lnd");
        if (bad)
        {
            res.TriFallbacks++;
            if (System.Environment.GetEnvironmentVariable("GOR_DUMP_BAD") == "1")
                GD.Print($"[fallback-lnd] плотное кольцо {denseOuter.Count}в");
            for (int i = 1; i + 1 < denseOuter.Count; i++)
                acc.TriUp(Sampled(denseOuter[0]), Sampled(denseOuter[i]),
                    Sampled(denseOuter[i + 1]), col);
        }
        else
        {
            for (int t = 0; t + 2 < tris.Count; t += 3)
            {
                P2 a = verts[tris[t]], b = verts[tris[t + 1]], c = verts[tris[t + 2]];
                acc.TriUp(Sampled(a), Sampled(b), Sampled(c), col);
            }
        }

        res.LanduseCount++;
    }

    // ------------------------------------------------------------------
    // Фаза 1 (v0.13): ЖД, море, парковки, точечные барьеры.
    // ------------------------------------------------------------------

    private static readonly Color BallastColor = new(0.46f, 0.44f, 0.41f);
    private static readonly Color DisusedBallastColor = new(0.42f, 0.46f, 0.34f);
    private static readonly Color PlatformColor = new(0.62f, 0.62f, 0.60f);
    private static readonly Color TurntableColor = new(0.38f, 0.39f, 0.41f);
    private static readonly Color SeaColor = new(0.07f, 0.17f, 0.34f);
    private static readonly Color ParkingColor = new(0.30f, 0.30f, 0.33f);
    private static readonly Color ParkingLineColor = new(0.85f, 0.85f, 0.82f);
    private const float SeaLevelY = 0.15f;

    private static readonly Color GateMetal = new(0.42f, 0.43f, 0.46f);
    private static readonly Color LiftGateColor = new(0.72f, 0.26f, 0.20f);
    private static readonly Color BollardColor = new(0.50f, 0.50f, 0.52f);
    private static readonly Color BlockColor = new(0.65f, 0.63f, 0.60f);

    /// <summary>Цвет спортплощадки по sport=*.</summary>
    private static Color PitchColor(Dictionary<string, string> tags)
    {
        return tags.GetValueOrDefault("sport", "multi") switch
        {
            "soccer" or "football" => new Color(0.30f, 0.52f, 0.20f),
            "basketball" => new Color(0.66f, 0.42f, 0.28f),
            "tennis" or "volleyball" => new Color(0.72f, 0.55f, 0.35f),
            "running" or "athletics" => new Color(0.72f, 0.42f, 0.30f),
            "shooting" or "chess" => new Color(0.55f, 0.55f, 0.52f),
            _ => new Color(0.34f, 0.50f, 0.24f),
        };
    }

    private static double[][] EnsureClosed(double[][] geo)
    {
        if (geo.Length >= 3 && (geo[0][0] != geo[^1][0] ||
                                geo[0][1] != geo[^1][1]))
        {
            var closed = new double[geo.Length + 1][];
            Array.Copy(geo, closed, geo.Length);
            closed[^1] = geo[0];
            return closed;
        }
        return geo;
    }

    private static float MinTerrainY(List<P2> ring, TerrainData grid)
    {
        float y = float.MaxValue;
        foreach (var p in ring)
            y = Math.Min(y, grid.SampleClamped((float)p.X, (float)p.Z));
        return y == float.MaxValue ? 0f : y;
    }

    /// <summary>Плоский полигон на заданной абсолютной высоте: бассейны,
    /// платформы, парковки, море. asWater — счётчик воды.</summary>
    private static void BuildFlatArea(List<P2> ring, TerrainData grid,
        Acc acc, Color col, float y, Result res, bool asWater)
    {
        if (ring.Count < 3) return;
        var tris = PolyMath.Triangulate(ring, null, out var verts);
        if (tris.Count == 0 || TriangulationIsBad(ring, null, tris, verts, "flat"))
        {
            res.TriFallbacks++;
            FanFallback(ring, y, col, acc);
        }
        else
        {
            EmitFlatTris(tris, verts, y, col, acc);
        }
        if (asWater) res.WaterCount++;
    }

    /// <summary>Ф11.3: бетонная колонна опоры эстакады от рельефа (−1.5 м) до низа балки.</summary>
    private static void EmitBridgePier(Acc acc, float cx, float cz, float topY,
        float half, TerrainData grid, Color col, Result res)
    {
        float gy = grid.SampleClamped(cx, cz);
        if (topY - gy < 1.8f) return;
        float botY = gy - 1.5f;
        var p0 = new Vector3(cx - half, botY, cz - half);
        var p1 = new Vector3(cx + half, botY, cz - half);
        var p2 = new Vector3(cx + half, botY, cz + half);
        var p3 = new Vector3(cx - half, botY, cz + half);
        var q0 = new Vector3(cx - half, topY, cz - half);
        var q1 = new Vector3(cx + half, topY, cz - half);
        var q2 = new Vector3(cx + half, topY, cz + half);
        var q3 = new Vector3(cx - half, topY, cz + half);
        void Face(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 n)
        {
            acc.Tri(a, n, b, n, c, n, col);
            acc.Tri(a, n, c, n, d, n, col);
        }
        Face(p0, p1, q1, q0, new Vector3(0, 0, -1));
        Face(p1, p2, q2, q1, new Vector3(1, 0, 0));
        Face(p2, p3, q3, q2, new Vector3(0, 0, 1));
        Face(p3, p0, q0, q3, new Vector3(-1, 0, 0));
        res.BridgePiers++;
    }

    /// <summary>Ф11.3: полигон/мультиполигон man_made=bridge — бетонный настил
    /// с боковым бортом и перилами на высоте layer (мост «Багратион» и др.).</summary>
    private static void EmitBridgePolygon(Dictionary<string, string> tags,
        List<P2> outer, List<List<P2>> holes, TerrainData grid,
        Acc rAcc, Acc barAcc, Result res)
    {
        if (outer == null || outer.Count < 3) return;
        int lay = 1;
        if (tags != null && tags.TryGetValue("layer", out string layS) &&
            int.TryParse(layS, out int lv))
            lay = Math.Max(1, lv);
        float clearance = BridgeClearance(lay);
        float minY = float.MaxValue, sumY = 0f;
        foreach (var pt in outer)
        {
            float gy = grid.SampleClamped((float)pt.X, (float)pt.Z);
            if (gy < minY) minY = gy;
            sumY += gy;
        }
        float avgY = sumY / outer.Count;
        float deckY = MathF.Max(avgY + 0.8f, minY + clearance);

        var deckCol = new Color(0.74f, 0.74f, 0.72f);
        rAcc.SetMaterial("roadsurface/concrete");
        var tris = PolyMath.Triangulate(outer, holes, out var verts);
        if (tris.Count == 0 || TriangulationIsBad(outer, holes, tris, verts, "bridge_poly"))
        {
            res.TriFallbacks++;
            FanFallback(outer, deckY, deckCol, rAcc);
        }
        else
        {
            EmitFlatTris(tris, verts, deckY, deckCol, rAcc);
        }
        rAcc.SetMaterial(null);

        // Боковая бетонная балка + парапет по внешнему контуру
        barAcc.SetMaterial("barriersurface/concrete");
        var sideCol = new Color(0.66f, 0.66f, 0.64f);
        float yBot = deckY - 0.85f;
        float yTop = deckY + 0.85f;
        for (int i = 0; i < outer.Count; i++)
        {
            var a = outer[i];
            var b = outer[(i + 1) % outer.Count];
            var a1 = new Vector3((float)a.X, yBot, (float)a.Z);
            var b1 = new Vector3((float)b.X, yBot, (float)b.Z);
            var a2 = new Vector3((float)a.X, yTop, (float)a.Z);
            var b2 = new Vector3((float)b.X, yTop, (float)b.Z);
            barAcc.Tri(a1, Vector3.Up, b1, Vector3.Up, b2, Vector3.Up, sideCol);
            barAcc.Tri(a1, Vector3.Up, b2, Vector3.Up, a2, Vector3.Up, sideCol);
        }
        barAcc.SetMaterial(null);
        res.BridgePolygons++;
    }

    // v0.45.0 (Ф10.2): диспетчеры outer-колец мультиполигонов —
    // переиспользуют way-ветки (парковка Ф1.3, аэродром v0.44,
    // landuse/фото-песок v0.38).

    /// <summary>МП amenity=parking: асфальт + разметка мест, как
    /// way-парковки; при inner-дырках разметку не ставим (слоты
    /// попали бы в дырку — BuildFlatArea одно-кольцевой).</summary>
    private static void EmitAreaParking(List<P2> outer, List<List<P2>> holes,
        TerrainData grid, Acc acc, Result res)
    {
        if (outer.Count < 3) return;
        acc.SetMaterial("roadsurface/asphalt");
        BuildFlatArea(outer, grid, acc, ParkingColor,
            MinTerrainY(outer, grid) + 0.50f, res, false);
        acc.SetMaterial(null);
        if (holes == null || holes.Count == 0)
            BuildParkingMarkings(outer, grid, acc);
        res.ParkingCount++;
    }

    /// <summary>МП aeroway: перрон / ВПП с area=yes через AerowaySpec
    /// (материал surface + цвет + клиренс lift, как way-ветка v0.44);
    /// линейные рулёжки/ВПП в отношениях не бывают.</summary>
    private static void EmitAreaAeroway(Dictionary<string, string> tags,
        List<P2> outer, TerrainData grid, Acc acc, Result res)
    {
        if (outer.Count < 3) return;
        var asp = AerowaySpec.Parse(tags);
        if (asp.Kind != AerowaySpec.Kind.Apron &&
            !(asp.Kind == AerowaySpec.Kind.Runway &&
              tags.GetValueOrDefault("area") == "yes"))
            return;
        acc.SetMaterial("roadsurface/" + asp.SurfaceKey);
        BuildFlatArea(outer, grid, acc, asp.SurfaceColor,
            MinTerrainY(outer, grid) + asp.Lift, res, false);
        acc.SetMaterial(null);
        res.AerowayCount++;
    }

    /// <summary>МП area:highway («плиточные» площади — привокзальная
    /// и Соборная в Ейске): мощение по surface=* (asphalt/cobblestone/
    /// concrete, дефолт paving), поверхность следует рельефу, дырки
    /// (проезды/острова) вырезаются.</summary>
    private static void EmitAreaPaving(Dictionary<string, string> tags,
        List<P2> outer, List<List<P2>> holes, TerrainData grid,
        Acc acc, Result res)
    {
        if (outer.Count < 3) return;
        string mat = tags.TryGetValue("surface", out string sf) && sf != null
            ? sf switch
            {
                "asphalt" => "roadsurface/asphalt",
                "cobblestone" or "paving_stones" or "sett" =>
                    "roadsurface/cobblestone",
                "concrete" or "concrete:plates" => "roadsurface/concrete",
                _ => "roadsurface/paving",
            }
            : "roadsurface/paving";
        acc.SetMaterial(mat);
        int rlLay1 = ParseLayer(tags);
        BuildAreaPolygon(outer, holes, grid, new Color(1f, 1f, 1f), acc, res,
            rlLay1 < 0 ? UndergroundDepth(rlLay1) : LanduseLiftLevel);
        acc.SetMaterial(null);
    }

    /// <summary>МП landuse/natural: фото-песок для пляжей (terrain/sand,
    /// как way-ветка v0.38, + лодки), иначе цвет LanduseStyle; дырки
    /// вырезаются BuildAreaPolygon.</summary>
    private static void EmitAreaLanduse(Dictionary<string, string> tags,
        List<P2> outer, List<List<P2>> holes, TerrainData grid,
        Acc barAcc, Acc acc, Result res, long relId)
    {
        LanduseStyle(tags, out Color col);
        bool sandy = (tags.TryGetValue("natural", out string natS) &&
                      natS is "sand" or "beach") ||
                     (tags.TryGetValue("landuse", out string luS) &&
                      luS == "sand");
        if (sandy)
        {
            acc.SetMaterial("terrain/sand");
            col = new Color(1f, 1f, 1f);
        }
        int rlLay2 = ParseLayer(tags);
        if (ShouldRenderLanduse(tags))
            BuildAreaPolygon(outer, holes, grid, col, acc, res,
                rlLay2 < 0 ? UndergroundDepth(rlLay2) : LanduseLiftLevel);
        if (sandy)
        {
            acc.SetMaterial(null);
            EmitBeachBoats(barAcc, outer, grid, relId, res);
        }
    }

    /// <summary>Лента без счётчиков Result — балласт и нити рельсов.</summary>
    private static void BuildRailBand(IList<Vector3> pts, float halfW,
        Color col, float lift, TerrainData grid, Acc acc)
    {
        int m = pts.Count;
        if (m < 2) return;
        var left = new Vector3[m];
        var right = new Vector3[m];
        for (int i = 0; i < m; i++)
        {
            Vector3 prev = pts[Math.Max(i - 1, 0)];
            Vector3 next = pts[Math.Min(i + 1, m - 1)];
            var dir = next - prev;
            if (dir.LengthSquared() < 1e-8f) dir = Vector3.Forward;
            dir = dir.Normalized();
            var perp = new Vector3(-dir.Z, 0, dir.X) * halfW;
            Vector3 p = pts[i];
            left[i] = new Vector3(p.X + perp.X,
                grid.SampleClamped(p.X + perp.X, p.Z + perp.Z) + lift,
                p.Z + perp.Z);
            right[i] = new Vector3(p.X - perp.X,
                grid.SampleClamped(p.X - perp.X, p.Z - perp.Z) + lift,
                p.Z - perp.Z);
        }
        for (int i = 0; i < m - 1; i++)
        {
            acc.TriUp(left[i], left[i + 1], right[i + 1], col);
            acc.TriUp(left[i], right[i + 1], right[i], col);
        }
    }

    /// <summary>ЖД-участок: балласт + две нити рельсов по колее.</summary>
    /// <summary>Бюджет шпал на всю сцену: 64 км путей при шаге 4 м ≈
    /// 16 тыс. шпал × 36 вершин ≈ 0.6 млн вершин — держим память в рамках
    /// песочницы (4 ГиБ, 10-км сцена 5.75M вершин). GOR_SLEEPER_BUDGET.</summary>
    private static int _sleeperBudget =
        System.Environment.GetEnvironmentVariable("GOR_SLEEPER_BUDGET") is string sb
            && int.TryParse(sb, out int sbv) ? sbv : 17000;

    /// <summary>Ф14.3: контактный провод трамвая/троллейбуса на высоте 5.6 м.</summary>
    private static void EmitTrolleyWire(List<Vector3> pts, TerrainData grid, Acc acc)
    {
        if (pts == null || pts.Count < 2) return;
        acc.SetMaterial(null);
        var wireCol = new Color(0.18f, 0.19f, 0.22f);
        const float wireH = 5.6f;
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var p0 = pts[i];
            var p1 = pts[i + 1];
            var a = new Vector3(p0.X, grid.SampleClamped(p0.X, p0.Z) + wireH, p0.Z);
            var b = new Vector3(p1.X, grid.SampleClamped(p1.X, p1.Z) + wireH, p1.Z);
            EmitBar(acc, a, b, 0.025f, wireCol);
        }
    }

    private static void BuildRailwayRun(List<Vector3> pts, RailwaySpec.Spec sp,
        TerrainData grid, Acc acc, int layer = 0)
    {
        int m = pts.Count;
        if (m < 2) return;
        bool tram = sp.Kind == RailwaySpec.Kind.Tram;
        float ballastLift = layer < 0
            ? UndergroundDepth(layer)
            : (sp.Kind == RailwaySpec.Kind.Disused ? 0.40f : sp.Lift);
        if (tram) acc.SetMaterial("roadsurface/sett");
        // v0.41 (заявка №5): активный балласт — фото-текстура без затемнения;
        // заброшка — прежний зелёно-бурый тон поверх dirt.
        var ballastCol = tram
            ? new Color(0.85f, 0.85f, 0.84f)
            : sp.Kind == RailwaySpec.Kind.Disused
                ? DisusedBallastColor : new Color(1f, 1f, 1f);
        BuildRailBand(pts, sp.BallastHalf, ballastCol, ballastLift, grid, acc);
        if (tram) acc.SetMaterial(null);
        if (sp.Kind == RailwaySpec.Kind.Disused) return;   // рельсы сняты

        bool mini = sp.Kind == RailwaySpec.Kind.Miniature;
        float sleeperLen = mini ? 1.1f : 2.7f;     // длина шпалы поперёк пути
        float sleeperAlong = mini ? 0.14f : 0.26f; // толщина вдоль пути
        float sleeperH = tram ? 0f : (mini ? 0.05f : 0.12f);
        float railH = tram ? 0.04f : (mini ? 0.05f : 0.15f);
        float step = mini ? 1.2f : 4.0f;           // шаг шпал (память сцены)
        float half = sp.Gauge / 2f;
        var sleeperCol = new Color(1f, 1f, 1f); // фото-шпалы, тон в текстуре
        var wireCol = new Color(0.20f, 0.21f, 0.23f);

        // --- шпалы: коробки по накопленной длине пути (у трамвая в мостовой шпал нет) ---
        if (!tram) {
        acc.SetMaterial("rail/sleeper"); // v0.41: фото-шпалы
        float carry = step * 0.5f;   // первая шпала не на самом краю
        for (int i = 1; i < m; i++)
        {
            var a = pts[i - 1];
            var ab = pts[i] - a; ab.Y = 0;
            float segLen = ab.Length();
            if (segLen < 1e-5f) continue;
            var dir = ab / segLen;
            float s = carry;
            while (s <= segLen && _sleeperBudget > 0)
            {
                var p = a + dir * s;
                float gy = grid.SampleClamped(p.X, p.Z) + ballastLift;
                EmitBox(acc, new Vector3(p.X, gy, p.Z), dir,
                    sleeperAlong, sleeperLen, sleeperH, gy, sleeperCol);
                _sleeperBudget--;
                s += step;
            }
            carry = s - segLen;
            if (_sleeperBudget <= 0) break;
        }
        }
        acc.SetMaterial(null);   // рельсы/опоры — чистый vertex color

        // --- рельсы: две нити 3D (стенки + верх) по полилинии ---
        float railBase = ballastLift + sleeperH;
        for (int side = -1; side <= 1; side += 2)
        {
            var rail = new List<Vector3>(m);
            for (int i = 0; i < m; i++)
            {
                Vector3 prev = pts[Math.Max(i - 1, 0)];
                Vector3 next = pts[Math.Min(i + 1, m - 1)];
                var dir = next - prev;
                if (dir.LengthSquared() < 1e-8f) dir = Vector3.Forward;
                dir = dir.Normalized();
                var perp = new Vector3(-dir.Z, 0, dir.X) * (side * half);
                rail.Add(new Vector3(pts[i].X + perp.X, 0, pts[i].Z + perp.Z));
            }
            EmitExtrudedStrip(rail, sp.RailWidth, railBase, railH, grid,
                RailwaySpec.Spec.RailColor, acc);
        }

        // --- электрификация: опоры + кронштейны + контактный провод ---
        // Рисуем только при railway:electrified=contact_line/… (по тегам;
        // у Ейска ветка в OSM не помечена — опор не будет, это данные).
        if (!sp.ContactLine || mini || layer < 0) return;
        EmitExtrudedStrip(new List<Vector3>(pts), 0.06f,
            ballastLift + 5.6f, 0.06f, grid, wireCol, acc);
        const float PoleStep = 45f;
        double cum = 0, nextPole = PoleStep * 0.5f;
        for (int i = 1; i < m; i++)
        {
            cum += pts[i].DistanceTo(pts[i - 1]);
            if (cum < nextPole) continue;
            nextPole = cum + PoleStep;
            var dir = pts[i] - pts[i - 1]; dir.Y = 0;
            if (dir.LengthSquared() < 1e-8f) continue;
            dir = dir.Normalized();
            var perp = new Vector3(-dir.Z, 0, dir.X);
            var pp = pts[i] + perp * (sp.BallastHalf + 0.6f);
            float gy = grid.SampleClamped(pp.X, pp.Z);
            EmitBox(acc, new Vector3(pp.X, gy, pp.Z), dir,
                0.16f, 0.16f, 6.9f, gy - 0.3f, GateMetal);
            var mid = pp - perp * 0.8f;   // кронштейн к оси пути
            EmitBox(acc, mid, perp, 1.7f, 0.09f, 0.09f, gy + 5.9f, GateMetal);
        }
    }

    /// <summary>Коробка, ориентированная по dir (вдоль), плоское основание
    /// на baseY. Шпалы, стойки и кронштейны контактной сети.</summary>
    private static void EmitBox(Acc acc, Vector3 center, Vector3 dir,
        float alongLen, float acrossLen, float height, float baseY, Color col)
    {
        dir.Y = 0;
        if (dir.LengthSquared() < 1e-8f) dir = Vector3.Forward;
        dir = dir.Normalized();
        var perp = new Vector3(-dir.Z, 0, dir.X);
        float al = alongLen / 2f, ac = acrossLen / 2f;
        var lo = new Vector3[4];
        var hi = new Vector3[4];
        var off = new (float a, float p)[]
            { (-al, -ac), (al, -ac), (al, ac), (-al, ac) };
        for (int k = 0; k < 4; k++)
        {
            var p = center + dir * off[k].a + perp * off[k].p;
            lo[k] = new Vector3(p.X, baseY, p.Z);
            hi[k] = new Vector3(p.X, baseY + height, p.Z);
        }
        for (int k = 0; k < 4; k++)
        {
            int k2 = (k + 1) % 4;
            acc.TriUpN(hi[k], hi[k2], lo[k2], col);
            acc.TriUpN(hi[k], lo[k2], lo[k], col);
        }
        acc.TriUp(hi[0], hi[1], hi[2], col);
        acc.TriUp(hi[0], hi[2], hi[3], col);
    }

    /// <summary>Лента-экструзия вдоль полилинии: левая стенка, верх, правая
    /// стенка. Основание — рельеф + baseLift (рельсы, контактный провод).</summary>
    private static void EmitExtrudedStrip(List<Vector3> pts, float width,
        float baseLift, float height, TerrainData grid, Color col, Acc acc)
    {
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            var dir = b - a; dir.Y = 0;
            if (dir.LengthSquared() < 1e-8f) continue;
            dir = dir.Normalized();
            var perp = new Vector3(-dir.Z, 0, dir.X) * (width / 2f);
            float ya = grid.SampleClamped(a.X, a.Z) + baseLift;
            float yb = grid.SampleClamped(b.X, b.Z) + baseLift;
            var aL = new Vector3(a.X + perp.X, ya, a.Z + perp.Z);
            var aR = new Vector3(a.X - perp.X, ya, a.Z - perp.Z);
            var bL = new Vector3(b.X + perp.X, yb, b.Z + perp.Z);
            var bR = new Vector3(b.X - perp.X, yb, b.Z - perp.Z);
            var aLt = aL + Vector3.Up * height;
            var bLt = bL + Vector3.Up * height;
            var aRt = aR + Vector3.Up * height;
            var bRt = bR + Vector3.Up * height;
            acc.TriUpN(aL, bL, bLt, col);
            acc.TriUpN(aL, bLt, aLt, col);
            acc.TriUpN(aR, bR, bRt, col);
            acc.TriUpN(aR, bRt, aRt, col);
            acc.TriUp(aLt, bLt, bRt, col);
            acc.TriUp(aLt, bRt, aRt, col);
        }
    }

    // --- море (Ф1.2) --------------------------------------------------

    private sealed class CoastPiece
    {
        public List<P2> Pts;
        public long FirstId, LastId;
        public bool Used;
    }

    private static List<P2> DedupeAdjacent(List<P2> pts)
    {
        var outp = new List<P2>(pts.Count);
        foreach (var p in pts)
            if (outp.Count == 0 ||
                Math.Abs(p.X - outp[^1].X) > ClosedEps ||
                Math.Abs(p.Z - outp[^1].Z) > ClosedEps)
                outp.Add(p);
        if (outp.Count > 2 &&
            Math.Abs(outp[0].X - outp[^1].X) < ClosedEps &&
            Math.Abs(outp[0].Z - outp[^1].Z) < ClosedEps)
            outp.RemoveAt(outp.Count - 1);
        return outp;
    }

    private static P2? SnapToBorder(P2 p, float extent)
    {
        const float m = 80f;
        if (p.X < m) return new P2(0, Math.Clamp(p.Z, 0, extent));
        if (p.X > extent - m) return new P2(extent, Math.Clamp(p.Z, 0, extent));
        if (p.Z < m) return new P2(Math.Clamp(p.X, 0, extent), 0);
        if (p.Z > extent - m) return new P2(Math.Clamp(p.X, 0, extent), extent);
        return null;
    }

    private static P2 CornerAt(int k, float e) => k switch
    {
        1 => new P2(e, 0),
        2 => new P2(e, e),
        3 => new P2(0, e),
        _ => new P2(0, 0),
    };

    /// <summary>Позиция точки на рамке bbox: t∈[0,4) против часовой
    /// (север → восток → юг → запад в экранных координатах).</summary>
    private static double BorderParam(P2 p, float e)
    {
        if (Math.Abs(p.Z) < 1e-6) return p.X / e;
        if (Math.Abs(p.X - e) < 1e-6) return 1 + p.Z / e;
        if (Math.Abs(p.Z - e) < 1e-6) return 2 + (e - p.X) / e;
        return 3 + (e - p.Z) / e;
    }

    /// <summary>Путь по рамке bbox от from до to: dir=+1 — в порядке
    /// возрастания t, dir=-1 — убывания (с углами по пути).</summary>
    private static List<P2> BorderPath(P2 from, P2 to, float e, int dir)
    {
        double tf = BorderParam(from, e), tt = BorderParam(to, e);
        double total = dir > 0 ? (tt - tf + 4) % 4 : (tf - tt + 4) % 4;
        var list = new List<P2> { from };
        for (int k = 1; k <= 4; k++)
        {
            int cIdx = dir > 0
                ? (int)Math.Floor(tf) + k
                : (int)Math.Ceiling(tf) - k;
            double dist = dir > 0
                ? (cIdx - tf + 4) % 4
                : (tf - cIdx + 4) % 4;
            if (dist > total + 1e-9 || dist < 1e-9)
            {
                if (dist > total + 1e-9) break;
                continue;
            }
            list.Add(CornerAt(((cIdx % 4) + 4) % 4, e));
        }
        list.Add(to);
        return list;
    }

    /// <summary>Минимальная высота рельефа под дугой-кандидатом: дуга
    /// вдавливается внутрь bbox и замеряется terrain в трёх точках. Море —
    /// там, где рельеф ниже уровня воды. Не зависит от конвенции
    /// направления coastline (в данных PGS она не соблюдается).</summary>
    private static double SeaArcTerrain(List<P2> arc, float e,
        TerrainData grid)
    {
        double best = double.MaxValue;
        foreach (double frac in new[] { 0.25, 0.5, 0.75 })
        {
            int idx = (int)Math.Clamp((int)(arc.Count * frac), 0,
                arc.Count - 1);
            var m = arc[idx];
            double dx = e / 2 - m.X, dz = e / 2 - m.Z;
            double len = Math.Sqrt(dx * dx + dz * dz);
            if (len < 1e-9) continue;
            var pt = new P2(m.X + dx / len * 30, m.Z + dz / len * 30);
            best = Math.Min(best,
                grid.SampleClamped((float)pt.X, (float)pt.Z));
        }
        return best;
    }

    /// <summary>Море (Ф1.2): цепочки coastline замыкаются на рамку bbox со
    /// стороны моря; замкнутые кольца — лагуны. Уровень плоский 0.15 м,
    /// между кольцами ступень 2 см против z-fight на общих дугах.</summary>
    private static void BuildSea(List<OsmWay> coastWays, OsmGeoFrame frame,
        float extent, TerrainData grid, Acc acc, Result res)
    {
        var pieces = new List<CoastPiece>();
        foreach (var w in coastWays)
        {
            if (w.Geometry is not { Length: >= 2 }) continue;
            var pts = new List<P2>();
            foreach (var p in w.Geometry)
            {
                var (x, z) = frame.ToWorld(p[0], p[1]);
                if (pts.Count == 0 ||
                    Math.Abs(x - pts[^1].X) > ClosedEps ||
                    Math.Abs(z - pts[^1].Z) > ClosedEps)
                    pts.Add(new P2(x, z));
            }
            if (pts.Count < 2) continue;
            pieces.Add(new CoastPiece
            {
                Pts = pts,
                FirstId = w.NodeIds is { Length: >= 2 } ? w.NodeIds[0] : 0,
                LastId = w.NodeIds is { Length: >= 2 } ? w.NodeIds[^1] : 0,
            });
        }

        var closedRings = new List<List<P2>>();
        var openChains = new List<List<P2>>();
        foreach (var start in pieces)
        {
            if (start.Used) continue;
            start.Used = true;
            var chain = new List<P2>(start.Pts);
            long endId = start.LastId;
            long startId = start.FirstId;
            var startPos = chain[0];
            bool extended = true, closed = false;
            while (extended && !closed)
            {
                extended = false;
                foreach (var q in pieces)
                {
                    if (q.Used) continue;
                    if (EndsMatch(endId, chain[^1], q.FirstId, q.Pts[0]))
                    {
                        chain.AddRange(q.Pts);
                        endId = q.LastId; q.Used = true; extended = true;
                    }
                    else if (EndsMatch(endId, chain[^1], q.LastId, q.Pts[^1]))
                    {
                        chain.AddRange(q.Pts.AsEnumerable().Reverse().Skip(1));
                        endId = q.FirstId; q.Used = true; extended = true;
                    }
                }
                if (chain.Count > 2 &&
                    ((startId != 0 && endId == startId) ||
                     (startId == 0 &&
                      Math.Abs(chain[^1].X - startPos.X) < ClosedEps &&
                      Math.Abs(chain[^1].Z - startPos.Z) < ClosedEps)))
                    closed = true;
            }
            var clean = DedupeAdjacent(chain);
            if (closed) closedRings.Add(clean);
            else if (clean.Count >= 2) openChains.Add(clean);
        }

        foreach (var ring in closedRings)
        {
            if (ring.Count < 3) continue;
            BuildSeaArea(ring, grid, acc, res);
        }

        int ringIdx = 0;
        foreach (var chain in openChains)
        {
            var aB = SnapToBorder(chain[0], extent);
            var bB = SnapToBorder(chain[^1], extent);
            List<P2> ring;
            if (aB == null || bB == null)
            {
                // Цепочка не доходит до рамки — замыкаем хордой.
                ring = new List<P2>(chain) { chain[0] };
            }
            else
            {
                var arc1 = BorderPath(bB.Value, aB.Value, extent, +1);
                var arc2 = BorderPath(bB.Value, aB.Value, extent, -1);
                // Морская сторона — та, где под вдавленной дугой рельеф
                // ниже уровня воды; при равенстве — более короткая дуга.
                double t1 = SeaArcTerrain(arc1, extent, grid);
                double t2 = SeaArcTerrain(arc2, extent, grid);
                var arc = t1 < t2 - 0.3 ? arc1
                    : t2 < t1 - 0.3 ? arc2
                    : (arc1.Count <= arc2.Count ? arc1 : arc2);
                ring = new List<P2>(chain);
                ring.AddRange(arc);
            }
            ring = DedupeAdjacent(ring);
            if (ring.Count < 3) continue;
            BuildSeaArea(ring, grid, acc, res, ringIdx++);
        }
    }

    /// <summary>Запомнить кольцо landuse-полигона (для LanduseLiftAt).</summary>
    private static void StoreLanduseRing(Result res, List<P2> ring)
    {
        if (ring == null || ring.Count < 3) return;
        float minX = float.MaxValue, minZ = float.MaxValue;
        float maxX = float.MinValue, maxZ = float.MinValue;
        foreach (var p in ring)
        {
            minX = Math.Min(minX, (float)p.X); maxX = Math.Max(maxX, (float)p.X);
            minZ = Math.Min(minZ, (float)p.Z); maxZ = Math.Max(maxZ, (float)p.Z);
        }
        res.LanduseRings.Add((ring, minX, minZ, maxX, maxZ));
    }

    /// <summary>Подъём точечного объекта внутри landuse-полигона: полигоны
    /// нарисованы на LanduseLiftLevel выше рельефа, и скамейка/лежак без
    /// подъёма погружается в «траву» по сиденье (скрин v0.19.1).</summary>
    private static float LanduseLiftAt(Result res, float x, float z)
    {
        foreach (var r in res.LanduseRings)
        {
            if (x < r.MinX || x > r.MaxX || z < r.MinZ || z > r.MaxZ)
                continue;
            if (PolyMath.PointInRing(new P2(x, z), r.Ring))
                return LanduseLiftLevel;
        }
        return 0f;
    }

    /// <summary>Морская поверхность (Ф1.2): контур на высоте
    /// max(рельеф, 0) + 0.15 м — над дном залива плоско, над лиманом
    /// следует его рельефу, пляжи (landuse +0.45) остаются выше.
    /// Ступень 2 см между кольцами против z-fight на общих дугах.</summary>
    /// <summary>Пена у кромки воды (полосы вдоль уреза, на суше
    /// скрыты терреином) и брёвна-плавник на берегу.</summary>
    /// <summary>v0.43 (Ф10.7): пена у кромки моря alpha-полосой с текстурой
    /// materials/sea/foam.png (без DEPTH_TEXTURE — работает в compatibility/llvmpipe
    /// и Forward+). Пропускает рамочные дуги bbox и плоские участки без уреза.</summary>
    internal static int CountCoastFoamSegments(List<P2> ring, TerrainData grid, float lift) => EmitCoastProps(ring, grid, null, lift);

    private static int EmitCoastProps(List<P2> ring, TerrainData grid,
        Acc acc, float lift)
    {
        if (ring == null || ring.Count < 3 || grid == null) return 0;
        float extX = (grid.W - 1) * grid.StepX;
        float extZ = (grid.H - 1) * grid.StepZ;
        const float frameEps = 3.0f;
        acc?.SetMaterial("sea/foam");
        var foamCol = new Color(1f, 1f, 1f);
        float y = lift + 0.04f;
        float cumDist = 0f;
        int emitted = 0;
        int n = ring.Count;
        for (int i = 0; i < n; i++)
        {
            var a = ring[i];
            var b = ring[(i + 1) % n];
            // Отсекаем синтетические рамочные рёбра bbox
            bool frameEdge =
                (a.X < frameEps && b.X < frameEps) ||
                (a.X > extX - frameEps && b.X > extX - frameEps) ||
                (a.Z < frameEps && b.Z < frameEps) ||
                (a.Z > extZ - frameEps && b.Z > extZ - frameEps);
            if (frameEdge) { cumDist = 0f; continue; }

            float dx = (float)(b.X - a.X), dz = (float)(b.Z - a.Z);
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 0.5f || len > 120f) { cumDist = 0f; continue; }

            float nx = -dz / len, nz = dx / len;
            float mx = (float)((a.X + b.X) * 0.5);
            float mz = (float)((a.Z + b.Z) * 0.5);
            float hMid = grid.SampleClamped(mx, mz);
            float hPlus = grid.SampleClamped(mx + nx * 4.0f, mz + nz * 4.0f);
            float hMinus = grid.SampleClamped(mx - nx * 4.0f, mz - nz * 4.0f);

            // Реальный урез воды: не слишком высоко на суше и не в глубоком море,
            // с выраженным перепадом берег/вода по нормали.
            if (hMid > 1.0f || hMid < -1.5f) { cumDist = 0f; continue; }
            if (MathF.Abs(hPlus - hMinus) < 0.08f) { cumDist = 0f; continue; }

            float seaSign = hPlus < hMinus ? 1f : -1f;
            float sx = nx * seaSign, sz = nz * seaSign;

            const float landIn = -0.35f;
            const float seaOut = 3.6f;
            var p0 = new Vector3((float)a.X + sx * landIn, y, (float)a.Z + sz * landIn);
            var p1 = new Vector3((float)b.X + sx * landIn, y, (float)b.Z + sz * landIn);
            var p2 = new Vector3((float)b.X + sx * seaOut, y, (float)b.Z + sz * seaOut);
            var p3 = new Vector3((float)a.X + sx * seaOut, y, (float)a.Z + sz * seaOut);

            float u0 = cumDist / 10.0f;
            float u1 = (cumDist + len) / 10.0f;
            cumDist += len;

            if (acc != null)
            {
                var uv0 = new Vector2(u0, 0f);
                var uv1 = new Vector2(u1, 0f);
                var uv2 = new Vector2(u1, 1f);
                var uv3 = new Vector2(u0, 1f);
                acc.Tri(p0, Vector3.Up, p1, Vector3.Up, p2, Vector3.Up,
                    foamCol, uv0, uv1, uv2);
                acc.Tri(p0, Vector3.Up, p2, Vector3.Up, p3, Vector3.Up,
                    foamCol, uv0, uv2, uv3);
            }
            emitted++;
        }
        FoamSegs += emitted;
        // Важно: восстановить материал моря для последующей триангуляции BuildSeaArea
        acc?.SetMaterial("sea");
        return emitted;
    }

    private static void BuildSeaArea(List<P2> ring, TerrainData grid,
        Acc acc, Result res, int ringIdx = 0)
    {
        if (ring.Count < 3) return;
        // Отбраковка кольца, замкнувшегося ПО СУШЕ (неверно выбранная дуга
        // рамки): у корректного морского кольца почти все вершины — урез
        // воды. Прежде такое кольцо заливало город (скрин v0.19.1).
        int land = 0;
        foreach (var v in ring)
            if (grid.SampleClamped((float)v.X, (float)v.Z) > 1.2f) land++;
        if (land * 2 > ring.Count)
        {
            GD.Print($"[sea] кольцо {ring.Count}в закрылось по суше " +
                     $"({land}/{ring.Count} точек выше 1.2 м) — пропущено");
            return;
        }
        float lift = SeaLevelY + ringIdx * 0.02f;
        // v0.30 (Ф9.6): пена у кромки + брёвна-плавник на берегу
        EmitCoastProps(ring, grid, acc, lift);
        var tris = PolyMath.Triangulate(ring, null, out var verts);
        float SeaY(int i)
        {
            var v = verts[i];
            float terr = grid.SampleClamped((float)v.X, (float)v.Z);
            // Море почти плоское: рельеф вершины (причалы +1..3 м) учитывается
            // только у уреза (≤0.2 м). Прежнее «следует рельефу кольца»
            // поднимало воду над городом вместе с высокими точками берега.
            return Math.Max(0f, Math.Min(terr, 0.2f)) + lift;
        }
        if (tris.Count == 0 || TriangulationIsBad(ring, null, tris, verts, "sea"))
        {
            res.TriFallbacks++;
            for (int k = 1; k + 1 < verts.Count; k++)
            {
                acc.TriUp(
                    new Vector3((float)verts[0].X, SeaY(0), (float)verts[0].Z),
                    new Vector3((float)verts[k].X, SeaY(k), (float)verts[k].Z),
                    new Vector3((float)verts[k + 1].X, SeaY(k + 1),
                        (float)verts[k + 1].Z), SeaColor);
            }
        }
        else
        {
            for (int t = 0; t + 2 < tris.Count; t += 3)
            {
                int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                acc.TriUp(
                    new Vector3((float)verts[a].X, SeaY(a), (float)verts[a].Z),
                    new Vector3((float)verts[b].X, SeaY(b), (float)verts[b].Z),
                    new Vector3((float)verts[c].X, SeaY(c), (float)verts[c].Z),
                    SeaColor);
            }
        }
        res.SeaCount++;
    }

    // --- парковки (Ф1.3) ----------------------------------------------

    private static void BuildParkingMarkings(List<P2> ring, TerrainData grid,
        Acc acc)
    {
        float minX = float.MaxValue, maxX = float.MinValue;
        float minZ = float.MaxValue, maxZ = float.MinValue;
        foreach (var p in ring)
        {
            minX = Math.Min(minX, (float)p.X);
            maxX = Math.Max(maxX, (float)p.X);
            minZ = Math.Min(minZ, (float)p.Z);
            maxZ = Math.Max(maxZ, (float)p.Z);
        }
        float w = maxX - minX, h = maxZ - minZ;
        if (w < 4 || h < 4) return;
        const float lift = 0.62f;   // асфальт 0.50 + разметка 0.12
        const float bayLen = 5f;
        const float bayWidth = 2.7f;
        bool alongX = w >= h;
        int stripes = 0;
        if (alongX)
        {
            bool twoRows = h >= 11f;
            for (float x = minX + 1.5f;
                 x <= maxX - 1.5f && stripes < 60; x += bayWidth)
            {
                EmitMarkQuad(acc, grid, x - 0.06f, minZ + 0.3f,
                    x + 0.06f, minZ + 0.3f + bayLen, lift, ParkingLineColor);
                stripes++;
                if (twoRows)
                {
                    EmitMarkQuad(acc, grid, x - 0.06f, maxZ - 0.3f - bayLen,
                        x + 0.06f, maxZ - 0.3f, lift, ParkingLineColor);
                }
            }
        }
        else
        {
            bool twoRows = w >= 11f;
            for (float z = minZ + 1.5f;
                 z <= maxZ - 1.5f && stripes < 60; z += bayWidth)
            {
                EmitMarkQuad(acc, grid, minX + 0.3f, z - 0.06f,
                    minX + 0.3f + bayLen, z + 0.06f, lift, ParkingLineColor);
                stripes++;
                if (twoRows)
                {
                    EmitMarkQuad(acc, grid, maxX - 0.3f - bayLen, z - 0.06f,
                        maxX - 0.3f, z + 0.06f, lift, ParkingLineColor);
                }
            }
        }
    }

    private static void EmitMarkQuad(Acc acc, TerrainData grid,
        float x0, float z0, float x1, float z1, float lift, Color col)
    {
        var a = new Vector3(x0, grid.SampleClamped(x0, z0) + lift, z0);
        var b = new Vector3(x1, grid.SampleClamped(x1, z0) + lift, z0);
        var c = new Vector3(x1, grid.SampleClamped(x1, z1) + lift, z1);
        var d = new Vector3(x0, grid.SampleClamped(x0, z1) + lift, z1);
        acc.TriUp(a, b, c, col);
        acc.TriUp(a, c, d, col);
    }

    // --- аэродром (v0.44, Ф10.1): ВПП, рулёжки, helipad, стоянки -------

    /// <summary>Ориентированный плоский прямоугольник на рельефе с центром
    /// (cx, cz), осью fwd, длиной len и шириной wid.</summary>
    private static void EmitOrientedQuad(Acc acc, TerrainData grid,
        float cx, float cz, Vector2 fwd, float len, float wid,
        float lift, Color col)
    {
        var right = new Vector2(-fwd.Y, fwd.X);
        float hl = len * 0.5f, hw = wid * 0.5f;
        Vector3 Pt(float dl, float dw)
        {
            float x = cx + fwd.X * dl + right.X * dw;
            float z = cz + fwd.Y * dl + right.Y * dw;
            return new Vector3(x, grid.SampleClamped(x, z) + lift, z);
        }
        var a = Pt(-hl, -hw);
        var b = Pt(hl, -hw);
        var c = Pt(hl, hw);
        var d = Pt(-hl, hw);
        acc.TriUp(a, b, c, col);
        acc.TriUp(a, c, d, col);
    }

    /// <summary>Жёлтая осевая линия рулёжки.</summary>
    private static void BuildTaxiwayCenterline(List<Vector3> pts,
        AerowaySpec.Spec sp, TerrainData grid, Acc acc)
    {
        if (pts == null || pts.Count < 2) return;
        acc.SetMaterial(null);
        float lift = sp.Lift + 0.07f;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            var a = pts[i]; var b = pts[i + 1];
            float dx = b.X - a.X, dz = b.Z - a.Z;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 0.2f) continue;
            var fwd = new Vector2(dx / len, dz / len);
            EmitOrientedQuad(acc, grid, (a.X + b.X) * 0.5f, (a.Z + b.Z) * 0.5f,
                fwd, len, 0.28f, lift, AerowaySpec.Spec.MarkingYellow);
        }
    }

    /// <summary>Разметка ВПП: краевые линии, осевая штриховая (30/20 м),
    /// пороговые полосы («клавиши») и номера порогов (например «08»/«26»).</summary>
    private static void BuildRunwayMarkings(List<Vector3> pts,
        AerowaySpec.Spec sp, TerrainData grid, Acc acc)
    {
        if (pts == null || pts.Count < 2) return;
        acc.SetMaterial(null);
        float lift = sp.Lift + 0.08f;
        var white = AerowaySpec.Spec.MarkingWhite;
        float halfW = sp.Width * 0.5f;

        // Полная длина ВПП
        float totalLen = 0f;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            float dx = pts[i + 1].X - pts[i].X;
            float dz = pts[i + 1].Z - pts[i].Z;
            totalLen += MathF.Sqrt(dx * dx + dz * dz);
        }
        if (totalLen < 60f) return;

        // 1. Краевые сплошные + осевая штриховая по сегментам
        float cum = 0f;
        const float dashLen = 30f, period = 50f;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            var a = pts[i]; var b = pts[i + 1];
            float dx = b.X - a.X, dz = b.Z - a.Z;
            float segLen = MathF.Sqrt(dx * dx + dz * dz);
            if (segLen < 0.5f) continue;
            var fwd = new Vector2(dx / segLen, dz / segLen);
            var right = new Vector2(-fwd.Y, fwd.X);
            float edgeOff = MathF.Max(2f, halfW - 1.2f);
            float mx = (a.X + b.X) * 0.5f, mz = (a.Z + b.Z) * 0.5f;

            // Краевые полосы
            EmitOrientedQuad(acc, grid, mx + right.X * edgeOff, mz + right.Y * edgeOff,
                fwd, segLen, 0.65f, lift, white);
            EmitOrientedQuad(acc, grid, mx - right.X * edgeOff, mz - right.Y * edgeOff,
                fwd, segLen, 0.65f, lift, white);

            // Осевая штриховая (с отступом 65 м от торцов для порогов и номеров)
            float s0 = MathF.Max(0f, 65f - cum);
            float s1 = MathF.Min(segLen, totalLen - 65f - cum);
            for (float d = s0; d < s1; )
            {
                float g = cum + d;
                float mod = g % period;
                if (mod < dashLen)
                {
                    float take = MathF.Min(dashLen - mod, s1 - d);
                    if (take > 1f)
                    {
                        float mid = d + take * 0.5f;
                        EmitOrientedQuad(acc, grid,
                            a.X + fwd.X * mid, a.Z + fwd.Y * mid,
                            fwd, take, 0.9f, lift, white);
                    }
                    d += take + (period - dashLen);
                }
                else
                {
                    d += period - mod;
                }
            }
            cum += segLen;
        }

        // 2. Пороговые полосы («клавиши») и номера порогов на обоих торцах
        var (numA, numB) = AerowaySpec.ParseRunwayNumbers(sp.Ref);

        void EmitThreshold(Vector3 endPt, Vector2 inward, string label)
        {
            if (string.IsNullOrEmpty(label))
            {
                // Расчёт магнитного курса по направлению (0=N, 90=E)
                float deg = MathF.Atan2(inward.X, -inward.Y) * 180f / MathF.PI;
                if (deg < 0f) deg += 360f;
                int rwy = (int)MathF.Round(deg / 10f);
                if (rwy <= 0) rwy = 36;
                label = rwy.ToString("D2");
            }
            var right = new Vector2(-inward.Y, inward.X);
            // Клавиши порога (отступ 21 м от торца, длина 30 м)
            int bars = sp.Width >= 50f ? 10 : (sp.Width >= 35f ? 8 : 6);
            float span = sp.Width - 6f;
            float step = bars > 1 ? span / (bars - 1) : 0f;
            float cxT = endPt.X + inward.X * 21f;
            float czT = endPt.Z + inward.Y * 21f;
            for (int k = 0; k < bars; k++)
            {
                float off = -span * 0.5f + k * step;
                if (MathF.Abs(off) < 1.8f) continue; // зазор по оси
                EmitOrientedQuad(acc, grid,
                    cxT + right.X * off, czT + right.Y * off,
                    inward, 28f, 1.7f, lift, white);
            }
            // Номер порога (отступ 50 м от торца)
            float cxN = endPt.X + inward.X * 50f;
            float czN = endPt.Z + inward.Y * 50f;
            EmitRunwayLabel(acc, grid, cxN, czN, inward, label, lift, white);
        }

        var dStart = new Vector2(pts[1].X - pts[0].X, pts[1].Z - pts[0].Z);
        if (dStart.LengthSquared() > 1e-6f)
            EmitThreshold(pts[0], dStart.Normalized(), numA);

        var dEnd = new Vector2(pts[^2].X - pts[^1].X, pts[^2].Z - pts[^1].Z);
        if (dEnd.LengthSquared() > 1e-6f)
            EmitThreshold(pts[^1], dEnd.Normalized(), numB);
    }

    /// <summary>Векторная отрисовка символов номера ВПП (0-9, L/C/R) на полотне.</summary>
    private static void EmitRunwayLabel(Acc acc, TerrainData grid,
        float cx, float cz, Vector2 fwd, string label, float lift, Color col)
    {
        if (string.IsNullOrEmpty(label)) return;
        // Показываем до 3 символов (например "08C")
        if (label.Length > 3) label = label[..3];
        var right = new Vector2(-fwd.Y, fwd.X);
        const float glyphH = 12f, glyphW = 6.2f, gap = 2.0f, thick = 1.25f;
        float totalW = label.Length * glyphW + (label.Length - 1) * gap;
        for (int idx = 0; idx < label.Length; idx++)
        {
            float offR = -totalW * 0.5f + glyphW * 0.5f + idx * (glyphW + gap);
            float gx = cx + right.X * offR;
            float gz = cz + right.Y * offR;
            EmitRunwayGlyph(acc, grid, gx, gz, fwd, right, label[idx],
                glyphH, glyphW, thick, lift, col);
        }
    }

    private static void EmitRunwayGlyph(Acc acc, TerrainData grid,
        float gx, float gz, Vector2 fwd, Vector2 right, char ch,
        float h, float w, float t, float lift, Color col)
    {
        float hh = h * 0.5f, hw = w * 0.5f;
        // 7-сегментная маска: bit0=top, 1=tr, 2=br, 3=bot, 4=bl, 5=tl, 6=mid
        int mask = ch switch
        {
            '0' => 0b0111111,
            '1' => 0b0000110,
            '2' => 0b1011011,
            '3' => 0b1001111,
            '4' => 0b1100110,
            '5' => 0b1101101,
            '6' => 0b1111101,
            '7' => 0b0000111,
            '8' => 0b1111111,
            '9' => 0b1101111,
            'C' => 0b0111001,
            'L' => 0b0111000,
            'R' => 0b1110111,
            _ => 0,
        };
        if (mask == 0) return;

        void HBar(float df) => EmitOrientedQuad(acc, grid,
            gx + fwd.X * df, gz + fwd.Y * df, fwd, t, w, lift, col);
        void VBar(float df, float dr) => EmitOrientedQuad(acc, grid,
            gx + fwd.X * df + right.X * dr, gz + fwd.Y * df + right.Y * dr,
            fwd, hh, t, lift, col);

        if ((mask & 1) != 0) HBar(hh - t * 0.5f);             // top
        if ((mask & 2) != 0) VBar(hh * 0.5f, hw - t * 0.5f);  // top-right
        if ((mask & 4) != 0) VBar(-hh * 0.5f, hw - t * 0.5f); // bot-right
        if ((mask & 8) != 0) HBar(-hh + t * 0.5f);            // bottom
        if ((mask & 16) != 0) VBar(-hh * 0.5f, -hw + t * 0.5f);// bot-left
        if ((mask & 32) != 0) VBar(hh * 0.5f, -hw + t * 0.5f); // top-left
        if ((mask & 64) != 0) HBar(0f);                        // middle
    }

    /// <summary>Вертолётная площадка (Ф10.1): бетонный круг Ø15 м,
    /// жёлтый ободок и белая буква «H» в центре.</summary>
    private static void EmitHelipad(float cx, float cz, AerowaySpec.Spec sp,
        TerrainData grid, Acc acc)
    {
        float radius = sp.Width * 0.5f;
        const int segs = 20;
        float gy = grid.SampleClamped(cx, cz);
        float yBase = gy + sp.Lift;

        // Бетонный диск
        acc.SetMaterial("roadsurface/" + sp.SurfaceKey);
        var center = new Vector3(cx, yBase, cz);
        for (int i = 0; i < segs; i++)
        {
            float a0 = i * MathF.Tau / segs;
            float a1 = (i + 1) * MathF.Tau / segs;
            var p0 = new Vector3(cx + MathF.Cos(a0) * radius, yBase, cz + MathF.Sin(a0) * radius);
            var p1 = new Vector3(cx + MathF.Cos(a1) * radius, yBase, cz + MathF.Sin(a1) * radius);
            acc.TriUp(center, p0, p1, sp.SurfaceColor);
        }

        // Жёлтый контурный круг
        acc.SetMaterial(null);
        float yMark = yBase + 0.06f;
        float rIn = radius * 0.80f, rOut = radius * 0.90f;
        var yellow = AerowaySpec.Spec.MarkingYellow;
        for (int i = 0; i < segs; i++)
        {
            float a0 = i * MathF.Tau / segs;
            float a1 = (i + 1) * MathF.Tau / segs;
            var i0 = new Vector3(cx + MathF.Cos(a0) * rIn, yMark, cz + MathF.Sin(a0) * rIn);
            var o0 = new Vector3(cx + MathF.Cos(a0) * rOut, yMark, cz + MathF.Sin(a0) * rOut);
            var o1 = new Vector3(cx + MathF.Cos(a1) * rOut, yMark, cz + MathF.Sin(a1) * rOut);
            var i1 = new Vector3(cx + MathF.Cos(a1) * rIn, yMark, cz + MathF.Sin(a1) * rIn);
            acc.TriUp(i0, o0, o1, yellow);
            acc.TriUp(i0, o1, i1, yellow);
        }

        // Белая буква «H»
        float hLift = sp.Lift + 0.07f;
        var white = AerowaySpec.Spec.MarkingWhite;
        var fwd = new Vector2(0f, -1f);
        float hh = radius * 0.90f, hw = radius * 0.56f, bar = radius * 0.14f;
        EmitOrientedQuad(acc, grid, cx - hw * 0.5f, cz, fwd, hh, bar, hLift, white);
        EmitOrientedQuad(acc, grid, cx + hw * 0.5f, cz, fwd, hh, bar, hLift, white);
        EmitOrientedQuad(acc, grid, cx, cz, fwd, bar, hw, hLift, white);
    }

    /// <summary>Стоянка ВС на перроне (aeroway=parking_position):
    /// белые уголки по 4 углам + осевая Т-линия заруливания.</summary>
    private static void EmitParkingPosition(float cx, float cz, Vector2 dir,
        TerrainData grid, Acc acc)
    {
        if (dir.LengthSquared() < 1e-6f) dir = Vector2.Right;
        else dir = dir.Normalized();
        var right = new Vector2(-dir.Y, dir.X);
        acc.SetMaterial(null);
        const float lift = 0.75f;
        const float half = 6.5f;   // площадка 13×13 м
        const float arm = 2.6f;    // длина плеча уголка
        const float thick = 0.35f;
        var white = AerowaySpec.Spec.MarkingWhite;

        // 4 белых уголка по углам стоянки
        for (int sf = -1; sf <= 1; sf += 2)
        {
            for (int sr = -1; sr <= 1; sr += 2)
            {
                float px = cx + dir.X * (sf * half) + right.X * (sr * half);
                float pz = cz + dir.Y * (sf * half) + right.Y * (sr * half);
                EmitOrientedQuad(acc, grid,
                    px - dir.X * (sf * arm * 0.5f),
                    pz - dir.Y * (sf * arm * 0.5f),
                    dir, arm, thick, lift, white);
                EmitOrientedQuad(acc, grid,
                    px - right.X * (sr * arm * 0.5f),
                    pz - right.Y * (sr * arm * 0.5f),
                    dir, thick, arm, lift, white);
            }
        }
        // Жёлтая осевая Т-линия заруливания
        var yellow = AerowaySpec.Spec.MarkingYellow;
        EmitOrientedQuad(acc, grid, cx, cz, dir, half * 1.4f, 0.25f, lift, yellow);
        EmitOrientedQuad(acc, grid,
            cx + dir.X * (half * 0.55f), cz + dir.Y * (half * 0.55f),
            dir, 0.35f, 3.2f, lift, yellow);
    }

    // --- точечные барьеры (Ф1.4) --------------------------------------

    /// <summary>Вертикальный брус со сторонами вдоль along (в плоскости
    /// x,z), высота y0..y1 над рельефом.</summary>
    private static void EmitBar(TerrainData grid, Acc acc, float cx,
        float cz, Vector2 along, float halfLen, float halfThick,
        float y0, float y1, Color col)
    {
        var perp = new Vector2(along.Y, -along.X);
        float gy = grid.SampleClamped(cx, cz);
        Vector3 Corner(float sa, float sp, float dy) => new(
            cx + along.X * sa * halfLen + perp.X * sp * halfThick,
            gy + dy,
            cz + along.Y * sa * halfLen + perp.Y * sp * halfThick);
        var b0 = Corner(-1, -1, y0);
        var b1 = Corner(-1, 1, y0);
        var b2 = Corner(1, 1, y0);
        var b3 = Corner(1, -1, y0);
        var t0 = Corner(-1, -1, y1);
        var t1 = Corner(-1, 1, y1);
        var t2 = Corner(1, 1, y1);
        var t3 = Corner(1, -1, y1);
        acc.Tri(b0, Vector3.Up, b1, Vector3.Up, t1, Vector3.Up, col);
        acc.Tri(b0, Vector3.Up, t1, Vector3.Up, t0, Vector3.Up, col);
        acc.Tri(b1, Vector3.Up, b2, Vector3.Up, t2, Vector3.Up, col);
        acc.Tri(b1, Vector3.Up, t2, Vector3.Up, t1, Vector3.Up, col);
        acc.Tri(b2, Vector3.Up, b3, Vector3.Up, t3, Vector3.Up, col);
        acc.Tri(b2, Vector3.Up, t3, Vector3.Up, t2, Vector3.Up, col);
        acc.Tri(b3, Vector3.Up, b0, Vector3.Up, t0, Vector3.Up, col);
        acc.Tri(b3, Vector3.Up, t0, Vector3.Up, t3, Vector3.Up, col);
        acc.TriUp(t0, t1, t2, col);
        acc.TriUp(t0, t2, t3, col);
    }

    private static void EmitPost(TerrainData grid, Acc acc, float px,
        float pz, float y1, Color col)
    {
        EmitBar(grid, acc, px, pz, Vector2.Right, 0.07f, 0.07f, 0f, y1, col);
    }

    /// <summary>Точечный барьер: gate/lift_gate/bollard/cycle_barrier/block.
    /// acrossWay=true — створ поперёк дороги, иначе вдоль линии забора.</summary>
    private static void EmitPointBarrier(string kind, float cx, float cz,
        Vector2 lineDir, bool acrossWay, TerrainData grid, Acc acc)
    {
        var across = new Vector2(-lineDir.Y, lineDir.X);
        var bar = acrossWay ? across : lineDir;
        switch (kind)
        {
            case "swing_gate":
            case "gate":
                // v0.39 (Ф7.3): ворота частного сектора из OBJ (створки
                // профлист приоткрыты); калитка рядом у трети ворот
                if (ObjLoader.Get("infra/gate_swing") != null)
                {
                    bool flipG = Hash01((long)(cx * 7f + cz * 13f), 61) < 0.5f;
                    var tg = Transform3D.Identity
                        .Rotated(Vector3.Up, MathF.Atan2(-bar.Y, bar.X)
                            + (flipG ? MathF.PI : 0f))
                        .Translated(new Vector3(cx, grid.SampleClamped(cx, cz) - 0.02f, cz));
                    EmitObj(acc, "infra/gate_swing", tg);
                    if (Hash01((long)(cx * 11f + cz * 17f), 62) < 0.35f &&
                        ObjLoader.Get("infra/wicket") != null)
                        EmitObj(acc, "infra/wicket",
                            tg.Translated(new Vector3(
                                bar.X * 2.1f + across.X * 0.1f, 0f,
                                bar.Y * 2.1f + across.Y * 0.1f)));
                    break;
                }
                EmitPost(grid, acc, cx + bar.X * 1.5f, cz + bar.Y * 1.5f,
                    1.2f, GateMetal);
                EmitPost(grid, acc, cx - bar.X * 1.5f, cz - bar.Y * 1.5f,
                    1.2f, GateMetal);
                EmitBar(grid, acc, cx, cz, bar, 1.5f, 0.045f,
                    0.55f, 0.72f, GateMetal);
                EmitBar(grid, acc, cx, cz, bar, 1.5f, 0.045f,
                    1.0f, 1.15f, GateMetal);
                break;
            case "lift_gate":
            case "sliding_beam":
            case "sliding_gate":
                // v0.40 (Ф8): шлагбаум из OBJ (стрела поднята 30°);
                // фолбэк — столбы со стрелой
                if (ObjLoader.Get("infra/lift_gate") != null)
                {
                    var tl = Transform3D.Identity
                        .Rotated(Vector3.Up, MathF.Atan2(-bar.Y, bar.X))
                        .Translated(new Vector3(cx,
                            grid.SampleClamped(cx, cz) - 0.02f, cz));
                    EmitObj(acc, "infra/lift_gate", tl);
                    break;
                }
                EmitPost(grid, acc, cx + bar.X * 2.2f, cz + bar.Y * 2.2f,
                    1.0f, GateMetal);
                EmitPost(grid, acc, cx - bar.X * 2.2f, cz - bar.Y * 2.2f,
                    1.0f, GateMetal);
                EmitBar(grid, acc, cx, cz, bar, 2.2f, 0.05f,
                    0.75f, 0.92f, LiftGateColor);
                break;
            case "metal_detector":
                if (ObjLoader.Get("infra/metal_detector") != null)
                {
                    var tm = Transform3D.Identity
                        .Rotated(Vector3.Up, MathF.Atan2(-bar.Y, bar.X))
                        .Translated(new Vector3(cx, grid.SampleClamped(cx, cz), cz));
                    EmitObj(acc, "infra/metal_detector", tm);
                    break;
                }
                EmitPost(grid, acc, cx + bar.X * 0.55f, cz + bar.Y * 0.55f, 2.2f, GateMetal);
                EmitPost(grid, acc, cx - bar.X * 0.55f, cz - bar.Y * 0.55f, 2.2f, GateMetal);
                EmitBar(grid, acc, cx, cz, bar, 0.55f, 0.15f, 2.05f, 2.22f, GateMetal);
                break;
            case "sally_port":
                EmitPost(grid, acc, cx + bar.X * 0.9f, cz + bar.Y * 0.9f, 2.5f, BlockColor);
                EmitPost(grid, acc, cx - bar.X * 0.9f, cz - bar.Y * 0.9f, 2.5f, BlockColor);
                EmitBar(grid, acc, cx, cz, bar, 0.9f, 0.25f, 2.15f, 2.55f, BlockColor);
                break;
            case "turnstile":
                // v0.40 (Ф8): пляжный турникет-вертушка
                if (ObjLoader.Get("beach/turnstile") != null)
                {
                    var tt = Transform3D.Identity
                        .Rotated(Vector3.Up, MathF.Atan2(-bar.Y, bar.X))
                        .Translated(new Vector3(cx,
                            grid.SampleClamped(cx, cz) - 0.02f, cz));
                    EmitObj(acc, "beach/turnstile", tt);
                    break;
                }
                EmitPost(grid, acc, cx + bar.X * 0.7f, cz + bar.Y * 0.7f,
                    1.2f, GateMetal);
                EmitPost(grid, acc, cx - bar.X * 0.7f, cz - bar.Y * 0.7f,
                    1.2f, GateMetal);
                break;
            case "wicket_gate":
                // v0.60 (заявка №8): калитка — модель wicket; фолбэк —
                // ворота в масштабе калитки, затем столбики
                if (ObjLoader.Get("infra/wicket") != null)
                {
                    var tw = Transform3D.Identity
                        .Rotated(Vector3.Up, MathF.Atan2(-bar.Y, bar.X))
                        .Translated(new Vector3(cx,
                            grid.SampleClamped(cx, cz) - 0.02f, cz));
                    EmitObj(acc, "infra/wicket", tw);
                    break;
                }
                if (ObjLoader.Get("infra/gate_swing") != null)
                {
                    var tgw = Transform3D.Identity
                        .Scaled(new Vector3(0.6f, 0.75f, 0.6f))
                        .Rotated(Vector3.Up, MathF.Atan2(-bar.Y, bar.X))
                        .Translated(new Vector3(cx,
                            grid.SampleClamped(cx, cz) - 0.02f, cz));
                    EmitObj(acc, "infra/gate_swing", tgw);
                    break;
                }
                EmitPost(grid, acc, cx + bar.X * 0.55f, cz + bar.Y * 0.55f,
                    1.0f, GateMetal);
                EmitPost(grid, acc, cx - bar.X * 0.55f, cz - bar.Y * 0.55f,
                    1.0f, GateMetal);
                break;
            case "entrance":
                // v0.60 (заявка №8): турникет входа (ТЦ/метро) — модель
                // пляжного турникета; фолбэк — столбики
                if (ObjLoader.Get("beach/turnstile") != null)
                {
                    var te = Transform3D.Identity
                        .Rotated(Vector3.Up, MathF.Atan2(-bar.Y, bar.X))
                        .Translated(new Vector3(cx,
                            grid.SampleClamped(cx, cz) - 0.02f, cz));
                    EmitObj(acc, "beach/turnstile", te);
                    break;
                }
                EmitPost(grid, acc, cx + bar.X * 0.4f, cz + bar.Y * 0.4f,
                    1.1f, GateMetal);
                EmitPost(grid, acc, cx - bar.X * 0.4f, cz - bar.Y * 0.4f,
                    1.1f, GateMetal);
                break;
            case "chain":
                // v0.60 (заявка №8): цепь на столбиках — пара столбиков
                // с провисающей цепью между ними
                EmitPost(grid, acc, cx + bar.X * 1.1f, cz + bar.Y * 1.1f,
                    0.9f, GateMetal);
                EmitPost(grid, acc, cx - bar.X * 1.1f, cz - bar.Y * 1.1f,
                    0.9f, GateMetal);
                acc.SetMaterial("barriersurface/metal");
                EmitBar(grid, acc, cx, cz, bar, 1.1f, 0.03f,
                    0.62f, 0.72f, GateMetal);
                break;
            case "bollard":
                EmitPost(grid, acc, cx, cz, 0.85f, BollardColor);
                break;
            case "cycle_barrier":
                EmitPost(grid, acc, cx + bar.X * 1.3f, cz + bar.Y * 1.3f,
                    0.95f, GateMetal);
                EmitPost(grid, acc, cx - bar.X * 1.3f, cz - bar.Y * 1.3f,
                    0.95f, GateMetal);
                EmitBar(grid, acc, cx, cz, bar, 1.3f, 0.04f,
                    0.35f, 0.45f, GateMetal);
                EmitBar(grid, acc, cx, cz, bar, 1.3f, 0.04f,
                    0.80f, 0.90f, GateMetal);
                break;
            case "block":
                // v0.40 (Ф8): бетонный блок из OBJ; фолбэк — бокс
                if (ObjLoader.Get("infra/block_barrier") != null)
                {
                    var tb = Transform3D.Identity
                        .Rotated(Vector3.Up, MathF.Atan2(-bar.Y, bar.X))
                        .Translated(new Vector3(cx,
                            grid.SampleClamped(cx, cz), cz));
                    EmitObj(acc, "infra/block_barrier", tb);
                    break;
                }
                EmitBar(grid, acc, cx, cz, bar, 0.6f, 0.45f,
                    0f, 0.8f, BlockColor);
                break;
            case "planter":
                // v0.67 (Ф15.5): бетонная клумба — короб, земля, куст
                acc.SetMaterial("barriersurface/concrete");
                EmitBar(grid, acc, cx, cz, bar, 0.65f, 0.65f, 0f, 0.52f,
                    PlanterConcrete);
                EmitBar(grid, acc, cx, cz, bar, 0.56f, 0.56f, 0.52f, 0.62f,
                    PlanterSoil);
                acc.SetMaterial("barriersurface/hedge");
                EmitBar(grid, acc, cx, cz, bar, 0.52f, 0.52f, 0.62f, 1.0f,
                    PlanterGreen);
                break;
        }
    }

    // ------------------------------------------------------------------
    // Фаза 2 (v0.14): порт Ейска — гидротехника, ёмкости, конвейеры, power.
    // ------------------------------------------------------------------

    private static readonly Color RiprapColor = new(0.44f, 0.43f, 0.41f);
    private static readonly Color CraneColor = new(0.72f, 0.32f, 0.14f);
    private static readonly Color ChimneyColor = new(0.55f, 0.35f, 0.28f);
    private static readonly Color LighthouseColor = new(0.88f, 0.88f, 0.86f);
    private static readonly Color BeaconColor = new(0.75f, 0.20f, 0.18f);
    private static readonly Color TankMetalColor = new(0.62f, 0.62f, 0.64f);
    private static readonly Color MetalGray = new(0.55f, 0.56f, 0.58f);
    private static readonly Color TransformerColor = new(0.45f, 0.50f, 0.45f);
    private static readonly Color SubstationColor = new(0.50f, 0.48f, 0.45f);
    private static readonly Color ConcretePadColor = new(0.58f, 0.58f, 0.56f);
    // v0.67 (Ф15.5): клумба barrier=planter
    private static readonly Color PlanterConcrete = new(0.72f, 0.71f, 0.68f);
    private static readonly Color PlanterSoil = new(0.28f, 0.22f, 0.16f);
    private static readonly Color PlanterGreen = new(0.34f, 0.48f, 0.26f);

    /// <summary>Стержень между двумя точками (мачта, растяжка, опора,
    /// стойка) — квадратное сечение r×r.</summary>
    private static void EmitRod(Acc acc, Vector3 a, Vector3 b, float r,
        Color col)
    {
        var d = b - a;
        if (d.LengthSquared() < 1e-8f) return;
        d = d.Normalized();
        var u = d.Cross(Vector3.Up);
        if (u.LengthSquared() < 1e-8f) u = Vector3.Right;
        u = u.Normalized();
        var v = u.Cross(d).Normalized();
        Vector3 C(Vector3 p, float su, float sv) =>
            p + u * (su * r) + v * (sv * r);
        var a0 = C(a, -1, -1); var a1 = C(a, -1, 1);
        var a2 = C(a, 1, 1);   var a3 = C(a, 1, -1);
        var b0 = C(b, -1, -1); var b1 = C(b, -1, 1);
        var b2 = C(b, 1, 1);   var b3 = C(b, 1, -1);
        acc.Tri(a0, Vector3.Up, a1, Vector3.Up, b1, Vector3.Up, col);
        acc.Tri(a0, Vector3.Up, b1, Vector3.Up, b0, Vector3.Up, col);
        acc.Tri(a1, Vector3.Up, a2, Vector3.Up, b2, Vector3.Up, col);
        acc.Tri(a1, Vector3.Up, b2, Vector3.Up, b1, Vector3.Up, col);
        acc.Tri(a2, Vector3.Up, a3, Vector3.Up, b3, Vector3.Up, col);
        acc.Tri(a2, Vector3.Up, b3, Vector3.Up, b2, Vector3.Up, col);
        acc.Tri(a3, Vector3.Up, a0, Vector3.Up, b0, Vector3.Up, col);
        acc.Tri(a3, Vector3.Up, b0, Vector3.Up, b1, Vector3.Up, col);
        acc.TriUp(a0, a1, a2, col);
        acc.TriUp(a0, a2, a3, col);
        acc.TriUp(b0, b1, b2, col);
        acc.TriUp(b0, b2, b3, col);
    }

    /// <summary>Цилиндр (усечённый конус при r1 != r0) со стенами и
    /// крышей (плоская или конус при coneTop &gt; 0); y0/y1 — абсолютные.</summary>
    private static void EmitCylinder(Acc acc, float cx, float cz,
        float r0, float r1, float y0, float y1, Color col,
        int segments = 12, float coneTop = 0f)
    {
        if (y1 - y0 < 0.2f) return;
        for (int k = 0; k < segments; k++)
        {
            float a0 = k * MathF.Tau / segments;
            float a1 = (k + 1) * MathF.Tau / segments;
            float am = (a0 + a1) / 2f;
            var n = new Vector3(MathF.Cos(am), 0, MathF.Sin(am));
            var p00 = new Vector3(cx + r0 * MathF.Cos(a0), y0,
                cz + r0 * MathF.Sin(a0));
            var p01 = new Vector3(cx + r0 * MathF.Cos(a1), y0,
                cz + r0 * MathF.Sin(a1));
            var p10 = new Vector3(cx + r1 * MathF.Cos(a0), y1,
                cz + r1 * MathF.Sin(a0));
            var p11 = new Vector3(cx + r1 * MathF.Cos(a1), y1,
                cz + r1 * MathF.Sin(a1));
            acc.Tri(p00, n, p01, n, p11, n, col);
            acc.Tri(p00, n, p11, n, p10, n, col);
        }
        var apex = new Vector3(cx, y1 + coneTop, cz);
        for (int k = 0; k < segments; k++)
        {
            float a0 = k * MathF.Tau / segments;
            float a1 = (k + 1) * MathF.Tau / segments;
            var p0 = new Vector3(cx + r1 * MathF.Cos(a0), y1,
                cz + r1 * MathF.Sin(a0));
            var p1 = new Vector3(cx + r1 * MathF.Cos(a1), y1,
                cz + r1 * MathF.Sin(a1));
            if (coneTop > 0f) acc.TriUpN(p0, p1, apex, col);
            else acc.TriUp(p0, p1, apex, col);
        }
    }

    /// <summary>Пирс: настил на сваях (width=* задаёт ширину).</summary>
    private static void BuildPierRun(List<Vector3> pts,
        Dictionary<string, string> tags, TerrainData grid, Acc acc)
    {
        int m = pts.Count;
        if (m < 2) return;
        float halfW = 2f;
        if (tags.TryGetValue("width", out string wd))
        {
            string num = wd.Split(' ')[0].Replace(',', '.');
            if (float.TryParse(num,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out float wv) && wv > 0.5f && wv < 40f)
                halfW = wv / 2f;
        }
        var concrete = new Color(0.62f, 0.62f, 0.60f);
        var left = new Vector3[m];
        var right = new Vector3[m];
        for (int i = 0; i < m; i++)
        {
            Vector3 prev = pts[Math.Max(i - 1, 0)];
            Vector3 next = pts[Math.Min(i + 1, m - 1)];
            var dir = next - prev;
            if (dir.LengthSquared() < 1e-8f) dir = Vector3.Forward;
            dir = dir.Normalized();
            var perp = new Vector3(-dir.Z, 0, dir.X);
            float topY = Math.Max(
                grid.SampleClamped(pts[i].X, pts[i].Z), 0f) +
                ManMadeSpec.PierLift;
            left[i] = new Vector3(pts[i].X + perp.X * halfW, topY,
                pts[i].Z + perp.Z * halfW);
            right[i] = new Vector3(pts[i].X - perp.X * halfW, topY,
                pts[i].Z - perp.Z * halfW);
        }
        acc.SetMaterial("roadsurface/concrete");
        float drop = ManMadeSpec.PierThickness;
        for (int i = 0; i + 1 < m; i++)
        {
            acc.TriUp(left[i], left[i + 1], right[i + 1], concrete);
            acc.TriUp(left[i], right[i + 1], right[i], concrete);
            acc.Tri(left[i], Vector3.Up, left[i + 1], Vector3.Up,
                new Vector3(left[i + 1].X, left[i + 1].Y - drop,
                    left[i + 1].Z), Vector3.Up, concrete);
            acc.Tri(left[i], Vector3.Up,
                new Vector3(left[i + 1].X, left[i + 1].Y - drop,
                    left[i + 1].Z), Vector3.Up,
                new Vector3(left[i].X, left[i].Y - drop, left[i].Z),
                Vector3.Up, concrete);
            acc.Tri(right[i], Vector3.Up, right[i + 1], Vector3.Up,
                new Vector3(right[i + 1].X, right[i + 1].Y - drop,
                    right[i + 1].Z), Vector3.Up, concrete);
            acc.Tri(right[i], Vector3.Up,
                new Vector3(right[i + 1].X, right[i + 1].Y - drop,
                    right[i + 1].Z), Vector3.Up,
                new Vector3(right[i].X, right[i].Y - drop, right[i].Z),
                Vector3.Up, concrete);
        }
        // Сваи до дна по накопленной длине.
        acc.SetMaterial("buildingwall/concrete");
        var pileCol = new Color(0.55f, 0.55f, 0.53f);
        double cum = 0, nextPile = 0;
        Vector3 last = pts[0];
        for (int i = 1; i < m; i++)
        {
            cum += pts[i].DistanceTo(last);
            last = pts[i];
            if (cum < nextPile) continue;
            nextPile = cum + ManMadeSpec.PierPileStep;
            float t = grid.SampleClamped(pts[i].X, pts[i].Z);
            EmitCylinder(acc, pts[i].X, pts[i].Z, ManMadeSpec.PierPileR,
                ManMadeSpec.PierPileR, t - 0.5f,
                Math.Max(t, 0f) + ManMadeSpec.PierLift - drop,
                pileCol, 8, 0f);
        }
    }

    /// <summary>Каменная дамба (волнолом/бун/дамба): трапеция, гребень
    /// над уровнем воды, подножие чуть ниже дна.</summary>
    private static void BuildRiprapRun(List<Vector3> pts, TerrainData grid,
        Acc acc)
    {
        int m = pts.Count;
        if (m < 2) return;
        var topL = new Vector3[m];
        var topR = new Vector3[m];
        var botL = new Vector3[m];
        var botR = new Vector3[m];
        for (int i = 0; i < m; i++)
        {
            Vector3 prev = pts[Math.Max(i - 1, 0)];
            Vector3 next = pts[Math.Min(i + 1, m - 1)];
            var dir = next - prev;
            if (dir.LengthSquared() < 1e-8f) dir = Vector3.Forward;
            dir = dir.Normalized();
            var perp = new Vector3(-dir.Z, 0, dir.X);
            float t = grid.SampleClamped(pts[i].X, pts[i].Z);
            float crest = Math.Max(t, 0f) + ManMadeSpec.RiprapCrestRise;
            float baseY = t - 0.3f;
            topL[i] = new Vector3(
                pts[i].X + perp.X * ManMadeSpec.RiprapCrestHalf, crest,
                pts[i].Z + perp.Z * ManMadeSpec.RiprapCrestHalf);
            topR[i] = new Vector3(
                pts[i].X - perp.X * ManMadeSpec.RiprapCrestHalf, crest,
                pts[i].Z - perp.Z * ManMadeSpec.RiprapCrestHalf);
            botL[i] = new Vector3(
                pts[i].X + perp.X * ManMadeSpec.RiprapBaseHalf, baseY,
                pts[i].Z + perp.Z * ManMadeSpec.RiprapBaseHalf);
            botR[i] = new Vector3(
                pts[i].X - perp.X * ManMadeSpec.RiprapBaseHalf, baseY,
                pts[i].Z - perp.Z * ManMadeSpec.RiprapBaseHalf);
        }
        for (int i = 0; i + 1 < m; i++)
        {
            acc.TriUp(topL[i], topL[i + 1], topR[i + 1], RiprapColor);
            acc.TriUp(topL[i], topR[i + 1], topR[i], RiprapColor);
            acc.TriUpN(topL[i], topL[i + 1], botL[i + 1], RiprapColor);
            acc.TriUpN(topL[i], botL[i + 1], botL[i], RiprapColor);
            acc.TriUpN(topR[i], topR[i + 1], botR[i + 1], RiprapColor);
            acc.TriUpN(topR[i], botR[i + 1], botR[i], RiprapColor);
        }
    }

    /// <summary>Галерея конвейера / трубопровод: короб на стойках.</summary>
    private static void BuildTubeRun(List<Vector3> pts, float halfW,
        float lift, float h, float postStep, TerrainData grid, Acc acc,
        Color col)
    {
        int m = pts.Count;
        if (m < 2) return;
        var botL = new Vector3[m]; var botR = new Vector3[m];
        var topL = new Vector3[m]; var topR = new Vector3[m];
        for (int i = 0; i < m; i++)
        {
            Vector3 prev = pts[Math.Max(i - 1, 0)];
            Vector3 next = pts[Math.Min(i + 1, m - 1)];
            var dir = next - prev;
            if (dir.LengthSquared() < 1e-8f) dir = Vector3.Forward;
            dir = dir.Normalized();
            var perp = new Vector3(-dir.Z, 0, dir.X);
            float gy = grid.SampleClamped(pts[i].X, pts[i].Z);
            botL[i] = new Vector3(pts[i].X + perp.X * halfW, gy + lift,
                pts[i].Z + perp.Z * halfW);
            botR[i] = new Vector3(pts[i].X - perp.X * halfW, gy + lift,
                pts[i].Z - perp.Z * halfW);
            topL[i] = new Vector3(pts[i].X + perp.X * halfW, gy + lift + h,
                pts[i].Z + perp.Z * halfW);
            topR[i] = new Vector3(pts[i].X - perp.X * halfW, gy + lift + h,
                pts[i].Z - perp.Z * halfW);
        }
        for (int i = 0; i + 1 < m; i++)
        {
            acc.TriUp(topL[i], topL[i + 1], topR[i + 1], col);
            acc.TriUp(topL[i], topR[i + 1], topR[i], col);
            acc.Tri(botL[i], Vector3.Up, botL[i + 1], Vector3.Up,
                topL[i + 1], Vector3.Up, col);
            acc.Tri(botL[i], Vector3.Up, topL[i + 1], Vector3.Up,
                topL[i], Vector3.Up, col);
            acc.Tri(botR[i], Vector3.Up, botR[i + 1], Vector3.Up,
                topR[i + 1], Vector3.Up, col);
            acc.Tri(botR[i], Vector3.Up, topR[i + 1], Vector3.Up,
                topR[i], Vector3.Up, col);
        }
        double cum = 0, nextPost = 0;
        Vector3 last = pts[0];
        for (int i = 1; i < m; i++)
        {
            cum += pts[i].DistanceTo(last);
            last = pts[i];
            if (cum < nextPost) continue;
            nextPost = cum + postStep;
            float gy = grid.SampleClamped(pts[i].X, pts[i].Z);
            EmitRod(acc,
                new Vector3(pts[i].X, gy - 0.2f, pts[i].Z),
                new Vector3(pts[i].X, gy + lift, pts[i].Z), 0.12f, col);
        }
    }

    /// <summary>Танк/силос: цилиндр по замкнутому кольцу (радиус —
    /// среднее расстояние вершин от центра).</summary>
    private static void EmitTank(List<P2> ring,
        Dictionary<string, string> tags, TerrainData grid, Acc acc,
        float defaultH)
    {
        if (ring.Count < 3) return;
        double cx = 0, cz = 0;
        foreach (var p in ring) { cx += p.X; cz += p.Z; }
        cx /= ring.Count; cz /= ring.Count;
        double r = 0;
        foreach (var p in ring)
            r += Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Z - cz) * (p.Z - cz));
        r /= ring.Count;
        if (r < 1f) return;
        r = Math.Clamp(r, 2f, 25f);
        float gy = grid.SampleClamped((float)cx, (float)cz);
        float h = ManMadeSpec.ParseHeight(tags, defaultH);
        acc.SetMaterial("buildingwall/metal");
        EmitCylinder(acc, (float)cx, (float)cz, (float)r, (float)r,
            gy - 0.3f, gy + h, TankMetalColor, 14, (float)r * 0.16f);
    }

    /// <summary>Опоры ЛЭП вдоль линии (провода — позже, Ф5).</summary>
    private static void BuildPowerLineRun(List<Vector3> pts,
        TerrainData grid, Acc acc)
    {
        int m = pts.Count;
        if (m < 2) return;
        double cum = 0, nextPole = 0;
        Vector3 last = pts[0];
        for (int i = 1; i < m; i++)
        {
            cum += pts[i].DistanceTo(last);
            last = pts[i];
            if (cum < nextPole) continue;
            nextPole = cum + ManMadeSpec.PowerPoleStep;
            float gy = grid.SampleClamped(pts[i].X, pts[i].Z);
            EmitRod(acc,
                new Vector3(pts[i].X, gy - 0.3f, pts[i].Z),
                new Vector3(pts[i].X, gy + ManMadeSpec.PowerPoleH,
                    pts[i].Z), 0.22f, GateMetal);
            Vector3 prev = pts[Math.Max(i - 1, 0)];
            Vector3 next = pts[Math.Min(i + 1, m - 1)];
            var dir = next - prev;
            if (dir.LengthSquared() < 1e-8f) dir = Vector3.Forward;
            dir = dir.Normalized();
            var perp = new Vector3(-dir.Z, 0, dir.X);
            float ty = gy + ManMadeSpec.PowerPoleH - 0.5f;
            EmitRod(acc,
                new Vector3(pts[i].X + perp.X * 2.2f, ty,
                    pts[i].Z + perp.Z * 2.2f),
                new Vector3(pts[i].X - perp.X * 2.2f, ty,
                    pts[i].Z - perp.Z * 2.2f), 0.09f, GateMetal);
        }
    }

    /// <summary>v0.34 (Ф6): объёмный корпус отеля/гостевого дома для
    /// tourism=hotel|guest_house|hostel узлов вне полигонов зданий
    /// (примитив 9-13 м, плоская крыша с парапетом, вход; подпись даёт 5.5).</summary>
    private static void EmitHotelVolume(Acc acc, float x, float z,
        Vector2 lineDir, TerrainData grid, long seed)
    {
        float w = 4.5f + Hash01(seed, 61) * 2.5f;
        float d = 3.0f + Hash01(seed, 62) * 1.5f;
        float hgt = 5.5f + Hash01(seed, 63) * 2.5f;
        var dir = lineDir.LengthSquared() > 1e-8f ? lineDir : Vector2.Right;
        float ang = Hash01(seed, 64) * MathF.Tau;
        dir = new Vector2(MathF.Cos(ang), MathF.Sin(ang));
        var perp = new Vector2(-dir.Y, dir.X);
        acc.SetMaterial("buildingwall/plaster");
        var wall = new Color(0.86f, 0.84f, 0.80f);
        EmitBar(grid, acc, x, z, dir, w, d, 0f, hgt, wall);
        acc.SetMaterial("buildingroof/tar_paper");
        EmitBar(grid, acc, x, z, dir, w + 0.35f, d + 0.35f,
            hgt, hgt + 0.25f, new Color(0.45f, 0.44f, 0.43f));
        // парапет по периметру
        acc.SetMaterial("buildingwall/plaster");
        EmitBar(grid, acc, x + perp.X * d, z + perp.Y * d, dir, w, 0.16f,
            hgt + 0.25f, hgt + 0.55f, wall);
        EmitBar(grid, acc, x - perp.X * d, z - perp.Y * d, dir, w, 0.16f,
            hgt + 0.25f, hgt + 0.55f, wall);
        EmitBar(grid, acc, x + dir.X * w, z + dir.Y * w, perp, d, 0.16f,
            hgt + 0.25f, hgt + 0.55f, wall);
        EmitBar(grid, acc, x - dir.X * w, z - dir.Y * w, perp, d, 0.16f,
            hgt + 0.25f, hgt + 0.55f, wall);
        // вход — тёмный брус на длинной грани
        acc.SetMaterial(null);
        EmitBar(grid, acc, x + perp.X * (d + 0.1f), z + perp.Y * (d + 0.1f),
            dir, 0.6f, 0.14f, 0f, 2.1f, new Color(0.16f, 0.16f, 0.17f));
    }

    /// <summary>v0.67 (Ф15.5): лифтовой павильон highway=elevator
    /// (47 в логах Казани/Минска/Красной пл.) — бетонная будка
    /// 2.8×2.2×3 м с плитой-крышей и дверью на длинной грани
    /// (рецепт EmitHotelVolume, масштаб павильона).</summary>
    private static void EmitElevatorPavilion(Acc acc, float x, float z,
        Vector2 lineDir, TerrainData grid, long seed)
    {
        var dir = lineDir.LengthSquared() > 1e-8f
            ? lineDir
            : new Vector2(MathF.Cos(Hash01(seed, 91) * MathF.Tau),
                MathF.Sin(Hash01(seed, 91) * MathF.Tau));
        var perp = new Vector2(-dir.Y, dir.X);
        var wall = new Color(0.80f, 0.79f, 0.77f);
        float hgt = 3.0f;
        acc.SetMaterial("buildingwall/concrete");
        EmitBar(grid, acc, x, z, dir, 1.4f, 1.1f, 0f, hgt, wall);
        acc.SetMaterial("buildingroof/tar_paper");
        EmitBar(grid, acc, x, z, dir, 1.55f, 1.25f, hgt, hgt + 0.22f,
            new Color(0.45f, 0.44f, 0.43f));
        // дверь на длинной грани — тёмный портал
        acc.SetMaterial(null);
        EmitBar(grid, acc, x + perp.X * (1.1f + 0.06f),
            z + perp.Y * (1.1f + 0.06f),
            dir, 0.5f, 0.06f, 0f, 2.05f, new Color(0.17f, 0.17f, 0.18f));
    }

    /// <summary>v0.67 (Ф15.5): процедурный валун (natural=stone,
    /// historic=stone — 25 в логах центров) — деформированная шумом
    /// сфера на каменном материале; plaque — бронзовая табличка
    /// памятного камня. winding — как в EmitCylinder.</summary>
    private static void EmitBoulder(Acc acc, TerrainData grid,
        float cx, float cz, float gy, long seed, float r, bool plaque)
    {
        acc.SetMaterial("barriersurface/stone");
        float g0 = 0.46f + 0.14f * Hash01(seed, 72);
        var col = new Color(g0, g0 - 0.02f, g0 - 0.05f);
        const int Rings = 5, Seg = 8;
        var verts = new Vector3[Rings + 1, Seg];
        var norms = new Vector3[Rings + 1, Seg];
        for (int i = 0; i <= Rings; i++)
        {
            float phi = MathF.PI * i / Rings - MathF.PI / 2f;
            float cp = MathF.Cos(phi), sp = MathF.Sin(phi);
            for (int j = 0; j < Seg; j++)
            {
                float th = MathF.Tau * j / Seg;
                var dir = new Vector3(MathF.Cos(th) * cp, sp,
                    MathF.Sin(th) * cp);
                // шум-деформация радиуса — «неровный камень»
                float k = 0.78f + 0.44f * Hash01(seed * 31 + i * Seg + j, 71);
                var v = dir * (r * k);
                v.Y *= 0.72f;   // приплюснутость
                verts[i, j] = new Vector3(cx + v.X, gy + r * 0.5f + v.Y,
                    cz + v.Z);
                norms[i, j] = dir;
            }
        }
        for (int i = 0; i < Rings; i++)
            for (int j = 0; j < Seg; j++)
            {
                int j1 = (j + 1) % Seg;
                acc.Tri(verts[i, j], norms[i, j],
                    verts[i, j1], norms[i, j1],
                    verts[i + 1, j1], norms[i + 1, j1], col);
                acc.Tri(verts[i, j], norms[i, j],
                    verts[i + 1, j1], norms[i + 1, j1],
                    verts[i + 1, j], norms[i + 1, j], col);
            }
        if (plaque)
        {
            // бронзовая табличка на южной стороне памятного камня
            acc.SetMaterial("barriersurface/metal");
            EmitBar(grid, acc, cx, cz + r * 0.72f, Vector2.Right,
                0.35f, 0.04f, r * 0.15f, r * 0.15f + 0.35f,
                new Color(0.52f, 0.38f, 0.20f));
        }
    }

    /// <summary>Точечные man_made-объекты порта и города.</summary>
    private static void EmitManMadeNode(string kind, float cx, float cz,
        Vector2 lineDir, TerrainData grid, Acc acc, float heightIn = 0f,
        Result res = null, Dictionary<string, string> tags = null)
    {
        float gy = grid.SampleClamped(cx, cz);
        var across = new Vector2(-lineDir.Y, lineDir.X);
        // v0.33 (Ф6): height узла перекрывает дефолт вида (мачта 20 м,
        // вышка 12, флагшток 12, антенна 15, маяк 12, труба 28, свая 6,
        // створ 5)
        float def = kind switch
        {
            "mast" => 20f, "flagpole" => 12f, "tower" => 12f,
            "antenna" => 15f, "lighthouse" => 12f, "chimney" => 28f,
            "column" => 6f, "beacon" => 5f,
            _ => 0f,
        };
        float h = heightIn > 0 ? Math.Clamp(heightIn, 2f, 60f)
            : def > 0 ? def : 0f;
        switch (kind)
        {
            case "ventilation_shaft":
                if (ObjLoader.Get("infra/ventilation_shaft") != null)
                {
                    var tVS = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 11f + cz * 17f), 92) * MathF.Tau)
                        .Translated(new Vector3(cx, gy, cz));
                    EmitObj(acc, "infra/ventilation_shaft", tVS);
                }
                break;
            case "video_wall":
                if (ObjLoader.Get("infra/video_wall") != null)
                {
                    float yawVW = lineDir.LengthSquared() > 1e-8f
                        ? MathF.Atan2(-lineDir.X, -lineDir.Y)
                        : Hash01((long)(cx * 13f + cz * 19f), 93) * MathF.Tau;
                    var tVW = Transform3D.Identity
                        .Rotated(Vector3.Up, yawVW)
                        .Translated(new Vector3(cx, gy, cz));
                    EmitObj(acc, "infra/video_wall", tVW);
                }
                break;
            case "manhole":
                // v0.61 (заявка №9): канализационный люк (Ø0.78, плоский,
                // чуть выступает над полотном) — случайный поворот
                if (ObjLoader.Get("infra/manhole") != null)
                {
                    var tMH = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 23f + cz * 29f), 94) * MathF.Tau)
                        .Translated(new Vector3(cx, gy + 0.01f, cz));
                    EmitObj(acc, "infra/manhole", tMH);
                }
                break;
            case "water_well":
                // Ф16.4/WP-D: колодец-сруб с воротом
                if (ObjLoader.Get("landmark/water_well") != null)
                {
                    var tWW = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 41f + cz * 43f), 96) * MathF.Tau)
                        .Translated(new Vector3(cx, gy - 0.02f, cz));
                    EmitObj(acc, "landmark/water_well", tWW);
                }
                break;
            case "dovecote":
                // Ф16.4/WP-D: голубятня-башенка
                if (ObjLoader.Get("landmark/dovecote") != null)
                {
                    var tDC = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 47f + cz * 53f), 97) * MathF.Tau)
                        .Translated(new Vector3(cx, gy - 0.02f, cz));
                    EmitObj(acc, "landmark/dovecote", tDC);
                }
                break;
            case "campanile":
                // Ф16.4/WP-D: звонница (узкая колокольня)
                if (ObjLoader.Get("landmark/campanile") != null)
                {
                    var tCM = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 59f + cz * 61f), 98) * MathF.Tau)
                        .Translated(new Vector3(cx, gy - 0.05f, cz));
                    EmitObj(acc, "landmark/campanile", tCM);
                }
                break;
            case "weather_station":
            case "monitoring_station":
                // Ф16.4/WP-D: метео-будка с жалюзи
                if (ObjLoader.Get("infra/weather_shelter") != null)
                {
                    var tWS = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 67f + cz * 71f), 99) * MathF.Tau)
                        .Translated(new Vector3(cx, gy - 0.02f, cz));
                    EmitObj(acc, "infra/weather_shelter", tWS);
                }
                break;
            case "advertising":
                // v0.61 (заявка №9): man_made=advertising — сити-формат
                // (та же модель poster_box, лицом к дороге)
                if (ObjLoader.Get("infra/poster_box") != null)
                {
                    float yawPB = lineDir.LengthSquared() > 1e-8f
                        ? MathF.Atan2(-lineDir.X, -lineDir.Y)
                        : Hash01((long)(cx * 31f + cz * 37f), 95) * MathF.Tau;
                    var tPB = Transform3D.Identity
                        .Rotated(Vector3.Up, yawPB)
                        .Translated(new Vector3(cx, gy - 0.02f, cz));
                    EmitObj(acc, "infra/poster_box", tPB);
                }
                break;
            case "mast":
                // v0.40 (Ф8): решётчатая вышка сотовой связи из OBJ
                // (18-24 м, антенны); фолбэк — палка с 3 оттяжками
                if (ObjLoader.Get("infra/cell_tower") != null)
                {
                    var tMT = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 7f + cz * 13f), 66) * MathF.Tau)
                        .Translated(new Vector3(cx, gy, cz));
                    EmitObj(acc, "infra/cell_tower", tMT);
                    break;
                }
                EmitRod(acc, new Vector3(cx, gy - 0.3f, cz),
                    new Vector3(cx, gy + h, cz), 0.15f, GateMetal);
                float baseAng = MathF.Atan2(lineDir.Y, lineDir.X);
                for (int k = 0; k < 3; k++)
                {
                    float ang = baseAng + MathF.PI * 2f * k / 3f;
                    float dx = MathF.Cos(ang) * 12f;
                    float dz = MathF.Sin(ang) * 12f;
                    float gy2 = grid.SampleClamped(cx + dx, cz + dz);
                    EmitRod(acc, new Vector3(cx, gy + h * 0.9f, cz),
                        new Vector3(cx + dx, gy2, cz + dz), 0.03f, GateMetal);
                }
                break;
            case "crane":
                // v0.39 (Ф7.3): портальный кран из OBJ (стрела вдоль −Z);
                // Ф15.2: разделяем статичный портал и поворотную стрелу
                if (ObjLoader.Get("port/crane") != null)
                {
                    var tCR = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 7f + cz * 13f), 63) * MathF.Tau)
                        .Translated(new Vector3(cx, gy, cz));
                    if (LivingCity.Enabled &&
                        ObjLoader.Get("port/crane#static") != null &&
                        ObjLoader.Get("port/crane#rot") != null)
                    {
                        EmitObj(acc, "port/crane#static", tCR);
                        res?.AnimatedCranes.Add(tCR);
                    }
                    else
                        EmitObj(acc, "port/crane", tCR);
                    break;
                }
                EmitRod(acc,
                    new Vector3(cx + across.X * 3f, gy - 0.3f,
                        cz + across.Y * 3f),
                    new Vector3(cx + across.X * 3f, gy + 9f,
                        cz + across.Y * 3f), 0.35f, CraneColor);
                EmitRod(acc,
                    new Vector3(cx - across.X * 3f, gy - 0.3f,
                        cz - across.Y * 3f),
                    new Vector3(cx - across.X * 3f, gy + 9f,
                        cz - across.Y * 3f), 0.35f, CraneColor);
                EmitBar(grid, acc, cx, cz, across, 3.4f, 0.35f,
                    9f, 10.2f, CraneColor);
                EmitBar(grid, acc, cx + lineDir.X * 5f, cz + lineDir.Y * 5f,
                    lineDir, 6.5f, 0.3f, 10.2f, 11.6f, CraneColor);
                break;
            case "column":
                EmitRod(acc, new Vector3(cx, gy - 0.3f, cz),
                    new Vector3(cx, gy + h, cz), 0.5f, GateMetal);
                break;
            case "water_tower":
                // v0.39 (Ф7.3): кирпичная водонапорная башня из OBJ;
                // фолбэк — ствол с баком-цилиндром
                if (ObjLoader.Get("landmark/water_tower") != null)
                {
                    var tWT = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 5f + cz * 11f), 64) * MathF.Tau)
                        .Translated(new Vector3(cx, gy, cz));
                    EmitObj(acc, "landmark/water_tower", tWT);
                    break;
                }
                EmitCylinder(acc, cx, cz, 2.2f, 2.0f, gy, gy + 12f,
                    new Color(0.55f, 0.38f, 0.30f), 10);
                EmitCylinder(acc, cx, cz, 3.0f, 3.0f, gy + 12f, gy + 17f,
                    new Color(0.58f, 0.40f, 0.32f), 10);
                break;
            case "flagpole":
                // v0.40 (Ф8): флагшток с флагом (alpha-png) из OBJ;
                // фолбэк — голый столб
                if (ObjLoader.Get("landmark/flagpole") != null)
                {
                    var tFP = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 9f + cz * 3f), 67) * MathF.Tau)
                        .Translated(new Vector3(cx, gy, cz));
                    EmitObj(acc, "landmark/flagpole", tFP);
                    break;
                }
                EmitRod(acc, new Vector3(cx, gy - 0.2f, cz),
                    new Vector3(cx, gy + h, cz), 0.08f, GateMetal);
                break;
            case "chimney":
                // v0.40 (Ф8): труба с полосами из OBJ (H 25, масштаб под
                // тег height); фолбэк — цилиндр
                if (ObjLoader.Get("landmark/chimney_stack") != null)
                {
                    float sCH = h > 0 ? Math.Clamp(h / 25f, 0.75f, 1.4f) : 1f;
                    var tCH = Transform3D.Identity
                        .Scaled(Vector3.One * sCH)
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 3f + cz * 17f), 68) * MathF.Tau)
                        .Translated(new Vector3(cx, gy, cz));
                    EmitObj(acc, "landmark/chimney_stack", tCH);
                    res?.ChimneyTops.Add(new Vector3(cx,
                        gy + 25f * sCH + 0.15f, cz));
                    break;
                }
                EmitCylinder(acc, cx, cz, 1.3f, 1.0f, gy - 0.3f, gy + h,
                    ChimneyColor, 10, 1.2f);
                // v0.36: верх трубы — точка эмиттера дыма (Main)
                res?.ChimneyTops.Add(new Vector3(cx, gy + h + 0.15f, cz));
                break;
            case "tower":
                // v0.40 (Ф8): профиль по tower:type — обзорная вышка,
                // мачта освещения, вышка связи; фолбэк — бокс-ствол
                string tt2 = tags != null &&
                    tags.TryGetValue("tower:type", out string ttv)
                    ? ttv : null;
                string towerModel =
                    tt2 == "observation" ? "landmark/observation_tower" :
                    tt2 == "lighting" ? "landmark/light_tower" :
                    tt2 == "communication" || tt2 == "radio"
                        ? "infra/cell_tower" : null;
                if (towerModel != null && ObjLoader.Get(towerModel) != null)
                {
                    var tTW = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 11f + cz * 7f), 69) * MathF.Tau)
                        .Translated(new Vector3(cx, gy, cz));
                    EmitObj(acc, towerModel, tTW);
                    break;
                }
                EmitBar(grid, acc, cx, cz, across, 1.4f, 1.4f,
                    0f, h, GateMetal);
                break;
            case "lighthouse":
                // v0.40 (Ф8): маяк из OBJ; Ф15.2 — маячный огонёк на вершине
                if (ObjLoader.Get("landmark/lighthouse") != null)
                {
                    var tLH = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 5f + cz * 19f), 70) * MathF.Tau)
                        .Translated(new Vector3(cx, gy, cz));
                    EmitObj(acc, "landmark/lighthouse", tLH);
                    res?.BeaconTops.Add(new Vector3(cx, gy + 13.45f, cz));
                    break;
                }
                EmitCylinder(acc, cx, cz, 2.2f, 1.4f, gy - 0.3f, gy + h,
                    LighthouseColor, 12, 0f);
                EmitCylinder(acc, cx, cz, 1.1f, 1.1f, gy + h, gy + h + 1.6f,
                    BeaconColor, 10, 0.4f);
                res?.BeaconTops.Add(new Vector3(cx, gy + h + 1.1f, cz));
                break;
            case "antenna":
                EmitRod(acc, new Vector3(cx, gy - 0.2f, cz),
                    new Vector3(cx, gy + h, cz), 0.06f, GateMetal);
                break;
            case "beacon":
                EmitRod(acc, new Vector3(cx, gy - 0.2f, cz),
                    new Vector3(cx, gy + h, cz), 0.1f, BeaconColor);
                break;
            case "storage_tank":
                // v0.40 (Ф8): ёмкость/силос из OBJ (масштаб под height);
                // фолбэк — цилиндр
                if (ObjLoader.Get("landmark/tank_silo") != null)
                {
                    float sTK = h > 0 ? Math.Clamp(h / 10f, 0.7f, 1.4f) : 1f;
                    var tTK = Transform3D.Identity
                        .Scaled(Vector3.One * sTK)
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 13f + cz * 5f), 71) * MathF.Tau)
                        .Translated(new Vector3(cx, gy, cz));
                    EmitObj(acc, "landmark/tank_silo", tTK);
                    break;
                }
                EmitCylinder(acc, cx, cz, 4f, 4f, gy - 0.3f, gy + 8f,
                    TankMetalColor, 14, 0.7f);
                break;
            case "street_cabinet":
                if (ObjLoader.Get("infra/transformer_box") != null)
                {
                    var tSC = Transform3D.Identity
                        .Scaled(new Vector3(0.55f, 0.55f, 0.55f))
                        .Rotated(Vector3.Up, MathF.Atan2(-lineDir.Y, lineDir.X))
                        .Translated(new Vector3(cx, gy, cz));
                    EmitObj(acc, "infra/transformer_box", tSC);
                }
                break;
            case "surveillance":
                // v0.40 (Ф8): камера наблюдения на стойке 3.5 м
                if (ObjLoader.Get("infra/cctv_cam") != null)
                {
                    float py = gy + 3.5f;
                    EmitRod(acc, new Vector3(cx, gy - 0.2f, cz),
                        new Vector3(cx, py, cz), 0.05f, GateMetal);
                    var tSV = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 7f + cz * 23f), 72) * MathF.Tau)
                        .Translated(new Vector3(cx, py, cz));
                    EmitObj(acc, "infra/cctv_cam", tSV);
                    break;
                }
                EmitRod(acc, new Vector3(cx, gy - 0.2f, cz),
                    new Vector3(cx, gy + 3.5f, cz), 0.05f, GateMetal);
                break;
            case "cross":
                // v0.40 (Ф8): обетный крест из OBJ; фолбэк — столб с
                // перекладиной
                if (ObjLoader.Get("landmark/wayside_cross") != null)
                {
                    var tCR2 = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            Hash01((long)(cx * 3f + cz * 31f), 73) * MathF.Tau)
                        .Translated(new Vector3(cx, gy, cz));
                    EmitObj(acc, "landmark/wayside_cross", tCR2);
                    break;
                }
                EmitRod(acc, new Vector3(cx, gy - 0.2f, cz),
                    new Vector3(cx, gy + 3f, cz), 0.08f, GateMetal);
                EmitBar(acc, new Vector3(cx, gy + 2.2f, cz),
                    new Vector3(cx + 0.7f, gy + 2.2f, cz), 0.08f, GateMetal);
                EmitBar(acc, new Vector3(cx, gy + 2.2f, cz),
                    new Vector3(cx, gy + 2.2f, cz + 0.7f), 0.08f, GateMetal);
                break;
        }
    }

    /// <summary>Точечные power-узлы: transformer/substation — короб (v0.40,
    /// Ф8, будка из OBJ, фолбэк — бокс); tower/pole — опоры ЛЭП (v0.60,
    /// заявка №8: ВЛ-опора pylon_35 / СВ-95 pole_power, ориентация по линии).</summary>
    private static void EmitPowerNode(string kind, float cx, float cz,
        Vector2 lineDir, TerrainData grid, Acc acc)
    {
        if (kind == "tower" || kind == "pole")
        {
            float gy = grid.SampleClamped(cx, cz);
            Vector2 dir = lineDir.LengthSquared() > 1e-8f ? lineDir : Vector2.Right;
            if (kind == "tower")
                EmitHVPole(acc, cx, cz, gy, dir);
            else
                EmitPole(acc, cx, cz, gy, 9.6f, 0.75f, dir, true);
            return;
        }
        if (kind == "catenary_mast")
        {
            // v0.61 (заявка №9): опора контактной сети трамвая/троллейбуса
            // (7.5 м, консоль вдоль линии)
            if (ObjLoader.Get("infra/catenary_mast") != null)
            {
                Vector2 dirC = lineDir.LengthSquared() > 1e-8f
                    ? lineDir : Vector2.Right;
                var tC = Transform3D.Identity
                    .Rotated(Vector3.Up, MathF.Atan2(-dirC.Y, dirC.X))
                    .Translated(new Vector3(cx, grid.SampleClamped(cx, cz), cz));
                EmitObj(acc, "infra/catenary_mast", tC);
            }
            return;
        }
        // Ф16.4/WP-C: switchgear/converter/compensator — РТП-будка,
        // generator — дизель-генераторный контейнер
        string wpCModel = kind == "generator"
            ? "infra/genset_container" : "infra/switchgear_box";
        if ((kind is "switchgear" or "converter" or "compensator"
                or "generator") && ObjLoader.Get(wpCModel) != null)
        {
            Vector2 dirP = lineDir.LengthSquared() > 1e-8f
                ? lineDir : Vector2.Right;
            var tP16 = Transform3D.Identity
                .Rotated(Vector3.Up, MathF.Atan2(-dirP.Y, dirP.X))
                .Translated(new Vector3(cx,
                    grid.SampleClamped(cx, cz) - 0.05f, cz));
            EmitObj(acc, wpCModel, tP16);
            return;
        }
        if (ObjLoader.Get("infra/transformer_box") != null)
        {
            var t = Transform3D.Identity
                .Rotated(Vector3.Up,
                    Hash01((long)(cx * 17f + cz * 9f), 74) * MathF.Tau)
                .Translated(new Vector3(cx, grid.SampleClamped(cx, cz), cz));
            EmitObj(acc, "infra/transformer_box", t);
            return;
        }
        EmitBar(grid, acc, cx, cz, Vector2.Right, 1.4f, 1.1f,
            0.2f, 2.6f, TransformerColor);
    }

    /// <summary>Три трансформаторных короба вдоль длинной оси площадки
    /// подстанции.</summary>
    private static void EmitTransformerBoxes(List<P2> ring,
        TerrainData grid, Acc acc)
    {
        float minX = float.MaxValue, maxX = float.MinValue;
        float minZ = float.MaxValue, maxZ = float.MinValue;
        foreach (var p in ring)
        {
            minX = Math.Min(minX, (float)p.X);
            maxX = Math.Max(maxX, (float)p.X);
            minZ = Math.Min(minZ, (float)p.Z);
            maxZ = Math.Max(maxZ, (float)p.Z);
        }
        bool alongX = maxX - minX >= maxZ - minZ;
        var axis = alongX ? new Vector2(1, 0) : new Vector2(0, 1);
        float lo = alongX ? minX : minZ;
        float hi = alongX ? maxX : maxZ;
        float cross = alongX ? (minZ + maxZ) / 2f : (minX + maxX) / 2f;
        for (int k = 0; k < 3; k++)
        {
            float t = lo + (hi - lo) * (0.25f + 0.25f * k);
            float px = alongX ? t : cross;
            float pz = alongX ? cross : t;
            // v0.40: полигоны подстанций остаются процедурными (185
            // площадок × 3 OBJ-короба = +0.55 млн вершин — OOM llvmpipe);
            // OBJ-будка — только на узлах power=*
            EmitBar(grid, acc, px, pz, axis, 1.7f, 1.2f, 0.2f, 2.6f,
                TransformerColor);
        }
    }

    // ------------------------------------------------------------------
    // Фаза 3 (v0.15): «Живой слой» — POI-инстансинг через MultiMesh.
    // ------------------------------------------------------------------

    /// <summary>Детерминированный хеш [0..1) из (seed, номер).</summary>
    private static float Hash01(long seed, int k)
    {
        uint h = (uint)(seed * 0x9E3779B1L + k * 0x85EBCA6BL);
        h ^= h >> 13;
        h *= 0xC2B2AE35U;
        h ^= h >> 16;
        return (h & 0xFFFFFF) / (float)0xFFFFFF;
    }

    /// <summary>Высота из тега узла (height / building:height): «12»,
    /// «12.5», «12 m», «12 м» → метры; 0 — нет тега.</summary>
    private static float TagHeight(Dictionary<string, string> tags)
    {
        if (tags == null) return 0f;
        foreach (var key in new[] { "height", "building:height" })
        {
            string raw = tags.GetValueOrDefault(key);
            if (string.IsNullOrEmpty(raw)) continue;
            raw = raw.Trim().TrimEnd('m', 'м', 'M', 'М', ' ').Trim();
            if (float.TryParse(raw, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out float h) && h > 0.3f) return h;
        }
        return 0f;
    }

    private static void AddPoi(Result res, string name, bool useColors,
        Transform3D t, Color col)
    {
        if (!res.PoiMap.TryGetValue(name, out PoiGroup g))
        {
            g = new PoiGroup
            {
                Name = name,
                // Ф16.1: в отложенном билде SurfaceTool нельзя — печёт CommitPending
                Mesh = _deferred ? null : PoiMesh.Bake(name),
                UseColors = useColors,
            };
            res.Poi.Add(g);
            res.PoiMap[name] = g;
        }
        g.Xforms.Add(t);
        if (useColors) g.Colors.Add(col);
    }

    private static readonly Dictionary<string, ArrayMesh> _objArrayMeshCache = new();

    private static string SanitizePoiName(string key) =>
        "obj_" + key.Replace('/', '_').Replace('@', '_').Replace('.', '_');

    /// <summary>v0.48 (Ф10.9): собирает и кеширует ArrayMesh из ObjLoader.ObjMesh
    /// для MultiMesh-инстансинга. При tintMat != null разделяет модель на
    /// непокрашенную часть (onlyTint=false) и покрашенную (onlyTint=true, UseColors=true).</summary>
    internal static ArrayMesh GetOrBuildObjArrayMesh(string name,
        string texOverride = null, string tintMat = null, bool onlyTint = false)
    {
        string cacheKey = $"{name}|{texOverride ?? ""}|{tintMat ?? ""}|{(onlyTint ? 1 : 0)}";
        if (_objArrayMeshCache.TryGetValue(cacheKey, out ArrayMesh cached))
            return cached;
        var obj = ObjLoader.Get(name);
        if (obj == null) return null;
        var mesh = new ArrayMesh();
        foreach (var g in obj.Groups)
        {
            if (g.V.Count == 0) continue;
            if (tintMat != null)
            {
                bool isT = g.Mat == tintMat;
                if (onlyTint != isT) continue;
            }
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = g.V.ToArray();
            arrays[(int)Mesh.ArrayType.Normal] = g.N.ToArray();
            var cols = new Color[g.V.Count];
            var white = new Color(1f, 1f, 1f);
            for (int i = 0; i < cols.Length; i++) cols[i] = white;
            arrays[(int)Mesh.ArrayType.Color] = cols;
            if (g.Uv.Count == g.V.Count)
                arrays[(int)Mesh.ArrayType.TexUV] = g.Uv.ToArray();
            int idx = mesh.GetSurfaceCount();
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            string matKey = "prop/" + name + "/" + g.Mat +
                (texOverride != null && g.Mat == "plate" ? "@" + texOverride : "");
            mesh.SurfaceSetMaterial(idx, PropMat(matKey));
        }
        ArrayMesh result = mesh.GetSurfaceCount() > 0 ? mesh : null;
        _objArrayMeshCache[cacheKey] = result;
        return result;
    }

    private static void AddObjPoiInstance(Result res, string groupKey,
        PoiProto proto, bool useColors, Transform3D t, Color col,
        string pickModel = null)
    {
        if (proto == null || proto.Empty) return;
        string poiName = SanitizePoiName(groupKey);
        if (!res.PoiMap.TryGetValue(poiName, out PoiGroup g))
        {
            g = new PoiGroup
            {
                Name = poiName,
                Mesh = proto.Mesh,
                UseColors = useColors,
                // Ф16.1: ключи прототипа — CommitPending резолвит ArrayMesh
                ProtoName = proto.Name,
                ProtoTex = proto.Tex,
                ProtoTint = proto.Tint,
                ProtoOnlyTint = proto.OnlyTint,
            };
            res.Poi.Add(g);
            res.PoiMap[poiName] = g;
        }
        g.Xforms.Add(t);
        if (useColors) g.Colors.Add(col);
        // v0.68: журнал для прокси-пикера — мировой AABB модели в инстансе
        if (CollectPicks && pickModel != null)
        {
            var wb = t * proto.Box;
            res.PoiInstLog.Add((t, wb.Position, wb.Position + wb.Size,
                pickModel));
        }
    }

    /// <summary>Дерево: масштаб/наклон/поворот из хеша id; ствол и крона
    /// с общим трансформом (крона — с вариацией цвета).</summary>
    private static void AddTree(Result res, float x, float z,
        TerrainData grid, long seed, float extraLift = 0f)
    {
        float y = grid.SampleClamped(x, z) + extraLift;
        float s = 0.8f + 0.5f * Hash01(seed, 1);
        var t = Transform3D.Identity;
        t = t.Scaled(new Vector3(s, s * (0.9f + 0.2f * Hash01(seed, 4)), s));
        t = t.Rotated(Vector3.Right, (Hash01(seed, 3) - 0.5f) * 0.18f);
        t = t.Rotated(Vector3.Up, Hash01(seed, 2) * MathF.Tau);
        t = t.Translated(new Vector3(x, y - 0.05f, z));
        AddPoi(res, "tree_trunk", false, t, new Color(1, 1, 1));
        AddPoi(res, "tree_crown", true, t,
            Color.FromHsv(0.26f + 0.10f * Hash01(seed, 5),
                0.5f + 0.2f * Hash01(seed, 6),
                0.5f + 0.25f * Hash01(seed, 7)));
    }

    /// <summary>Врезка OBJ-пропа (v0.23): треугольники из кеша ObjLoader
    /// с базисом трансформа — в per-material буферы acc с UV модели.
    /// v0.39: tint — перекраска группы tintMat (листва деревьев),
    /// остальные группы — белые.</summary>
    private static void EmitObj(Acc acc, string name, Transform3D t,
        Color tint = default, string tintMat = null)
    {
        if (PropInstancingEnabled && _activeRes != null)
        {
            var whiteInst = new Color(1f, 1f, 1f);
            if (tint == default) tint = whiteInst;
            if (tintMat == null)
            {
                var proto = GetOrBuildObjProto(name);
                if (!proto.Empty)
                {
                    AddObjPoiInstance(_activeRes, name, proto, false, t,
                        whiteInst, name);
                    _activeRes.InstancedPropCount++;
                }
            }
            else
            {
                var amBase = GetOrBuildObjProto(name, null, tintMat, false);
                var amTint = GetOrBuildObjProto(name, null, tintMat, true);
                if (!amBase.Empty)
                    AddObjPoiInstance(_activeRes, name + "_base", amBase,
                        false, t, whiteInst, name);
                if (!amTint.Empty)
                    AddObjPoiInstance(_activeRes, name + "_" + tintMat, amTint,
                        true, t, tint, name);
                if (!amBase.Empty || !amTint.Empty)
                    _activeRes.InstancedPropCount++;
            }
            return;
        }
        var mesh = ObjLoader.Get(name);
        if (mesh == null) return;
        var b = t.Basis;
        var white = new Color(1f, 1f, 1f);
        if (tint == default) tint = white;
        foreach (var g in mesh.Groups)
        {
            acc.SetMaterial("prop/" + name + "/" + g.Mat);
            var col = g.Mat == tintMat ? tint : white;
            for (int i = 0; i + 2 < g.V.Count; i += 3)
            {
                var a = b * g.V[i] + t.Origin;
                var b1 = b * g.V[i + 1] + t.Origin;
                var c = b * g.V[i + 2] + t.Origin;
                var na = (b * g.N[i]).Normalized();
                var n1 = (b * g.N[i + 1]).Normalized();
                var n2 = (b * g.N[i + 2]).Normalized();
                acc.Tri(a, na, b1, n1, c, n2, col,
                    g.Uv[i], g.Uv[i + 1], g.Uv[i + 2]);
            }
        }
    }

    /// <summary>v0.47 (Ф10.4): EmitObj с перегрузкой альбедо одной группы.
    /// Ключ материала получает "@tex" суффикс (клоны sign_parking с
    /// табличками restriction-знаков, см. PropMat).</summary>
    private static void EmitObjTex(Acc acc, string name, string texOverride,
        Transform3D t)
    {
        if (PropInstancingEnabled && _activeRes != null)
        {
            var proto = GetOrBuildObjProto(name, texOverride);
            if (!proto.Empty)
            {
                AddObjPoiInstance(_activeRes, name + "@" + texOverride,
                    proto, false, t, new Color(1f, 1f, 1f));
                _activeRes.InstancedPropCount++;
            }
            return;
        }
        var mesh = ObjLoader.Get(name);
        if (mesh == null) return;
        var b = t.Basis;
        var white = new Color(1f, 1f, 1f);
        foreach (var g in mesh.Groups)
        {
            acc.SetMaterial("prop/" + name + "/" + g.Mat +
                (g.Mat == "plate" ? "@" + texOverride : ""));
            for (int i = 0; i + 2 < g.V.Count; i += 3)
            {
                var a = b * g.V[i] + t.Origin;
                var b1 = b * g.V[i + 1] + t.Origin;
                var c = b * g.V[i + 2] + t.Origin;
                var na = (b * g.N[i]).Normalized();
                var n1 = (b * g.N[i + 1]).Normalized();
                var n2 = (b * g.N[i + 2]).Normalized();
                acc.Tri(a, na, b1, n1, c, n2, white,
                    g.Uv[i], g.Uv[i + 1], g.Uv[i + 2]);
            }
        }
    }

    /// <summary>v0.47 (Ф10.4): значение restriction → файл таблички
    /// (props/infra/sign_parking/, заявка №6). null — значение не покрыто
    /// (прочие restriction:* скипаются).</summary>
    internal static string RestrictionTexFor(string val) => val switch
    {
        "no_u_turn" => "sign_no_u_turn.png",
        "no_left_turn" => "sign_no_left_turn.png",
        "no_right_turn" => "sign_no_right_turn.png",
        "no_straight_on" => "sign_no_straight_on.png",
        "only_straight_on" => "sign_only_straight_on.png",
        "only_left_turn" => "sign_only_left_turn.png",
        "only_right_turn" => "sign_only_right_turn.png",
        _ => null,
    };

    /// <summary>v0.47 (Ф10.3): пелёнг direction=* (градусы, 0=N по часовой
    /// стрелке) → yaw модели так, чтобы лицевая сторона (+Z) смотрела в
    /// пелёнг. Мир: x — восток, z — юг (OsmGeoFrame.ToWorld).</summary>
    internal static float BearingYaw(float deg)
    {
        float rad = deg * MathF.PI / 180f;
        return MathF.Atan2(MathF.Sin(rad), -MathF.Cos(rad));
    }

    /// <summary>v0.47 (Ф10.4): знак ограничения на via-узле restriction-
    /// отношения (первый обработчик отношений в пайплайне, до
    /// мультиполигонов). Ориентация — навстречу движению: последний
    /// сегмент from-way до via; табличка — по значению restriction,
    /// геометрия — существующий sign_parking. via-way/segment, значения
    /// без табличек и via за краем выгрузки скипаются.</summary>
    private static void EmitRestrictionSign(OsmRelation rel,
        Dictionary<long, OsmWay> wayById,
        Dictionary<long, (float x, float z)> viaPos, OsmGeoFrame frame,
        float extent, TerrainData grid, Acc barAcc, Result res,
        int stackIdx = 0)
    {
        string tex = RestrictionTexFor(rel.Tags.GetValueOrDefault("restriction"));
        OsmMember via = null;
        if (rel.Members != null)
            foreach (OsmMember mm in rel.Members)
                if (mm.Role == "via") { via = mm; break; }
        if (tex == null || via == null || via.Type != "node" ||
            !viaPos.TryGetValue(via.Ref, out var vp) ||
            vp.x < 0 || vp.z < 0 || vp.x > extent || vp.z > extent)
        {
            res.RestrictionSkipped++;
            return;
        }
        // Направление движения: последний сегмент from-way до via
        // (знак стоит на подходе к перекрёстку, лицом к водителю).
        Vector2 travel = Vector2.Right;
        if (rel.Members != null)
            foreach (OsmMember mm in rel.Members)
            {
                if (mm.Role != "from" || mm.Type != "way" ||
                    !wayById.TryGetValue(mm.Ref, out OsmWay fw) ||
                    fw.Geometry is not { Length: >= 2 }) continue;
                int idx = fw.NodeIds != null
                    ? Array.IndexOf(fw.NodeIds, via.Ref) : -1;
                if (idx < 0) idx = fw.Geometry.Length - 1;
                idx = Math.Min(idx, fw.Geometry.Length - 1);
                int i0 = Math.Max(idx - 1, 0);
                var (x0, z0) = frame.ToWorld(fw.Geometry[i0][0],
                    fw.Geometry[i0][1]);
                var (x1, z1) = frame.ToWorld(fw.Geometry[idx][0],
                    fw.Geometry[idx][1]);
                var d = new Vector2((float)(x1 - x0), (float)(z1 - z0));
                if (d.LengthSquared() > 1e-8f) { travel = d.Normalized(); break; }
            }
        float gy = grid.SampleClamped(vp.x, vp.z);
        if (gy < -1.2f) { res.RestrictionSkipped++; return; }   // вода
        var t = Transform3D.Identity
            .Rotated(Vector3.Up, MathF.Atan2(-travel.X, -travel.Y))
            // v0.47.1: несколько ограничений на одном via-узле — стопка
            // табличек по +0.62 м (иначе копланарные щиты z-fight)
            .Translated(new Vector3(vp.x, gy + 0.62f * stackIdx, vp.z));
        EmitObjTex(barAcc, "infra/sign_parking", tex, t);
        res.RestrictionCount++;
    }

    /// <summary>Блоб-сфера кроны (v0.23): эллипсоид Rings×Segs с шумовым
    /// смещением вершин — вместо MultiMesh-конусов, шов по меридиану
    /// замкнут обходом.</summary>
    private static void EmitBlob(Acc acc, float cx, float cy, float cz,
        float rx, float ry, float rz, Color col, long seed)
    {
        const int Rings = 5, Segs = 9;
        Vector3 Pt(float phi, float th, float rScale)
        {
            float nz = 0.85f + 0.3f *
                Hash01(seed + (int)(phi * 10) * 31 + (int)(th * 10) * 17, 2);
            float sr = rx * rScale * nz, sy = ry * rScale * nz,
                  sz = rz * rScale * nz;
            return new Vector3(
                cx + sr * MathF.Cos(phi) * MathF.Sin(th),
                cy + sy * MathF.Sin(phi),
                cz + sz * MathF.Cos(phi) * MathF.Cos(th));
        }
        Vector3 Norm(Vector3 p) => new(
            (p.X - cx) / MathF.Max(rx * rx, 1e-4f), (p.Y - cy) /
                MathF.Max(ry * ry, 1e-4f),
            (p.Z - cz) / MathF.Max(rz * rz, 1e-4f));
        for (int r = 0; r < Rings; r++)
        {
            float phi0 = MathF.PI * r / Rings - MathF.PI / 2;
            float phi1 = MathF.PI * (r + 1) / Rings - MathF.PI / 2;
            for (int s = 0; s < Segs; s++)
            {
                float th0 = MathF.Tau * s / Segs;
                float th1 = MathF.Tau * (s + 1) / Segs;
                var p00 = Pt(phi0, th0, 1);
                var p10 = Pt(phi1, th0, 1);
                var p11 = Pt(phi1, th1, 1);
                var p01 = Pt(phi0, th1, 1);
                acc.Tri(p00, Norm(p00).Normalized(), p10,
                    Norm(p10).Normalized(), p11, Norm(p11).Normalized(), col);
                acc.Tri(p00, Norm(p00).Normalized(), p11,
                    Norm(p11).Normalized(), p01, Norm(p01).Normalized(), col);
            }
        }
    }

    /// <summary>Вертикальный quad кроны (поворот вокруг оси дерева),
    /// UV на весь тайл листвы. COLOR.a — вес покачивания ветром.</summary>
    private static void EmitQuadV(Acc acc, float x, float z, float y0,
        float y1, float w, float angDeg, Color col)
    {
        float a = angDeg * MathF.PI / 180f;
        float ca = MathF.Cos(a), sa = MathF.Sin(a);
        Vector3 P(float lx, float ly) => new(x + lx * ca, ly, z + lx * sa);
        var n = new Vector3(-sa, 0, ca);
        var b0 = P(-w / 2, y0); var b1 = P(w / 2, y0);
        var t1 = P(w / 2, y1); var t0 = P(-w / 2, y1);
        acc.Tri(b0, n, b1, n, t1, n, col,
            new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0));
        acc.Tri(b0, n, t1, n, t0, n, col,
            new Vector2(0, 1), new Vector2(1, 0), new Vector2(0, 0));
    }

    /// <summary>Горизонтальная «юбка» кроны.</summary>
    private static void EmitQuadH(Acc acc, float x, float z, float y,
        float w, Color col)
    {
        var n = Vector3.Up;
        var p0 = new Vector3(x - w / 2, y, z - w / 2);
        var p1 = new Vector3(x + w / 2, y, z - w / 2);
        var p2 = new Vector3(x + w / 2, y, z + w / 2);
        var p3 = new Vector3(x - w / 2, y, z + w / 2);
        acc.Tri(p0, n, p1, n, p2, n, col,
            new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1));
        acc.Tri(p0, n, p2, n, p3, n, col,
            new Vector2(0, 0), new Vector2(1, 1), new Vector2(0, 1));
    }

    // ------------------------------------------------------------------
    // v0.27 (Ф9.3): провода. OSM power=line — порталы 110 кВ с 3
    // проводами; улицы жилой зоны — деревянные А-опоры с 2 проводами
    // (процедура: в OSM Ейска низковольтных линий нет, маркер эталона).
    // ------------------------------------------------------------------

    /// <summary>Брус между двумя точками (ноги опор, траверсы,
    /// сегменты проводов).</summary>
    private static void EmitBar(Acc acc, Vector3 a, Vector3 b, float hw,
        Color col)
    {
        var u = b - a;
        float len = u.Length();
        if (len < 1e-4f) return;
        u /= len;
        var v = MathF.Abs(u.Y) > 0.95f ? Vector3.Right : Vector3.Up;
        var w = u.Cross(v).Normalized();
        v = w.Cross(u).Normalized();
        Vector3 P(Vector3 base0, float dv, float dw) =>
            base0 + v * dv + w * dw;
        var corners = new Vector3[8];
        corners[0] = P(a, -hw, -hw); corners[1] = P(a, hw, -hw);
        corners[2] = P(a, hw, hw);  corners[3] = P(a, -hw, hw);
        corners[4] = P(b, -hw, -hw); corners[5] = P(b, hw, -hw);
        corners[6] = P(b, hw, hw);  corners[7] = P(b, -hw, hw);
        void Q(int i0, int i1, int i2, int i3)
        {
            acc.Tri(corners[i0], Vector3.Up, corners[i1], Vector3.Up,
                corners[i2], Vector3.Up, col);
            acc.Tri(corners[i0], Vector3.Up, corners[i2], Vector3.Up,
                corners[i3], Vector3.Up, col);
        }
        Q(0, 1, 5, 4); Q(1, 2, 6, 5); Q(2, 3, 7, 6);
        Q(3, 0, 4, 7); Q(0, 3, 2, 1); Q(4, 5, 6, 7);
    }

    /// <summary>Catenary-провод между точками подвеса: полилиния с
    /// провисом ~2-3% пролёта.</summary>
    private static void EmitWire(Acc acc, Vector3 a, Vector3 b, float sag,
        Color col, int segs = 4)
    {
        Vector3 prev = a;
        for (int k = 1; k <= segs; k++)
        {
            float t = (float)k / segs;
            var p = a.Lerp(b, t);
            p.Y -= sag * 4f * t * (1f - t);
            EmitBar(acc, prev, p, 0.045f, col);
            prev = p;
        }
    }

    /// <summary>Опора: OBJ-опора СВ-95 (v0.39, 9.6 м, траверса ±0.75 на
    /// 8.9 м, масштаб под h) или деревянная А-опора-фолбэк: ноги,
    /// траверса поперёк dir, изоляторы. Возвращает точки подвеса проводов.</summary>
    private static List<Vector3> EmitPole(Acc acc, float x, float z,
        float gy, float h, float armHalf, Vector2 dir, bool topPin)
    {
        // v0.39 (Ф5): модель props/infra/pole_power; траверса модели
        // (ось X) — поперёк линии, штыри — концы траверсы (8.98·s)
        if (ObjLoader.Get("infra/pole_power") != null)
        {
            float s = h / 9.6f;
            var perpM = new Vector2(-dir.Y, dir.X);
            var t = Transform3D.Identity
                .Scaled(Vector3.One * s)
                .Rotated(Vector3.Up, MathF.Atan2(-perpM.Y, perpM.X))
                .Translated(new Vector3(x, gy - 0.05f, z));
            EmitObj(acc, "infra/pole_power", t);
            var pinsM = new List<Vector3>();
            float halfM = 0.72f * s;
            float pyM = gy + 8.98f * s;
            if (topPin)
                pinsM.Add(new Vector3(x, gy + h + 0.25f * s, z));
            pinsM.Add(new Vector3(x - perpM.X * halfM, pyM, z - perpM.Y * halfM));
            pinsM.Add(new Vector3(x + perpM.X * halfM, pyM, z + perpM.Y * halfM));
            return pinsM;
        }
        var wood = new Color(0.62f, 0.53f, 0.43f);
        var woodDark = new Color(0.52f, 0.44f, 0.35f);
        var insul = new Color(0.62f, 0.63f, 0.65f);
        var wire = new Color(0.16f, 0.16f, 0.17f);
        float lean = h * 0.10f;
        Vector2 perp = new(-dir.Y, dir.X);
        // ноги А-рамы
        var top = new Vector3(x, gy + h, z);
        EmitBar(acc, new Vector3(x - perp.X * 0.45f, gy - 0.2f,
                z - perp.Y * 0.45f),
            new Vector3(top.X - perp.X * lean * 0.2f, top.Y - 0.3f,
                top.Z - perp.Y * lean * 0.2f),
            0.11f, wood);
        EmitBar(acc, new Vector3(x + perp.X * 0.45f, gy - 0.2f,
                z + perp.Y * 0.45f),
            new Vector3(top.X + perp.X * lean * 0.2f, top.Y - 0.3f,
                top.Z + perp.Y * lean * 0.2f),
            0.11f, wood);
        // траверса поперёк линии
        var aL = new Vector3(x - perp.X * armHalf, gy + h - 0.5f,
                z - perp.Y * armHalf);
        var aR = new Vector3(x + perp.X * armHalf, gy + h - 0.5f,
                z + perp.Y * armHalf);
        EmitBar(acc, aL, aR, 0.07f, woodDark);
        var pins = new List<Vector3>();
        if (topPin)
        {
            pins.Add(new Vector3(x, gy + h + 0.25f, z));
            EmitBar(acc, top, new Vector3(x, gy + h + 0.25f, z), 0.05f,
                woodDark);
            EmitBar(acc, aL, new Vector3(aL.X, aL.Y + 0.22f, aL.Z),
                0.05f, insul);
            EmitBar(acc, aR, new Vector3(aR.X, aR.Y + 0.22f, aR.Z),
                0.05f, insul);
            pins.Add(new Vector3(aL.X, aL.Y + 0.22f, aL.Z));
            pins.Add(new Vector3(aR.X, aR.Y + 0.22f, aR.Z));
        }
        else
        {
            // уличная: 2 провода на концах траверсы
            EmitBar(acc, aL, new Vector3(aL.X, aL.Y + 0.15f, aL.Z),
                0.05f, insul);
            EmitBar(acc, aR, new Vector3(aR.X, aR.Y + 0.15f, aR.Z),
                0.05f, insul);
            pins.Add(new Vector3(aL.X, aL.Y + 0.15f, aL.Z));
            pins.Add(new Vector3(aR.X, aR.Y + 0.15f, aR.Z));
        }
        return pins;
    }

    /// <summary>v0.40 (Ф8): ВЛ-опора 35-110 кВ из OBJ (17.5 м, траверса
    /// ±3.0 на 15.5 м, штырь-вершина) или СВ-95-фолбэк. Точки подвеса
    /// 3 проводов.</summary>
    private static List<Vector3> EmitHVPole(Acc acc, float x, float z,
        float gy, Vector2 dir)
    {
        if (ObjLoader.Get("power/pylon_35") != null)
        {
            var perp = new Vector2(-dir.Y, dir.X);
            var t = Transform3D.Identity
                .Rotated(Vector3.Up, MathF.Atan2(-perp.Y, perp.X))
                .Translated(new Vector3(x, gy - 0.05f, z));
            EmitObj(acc, "power/pylon_35", t);
            float half = 3.0f, py = gy + 15.5f;
            return new List<Vector3>
            {
                new(x, gy + 17.6f, z),
                new(x - perp.X * half, py, z - perp.Y * half),
                new(x + perp.X * half, py, z + perp.Y * half),
            };
        }
        return EmitPole(acc, x, z, gy, 11.5f, 1.6f, dir, true);
    }

    private static void BuildPowerLines(OsmData osm, OsmGeoFrame frame,
        float extent, TerrainData grid, Acc acc, Result res)
    {
        var wireCol = new Color(0.16f, 0.16f, 0.17f);
        int polesHv = 0, polesStreet = 0, spans = 0;

        // --- 1. OSM power=line: порталы + 3 провода ---
        var hvLines = new List<List<Vector3>>();
        foreach (var w in osm.Ways)
        {
            if (w.Tags == null ||
                !w.Tags.TryGetValue("power", out string pw) || (pw != "line" && pw != "minor_line"))
                continue;
            if (w.Geometry is not { Length: >= 2 }) continue;
            foreach (var run in ClipToWorldRuns(w.Geometry, frame, extent))
            {
                if (run.Count < 2) continue;
                var pts = new List<Vector3>();
                foreach (var p in run)
                    pts.Add(new Vector3(p.X,
                        grid.SampleClamped(p.X, p.Z), p.Z));
                hvLines.Add(pts);
            }
        }
        foreach (var pts in hvLines)
        {
            var pins0 = new List<List<Vector3>>();
            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i];
                Vector2 dir;
                if (i == 0) dir = new Vector2(pts[1].X - p.X, pts[1].Z - p.Z);
                else if (i == pts.Count - 1)
                    dir = new Vector2(p.X - pts[i - 1].X, p.Z - pts[i - 1].Z);
                else dir = new Vector2(pts[i + 1].X - pts[i - 1].X,
                        pts[i + 1].Z - pts[i - 1].Z);
                if (dir.LengthSquared() < 1e-6f) continue;
                dir = dir.Normalized();
                var pins = EmitHVPole(acc, p.X, p.Z, p.Y, dir);
                pins0.Add(pins);
                polesHv++;
            }
            for (int i = 1; i < pins0.Count; i++)
            {
                float span = pins0[i][0].DistanceTo(pins0[i - 1][0]);
                float sag = MathF.Max(0.4f, span * 0.025f);
                for (int k = 0; k < 3; k++)
                {
                    EmitWire(acc, pins0[i - 1][k], pins0[i][k], sag, wireCol,
                        segs: 6);
                }
                spans++;
            }
        }

        // Процедурные уличные провода без тегов power удалены.
        res.PowerPoleCount = polesHv + polesStreet;
        res.PowerSpanCount = spans;
        GD.Print($"[power] опор {polesHv} OSM + {polesStreet} уличных, " +
                 $"пролётов {spans}");
    }

    /// <summary>Дерево (v0.23): ствол-цилиндр + крона из блобов вместо
    /// MultiMesh-конусов. Три силуэта: лиственное (шар), тополь (узкая
    /// колонна из 3 блобов), ель (ярусы, темнее). Листва — текстура
    /// leaves с vertex-color тонированием per-tree.</summary>
    /// <summary>v0.50 (Ф10.6): парсинг diameter_crown (метры).</summary>
    internal static float ParseCrownDiameter(Dictionary<string, string> tags)
    {
        if (tags == null || !tags.TryGetValue("diameter_crown", out string raw) ||
            string.IsNullOrWhiteSpace(raw))
            return 0f;
        raw = raw.Trim().TrimEnd('m', 'м', 'M', 'М', ' ').Replace(',', '.');
        return float.TryParse(raw, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float d) && d > 0.4f
            ? Math.Clamp(d, 0.8f, 25f) : 0f;
    }

    private static void AddTree(Acc acc, Result res, float x, float z,
        TerrainData grid, long seed, float extraLift = 0f,
        int leafHint = 0, float heightHint = 0f, float crownDiam = 0f)
    {
        float gy = grid.SampleClamped(x, z) + extraLift;
        // v0.33 (Ф6): leaf_type/leaf_cycle из OSM — точный выбор кроны;
        // height узла — масштаб дерева
        int variant = leafHint switch
        {
            1 => Hash01(seed, 8) < 0.55f ? 0 : 1,   // широколиств./листопадн.
            2 => 2,                                  // хвойное/вечнозелёное
            _ => (int)(Hash01(seed, 8) * 3f) % 3,
        };
        // v0.39 (Ф6): OBJ-деревья из props/trees/ — модель по варианту,
        // листва тинтуется per-tree (vertex color × альбедо текстуры)
        string model = variant == 1 ? "trees/poplar"
                     : variant == 2 ? "trees/pine" : "trees/deciduous";
        if (ObjLoader.Get(model) != null)
        {
            float mh = variant == 1 ? 12.5f : variant == 2 ? 10f : 8f;
            float baseCrown = variant == 1 ? 3.2f : variant == 2 ? 4.2f : 5.5f;
            float s = heightHint > 0
                ? Math.Clamp(heightHint / mh, 0.55f, 1.5f)
                : 0.8f + 0.45f * Hash01(seed, 1);
            float sxz = crownDiam > 0
                ? Math.Clamp(crownDiam / baseCrown, 0.45f, 2.0f)
                : s;
            var leaf = Color.FromHsv(0.26f + 0.10f * Hash01(seed, 5),
                0.38f + 0.24f * Hash01(seed, 6),
                0.70f + 0.22f * Hash01(seed, 7));
            var t = Transform3D.Identity
                .Scaled(new Vector3(sxz, s * (0.9f + 0.2f * Hash01(seed, 4)), sxz))
                .Rotated(Vector3.Right, (Hash01(seed, 3) - 0.5f) * 0.12f)
                .Rotated(Vector3.Up, Hash01(seed, 2) * MathF.Tau)
                .Translated(new Vector3(x, gy - 0.05f, z));
            EmitObj(acc, model, t, leaf, variant == 2 ? "needles" : "foliage");
            return;
        }
        // фолбэк: процедурные квады (если модели не поставлены)
        float sF = heightHint > 0
            ? Math.Clamp(heightHint / 6.2f, 0.6f, 2.2f)
            : 0.8f + 0.5f * Hash01(seed, 1);
        float trunkH = (variant == 1 ? 2.6f : variant == 2 ? 1.6f : 1.9f) * sF;
        acc.SetMaterial("tree/bark");
        EmitCylinder(acc, x, z, 0.09f * sF, 0.13f * sF, gy - 0.2f, gy + trunkH,
            new Color(0.52f, 0.42f, 0.32f), 7);
        // v0.26: крона — пересекающиеся alpha-квады с текстурой листвы
        // (3 силуэта) вместо блобов. COLOR.a — вес sway (к верху сильнее).
        string leafMat = variant == 1 ? "tree/leaves_b"
                       : variant == 2 ? "tree/leaves_c"
                       : "tree/leaves_a";
        acc.SetMaterial(leafMat);
        var leafF = Color.FromHsv(0.26f + 0.10f * Hash01(seed, 5),
            0.42f + 0.22f * Hash01(seed, 6),
            0.72f + 0.20f * Hash01(seed, 7));
        float cx = gy + trunkH;
        if (variant == 0)
        {
            // лиственное: 3 вертикальных квада крест-накрест + юбка
            float y0 = cx - 0.45f * sF, y1 = cx + 1.55f * sF;
            var c = new Color(leafF, 0.75f);
            EmitQuadV(acc, x, z, y0, y1, 2.7f * sF, 0f, c);
            EmitQuadV(acc, x, z, y0, y1, 2.7f * sF, 60f, c);
            EmitQuadV(acc, x, z, y0, y1, 2.7f * sF, 120f, c);
            EmitQuadH(acc, x, z, cx + 0.55f * sF, 2.4f * sF,
                new Color(leafF, 0.9f));
        }
        else if (variant == 1)
        {
            // тополь пирамидальный: узкая высокая крона
            float y0 = cx - 0.35f * sF, y1 = cx + 3.3f * sF;
            EmitQuadV(acc, x, z, y0, y1, 1.9f * sF, 0f, new Color(leafF, 0.5f));
            EmitQuadV(acc, x, z, y0, y1, 1.9f * sF, 60f, new Color(leafF, 0.75f));
            EmitQuadV(acc, x, z, y0, y1, 1.9f * sF, 120f, new Color(leafF, 1f));
            EmitQuadH(acc, x, z, cx + 1.6f * sF, 1.3f * sF,
                new Color(leafF, 0.9f));
        }
        else
        {
            // сосна: крест + ярусы-юбки, темнее
            var dark = leafF.Darkened(0.3f);
            float y0 = cx - 0.3f * sF, y1 = cx + 3.4f * sF;
            EmitQuadV(acc, x, z, y0, y1, 2.5f * sF, 0f, new Color(dark, 0.5f));
            EmitQuadV(acc, x, z, y0, y1, 2.5f * sF, 90f, new Color(dark, 1f));
            EmitQuadH(acc, x, z, cx + 0.7f * sF, 2.2f * sF, new Color(dark, 0.5f));
            EmitQuadH(acc, x, z, cx + 1.7f * sF, 1.7f * sF, new Color(dark, 0.75f));
            EmitQuadH(acc, x, z, cx + 2.6f * sF, 1.1f * sF, new Color(dark, 0.95f));
        }
    }

    /// <summary>Точечные POI (Ф3): MultiMesh-мебель + barAcc-объекты.</summary>
    private static void BuildPoiNode(Dictionary<string, string> tags,
        long id, float x, float z, Vector2 lineDir, TerrainData grid,
        Acc barAcc, Acc rAcc, Result res, Vector2 toRoad = default,
        float roadDist = float.MaxValue, RoadSpec.Spec roadSpec = null)
    {
        float gy = grid.SampleClamped(x, z) + LanduseLiftAt(res, x, z);
        if (tags.TryGetValue("natural", out string nat) && nat == "tree")
        {
            // v0.33 (Ф6): leaf_type/leaf_cycle (1439 узлов в кеше) и
            // height вместо дефолтного масштаба
            int leafHint = 0;
            string lt = (tags.GetValueOrDefault("leaf_type") + " " +
                         tags.GetValueOrDefault("leaf_cycle")).ToLowerInvariant();
            if (lt.Contains("needle") || lt.Contains("evergreen"))
                leafHint = 2;
            else if (lt.Contains("broad") || lt.Contains("deciduous"))
                leafHint = 1;
            AddTree(barAcc, res, x, z, grid, id,
                gy - grid.SampleClamped(x, z), leafHint, TagHeight(tags),
                ParseCrownDiameter(tags));
            res.TreeCount++;
            res.PoiCount++;
            return;
        }
        // v0.60 (заявка №8): куст (natural=shrub) — модель park/shrub
        if (nat == "shrub")
        {
            if (ObjLoader.Get("park/shrub") != null)
            {
                var tS = Transform3D.Identity
                    .Rotated(Vector3.Up, Hash01(id, 88) * MathF.Tau)
                    .Translated(new Vector3(x, gy, z));
                EmitObj(barAcc, "park/shrub", tS);
                res.PoiCount++;
            }
            return;
        }
        // v0.67 (Ф15.5): natural=stone — валун (25 в логах Казани/Минска/
        // Красной пл.); height узла масштабирует радиус
        if (nat == "stone")
        {
            float rs = TagHeight(tags);
            if (rs <= 0) rs = 1.4f + Hash01(id, 73) * 1.8f;
            EmitBoulder(barAcc, grid, x, z, gy, id,
                Math.Clamp(rs * 0.5f, 0.4f, 3f), false);
            res.PoiCount++;
            return;
        }
        // v0.34 (Ф6): объёмные корпуса отелей/гостевых домов на узлах
        // (узловых объектов без полигона здания); building=* на узле —
        // аннотация на корпусе, дубликат не рисуем
        string tourH = tags.GetValueOrDefault("tourism");
        if ((tourH is "hotel" or "guest_house" or "hostel") &&
            !tags.ContainsKey("building"))
        {
            EmitHotelVolume(barAcc, x, z, lineDir, grid, id);
            res.PoiCount++;
            return;
        }
        string cat = tags.GetValueOrDefault("amenity") switch
        {
            "bench" => "bench",
            "lounger" => "lounger",
            "waste_basket" => "waste_basket",
            "fountain" => "fountain",
            // v0.23: новые OBJ-пропы (Ф7.3)
            "bbq" => "bbq",
            "bicycle_parking" => "bicycle_parking",
            "binoculars" => "binoculars",
            "chair" => "chair",
            "drinking_water" => "drinking_water",
            "post_box" => "post_box",
            "toilets" => "toilets",
            "waste_disposal" => "waste_disposal",
            // v0.39 (Ф7.3): киоск на мороженое; терраса у кафе (50%).
            // v0.47 (Ф10.3): vending-автоматы — модель из заявки №6
            // (фолбэк — киоск, если партия не поставлена)
            // Ф16.4/WP-A: подтипы vending=* — кофейный автомат, паркомат,
            // кулер (фолбэк — базовый автомат, затем киоск)
            "vending_machine" => VendingModel(tags),
            "ice_cream" => "kiosk",
            "cafe" => Hash01(id, 23) < 0.5f ? "cafe_set" : null,
            "shelter" => tags.GetValueOrDefault("shelter_type") == "gazebo"
                ? "gazebo" : "shelter",
            _ => null,
        };
        // v0.47 (Ф10.3): террасы летних кафе на узлах leisure=outdoor_seating
        if (cat == null &&
            tags.GetValueOrDefault("leisure") == "outdoor_seating" &&
            ObjLoader.Get("amenity/cafe_set") != null)
            cat = "cafe_set";
        if (cat != null)
        {
            var t = Transform3D.Identity;
            bool orient = cat is "bench" or "lounger" or "chair"
                or "bbq" or "binoculars" or "drinking_water" or "cafe_set"
                or "infra/vending_machine" or "infra/vending_coffee"
                or "infra/vending_ticket" or "infra/vending_water";
            if (cat == "bench" &&
                tags.TryGetValue("direction", out string dirB) &&
                float.TryParse(dirB, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out float dirDeg))
            {
                // v0.47 (Ф10.3): direction — пелёнг фронта скамьи
                // (121 узел в кеше Ейска, фронт к тротуару)
                t = t.Rotated(Vector3.Up, BearingYaw(dirDeg));
            }
            else if (orient && lineDir.LengthSquared() > 1e-8f)
            {
                float yawO = MathF.Atan2(-lineDir.Y, lineDir.X);
                if (cat == "bench" && toRoad.LengthSquared() > 1e-6f)
                {
                    // bench.obj: фронт по +Z → (-lineDir.Y, lineDir.X) при yawO
                    float dotFront = -lineDir.Y * toRoad.X + lineDir.X * toRoad.Y;
                    if (dotFront < 0f) yawO += MathF.PI;
                }
                t = t.Rotated(Vector3.Up, yawO);
            }
            else
                t = t.Rotated(Vector3.Up, Hash01(id, 9) * MathF.Tau);
            t = t.Translated(new Vector3(x, gy, z));
            if (cat == "shelter" || cat == "gazebo")
                AddPoi(res, cat, false, t, new Color(1, 1, 1));
            else
                EmitObj(barAcc, cat, t);   // v0.23: OBJ-модель вместо примитива
            if (cat == "waste_disposal")
            {
                // v0.34 (Ф6): навес контейнерной площадки
                barAcc.SetMaterial("barriersurface/metal");
                var mc = new Color(0.35f, 0.36f, 0.38f);
                var md = new Color(0.42f, 0.43f, 0.45f);
                var dir2 = lineDir.LengthSquared() > 1e-8f
                    ? lineDir : Vector2.Right;
                var perp2 = new Vector2(-dir2.Y, dir2.X);
                for (int q = 0; q < 4; q++)
                {
                    float ox = (q & 1) == 0 ? -1.0f : 1.0f;
                    float oz = (q & 2) == 0 ? -0.7f : 0.7f;
                    float px2 = x + dir2.X * ox + perp2.X * oz;
                    float pz2 = z + dir2.Y * ox + perp2.Y * oz;
                    EmitRod(barAcc, new Vector3(px2, gy + 0.1f, pz2),
                        new Vector3(px2, gy + 2.15f, pz2), 0.05f, mc);
                }
                EmitBar(grid, barAcc, x, z, dir2, 1.35f, 1.05f,
                    2.15f, 2.3f, md);
            }
            res.PoiCount++;
            return;
        }
        // Ф16.4/WP-A: shop=outpost — ПВЗ-павильон (295 в кешах: Wildberries/
        // Ozon/Яндекс). Тинт группы body по brand=*, фронт (−Z) к проезду.
        if (tags.GetValueOrDefault("shop") == "outpost" &&
            ObjLoader.Get("infra/pvz_box") != null)
        {
            var tPVZ = Transform3D.Identity
                .Rotated(Vector3.Up, FrontYaw(toRoad, id))
                .Translated(new Vector3(x, gy - 0.05f, z));
            EmitObj(barAcc, "infra/pvz_box", tPVZ, PoiBrandTint(tags), "body");
            res.PoiCount++;
            return;
        }
        // Ф16.4/WP-A: магазин-узел без полигона здания (4 889 из 134 значений
        // shop) — киоск-бокс семейства: еда / ритейл / услуги. building на
        // узле — аннотация корпуса, не дублируем.
        if (tags.TryGetValue("shop", out string shopN) &&
            shopN != "outpost" && shopN != "fuel" &&
            !tags.ContainsKey("building") &&
            ObjLoader.Get(KioskFamily(shopN)) != null)
        {
            var tK = Transform3D.Identity
                .Rotated(Vector3.Up, FrontYaw(toRoad, id))
                .Translated(new Vector3(x, gy - 0.05f, z));
            EmitObj(barAcc, KioskFamily(shopN), tK);
            res.PoiCount++;
            return;
        }
        // Ф16.4/WP-A: мотопарковка — 1–2 силуэта мотоциклов рамкой вдоль
        // линии (второй — по хешу, 60%)
        if (tags.GetValueOrDefault("amenity") == "motorcycle_parking" &&
            ObjLoader.Get("traffic/moto_lowpoly") != null)
        {
            var dirM = lineDir.LengthSquared() > 1e-8f ? lineDir : Vector2.Right;
            var perpM = new Vector2(-dirM.Y, dirM.X);
            for (int m = 0; m < 2; m++)
            {
                if (m == 1 && Hash01(id, 71) < 0.4f) break;
                var tM = Transform3D.Identity
                    .Rotated(Vector3.Up, MathF.Atan2(-dirM.X, -dirM.Y))
                    .Translated(new Vector3(x + perpM.X * 0.6f * m,
                        gy, z + perpM.Y * 0.6f * m));
                EmitObj(barAcc, "traffic/moto_lowpoly", tM);
            }
            res.PoiCount++;
            return;
        }
        if (tags.GetValueOrDefault("emergency") == "fire_hydrant")
        {
            // v0.50 (Ф10.6): подземный гидрант → люк «ПГ» в уровне земли
            if (tags.GetValueOrDefault("fire_hydrant:type") == "underground")
            {
                barAcc.SetMaterial("barriersurface/metal");
                EmitCylinder(barAcc, x, z, 0.36f, 0.36f, gy - 0.02f, gy + 0.05f,
                    new Color(0.22f, 0.23f, 0.25f), 10);
                EmitCylinder(barAcc, x, z, 0.24f, 0.24f, gy + 0.04f, gy + 0.07f,
                    new Color(0.75f, 0.16f, 0.14f), 10);
                res.UndergroundHydrantCount++;
                res.PoiCount++;
                return;
            }
            // v0.40 (Ф8): гидрант из OBJ; фолбэк — красный цилиндр
            if (ObjLoader.Get("infra/hydrant") != null)
            {
                var tHY = Transform3D.Identity
                    .Rotated(Vector3.Up, Hash01(id, 76) * MathF.Tau)
                    .Translated(new Vector3(x, gy, z));
                EmitObj(barAcc, "infra/hydrant", tHY);
            }
            else
            {
                barAcc.SetMaterial("barriersurface/metal");
                EmitCylinder(barAcc, x, z, 0.12f, 0.10f, gy - 0.1f,
                    gy + 0.75f, new Color(0.72f, 0.15f, 0.12f), 8, 0.08f);
            }
            res.PoiCount++;
            return;
        }
        string hw = tags.GetValueOrDefault("highway");
        if (hw == "street_lamp")
        {
            // v0.33 (Ф6): height узла фонаря (дефолт 6 м); v0.36 —
            // геометрия вынесена в EmitStreetLamp (общая с lit=yes)
            float lh = TagHeight(tags);
            if (lh <= 0) lh = 6f;
            lh = Math.Clamp(lh, 3f, 14f);
            var dirL = lineDir.LengthSquared() > 1e-8f
                ? lineDir : Vector2.Right;
            EmitStreetLamp(barAcc, grid, x, z, gy, dirL, res, lh);
            res.PoiCount++;
            return;
        }
        if (hw == "elevator")
        {
            // v0.67 (Ф15.5): лифтовой павильон (47 в логах Казани/Минска/
            // Красной пл.) — бетонная будка 2.8×2.2×3 м с дверью и плитой
            EmitElevatorPavilion(barAcc, x, z, lineDir, grid, id);
            res.PoiCount++;
            return;
        }
        // v0.60 (заявка №8): остановка МТС — public_transport=platform
        // рендерится тем же павильоном, что highway=bus_stop;
        // v0.67 (Ф15.5): amenity=ferry_terminal — тот же причальный
        // павильон с табличкой (15 в Казани)
        string ptT = tags.GetValueOrDefault("public_transport");
        if (hw == "bus_stop" || ptT == "platform" ||
            tags.GetValueOrDefault("amenity") == "ferry_terminal")
        {
            var dir = lineDir.LengthSquared() > 1e-8f ? lineDir : Vector2.Right;
            // v0.39 (Ф7.3): павильон остановки вдоль дороги (открытый бок —
            // к проезду, сторона по хешу); табличка-столбик остаётся рядом
            if (ObjLoader.Get("infra/busstop") != null)
            {
                // Ф13.2: busstop.obj открытой стороной (-Z) к проезжей части;
                // при yaw = atan2(-dir.Y, dir.X) локальный -Z направлен вдоль (dir.Y, -dir.X).
                bool flip = toRoad.LengthSquared() > 1e-6f
                    ? (dir.Y * toRoad.X - dir.X * toRoad.Y) < 0f
                    : Hash01(id, 21) < 0.5f;
                var t = Transform3D.Identity
                    .Rotated(Vector3.Up, MathF.Atan2(-dir.Y, dir.X)
                        + (flip ? MathF.PI : 0f))
                    .Translated(new Vector3(x, gy - 0.02f, z));
                EmitObj(barAcc, "infra/busstop", t);
            }
            barAcc.SetMaterial("barriersurface/metal");
            var gray = new Color(0.30f, 0.31f, 0.33f);
            var blue = new Color(0.15f, 0.30f, 0.72f);
            float sx = x + dir.X * 2.2f, sz = z + dir.Y * 2.2f;
            EmitRod(barAcc, new Vector3(sx, gy - 0.2f, sz),
                new Vector3(sx, gy + 2.8f, sz), 0.045f, gray);
            EmitBar(grid, barAcc, sx, sz, dir, 0.26f, 0.03f, 2.35f, 2.72f, blue);
            res.PoiCount++;
            return;
        }
        if (hw == "traffic_signals")
        {
            if (ObjLoader.Get("infra/traffic_light") != null)
            {
                // Ф16.7: дубль на обе стороны проезда (обочина/тротуар:
                // half-width из RoadSpec + 0.7 м) — стойка+консоль над своей
                // полосой, дубль для встречного направления. yaw = side·dir:
                // консоль (-Z) от обочины к центру проезда, головы (±X,
                // двусторонние) видны потоку своей стороны.
                var dirS = lineDir.LengthSquared() > 1e-8f ? lineDir : Vector2.Right;
                float halfTS = (roadSpec?.FullWidth ?? 6f) * 0.5f;
                float offTS = halfTS + 0.7f;
                var perpTS = new Vector2(-dirS.Y, dirS.X);
                for (int side = 1; side >= -1; side -= 2)
                {
                    float fx = x + perpTS.X * offTS * side;
                    float fz = z + perpTS.Y * offTS * side;
                    float fy = grid.SampleClamped(fx, fz)
                        + LanduseLiftAt(res, fx, fz);
                    var tTS = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            MathF.Atan2(-dirS.Y * side, dirS.X * side))
                        .Translated(new Vector3(fx, fy, fz));
                    EmitObj(barAcc, "infra/traffic_light", tTS);
                }
                res.PoiCount += 2;
            }
            return;
        }
        if (hw is "give_way" or "stop")
        {
            if (ObjLoader.Get("infra/sign_give_way") != null)
            {
                // Ф16.7: знак на каждую сторону проезда, лицом навстречу
                // потоку своей стороны (пластина ±Z двусторонняя):
                // нормаль (-Z) ∥ -side·dir → yaw atan2(side·dir.X, side·dir.Y).
                var dirS = lineDir.LengthSquared() > 1e-8f ? lineDir : Vector2.Right;
                float halfGW = (roadSpec?.FullWidth ?? 6f) * 0.5f;
                float offGW = halfGW + 0.7f;
                var perpGW = new Vector2(-dirS.Y, dirS.X);
                for (int side = 1; side >= -1; side -= 2)
                {
                    float sx = x + perpGW.X * offGW * side;
                    float sz = z + perpGW.Y * offGW * side;
                    float sy = grid.SampleClamped(sx, sz)
                        + LanduseLiftAt(res, sx, sz);
                    var tGW = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            MathF.Atan2(dirS.X * side, dirS.Y * side))
                        .Translated(new Vector3(sx, sy, sz));
                    EmitObj(barAcc, "infra/sign_give_way", tGW);
                }
                res.PoiCount += 2;
            }
            return;
        }
        if (hw == "crossing")
        {
            bool tactile = tags.GetValueOrDefault("tactile_paving") is "yes" or "contrasted" or "primitive";
            bool island = tags.GetValueOrDefault("crossing:island") is "yes" or "true" or "1";
            if (tactile) res.TactileCount++;
            if (island) res.IslandCrossingCount++;
            EmitZebra(rAcc, x, z, lineDir, grid, tactile, island);
            // v0.40 (Ф8): знак перехода на тротуаре (или светофор на
            // оборудованном переходе); тротуар — вдоль пешеходной линии
            var road2 = new Vector2(-lineDir.Y, lineDir.X);
            float side = Hash01(id, 77) < 0.5f ? 1f : -1f;
            if (tags.GetValueOrDefault("crossing") == "traffic_signals")
            {
                if (ObjLoader.Get("infra/traffic_light") != null)
                {
                    float fx2 = x + road2.X * 3.6f * side
                        + lineDir.X * 1.2f;
                    float fz2 = z + road2.Y * 3.6f * side
                        + lineDir.Y * 1.2f;
                    var tTL = Transform3D.Identity
                        .Rotated(Vector3.Up,
                            MathF.Atan2(road2.X * side, road2.Y * side))
                        .Translated(new Vector3(fx2,
                            grid.SampleClamped(fx2, fz2), fz2));
                    EmitObj(barAcc, "infra/traffic_light", tTL);
                }
            }
            else if (ObjLoader.Get("infra/sign_ped") != null)
            {
                float sx2 = x + lineDir.X * 3.4f * side;
                float sz2 = z + lineDir.Y * 3.4f * side;
                var tSP = Transform3D.Identity
                    .Rotated(Vector3.Up,
                        MathF.Atan2(-road2.X, -road2.Y))
                    .Translated(new Vector3(sx2,
                        grid.SampleClamped(sx2, sz2), sz2));
                EmitObj(barAcc, "infra/sign_ped", tSP);
            }
            res.PoiCount++;
            return;
        }
        if (tags.GetValueOrDefault("railway") == "level_crossing")
        {
            EmitLevelCrossing(barAcc, x, z, lineDir, grid);
            res.PoiCount++;
            return;
        }
        // v0.67 (Ф15.5): railway=platform на узле (без way-геометрии,
        // 10 в логах центров) — бетонная площадка 6×3.2 м, +30 см
        if (tags.GetValueOrDefault("railway") == "platform")
        {
            var dirPf = lineDir.LengthSquared() > 1e-8f
                ? lineDir : Vector2.Right;
            rAcc.SetMaterial("roadsurface/concrete");
            EmitBar(grid, rAcc, x, z, dirPf, 3.0f, 1.6f, 0.10f, 0.30f,
                new Color(0.74f, 0.74f, 0.72f));
            res.PoiCount++;
            return;
        }
        if (tags.ContainsKey("entrance"))
        {
            EmitDoor(barAcc, x, z, lineDir, grid);
            res.PoiCount++;
            return;
        }
        if (tags.GetValueOrDefault("leisure") == "slipway")
        {
            EmitSlipway(barAcc, x, z, lineDir, grid);
            res.PoiCount++;
            return;
        }
        string leis = tags.GetValueOrDefault("leisure");
        // v0.60 (заявка №8): standalone playground=swing/slide/… без
        // leisure=playground — узел сам является предметом инвентаря
        if (leis != "playground" &&
            PlaygroundModel(tags.GetValueOrDefault("playground")) is string pm0 &&
            ObjLoader.Get(pm0) != null)
        {
            var tPG = Transform3D.Identity
                .Rotated(Vector3.Up, Hash01(id, 47) * MathF.Tau)
                .Translated(new Vector3(x, gy, z));
            EmitObj(barAcc, pm0, tPG);
            res.PoiCount++;
            return;
        }
        if (leis == "playground" &&
            ObjLoader.Get("play/swing") != null)
        {
            // v0.47 (Ф10.3): узел с тегом playground=* — конкретный предмет
            // (swing 24, cushion 16, slide 15, structure 13, sandpit 11,
            // springy 8 в кеше Ейска; модели sandpit/springy/cushion/
            // structure_multi — заявка №6). Без тега или с незнакомым
            // значением — прежний хеш-выбор вокруг узла (v0.39).
            string mpT = PlaygroundModel(tags.GetValueOrDefault("playground"));
            if (mpT != null && ObjLoader.Get(mpT) != null)
            {
                var tpT = Transform3D.Identity
                    .Rotated(Vector3.Up, Hash01(id, 51) * MathF.Tau)
                    .Translated(new Vector3(x, gy, z));
                EmitObj(barAcc, mpT, tpT);
                res.PlayEquipPlaced++;
                res.PoiCount++;
                return;
            }
            // v0.39 (Ф7.3): узел площадки — 1–2 модели инвентаря вокруг
            var modelsP = new[] { "play/swing", "play/slide", "play/carousel" };
            int pc = 1 + (int)(Hash01(id, 41) * 2f);   // 1–2 предмета
            for (int i = 0; i < pc; i++)
            {
                string mp = modelsP[(int)(Hash01(id, 42 + i) * 3f) % 3];
                float ap = Hash01(id, 45 + i) * MathF.Tau;
                float rp = 1.2f + 2.5f * Hash01(id, 48 + i);
                float pxp = x + MathF.Sin(ap) * rp;
                float pzp = z + MathF.Cos(ap) * rp;
                var tp = Transform3D.Identity
                    .Rotated(Vector3.Up, Hash01(id, 51 + i) * MathF.Tau)
                    .Translated(new Vector3(pxp,
                        grid.SampleClamped(pxp, pzp), pzp));
                EmitObj(barAcc, mp, tp);
                res.PlayEquipPlaced++;
            }
            res.PoiCount++;
            return;
        }
        // v0.47 (Ф10.3): fitness_station=horizontal_bar/parallel_bars —
        // турник (заявка №6); прочие станции — воркаут-стойка из таблицы
        if (leis == "fitness_station" &&
            tags.GetValueOrDefault("fitness_station") is "horizontal_bar"
                or "parallel_bars" &&
            ObjLoader.Get("park/horizontal_bar") != null)
        {
            var tFB = Transform3D.Identity
                .Rotated(Vector3.Up, Hash01(id, 85) * MathF.Tau)
                .Translated(new Vector3(x, gy, z));
            EmitObj(barAcc, "park/horizontal_bar", tFB);
            res.PoiCount++;
            return;
        }
        // v0.67 (Ф15.5): historic=stone — памятный камень: валун с
        // бронзовой табличкой (25 в логах центров вместе natural=stone)
        if (tags.GetValueOrDefault("historic") == "stone")
        {
            float rsH = TagHeight(tags);
            if (rsH <= 0) rsH = 1.0f + Hash01(id, 74) * 0.8f;
            EmitBoulder(barAcc, grid, x, z, gy, id,
                Math.Clamp(rsH * 0.5f, 0.35f, 1.6f), true);
            res.PoiCount++;
            return;
        }
        // Ф16.4/WP-D: historic=tomb — надгробие; крест по religion+хешу
        if (tags.TryGetValue("historic", out string histT) && histT == "tomb")
        {
            string tombModel =
                tags.GetValueOrDefault("religion") == "christian" &&
                Hash01(id, 91) < 0.5f
                ? "landmark/gravestone_cross" : "landmark/gravestone";
            if (ObjLoader.Get(tombModel) != null)
            {
                var tTB = Transform3D.Identity
                    .Rotated(Vector3.Up, Hash01(id, 92) * MathF.Tau)
                    .Translated(new Vector3(x, gy - 0.02f, z));
                EmitObj(barAcc, tombModel, tTB);
                res.PoiCount++;
                return;
            }
        }
        // v0.39 (Ф7.3): стела из OBJ (мемориалы и монументы); v0.40:
        // memorial=bust/statue — фигура вместо стелы. Без моделей —
        // процедурный памятник
        if (tags.TryGetValue("historic", out string hist) &&
            hist is "memorial" or "monument")
        {
            string memModel =
                tags.GetValueOrDefault("memorial") is "bust" or "statue"
                ? "landmark/statue" : "landmark/memorial_stela";
            float yawFront = toRoad.LengthSquared() > 1e-6f
                ? MathF.Atan2(toRoad.X, toRoad.Y)
                : Hash01(id, 24) * MathF.Tau;
            res.MonumentAnchors[id] = (yawFront, memModel == "landmark/memorial_stela");
            if (ObjLoader.Get(memModel) != null)
            {
                // Модель memorial_stela/statue смотрит лицом в -Z -> поворачиваем на yawFront + PI, чтобы -Z смотрел на дорогу
                var tST = Transform3D.Identity
                    .Rotated(Vector3.Up, yawFront + MathF.PI)
                    .Translated(new Vector3(x, gy, z));
                EmitObj(barAcc, memModel, tST);
            }
            else
                EmitMonument(barAcc, x, z, lineDir, grid, true);
            res.PoiCount++;
            return;
        }
        if (tags.TryGetValue("tourism", out string tour) &&
            (tour == "artwork" || tour == "attraction"))
        {
            // v0.40 (Ф8): statue/sculpture — фигура на постаменте из OBJ;
            // прочие арт-объекты и аттракционы — процедурный памятник
            string artType = tags.GetValueOrDefault("artwork_type");
            if (tour == "artwork" && artType != "bust" &&
                ObjLoader.Get("landmark/statue") != null)
            {
                var tAR = Transform3D.Identity
                    .Rotated(Vector3.Up, Hash01(id, 78) * MathF.Tau)
                    .Translated(new Vector3(x, gy, z));
                EmitObj(barAcc, "landmark/statue", tAR);
            }
            else
                EmitMonument(barAcc, x, z, lineDir, grid, false);
            res.PoiCount++;
            return;
        }
        // v0.40 (Ф8): таблица простых пропов партии №2 —
        // «ключ\u0001значение» -> (модель, ориентация: 0 хеш,
        // 1 +X вдоль линии, 2 лицевая −Z вдоль линии)
        foreach (var pk in PoiPropKeys)
        {
            if (!tags.TryGetValue(pk, out string pv)) continue;
            if (!PoiPropTable.TryGetValue(pk + "\u0001" + pv,
                    out (string model, int mode) pm) ||
                ObjLoader.Get(pm.model) == null) continue;
            float yawP = pm.mode switch
            {
                1 => lineDir.LengthSquared() > 1e-8f
                    ? MathF.Atan2(-lineDir.Y, lineDir.X)
                    : Hash01(id, 83) * MathF.Tau,
                2 => lineDir.LengthSquared() > 1e-8f
                    ? MathF.Atan2(-lineDir.X, -lineDir.Y)
                    : Hash01(id, 83) * MathF.Tau,
                _ => Hash01(id, 83) * MathF.Tau,
            };
            float pxP = x, pzP = z;
            if (pk == "highway" && lineDir.LengthSquared() > 1e-8f && roadDist < 2.0f)
            {
                // дорожные знаки/светофоры — обочина поперёк линии
                var perpP = new Vector2(-lineDir.Y, lineDir.X);
                float sideP = Hash01(id, 84) < 0.5f ? 1f : -1f;
                pxP += perpP.X * 2.6f * sideP;
                pzP += perpP.Y * 2.6f * sideP;
            }
            var tP = Transform3D.Identity
                .Rotated(Vector3.Up, yawP)
                .Translated(new Vector3(pxP,
                    grid.SampleClamped(pxP, pzP), pzP));
            EmitObj(barAcc, pm.model, tP);
            res.PoiCount++;
            return;
        }
    }

    // v0.47 (Ф10.3): playground=* → модель инвентаря; незнакомое значение —
    // null (хеш-выбор). internal — проверки selftest.
    internal static string PlaygroundModel(string pg) => pg switch
    {
        "swing" => "play/swing",
        "slide" => "play/slide",
        "carousel" => "play/carousel",
        "sandpit" => "play/sandpit",
        "springy" or "springrocker" => "play/springy",
        "cushion" => "play/cushion",
        "structure" => "play/structure_multi",
        _ => null,
    };

    // Ф16.4/WP-A: yaw «лицом» (−Z) к проезду (toRoad — вектор к дороге);
    // нет данных — хеш-разворот. Формула как у фонаря (−Z вдоль dir).
    private static float FrontYaw(Vector2 toRoad, long id) =>
        toRoad.LengthSquared() > 1e-6f
            ? MathF.Atan2(-toRoad.X, -toRoad.Y)
            : Hash01(id, 83) * MathF.Tau;

    // Ф16.4/WP-A: брендовый тинт ПВЗ по brand=*/operator=*; unknown →
    // default (белый, альбедо .mtl модели)
    internal static Color PoiBrandTint(Dictionary<string, string> tags)
    {
        string b = tags.GetValueOrDefault("brand");
        if (string.IsNullOrEmpty(b)) b = tags.GetValueOrDefault("operator");
        if (string.IsNullOrEmpty(b)) return default;
        string bl = b.ToLowerInvariant();
        if (bl.Contains("wildberries") || bl.Contains("вайлдберриз"))
            return new Color(0.839f, 0f, 0.11f);            // WB #d6001c
        if (bl.Contains("ozon") || bl.Contains("озон"))
            return new Color(0f, 0.357f, 1f);               // Ozon #005bff
        if (bl.Contains("яндекс") || bl.Contains("yandex"))
            return new Color(1f, 0.8f, 0f);                 // Яндекс #ffcc00
        return default;
    }

    // Ф16.4/WP-A: подтип vending=* → модель партии Ф16.4; отсутствие
    // модели — фолбэк на базовый автомат, затем киоск
    private static string VendingModel(Dictionary<string, string> tags)
    {
        string def = ObjLoader.Get("infra/vending_machine") != null
            ? "infra/vending_machine" : "kiosk";
        string v = tags.GetValueOrDefault("vending");
        if (v == null) return def;
        if (v.Contains("coffee") && ObjLoader.Get("infra/vending_coffee") != null)
            return "infra/vending_coffee";
        if (v.Contains("ticket") && ObjLoader.Get("infra/vending_ticket") != null)
            return "infra/vending_ticket";
        if (v.Contains("water") && ObjLoader.Get("infra/vending_water") != null)
            return "infra/vending_water";
        return def;
    }

    // Ф16.4/WP-A: семейство киоска для узла shop=* без полигона здания;
    // internal — проверки selftest
    internal static string KioskFamily(string shop) => shop switch
    {
        // еда: бакалея, напитки, гастрономия
        "bakery" or "convenience" or "confectionery" or "pastry"
            or "greengrocer" or "dairy" or "cheese" or "deli" or "seafood"
            or "butcher" or "alcohol" or "beverages" or "coffee" or "tea"
            or "chocolate" or "ice_cream" or "fast_food" or "food" or "farm"
            or "honey" or "pasta" or "bread" or "wine" or "beer"
            => "amenity/kiosk_food",
        // услуги: бьюти, ремонт, документы
        "hairdresser" or "beauty" or "tailor" or "repair" or "dry_cleaning"
            or "laundry" or "massage" or "tattoo" or "funeral_directors"
            or "optician" or "hearing_aids" or "medical_supply"
            or "pet_grooming" or "photo" or "copyshop" or "travel_agency"
            or "insurance" or "ticket" or "money_lender" or "pawnbroker"
            or "locksmith" => "amenity/kiosk_service",
        _ => "amenity/kiosk_retail",
    };

    // v0.40 (Ф8): ключи и таблица простых пропов (заявка №4, партия 2);
    // v0.60 (заявка №8): + traffic_sign/public_transport/xmas:feature
    private static readonly string[] PoiPropKeys =
    {
        "highway", "railway", "advertising", "amenity", "leisure",
        "sport", "information", "tourism", "emergency", "attraction",
        "historic", "traffic_sign", "public_transport", "xmas:feature", "natural", "building",
        // Ф16.4/WP-A: узловая колонка АЗС (shop=fuel без полигона)
        "shop",
    };
    private static readonly Dictionary<string, (string model, int mode)>
        PoiPropTable = new()
    {
        ["highway\u0001give_way"] = ("infra/sign_give_way", 2),
        ["highway\u0001stop"] = ("infra/sign_give_way", 2),
        ["highway\u0001traffic_signals"] = ("infra/traffic_light", 2),
        ["highway\u0001speed_camera"] = ("infra/traffic_camera", 2),
        ["railway\u0001buffer_stop"] = ("infra/buffer_stop", 1),
        ["advertising\u0001column"] = ("infra/city_column", 0),
        ["advertising\u0001totem"] = ("infra/city_column", 2),
        ["advertising\u0001billboard"] = ("infra/billboard", 2),
        ["amenity\u0001atm"] = ("infra/atm", 2),
        ["amenity\u0001taxi"] = ("infra/taxi_sign", 2),
        ["amenity\u0001smoking_area"] = ("infra/smoking_bin", 0),
        ["amenity\u0001bicycle_rental"] = ("park/bike_station", 0),
        // v0.41 (заявка №5, партия 3)
        ["amenity\u0001weighbridge"] = ("infra/weighbridge", 0),
        ["amenity\u0001shower"] = ("beach/shower_cabin", 0),
        ["amenity\u0001parking"] = ("infra/sign_parking", 2),
        ["leisure\u0001fitness_station"] = ("park/fitness_rig", 0),
        ["leisure\u0001picnic_table"] = ("park/picnic_table", 0),
        ["leisure\u0001bandstand"] = ("park/bandstand", 0),
        ["sport\u0001table_tennis"] = ("park/table_tennis", 0),
        ["tourism\u0001information"] = ("infra/info_board", 2),
        ["tourism\u0001viewpoint"] = ("infra/info_board", 0),
        ["emergency\u0001water_tank"] = ("infra/fire_water_tank", 0),
        ["emergency\u0001lifeguard"] = ("beach/lifeguard_tower", 0),
        ["emergency\u0001life_ring"] = ("beach/life_ring_stand", 0),
        ["attraction\u0001amusement_ride"] = ("park/amusement_ride", 0),
        ["historic\u0001wayside_cross"] = ("landmark/wayside_cross", 0),
        // v0.47 (Ф10.3): столбик-указатель (заявка №6)
        ["information\u0001guidepost"] = ("park/guidepost", 0),
        // v0.52 (Ф11.4/Ф11.5): мегаполис — Москва-Сити (заявка №7)
        ["railway\u0001subway_entrance"] = ("infra/subway_entrance", 2),
        ["railway\u0001train_station_entrance"] = ("infra/subway_entrance", 2),
        ["amenity\u0001parking_entrance"] = ("infra/parking_entrance", 2),
        ["information\u0001map"] = ("infra/info_map", 0),
        ["advertising\u0001screen"] = ("infra/video_wall", 2),
        // v0.60 (заявка №8): партия city_point_props_v8 + код-маппинги
        ["amenity\u0001payment_terminal"] = ("infra/payment_terminal", 2),
        ["amenity\u0001charging_station"] = ("infra/ev_charger", 0),
        ["amenity\u0001parcel_locker"] = ("infra/parcel_locker", 0),
        ["emergency\u0001fire_hose"] = ("infra/fire_cabinet", 0),
        ["emergency\u0001fire_extinguisher"] = ("infra/fire_cabinet", 0),
        ["information\u0001board"] = ("infra/info_board", 2),
        ["railway\u0001switch"] = ("infra/switch_box", 1),
        ["railway\u0001milestone"] = ("infra/milestone", 1),
        ["railway\u0001stop"] = ("infra/stop_sign", 2),
        ["railway\u0001crossing"] = ("infra/sign_ped", 2),
        ["railway\u0001railway_crossing"] = ("infra/sign_ped", 2),
        ["traffic_sign\u0001maxspeed"] = ("infra/speed_limit_sign", 2),
        ["public_transport\u0001stop_position"] = ("infra/stop_sign", 2),
        ["xmas:feature\u0001tree"] = ("play/xmas_tree", 0),
        // v0.61 (заявка №9): партия city_props_v9
        ["railway\u0001tram_stop"] = ("infra/tram_stop", 2),
        // Ф14.1: трамвайные переезды на существующих знаках
        ["railway\u0001tram_crossing"] = ("infra/sign_ped", 2),
        ["railway\u0001tram_level_crossing"] = ("infra/traffic_light", 2),
        ["railway\u0001signal"] = ("infra/railway_signal", 1),
        ["highway\u0001traffic_mirror"] = ("infra/traffic_mirror", 2),
        ["advertising\u0001poster_box"] = ("infra/poster_box", 2),
        ["advertising\u0001board"] = ("infra/poster_box", 2),
        ["emergency\u0001phone"] = ("infra/emergency_phone", 2),
        ["amenity\u0001recycling"] = ("infra/recycling_bin", 0),
        ["amenity\u0001ticket_validator"] = ("infra/ticket_validator", 2),
        ["amenity\u0001clock"] = ("infra/street_clock", 0),
        ["amenity\u0001kick-scooter_parking"] = ("infra/kick_scooter_dock", 0),
        ["amenity\u0001fuel"] = ("infra/fuel_pump", 0),
        // Ф16.4/WP-A: уличная мини-инфраструктура (партия yeysk_props_f16)
        ["amenity\u0001car_wash"] = ("infra/car_wash", 2),
        ["amenity\u0001bicycle_repair_station"] = ("park/bike_repair", 0),
        ["amenity\u0001security_booth"] = ("infra/guard_booth", 2),
        ["amenity\u0001luggage_locker"] = ("infra/luggage_lockers", 0),
        ["amenity\u0001luggage_lockers"] = ("infra/luggage_lockers", 0),
        ["amenity\u0001telephone"] = ("infra/payphone", 2),
        ["amenity\u0001photo_booth"] = ("infra/photo_booth", 0),
        ["amenity\u0001compressed_air"] = ("infra/air_compressor", 0),
        ["amenity\u0001grit_bin"] = ("infra/grit_bin", 0),
        ["amenity\u0001money_transfer"] = ("infra/payment_terminal", 2),
        ["shop\u0001fuel"] = ("infra/fuel_pump", 0),
        // Ф16.4/WP-D: баня-сруб и обелиск (узлы)
        ["leisure\u0001sauna"] = ("landmark/sauna_log", 0),
        ["historic\u0001obelisk"] = ("landmark/obelisk", 0),
        // Ф16.4/WP-E + WP-F: природа, вода, исторические и инфраструктурные узлы
        ["natural\u0001tree_stump"] = ("trees/tree_stump", 0),
        ["historic\u0001cannon"] = ("landmark/cannon", 0),
        ["historic\u0001heritage"] = ("infra/heritage_plaque", 2),
        ["barrier\u0001metal_detector"] = ("infra/metal_detector", 2),
        ["emergency\u0001water_rescue"] = ("beach/lifeguard_tower", 0),
        ["emergency\u0001fire_service_inlet"] = ("infra/manhole", 0),
        ["railway\u0001halt"] = ("infra/busstop", 2),
        ["building\u0001railway_car"] = ("infra/railway_car_ground", 0),
        ["building\u0001houseboat"] = ("beach/houseboat", 0),
    };

    /// <summary>«Зебра» на дороге: 6 полос поперёк пешеходного пути.</summary>
    /// <summary>v0.49 (Ф10.5): лежачий полицейский — асфальтовая полоса
    /// поперёк проезда во всю ширину дороги, верх на 0.09 м над полотном
    /// (0.07–0.10 м по спеке), сверху белые поперечные штрихи.</summary>
    private static void EmitSpeedHump(Acc acc, float x, float z,
        Vector2 roadDir, TerrainData grid, RoadSpec.Spec spec)
    {
        var across = new Vector2(-roadDir.Y, roadDir.X);
        acc.SetMaterial("roadsurface/asphalt");
        EmitBar(grid, acc, x, z, across, spec.FullWidth * 0.5f, 0.8f,
            spec.Lift - 0.04f, spec.Lift + 0.09f, spec.SurfaceColor);
        acc.SetMaterial("roadsurface/markings");
        var white = new Color(0.92f, 0.92f, 0.90f);
        for (int k = -2; k <= 1; k++)
        {
            float off = k * 0.5f + 0.25f;   // 4 штриха вдоль оси дороги
            EmitFlatQuad(acc, x + roadDir.X * off, z + roadDir.Y * off,
                across, spec.FullWidth * 0.32f, 0.14f, grid, white,
                spec.Lift + 0.10f);
        }
    }

    private static void EmitZebra(Acc acc, float x, float z, Vector2 lineDir,
        TerrainData grid, bool tactile = false, bool hasIsland = false)
    {
        acc.SetMaterial("roadsurface/markings");
        var white = new Color(0.92f, 0.92f, 0.90f);
        var dir = lineDir.LengthSquared() > 1e-8f ? lineDir : Vector2.Right;
        var roadDir = new Vector2(-dir.Y, dir.X);
        if (hasIsland)
        {
            // v0.50 (Ф10.6): зебра с разрывом и островком безопасности в центре
            for (int k = -4; k <= -2; k++)
            {
                float off = k * 0.65f - 0.55f;
                EmitFlatQuad(acc, x + dir.X * off, z + dir.Y * off, roadDir,
                    2.0f, 0.25f, grid, white);
            }
            for (int k = 2; k <= 4; k++)
            {
                float off = k * 0.65f + 0.55f;
                EmitFlatQuad(acc, x + dir.X * off, z + dir.Y * off, roadDir,
                    2.0f, 0.25f, grid, white);
            }
            acc.SetMaterial("roadsurface/concrete");
            EmitBar(grid, acc, x, z, roadDir, 2.3f, 0.85f, 0.02f, 0.18f,
                new Color(0.76f, 0.76f, 0.74f));
        }
        else
        {
            for (int k = -3; k <= 2; k++)
            {
                float off = k * 0.62f;
                EmitFlatQuad(acc, x + dir.X * off, z + dir.Y * off, roadDir,
                    2.0f, 0.25f, grid, white);
            }
        }
        // v0.50 (Ф10.6): тактильная плитка — жёлтая полоса 1×2.5 м перед зеброй
        if (tactile)
        {
            acc.SetMaterial(null);
            var yellow = new Color(0.96f, 0.80f, 0.12f);
            float approach = hasIsland ? 3.9f : 2.75f;
            EmitFlatQuad(acc, x + dir.X * approach, z + dir.Y * approach,
                roadDir, 1.25f, 0.50f, grid, yellow, 0.085f);
            EmitFlatQuad(acc, x - dir.X * approach, z - dir.Y * approach,
                roadDir, 1.25f, 0.50f, grid, yellow, 0.085f);
        }
    }

    /// <summary>v0.50 (Ф10.6): навигационные знаки seamark — буи lateral/cardinal
    /// и портовые огни light_minor/major.</summary>
    private static void EmitSeamark(Acc acc, float x, float z,
        Dictionary<string, string> tags, TerrainData grid)
    {
        float gy = MathF.Max(grid.SampleClamped(x, z), SeaLevelY);
        string st = tags.GetValueOrDefault("seamark:type", "");
        string colStr = (tags.GetValueOrDefault("seamark:buoy_lateral:colour")
            ?? tags.GetValueOrDefault("seamark:beacon_lateral:colour")
            ?? tags.GetValueOrDefault("seamark:light:colour") ?? "").ToLowerInvariant();
        Color bodyCol = colStr.Contains("red") ? new Color(0.84f, 0.16f, 0.14f)
            : colStr.Contains("green") ? new Color(0.14f, 0.64f, 0.24f)
            : colStr.Contains("yellow") ? new Color(0.92f, 0.78f, 0.12f)
            : new Color(0.88f, 0.88f, 0.86f);
        acc.SetMaterial("barriersurface/metal");
        if (st.StartsWith("buoy"))
        {
            EmitCylinder(acc, x, z, 0.95f, 0.75f, gy - 0.1f, gy + 0.65f, bodyCol, 10);
            EmitCylinder(acc, x, z, 0.45f, 0.14f, gy + 0.65f, gy + 2.3f, bodyCol, 8);
            EmitCylinder(acc, x, z, 0.18f, 0.18f, gy + 2.3f, gy + 2.65f,
                new Color(1f, 0.95f, 0.70f), 8);
        }
        else
        {
            EmitCylinder(acc, x, z, 0.35f, 0.22f, gy - 0.1f, gy + 4.2f, bodyCol, 8);
            EmitCylinder(acc, x, z, 0.28f, 0.28f, gy + 4.2f, gy + 4.8f,
                new Color(1f, 0.90f, 0.55f), 8);
        }
    }

    private static void EmitFlatQuad(Acc acc, float cx, float cz, Vector2 dir,
        float halfLen, float halfWid, TerrainData grid, Color col,
        float height = 0.07f)
    {
        var p = new Vector2(-dir.Y, dir.X);
        Vector3 V(float dx, float dz)
        {
            float wx = cx + dir.X * dx + p.X * dz;
            float wz = cz + dir.Y * dx + p.Y * dz;
            return new Vector3(wx, grid.SampleClamped(wx, wz) + height, wz);
        }
        var a = V(-halfLen, -halfWid);
        var b = V(-halfLen, halfWid);
        var c = V(halfLen, halfWid);
        var d = V(halfLen, -halfWid);
        acc.TriUp(a, b, c, col);
        acc.TriUp(a, c, d, col);
    }

    /// <summary>Ж/д переезд: деревянный настил + 2 сигнальных столбика.</summary>
    private static void EmitLevelCrossing(Acc acc, float x, float z,
        Vector2 lineDir, TerrainData grid)
    {
        acc.SetMaterial("barriersurface/metal");
        var wood = new Color(0.45f, 0.36f, 0.26f);
        var red = new Color(0.70f, 0.16f, 0.14f);
        var dir = lineDir.LengthSquared() > 1e-8f ? lineDir : Vector2.Right;
        var across = new Vector2(-dir.Y, dir.X);
        EmitBar(grid, acc, x - dir.X * 0.7f, z - dir.Y * 0.7f, across,
            2.2f, 0.18f, 0.05f, 0.22f, wood);
        EmitBar(grid, acc, x + dir.X * 0.7f, z + dir.Y * 0.7f, across,
            2.2f, 0.18f, 0.05f, 0.22f, wood);
        // v0.40 (Ф8): шлагбаум переезда поперёк дороги (OBJ)
        if (ObjLoader.Get("infra/lift_gate") != null)
        {
            float gx = x + across.X * 3.4f, gz = z + across.Y * 3.4f;
            var tLC = Transform3D.Identity
                .Rotated(Vector3.Up, MathF.Atan2(-across.Y, across.X))
                .Translated(new Vector3(gx,
                    grid.SampleClamped(gx, gz) - 0.02f, gz));
            EmitObj(acc, "infra/lift_gate", tLC);
        }
        for (int s = -1; s <= 1; s += 2)
        {
            float sx = x + across.X * 2.6f * s;
            float sz = z + across.Y * 2.6f * s;
            float sg = grid.SampleClamped(sx, sz);
            EmitRod(acc, new Vector3(sx, sg - 0.2f, sz),
                new Vector3(sx, sg + 1.6f, sz), 0.06f, red);
        }
    }

    /// <summary>v0.36: уличный фонарь — OBJ-модель (v0.39, props/infra/lamp,
    /// кронштейн вдоль dir, головка — группа head: ночью эмиссия) или
    /// столб+кронштейн-фолбэк. Головка в LampHeads для ночного режима.
    /// Общий для узлов highway=street_lamp и дорог lit=yes.</summary>
    private static void EmitStreetLamp(Acc acc, TerrainData grid,
        float x, float z, float gy, Vector2 dir, Result res, float h)
    {
        if (dir.LengthSquared() < 1e-8f) dir = Vector2.Right;
        if (ObjLoader.Get("infra/lamp") != null)
        {
            // модель: голова на −Z (z −1.74..−1.36, y 8.32..8.39) →
            // поворот оси −Z вдоль dir
            float s = Math.Clamp(h / 8.5f, 0.5f, 1.6f);
            var t = Transform3D.Identity
                .Scaled(Vector3.One * s)
                .Rotated(Vector3.Up, MathF.Atan2(-dir.X, -dir.Y))
                .Translated(new Vector3(x, gy - 0.05f, z));
            EmitObj(acc, "infra/lamp", t);
            res.LampHeads.Add(new Vector3(x + dir.X * 1.55f * s,
                gy + 8.35f * s, z + dir.Y * 1.55f * s));
            return;
        }
        acc.SetMaterial("barriersurface/metal");
        var gray = new Color(0.30f, 0.31f, 0.33f);
        var lamp = new Color(0.85f, 0.82f, 0.70f);
        EmitRod(acc, new Vector3(x, gy - 0.2f, z),
            new Vector3(x, gy + h, z), 0.07f, gray);
        EmitRod(acc, new Vector3(x, gy + h - 0.2f, z),
            new Vector3(x + dir.X * 0.9f, gy + h - 0.2f,
                z + dir.Y * 0.9f), 0.05f, gray);
        EmitBar(grid, acc, x + dir.X * 0.9f, z + dir.Y * 0.9f, dir,
            0.20f, 0.09f, h - 0.45f, h - 0.15f, lamp);
        res.LampHeads.Add(new Vector3(x + dir.X * 0.9f, gy + h - 0.3f,
            z + dir.Y * 0.9f));
    }

    /// <summary>v0.36: фонари вдоль дороги с тегом lit=yes — шаг 35 м,
    /// стороны чередуются, столб у кромки полотна (half + 0.7 м).</summary>
    private static void EmitRoadLamps(List<Vector3> run, float half,
        TerrainData grid, Acc barAcc, Result res)
    {
        const float step = 35f;
        float next = step * 0.5f;
        float cum = 0f;
        for (int i = 0; i + 1 < run.Count; i++)
        {
            float ax = run[i].X, az = run[i].Z;
            float bx = run[i + 1].X, bz = run[i + 1].Z;
            float dx = bx - ax, dz = bz - az;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 1e-4f) continue;
            var dir = new Vector2(dx / len, dz / len);
            var perp = new Vector2(-dir.Y, dir.X);
            while (next <= cum + len)
            {
                float t = next - cum;
                float x = ax + dx * t, z = az + dz * t;
                bool left = ((int)(next / step) & 1) == 0;
                float off = (left ? 1f : -1f) * (half + 0.7f);
                float lx = x + perp.X * off, lz = z + perp.Y * off;
                EmitStreetLamp(barAcc, grid, lx, lz,
                    grid.SampleClamped(lx, lz), dir, res, 6f);
                res.RoadLampCount++;
                next += step;
            }
            cum += len;
        }
    }

    /// <summary>v0.39 (Ф7.3): лодки на пляже — 1–2 шт по хешу полигона,
    /// киль на песке/у кромки (смещение от центра до 8 м).</summary>
    private static void EmitBeachBoats(Acc acc, List<P2> ring,
        TerrainData grid, long id, Result res)
    {
        if (ObjLoader.Get("beach/boat") == null) return;
        float cx = 0, cz = 0;
        foreach (var p in ring) { cx += (float)p.X; cz += (float)p.Z; }
        int n = Math.Max(1, ring.Count);
        cx /= n; cz /= n;
        int boats = Hash01(id, 31) < 0.6f ? 1 : 2;
        for (int i = 0; i < boats; i++)
        {
            float a = Hash01(id, 32 + i) * MathF.Tau;
            float r = 2f + 6f * Hash01(id, 35 + i);
            float bx = cx + MathF.Sin(a) * r, bz = cz + MathF.Cos(a) * r;
            var t = Transform3D.Identity
                .Rotated(Vector3.Up, Hash01(id, 38 + i) * MathF.Tau)
                .Translated(new Vector3(bx,
                    grid.SampleClamped(bx, bz) + 0.02f, bz));
            EmitObj(acc, "beach/boat", t);
            res.PoiCount++;
        }
    }

    /// <summary>v0.39 (Ф7.3): инвентарь детской площадки — 2–3 модели
    /// (качели/горка/карусель) вокруг центра полигона.</summary>
    private static void EmitPlaygroundEquip(Acc acc, List<P2> ring,
        TerrainData grid, long id, Result res)
    {
        if (ObjLoader.Get("play/swing") == null) return;
        float cx = 0, cz = 0;
        foreach (var p in ring) { cx += (float)p.X; cz += (float)p.Z; }
        int n = Math.Max(1, ring.Count);
        cx /= n; cz /= n;
        var models = new[] { "play/swing", "play/slide", "play/carousel" };
        int count = 2 + (int)(Hash01(id, 41) * 2f);   // 2–3 предмета
        int placed = 0;
        for (int i = 0; i < count; i++)
        {
            string m = models[(int)(Hash01(id, 42 + i) * 3f) % 3];
            float a = Hash01(id, 45 + i) * MathF.Tau;
            float r = 1.5f + 3.5f * Hash01(id, 48 + i);
            float px = cx + MathF.Sin(a) * r, pz = cz + MathF.Cos(a) * r;
            var t = Transform3D.Identity
                .Rotated(Vector3.Up, Hash01(id, 51 + i) * MathF.Tau)
                .Translated(new Vector3(px,
                    grid.SampleClamped(px, pz), pz));
            EmitObj(acc, m, t);
            res.PoiCount++;
            placed++;
        }
        res.PlayEquipPlaced += placed;
    }

    /// <summary>v0.40 (Ф8): парковый аттракцион (чашечная карусель) —
    /// 1 модель в центре полигона.</summary>
    private static void EmitAmusementRide(Acc acc, List<P2> ring,
        TerrainData grid, long id, Result res)
    {
        if (ObjLoader.Get("park/amusement_ride") == null) return;
        float cx = 0, cz = 0;
        foreach (var p in ring) { cx += (float)p.X; cz += (float)p.Z; }
        int n = Math.Max(1, ring.Count);
        cx /= n; cz /= n;
        var t = Transform3D.Identity
            .Rotated(Vector3.Up, Hash01(id, 81) * MathF.Tau)
            .Translated(new Vector3(cx,
                grid.SampleClamped(cx, cz) + 0.02f, cz));
        EmitObj(acc, "park/amusement_ride", t);
        res.PoiCount++;
    }

    /// <summary>v0.41 (заявка №5): аттракционы без корпуса — колесо
    /// обозрения, карусель-конус, фигуры животных в загонах (по 2 шт
    /// лошадь/олень, выбор по хешу). Вызывается для ways с attraction=*
    /// и без building=*.</summary>
    private static void EmitAttraction(Acc acc, OsmWay w, OsmGeoFrame frame,
        float extent, TerrainData grid, Result res)
    {
        string at = w.Tags["attraction"];
        string m1 = at == "big_wheel" ? "park/big_wheel"
            : at == "carousel" ? "park/carousel_zoo"
            : (Hash01(w.Id, 91) < 0.5f
                ? "landmark/animal_horse" : "landmark/animal_deer");
        if (ObjLoader.Get(m1) == null) return;
        var ring = PolygonToWorld(EnsureClosed(w.Geometry),
            frame, extent, res, out _);
        if (ring == null) return;
        float cx = 0, cz = 0;
        foreach (var p in ring) { cx += (float)p.X; cz += (float)p.Z; }
        int n = Math.Max(1, ring.Count);
        cx /= n; cz /= n;
        // v0.41.1: острова зверинца в лимане не замаплены coastline'ом —
        // над водой проп не ставим (утонет в морской плоскости).
        if (grid.SampleClamped(cx, cz) < SeaLevelY - 0.4f) return;
        var t = Transform3D.Identity
            .Rotated(Vector3.Up, Hash01(w.Id, 81) * MathF.Tau)
            .Translated(new Vector3(cx,
                grid.SampleClamped(cx, cz) + 0.02f, cz));
        if (at == "big_wheel" && LivingCity.Enabled &&
            ObjLoader.Get("park/big_wheel#static") != null &&
            ObjLoader.Get("park/big_wheel#rot") != null)
        {
            EmitObj(acc, "park/big_wheel#static", t);
            res.AnimatedWheels.Add(t);
        }
        else
            EmitObj(acc, m1, t);
        res.PoiCount++;
        if (at == "animal")
        {
            // второй зверь со сдвигом 3 м, другой вид и разворот
            string m2 = m1 == "landmark/animal_horse"
                ? "landmark/animal_deer" : "landmark/animal_horse";
            if (ObjLoader.Get(m2) == null) return;
            var t2 = Transform3D.Identity
                .Rotated(Vector3.Up, Hash01(w.Id, 92) * MathF.Tau)
                .Translated(new Vector3(cx + 3f,
                    grid.SampleClamped(cx + 3f, cz), cz));
            EmitObj(acc, m2, t2);
            res.PoiCount++;
        }
    }

    /// <summary>v0.40 (Ф8): линия «столбики с цепью» — тайлы модели
    /// каждые ~4.1 м вдоль way.</summary>
    private static bool EmitChainLine(Acc acc, OsmWay w, OsmGeoFrame frame,
        TerrainData grid, Result res)
    {
        if (ObjLoader.Get("beach/chain_line") == null) return false;
        if (w.Geometry is not { Length: >= 2 }) return false;
        var pts = new List<(float x, float z)>();
        foreach (var g in w.Geometry)
        {
            var (px, pz) = frame.ToWorld(g[0], g[1]);
            pts.Add((px, pz));
        }
        for (int i = 1; i < pts.Count; i++)
        {
            var (x0, z0) = pts[i - 1];
            var (x1, z1) = pts[i];
            float dx = x1 - x0, dz = z1 - z0;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 0.3f) continue;
            int nC = Math.Max(1, (int)(len / 4.1f));
            for (int k = 0; k < nC; k++)
            {
                float t = (k + 0.5f) / nC;
                float px = x0 + dx * t, pz = z0 + dz * t;
                var tC = Transform3D.Identity
                    .Rotated(Vector3.Up, MathF.Atan2(-dz, dx))
                    .Translated(new Vector3(px,
                        grid.SampleClamped(px, pz), pz));
                EmitObj(acc, "beach/chain_line", tC);
            }
            res.BarrierCount++;
        }
        return true;
    }

    /// <summary>Вход в здание: тёмная дверная панель на стене.</summary>
    private static void EmitDoor(Acc acc, float x, float z, Vector2 lineDir,
        TerrainData grid)
    {
        acc.SetMaterial("buildingwall/concrete");
        var dark = new Color(0.14f, 0.14f, 0.15f);
        var dir = lineDir.LengthSquared() > 1e-8f ? lineDir : Vector2.Right;
        EmitBar(grid, acc, x, z, dir, 0.55f, 0.12f, 0.2f, 2.2f, dark);
        // v0.28 (Ф9.4): козырёк над дверью
        EmitBar(grid, acc, x, z, dir, 0.78f, 0.30f, 2.32f, 2.40f,
            new Color(0.42f, 0.42f, 0.44f));
    }

    /// <summary>Слип (спуск к воде): наклонная бетонная плита.</summary>
    private static void EmitSlipway(Acc acc, float x, float z,
        Vector2 lineDir, TerrainData grid)
    {
        acc.SetMaterial("roadsurface/concrete");
        var gray = new Color(0.55f, 0.55f, 0.53f);
        var dir = lineDir.LengthSquared() > 1e-8f ? lineDir : Vector2.Right;
        float gx = x - dir.X * 1.5f, gz = z - dir.Y * 1.5f;
        EmitRod(acc, new Vector3(gx, grid.SampleClamped(gx, gz), gz),
            new Vector3(x + dir.X * 2.5f, -0.45f, z + dir.Y * 2.5f), 1.7f,
            gray);
    }

    /// <summary>Памятник/артwork: постамент + стела или фигура.</summary>
    private static void EmitMonument(Acc acc, float x, float z,
        Vector2 lineDir, TerrainData grid, bool stele)
    {
        acc.SetMaterial("barriersurface/stone");
        var stone = new Color(0.55f, 0.54f, 0.52f);
        var bronze = new Color(0.38f, 0.35f, 0.30f);
        var dir = lineDir.LengthSquared() > 1e-8f ? lineDir : Vector2.Right;
        EmitBar(grid, acc, x, z, dir, 1.0f, 0.7f, 0f, 0.8f, stone);
        if (stele)
            EmitBar(grid, acc, x, z, dir, 0.30f, 0.22f, 0.8f, 3.4f, stone);
        else
        {
            float gy = grid.SampleClamped(x, z);
            EmitBar(grid, acc, x, z, dir, 0.25f, 0.25f, 0.8f, 1.5f, bronze);
            EmitRod(acc, new Vector3(x, gy + 0.8f, z),
                new Vector3(x, gy + 1.9f, z), 0.12f, bronze);
        }
    }

    // ------------------------------------------------------------------
    // Фаза 4 (v0.16): «Точность» — навесы, пешеходные площади.
    // ------------------------------------------------------------------

    /// <summary>Навес (building=roof, Ф4.1): плита-крыша на колоннах,
    /// без стен. Колонны по периметру с шагом ~4 м.</summary>
    private static void BuildCanopy(Dictionary<string, string> tags,
        List<P2> outer, List<List<P2>> holes, TerrainData grid, Acc acc,
        Result res)
    {
        var spec = BuildingSpec.Parse(tags, BuildingColor(tags));
        float baseY = float.MaxValue;
        foreach (var p in outer)
            baseY = Math.Min(baseY, grid.SampleClamped((float)p.X, (float)p.Z));
        float roofY = baseY + Math.Max(spec.Height, 2.5f);
        acc.SetMaterial("buildingwall/metal");
        var slab = new Color(0.55f, 0.56f, 0.58f);
        var post = new Color(0.36f, 0.37f, 0.39f);
        float th = 0.12f;

        // Плита: верхняя и нижняя поверхности по триангуляции контура.
        var tris = PolyMath.Triangulate(outer,
            holes ?? new List<List<P2>>(), out var verts);
        for (int i = 0; i + 2 < tris.Count; i += 3)
        {
            Vector3 V(int vi, float y) =>
                new((float)verts[vi].X, y, (float)verts[vi].Z);
            var A = V(tris[i], roofY);
            var Bv = V(tris[i + 1], roofY);
            var C = V(tris[i + 2], roofY);
            acc.TriUp(A, Bv, C, slab);
            acc.TriUp(V(tris[i], roofY - th), V(tris[i + 2], roofY - th),
                V(tris[i + 1], roofY - th), post);
        }
        // Борт плиты + колонны по периметру.
        for (int i = 0; i < outer.Count; i++)
        {
            var a = outer[i];
            var b = outer[(i + 1) % outer.Count];
            float ax = (float)a.X, az = (float)a.Z;
            float bx = (float)b.X, bz = (float)b.Z;
            var seg = new Vector2(bx - ax, bz - az);
            float len = seg.Length();
            if (len < 0.5f) continue;
            var n = new Vector3(-seg.Y / len, 0, seg.X / len);
            var A = new Vector3(ax, roofY, az);
            var Bv = new Vector3(bx, roofY, bz);
            var A2 = new Vector3(ax, roofY - th, az);
            var B2 = new Vector3(bx, roofY - th, bz);
            acc.Tri(A, n, Bv, n, B2, n, slab);
            acc.Tri(A, n, B2, n, A2, n, slab);
            int steps = Math.Max(1, (int)MathF.Ceiling(len / 4f));
            for (int k = 0; k <= steps; k++)
            {
                float t = k / (float)steps;
                float px = ax + (bx - ax) * t, pz = az + (bz - az) * t;
                float gy = grid.SampleClamped(px, pz);
                EmitRod(acc, new Vector3(px, gy - 0.15f, pz),
                    new Vector3(px, roofY - th, pz), 0.12f, post);
            }
        }
        res.CanopyCount++;
    }

    /// <summary>Пешеходная площадь (highway=* + area=yes, Ф4.2):
    /// заливка полигоном по контуру, материал paving.</summary>
    private static void BuildPedArea(OsmWay w, OsmGeoFrame frame,
        TerrainData grid, Acc rAcc, Result res)
    {
        if (w.Geometry == null || w.Geometry.Length < 3) return;
        var ring = new List<P2>();
        foreach (var pt in w.Geometry)
        {
            var (x, z) = frame.ToWorld(pt[0], pt[1]);
            ring.Add(new P2(x, z));
        }
        if (Math.Abs(PolyMath.Shoelace(ring)) / 2.0 < 3.0) return;
        var tris = PolyMath.Triangulate(ring, new List<List<P2>>(),
            out var verts);
        rAcc.SetMaterial("roadsurface/paving");
        var col = new Color(0.60f, 0.59f, 0.57f);
        for (int i = 0; i + 2 < tris.Count; i += 3)
        {
            Vector3 V(int vi) =>
                new((float)verts[vi].X,
                    grid.SampleClamped((float)verts[vi].X,
                        (float)verts[vi].Z) + 0.06f,
                    (float)verts[vi].Z);
            rAcc.TriUp(V(tris[i]), V(tris[i + 1]), V(tris[i + 2]), col);
        }
        res.PedAreaCount++;
    }

}
