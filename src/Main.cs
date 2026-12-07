using Godot;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Environment = System.Environment;

namespace GodotOsmRender;

/// <summary>
/// Этап 1: генерация ландшафта из карты высот Mapbox terrain-rgb
/// и наложение спутниковых снимков Mapbox Satellite.
///
/// Пайплайн: загрузка terrain-тайлов -> декодирование высот -> сетка -> меш
/// -> загрузка satellite-тайлов -> склейка и обрезка по bbox -> текстура
/// -> сцена (небо/солнце/камера) -> OSM -> свободная камера (GOR_FLY=1,
/// по умолчанию) или автоскриншоты и выход (GOR_FLY=0).
/// </summary>
public partial class Main : Node3D
{
    // --- Параметры Этапа 1 (переопределяются переменными окружения GOR_*) ---
    // v0.86: игра «Оператор БПЛА» — основной режим приложения.
    // v0.87: GOR_GAME=1 ПО УМОЛЧАНИЮ; GOR_GAME=0 — режим разработки рендерера.
    // Горно-Алтайск (город с застройкой, влезает в 4 ГБ песочницы; Москва-Сити
    // в игре — только через GOR_SCENE_SAVE/LOAD или на пользовательском GPU).
    private static readonly bool GameMode = EnvS("GOR_GAME", "1") == "1";
    // Основной полигон разработки: Москва-Сити (небоскрёбы, building:part,
    // Москва-река, мосты/развязки, метро/МЦК, плотная городская застройка).
    // v0.93: в игре центр берётся из пресета локации профиля (меню ◀/▶);
    // env GOR_CENTER_LAT/LON сохраняет приоритет (CI, разработка, регионы).
    private static readonly LocationCatalog.Entry GameLocation = ResolveGameLocation();

    private static LocationCatalog.Entry ResolveGameLocation()
    {
        // v0.93.2: GOR_LOCATION=<ключ LocationCatalog> — CI-выбор пресета
        // локации без правки профиля (приоритет между координатами и профилем)
        string locEnv = System.Environment.GetEnvironmentVariable("GOR_LOCATION");
        if (locEnv.HasText()) return LocationCatalog.Find(locEnv);
        string latEnv = System.Environment.GetEnvironmentVariable("GOR_CENTER_LAT");
        string lonEnv = System.Environment.GetEnvironmentVariable("GOR_CENTER_LON");
        if (latEnv != null && lonEnv != null &&
            double.TryParse(latEnv, NumberStyles.Any, CultureInfo.InvariantCulture, out double la) &&
            double.TryParse(lonEnv, NumberStyles.Any, CultureInfo.InvariantCulture, out double lo))
            return new LocationCatalog.Entry("env", "env", la, lo);
        if (EnvS("GOR_GAME", "1") != "1")
            return new LocationCatalog.Entry("dev", "dev", 55.7490604, 37.5393920);
        return LocationCatalog.Find(GameProfile.Load().LocationKey);
    }

    private readonly double _centerLat = EnvD("GOR_CENTER_LAT", GameLocation.Lat);
    private readonly double _centerLon = EnvD("GOR_CENTER_LON", GameLocation.Lon);
    private readonly int _terrainZoom = EnvI("GOR_TERRAIN_ZOOM", 13);
    // Дефолт 0 = 1 z13-тайл (3.4 км, режим разработки); полный полигон
    // 10.1 км — GOR_TERRAIN_RADIUS=1 (Ф5.4).
    private readonly int _terrainRadius = EnvI("GOR_TERRAIN_RADIUS", 0);
    private int _satelliteZoom = EnvI("GOR_SATELLITE_ZOOM", 15);
    private readonly int _textureSize = EnvI("GOR_TEXTURE_SIZE", 2048);
    private readonly int _meshResolution = EnvI("GOR_MESH_RESOLUTION", 513);
    private readonly float _heightScale = (float)EnvD("GOR_HEIGHT_SCALE", 1.0);
    private readonly bool _mipmaps = EnvS("GOR_MIPMAPS", "1") == "1";
    private readonly bool _unshaded = EnvS("GOR_UNSHADED", "0") == "1";
    private readonly string _tonemap = EnvS("GOR_TONEMAP", "aces");
    private readonly string _cull = EnvS("GOR_CULL", "back");
    private readonly bool _noTex = EnvS("GOR_NOTEX", "0") == "1";
    private bool _shadows = EnvS("GOR_SHADOWS", "1") == "1";
    // v0.21: терраин — спутниковый снимок | тайловая трава (Фаза 7.1)
    private readonly string _terrain = EnvS("GOR_TERRAIN", "satellite");

    // --- Этап 2: OSM-данные ---
    private readonly bool _noOsm = EnvS("GOR_NO_OSM", "0") == "1";
    private readonly string _osmSrc = EnvS("GOR_OSM_SRC", "auto");        // auto|overpass|osmapi
    private readonly string _overpassUrls = EnvS("GOR_OVERPASS_URL", ""); // инстансы через запятую
    private readonly int _osmTimeout = EnvI("GOR_OSM_TIMEOUT", 90);       // секунд на запрос
    private bool _noLabels = EnvS("GOR_NO_LABELS", "0") == "1";  // этап 3: подписи

    // --- Режим работы ---
    /// <summary>Свободная камера (по умолчанию); автоматические прогоны: GOR_FLY=0.
    /// Игра (GOR_GAME=1, v0.87 — по умолчанию) требует _fly=true — _Process Main
    /// ведёт небо/стриминг.</summary>
    private readonly bool _fly = EnvS("GOR_FLY", "1") == "1" || EnvS("GOR_GAME", "1") == "1";
    // --- Ф12.1: автоматическая подгрузка локаций при движении камеры ---
    private readonly bool _streamEnabled = EnvS("GOR_STREAM", EnvS("GOR_FLY", "1")) == "1";
    // --- Ф16.1: неблокирующая загрузка тайлов (фон: декод/геометрия/кеш,
    //     главный поток: только Godot-объекты с бюджетом кадра) ---
    private readonly bool _asyncTile = EnvS("GOR_ASYNC_TILE", "1") == "1";
    private readonly float _streamMargin = (float)EnvD("GOR_STREAM_MARGIN", 0.35);
    private readonly int _streamKeepRadius = EnvI("GOR_STREAM_KEEP_RADIUS", 1);
    private readonly int _streamMaxTiles = EnvI("GOR_STREAM_MAX_TILES", 6);
    private readonly bool _streamPrefetch = EnvS("GOR_STREAM_PREFETCH", "0") == "1";
    private readonly bool _streamCache = EnvS("GOR_STREAM_CACHE", "1") == "1";
    private readonly bool _streamHorizon = EnvS("GOR_STREAM_HORIZON", "0") == "1";
    private string _streamCacheRootRef;
    private RegionStreamer _streamer;
    private TileFetcher _terrainFetcherRef;
    private TileFetcher _satFetcherRef;
    private string _cacheDirRef;
    // Ф16.2: оверлей интерактивной карты OSM (клавиша M, GOR_FLY=1)
    private MapOverlay _mapOverlay;
    private string[] _overpassServersRef;

    private const double EpsDeg = 1e-9;

    private Label _status;
    private Label _info;
    private Label _hint;          // подсказка по управлению (только режим полёта)
    private Camera3D _camera;

    // Живой HUD в режиме полёта: ссылка на данные, заполненные пайплайном.
    private TerrainData _gridRef;
    private float _extentRef;
    private DirectionalLight3D _sunRef;
    private CpuParticles3D _rainNode;
    private WorldEnvironment _worldEnv;
    private GfxEnvironment.TimePreset _curTimePreset = GfxEnvironment.ActivePreset;
    private DynamicSky.SkyMode _skyMode = DynamicSky.SkyMode.Layered;
    private float _daytimeHour = 15.0f;
    private bool _daytimeAuto;
    private float _daytimeSpeed = 0.25f;
    private float _skyTimeSec;
    private float _lowFpsSec;
    private GfxEnvironment.WeatherPreset _curWeather = GfxEnvironment.ActiveWeather;
    private GfxEnvironment.WeatherPreset _targetWeather = GfxEnvironment.ActiveWeather;
    private float _weatherLerp = 1.0f;
    private bool _grassVisible = true;
    private bool _labelsVisible = true;
    private Label _compassLabel;
    private Label _coordsLabel;
    private MiniMap _miniMap;
    private readonly List<FlightSearch.SearchEntry> _searchIndex = new();
    private PanelContainer _searchPanel;
    private LineEdit _searchInput;
    private ItemList _searchList;
    private List<FlightSearch.SearchEntry> _searchHits = new();   // для адаптивной дистанции теней
    private bool Night => GfxEnvironment.IsLitMode(_curTimePreset);   // Ф5.3 + Ф10.8 (dusk|night)
    private SettingsMenu _settingsMenu;
    private RenderSettings _renderSettings;
    /// <summary>v0.99: доступ рендер-настроек из игрового слоя (экран
    /// настроек главного меню редактирует и применяет этот же объект).</summary>
    public RenderSettings CurrentRenderSettings => _renderSettings;
    private bool _infoWasVisible;
    private static readonly string SceneSaveDir =
        NormSceneDir(SysEnv("GOR_SCENE_SAVE", ""));          // Ф5.2
    private static readonly string SceneLoadDir =
        NormSceneDir(SysEnv("GOR_SCENE_LOAD", ""));          // Ф5.2
    private SceneCounts _sceneCounts; // v0.43.1: счётчики meta.json → HUD при GOR_SCENE_LOAD
    private readonly List<Vector3> _cachedLamps = new();
    private readonly List<Vector3> _cachedChimneys = new(); // v0.36: дым
    private int _cachedLabels;
    private double _westRef, _eastRef, _northRef, _southRef;
    private string _shotDirRef;

    // --- Отладка: выделение OSM-объектов (GOR_PICK=1, режим полёта) ---
    private readonly bool _pick = EnvS("GOR_PICK", GameMode ? "0" : "1") == "1";
    private OsmPicker _picker;
    private OsmInfoPanel _panel;
    private Control _crosshair;
    private MeshInstance3D _selNode;
    private StandardMaterial3D _hlMat;
    private CanvasLayer _hud;
    private bool _prevCaptured;
    private readonly List<OsmPickInfo> _picks = new();
    private readonly List<Vector3[]> _pickSources = new();
    private readonly List<Vector3[]> _pickNormals = new();

    // v0.68: динамическая трава — refs для GrassLayer.FollowTick
    // (см. GrassFollowUpdate); заполняются при построении начального слоя
    private OsmData _osmRef;
    private OsmGeoFrame _frameRef;
    private int _grassBudget;
    private bool _grassRocks = true, _grassUnshaded;

    public override async void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always;
        var sw = Stopwatch.StartNew();
        try
        {
            await RunAsync(sw);
        }
        catch (Exception e)
        {
            GD.PushError("FATAL: " + e);
            Console.WriteLine("FATAL: " + e);
            SetStatus("ОШИБКА: " + e.Message);
            GetTree().Quit(1);
        }
    }

    private async Task RunAsync(Stopwatch sw)
    {
        PrintBanner();

        // Численный самотест геометрии этапа 3 (GOR_SELFTEST=1):
        // триангуляция с дырками, клиппинг, densify. Запускается headless.
        if (EnvS("GOR_SELFTEST", "0") == "1")
        {
            int fails = RunSelfTest();
            GD.Print(fails == 0
                ? "[selftest] ВСЕ ПРОВЕРКИ ПРОЙДЕНЫ"
                : $"[selftest] ПРОВАЛОВ: {fails}");
            GetTree().Quit(fails == 0 ? 0 : 1);
            return;
        }

        // Ф16.2 (v0.71): GOR_MAP_TEST=lat,lon,км — проверка цикла перезапуска
        // сцены из карты: первый проход только выставляет env и перезапускается,
        // второй строит сцену на новом центре и снимает кадры.
        string mapTest = EnvS("GOR_MAP_TEST", "");
        if (mapTest.Length > 0 && mapTest != "done")
        {
            var mt = mapTest.Split(',');
            if (mt.Length == 3 &&
                double.TryParse(mt[0], NumberStyles.Any, CultureInfo.InvariantCulture, out double mLat) &&
                double.TryParse(mt[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double mLon) &&
                double.TryParse(mt[2], NumberStyles.Any, CultureInfo.InvariantCulture, out double mRad))
            {
                MapOverlay.ApplyEnv(mLat, mLon, mRad);
                System.Environment.SetEnvironmentVariable("GOR_MAP_TEST", "done");
                GD.Print($"[map] test: перезапуск сцены на {mLat:F5},{mLon:F5} " +
                    $"радиус {mRad:F0} км → GOR_TERRAIN_RADIUS={System.Environment.GetEnvironmentVariable("GOR_TERRAIN_RADIUS")}");
                GetTree().ReloadCurrentScene();
                return;
            }
        }
        else if (mapTest == "done")
            GD.Print($"[map] test: сцена построена на {_centerLat:F5},{_centerLon:F5} " +
                $"(GOR_TERRAIN_RADIUS={_terrainRadius}) — перезапуск из карты работает");

        string initCacheDir = SysEnv("GOR_CACHE_DIR",
            Path.Combine(ProjectSettings.GlobalizePath("res://"), ".cache", "tiles"));
        _cacheDirRef = initCacheDir;
        _renderSettings = RenderSettings.Load(RenderSettings.DefaultPath(initCacheDir));
        _renderSettings.ApplyToEnv(overwrite: false);
        _satelliteZoom = EnvI("GOR_SATELLITE_ZOOM", 15);
        _noLabels = EnvS("GOR_NO_LABELS", "0") == "1";
        _curTimePreset = GfxEnvironment.ActivePreset;
        _curWeather = GfxEnvironment.ActiveWeather;
        _targetWeather = _curWeather;

        BuildStaticScene();
        await WaitFrames(2);

        // --- Подготовка: токены, кэш, папка скриншотов ---
        string[] tokens = LoadTokens();
        string cacheDir = SysEnv("GOR_CACHE_DIR",
            Path.Combine(ProjectSettings.GlobalizePath("res://"), ".cache", "tiles"));
        string shotDir = SysEnv("GOR_SHOT_DIR", ProjectSettings.GlobalizePath("res://screenshots"));
        Directory.CreateDirectory(shotDir);

        var terrainFetcher = _terrainFetcherRef = new TileFetcher(tokens, Path.Combine(cacheDir, "terrain"), "terrain");
        var satFetcher = _satFetcherRef = new TileFetcher(tokens, Path.Combine(cacheDir, "satellite"), "satellite");
        _cacheDirRef = cacheDir;
        _streamCacheRootRef = SysEnv("GOR_STREAM_CACHE_DIR", "res://.cache/stream_scenes");
        _overpassServersRef = _overpassUrls.Length > 0
            ? _overpassUrls.Split(',', StringSplitOptions.RemoveEmptyEntries)
            : new[]
            {
                "https://overpass-api.de/api/interpreter",
                "https://overpass.osm.ch/api/interpreter",
                "https://overpass.kumi.systems/api/interpreter",
                "https://overpass.private.coffee/api/interpreter",
                "https://overpass.osm.jp/api/interpreter",
            };
        terrainFetcher.Progress += OnProgress;
        satFetcher.Progress += OnProgress;

        // --- 1. Тайлы высот (11.6: при GOR_SCENE_LOAD с терраином в кеш-сцене
        //     весь fetch/склейка/билд пропускаются — экономия сети и RAM) ---
        int cx = LonToTileX(_centerLon, _terrainZoom);
        int cy = LatToTileY(_centerLat, _terrainZoom);
        int tx0 = cx - _terrainRadius, tx1 = cx + _terrainRadius;
        int ty0 = cy - _terrainRadius, ty1 = cy + _terrainRadius;
        int colsT = tx1 - tx0 + 1, rowsT = ty1 - ty0 + 1;

        // --- 3. Гео-границы ландшафта (чистая математика — до fetch) ---
        double west = TileXToLon(tx0, _terrainZoom);
        double east = TileXToLon(tx1 + 1, _terrainZoom);
        double north = TileYToLat(ty0, _terrainZoom);
        double south = TileYToLat(ty1 + 1, _terrainZoom);
        GD.Print($"[3] bbox: N {north:F5}, S {south:F5}, W {west:F5}, E {east:F5}");

        Texture2D terrainTexture;
        bool terrainTriplanar = false;
        Image satStitched = null;           // для дебаг-превью (шаг 7)
        Image satFinal = null;              // 11.6: финальная текстура для кеша
        string terrMode = _terrain == "texture" ? "texture" : "satellite";
        int satSx0 = 0, satSy0 = 0, satTilePx = 0;
        long t0 = sw.ElapsedMilliseconds;
        TerrainData grid = null;
        ArrayMesh mesh = null;
        if (SceneLoadDir.Length > 0 &&
            TryLoadTerrainCache(SceneLoadDir, out mesh, out terrainTexture,
                out grid, out terrMode))
        {
            terrainTriplanar = terrMode == "texture";
            GD.Print($"[1-6] терраин из кеша {SceneLoadDir}: сетка " +
                     $"{grid.W}x{grid.H}, режим {terrMode} — fetch и склейка " +
                     "пропущены (11.6)");
        }
        else
        {
            if (SceneLoadDir.Length > 0)
                GD.Print("[1-6] терраина в кеш-сцене нет (кеш v1?) — " +
                         "fetch как обычно");

            var terrainCoords = new List<(int z, int x, int y)>(colsT * rowsT);
            for (int y = ty0; y <= ty1; y++)
                for (int x = tx0; x <= tx1; x++)
                    terrainCoords.Add((_terrainZoom, x, y));

            SetStatus($"Загрузка terrain-rgb: 0/{terrainCoords.Count}");
            t0 = sw.ElapsedMilliseconds;
            byte[][] terrainTiles = await terrainFetcher.GetTilesAsync(TileFetcher.TerrainUrl, terrainCoords);
            GD.Print($"[1] terrain-тайлы {CountNotNull(terrainTiles)}/{terrainTiles.Length} " +
                     $"за {sw.ElapsedMilliseconds - t0} мс");
            if (CountNotNull(terrainTiles) == 0)
                throw new Exception("Ни один terrain-тайл не загружен — проверьте токены/сеть");

            // --- 2. Сетка высот ---
            t0 = sw.ElapsedMilliseconds;
            grid = TerrainData.BuildGrid(
                terrainTiles, colsT, rowsT, _terrainZoom, _centerLat, _meshResolution, _heightScale);
            GD.Print($"[2] сетка {grid.W}x{grid.H}, шаг {grid.StepX:F1} м, " +
                     $"высоты {grid.MinH:F0}..{grid.MaxH:F0} м ({sw.ElapsedMilliseconds - t0} мс)");

            // --- 4/5. Спутник ИЛИ тайловая трава (GOR_TERRAIN=texture, v0.21) ---
            if (_terrain == "texture")
            {
                // Бесшовная трава вместо спутникового снимка: загрузка
                // спутника пропускается (экономия тайлов и времени старта).
                terrainTexture =
                    GD.Load<Texture2D>("res://materials/terrain/grass.png");
                terrainTriplanar = true;
                GD.Print("[4-5] терраин: тайловая трава (GOR_TERRAIN=texture), " +
                         "спутник пропущен");
            }
            else
            {
                int sx0 = LonToTileX(west, _satelliteZoom);
                int sx1 = LonToTileX(east - EpsDeg, _satelliteZoom);
                int sy0 = LatToTileY(north, _satelliteZoom);
                int sy1 = LatToTileY(south + EpsDeg, _satelliteZoom);
                int colsS = sx1 - sx0 + 1, rowsS = sy1 - sy0 + 1;

                var satCoords = new List<(int z, int x, int y)>(colsS * rowsS);
                for (int y = sy0; y <= sy1; y++)
                    for (int x = sx0; x <= sx1; x++)
                        satCoords.Add((_satelliteZoom, x, y));

                SetStatus($"Загрузка спутника: 0/{satCoords.Count}");
                t0 = sw.ElapsedMilliseconds;
                byte[][] satTiles = await satFetcher.GetTilesAsync(TileFetcher.SatelliteUrl, satCoords);
                int satOk = CountNotNull(satTiles);
                GD.Print($"[4] satellite-тайлы {satOk}/{satTiles.Length} за {sw.ElapsedMilliseconds - t0} мс");
                if (satOk == 0)
                    throw new Exception("Ни один спутниковый тайл не загружен — проверьте токены/сеть");

                // --- 5. Склейка + обрезка точно по bbox + текстура ---
                t0 = sw.ElapsedMilliseconds;
                (Image stitched, int failed, int tilePx) = SatelliteStitcher.Stitch(satTiles, colsS, rowsS);
                GD.Print($"[5] склейка {colsS}x{rowsS} тайлов по {tilePx}px, " +
                         $"пропущено {failed} ({sw.ElapsedMilliseconds - t0} мс)");

                Image cropped = CropToBbox(stitched, sx0, sy0, tilePx, west, east, north, south, _satelliteZoom);
                satStitched = stitched;
                satSx0 = sx0;
                satSy0 = sy0;
                satTilePx = tilePx;
                cropped.Resize(_textureSize, _textureSize, Image.Interpolation.Lanczos);
                if (SceneSaveDir.Length > 0)
                    satFinal = (Image)cropped.Duplicate(); // до mipmaps, для кеша 11.6
                if (_mipmaps)
                    cropped.GenerateMipmaps();
                terrainTexture = ImageTexture.CreateFromImage(cropped);
                GD.Print($"[5] текстура {_textureSize}x{_textureSize} готова");
            }

            // --- 6. Меш и материал ---
            t0 = sw.ElapsedMilliseconds;
            mesh = MeshBuilder.Build(grid);
            GD.Print($"[6] меш: {grid.W * grid.H} вершин, {(grid.W - 1) * (grid.H - 1) * 2} треугольников " +
                     $"({sw.ElapsedMilliseconds - t0} мс) [{EnvS("GOR_BUILDER", "arrays")}]");
            GD.Print($"[chk] {MeshBuilder.CheckArrays(grid)} surface_aabb={mesh.GetAabb().Size}");
        }

        var material = new StandardMaterial3D
        {
            Roughness = 1.0f,
            Metallic = 0.0f,
            AlbedoColor = _noTex ? Colors.Red : Colors.White,
            TextureFilter = _mipmaps
                ? BaseMaterial3D.TextureFilterEnum.LinearWithMipmaps
                : BaseMaterial3D.TextureFilterEnum.Linear,
            ShadingMode = _unshaded
                ? BaseMaterial3D.ShadingModeEnum.Unshaded
                : BaseMaterial3D.ShadingModeEnum.PerPixel,
            CullMode = _cull == "disabled"
                ? BaseMaterial3D.CullModeEnum.Disabled
                : BaseMaterial3D.CullModeEnum.Back,
        };
        if (!_noTex)
            material.AlbedoTexture = terrainTexture;
        if (terrainTriplanar && !_noTex)
        {
            // Тайловая трава: мировые трипланарные координаты, тайл 12.5 м
            // (текстура 1024px ≈ 82 px/м — деталь пучков читается).
            material.Uv1Triplanar = true;
            material.Uv1WorldTriplanar = true;
            material.Uv1Scale = new Vector3(0.08f, 0.08f, 0.08f);
            material.Roughness = 0.98f;
        }

        // Ф12.2: в режиме стриминга одиночного тайла (radius=0) монтируем стартовый
        // регион в съёмный Node3D, чтобы при дальнем перелёте он тоже мог выгружаться.
        Node3D initRegionRoot = null;
        if ((_streamEnabled || EnvS("GOR_STREAM_TEST_MOVE", "").Length > 0) &&
            _terrainRadius == 0 && SceneSaveDir.Length == 0)
        {
            initRegionRoot = new Node3D { Name = $"region_z{_terrainZoom}_{tx0}_{ty0}" };
            AddChild(initRegionRoot);
        }
        Node initParent = (Node)initRegionRoot ?? this;
        var terrainNode = new MeshInstance3D { Name = "terrain", Mesh = mesh, MaterialOverride = material };
        initParent.AddChild(terrainNode);
        GD.Print($"[dbg] surface_count={mesh.GetSurfaceCount()} aabb_pos={mesh.GetAabb().Position} " +
                 $"aabb_size={mesh.GetAabb().Size}");

        // --- 6.5 Ф5.2: быстрая загрузка сцены из кеша (GOR_SCENE_LOAD) ---
        bool sceneLoaded = false;
        long cachedVerts = 0;
        if (SceneLoadDir.Length > 0)
        {
            t0 = sw.ElapsedMilliseconds;
            sceneLoaded = LoadSceneCache(SceneLoadDir, out cachedVerts,
                out _, out _sceneCounts);
            if (sceneLoaded)
                GD.Print($"[7] сцена из кеша {SceneLoadDir}: вершин " +
                    $"{cachedVerts} за {sw.ElapsedMilliseconds - t0} мс " +
                    "(OSM/билд пропущены)");
        }

        // --- 7. OSM-данные: Overpass (несколько инстансов) -> OSM API, дисковый кэш ---
        OsmData osm = null;
        if (!_noOsm && !sceneLoaded)
        {
            t0 = sw.ElapsedMilliseconds;
            var osmBbox = new OsmBBox(south, west, north, east);
            string osmCacheDir = Path.Combine(cacheDir, "osm");
            string[] servers = _overpassUrls.Length > 0
                ? _overpassUrls.Split(',', StringSplitOptions.RemoveEmptyEntries)
                : new[]
                {
                    "https://overpass-api.de/api/interpreter",
                    "https://overpass.osm.ch/api/interpreter",
                    "https://overpass.kumi.systems/api/interpreter",
                    "https://overpass.private.coffee/api/interpreter",
                    "https://overpass.osm.jp/api/interpreter",
                };
            osm = await OsmLoader.LoadAsync(osmBbox, osmCacheDir, _osmSrc, servers, _osmTimeout);
            NotImplementedLog.Reset();

            // Отладка: оставить один объект (GOR_ONE_BUILDING=wayid или r:relid) —
            // изолированный рендер для разбора артефактов.
            string oneB = EnvS("GOR_ONE_BUILDING", "");
            if (oneB.Length > 0 && long.TryParse(oneB.StartsWith("r:") ? oneB[2..] : oneB,
                    out long obId))
            {
                if (oneB.StartsWith("r:"))
                {
                    osm.Relations.RemoveAll(r => r.Id != obId);
                    var memberWays = new HashSet<long>();
                    foreach (var r in osm.Relations)
                        foreach (var m in r.Members)
                            if (m.Type == "way") memberWays.Add(m.Ref);
                    osm.Ways.RemoveAll(w => !memberWays.Contains(w.Id));
                }
                else
                {
                    osm.Ways.RemoveAll(w => w.Id != obId);
                    osm.Relations.Clear();
                }
                osm.Nodes.Clear();
                GD.Print($"[one] объект {oneB}: путей {osm.Ways.Count}, " +
                         $"отношений {osm.Relations.Count}");
            }

            // v0.57.2 (GOR_DEDUP_PARTS=1): дедуп детализированных корпусов —
            // грубый building поверх building:part удаляется до построения
            // мешей (порт логики Unity-рендера пользователя).
            if (EnvD("GOR_DEDUP_PARTS", 1) == 1)
            {
                var (ddWays, ddRels) = OsmMeshBuilder.DeduplicatePartedBuildings(osm);
                GD.Print($"[dedup] корпусов-дублей поверх building:part " +
                         $"убрано: путей {ddWays}, отношений {ddRels}");
            }

            GD.Print($"[7] OSM: {osm.Nodes.Count} узлов, {osm.Ways.Count} путей, " +
                     $"{osm.Relations.Count} отношений, источник {osm.Source}" +
                     $"{(osm.FromCache ? " (из кэша)" : "")} " +
                     $"за {sw.ElapsedMilliseconds - t0} мс");
            GD.Print($"[7] {osm.StatsSummary()}");
        }

        // --- 8. Меши OSM: здания, дороги, вода, ландшафт (этап 3) ---
        OsmMeshBuilder.Result osmMeshes = null;
        OsmGeoFrame frame = default;
        if (osm != null)
        {
            t0 = sw.ElapsedMilliseconds;
            OsmMeshBuilder.CollectPicks = _pick && _fly;
            frame = new OsmGeoFrame
            {
                West = west,
                North = north,
                Scale = Math.Cos(_centerLat * Math.PI / 180.0),
            };
            osmMeshes = OsmMeshBuilder.Build(osm, grid, frame);
            if (osmMeshes.BuildingChunks != null)
                AddChunkNodes(osmMeshes.BuildingChunks, "osm_buildings", initParent);
            else
                AddOsmNode(osmMeshes.Buildings, "osm_buildings", true, initParent);
            if (osmMeshes.RoadChunks != null)
                AddChunkNodes(osmMeshes.RoadChunks, "osm_roads", initParent);
            else
                AddOsmNode(osmMeshes.Roads, "osm_roads", true, initParent);
            if (osmMeshes.BarrierChunks != null)
                AddChunkNodes(osmMeshes.BarrierChunks, "osm_barriers", initParent);
            else if (osmMeshes.Barriers != null)
                AddOsmNode(osmMeshes.Barriers, "osm_barriers", true, initParent);
            // v0.20: textured — вода получает материал sea.tres
            // (roughness 0.12 → отражение неба/солнца в compatibility).
            AddOsmNode(osmMeshes.Water, "osm_water", true, initParent);
            AddOsmNode(osmMeshes.Landuse, "osm_landuse", false, initParent);
            AddPoiLayers(osmMeshes.Poi, initParent);
            LivingCity.Mount(osmMeshes, initParent, Night);
            // notimplemented.txt пишем сразу после билда: свободный полёт
            // (GOR_FLY=1) завершается раньше «хвоста» RunAsync.
            WriteNotImplementedLog();
            GD.Print($"[8] OSM-меши: {osmMeshes.Summary} " +
                     $"за {sw.ElapsedMilliseconds - t0} мс");
            // v0.57.5: сводка по крышам — оформлено/отклонено с причинами.
            // Детали по каждому зданию: GOR_ROOF_LOG=1 (строки [rooflog]).
            if (osmMeshes.RoofShapedCount + osmMeshes.RoofRejectedCount > 0)
            {
                string rr = string.Join(", ", osmMeshes.RoofRejectReasons
                    .OrderByDescending(x => x.Value)
                    .Select(x => $"{x.Key} ×{x.Value}"));
                GD.Print($"[rooflog] итог: оформлено {osmMeshes.RoofShapedCount}, " +
                         $"плоских с формой {osmMeshes.RoofRejectedCount}" +
                         (rr.Length > 0 ? $" — {rr}" : "") +
                         "; детальный журнал: GOR_ROOF_LOG=1");
            }
            if (_fly)
                _searchIndex.AddRange(FlightSearch.BuildIndex(osm, grid, frame, grid.StepX * (grid.W - 1)));
            if (_pick && _fly)
            {
                // Вершинные источники — полные acc-буферы: диапазоны записей
                // пикера индексируют именно их. Нормали — из ТЕХ ЖЕ буферов:
                // текстурированные меши (Buildings/Roads/Barriers) — это
                // подмножество вершин по материалам с другим порядком, их
                // нормали не согласованы с записями (крах IndexOutOfRange
                // при клике по дереву/POI в v0.19.0).
                _pickSources.Add(VertArray(osmMeshes.BuildingsPick));
                _pickSources.Add(VertArray(osmMeshes.RoadsPick));
                _pickSources.Add(VertArray(osmMeshes.Water));
                _pickSources.Add(VertArray(osmMeshes.Landuse));
                _pickSources.Add(VertArray(osmMeshes.BarriersPick));
                _pickNormals.Add(NormalArray(osmMeshes.BuildingsPick));
                _pickNormals.Add(NormalArray(osmMeshes.RoadsPick));
                _pickNormals.Add(NormalArray(osmMeshes.Water));
                _pickNormals.Add(NormalArray(osmMeshes.Landuse));
                _pickNormals.Add(NormalArray(osmMeshes.BarriersPick));
                _picks.AddRange(osmMeshes.Pickables);
                // v0.68: прокси-боксы инстансированных OBJ-пропов
                if (osmMeshes.PickProxyVerts is { Length: > 0 })
                {
                    int proxySrc = _pickSources.Count;
                    foreach (var r in osmMeshes.Pickables)
                        if (r.Src == -1) r.Src = proxySrc;
                    _pickSources.Add(osmMeshes.PickProxyVerts);
                    _pickNormals.Add(osmMeshes.PickProxyNormals);
                }
            }
        }

        // --- 9. Подписи (Label3D): place/peak + 5.5 POI/улицы/адреса ---
        int labelCount = 0;
        if (osm != null && !sceneLoaded && (!_noLabels || SignageBuilder.Enabled))
        {
            t0 = sw.ElapsedMilliseconds;
            List<Vector3> labelVerts = (_pick && _fly && !_noLabels) ? new List<Vector3>() : null;
            try
            {
                var lc = !_noLabels
                    ? BuildOsmLabels(osm, grid, frame, _pick && _fly ? _picks : null, labelVerts, initParent)
                    : (Place: 0, Poi: 0, Street: 0);
                int addrCount = SignageBuilder.Enabled ? BuildAddressLabels(osm, grid, frame, initParent) : 0;
                int signCount = SignageBuilder.Enabled
                    ? SignageBuilder.Build(osm, grid, frame, osmMeshes?.RoadIndex, initParent, Night, osmMeshes?.Transit?.StopRoutes, osmMeshes?.MonumentAnchors)
                    : 0;
                labelCount = lc.Place + lc.Poi + lc.Street + addrCount;
                GD.Print($"[9] подписи: place {lc.Place} + POI {lc.Poi} + " +
                         $"улиц {lc.Street} + адресных {addrCount} + вывесок {signCount} " +
                         $"за {sw.ElapsedMilliseconds - t0} мс");
            }
            catch (Exception ex)
            {
                // Подписи не валидную сцену: логируем и идём дальше.
                GD.PrintErr($"[9] подписи не построены: {ex.GetType().Name}: " +
                            $"{ex.Message} | {ex.StackTrace?.Split('\n')[0]}");
            }
            if (_pick && _fly)
            {
                var lv = labelVerts?.ToArray() ?? Array.Empty<Vector3>();
                _pickSources.Add(lv);
                // Нулевые нормали длиной с вершины: подсветка без grow,
                // но согласованная по длине (пустой массив с ненулевыми
                // вершинами рвал BuildHighlightMesh).
                _pickNormals.Add(new Vector3[lv.Length]);
            }
        }

        // --- 7. Дебаг-превью: нужны только автоматическим прогонам
        // (в texture-режиме спутниковой склейки нет — v0.21) ---
        if (!_fly && satStitched != null)
        {
            SaveHeightmapPreview(grid, Path.Combine(shotDir, "debug_heightmap.png"));
            Image satSave = CropToBbox(satStitched, satSx0, satSy0, satTilePx, west, east, north, south, _satelliteZoom);
            satSave.Resize(_textureSize, _textureSize, Image.Interpolation.Lanczos);
            satSave.SavePng(Path.Combine(shotDir, "debug_satellite_stitched.png"));
        }

        float extent = grid.StepX * (grid.W - 1);
        var center = new Vector3(extent / 2f, 0, extent / 2f);
        center.Y = grid.SampleClamped(center.X, center.Z);

        // v0.57.1: точка спавна камеры = мировые координаты ровно
        // (_centerLat, _centerLon) — точное обращение Web Mercator
        // RegionStreamPlanner.WorldToLatLon (мир (0,0) = СЗ-угол тайла
        // (tx0,ty0), tileMeters как у стримера). Раньше камера вставала
        // в геометрический центр тайловой сетки и уезжала от запрошенной
        // точки до полтайла (~1.4–1.7 км на z13).
        double nMerc = Math.Pow(2.0, _terrainZoom);
        double fxMerc = (_centerLon + 180.0) / 360.0 * nMerc;
        double fyMerc = nMerc * (1.0 -
            Math.Asinh(Math.Tan(_centerLat * Math.PI / 180.0)) / Math.PI) / 2.0;
        float spawnTileMeters = (float)TerrainData.TileWidthMeters(_terrainZoom, _centerLat);
        var focusPoint = new Vector3(
            (float)((fxMerc - tx0) * spawnTileMeters), 0f,
            (float)((fyMerc - ty0) * spawnTileMeters));
        focusPoint.Y = grid.SampleClamped(focusPoint.X, focusPoint.Z);
        var (chkLat, chkLon) = RegionStreamPlanner.WorldToLatLon(
            focusPoint.X, focusPoint.Z, tx0, ty0, _terrainZoom, spawnTileMeters);
        GD.Print($"[spawn] точка {_centerLat:F6},{_centerLon:F6} → мир " +
                 $"({focusPoint.X:F1}, {focusPoint.Z:F1}), обратное: " +
                 $"{chkLat:F6},{chkLon:F6}");

        // Ф5.2: сохранение сцены; Ф5.3: ночные источники света у фонарей.
        if (SceneSaveDir.Length > 0 && osmMeshes != null)
        {
            var terrainMeta = SaveTerrainCache(SceneSaveDir, mesh, satFinal, grid, terrMode);
            SaveSceneCache(SceneSaveDir, osmMeshes, terrainMeta);
        }
        if (Night)
        {
            var lampPos = sceneLoaded
                ? _cachedLamps
                : osmMeshes?.LampHeads ?? new List<Vector3>();
            int nl = AddNightLights(lampPos, center, initParent);
            GD.Print($"[9b] ночной режим: источников света {nl}");
        }

        // v0.36: дым из труб man_made=chimney — CpuParticles3D
        // (симуляция на CPU, работает и на llvmpipe), до 80 эмиттеров
        var chimTops = sceneLoaded
            ? _cachedChimneys
            : osmMeshes?.ChimneyTops ?? new List<Vector3>();
        int smokeN = AddChimneySmoke(chimTops);
        if (smokeN > 0) GD.Print($"[9c] дым труб: эмиттеров {smokeN}");

        // Диагностика: простой красный плоский меш над центром ландшафта
        if (EnvS("GOR_TESTPLANE", "0") == "1")
        {
            var plane = new MeshInstance3D
            {
                Mesh = new PlaneMesh { Size = new Vector2(500, 500) },
                MaterialOverride = new StandardMaterial3D { AlbedoColor = Colors.Red },
                Position = new Vector3(center.X, center.Y + 300f, center.Z),
            };
            AddChild(plane);
            GD.Print($"[dbg] test plane at {plane.Position}");
        }

        // v0.43.1: при загрузке сцены из кеша (GOR_SCENE_LOAD) osmMeshes
        // недоступен — счётчики для HUD берутся из meta.json (SceneCounts).
        int hudB = osmMeshes?.BuildingCount ?? _sceneCounts?.Buildings ?? 0;
        int hudR = osmMeshes?.RoadCount ?? _sceneCounts?.Roads ?? 0;
        int hudW = osmMeshes?.WaterCount ?? _sceneCounts?.Water ?? 0;
        int hudL = osmMeshes?.LanduseCount ?? _sceneCounts?.Landuse ?? 0;
        int hudLabels = osmMeshes != null ? labelCount
            : _sceneCounts?.Labels ?? 0;
        string hudSource = osmMeshes != null
            ? (osm?.FromCache == true ? "кэш" : osm?.Source) ?? ""
            : _sceneCounts != null ? "кэш сцены" : "";
        bool hudOsm = osmMeshes != null || _sceneCounts != null;
        _info.Text =
            $"godot_osm_render · Этап 3 · ландшафт terrain-rgb z{_terrainZoom} ({colsT}x{rowsT}) · спутник z{_satelliteZoom}\n" +
            $"Центр: {_centerLat:F4}N {_centerLon:F4}E · размер {extent / 1000f:F1} км · " +
            $"высоты {grid.MinH:F0}..{grid.MaxH:F0} м" +
            (hudOsm
                ? $"\nOSM: зданий {hudB}, дорог {hudR}, " +
                  $"воды {hudW}, ландшафта {hudL}, " +
                  $"подписей {hudLabels} · источник OSM: {hudSource}"
                : "");
        _info.Visible = true;
        SetStatus($"OSM: {hudB} зд., {hudR} дор., " +
                  $"{hudW} воды, {hudL} ландшафта, " +
                  $"{hudLabels} подписей");

        var fly = (FreeFlyCamera)_camera;
        _gridRef = grid;
        string streamTestMove = EnvS("GOR_STREAM_TEST_MOVE", "");
        if (_streamEnabled || streamTestMove.Length > 0)
        {
            float tileMeters = (float)TerrainData.TileWidthMeters(_terrainZoom, _centerLat);
            _streamer = new RegionStreamer(
                tx0, ty0, _terrainZoom, tileMeters,
                _streamMargin, _streamKeepRadius, _streamMaxTiles, _streamPrefetch,
    /// <summary>Выбор бэкенда стримера: GOR_ASYNC_TILE=0 — sync-путь.
    /// v0.98.1: обе обёрнуты в LoadStreamTileSafe — мир пересобран
    /// (меню → полёт / смена локации), задача старой эпохи не роняет
    /// процесс, а тихо отменяется (см. StreamLifetime).</summary>
    req => LoadStreamTileSafe(
        _asyncTile ? LoadStreamTileAsyncBg(req) : LoadStreamTileSync(req), req),
                _streamHorizon);
            _streamer.RegisterInitialRegion(tx0, tx1, ty0, ty1, grid, initRegionRoot);
        GD.Print($"[stream] стример готов: z{_terrainZoom} старт ({tx0},{ty0})..({tx1},{ty1}), " +
                 $"тайл {tileMeters:F0} м, margin {_streamMargin:F2}, keepRadius {_streamKeepRadius}, maxTiles {_streamMaxTiles}");
        }
        // v0.98.1: reload-стресс (GOR_RELOAD_TEST=<сек>, "1" = 12 с) — CI-репро
        // «меню → полёт»; после reload задачи старого мира тихо отменяются.
        // Однострельный: после первого reload env помечается "done", иначе
        // каждая сессия перезагружается бесконечно (OOM-ловушка).
        string reloadTest = System.Environment.GetEnvironmentVariable("GOR_RELOAD_TEST");
        if (reloadTest is { Length: > 0 } && reloadTest != "0" && reloadTest != "done")
        {
            System.Environment.SetEnvironmentVariable("GOR_RELOAD_TEST", "done");
            _ = ReloadStressAsync(reloadTest == "1" ? 12 : EnvI("GOR_RELOAD_TEST", 12));
        }
        fly.GroundAt = SampleWorldGround;
        if (EnvS("GOR_PED", "0") == "1")
            fly.SetPedestrian(true);

        if (!_fly && streamTestMove.Length > 0 && _streamer != null)
        {
            var mp = streamTestMove.Split(',');
            if (mp.Length == 2 &&
                float.TryParse(mp[0], NumberStyles.Any, CultureInfo.InvariantCulture, out float mx) &&
                float.TryParse(mp[1], NumberStyles.Any, CultureInfo.InvariantCulture, out float mz))
            {
                var testPos = new Vector3(mx, SampleWorldGround(mx, mz) + 180f, mz);
                _camera.Position = testPos;
                _streamer.UpdateCamera(testPos, force: true);
                await _streamer.WaitIdleAsync();
                float gAfter = SampleWorldGround(mx + 600f, mz);
                GD.Print($"[stream] test_move OK: pos=({mx:F0},{mz:F0}) loaded={_streamer.LoadedCount} " +
                         $"streamed={_streamer.TotalStreamedCount} ground(+600E)={gAfter:F1} м");
                _camera.LookAt(new Vector3(mx + 700f, gAfter + 20f, mz), Vector3.Up);
                await WaitFrames(3);
                await CaptureTo(Path.Combine(shotDir, "stream_boundary.png"));
                GetTree().Quit(0);
                return;
            }
        }

        if (_fly)
        {
            // --- Режим свободной камеры: мир построен, автоскриншотов и выхода нет ---
            fly.ScreenshotRequested += OnManualShot;
            _shotDirRef = shotDir;

            // v0.86: игра «Оператор БПЛА» (GOR_GAME=1) — камера переходит под
            // управление GameRoot (FlyEnabled=false), Main продолжает вести
            // небо/погоду/стриминг через _Process (_fly=true обязателен).
            if (GameMode)
            {
                fly.FlyEnabled = false;
                _gridRef = grid;
                _extentRef = extent;
                _westRef = west;
                _eastRef = east;
                _northRef = north;
                _southRef = south;
                _camera.Far = Math.Max(extent * 2.5f, 9000f);
                if (_sunRef != null)
                    _sunRef.DirectionalShadowMaxDistance =
                        Math.Max(2000f, extent * 1.2f);
                _info.Visible = false;
                _hint.Visible = false;
                var gameRoot = new GameRoot(this, (FreeFlyCamera)_camera, path => CaptureTo(path),
                    SampleWorldGround, osm, grid, frame, extent,
                    focusPoint, shotDir, GameLocation.Key);
                AddChild(gameRoot);
                SetStatus("Игра «Оператор БПЛА»");
                GD.Print($"[game] режим игры активен (GOR_GAME=1 по умолчанию): центр {_centerLat:F4},{_centerLon:F4}, " +
                         $" extents {extent / 1000f:F1} км, osm={osm?.Nodes.Count ?? 0} узлов");
                return;
            }

            // v0.57.1: спавн ровно в точке (_centerLat, _centerLon), на высоте
            // глаз (GOR_SPAWN_ALT, по умолчанию 1.7 м над рельефом), лицом к
            // северу; GOR_SPAWN_YAW поворачивает по часовой от севера (°).
            float spawnAlt = (float)EnvD("GOR_SPAWN_ALT", 1.7);
            float spawnYaw = (float)EnvD("GOR_SPAWN_YAW", 0.0);
            Vector3 pos = focusPoint + new Vector3(0f, spawnAlt, 0f);
            float ground = grid.SampleClamped(pos.X, pos.Z);
            if (pos.Y < ground + 1.7f)
                pos.Y = ground + 1.7f;
            _camera.Position = pos;
            double yawRad = spawnYaw * Math.PI / 180.0;
            _camera.LookAt(
                pos + new Vector3(MathF.Sin((float)yawRad), 0f, -MathF.Cos((float)yawRad)),
                Vector3.Up);
            fly.SyncAngles();

            _hint.Text = "";
            _hint.Visible = false;

            _gridRef = grid;
            _extentRef = extent;
            // Far зависит от размера сцены: при 60 км на 2.8 км-сцене
            // точность z-буфера даёт зигзаги z-fighting на кромках
            // фасадов/крыш — сужаем пирамиду видимости.
            _camera.Far = Math.Max(extent * 2.5f, 9000f);
            // Пила теней на кромках фасадов — shadow map растянут на 8 км;
            // сжимаем дистанцию под размер сцены: плотность текселей
            // теней на близких зданиях растёт в несколько раз.
            if (_sunRef != null)
                _sunRef.DirectionalShadowMaxDistance =
                    Math.Max(2000f, extent * 1.2f);
            _westRef = west;
            _eastRef = east;
            _northRef = north;
            _southRef = south;

            SetStatus("Готово — режим свободной камеры");
            GD.Print($"[fly] свободная камера включена: pos={_camera.GlobalPosition} " +
                     $"fwd={-_camera.GlobalBasis.Z}");

            // --- Отладка: пикер OSM-объектов + панель + прицел ---
            if (_pick && _picks.Count > 0)
            {
                _picker = new OsmPicker(_picks, _pickSources);
                _picker.SetNormals(_pickNormals);
                _panel = new OsmInfoPanel();
                _hud.AddChild(_panel);
                _crosshair = new CrosshairOverlay();
                _hud.AddChild(_crosshair);
                GD.Print($"[pick] пикер: {_picks.Count} объектов, источников {_pickSources.Count}, " +
                         $"размеры: {string.Join(",", _pickSources.Select(s => s.Length))}");
                // Согласованность ВСЕХ записей с источниками: диапазоны и
                // нормали. Одна несогласованная запись = крах при клике.
                var bad = _picker.ValidateAll();
                if (bad.Count > 0)
                    GD.PushError($"[pick] НЕСОГЛАСОВАННЫХ записей {bad.Count}/{_picks.Count}: " +
                                 string.Join("; ", bad.Take(5)));
                else
                    GD.Print($"[pick] валидация: {_picks.Count} записей согласованы с источниками");
            }

            // Автопроверка выделения: GOR_PICK_AUTO=lon,lat (скриншот панели).
            string ap = EnvS("GOR_PICK_AUTO", "");
            if (_picker != null && ap.Length > 0)
            {
                string[] parts = ap.Split(',');
                if (parts.Length == 2 &&
                    double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out double alon) &&
                    double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double alat))
                {
                    var (px, pz) = frame.ToWorld(alat, alon);
                    var origin = new Vector3(px, grid.SampleClamped(px, pz) + 900f, pz);
                    OsmPickInfo rec = _picker.Pick(origin, Vector3.Down, grid);
                    if (rec != null)
                        ShowSelection(rec);
                    GD.Print($"[pick] auto {alon},{alat} → " +
                             $"{(rec != null ? $"{rec.OsmType} {rec.Id} ({rec.Category}) «{rec.Name}»" : "мимо")}");
                }
            }

            // Контрольный скриншот для автоматической проверки (GOR_FLY_SHOT_AFTER=N сек).
            int shotAfter = EnvI("GOR_FLY_SHOT_AFTER", 0);
            if (shotAfter > 0)
                _ = FlyShotAfter(shotAfter, Path.Combine(shotDir, "fly_check.png"));
        }
        else
        {
            // Демо-сцена барьеров (GOR_TEST_BARRIERS=1): заборы/стены/
            // изгороди разных типов и материалов.
            if (EnvS("GOR_TEST_BARRIERS", "0") == "1")
            {
                var barMesh = OsmMeshBuilder.BuildDemoBarriers(
                    grid, center.X, center.Z);
                AddOsmNode(barMesh, "demo_barriers", true);
                float gy = grid.SampleClamped(center.X, center.Z);
                var target = new Vector3(center.X, gy + 2f, center.Z);
                var views = new (string n, Vector3 pos)[]
                {
                    ("top", target + new Vector3(0f, 55f, 35f)),
                    ("oblique", target + new Vector3(45f, 14f, 45f)),
                };
                foreach (var (n, pos) in views)
                {
                    _camera.Position = pos;
                    _camera.LookAt(target, Vector3.Up);
                    await WaitFrames(3);
                    await CaptureTo(Path.Combine(shotDir, $"demo_barriers_{n}.png"));
                }
                SetStatus("Демо-барьеры готовы");
                await WaitFrames(2);
                GetTree().Quit(0);
                return;
            }

            // Демо-сцена дорог (GOR_TEST_ROADS=1): разметка/покрытия/тротуары.
            if (EnvS("GOR_TEST_ROADS", "0") == "1")
            {
                var roadsMesh = OsmMeshBuilder.BuildDemoRoads(
                    grid, center.X, center.Z);
                AddOsmNode(roadsMesh, "demo_roads", true);
                float gy = grid.SampleClamped(center.X, center.Z);
                var target = new Vector3(center.X, gy + 2f, center.Z);
                // Дорожка №3 (sidewalk=both, i=2 → z = center −24) и №8
                // (asphalt со штриховой, i=7 → z = center +56); длина 110 м.
                var views = new (string n, Vector3 pos, Vector3 tgt)[]
                {
                    ("top", target + new Vector3(0f, 150f, 25f), target),
                    ("oblique", target + new Vector3(110f, 45f, 130f), target),
                    ("drive_sw", new Vector3(center.X - 70f, gy + 5f,
                        center.Z - 27f), new Vector3(center.X + 55f, gy,
                        center.Z - 24f)),
                    ("drive_dash", new Vector3(center.X - 70f, gy + 5f,
                        center.Z + 53f), new Vector3(center.X + 55f, gy,
                        center.Z + 56f)),
                };
                foreach (var (n, pos, tgt) in views)
                {
                    // «drive_*»: высота по рельефу в точке камеры и цели
                    // (демо-ряд пересекает склон — фиксированная высота уходит
                    // под дорогу).
                    Vector3 p = pos, t = tgt;
                    if (n.StartsWith("drive_"))
                    {
                        p.Y = grid.SampleClamped(p.X, p.Z) + 4.5f;
                        t.Y = grid.SampleClamped(t.X, t.Z) + 0.5f;
                    }
                    _camera.Position = p;
                    _camera.LookAt(t, Vector3.Up);
                    await WaitFrames(3);
                    await CaptureTo(Path.Combine(shotDir, $"demo_roads_{n}.png"));
                }
                SetStatus("Демо-дороги готовы");
                await WaitFrames(2);
                GetTree().Quit(0);
                return;
            }

            // Демо-сцена крыш (GOR_TEST_ROOFS=1): ряд зданий со всеми формами
            // roof:shape и разными цветами/материалами/min_height.
            if (EnvS("GOR_TEST_ROOFS", "0") == "1")
            {
                var demoMesh = OsmMeshBuilder.BuildDemoBuildings(
                    grid, center.X, center.Z);
                AddOsmNode(demoMesh, "demo_roofs", true);
                float gy = grid.SampleClamped(center.X, center.Z);
                var target = new Vector3(center.X, gy + 6f, center.Z);
                var views = new (string n, Vector3 pos)[]
                {
                    ("overview", target + new Vector3(0f, 190f, 260f)),
                    ("oblique", target + new Vector3(120f, 55f, 170f)),
                    ("side", target + new Vector3(-170f, 35f, 60f)),
                    ("top", target + new Vector3(10f, 130f, 55f)),
                    ("close", target + new Vector3(60f, 38f, 100f)),
                };
                foreach (var (n, pos) in views)
                {
                    _camera.Position = pos;
                    _camera.LookAt(target, Vector3.Up);
                    await WaitFrames(3);
                    await CaptureTo(Path.Combine(shotDir, $"demo_roofs_{n}.png"));
                }
                SetStatus("Демо-крыши готовы");
                await WaitFrames(2);
                GetTree().Quit(0);
                return;
            }

            // Изолированный рендер одного объекта: облёт вокруг его AABB
            // (здание или дорога — что осталось после GOR_ONE_BUILDING).
            if (EnvS("GOR_ONE_BUILDING", "").Length > 0 &&
                (osmMeshes?.Buildings != null || osmMeshes?.Roads != null ||
                 osmMeshes?.Barriers != null))
            {
                var srcNode = osmMeshes.Buildings ?? osmMeshes.Roads ??
                    osmMeshes.Barriers;
                var bb = srcNode.GetAabb();
                Vector3 c = bb.GetCenter();
                float r = Math.Max(Math.Max(bb.Size.X, bb.Size.Z), 10f);
                var angles = new (string n, Vector3 dir)[]
                {
                    ("a", new Vector3(1.0f, 0.55f, 1.2f)),
                    ("b", new Vector3(-1.2f, 0.45f, 0.9f)),
                    ("c", new Vector3(0.6f, 0.25f, -1.3f)),
                };
                foreach (var (n, dir) in angles)
                {
                    _camera.Position = c + dir.Normalized() * r * 1.15f;
                    _camera.LookAt(c, Vector3.Up);
                    await WaitFrames(3);
                    await CaptureTo(Path.Combine(shotDir, $"one_bld_{n}.png"));
                }
                GD.Print($"[one] AABB={bb} центр={c}");
                await WaitFrames(2);
                GetTree().Quit(0);
                return;
            }

            var poses = new (string name, Vector3 offset, bool topDown)[]
            {
                ("stage1_pose1_overview", new Vector3(-0.55f * extent, 0.42f * extent, 0.62f * extent), false),
                ("stage1_pose2_oblique",  new Vector3(-0.35f * extent, 0.30f * extent, 0.55f * extent), false),
                ("stage1_pose3_topdown",  new Vector3(0f, 0.85f * extent, 0f), true),
                ("stage2_pose4_close",    new Vector3(-0.10f * extent, 0.09f * extent, 0.14f * extent), false),
            };
            // Низкие виды (GOR_LOW_VIEWS=1): фасады видно крупно — улица,
            // ближний и средний планы вместо орбитальных высот.
            // GOR_LOW_ONLY=1 — ТОЛЬКО низкие (для тяжёлых городов: кадры
            // сохраняются по мере готовности, стандартные не тратят время).
            // Низкие пресеты захардкожены под сцену 3.4 км (1 z13-тайл);
            // для больших полигонов масштабируем пропорционально — обзор
            // остаётся обзором, улица улицей (5.4: 10 км → k≈3).
            float lowK = extent / 3400f;
            if (lowK < 1f) lowK = 1f;
            var lowPoses = new (string name, Vector3 offset, bool topDown)[]
            {
                ("low_close",    new Vector3(-260f, 45f, -330f) * lowK, false),
                ("low_street",   new Vector3(-130f, 32f, -170f) * lowK, false),
                ("low_overview", new Vector3(-1300f * lowK,
                    240f * lowK * 3f, -1700f * lowK), false), // круче обзор
                ("low_mid",      new Vector3(-650f, 130f, -850f) * lowK, false),
            };
            if (EnvS("GOR_LOW_ONLY", "0") == "1")
                poses = lowPoses;
            else if (EnvS("GOR_LOW_VIEWS", "0") == "1")
                poses = poses.Concat(lowPoses).ToArray();

            // GOR_POSE_SHIFT=dx,dz (метры, мир) — сдвиг всех поз камеры:
            // для городов с водой на северо-западе низкие пресеты уходят
            // в залив, сдвиг возвращает их на сушу.
            var poseShift = Vector3.Zero;
            string shiftS = EnvS("GOR_POSE_SHIFT", "");
            if (shiftS.Length > 0)
            {
                var pp = shiftS.Split(',');
                if (pp.Length == 2 && float.TryParse(pp[0],
                        System.Globalization.CultureInfo.InvariantCulture,
                        out float sx) && float.TryParse(pp[1],
                        System.Globalization.CultureInfo.InvariantCulture,
                        out float sz))
                    poseShift = new Vector3(sx, 0, sz);
            }
            // GOR_SHOTS=0 — построить сцену и выйти (для кеша сцены Ф5.2).
            if (EnvS("GOR_SHOTS", "1") != "0")
            {
            // GOR_POSE=x,z,yaw[,height] — произвольная поза камеры (один кадр
            // pose_custom): точная посадка в плотной застройке, где пресеты
            // и сдвиги не управляемы (прибрежные города).
            // v0.25 (Ф9.1): трава-билборды вместо плоского зелёного
            // полигона. Плотность кольцами вокруг поз камер — референсная
            // GOR_POSE в приоритете, затем пресеты. Бюджет GOR_GRASS_BUDGET.
            // ВАЖНО: строится ДО любых кадров (GOR_POSE в том числе),
            // иначе эталонный кадр снимается без травы.
            bool grassLowViews = EnvS("GOR_LOW_VIEWS", "0") == "1";
            if (EnvS("GOR_GRASS", "1") == "1" && osm != null)
            {
                // v0.68: refs для следования травы за камерой
                _osmRef = osm; _frameRef = frame;
                _grassBudget = EnvI("GOR_GRASS_BUDGET", 150000);
                _grassRocks = EnvS("GOR_GRASS_ROCKS", "1") == "1";
                _grassUnshaded = _unshaded;
                t0 = sw.ElapsedMilliseconds;
                var grassCenters = new List<(float x, float z)>();
                string gpS = EnvS("GOR_POSE", "");
                var gp = gpS.Split(',');
                Vector3 gcenter = center + poseShift;
                if (gp.Length >= 2 &&
                    float.TryParse(gp[0], System.Globalization.CultureInfo.InvariantCulture, out float gpx) &&
                    float.TryParse(gp[1], System.Globalization.CultureInfo.InvariantCulture, out float gpz))
                    grassCenters.Add((gpx, gpz));
                else if (!grassLowViews)
                {
                    // v0.36: свободный полёт без GOR_POSE — трава вокруг
                    // центра сцены (раньше список центров оставался пуст
                    // и слой не строился — «трава не растёт»)
                    grassCenters.Add((gcenter.X, gcenter.Z));
                }
                // аэро-пресеты (высота ≥250 м) траву всё равно не видят —
                // не тратим бюджет; при GOR_LOW_VIEWS=1 пресеты становятся
                // уличными и нуждаются.
                if (grassLowViews)
                    foreach (var (_, off, _) in poses)
                        grassCenters.Add((gcenter.X + off.X, gcenter.Z + off.Z));
                GrassLayer.Build(osm, frame, extent, grid, grassCenters, this,
                    EnvI("GOR_GRASS_BUDGET", 150000),
                    EnvS("GOR_GRASS_ROCKS", "1") == "1", _unshaded);
                GD.Print($"[8] трава готова за {sw.ElapsedMilliseconds - t0} мс");
            }

            string poseS = EnvS("GOR_POSE", "");
            if (poseS.Length > 0 && !_fly)
            {
                var pp = poseS.Split(',');
                if (pp.Length >= 3 &&
                    float.TryParse(pp[0], System.Globalization.CultureInfo.InvariantCulture, out float px_) &&
                    float.TryParse(pp[1], System.Globalization.CultureInfo.InvariantCulture, out float pz_) &&
                    float.TryParse(pp[2], System.Globalization.CultureInfo.InvariantCulture, out float pyaw_))
                {
                    float ph = pp.Length >= 4 && float.TryParse(pp[3], System.Globalization.CultureInfo.InvariantCulture, out float phh) ? phh : 18f;
                    // v0.25.1: 5-й параметр — pitch вниз (градусы, минус =
                    // вниз). Эталонный фотореалистичный ракурс снят с
                    // наклоном ~16°, без него кадр «половина неба».
                    float ppitch = pp.Length >= 5 && float.TryParse(pp[4], System.Globalization.CultureInfo.InvariantCulture, out float pit) ? pit : -8f;
                    float gy = grid.SampleClamped(px_, pz_);
                    _camera.Position = new Vector3(px_, gy + ph, pz_);
                    _camera.RotationDegrees = new Vector3(ppitch, pyaw_, 0);
                    await WaitFrames(3);
                    GD.Print($"[cam] pose_custom: pos={_camera.GlobalPosition} yaw={pyaw_} ground={gy:F1}");
                    await CaptureTo(Path.Combine(shotDir, "pose_custom.png"));
                    // эталонный кадр снят; аэро-пресеты траву не показывают,
                    // а софт-растеризатор на 150k инстансов в широком
                    // фрустуме падает — скрываем слой
                    if (!grassLowViews)
                        GrassLayer.SetVisible(false);
                }
            }

            // Ф16.2 (v0.71): GOR_MAP_SHOT=lat,lon[,zoom] — кадр оверлея карты
            string mapShot = EnvS("GOR_MAP_SHOT", "");
            if (mapShot.Length > 0)
            {
                var ms = mapShot.Split(',');
                if (ms.Length >= 2 &&
                    double.TryParse(ms[0], NumberStyles.Any, CultureInfo.InvariantCulture, out double msLat) &&
                    double.TryParse(ms[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double msLon))
                {
                    int msZoom = ms.Length >= 3 && int.TryParse(ms[2], out int mz) ? mz : 8;
                    ToggleMapOverlay();
                    _mapOverlay.FocusOn(msLat, msLon, msZoom);
                    await WaitFrames(150); // фоновой фетч тайлов карты
                    await CaptureTo(Path.Combine(shotDir, "overlay_map.png"));
                    ToggleMapOverlay();
                    GD.Print($"[map] shot: оверлей z{msZoom} на {msLat:F4},{msLon:F4} → overlay_map.png");
                }
            }

            foreach ((string name, Vector3 offset, bool topDown) in poses)
            {
                Vector3 pos = center + offset + poseShift;
                // Не даём камере уйти под землю; низким видам (low_*) —
                // меньший отступ, иначе фасады не разглядеть.
                float ground = grid.SampleClamped(pos.X, pos.Z);
                float floorY = name.StartsWith("low_") ? 12f : 250f;
                if (pos.Y < ground + floorY)
                    pos.Y = ground + floorY;

                if (topDown)
                {
                    _camera.Transform = new Transform3D(
                        Basis.FromEuler(new Vector3(-Mathf.Pi / 2f, 0, 0)), pos);
                }
                else
                {
                    _camera.Position = pos;
                    _camera.LookAt(center, Vector3.Up);
                }

                await WaitFrames(3);
                GD.Print($"[cam] {name}: pos={_camera.GlobalPosition} fwd={-_camera.GlobalBasis.Z} " +
                         $"target={(topDown ? Vector3.Up : center)}");
                await CaptureTo(Path.Combine(shotDir, name + ".png"));
            }
            } // GOR_SHOTS

            WriteNotImplementedLog();
            SetStatus($"Готово. Скриншоты: {shotDir}");
            GD.Print($"=== Этап 2 завершён за {sw.ElapsedMilliseconds} мс ===");
            await WaitFrames(2);
            GetTree().Quit(0);
        }
    }

    // ------------------------------------------------------------------
    // Сцена: небо, солнце, камера, HUD
    // ------------------------------------------------------------------

    private void BuildStaticScene()
    {
        // v0.20: небо/солнце/постобработка вынесены в GfxEnvironment
        // (GOR_GFX=quality|fast, GOR_TIME, GOR_FOG, GOR_SKY, GOR_BLOOM...).
        var (env, sun) = GfxEnvironment.BuildPreset(GfxEnvironment.ActivePreset, _tonemap, _shadows);
        string skyEnv = System.Environment.GetEnvironmentVariable("GOR_SKY");
        _skyMode = string.IsNullOrEmpty(skyEnv)
            ? (System.Environment.GetEnvironmentVariable("GOR_GFX") == "fast"
                ? DynamicSky.SkyMode.Static : DynamicSky.SkyMode.Layered)
            : DynamicSky.ParseSkyMode(skyEnv);
        _daytimeHour = DynamicSky.PresetToHour(_curTimePreset);
        if (DynamicSky.ParseDaytime(System.Environment.GetEnvironmentVariable("GOR_DAYTIME"),
            out float parsedH, out bool autoCycle))
        {
            _daytimeHour = parsedH;
            _daytimeAuto = autoCycle;
        }
        if (float.TryParse(System.Environment.GetEnvironmentVariable("GOR_DAYTIME_SPEED"),
            System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out float spd) && spd >= 0f)
            _daytimeSpeed = spd;
        var stInit = DynamicSky.Evaluate(_daytimeHour, _curWeather, _targetWeather, _weatherLerp);
        if (_skyMode is DynamicSky.SkyMode.Layered or DynamicSky.SkyMode.Volumetric)
            env.Sky = new Sky { SkyMaterial = DynamicSky.CreateSkyMaterial(_skyMode, stInit) };
        if (DynamicSky.ParseDaytime(System.Environment.GetEnvironmentVariable("GOR_DAYTIME"), out _, out _))
            DynamicSky.ApplyToScene(env, sun, _skyMode, stInit, 0f);
        GfxEnvironment.AddClouds(this, Night);   // v0.31 (Ф9.7)
        _worldEnv = new WorldEnvironment { Environment = env };
        AddChild(_worldEnv);
        AddChild(sun);
        _sunRef = sun;
        GfxEnvironment.ApplyViewport(GetTree());

        // Near 0.5: глубина z-буфера — ~12 см на 1 км (было 24+); разметка,
        // приподнятая на 0.12 м, больше не проваливается под полотно.
        _camera = new FreeFlyCamera { FlyEnabled = _fly, Fov = 70f, Near = 0.5f, Far = 30000f, Current = true };
        AddChild(_camera);
        if (GfxEnvironment.ActiveWeather == GfxEnvironment.WeatherPreset.Rain)
        {
            _rainNode = GfxEnvironment.CreateRainEmitter();
            AddChild(_rainNode);
        }

        var hud = _hud = new CanvasLayer();
        _status = MakeLabel(24, new Vector2(16, 12));
        _status.Visible = !GameMode;   // v0.88: в игре статус рендерера не нужен
        _info = MakeLabel(17, new Vector2(16, 828));
        _info.Visible = false;
        _hint = MakeLabel(15, new Vector2(16, 56));
        _hint.Visible = false;
        hud.AddChild(_status);
        hud.AddChild(_info);
        hud.AddChild(_hint);
        if (_fly && !GameMode)   // v0.87: в игре OSM-миникарта выключена (перекрывает игровой HUD)
        {
            _miniMap = new MiniMap(_cacheDirRef, LoadTokens());
            hud.AddChild(_miniMap);
        }
        _compassLabel = MakeLabel(18, new Vector2(0, 178));
        _compassLabel.AnchorLeft = 1f;
        _compassLabel.AnchorRight = 1f;
        _compassLabel.OffsetLeft = -184f;
        _compassLabel.OffsetRight = -16f;
        _compassLabel.OffsetTop = 178f;
        _compassLabel.HorizontalAlignment = HorizontalAlignment.Center;
        _compassLabel.Visible = _fly && !GameMode;
        hud.AddChild(_compassLabel);

        _coordsLabel = MakeLabel(14, new Vector2(0, 202));
        _coordsLabel.AnchorLeft = 1f;
        _coordsLabel.AnchorRight = 1f;
        _coordsLabel.OffsetLeft = -184f;
        _coordsLabel.OffsetRight = -16f;
        _coordsLabel.OffsetTop = 202f;
        _coordsLabel.HorizontalAlignment = HorizontalAlignment.Center;
        _coordsLabel.Visible = _fly && !GameMode;
        hud.AddChild(_coordsLabel);

        if (_fly && !GameMode)   // кнопка настроек — только в режиме рендерера
        {
            var btnSet = new Button
            {
                Text = "Настройки (O)",
                FocusMode = Control.FocusModeEnum.None,
            };
            btnSet.AnchorLeft = 1f;
            btnSet.AnchorRight = 1f;
            btnSet.OffsetLeft = -176f;
            btnSet.OffsetRight = -16f;
            btnSet.OffsetTop = 228f;
            btnSet.OffsetBottom = 256f;
            btnSet.Pressed += ToggleSettingsMenu;
            hud.AddChild(btnSet);
        }
        BuildSearchOverlay(hud);
        AddChild(hud);
    }

    private static Label MakeLabel(int size, Vector2 pos)
    {
        var label = new Label { Position = pos };
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", Colors.White);
        label.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.85f));
        label.AddThemeConstantOverride("outline_size", 8);
        return label;
    }

    private void SetStatus(string text)
    {
        if (_status != null)
            _status.Text = text;
    }

    // ------------------------------------------------------------------
    // Утилиты
    // ------------------------------------------------------------------

    private async Task WaitFrames(int n)
    {
        for (int i = 0; i < n; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    private async Task CaptureTo(string path)
    {
        if (_rainNode != null && _camera != null)
        {
            Vector3 fwd = -_camera.GlobalTransform.Basis.Z;
            _rainNode.GlobalPosition = _camera.GlobalPosition + fwd * 12f + new Vector3(0f, 10f, 0f);
            await WaitFrames(6);
        }
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        Image img = GetViewport().GetTexture().GetImage();
        img.SavePng(path);
        GD.Print($"[shot] {path} {img.GetWidth()}x{img.GetHeight()}");
    }

    private void OnProgress(string kind, int done, int total)
    {
        Callable.From(() => SetStatus($"Загрузка {kind}: {done}/{total}")).CallDeferred();
    }

    // ------------------------------------------------------------------
    // Режим свободной камеры (GOR_FLY=1)
    // ------------------------------------------------------------------

    private void OnManualShot()
    {
        string path = Path.Combine(_shotDirRef, $"manual_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        GD.Print($"[shot] ручной скриншот: {path}");
        _ = CaptureToSafe(path);
    }

    /// <summary>Скриншот без падения процесса при ошибке.</summary>
    private async Task CaptureToSafe(string path)
    {
        try
        {
            await CaptureTo(path);
        }
        catch (Exception e)
        {
            GD.PushError($"[shot] не удалось сохранить {path}: {e.Message}");
        }
    }

    /// <summary>Контрольный скриншот через N секунд — автопроверка HUD режима полёта.</summary>
    private async Task FlyShotAfter(int seconds, string path)
    {
        try
        {
            await ToSignal(GetTree().CreateTimer(seconds), SceneTreeTimer.SignalName.Timeout);
            await CaptureTo(path);
            GD.Print($"[fly] контрольный скриншот: {path}");
        }
        catch (Exception e)
        {
            GD.PushError($"[fly] контрольный скриншот не удался: {e.Message}");
        }
    }

    // ------------------------------------------------------------------
    // Отладка: выделение OSM-объектов (GOR_PICK=1)
    // ------------------------------------------------------------------

    // Ф16.2: клавиша M — карта выбора центра/радиуса (свободная камера)
    public override void _Input(InputEvent e)
    {
        if (e is not InputEventKey k || !k.Pressed || k.Echo) return;
        if (k.Keycode == Key.Escape)
        {
            if (_settingsMenu is { Visible: true })
            {
                CloseSettingsMenu();
                GetViewport().SetInputAsHandled();
                return;
            }
            if (_mapOverlay is { Visible: true })
            {
                ToggleMapOverlay();
                GetViewport().SetInputAsHandled();
                return;
            }
            return; // Esc при закрытых оверлеях не открывает карту — передаём FreeFlyCamera
        }
        if (!_fly) return;
        if (k.Keycode == Key.M && _settingsMenu is not { Visible: true } &&
            _searchPanel is not { Visible: true })
        {
            ToggleMapOverlay();
            GetViewport().SetInputAsHandled();
            return;
        }
        if ((k.Keycode == Key.O || k.Keycode == Key.F10) &&
            _mapOverlay is not { Visible: true } &&
            _searchPanel is not { Visible: true })
        {
            ToggleSettingsMenu();
            GetViewport().SetInputAsHandled();
        }
    }

    public bool MapOpen => _mapOverlay is { Visible: true };

    private void ToggleMapOverlay()
    {
        if (_mapOverlay is { Visible: true })
        {
            _mapOverlay.Visible = false;
            if (_info != null) _info.Visible = _infoWasVisible;
            if (_miniMap != null) _miniMap.Visible = _fly;
            if (_compassLabel != null) _compassLabel.Visible = _fly;
            if (_coordsLabel != null) _coordsLabel.Visible = _fly;
            GetTree().Paused = false;
            if (_fly) Input.MouseMode = Input.MouseModeEnum.Captured;
            return;
        }
        if (_mapOverlay == null)
        {
            double tileM = MapMath.TileWidthMeters(13, _centerLat);
            double km = (_terrainRadius * 2 + 1) * tileM / 2000.0;
            _mapOverlay = new MapOverlay(_cacheDirRef, LoadTokens(),
                _centerLat, _centerLon, Math.Clamp(km, 0.5, 12.0))
            { OnLoad = OnMapLoad };
            AddChild(_mapOverlay);
        }
        _infoWasVisible = _info?.Visible ?? false;
        if (_info != null) _info.Visible = false;
        if (_crosshair != null) _crosshair.Visible = false;
        if (_miniMap != null) _miniMap.Visible = false;
        if (_compassLabel != null) _compassLabel.Visible = false;
        if (_coordsLabel != null) _coordsLabel.Visible = false;
        _mapOverlay.Visible = true;
        if (_fly) GetTree().Paused = true; // в автоматизации (FLY=0) пауза не нужна
        Input.MouseMode = Input.MouseModeEnum.Visible;
        GD.Print("[map] оверлей открыт (M — скрыть)");
    }

    private void ToggleSettingsMenu()
    {
        if (_settingsMenu is { Visible: true })
        {
            CloseSettingsMenu();
            return;
        }
        _renderSettings ??= RenderSettings.Load(RenderSettings.DefaultPath(_cacheDirRef));
        if (_settingsMenu == null)
        {
            _settingsMenu = new SettingsMenu(_renderSettings, OnApplySettings, CloseSettingsMenu);
            _hud?.AddChild(_settingsMenu);
        }
        else
        {
            _settingsMenu.SyncFromSettings();
        }
        _settingsMenu.Visible = true;
        if (_fly) GetTree().Paused = true;
        Input.MouseMode = Input.MouseModeEnum.Visible;
    }

    private void CloseSettingsMenu()
    {
        if (_settingsMenu != null) _settingsMenu.Visible = false;
        GetTree().Paused = false;
        if (_fly) Input.MouseMode = Input.MouseModeEnum.Captured;
    }

    public void OnApplySettings(RenderSettings s, bool reload)
    {
        string path = RenderSettings.DefaultPath(_cacheDirRef);
        s.Save(path);
        s.ApplyToEnv(overwrite: true);

        _grassBudget = s.GrassBudget;
        GrassLayer.SetVisible(s.GrassEnabled);
        _grassVisible = s.GrassEnabled;
        _labelsVisible = s.LabelsEnabled;
        SetLabelsVisible(s.LabelsEnabled);
        SetSignsVisible(s.SignsEnabled);

        if (_sunRef != null) _sunRef.ShadowEnabled = s.ShadowsEnabled;
        _shadows = s.ShadowsEnabled;

        _targetWeather = GfxEnvironment.ParseWeatherPreset(s.Weather);
        _weatherLerp = 0f;
        if (_targetWeather == GfxEnvironment.WeatherPreset.Rain && _rainNode == null)
        {
            _rainNode = GfxEnvironment.CreateRainEmitter();
            AddChild(_rainNode);
        }
        if (_rainNode != null) _rainNode.Emitting = _targetWeather == GfxEnvironment.WeatherPreset.Rain;

        _skyMode = DynamicSky.ParseSkyMode(s.SkyMode);
        if (DynamicSky.ParseDaytime(s.TimeMode == "auto" ? "auto" : "", out _, out bool auto))
        {
            _daytimeAuto = auto;
        }
        else
        {
            _daytimeAuto = false;
            _curTimePreset = GfxEnvironment.ParseTimePreset(s.TimeMode, s.TimeMode == "night");
            _daytimeHour = DynamicSky.PresetToHour(_curTimePreset);
        }
        if (_worldEnv?.Environment != null)
        {
            _worldEnv.Environment.FogEnabled = s.FogEnabled || _targetWeather != GfxEnvironment.WeatherPreset.Clear;
            var st = DynamicSky.Evaluate(_daytimeHour, _curWeather, _targetWeather, 1f);
            if (_skyMode is DynamicSky.SkyMode.Layered or DynamicSky.SkyMode.Volumetric)
                _worldEnv.Environment.Sky = new Sky { SkyMaterial = DynamicSky.CreateSkyMaterial(_skyMode, st) };
            else
                _worldEnv.Environment.Sky = new Sky { SkyMaterial = new ProceduralSkyMaterial() };
            DynamicSky.ApplyToScene(_worldEnv.Environment, _sunRef, _skyMode, st, _skyTimeSec);
        OsmMeshBuilder.SetNightEmission(st.IsNightLights, st.WindowFactor);
        SetNightLightsVisible(st.IsNightLights);
        }

        GD.Print($"[settings] сохранены в {path} (reload={reload})");
        CloseSettingsMenu();
        if (reload)
        {
            GetTree().Paused = false;
            Callable.From(ReloadNow).CallDeferred();
        }
    }

    private bool OnMapLoad(double lat, double lon, double km)
    {
        MapOverlay.ApplyEnv(lat, lon, km);
        GD.Print($"[map] загрузка: центр {lat:F5},{lon:F5} радиус {km:F1} км → " +
            $"GOR_TERRAIN_RADIUS={System.Environment.GetEnvironmentVariable("GOR_TERRAIN_RADIUS")}; перезапуск сцены");
        GetTree().Paused = false;
        Callable.From(ReloadNow).CallDeferred();
        return true;
    }

    private void ReloadNow() => GetTree().ReloadCurrentScene();

    public override void _UnhandledInput(InputEvent e)
    {
        if (!_fly)
            return;
        if (e is InputEventKey k && k.Pressed && !k.Echo)
        {
            if (k.Keycode == Key.F && k.CtrlPressed)
            {
                OpenSearch();
                GetViewport().SetInputAsHandled();
                return;
            }
            if (_searchPanel != null && _searchPanel.Visible)
            {
                if (k.Keycode == Key.Escape)
                {
                    CloseSearch();
                    GetViewport().SetInputAsHandled();
                }
                return;
            }
            if (k.Keycode == Key.T)
            {
                CycleTimePreset();
                return;
            }
            if (k.Keycode == Key.W && k.ShiftPressed)
            {
                CycleWeatherPreset();
                return;
            }
            if (k.Keycode == Key.G)
            {
                _grassVisible = !_grassVisible;
                GrassLayer.SetVisible(_grassVisible);
                GD.Print($"[hotkey] трава: {(_grassVisible ? "вкл" : "выкл")}");
                return;
            }
            if (k.Keycode == Key.L)
            {
                _labelsVisible = !_labelsVisible;
                SetLabelsVisible(_labelsVisible);
                GD.Print($"[hotkey] подписи: {(_labelsVisible ? "вкл" : "выкл")}");
                return;
            }
        }
        if (_picker == null)
            return;
        if (e is InputEventMouseButton mb && mb.Pressed)
        {
            // ЛКМ при захваченной мыши: выделяем то, что в прицеле (центр экрана).
            // _prevCaptured отсекает самый первый клик, которым мышь захватывается.
            if (mb.ButtonIndex == MouseButton.Left &&
                Input.MouseMode == Input.MouseModeEnum.Captured && _prevCaptured)
                SelectAt(GetViewport().GetVisibleRect().Size / 2f);
            else if (mb.ButtonIndex == MouseButton.Right)
                ClearSelection();
        }
    }

    private void SelectAt(Vector2 screenPos)
    {
        Vector3 origin = _camera.ProjectRayOrigin(screenPos);
        Vector3 dir = _camera.ProjectRayNormal(screenPos);
        OsmPickInfo rec = _picker?.Pick(origin, dir, _gridRef);
        OsmPicker hitPicker = _picker;
        Vector3 hitOffset = Vector3.Zero;

        // Ф12.3: если клик не попал в стартовый тайл — проверяем пикеры подгруженных тайлов.
        if (rec == null && _streamer != null)
        {
            foreach (var tile in _streamer.LoadedTiles)
            {
                if (tile.Picker == null || tile.Grid == null) continue;
                var off = new Vector3(tile.OffsetX, 0f, tile.OffsetZ);
                var r = tile.Picker.Pick(origin - off, dir, tile.Grid);
                if (r != null)
                {
                    rec = r;
                    hitPicker = tile.Picker;
                    hitOffset = off;
                    break;
                }
            }
        }
        if (rec == null)
        {
            ClearSelection();
            return;
        }
        ShowSelection(rec, hitPicker, hitOffset);
    }

    private void ShowSelection(OsmPickInfo rec, OsmPicker picker = null, Vector3 offset = default)
    {
        picker ??= _picker;
        if (picker == null) return;
        _hlMat ??= new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(1f, 0.82f, 0.15f, 0.55f),
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            Grow = true,
            GrowAmount = 0.35f,
            RenderPriority = 10,
        };

        ClearSelectionMesh();
        ArrayMesh hl = picker.BuildHighlightMesh(rec);
        if (hl != null)
        {
            _selNode = new MeshInstance3D
            {
                Name = "pick_highlight",
                Mesh = hl,
                Position = offset,
                MaterialOverride = _hlMat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            };
            AddChild(_selNode);
        }
        _panel.ShowRecord(rec);
        GD.Print($"[pick] выделено: {rec.OsmType} {rec.Id} ({rec.Category}) «{rec.Name}»");
    }

    private void ClearSelection()
    {
        ClearSelectionMesh();
        _panel?.Clear();
    }

    private void BuildSearchOverlay(CanvasLayer hud)
    {
        _searchPanel = new PanelContainer
        {
            Visible = false,
            AnchorLeft = 0.5f,
            AnchorRight = 0.5f,
            OffsetLeft = -260f,
            OffsetRight = 260f,
            OffsetTop = 56f,
        };
        var box = new VBoxContainer();
        _searchInput = new LineEdit
        {
            PlaceholderText = "Поиск OSM: название или улица, дом (Enter — перелёт, Esc — закрыть)",
            CustomMinimumSize = new Vector2(500, 34),
        };
        _searchInput.TextChanged += RefreshSearchHits;
        _searchInput.TextSubmitted += _ => JumpToSearchHit(0);
        _searchList = new ItemList
        {
            CustomMinimumSize = new Vector2(500, 220),
        };
        _searchList.ItemActivated += idx => JumpToSearchHit((int)idx);
        box.AddChild(_searchInput);
        box.AddChild(_searchList);
        _searchPanel.AddChild(box);
        hud.AddChild(_searchPanel);
    }

    private void OpenSearch()
    {
        if (_searchPanel == null) return;
        ((FreeFlyCamera)_camera).ReleaseMouse();
        ((FreeFlyCamera)_camera).InputBlocked = true;
        _searchPanel.Visible = true;
        _searchInput.Text = "";
        RefreshSearchHits("");
        _searchInput.GrabFocus();
    }

    private void CloseSearch()
    {
        if (_searchPanel == null) return;
        _searchPanel.Visible = false;
        ((FreeFlyCamera)_camera).InputBlocked = false;
    }

    private void RefreshSearchHits(string q)
    {
        _searchHits = FlightSearch.Query(_searchIndex, q, 10);
        _searchList.Clear();
        foreach (var h in _searchHits)
        {
            string label = string.IsNullOrEmpty(h.Subtitle)
                ? h.Title : $"{h.Title} — {h.Subtitle}";
            _searchList.AddItem(label);
        }
        if (_searchHits.Count > 0) _searchList.Select(0);
    }

    private void JumpToSearchHit(int idx)
    {
        if (_searchHits == null || _searchHits.Count == 0) { CloseSearch(); return; }
        int sel = idx;
        var selected = _searchList.GetSelectedItems();
        if (idx == 0 && selected.Length > 0) sel = selected[0];
        if (sel < 0 || sel >= _searchHits.Count) sel = 0;
        var hit = _searchHits[sel];
        CloseSearch();
        ((FreeFlyCamera)_camera).FlyTo(hit.WorldPos);
        GD.Print($"[search] перелёт к '{hit.Title}' → {hit.WorldPos}");
    }

    private void CycleTimePreset()
    {
        _curTimePreset = _curTimePreset switch
        {
            GfxEnvironment.TimePreset.Day => GfxEnvironment.TimePreset.Dusk,
            GfxEnvironment.TimePreset.Dusk => GfxEnvironment.TimePreset.Night,
            _ => GfxEnvironment.TimePreset.Day,
        };
        _daytimeAuto = false;
        _daytimeHour = DynamicSky.PresetToHour(_curTimePreset);
        var st = DynamicSky.Evaluate(_daytimeHour, _curWeather, _targetWeather, _weatherLerp);
        if (_worldEnv?.Environment != null)
            DynamicSky.ApplyToScene(_worldEnv.Environment, _sunRef, _skyMode, st, _skyTimeSec);
        OsmMeshBuilder.SetNightEmission(st.IsNightLights, st.WindowFactor);
        SetNightLightsVisible(st.IsNightLights);
        GD.Print($"[hotkey] время суток: {_curTimePreset} ({_daytimeHour:F1} ч)");
    }

    private void CycleWeatherPreset()
    {
        if (_weatherLerp >= 1f)
            _curWeather = _targetWeather;
        _targetWeather = _targetWeather switch
        {
            GfxEnvironment.WeatherPreset.Clear => GfxEnvironment.WeatherPreset.Overcast,
            GfxEnvironment.WeatherPreset.Overcast => GfxEnvironment.WeatherPreset.Rain,
            GfxEnvironment.WeatherPreset.Rain => GfxEnvironment.WeatherPreset.Fog,
            _ => GfxEnvironment.WeatherPreset.Clear,
        };
        _weatherLerp = 0f;
        if (_targetWeather == GfxEnvironment.WeatherPreset.Rain && _rainNode == null)
        {
            _rainNode = GfxEnvironment.CreateRainEmitter();
            AddChild(_rainNode);
        }
        if (_rainNode != null)
            _rainNode.Emitting = _targetWeather == GfxEnvironment.WeatherPreset.Rain;
        GD.Print($"[hotkey] погода (Shift+W): {_curWeather} → {_targetWeather}");
    }

    private void SetNightLightsVisible(bool on)
    {
        if (GetNodeOrNull<Node3D>("osm_night_lights") is { } rootNl)
            rootNl.Visible = on;
        foreach (Node ch in GetChildren())
            if (ch is Node3D n && n.Name.ToString().StartsWith("region_") &&
                n.GetNodeOrNull<Node3D>("osm_night_lights") is { } rnl)
                rnl.Visible = on;
    }

    private void SetSignsVisible(bool on)
    {
        if (GetNodeOrNull<Node3D>("osm_signs") is { } rootS)
            rootS.Visible = on;
        foreach (Node ch in GetChildren())
            if (ch is Node3D n && n.Name.ToString().StartsWith("region_") &&
                n.GetNodeOrNull<Node3D>("osm_signs") is { } rs)
                rs.Visible = on;
    }

    private void SetLabelsVisible(bool on)
    {
        if (GetNodeOrNull<Node3D>("osm_labels") is { } rootL)
            rootL.Visible = on;
        foreach (Node ch in GetChildren())
            if (ch is Node3D n && n.Name.ToString().StartsWith("region_") &&
                n.GetNodeOrNull<Node3D>("osm_labels") is { } rl)
                rl.Visible = on;
    }

    private void ClearSelectionMesh()
    {
        if (_selNode != null)
        {
            _selNode.QueueFree();
            _selNode = null;
        }
    }

    /// <summary>Живой HUD полёта: скорость, высота над рельефом, гео-координаты камеры.</summary>
    private int _dbgTick;   // v0.93-диагностика: счётчик вызовов _Process

    public override void _Process(double delta)
    {
        // v0.93: диагностика зависаний CI — каждые 300 тиков, только в CI-прогонах
        _dbgTick++;
        if (_dbgTick % 300 == 0 &&
            System.Environment.GetEnvironmentVariable("GOR_GAME_AUTO") != null)
            GD.Print($"[dbg-proc] Main._Process тик {_dbgTick}");
        if (!_fly || _gridRef == null || _camera == null || GetTree().Paused)
            return;

        bool captured = Input.MouseMode == Input.MouseModeEnum.Captured;
        if (_crosshair != null)
            _crosshair.Visible = captured;
        _prevCaptured = captured;

        Vector3 p = _camera.GlobalPosition;
        // v0.68: трава следует за камерой (слой больше не привязан к спавну)
        GrassFollowUpdate();
        if (_compassLabel != null)
            _compassLabel.Text = FlightSearch.FormatCompass(-_camera.GlobalTransform.Basis.Z);
        float dt = (float)delta;
        _skyTimeSec += dt;
        bool skyDirty = false;
        if (_daytimeAuto)
        {
            _daytimeHour = (_daytimeHour + dt * _daytimeSpeed) % 24f;
            skyDirty = true;
        }
        if (_weatherLerp < 1f)
        {
            _weatherLerp = MathF.Min(1f, _weatherLerp + dt / 6.0f);
            if (_weatherLerp >= 1f) _curWeather = _targetWeather;
            skyDirty = true;
        }
        if (_skyMode == DynamicSky.SkyMode.Volumetric)
        {
            double fps = Engine.GetFramesPerSecond();
            if (fps > 0.1 && fps < 22.0)
            {
                _lowFpsSec += dt;
                if (_lowFpsSec >= 2.0f)
                {
                    _skyMode = DynamicSky.SkyMode.Layered;
                    _lowFpsSec = 0f;
                    skyDirty = true;
                    GD.Print("[sky] авто-понижение volumetric -> layered (FPS < 22)");
                }
            }
            else _lowFpsSec = 0f;
        }
        if (skyDirty && _worldEnv?.Environment != null)
        {
            var st = DynamicSky.Evaluate(_daytimeHour, _curWeather, _targetWeather, _weatherLerp);
            DynamicSky.ApplyToScene(_worldEnv.Environment, _sunRef, _skyMode, st, _skyTimeSec);
        OsmMeshBuilder.SetNightEmission(st.IsNightLights, st.WindowFactor);
        SetNightLightsVisible(st.IsNightLights);
        }
        else if (_worldEnv?.Environment?.Sky?.SkyMaterial is ShaderMaterial smSky)
        {
            smSky.SetShaderParameter("time_sec", _skyTimeSec);
        }
        if (_rainNode != null)
            _rainNode.GlobalPosition = p + new Vector3(0f, 12f, 0f);
        _streamer?.UpdateCamera(p);
        double lat, lon;
        if (_streamer != null)
            (lat, lon) = RegionStreamPlanner.WorldToLatLon(
                p.X, p.Z, _streamer.OriginTx, _streamer.OriginTy,
                _streamer.Zoom, _streamer.TileMeters);
        else
        {
            lon = _westRef + p.X / _extentRef * (_eastRef - _westRef);
            lat = _northRef - p.Z / _extentRef * (_northRef - _southRef);
        }
        float alt = p.Y - SampleWorldGround(p.X, p.Z);
        string modeTag = ((FreeFlyCamera)_camera).IsPedestrian ? "пешеход · " : "";
        string streamTag = "";
        if (_streamer != null)
        {
            streamTag = _streamer.InFlightTile is TileKey inf
                ? $" · подгрузка ({inf.X},{inf.Y}) [{_streamer.LoadedCount}]"
                : $" · тайлов: {_streamer.LoadedCount}";
        }
        double fpsNow = Engine.GetFramesPerSecond();
        string coordStr = $"{Math.Abs(lat):F4}°{(lat >= 0 ? "N" : "S")} {Math.Abs(lon):F4}°{(lon >= 0 ? "E" : "W")}";
        if (_coordsLabel != null) _coordsLabel.Text = coordStr;
        if (_miniMap != null) _miniMap.UpdatePose(lat, lon, -_camera.GlobalTransform.Basis.Z);
        SetStatus($"{fpsNow:F0} FPS · {modeTag}скорость {((FreeFlyCamera)_camera).Speed:F0} м/с · " +
                  $"высота {alt:F0} м{streamTag}");
    }

    /// <summary>v0.68: перестройка слоя травы под камерой (фикс «трава
    /// не рисуется»: слой строился один раз у точки спавна). В стриминге —
    /// по OSM-данным тайла под камерой, иначе — по данным стартового
    /// региона. Выборка идёт в фоновом потоке; подмена нод — на главном.</summary>
    private void GrassFollowUpdate()
    {
        if (_osmRef == null || _camera == null) return;
        var cp = _camera.GlobalPosition;
        if (_streamer != null)
        {
            foreach (var t in _streamer.LoadedTiles)
            {
                if (t.Osm == null || t.Frame == null ||
                    t.TerrainOnly || t.Grid == null) continue;
                float lx = cp.X - t.OffsetX, lz = cp.Z - t.OffsetZ;
                float tex = t.Grid.StepX * (t.Grid.W - 1);
                if (lx < 0f || lz < 0f || lx > tex || lz > tex) continue;
                float tAlt = cp.Y - t.Grid.SampleClamped(lx, lz);
                GrassLayer.FollowTick(t.Root, lx, lz, tAlt, t.Osm,
                    t.Frame.Value, t.Grid, _grassBudget, _grassRocks,
                    _grassUnshaded);
                return;
            }
            return;
        }
        float alt = cp.Y - _gridRef.SampleClamped(cp.X, cp.Z);
        GrassLayer.FollowTick(this, cp.X, cp.Z, alt, _osmRef, _frameRef,
            _gridRef, _grassBudget, _grassRocks, _grassUnshaded);
    }

    /// <summary>Массивы вершин/нормалей поверхности — источники пикера.</summary>
    private static Vector3[] VertArray(ArrayMesh m)
    {
        if (m == null || m.GetSurfaceCount() == 0) return Array.Empty<Vector3>();
        return m.SurfaceGetArrays(0)[(int)Mesh.ArrayType.Vertex].As<Vector3[]>()
               ?? Array.Empty<Vector3>();
    }

    private static Vector3[] NormalArray(ArrayMesh m)
    {
        if (m == null || m.GetSurfaceCount() == 0) return Array.Empty<Vector3>();
        return m.SurfaceGetArrays(0)[(int)Mesh.ArrayType.Normal].As<Vector3[]>()
               ?? Array.Empty<Vector3>();
    }

    /// <summary>Этап 3/5.5: подписи Label3D — place/peak, названия POI и улиц.</summary>
    private (int Place, int Poi, int Street) BuildOsmLabels(OsmData osm,
        TerrainData grid, OsmGeoFrame frame, List<OsmPickInfo> picks,
        List<Vector3> labelVerts, Node host = null)
    {
        var cands = new List<(int Prio, string Text, double Lat, double Lon, float Px,
            long OsmId, string OsmName)>();
        foreach (OsmNode n in osm.Nodes)
        {
            if (n.Tags is not { Count: > 0 } t ||
                !t.TryGetValue("name", out string name) ||
                string.IsNullOrWhiteSpace(name))
                continue;
            if (t.TryGetValue("place", out string place))
            {
                if (place == "city") cands.Add((0, name, n.Lat, n.Lon, 0.70f, n.Id, name));
                else if (place == "town") cands.Add((1, name, n.Lat, n.Lon, 0.55f, n.Id, name));
                else if (place == "village") cands.Add((2, name, n.Lat, n.Lon, 0.42f, n.Id, name));
                // Ф14.4: знаковые площади (Красная пл., Манежная, пл. Тукая, Октябрьская)
                else if (place == "square") cands.Add((2, name, n.Lat, n.Lon, 0.48f, n.Id, name));
                // v0.60 (заявка №8): районы/кварталы/микрорайоны — подпись
                // мельче вершины, приоритет между деревней и пиком
                else if (place is "suburb" or "quarter" or "neighbourhood" or "island")
                    cands.Add((3, name, n.Lat, n.Lon, 0.30f, n.Id, name));
                else if (place == "sea")
                    cands.Add((1, name, n.Lat, n.Lon, 0.52f, n.Id, name));
            }
            else if (t.TryGetValue("natural", out string nat) && nat == "peak")
            {
                float ele = ParseEle(t.GetValueOrDefault("ele"));
                string text = ele > 0 ? $"{name} · {ele:F0} м" : name;
                cands.Add((4, text, n.Lat, n.Lon, 0.34f, n.Id, name));
            }
            // v0.60 (заявка №8): названия ж/д станций и ТС-станций
            else if (t.TryGetValue("railway", out string rwL) &&
                     rwL is "station" or "halt")
                cands.Add((5, name, n.Lat, n.Lon, 0.30f, n.Id, name));
            else if (t.TryGetValue("public_transport", out string ptL) &&
                     ptL is "station" or "platform")
                cands.Add((6, name, n.Lat, n.Lon, 0.28f, n.Id, name));
        }

        cands.Sort((a, b) => a.Prio.CompareTo(b.Prio));
        if (cands.Count > 60) cands.RemoveRange(60, cands.Count - 60);

        // --- 5.5: названия POI (узлы и площадки с name) ---
        var poi = new List<(int Prio, string Text, double Lat, double Lon)>();
        foreach (OsmNode n in osm.Nodes)
        {
            if (n.Tags is not { Count: > 1 } t ||
                !t.TryGetValue("name", out string name) ||
                string.IsNullOrWhiteSpace(name))
                continue;
            int prio = -1;
            if (t.ContainsKey("tourism")) prio = 4;
            else if (t.ContainsKey("historic")) prio = 5;
            else if (t.TryGetValue("leisure", out string l) &&
                     l is "beach_resort" or "fitness_centre" or "sports_centre" or
                          "water_park" or "stadium" or "marina" or "swimming_pool")
                prio = 6;
            else if (t.TryGetValue("amenity", out string a) &&
                     a is "cafe" or "restaurant" or "fast_food" or "bar" or "pub" or
                          "bank" or "ferry_terminal" or "bus_station" or "marketplace" or
                          "pharmacy" or "hospital" or "clinic" or "place_of_worship" or
                          "police" or "fire_station" or "library" or "theatre" or
                          "cinema" or "nightclub" or "boat_rental" or "doctors")
                prio = 7;
            else if (t.ContainsKey("shop") || t.ContainsKey("office") ||
                     t.ContainsKey("healthcare")) prio = 8;
            if (prio < 0) continue;
            poi.Add((prio, name, n.Lat, n.Lon));
        }
        foreach (OsmWay w in osm.Ways)
        {
            if (w.Tags is not { Count: > 1 } t ||
                !t.TryGetValue("name", out string name) ||
                string.IsNullOrWhiteSpace(name) || w.Geometry is not { Length: > 1 } g)
                continue;
            int prio = t.ContainsKey("leisure") || t.ContainsKey("tourism") ? 6 :
                       t.ContainsKey("amenity") ? 7 : -1;
            if (prio < 0) continue;
            var mid = g[g.Length / 2];
            poi.Add((prio, name, mid[0], mid[1]));
        }
        int maxPoiLabels = EnvI("GOR_MAX_POI_LABELS", 300);
        poi.Sort((a, b) => a.Prio.CompareTo(b.Prio));
        if (poi.Count > maxPoiLabels) poi.RemoveRange(maxPoiLabels, poi.Count - maxPoiLabels);

        // --- 5.5: названия улиц (по классам, дедуп по имени) ---
        var street = new List<(int Prio, string Text, double Lat, double Lon)>();
        var streetSeen = new HashSet<string>();
        foreach (OsmWay w in osm.Ways)
        {
            if (w.Tags is not { Count: > 1 } t ||
                !t.TryGetValue("highway", out string hw) ||
                !t.TryGetValue("name", out string name) ||
                string.IsNullOrWhiteSpace(name) || w.Geometry is not { Length: > 1 } g)
                continue;
            int prio = hw switch
            {
                "primary" or "secondary" => 9,
                "tertiary" => 10,
                "residential" or "unclassified" or "living_street" or "pedestrian" => 11,
                _ => -1,
            };
            if (prio < 0 || !streetSeen.Add(name)) continue;
            var mid = g[g.Length / 2];
            street.Add((prio, name, mid[0], mid[1]));
        }
        int maxStreetLabels = EnvI("GOR_MAX_STREET_LABELS", 80);
        street.Sort((a, b) => a.Prio.CompareTo(b.Prio));
        if (street.Count > maxStreetLabels) street.RemoveRange(maxStreetLabels, street.Count - maxStreetLabels);

        // --- Ф10.6 (v0.50): inscription Label3D на мемориалах и стелах ---
        var insc = new List<(string Text, double Lat, double Lon)>();
        foreach (OsmNode n in osm.Nodes)
        {
            if (n.Tags == null || !n.Tags.TryGetValue("inscription", out string ins) ||
                string.IsNullOrWhiteSpace(ins))
                continue;
            if (!n.Tags.ContainsKey("historic") && !n.Tags.ContainsKey("memorial") &&
                n.Tags.GetValueOrDefault("tourism") != "artwork")
                continue;
            string txt = ins.Trim().Replace("\n", " ");
            if (txt.Length > 42) txt = txt[..41] + "…";
            insc.Add((txt, n.Lat, n.Lon));
            if (insc.Count >= 40) break;
        }

        var parent = new Node3D { Name = "osm_labels" };
        (host ?? this).AddChild(parent);
        foreach (var insItem in insc)
        {
            var (ix, iz) = frame.ToWorld(insItem.Lat, insItem.Lon);
            float iy = grid.SampleClamped(ix, iz) + 4.2f;
            parent.AddChild(new Label3D
            {
                Text = insItem.Text,
                Position = new Vector3(ix, iy, iz),
                PixelSize = 0.015f,
                FontSize = 36,
                OutlineSize = 8,
                Modulate = new Color(1.0f, 0.96f, 0.82f),
                OutlineModulate = new Color(0, 0, 0, 0.9f),
                Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            });
        }
        foreach (var c in cands)
        {
            var (x, z) = frame.ToWorld(c.Lat, c.Lon);
            float y = grid.SampleClamped(x, z) + (c.Prio <= 2 ? 30f : 15f);
            var lb = new Label3D
            {
                Text = c.Text,
                Position = new Vector3(x, y, z),
                PixelSize = c.Px,
                FontSize = 48,
                OutlineSize = 12,
                Modulate = Colors.White,
                OutlineModulate = new Color(0, 0, 0, 0.9f),
                Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            };
            parent.AddChild(lb);

            // Квады для отладочного выделения: горизонтальный над землёй
            // (клик сверху) и вертикальный у самой подписи (клик сбоку).
            if (picks != null)
            {
                float qw = c.Prio <= 2 ? 55f : 35f;
                float qh = c.Prio <= 2 ? 40f : 26f;
                float groundY = grid.SampleClamped(x, z);
                AddPickQuad(labelVerts, x, groundY + 2f, z, qw, qh, horizontal: true);
                AddPickQuad(labelVerts, x, y + qh * 0.35f, z, qw, qh, horizontal: false);
                picks.Add(new OsmPickInfo
                {
                    Src = 5,
                    Start = labelVerts.Count - 12, // 2 квада × 2 треугольника × 3 вершины
                    Count = 12,
                    OsmType = "node",
                    Id = c.OsmId,
                    Category = "label",
                    Tags = null,
                    Name = c.OsmName,
                });
            }
        }
        foreach (var p in poi)
        {
            var (x, z) = frame.ToWorld(p.Lat, p.Lon);
            float y = grid.SampleClamped(x, z) + 4f;
            var lb = new Label3D
            {
                Text = p.Text,
                Position = new Vector3(x, y, z),
                PixelSize = 0.05f,
                FontSize = 48,
                OutlineSize = 10,
                Modulate = new Color(1f, 0.93f, 0.55f),
                OutlineModulate = new Color(0, 0, 0, 0.9f),
                Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            };
            lb.Set("visibility_range_end", 600f);
            parent.AddChild(lb);
        }
        foreach (var s in street)
        {
            var (x, z) = frame.ToWorld(s.Lat, s.Lon);
            float y = grid.SampleClamped(x, z) + 2.5f;
            var lb = new Label3D
            {
                Text = s.Text,
                Position = new Vector3(x, y, z),
                PixelSize = 0.045f,
                FontSize = 48,
                OutlineSize = 10,
                Modulate = new Color(0.72f, 0.88f, 1f),
                OutlineModulate = new Color(0, 0, 0, 0.9f),
                Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            };
            lb.Set("visibility_range_end", 1200f);
            parent.AddChild(lb);
        }
        return (cands.Count, poi.Count, street.Count);
    }

    /// <summary>
    /// 5.5: адресные таблички на фасадах зданий (addr:housenumber).
    /// Позиция: узел entrance на контуре (точный фасад) либо середина
    /// длиннейшей кромки; ориентация — наружу от центроида.
    /// </summary>
    private int BuildAddressLabels(OsmData osm, TerrainData grid, OsmGeoFrame frame, Node host = null)
    {
        var addrWays = new List<OsmWay>();
        var entranceOf = new Dictionary<long, OsmNode>();
        var nodeWay = new Dictionary<long, OsmWay>();
        foreach (OsmWay w in osm.Ways)
        {
            if (w.Tags is not { Count: > 1 } t || !t.ContainsKey("building") ||
                !t.TryGetValue("addr:housenumber", out string hn) ||
                string.IsNullOrWhiteSpace(hn) || w.Geometry is not { Length: > 2 } g)
                continue;
            addrWays.Add(w);
            if (w.NodeIds != null)
            {
                for (int i = 0; i < w.NodeIds.Length; i++)
                    nodeWay[w.NodeIds[i]] = w;
            }
        }
        foreach (OsmNode n in osm.Nodes)
        {
            if (n.Tags is { Count: > 0 } t && t.ContainsKey("entrance") &&
                nodeWay.TryGetValue(n.Id, out OsmWay w))
                entranceOf.TryAdd(w.Id, n);
        }

        // Сортируем по удалению от центра сцены, чтобы при лимите приоритет был у ближних домов
        float midExtent = grid.StepX * (grid.W - 1) * 0.5f;
        addrWays.Sort((a, b) =>
        {
            var ca = CentroidXZ(a.Geometry, frame);
            var cb = CentroidXZ(b.Geometry, frame);
            float da = (ca.Item1 - midExtent) * (ca.Item1 - midExtent) + (ca.Item2 - midExtent) * (ca.Item2 - midExtent);
            float db = (cb.Item1 - midExtent) * (cb.Item1 - midExtent) + (cb.Item2 - midExtent) * (cb.Item2 - midExtent);
            return da.CompareTo(db);
        });

        int placed = 0;
        if (!SignageBuilder.Enabled) return 0;
        Node owner = host ?? this;
        var parent = owner.GetNodeOrNull<Node3D>("osm_signs");
        if (parent == null)
        {
            parent = new Node3D { Name = "osm_signs" };
            owner.AddChild(parent);
        }
        var addrPlates = new List<(Vector3 Pos, float YawRad, float Width, float Height)>();
        int maxAddrLabels = EnvI("GOR_MAX_ADDR_LABELS", 4000);
        foreach (OsmWay w in addrWays)
        {
            if (placed >= maxAddrLabels) break;
            var g = w.Geometry;
            w.Tags.TryGetValue("addr:housenumber", out string hn);
            double[] pos = null;
            float yaw = 0f;
            float edgeLen = 0f;

            if (entranceOf.TryGetValue(w.Id, out OsmNode en) && w.NodeIds != null)
            {
                int idx = Array.IndexOf(w.NodeIds, en.Id);
                if (idx >= 0 && idx < g.Length)
                {
                    int prev = idx == 0 ? g.Length - 2 : idx - 1;
                    if (prev >= 0 && prev < g.Length)
                    {
                        var p0 = g[prev];
                        var p1 = g[idx];
                        var a = frame.ToWorld(p0[0], p0[1]);
                        var b = frame.ToWorld(p1[0], p1[1]);
                        edgeLen = MathF.Sqrt((b.Item1 - a.Item1) * (b.Item1 - a.Item1) + (b.Item2 - a.Item2) * (b.Item2 - a.Item2));
                        if (edgeLen >= 2.5f)
                        {
                            pos = new[] { p1[0], p1[1] };
                            (yaw, _) = EdgeYaw(p0, p1, g, frame);
                        }
                    }
                }
            }
            if (pos == null)
            {
                // Длиннейшая кромка полигона
                int bi = 0;
                float best = 0f;
                for (int i = 0; i < g.Length - 1; i++)
                {
                    var a = frame.ToWorld(g[i][0], g[i][1]);
                    var b = frame.ToWorld(g[i + 1][0], g[i + 1][1]);
                    float dd = (b.Item1 - a.Item1) * (b.Item1 - a.Item1) +
                               (b.Item2 - a.Item2) * (b.Item2 - a.Item2);
                    if (dd > best) { best = dd; bi = i; }
                }
                var p0 = g[bi];
                var p1 = g[bi + 1];
                edgeLen = MathF.Sqrt(best);
                pos = new[] { (p0[0] + p1[0]) / 2, (p0[1] + p1[1]) / 2 };
                (yaw, _) = EdgeYaw(p0, p1, g, frame);
            }
            if (edgeLen < 1.2f) continue;

            string street = w.Tags.GetValueOrDefault("addr:street", "");
            string addrText = string.IsNullOrWhiteSpace(street) ? hn : $"{hn}, {street}";
            if (addrText.Length > 36) addrText = addrText[..35] + "…";
            float wantW = Math.Clamp(0.95f + addrText.Length * 0.165f, 1.4f, 5.2f);
            float plateW = MathF.Min(wantW, MathF.Max(1.1f, edgeLen * 0.88f));
            float plateH = 0.44f;
            // Уменьшенный шрифт (0.0070), гарантированно помещается с отступами внутри синей таблички
            float maxPixByW = (plateW * 0.86f) / MathF.Max(addrText.Length * 21.5f, 1f);
            float pixSize = MathF.Min(0.0070f, maxPixByW);

            var (x, z) = frame.ToWorld(pos[0], pos[1]);
            // Высота 2.95 м — строго выше двери (<=2.60 м) и окон 1-го этажа (<=2.50 м), по центру над входом
            float y = grid.SampleClamped(x, z) + 2.95f;
            var fwdA = new Vector3(MathF.Sin(yaw), 0f, MathF.Cos(yaw));
            Vector3 platePos = new Vector3(x, y, z) + fwdA * 0.08f;

            var lb = new Label3D
            {
                Text = addrText,
                Position = platePos + fwdA * 0.038f,
                RotationDegrees = new Vector3(0, yaw * 180f / MathF.PI, 0),
                PixelSize = pixSize,
                FontSize = 36,
                OutlineSize = 0,
                Modulate = Colors.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Billboard = BaseMaterial3D.BillboardModeEnum.Disabled,
                DoubleSided = true,
            };
            lb.Set("visibility_range_end", 240f);
            parent.AddChild(lb);
            addrPlates.Add((platePos, yaw, plateW, plateH));
            placed++;
        }
        SignageBuilder.MountAddressPlates(addrPlates, parent, Night);
        return placed;
    }

    /// <summary>Yaw кромки с нормалью наружу (от центроида контура).</summary>
    private (float Yaw, Vector2 Mid) EdgeYaw(
        double[] p0, double[] p1, double[][] g, OsmGeoFrame frame)
    {
        var a = frame.ToWorld(p0[0], p0[1]);
        var b = frame.ToWorld(p1[0], p1[1]);
        float dx = b.Item1 - a.Item1, dz = b.Item2 - a.Item2;
        float nx = -dz, nz = dx;
        float len = MathF.Sqrt(nx * nx + nz * nz);
        if (len > 0.001f) { nx /= len; nz /= len; }
        var (cx, cz) = CentroidXZ(g, frame);
        float mx = (a.Item1 + b.Item1) / 2 - cx;
        float mz = (a.Item2 + b.Item2) / 2 - cz;
        if (nx * mx + nz * mz < 0) { nx = -nx; nz = -nz; }
        return (MathF.Atan2(nx, nz), new Vector2((a.Item1 + b.Item1) / 2, (a.Item2 + b.Item2) / 2));
    }

    private static (float, float) CentroidXZ(double[][] g, OsmGeoFrame frame)
    {
        double slat = 0, slon = 0;
        foreach (var p in g) { slat += p[0]; slon += p[1]; }
        return frame.ToWorld(slat / g.Length, slon / g.Length);
    }

    /// <summary>Два треугольника-квад в общий буфер подписей (двусторонние для пикера).</summary>
    private static void AddPickQuad(List<Vector3> dst, float x, float y, float z,
        float w, float h, bool horizontal)
    {
        Vector3 a, b, c, d;
        if (horizontal)
        {
            a = new Vector3(x - w / 2, y, z - h / 2);
            b = new Vector3(x + w / 2, y, z - h / 2);
            c = new Vector3(x + w / 2, y, z + h / 2);
            d = new Vector3(x - w / 2, y, z + h / 2);
        }
        else
        {
            a = new Vector3(x - w / 2, y - h / 2, z);
            b = new Vector3(x + w / 2, y - h / 2, z);
            c = new Vector3(x + w / 2, y + h / 2, z);
            d = new Vector3(x - w / 2, y + h / 2, z);
        }
        dst.AddRange(new[] { a, b, c, a, c, d });
    }

    private static float ParseEle(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0f;
        s = s.Trim().Replace(',', '.');
        int end = 0;
        while (end < s.Length &&
               (char.IsDigit(s[end]) || s[end] == '.' || s[end] == '-'))
            end++;
        return float.TryParse(s[..end], NumberStyles.Any,
            CultureInfo.InvariantCulture, out float v) ? v : 0f;
    }

    // ------------------------------------------------------------------
    // Самотест геометрии этапа 3 (GOR_SELFTEST=1, headless, без рендера)
    // ------------------------------------------------------------------

    private static int RunSelfTest()
    {
        int fails = 0;
        // v0.40: проверки крыш/пикера ходят через OsmMeshBuilder.Build —
        // им нужны пикерные буферы (в рендере отключаются GOR_PICK=0)
        OsmMeshBuilder.CollectPicks = true;
        void Check(string name, double got, double want, double tol)
        {
            bool ok = Math.Abs(got - want) <= tol;
            GD.Print($"[selftest] {(ok ? "OK  " : "FAIL")} {name}: {got:F2} (ожидалось {want:F2})");
            if (!ok) fails++;
        }
        double TriArea(List<int> tris, List<P2> verts)
        {
            double s = 0;
            for (int i = 0; i + 2 < tris.Count; i += 3)
                s += Math.Abs(PolyMath.Cross(verts[tris[i]], verts[tris[i + 1]],
                    verts[tris[i + 2]])) / 2.0;
            return s;
        }
        var def = new Color(0.5f, 0.5f, 0.5f); // фолбэк-палитра для тестов тегов
        void CheckTag(string name, Color got, Color want)
        {
            bool ok = Math.Abs(got.R - want.R) < 0.005 &&
                      Math.Abs(got.G - want.G) < 0.005 &&
                      Math.Abs(got.B - want.B) < 0.005;
            GD.Print($"[selftest] {(ok ? "OK  " : "FAIL")} {name}: " +
                     $"({got.R:F2},{got.G:F2},{got.B:F2}) " +
                     $"(ожидалось ({want.R:F2},{want.G:F2},{want.B:F2}))");
            if (!ok) fails++;
        }

        // 1) Квадрат с дыркой.
        var outer = new List<P2> { new(0, 0), new(100, 0), new(100, 100), new(0, 100) };
        var hole = new List<P2> { new(30, 30), new(30, 70), new(70, 70), new(70, 30) };
        var tris = PolyMath.Triangulate(outer, new List<List<P2>> { hole }, out var verts);
        Check("квадрат с дыркой: площадь", TriArea(tris, verts), 8400, 1.0);
        Check("квадрат с дыркой: треугольников >= 6", tris.Count / 3.0 >= 6 ? 1 : 0, 1, 0.1);

        // 2) Г-образный полигон, обход в обратной ориентации (проверка нормализации).
        var lShape = new List<P2>
        {
            new(0, 0), new(0, 100), new(40, 100), new(40, 40), new(100, 40), new(100, 0),
        };
        tris = PolyMath.Triangulate(lShape, null, out verts);
        Check("Г-образный: площадь", TriArea(tris, verts), 6400, 1.0);

        // 3) Клиппинг частичного полигона + триангуляция результата.
        var sq = new List<P2> { new(-50, -50), new(150, -50), new(150, 50), new(-50, 50) };
        var clipped = PolyMath.ClipToRect(sq, 0, 0, 100, 100);
        Check("клиппинг: площадь", Math.Abs(PolyMath.Shoelace(clipped)) / 2.0, 5000, 1.0);
        tris = PolyMath.Triangulate(clipped, null, out verts);
        Check("клиппинг+триангуляция: площадь", TriArea(tris, verts), 5000, 1.0);

        // 4) Уплотнение рёбер.
        var ring = new List<P2> { new(0, 0), new(100, 0), new(100, 100), new(0, 100) };
        var dense = PolyMath.Densify(ring, 30);
        Check("densify: вершин", dense.Count, 16, 0.1);

        // 5) Две дырки в одном внешнем кольце.
        var outer2 = new List<P2> { new(0, 0), new(200, 0), new(200, 200), new(0, 200) };
        var h1 = new List<P2> { new(50, 50), new(50, 90), new(90, 90), new(90, 50) };
        var h2 = new List<P2> { new(110, 50), new(110, 90), new(150, 90), new(150, 50) };
        tris = PolyMath.Triangulate(outer2, new List<List<P2>> { h1, h2 }, out verts);
        Check("две дырки: площадь", TriArea(tris, verts), 40000 - 1600 - 1600, 2.0);

        // 6) Остров в дырке: вложенные кольца как два независимых полигона.
        var outer3 = new List<P2> { new(0, 0), new(200, 0), new(200, 200), new(0, 200) };
        var holeBig = new List<P2> { new(40, 40), new(40, 160), new(160, 160), new(160, 40) };
        var island = new List<P2> { new(80, 80), new(80, 120), new(120, 120), new(120, 80) };
        tris = PolyMath.Triangulate(outer3, new List<List<P2>> { holeBig }, out verts);
        double a1 = TriArea(tris, verts);
        tris = PolyMath.Triangulate(island, null, out verts);
        double a2 = TriArea(tris, verts);
        Check("остров в дырке: суммарная площадь", a1 + a2, 25600 + 1600, 2.0);

        // 7) Пикер OSM-объектов: луч вниз, ближайший объект выигрывает.
        var pickSrc = new List<Vector3[]>
        {
            new[]
            {
                new Vector3(10, 0, 10), new Vector3(20, 0, 10), new Vector3(20, 0, 20),
                new Vector3(10, 0, 10), new Vector3(20, 0, 20), new Vector3(10, 0, 20),
                new Vector3(12, 3, 12), new Vector3(16, 3, 12), new Vector3(16, 3, 16),
                new Vector3(12, 3, 12), new Vector3(16, 3, 16), new Vector3(12, 3, 16),
            },
        };
        var pickRecs = new List<OsmPickInfo>
        {
            new() { Src = 0, Start = 0, Count = 6, OsmType = "way", Id = 1, Category = "building" },
            new() { Src = 0, Start = 6, Count = 6, OsmType = "way", Id = 2, Category = "road" },
        };
        var picker = new OsmPicker(pickRecs, pickSrc);
        var hit = picker.Pick(new Vector3(14, 100, 14), Vector3.Down, null);
        Check("пикер: ближайший объект", hit?.Id ?? -1, 2, 0.1);
        hit = picker.Pick(new Vector3(11, 100, 11), Vector3.Down, null);
        Check("пикер: объект под лучом", hit?.Id ?? -1, 1, 0.1);
        hit = picker.Pick(new Vector3(500, 100, 500), Vector3.Down, null);
        Check("пикер: мимо всех", hit == null ? 1 : 0, 1, 0.1);

        // 8) Реальное кольцо-баг (здание с рефлексной вершиной): earcut должен
        // дать все 4 треугольника и покрыть площадь кольца целиком.
        var bugRing = new List<P2>
        {
            new(1970.97, 4817.08), new(1975.03, 4826.83), new(2014.03, 4810.44),
            new(2005.66, 4791.50), new(1989.56, 4798.49), new(1993.24, 4807.41),
        };
        tris = PolyMath.Triangulate(bugRing, null, out verts);
        double ringArea = Math.Abs(PolyMath.Shoelace(bugRing)) / 2.0;
        Check("шестиугольник с рефлексом: треугольников", tris.Count / 3.0, 4, 0.1);
        Check("шестиугольник с рефлексом: покрытие площади",
            TriArea(tris, verts), ringArea, 1.0);

        // 9) Реальное кольцо-зависание (landuse «allotments» из региона
        // пользователя, way 47379802): earcut не должен виснуть.
        // Случай воспроизводится именно на УПЛОТНЁННОМ кольце (Densify, 30 м).
        var hangRing = new List<P2>
        {
            new(345.0669250488281, 6165.36474609375),
            new(338.3251037597656, 6166.04345703125),
            new(319.11436462402344, 6147.16552734375),
            new(299.90362548828125, 6128.28759765625),
            new(300.575927734375, 6104.691162109375),
            new(301.24822998046875, 6081.0947265625),
            new(307.99005126953125, 6085.1455078125),
            new(310.6918029785156, 6089.86328125),
            new(330.23870849609375, 6097.2744140625),
            new(335.1814473470052, 6119.97119140625),
            new(340.1241861979167, 6142.66796875),
        };
        double hangArea = Math.Abs(PolyMath.Shoelace(hangRing)) / 2.0;
        tris = PolyMath.Triangulate(hangRing, null, out verts);
        Check("кольцо-зависание: треугольников", tris.Count / 3.0, 9, 0.1);
        Check("кольцо-зависание: покрытие площади",
            TriArea(tris, verts), hangArea, 1.0);

        // 10) Теги здания по спецификации OSM (v0.7): цвета, высоты, крыши.
        CheckTag("building:colour=#cc4444 → стены",
            BuildingSpec.Parse(new() { ["building:colour"] = "#cc4444" }, def).WallColor,
            new Color(204 / 255f, 68 / 255f, 68 / 255f));
        CheckTag("building:colour=#f00 = #ff0000",
            BuildingSpec.Parse(new() { ["building:colour"] = "#f00" }, def).WallColor,
            BuildingSpec.Parse(new() { ["building:colour"] = "#ff0000" }, def).WallColor);
        CheckTag("rgb(255,0,0) → стены",
            BuildingSpec.Parse(new() { ["colour"] = "rgb(255, 0, 0)" }, def).WallColor,
            new Color(1f, 0f, 0f));
        CheckTag("имя «blue» → стены",
            BuildingSpec.Parse(new() { ["building:colour"] = "blue" }, def).WallColor,
            new Color(60 / 255f, 90 / 255f, 220 / 255f));
        Check("мусорный цвет не распознан → палитра типа",
            BuildingSpec.Parse(new() { ["building:colour"] = "ёжик" }, def).WallColor == def
                ? 1 : 0, 1, 0.1);
        CheckTag("building:material=brick → стены",
            BuildingSpec.Parse(new() { ["building:material"] = "brick" }, def).WallColor,
            new Color(0.72f, 0.44f, 0.35f));
        CheckTag("building:material=wood → стены",
            BuildingSpec.Parse(new() { ["building:material"] = "wood" }, def).WallColor,
            new Color(0.62f, 0.48f, 0.33f));
        CheckTag("цвет сильнее материала",
            BuildingSpec.Parse(new()
            {
                ["building:colour"] = "#112233",
                ["building:material"] = "brick",
            }, def).WallColor, new Color(0x11 / 255f, 0x22 / 255f, 0x33 / 255f));
        CheckTag("building:facade:material работает",
            BuildingSpec.Parse(new() { ["building:facade:material"] = "glass" }, def).WallColor,
            new Color(0.55f, 0.68f, 0.74f));

        Check("building:height сильнее building:levels",
            BuildingSpec.Parse(new()
            {
                ["building:height"] = "12.5",
                ["building:levels"] = "3",
            }, def).Height, 12.5, 0.05);
        Check("building:levels → 3·3.2",
            BuildingSpec.Parse(new() { ["building:levels"] = "3" }, def).Height, 9.6, 0.05);
        Check("building:max_level → 9·3.2",
            BuildingSpec.Parse(new() { ["building:max_level"] = "9" }, def).Height,
            9 * 3.2, 0.05);
        Check("max_level (bare) → 7·3.2",
            BuildingSpec.Parse(new() { ["max_level"] = "7" }, def).Height, 7 * 3.2, 0.05);
        Check("height (bare) как фолбэк",
            BuildingSpec.Parse(new() { ["height"] = "10", ["levels"] = "9" }, def).Height,
            10, 0.05);
        Check("levels (bare) → 9·3.2",
            BuildingSpec.Parse(new() { ["levels"] = "9" }, def).Height, 9 * 3.2, 0.05);
        Check("min_height → начало стен",
            BuildingSpec.Parse(new()
            {
                ["building:height"] = "12",
                ["min_height"] = "4",
            }, def).MinHeight, 4, 0.05);
        Check("building:min_level → 2·3.2",
            BuildingSpec.Parse(new()
            {
                ["building:levels"] = "10",
                ["building:min_level"] = "2",
            }, def).MinHeight, 6.4, 0.05);
        Check("min_height зажимается до height−1",
            BuildingSpec.Parse(new()
            {
                ["building:height"] = "10",
                ["min_height"] = "50",
            }, def).MinHeight, 9, 0.05);
        // v0.85.0: регрессия колокольни (Киев, 50.455622 30.521862) — height важнее building:levels
        var bellMid = BuildingSpec.Parse(new()
        {
            ["building:part"] = "yes",
            ["building:levels"] = "3",
            ["height"] = "27 m",
            ["min_height"] = "12 m",
        }, def);
        Check("v0.85: height=27 m сильнее building:levels=3", bellMid.Height, 27, 0.05);
        Check("v0.85: min_height=12 m не зажимается при height=27 m", bellMid.MinHeight, 12, 0.05);
        Check("v0.85: building:min_height поддерживается",
            BuildingSpec.Parse(new()
            {
                ["height"] = "35 m",
                ["building:min_height"] = "26 m",
            }, def).MinHeight, 26, 0.05);

        Check("roof:shape=gabled → Gable",
            BuildingSpec.Parse(new() { ["roof:shape"] = "gabled" }, def).Shape ==
                BuildingSpec.RoofShape.Gable ? 1 : 0, 1, 0.1);
        Check("roof:shape=hipped → Hip",
            BuildingSpec.Parse(new() { ["roof:shape"] = "hipped" }, def).Shape ==
                BuildingSpec.RoofShape.Hip ? 1 : 0, 1, 0.1);
        Check("roof:shape=round → Round (v0.10: полуцилиндр)",
            BuildingSpec.Parse(new() { ["roof:shape"] = "round" }, def).Shape ==
                BuildingSpec.RoofShape.Round ? 1 : 0, 1, 0.1);
        Check("roof:shape=onion → Onion (v0.10)",
            BuildingSpec.Parse(new() { ["roof:shape"] = "onion" }, def).Shape ==
                BuildingSpec.RoofShape.Onion ? 1 : 0, 1, 0.1);
        Check("неизвестная форма → Flat",
            BuildingSpec.Parse(new() { ["roof:shape"] = "квантовая" }, def).Shape ==
                BuildingSpec.RoofShape.Flat ? 1 : 0, 1, 0.1);
        Check("house без roof:shape → Gable по умолчанию",
            BuildingSpec.Parse(new() { ["building"] = "house" }, def).Shape ==
                BuildingSpec.RoofShape.Gable ? 1 : 0, 1, 0.1);
        Check("house c roof:shape=flat → Flat (явная)",
            BuildingSpec.Parse(new()
            {
                ["building"] = "house",
                ["roof:shape"] = "flat",
            }, def).Shape == BuildingSpec.RoofShape.Flat ? 1 : 0, 1, 0.1);

        Check("roof:height=3.5 → высота крыши",
            BuildingSpec.Parse(new() { ["roof:height"] = "3.5" }, def).RoofHeight ?? 0,
            3.5, 0.05);
        Check("roof:levels=2 → 2·3.2",
            BuildingSpec.Parse(new() { ["roof:levels"] = "2" }, def).RoofHeight ?? 0,
            6.4, 0.05);
        Check("roof:angle=30 парсится",
            BuildingSpec.Parse(new() { ["roof:angle"] = "30" }, def).RoofAngle ?? 0,
            30, 0.05);
        Check("building:roof:height работает",
            BuildingSpec.Parse(new() { ["building:roof:height"] = "2.2" }, def).RoofHeight ?? 0,
            2.2, 0.05);
        Check("roof:direction=225.5 парсится",
            BuildingSpec.Parse(new() { ["roof:direction"] = "225.5" }, def).RoofDirection ?? 0,
            225.5, 0.05);
        Check("roof:orientation=across → 2",
            BuildingSpec.Parse(new() { ["roof:orientation"] = "across" }, def).RoofOrientation,
            2, 0.1);
        CheckTag("roof:colour=#3355aa → крыша",
            BuildingSpec.Parse(new() { ["roof:colour"] = "#3355aa" }, def).RoofColor ?? default,
            new Color(0x33 / 255f, 0x55 / 255f, 0xaa / 255f));
        CheckTag("roof:material=roof_tiles → крыша",
            BuildingSpec.Parse(new() { ["roof:material"] = "roof_tiles" }, def).RoofColor ?? default,
            new Color(0.66f, 0.32f, 0.26f));
        CheckTag("building:roof:material=copper → крыша",
            BuildingSpec.Parse(new() { ["building:roof:material"] = "copper" }, def).RoofColor ?? default,
            new Color(0.42f, 0.62f, 0.55f));
        Check("пустые теги → Flat, 5 м",
            (BuildingSpec.Parse(new(), def).Shape == BuildingSpec.RoofShape.Flat &&
             Math.Abs(BuildingSpec.Parse(new(), def).Height - 5) < 0.01) ? 1 : 0, 1, 0.1);

        // 11) Теги дорог по спецификации OSM (v0.8): ширина, полосы,
        //     покрытие, тротуары, разметка.
        Check("width=8 → полная ширина",
            RoadSpec.Parse(new()
            {
                ["highway"] = "primary",
                ["width"] = "8",
            }, "primary").FullWidth, 8, 0.05);
        Check("width=\"8 m\" → 8",
            RoadSpec.Parse(new()
            {
                ["highway"] = "residential",
                ["width"] = "8 m",
            }, "residential").FullWidth, 8, 0.05);
        Check("motorway без тегов → 12 м",
            RoadSpec.Parse(new() { ["highway"] = "motorway" }, "motorway").FullWidth,
            12, 0.05);
        Check("motorway: разметка по умолчанию",
            RoadSpec.Parse(new() { ["highway"] = "motorway" }, "motorway").Markings
                ? 1 : 0, 1, 0.1);
        var rsLanes = RoadSpec.Parse(new()
        {
            ["highway"] = "residential",
            ["lanes"] = "3",
        }, "residential");
        Check("lanes=3 → 3·3.5+1 = 11.5 м", rsLanes.FullWidth, 11.5, 0.05);
        Check("lanes=3 → Lanes=3", rsLanes.Lanes, 3, 0.1);
        var rsPrim = RoadSpec.Parse(new() { ["highway"] = "primary" }, "primary");
        Check("primary: центральная штриховая",
            rsPrim.Lines.Any(x => x.Offset == 0 && x.Dashed) ? 1 : 0, 1, 0.1);
        Check("primary: две крайние сплошные",
            rsPrim.Lines.Count(x => !x.Dashed), 2, 0.1);
        var rs4l = RoadSpec.Parse(new()
        {
            ["highway"] = "primary",
            ["lanes"] = "4",
        }, "primary");
        Check("lanes=4: два штриховых делителя",
            rs4l.Lines.Count(x => x.Dashed && x.Offset != 0), 2, 0.1);
        Check("lanes=4: делитель на 3.6 м",
            rs4l.Lines.Where(x => x.Offset > 1).Min(x => x.Offset), 3.6, 0.15);
        Check("lane_markings=no → нет разметки",
            RoadSpec.Parse(new()
            {
                ["highway"] = "residential",
                ["lane_markings"] = "no",
            }, "residential").Markings ? 1 : 0, 0, 0.1);
        Check("lane_markings=yes на service → есть",
            RoadSpec.Parse(new()
            {
                ["highway"] = "service",
                ["lane_markings"] = "yes",
            }, "service").Markings ? 1 : 0, 1, 0.1);
        Check("footway: без разметки",
            RoadSpec.Parse(new() { ["highway"] = "footway" }, "footway").Markings
                ? 1 : 0, 0, 0.1);
        var rsOne = RoadSpec.Parse(new()
        {
            ["highway"] = "secondary",
            ["oneway"] = "yes",
            ["lanes"] = "3",
        }, "secondary");
        Check("oneway: без центральной линии",
            rsOne.Lines.Any(x => x.Offset == 0) ? 1 : 0, 0, 0.1);
        Check("oneway lanes=3: два делителя",
            rsOne.Lines.Count(x => x.Dashed), 2, 0.1);
        CheckTag("surface=asphalt → цвет",
            RoadSpec.Parse(new()
            {
                ["highway"] = "residential",
                ["surface"] = "asphalt",
            }, "residential").SurfaceColor, new Color(0.23f, 0.23f, 0.26f));
        CheckTag("track surface=gravel → цвет",
            RoadSpec.Parse(new()
            {
                ["highway"] = "track",
                ["surface"] = "gravel",
            }, "track").SurfaceColor, new Color(0.55f, 0.48f, 0.38f));
        CheckTag("surface=cobblestone → цвет",
            RoadSpec.Parse(new()
            {
                ["highway"] = "service",
                ["surface"] = "cobblestone",
            }, "service").SurfaceColor, new Color(0.42f, 0.40f, 0.38f));
        CheckTag("неизвестный surface → цвет класса",
            RoadSpec.Parse(new()
            {
                ["highway"] = "residential",
                ["surface"] = "ёжик",
            }, "residential").SurfaceColor, new Color(0.38f, 0.38f, 0.40f));
        var rsSwB = RoadSpec.Parse(new()
        {
            ["highway"] = "residential",
            ["sidewalk"] = "both",
        }, "residential");
        Check("sidewalk=both → обе стороны",
            rsSwB.SidewalkLeft && rsSwB.SidewalkRight ? 1 : 0, 1, 0.1);
        var rsSwL = RoadSpec.Parse(new()
        {
            ["highway"] = "residential",
            ["sidewalk"] = "left",
        }, "residential");
        Check("sidewalk=left → только лево",
            rsSwL.SidewalkLeft && !rsSwL.SidewalkRight ? 1 : 0, 1, 0.1);
        var rsSwR = RoadSpec.Parse(new()
        {
            ["highway"] = "residential",
            ["sidewalk:right"] = "yes",
            ["sidewalk:right:width"] = "2.5",
        }, "residential");
        Check("sidewalk:right → только право",
            !rsSwR.SidewalkLeft && rsSwR.SidewalkRight ? 1 : 0, 1, 0.1);
        Check("sidewalk:right:width=2.5", rsSwR.SwRightWidth, 2.5, 0.05);
        var rsSwSep = RoadSpec.Parse(new()
        {
            ["highway"] = "residential",
            ["sidewalk"] = "separate",
        }, "residential");
        Check("sidewalk=separate → без тротуаров",
            rsSwSep.SidewalkLeft || rsSwSep.SidewalkRight ? 1 : 0, 0, 0.1);
        Check("штрихи: 30 м = 4 штриха", OsmMeshBuilder.DashWindowsIn(0, 30), 4, 0.1);
        Check("штрихи: окно [9,12] = 1", OsmMeshBuilder.DashWindowsIn(9, 12), 1, 0.1);
        Check("штрихи: пробел [4,8] = 0", OsmMeshBuilder.DashWindowsIn(4, 8), 0, 0.1);

        // 12) Барьеры по спецификации OSM (v0.9): barrier=*, material,
        //     fence_type, height.
        var bf = BarrierSpec.Parse(new() { ["barrier"] = "fence" });
        Check("fence: сплошной, 1.7 м",
            (bf.Kind == BarrierSpec.Kind.Solid &&
             Math.Abs(bf.Height - 1.7) < 0.01 && bf.Posts) ? 1 : 0, 1, 0.1);
        Check("fence height=2.5 → 2.5",
            BarrierSpec.Parse(new()
            {
                ["barrier"] = "fence",
                ["height"] = "2.5",
            }).Height, 2.5, 0.01);
        Check("height=50 → зажим 10",
            BarrierSpec.Parse(new()
            {
                ["barrier"] = "wall",
                ["height"] = "50",
            }).Height, 10, 0.01);
        Check("height=0.05 → игнор (мусор)",
            BarrierSpec.Parse(new()
            {
                ["barrier"] = "fence",
                ["height"] = "0.05",
            }).Height, 1.7, 0.01);
        var bw = BarrierSpec.Parse(new() { ["barrier"] = "wall" });
        Check("wall: 2.0/0.3, кирпичный",
            (Math.Abs(bw.Height - 2.0) < 0.01 &&
             Math.Abs(bw.Thickness - 0.3) < 0.01 &&
             bw.Color == new Color(0.55f, 0.32f, 0.22f)) ? 1 : 0, 1, 0.1);
        var bcw = BarrierSpec.Parse(new() { ["barrier"] = "city_wall" });
        Check("city_wall: 3.0/0.5, камень",
            (Math.Abs(bcw.Height - 3.0) < 0.01 &&
             Math.Abs(bcw.Thickness - 0.5) < 0.01 &&
             bcw.Color == new Color(0.52f, 0.52f, 0.50f)) ? 1 : 0, 1, 0.1);
        var bh = BarrierSpec.Parse(new() { ["barrier"] = "hedge" });
        Check("hedge: изгородь, зелёный",
            (bh.Kind == BarrierSpec.Kind.Hedge &&
             bh.Color == new Color(0.25f, 0.42f, 0.18f)) ? 1 : 0, 1, 0.1);
        Check("fence material=metal → сталь",
            BarrierSpec.Parse(new()
            {
                ["barrier"] = "fence",
                ["material"] = "metal",
            }).Color == new Color(0.55f, 0.56f, 0.58f) ? 1 : 0, 1, 0.1);
        Check("fence material=wood → дерево",
            BarrierSpec.Parse(new()
            {
                ["barrier"] = "fence",
                ["material"] = "wood",
            }).Color == new Color(0.45f, 0.30f, 0.18f) ? 1 : 0, 1, 0.1);
        Check("fence_type=chain_link → сталь",
            BarrierSpec.Parse(new()
            {
                ["barrier"] = "fence",
                ["fence_type"] = "chain_link",
            }).Color == new Color(0.55f, 0.56f, 0.58f) ? 1 : 0, 1, 0.1);
        Check("fence_type=concrete → бетон",
            BarrierSpec.Parse(new()
            {
                ["barrier"] = "fence",
                ["fence_type"] = "concrete",
            }).Color == new Color(0.55f, 0.55f, 0.54f) ? 1 : 0, 1, 0.1);
        Check("fence_type=paling → штакетник",
            BarrierSpec.Parse(new()
            {
                ["barrier"] = "fence",
                ["fence_type"] = "paling",
            }).Color == new Color(0.45f, 0.30f, 0.18f) ? 1 : 0, 1, 0.1);
        // v0.13: линейные ворота — тонкая металлическая полотнина 1.15 м
        // (узловые gate рендерит EmitPointBarrier).
        var gw = BarrierSpec.Parse(new() { ["barrier"] = "gate" });
        Check("barrier=gate → Solid 1.15 м, металл",
            (gw.Kind == BarrierSpec.Kind.Solid &&
             Math.Abs(gw.Height - 1.15) < 0.01 &&
             gw.MatKey == "metal") ? 1 : 0, 1, 0.1);
        Check("barrier=ditch → Unknown (канава)",
            BarrierSpec.Parse(new() { ["barrier"] = "ditch" }).Kind ==
            BarrierSpec.Kind.Unknown ? 1 : 0, 1, 0.1);
        var brw = BarrierSpec.Parse(new() { ["barrier"] = "retaining_wall" });
        Check("retaining_wall: 1.5, бетон",
            (Math.Abs(brw.Height - 1.5) < 0.01 &&
             brw.Color == new Color(0.55f, 0.55f, 0.54f)) ? 1 : 0, 1, 0.1);
        Check("guard_rail: Rail, 0.75",
            BarrierSpec.Parse(new() { ["barrier"] = "guard_rail" }).Kind ==
            BarrierSpec.Kind.Rail ? 1 : 0, 1, 0.1);
        Check("material без цвета → умолчание",
            BarrierSpec.MaterialColor("неизвестный") == default ? 1 : 0, 1, 0.1);

        // 13) Simple 3D buildings v0.10: новые формы крыш и building:part.
        Check("roof:shape=half-hipped",
            BuildingSpec.ShapeFromTag("half-hipped") ==
            BuildingSpec.RoofShape.HalfHipped ? 1 : 0, 1, 0.1);
        Check("roof:shape=gambrel",
            BuildingSpec.ShapeFromTag("gambrel") ==
            BuildingSpec.RoofShape.Gambrel ? 1 : 0, 1, 0.1);
        Check("roof:shape=mansard",
            BuildingSpec.ShapeFromTag("mansard") ==
            BuildingSpec.RoofShape.Mansard ? 1 : 0, 1, 0.1);
        Check("roof:shape=round",
            BuildingSpec.ShapeFromTag("round") ==
            BuildingSpec.RoofShape.Round ? 1 : 0, 1, 0.1);
        Check("roof:shape=onion",
            BuildingSpec.ShapeFromTag("onion") ==
            BuildingSpec.RoofShape.Onion ? 1 : 0, 1, 0.1);
        Check("roof:shape=saltbox",
            BuildingSpec.ShapeFromTag("saltbox") ==
            BuildingSpec.RoofShape.Saltbox ? 1 : 0, 1, 0.1);
        Check("roof:shape=gabled остался Gable",
            BuildingSpec.ShapeFromTag("gabled") ==
            BuildingSpec.RoofShape.Gable ? 1 : 0, 1, 0.1);
        Check("half_hipped высота: 6·0.18=1.08",
            BuildingSpec.DefaultRoofHeight(
                BuildingSpec.RoofShape.HalfHipped, 6, 4), 1.08, 0.01);
        Check("gambrel высота: clamp(1.44)=1.44",
            BuildingSpec.DefaultRoofHeight(
                BuildingSpec.RoofShape.Gambrel, 6, 4), 1.44, 0.01);
        Check("mansard высота: 1.2",
            BuildingSpec.DefaultRoofHeight(
                BuildingSpec.RoofShape.Mansard, 6, 4), 1.2, 0.01);
        Check("round высота: clamp(1.2→1.5)",
            BuildingSpec.DefaultRoofHeight(
                BuildingSpec.RoofShape.Round, 6, 4), 1.5, 0.01);
        Check("onion высота: clamp(1.8→2.0)",
            BuildingSpec.DefaultRoofHeight(
                BuildingSpec.RoofShape.Onion, 6, 4), 2.0, 0.01);
        Check("saltbox высота: 1.32",
            BuildingSpec.DefaultRoofHeight(
                BuildingSpec.RoofShape.Saltbox, 6, 4), 1.32, 0.01);
        Check("onion roof:height=6 → 6",
            BuildingSpec.ResolveRoofHeight(new BuildingSpec.Spec
            {
                Shape = BuildingSpec.RoofShape.Onion,
                Height = 8,
                RoofHeight = 6f,
            }, BuildingSpec.RoofShape.Onion, 8, 4), 6, 0.01);
        Check("building:part height=12 → 12",
            BuildingSpec.Parse(new()
            {
                ["building:part"] = "yes",
                ["height"] = "12",
            }, new Godot.Color(0.8f, 0.8f, 0.8f)).Height, 12, 0.01);
        Check("building:part roof:shape=onion",
            BuildingSpec.Parse(new()
            {
                ["building:part"] = "yes",
                ["roof:shape"] = "onion",
            }, new Godot.Color(0.8f, 0.8f, 0.8f)).Shape ==
            BuildingSpec.RoofShape.Onion ? 1 : 0, 1, 0.1);

        // --- notimplemented.txt: логгер неизвестных значений и скипов ---
        string niTmp = Path.Combine(Path.GetTempPath(),
            "gor_selftest_notimplemented.txt");
        NotImplementedLog.Reset();
        NotImplementedLog.Begin("way 777");
        NotImplementedLog.Note("wall:material", "straw_bale");
        NotImplementedLog.Skip("тест: скипнуто для проверки");
        NotImplementedLog.End();
        int niLines = NotImplementedLog.WriteTo(niTmp);
        Check("nilog: записи в файле", niLines >= 2 ? 1 : 0, 1, 0.1);
        Check("nilog: категория в файле",
            File.ReadAllText(niTmp).Contains("wall:material | straw_bale")
                ? 1 : 0, 1, 0.1);
        Check("nilog: скип с контекстом",
            File.ReadAllText(niTmp).Contains("way 777") ? 1 : 0, 1, 0.1);

        // v0.59.0: игнорируемые значения тегов точечных объектов.
        NotImplementedLog.Reset();
        // fence на узле — не точечный барьер; bench — поддержан.
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["barrier"] = "fence", ["amenity"] = "bench",
        }, 551);
        Check("nilog: barrier=fence на узле → журнал",
            NotImplementedLog.Has("barrier", "fence") ? 1 : 0, 1, 0.1);
        Check("nilog: amenity=bench не в журнале",
            !NotImplementedLog.Has("amenity", "bench") ? 1 : 0, 1, 0.1);
        // memorial без historic-контекста → журнал; с контекстом — нет.
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["memorial"] = "plaque",
        }, 552);
        Check("nilog: memorial=plaque без historic → журнал",
            NotImplementedLog.Has("memorial", "plaque") ? 1 : 0, 1, 0.1);
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["historic"] = "memorial", ["memorial"] = "bust",
        }, 553);
        Check("nilog: memorial=bust при historic → не журнал",
            !NotImplementedLog.Has("memorial", "bust") ? 1 : 0, 1, 0.1);
        // v0.60 (заявка №8): power=tower и xmas:feature=tree подключены —
        // больше не в журнале; tram_stop и city_limit остались.
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["power"] = "tower", ["railway"] = "tram_stop",
            ["traffic_sign"] = "city_limit", ["xmas:feature"] = "tree",
        }, 554);
        Check("nilog: power=tower → не журнал (v0.60)",
            !NotImplementedLog.Has("power", "tower") ? 1 : 0, 1, 0.1);
        // v0.61 (заявка №9): tram_stop подключён — flip бывшей проверки.
        Check("nilog: railway=tram_stop → не журнал (v0.61)",
            !NotImplementedLog.Has("railway", "tram_stop") ? 1 : 0, 1, 0.1);
        Check("nilog: traffic_sign=city_limit → журнал",
            NotImplementedLog.Has("traffic_sign", "city_limit") ? 1 : 0, 1, 0.1);
        Check("nilog: xmas:feature=tree → не журнал (v0.60)",
            !NotImplementedLog.Has("xmas:feature", "tree") ? 1 : 0, 1, 0.1);
        // v0.60: новые маппинги заявки №8 — не в журнале.
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["barrier"] = "sliding_beam", ["railway"] = "switch",
            ["information"] = "board", ["natural"] = "shrub",
            ["public_transport"] = "platform", ["playground"] = "swing",
        }, 5545);
        Check("nilog: barrier=sliding_beam → не журнал (v0.60)",
            !NotImplementedLog.Has("barrier", "sliding_beam") ? 1 : 0, 1, 0.1);
        Check("nilog: railway=switch → не журнал (v0.60)",
            !NotImplementedLog.Has("railway", "switch") ? 1 : 0, 1, 0.1);
        Check("nilog: information=board → не журнал (v0.60)",
            !NotImplementedLog.Has("information", "board") ? 1 : 0, 1, 0.1);
        Check("nilog: natural=shrub → не журнал (v0.60)",
            !NotImplementedLog.Has("natural", "shrub") ? 1 : 0, 1, 0.1);
        Check("nilog: public_transport=platform → не журнал (v0.60)",
            !NotImplementedLog.Has("public_transport", "platform") ? 1 : 0, 1, 0.1);
        Check("nilog: playground standalone → не журнал (v0.60)",
            !NotImplementedLog.Has("playground", "swing") ? 1 : 0, 1, 0.1);
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["railway"] = "milestone", ["railway:xx"] = "y",
            ["traffic_sign"] = "maxspeed", ["public_transport"] = "stop_position",
            ["power"] = "pole", ["barrier"] = "chain",
            ["amenity"] = "payment_terminal", ["emergency"] = "fire_hose",
        }, 5546);
        Check("nilog: railway=milestone → не журнал (v0.60)",
            !NotImplementedLog.Has("railway", "milestone") ? 1 : 0, 1, 0.1);
        Check("nilog: traffic_sign=maxspeed → не журнал (v0.60)",
            !NotImplementedLog.Has("traffic_sign", "maxspeed") ? 1 : 0, 1, 0.1);
        Check("nilog: public_transport=stop_position → не журнал (v0.60)",
            !NotImplementedLog.Has("public_transport", "stop_position") ? 1 : 0, 1, 0.1);
        Check("nilog: power=pole → не журнал (v0.60)",
            !NotImplementedLog.Has("power", "pole") ? 1 : 0, 1, 0.1);
        Check("nilog: barrier=chain → не журнал (v0.60)",
            !NotImplementedLog.Has("barrier", "chain") ? 1 : 0, 1, 0.1);
        Check("nilog: amenity=payment_terminal → не журнал (v0.60)",
            !NotImplementedLog.Has("amenity", "payment_terminal") ? 1 : 0, 1, 0.1);
        Check("nilog: emergency=fire_hose → не журнал (v0.60)",
            !NotImplementedLog.Has("emergency", "fire_hose") ? 1 : 0, 1, 0.1);
        // v0.60: place=suburb с name → подпись, не журнал; station с name.
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["place"] = "suburb", ["name"] = "Центральный",
            ["railway"] = "station",
        }, 5547);
        Check("nilog: place=suburb с name → не журнал (v0.60)",
            !NotImplementedLog.Has("place", "suburb") ? 1 : 0, 1, 0.1);
        Check("nilog: railway=station с name → не журнал (v0.60)",
            !NotImplementedLog.Has("railway", "station") ? 1 : 0, 1, 0.1);
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["railway"] = "station",
        }, 5548);
        Check("nilog: railway=station без name → журнал",
            NotImplementedLog.Has("railway", "station") ? 1 : 0, 1, 0.1);
        // v0.61 (заявка №9): новые маппинги city_props_v9 — не в журнале.
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["man_made"] = "manhole", ["power"] = "catenary_mast",
            ["highway"] = "traffic_mirror", ["advertising"] = "poster_box",
            ["emergency"] = "phone", ["amenity"] = "recycling",
            ["railway"] = "signal",
        }, 5549);
        Check("nilog: man_made=manhole → не журнал (v0.61)",
            !NotImplementedLog.Has("man_made", "manhole") ? 1 : 0, 1, 0.1);
        Check("nilog: power=catenary_mast → не журнал (v0.61)",
            !NotImplementedLog.Has("power", "catenary_mast") ? 1 : 0, 1, 0.1);
        Check("nilog: highway=traffic_mirror → не журнал (v0.61)",
            !NotImplementedLog.Has("highway", "traffic_mirror") ? 1 : 0, 1, 0.1);
        Check("nilog: advertising=poster_box → не журнал (v0.61)",
            !NotImplementedLog.Has("advertising", "poster_box") ? 1 : 0, 1, 0.1);
        Check("nilog: emergency=phone → не журнал (v0.61)",
            !NotImplementedLog.Has("emergency", "phone") ? 1 : 0, 1, 0.1);
        Check("nilog: amenity=recycling → не журнал (v0.61)",
            !NotImplementedLog.Has("amenity", "recycling") ? 1 : 0, 1, 0.1);
        Check("nilog: railway=signal → не журнал (v0.61)",
            !NotImplementedLog.Has("railway", "signal") ? 1 : 0, 1, 0.1);
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["amenity"] = "ticket_validator", ["man_made"] = "advertising",
            ["advertising"] = "board",
        }, 5551);
        Check("nilog: amenity=ticket_validator → не журнал (v0.61)",
            !NotImplementedLog.Has("amenity", "ticket_validator") ? 1 : 0, 1, 0.1);
        Check("nilog: advertising=board → не журнал (v0.61)",
            !NotImplementedLog.Has("advertising", "board") ? 1 : 0, 1, 0.1);
        Check("nilog: man_made=advertising → не журнал (v0.61)",
            !NotImplementedLog.Has("man_made", "advertising") ? 1 : 0, 1, 0.1);
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["amenity"] = "clock", ["amenity:xx"] = "y",
        }, 5552);
        Check("nilog: amenity=clock → не журнал (v0.61)",
            !NotImplementedLog.Has("amenity", "clock") ? 1 : 0, 1, 0.1);
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["amenity"] = "kick-scooter_parking",
        }, 5553);
        Check("nilog: amenity=kick-scooter_parking → не журнал (v0.61)",
            !NotImplementedLog.Has("amenity", "kick-scooter_parking") ? 1 : 0, 1, 0.1);
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["amenity"] = "fuel",
        }, 5554);
        Check("nilog: amenity=fuel → не журнал (v0.61)",
            !NotImplementedLog.Has("amenity", "fuel") ? 1 : 0, 1, 0.1);
        // place/shop — подпись только при name и известном типе.
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["place"] = "hamlet", ["name"] = "Ивановка",
            ["entrance"] = "main",
        }, 555);
        Check("nilog: place=hamlet → журнал",
            NotImplementedLog.Has("place", "hamlet") ? 1 : 0, 1, 0.1);
        Check("nilog: entrance=main → не журнал",
            !NotImplementedLog.Has("entrance", "main") ? 1 : 0, 1, 0.1);
        // Ф16.4/WP-A: shop без name рендерится киоском — в журнал не попадает;
        // office без name — подписи не будет, значение игнорируется.
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["shop"] = "kiosk", ["office"] = "insurance",
        }, 5555);
        Check("nilog: shop=kiosk без name → не журнал (WP-A: киоск)",
            !NotImplementedLog.Has("shop", "kiosk") ? 1 : 0, 1, 0.1);
        Check("nilog: office=insurance без name → журнал",
            NotImplementedLog.Has("office", "insurance") ? 1 : 0, 1, 0.1);
        // но с name подпись рисуется — значение используется.
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["shop"] = "kiosk", ["name"] = "Ларёк",
        }, 5556);
        Check("nilog: shop=kiosk с name → не журнал",
            !NotImplementedLog.Has("shop", "kiosk") ? 1 : 0, 1, 0.1);
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["place"] = "village", ["name"] = "Сосновка",
            ["shop"] = "convenience",
        }, 556);
        Check("nilog: place=village с name → не журнал",
            !NotImplementedLog.Has("place", "village") ? 1 : 0, 1, 0.1);
        Check("nilog: shop=convenience с name → не журнал",
            !NotImplementedLog.Has("shop", "convenience") ? 1 : 0, 1, 0.1);
        // в файле — контекст узла в примере.
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["cemetery"] = "christian",
        }, 557);
        string niP = Path.Combine(Path.GetTempPath(),
            "gor_selftest_notimplemented_points.txt");
        NotImplementedLog.WriteTo(niP);
        Check("nilog: точечная запись с примером node 557",
            File.ReadAllText(niP).Contains("cemetery | christian | 1 | node 557")
                ? 1 : 0, 1, 0.1);
        // v0.67 (Ф15.5): kerb-узлы — шум разметки; elevator/ferry_terminal/
        // stone/planter/platform — рендерятся, в журнал не пишутся.
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["barrier"] = "kerb", ["highway"] = "elevator",
            ["amenity"] = "ferry_terminal",
        }, 558);
        Check("nilog: barrier=kerb узел → не журнал (v0.67)",
            !NotImplementedLog.Has("barrier", "kerb") ? 1 : 0, 1, 0.1);
        Check("nilog: highway=elevator → не журнал (v0.67)",
            !NotImplementedLog.Has("highway", "elevator") ? 1 : 0, 1, 0.1);
        Check("nilog: amenity=ferry_terminal → не журнал (v0.67)",
            !NotImplementedLog.Has("amenity", "ferry_terminal") ? 1 : 0, 1, 0.1);
        NotImplementedLog.Reset();
        NotImplementedLog.LogIgnoredPointTags(new Dictionary<string, string>
        {
            ["natural"] = "stone", ["historic"] = "stone",
            ["barrier"] = "planter", ["railway"] = "platform",
        }, 559);
        Check("nilog: natural=stone → не журнал (v0.67)",
            !NotImplementedLog.Has("natural", "stone") ? 1 : 0, 1, 0.1);
        Check("nilog: historic=stone → не журнал (v0.67)",
            !NotImplementedLog.Has("historic", "stone") ? 1 : 0, 1, 0.1);
        Check("nilog: barrier=planter → не журнал (v0.67)",
            !NotImplementedLog.Has("barrier", "planter") ? 1 : 0, 1, 0.1);
        Check("nilog: railway=platform узел → не журнал (v0.67)",
            !NotImplementedLog.Has("railway", "platform") ? 1 : 0, 1, 0.1);
        // v0.67 (Ф15.5): опечатки цветов из логов Казани/Минска парсятся
        BuildingSpec.TryParseColor("grey", out Color cGrey);
        BuildingSpec.TryParseColor("lightgrey", out Color cLGrey);
        BuildingSpec.TryParseColor("green", out Color cGreen);
        Check("цвет: опечатка rgey → grey (v0.67)",
            BuildingSpec.TryParseColor("rgey", out Color cT1) && cT1 == cGrey
                ? 1 : 0, 1, 0.1);
        Check("цвет: опечатка lihgtgrey → lightgrey (v0.67)",
            BuildingSpec.TryParseColor("lihgtgrey", out Color cT2) &&
            cT2 == cLGrey ? 1 : 0, 1, 0.1);
        Check("цвет: опечатка greeny → green (v0.67)",
            BuildingSpec.TryParseColor("greeny", out Color cT3) &&
            cT3 == cGreen ? 1 : 0, 1, 0.1);

        // --- материалы: мапы тегов на текстуры (v0.21: новые ключи) ---
        Check("wall:material stone → stone",
            BuildingSpec.WallTextureKey("stone") == "stone" ? 1 : 0, 1, 0.1);
        Check("roof:material slate → slate",
            BuildingSpec.RoofTextureKey("slate") == "slate" ? 1 : 0, 1, 0.1);
        Check("surface concrete:plates → concrete_plates",
            RoadSpec.SurfaceTextureKey("concrete:plates") == "concrete_plates"
                ? 1 : 0, 1, 0.1);
        Check("surface fine_gravel → fine_gravel",
            RoadSpec.SurfaceTextureKey("fine_gravel") == "fine_gravel"
                ? 1 : 0, 1, 0.1);
        Check("wall:material limestone → limestone",
            BuildingSpec.WallTextureKey("limestone") == "limestone"
                ? 1 : 0, 1, 0.1);
        Check("roof:material copper → copper",
            BuildingSpec.RoofTextureKey("copper") == "copper"
                ? 1 : 0, 1, 0.1);
        Check("roof shape flat → tar_paper",
            BuildingSpec.RoofDefaultTexKey(BuildingSpec.RoofShape.Flat) ==
            "tar_paper" ? 1 : 0, 1, 0.1);
        var specT = BuildingSpec.Parse(new()
        {
            ["building"] = "yes",
            ["building:material"] = "brick",
            ["roof:material"] = "slate",
        }, new Godot.Color(0.8f, 0.8f, 0.8f));
        Check("spec: wall mat key brick",
            specT.WallMatKey == "brick" ? 1 : 0, 1, 0.1);
        Check("spec: roof mat key slate",
            specT.RoofMatKey == "slate" ? 1 : 0, 1, 0.1);

        // --- пикер: барьеры выбираются (Src=4 — пятый источник) ---
        var barrierVerts = new Vector3[]
        {
            new(10, 1, 10), new(14, 1, 10), new(14, 3, 10),  // стенка забора
            new(10, 1, 10), new(14, 3, 10), new(10, 3, 10),
        };
        var barPickSrc = new List<Vector3[]>
        {
            Array.Empty<Vector3>(), Array.Empty<Vector3>(),
            Array.Empty<Vector3>(), Array.Empty<Vector3>(), barrierVerts,
            Array.Empty<Vector3>(),
        };
        var barPickRecs = new List<OsmPickInfo>
        {
            new() { Src = 4, Start = 0, Count = 6, OsmType = "way", Id = 555,
                    Category = "barrier" },
        };
        var barPicker = new OsmPicker(barPickRecs, barPickSrc);
        var barHit = barPicker.Pick(new Vector3(12, 3, 13), new Vector3(0, 0, -1),
            null);
        Check("пикер: забор выбирается", barHit?.Id == 555 ? 1 : 0, 1, 0.1);

        // --- пикер: подсветка не падает при рассогласованных нормалях ---
        // Регрессия v0.19.0: клик по дереву (POI, Src=4) с нормалями
        // короче вершин ронял BuildHighlightMesh (IndexOutOfRange).
        barPicker.SetNormals(new List<Vector3[]>
        {
            Array.Empty<Vector3>(), Array.Empty<Vector3>(),
            Array.Empty<Vector3>(), Array.Empty<Vector3>(),
            new Vector3[] { new(0, 1, 0) },   // короче вершин: 1 против 6
            Array.Empty<Vector3>(),
        });
        Exception hlErr = null;
        try
        {
            var hl = barPicker.BuildHighlightMesh(barPickRecs[0]);
            Check("пикер: подсветка без нормалей строится",
                hl != null && hl.GetSurfaceCount() == 1 ? 1 : 0, 1, 0.1);
        }
        catch (Exception ex) { hlErr = ex; }
        Check("пикер: короткие нормали не роняют подсветку",
            hlErr == null ? 1 : 0, 1, 0.1);

        // --- пикер: ValidateAll ловит запись вне буфера ---
        var badSrc = new List<Vector3[]> { new Vector3[] { new(0, 0, 0), new(1, 0, 0), new(0, 1, 0) } };
        var badRecs = new List<OsmPickInfo>
        {
            new() { Src = 0, Start = 0, Count = 30, OsmType = "way", Id = 1,
                    Category = "building" },
            new() { Src = 0, Start = 0, Count = 3, OsmType = "way", Id = 2,
                    Category = "building" },
        };
        var badPicker = new OsmPicker(badRecs, badSrc);
        int badCnt = badPicker.ValidateAll().Count;
        Check("пикер: ValidateAll находит плохую запись", badCnt, 1, 0.1);

        // --- вода: незамкнутый way natural=water замыкается и строится ---
        // Плоский рельеф 500×500 м (25×25 шагов по 20 м, 26×26 узлов).
        var gridW = new TerrainData
        {
            W = 26, H = 26, StepX = 20f, StepZ = 20f,
            Heights = new float[26 * 26], MinH = 0f, MaxH = 0f,
            Raw = new float[26 * 26], RawW = 26, RawH = 26,
        };
        var frameW = new OsmGeoFrame
        {
            West = 37.0, North = 55.008,
            Scale = Math.Cos(55.0 * Math.PI / 180.0),
        };
        var waterOsm = new OsmData
        {
            Ways = new()
            {
                new OsmWay
                {
                    Id = 1,
                    Tags = new() { ["natural"] = "water" },
                    Geometry = new[]
                    {
                        new[] { 55.0065, 37.001 }, new[] { 55.0065, 37.003 },
                        new[] { 55.0055, 37.003 }, new[] { 55.0055, 37.001 },
                        // последняя точка НЕ равна первой — тест замыкания
                    },
                },
            },
        };
        var waterRes = OsmMeshBuilder.Build(waterOsm, gridW, frameW);
        Check("вода: незамкнутый way строится", waterRes.WaterCount, 1, 0.1);

        // --- вода выше ландшафта: уровень воды > уровня landuse ---
        Check("слои: вода выше landuse",
            OsmMeshBuilder.WaterLiftLevel > OsmMeshBuilder.LanduseLiftLevel
                ? 1 : 0, 1, 0.1);

        // --- купол и пирамида на 8-угольной ротонде (раньше требовался
        //     строго 4-угольник и крыша молча становилась плоской) ---
        double MaxYOf(OsmData od)
        {
            var r = OsmMeshBuilder.Build(od, gridW, frameW);
            // v0.40: пикерные буферы собираются только при CollectPicks —
            // для высоты крыши годится любой из мешей (порядок не важен)
            var va = VertArray(r.BuildingsPick ?? r.Buildings);
            float m = float.MinValue;
            foreach (var v in va) m = Math.Max(m, v.Y);
            return m;
        }
        var rot = new List<double[]>();
        for (int i = 0; i <= 8; i++)
        {
            double a = i / 8.0 * 2 * Math.PI;
            rot.Add(new[] { 55.0060 + 0.0018 * Math.Sin(a),
                            37.0020 + 0.0026 * Math.Cos(a) });
        }
        var rotOsm = new OsmData
        {
            Ways = new()
            {
                new OsmWay
                {
                    Id = 1,
                    Tags = new()
                    {
                        ["building"] = "yes",
                        ["height"] = "20",
                        ["roof:shape"] = "dome",
                    },
                    Geometry = rot.ToArray(),
                },
            },
        };
        // topY = 20 - 1 = 19; купол должен подняться заметно выше конька стен.
        Check("купол: 8-угольник не плоский", MaxYOf(rotOsm) > 20.0 ? 1 : 0,
            1, 0.1);
        var rotOsm2 = new OsmData
        {
            Ways = new()
            {
                new OsmWay
                {
                    Id = 2,
                    Tags = new()
                    {
                        ["building"] = "yes",
                        ["height"] = "20",
                        ["roof:shape"] = "pyramid",
                    },
                    Geometry = rot.ToArray(),
                },
            },
        };
        Check("пирамида: 8-угольник не плоский", MaxYOf(rotOsm2) > 20.0 ? 1 : 0,
            1, 0.1);

        // Ф3: меши POI всех категорий собираются (1 поверхность, вершины).
        foreach (string cat in PoiMesh.Categories)
        {
            var m = PoiMesh.Bake(cat);
            bool okM = m != null && m.GetSurfaceCount() == 1 &&
                       m.GetFaces().Length > 0;
            GD.Print($"[selftest] {(okM ? "OK  " : "FAIL")} poi-mesh {cat}: " +
                     $"поверхностей={m?.GetSurfaceCount() ?? 0}, " +
                     $"треугольников={(m != null ? m.GetFaces().Length / 3 : 0)}");
            if (!okM) fails++;
        }
        Check("ManMadeSpec.ParseHeight '12'", ManMadeSpec.ParseHeight(
            new Dictionary<string, string> { { "height", "12" } }, 5f), 12f, 0.1);

        // Ф4: крыши round/gambrel, дороги width/driveway/wood, барьеры.
        CheckTag("roof:shape round", BuildingSpec.Parse(
            new Dictionary<string, string> { { "roof:shape", "round" } },
            def).Shape == BuildingSpec.RoofShape.Round ? new Color(0, 1, 0)
            : new Color(1, 0, 0), new Color(0, 1, 0));
        CheckTag("roof:shape gambrel", BuildingSpec.Parse(
            new Dictionary<string, string> { { "roof:shape", "gambrel" } },
            def).Shape == BuildingSpec.RoofShape.Gambrel
            ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        var rsW = RoadSpec.Parse(
            new Dictionary<string, string> { { "width", "6" } }, "residential");
        Check("RoadSpec width=6 → 6.0", rsW.FullWidth, 6.0, 0.1);
        var rsD = RoadSpec.Parse(new Dictionary<string, string>
        {
            { "highway", "service" }, { "service", "driveway" },
            { "width", "5" },
        }, "service");
        Check("RoadSpec driveway → 3.0", rsD.FullWidth, 3.0, 0.1);
        var rsIn = RoadSpec.Parse(new Dictionary<string, string>
        {
            { "highway", "service" }, { "incline", "up" }, { "layer", "-1" },
        }, "service");
        CheckTag("RoadSpec incline+layer", rsIn.InclineSm && rsIn.Layer == -1
            ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        CheckTag("BarrierSpec barrier:material=corrugated_metal → metal",
            BarrierSpec.Parse(new Dictionary<string, string>
            {
                { "barrier", "wall" },
                { "barrier:material", "corrugated_metal" },
            }).MatKey == "metal" ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        CheckTag("BarrierSpec fence_type=chain → Steel",
            BarrierSpec.Parse(new Dictionary<string, string>
            {
                { "barrier", "fence" }, { "fence_type", "chain" },
            }).Color.R > 0.3f ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        var rsSurf = RoadSpec.Parse(
            new Dictionary<string, string> { { "surface", "wood" } }, "track");
        CheckTag("RoadSpec surface=wood → wood",
            rsSurf.SurfaceKey == "wood" ? new Color(0, 1, 0)
            : new Color(1, 0, 0), new Color(0, 1, 0));
        var bsChain = BarrierSpec.Parse(new Dictionary<string, string>
        {
            { "barrier", "fence" }, { "fence_type", "chain_link" },
        });
        CheckTag("BarrierSpec chain_link → chainlink",
            bsChain.MatKey == "chainlink" ? new Color(0, 1, 0)
            : new Color(1, 0, 0), new Color(0, 1, 0));
        var bsSea = BarrierSpec.Parse(new Dictionary<string, string>
        {
            { "barrier", "wall" }, { "wall", "seawall" },
        });
        CheckTag("BarrierSpec wall=seawall → stone",
            bsSea.MatKey == "stone" ? new Color(0, 1, 0)
            : new Color(1, 0, 0), new Color(0, 1, 0));
        var bsMetal = BarrierSpec.Parse(new Dictionary<string, string>
        {
            { "barrier", "fence" }, { "fence_type", "metal" },
        });
        CheckTag("BarrierSpec fence_type=metal → Steel",
            bsMetal.Color.R > 0.3f && bsMetal.Color.G > 0.3f &&
            bsMetal.Color.B > 0.3f ? new Color(0, 1, 0)
            : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф5: нормализация пути кеша сцены.
        CheckTag("NormSceneDir «1» → дефолт",
            NormSceneDir("1") == "res://.cache/scene"
                ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        CheckTag("NormSceneDir относительный → res://",
            NormSceneDir("foo/bar") == "res://foo/bar"
                ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        CheckTag("NormSceneDir res:// как есть",
            NormSceneDir("res://x") == "res://x"
                ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));

        // Ф10.7 (v0.43): фото-витражи окон и текстурная пена уреза моря
        var glassSpec = BuildingSpec.Parse(new Dictionary<string, string>
        {
            { "building", "commercial" }, { "building:material", "glass" },
        }, Colors.White);
        int gStyle = OsmMeshBuilder.SelectWindowPhotoStyle(glassSpec, 5, 12345L);
        CheckTag("Ф10.7: glass-фасад → photo1/photo2",
            (gStyle == 1 || gStyle == 2) ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        var pMat1 = OsmMeshBuilder.WindowPhotoMat("buildingwindow/photo1");
        var pMat2 = OsmMeshBuilder.WindowPhotoMat("buildingwindow/photo2");
        CheckTag("Ф10.7: WindowPhotoMat photo1+photo2 загружены",
            (pMat1 != null && pMat2 != null) ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        var fMat = OsmMeshBuilder.FoamMat() as ShaderMaterial;
        CheckTag("Ф10.7: FoamMat с текстурой foam_tex",
            (fMat != null && fMat.GetShaderParameter("foam_tex").VariantType != Variant.Type.Nil)
                ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        // Синтетический склон берег/море: x<50 суша (+1 м), x>50 море (-1 м)
        var coastGrid = new TerrainData
        {
            W = 21, H = 21, StepX = 5f, StepZ = 5f,
            Heights = new float[21 * 21],
        };
        for (int gz = 0; gz < 21; gz++)
            for (int gx = 0; gx < 21; gx++)
                coastGrid.Heights[gz * 21 + gx] = gx < 10 ? 0.6f : (gx == 10 ? 0.0f : -0.8f);
        var coastRing = new List<P2>
        {
            new(50, 10), new(50, 90), new(100, 90), new(100, 10),
        };
        int foamCount = OsmMeshBuilder.CountCoastFoamSegments(coastRing, coastGrid, 0.15f);
        CheckTag("Ф10.7: EmitCoastProps строит пену на урезе и пропускает рамку",
            foamCount == 1 ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));

        // v0.43.1: ParseSceneCounts — HUD-счётчики из meta.json при
        // GOR_SCENE_LOAD (osmMeshes недоступен) + совместимость с кешем v1.
        var metaV2 = JsonDocument.Parse(
            "{\"version\":2,\"vertices\":5921451,\"counts\":{" +
            "\"buildings\":4330,\"roads\":963,\"water\":40," +
            "\"landuse\":214,\"labels\":6}}").RootElement;
        var sc = ParseSceneCounts(metaV2);
        Check("HUD из кеша: counts здания", sc?.Buildings ?? -1, 4330, 0.1);
        Check("HUD из кеша: counts подписи", sc?.Labels ?? -1, 6, 0.1);
        Check("HUD из кеша: vertices, млн", (sc?.Vertices ?? -1) / 1000000.0, 5.92, 0.01);
        var metaV1 = JsonDocument.Parse(
            "{\"version\":1,\"vertices\":100,\"summary\":\"x\"}").RootElement;
        Check("HUD из кеша: v1 без counts → null",
            ParseSceneCounts(metaV1) == null ? 1 : 0, 1, 0.1);
        // Ф10.1 (v0.44): аэродром — AerowaySpec, ВПП, рулёжки, helipad, стоянки
        var awRwy = AerowaySpec.Parse(new Dictionary<string, string>
        {
            { "aeroway", "runway" }, { "width", "60" }, { "surface", "concrete" }, { "ref", "08C/26C" },
        });
        var awNums = AerowaySpec.ParseRunwayNumbers(awRwy.Ref);
        CheckTag("Ф10.1: AerowaySpec runway 60m concrete 08C/26C",
            (awRwy.Kind == AerowaySpec.Kind.Runway && MathF.Abs(awRwy.Width - 60f) < 0.01f &&
             awRwy.SurfaceKey == "concrete" && awNums.A == "08C" && awNums.B == "26C")
                ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        var awTax = AerowaySpec.Parse(new Dictionary<string, string>
        {
            { "aeroway", "taxiway" },
        });
        CheckTag("Ф10.1: AerowaySpec taxiway дефолт 25 м",
            (awTax.Kind == AerowaySpec.Kind.Taxiway && MathF.Abs(awTax.Width - 25f) < 0.01f)
                ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        var awHeli = AerowaySpec.Parse(new Dictionary<string, string> { { "aeroway", "helipad" } });
        var awPark = AerowaySpec.Parse(new Dictionary<string, string> { { "aeroway", "parking_position" } });
        CheckTag("Ф10.1: AerowaySpec helipad (15 м) + parking_position",
            (awHeli.Kind == AerowaySpec.Kind.Helipad && MathF.Abs(awHeli.Width - 15f) < 0.01f &&
             awPark.Kind == AerowaySpec.Kind.ParkingPosition)
                ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        // Синтетический мини-аэродром: ВПП + helipad + parking_position
        var awOsm = new OsmData();
        var awFrame = new OsmGeoFrame { West = 38.20, North = 46.71, Scale = Math.Cos(46.705 * Math.PI / 180.0) };
        awOsm.Ways.Add(new OsmWay
        {
            Id = 90001,
            Tags = new Dictionary<string, string>
            {
                { "aeroway", "runway" }, { "width", "60" }, { "ref", "08/26" },
            },
            Geometry = new[]
            {
                new[] { 46.705, 38.202 },
                new[] { 46.705, 38.218 },
            },
        });
        awOsm.Nodes.Add(new OsmNode
        {
            Id = 90002, Lat = 46.707, Lon = 38.210,
            Tags = new Dictionary<string, string> { { "aeroway", "helipad" } },
        });
        awOsm.Nodes.Add(new OsmNode
        {
            Id = 90003, Lat = 46.707, Lon = 38.212,
            Tags = new Dictionary<string, string> { { "aeroway", "parking_position" } },
        });
        var awGrid = new TerrainData { W = 26, H = 26, StepX = 60f, StepZ = 60f, Heights = new float[26 * 26] };
        var awRes = OsmMeshBuilder.Build(awOsm, awGrid, awFrame);
        CheckTag("Ф10.1: Build синтетического аэродрома (аэро=3 + меш дорог)",
            (awRes.AerowayCount == 3 && awRes.Vertices > 0)
                ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));

        // v0.45.0 (Ф10.2): ClassifyAreaRel — роли мультиполигонов.
        void CheckKind(string name, OsmMeshBuilder.AreaRelKind got,
            OsmMeshBuilder.AreaRelKind want)
        {
            bool ok = got == want;
            GD.Print($"[selftest] {(ok ? "OK  " : "FAIL")} {name}: {got} " +
                     $"(ожидалось {want})");
            if (!ok) fails++;
        }
        CheckKind("Ф10.2: МП amenity=parking → Parking",
            OsmMeshBuilder.ClassifyAreaRel(new Dictionary<string, string>
                { ["amenity"] = "parking" }), OsmMeshBuilder.AreaRelKind.Parking);
        CheckKind("Ф10.2: МП подземная парковка → None",
            OsmMeshBuilder.ClassifyAreaRel(new Dictionary<string, string>
                { ["amenity"] = "parking", ["location"] = "underground" }),
            OsmMeshBuilder.AreaRelKind.None);
        CheckKind("Ф10.2: МП area:highway=pedestrian → Paving",
            OsmMeshBuilder.ClassifyAreaRel(new Dictionary<string, string>
                { ["area:highway"] = "pedestrian" }), OsmMeshBuilder.AreaRelKind.Paving);
        CheckKind("Ф10.2: МП aeroway=apron → Aeroway",
            OsmMeshBuilder.ClassifyAreaRel(new Dictionary<string, string>
                { ["aeroway"] = "apron" }), OsmMeshBuilder.AreaRelKind.Aeroway);
        CheckKind("Ф10.2: МП natural=beach → Landuse (фото-песок)",
            OsmMeshBuilder.ClassifyAreaRel(new Dictionary<string, string>
                { ["natural"] = "beach" }), OsmMeshBuilder.AreaRelKind.Landuse);
        CheckKind("Ф10.2: МП place=square → None",
            OsmMeshBuilder.ClassifyAreaRel(new Dictionary<string, string>
                { ["place"] = "square" }), OsmMeshBuilder.AreaRelKind.None);
        CheckKind("Ф10.2: МП building приоритетнее parking → Building",
            OsmMeshBuilder.ClassifyAreaRel(new Dictionary<string, string>
                { ["building"] = "yes", ["amenity"] = "parking" }),
            OsmMeshBuilder.AreaRelKind.Building);
        CheckKind("Ф16.4/WP-B: МП landuse=industrial → Landuse (подложка)",
            OsmMeshBuilder.ClassifyAreaRel(new Dictionary<string, string>
                { ["landuse"] = "industrial" }), OsmMeshBuilder.AreaRelKind.Landuse);

        // Ф10.8 (v0.46): пресеты времени суток (GOR_TIME=dusk|night) и витрины
        CheckTag("Ф10.8: ParseTimePreset dusk → Dusk",
            GfxEnvironment.ParseTimePreset("dusk", false) == GfxEnvironment.TimePreset.Dusk
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        CheckTag("Ф10.8: ParseTimePreset night + 23 → Night",
            (GfxEnvironment.ParseTimePreset("night", false) == GfxEnvironment.TimePreset.Night &&
             GfxEnvironment.ParseTimePreset("23", false) == GfxEnvironment.TimePreset.Night &&
             GfxEnvironment.ParseTimePreset("15", false) == GfxEnvironment.TimePreset.Day)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        var (duskEnv, duskSun) = GfxEnvironment.BuildPreset(
            GfxEnvironment.TimePreset.Dusk, "aces", true);
        CheckTag("Ф10.8: Dusk-пресет — низкое тёплое солнце (R>B, elev<15)",
            (duskSun.LightColor.R > duskSun.LightColor.B &&
             MathF.Abs(duskSun.RotationDegrees.X) < 15f &&
             duskEnv.Sky?.SkyMaterial is ProceduralSkyMaterial)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        duskSun.Free();
        CheckTag("Ф10.8: IsShopfrontBuilding (shop/retail/cafe vs house)",
            (OsmMeshBuilder.IsShopfrontBuilding(new Dictionary<string, string> { { "shop", "supermarket" } }) &&
             OsmMeshBuilder.IsShopfrontBuilding(new Dictionary<string, string> { { "building", "retail" } }) &&
             !OsmMeshBuilder.IsShopfrontBuilding(new Dictionary<string, string> { { "building", "house" } }))
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        CheckTag("Ф10.8: ShopfrontMat загружается",
            OsmMeshBuilder.ShopfrontMat() != null
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // v0.47 (Ф10.4): restriction-знаки (заявка №6)
        CheckTag("Ф10.4: RestrictionTexFor no_* значения",
            (OsmMeshBuilder.RestrictionTexFor("no_u_turn") == "sign_no_u_turn.png" &&
             OsmMeshBuilder.RestrictionTexFor("no_left_turn") == "sign_no_left_turn.png" &&
             OsmMeshBuilder.RestrictionTexFor("no_straight_on") == "sign_no_straight_on.png" &&
             OsmMeshBuilder.RestrictionTexFor("no_right_turn") == "sign_no_right_turn.png")
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        CheckTag("Ф10.4: RestrictionTexFor only_* и незнакомое → null",
            (OsmMeshBuilder.RestrictionTexFor("only_straight_on") == "sign_only_straight_on.png" &&
             OsmMeshBuilder.RestrictionTexFor("only_left_turn") == "sign_only_left_turn.png" &&
             OsmMeshBuilder.RestrictionTexFor("no_entry") == null &&
             OsmMeshBuilder.RestrictionTexFor(null) == null)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        CheckTag("Ф10.4: таблички знаков поставлены (7 png)",
            (Godot.FileAccess.FileExists("res://props/infra/sign_parking/sign_no_u_turn.png") &&
             Godot.FileAccess.FileExists("res://props/infra/sign_parking/sign_no_left_turn.png") &&
             Godot.FileAccess.FileExists("res://props/infra/sign_parking/sign_no_straight_on.png") &&
             Godot.FileAccess.FileExists("res://props/infra/sign_parking/sign_no_right_turn.png") &&
             Godot.FileAccess.FileExists("res://props/infra/sign_parking/sign_only_straight_on.png") &&
             Godot.FileAccess.FileExists("res://props/infra/sign_parking/sign_only_left_turn.png") &&
             Godot.FileAccess.FileExists("res://props/infra/sign_parking/sign_only_right_turn.png"))
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // v0.47 (Ф10.3): мебель/сервис по тегам (заявка №6)
        CheckTag("Ф10.3: BearingYaw 0/90/180 (север/восток/юг)",
            (Mathf.IsEqualApprox(OsmMeshBuilder.BearingYaw(0f), Mathf.Pi) &&
             Mathf.IsEqualApprox(OsmMeshBuilder.BearingYaw(90f), Mathf.Pi / 2f) &&
             Mathf.IsEqualApprox(OsmMeshBuilder.BearingYaw(180f), 0f))
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        CheckTag("Ф10.3: PlaygroundModel теги → модели",
            (OsmMeshBuilder.PlaygroundModel("swing") == "play/swing" &&
             OsmMeshBuilder.PlaygroundModel("slide") == "play/slide" &&
             OsmMeshBuilder.PlaygroundModel("sandpit") == "play/sandpit" &&
             OsmMeshBuilder.PlaygroundModel("springy") == "play/springy" &&
             OsmMeshBuilder.PlaygroundModel("cushion") == "play/cushion" &&
             OsmMeshBuilder.PlaygroundModel("structure") == "play/structure_multi" &&
             OsmMeshBuilder.PlaygroundModel("seesaw") == null)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        CheckTag("Ф10.3: модели заявки №6 поставлены",
            (Godot.FileAccess.FileExists("res://props/infra/vending_machine/vending_machine.obj") &&
             Godot.FileAccess.FileExists("res://props/play/sandpit/sandpit.obj") &&
             Godot.FileAccess.FileExists("res://props/play/springy/springy.obj") &&
             Godot.FileAccess.FileExists("res://props/play/cushion/cushion.obj") &&
             Godot.FileAccess.FileExists("res://props/play/structure_multi/structure_multi.obj") &&
             Godot.FileAccess.FileExists("res://props/park/guidepost/guidepost.obj") &&
             Godot.FileAccess.FileExists("res://props/park/horizontal_bar/horizontal_bar.obj"))
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф10.9 (v0.48): MultiMesh-инстансинг OBJ-пропов (деревья, скамейки, гидранты, знаки)
        var objBenchMesh = OsmMeshBuilder.GetOrBuildObjArrayMesh("bench");
        CheckTag("Ф10.9: GetOrBuildObjArrayMesh(bench) строит ArrayMesh",
            (objBenchMesh != null && objBenchMesh.GetSurfaceCount() > 0)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        var objTreeBase = OsmMeshBuilder.GetOrBuildObjArrayMesh("trees/deciduous", null, "foliage", false);
        var objTreeLeaf = OsmMeshBuilder.GetOrBuildObjArrayMesh("trees/deciduous", null, "foliage", true);
        CheckTag("Ф10.9: разделение дерева на ствол (base) и крону (foliage)",
            (objTreeBase != null && objTreeLeaf != null &&
             objTreeBase.GetSurfaceCount() > 0 && objTreeLeaf.GetSurfaceCount() > 0)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        var objSignTex = OsmMeshBuilder.GetOrBuildObjArrayMesh("infra/sign_parking", "sign_no_u_turn.png");
        CheckTag("Ф10.9: GetOrBuildObjArrayMesh с @tex (restriction-знак)",
            (objSignTex != null && objSignTex.GetSurfaceCount() > 0)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        var instOsm = new OsmData();
        instOsm.Nodes.Add(new OsmNode
        {
            Id = 91001, Lat = 46.705, Lon = 38.208,
            Tags = new Dictionary<string, string> { { "amenity", "bench" } },
        });
        instOsm.Nodes.Add(new OsmNode
        {
            Id = 91002, Lat = 46.7055, Lon = 38.2085,
            Tags = new Dictionary<string, string> { { "amenity", "bench" } },
        });
        instOsm.Nodes.Add(new OsmNode
        {
            Id = 91003, Lat = 46.706, Lon = 38.209,
            Tags = new Dictionary<string, string> { { "natural", "tree" } },
        });
        var instRes = OsmMeshBuilder.Build(instOsm, awGrid, awFrame);
        CheckTag("Ф10.9: Build инстансит 2 bench + 1 tree в MultiMesh (Poi) без раздутия barAcc",
            (instRes.InstancedPropCount >= 3 && instRes.Poi.Count >= 2 && instRes.Vertices == 0)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф10.5 (v0.49): лежачие полицейские (traffic_calming)
        var humpOsm = new OsmData();
        humpOsm.Nodes.Add(new OsmNode
        {
            Id = 92001, Lat = 46.710, Lon = 38.210,
            Tags = new Dictionary<string, string> { { "traffic_calming", "bump" } },
        });
        humpOsm.Nodes.Add(new OsmNode { Id = 92002, Lat = 46.711, Lon = 38.210 });
        humpOsm.Ways.Add(new OsmWay
        {
            Id = 92100,
            NodeIds = new long[] { 92001, 92002 },
            Geometry = new[] { new[] { 46.710, 38.210 }, new[] { 46.711, 38.210 } },
            Tags = new Dictionary<string, string> { { "highway", "residential" } },
        });
        humpOsm.Nodes.Add(new OsmNode
        {
            Id = 92003, Lat = 46.712, Lon = 38.212,
            Tags = new Dictionary<string, string> { { "traffic_calming", "hump" } },
        });
        var humpRes = OsmMeshBuilder.Build(humpOsm, awGrid, awFrame);
        CheckTag("Ф10.5: traffic_calming на дороге → хамп, вне дороги → скип",
            (humpRes.HumpCount == 1 && humpRes.HumpSkipped == 1)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф10.6 + Ф10.10 (v0.50): пачка точности + UI-слой данных OsmInfoPanel
        float cd = OsmMeshBuilder.ParseCrownDiameter(
            new Dictionary<string, string> { { "diameter_crown", "8.5 m" } });
        CheckTag("Ф10.6: ParseCrownDiameter '8.5 m' → 8.5",
            MathF.Abs(cd - 8.5f) < 0.01f ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        var accOsm = new OsmData();
        accOsm.Nodes.Add(new OsmNode
        {
            Id = 92001, Lat = 46.705, Lon = 38.208,
            Tags = new Dictionary<string, string>
            {
                { "emergency", "fire_hydrant" }, { "fire_hydrant:type", "underground" },
            },
        });
        accOsm.Nodes.Add(new OsmNode
        {
            Id = 92002, Lat = 46.7052, Lon = 38.2082,
            Tags = new Dictionary<string, string>
            {
                { "highway", "crossing" }, { "tactile_paving", "yes" }, { "crossing:island", "yes" },
            },
        });
        accOsm.Nodes.Add(new OsmNode
        {
            Id = 92003, Lat = 46.7054, Lon = 38.2084,
            Tags = new Dictionary<string, string>
            {
                { "seamark:type", "buoy_lateral" }, { "seamark:buoy_lateral:colour", "red" },
            },
        });
        var accRes = OsmMeshBuilder.Build(accOsm, awGrid, awFrame);
        CheckTag("Ф10.6: подземный гидрант (ПГ-люк) считается и строится",
            accRes.UndergroundHydrantCount == 1 ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        CheckTag("Ф10.6: переход с tactile_paving + crossing:island",
            (accRes.TactileCount == 1 && accRes.IslandCrossingCount == 1)
                ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        CheckTag("Ф10.6: seamark буй lateral строится",
            accRes.SeamarkCount == 1 ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        var det = OsmInfoPanel.ExtractDetails(new Dictionary<string, string>
        {
            { "addr:city", "Ейск" }, { "addr:street", "ул. Ленина" },
            { "addr:housenumber", "42" }, { "opening_hours", "Mo-Fr 09:00-18:00" },
            { "contact:phone", "+7 86132 2-00-00" }, { "website", "yeysk.example.ru" },
        });
        CheckTag("Ф10.10: OsmInfoPanel.ExtractDetails (адрес + часы + телефон + https)",
            (det.Address == "Ейск, ул. Ленина, 42" &&
             det.Hours == "Mo-Fr 09:00-18:00" &&
             det.Phone == "+7 86132 2-00-00" &&
             det.Website == "https://yeysk.example.ru")
                ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        var detEmpty = OsmInfoPanel.ExtractDetails(new Dictionary<string, string> { { "building", "yes" } });
        CheckTag("Ф10.10: OsmInfoPanel.ExtractDetails пустой на голом building=yes",
            (detEmpty.Address == "" && detEmpty.Hours == "" && detEmpty.Phone == "" && detEmpty.Website == "")
                ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));

        // Ф11.1 + Ф11.2 (v0.51): Москва-Сити — высотки, составные материалы, kerb, subway, tartan, granite
        var bComp = BuildingSpec.Parse(new Dictionary<string, string>
        {
            { "building", "commercial" }, { "height", "374" },
            { "building:material", "cement_block;glass" }, { "roof:shape", "round_skillion" },
        }, Colors.White);
        CheckTag("Ф11.1: высотка 374 м + составной материал + round_skillion",
            (MathF.Abs(bComp.Height - 374f) < 0.01f &&
             bComp.WallMatKey == "cement_block" &&
             bComp.Shape == BuildingSpec.RoofShape.Round)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        var bKerb = BarrierSpec.Parse(new Dictionary<string, string>
        {
            { "barrier", "kerb" }, { "material", "granite" },
        });
        CheckTag("Ф11.2: barrier=kerb + material=granite → Solid 0.16 м granite",
            (bKerb.Kind == BarrierSpec.Kind.Solid && MathF.Abs(bKerb.Height - 0.16f) < 0.01f &&
             bKerb.MatKey == "granite")
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        var bBoll = BarrierSpec.Parse(new Dictionary<string, string> { { "barrier", "bollard" } });
        var bYes = BarrierSpec.Parse(new Dictionary<string, string> { { "barrier", "yes" } });
        CheckTag("Ф11.2: линейные barrier=bollard и barrier=yes поддержаны",
            (bBoll.Kind == BarrierSpec.Kind.Rail && bYes.Kind == BarrierSpec.Kind.Solid)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        var rwSubTun = RailwaySpec.Parse(new Dictionary<string, string>
        {
            { "railway", "subway" }, { "tunnel", "yes" },
        });
        var rwSubSurf = RailwaySpec.Parse(new Dictionary<string, string>
        {
            { "railway", "subway" }, { "bridge", "yes" }, { "layer", "1" },
        });
        CheckTag("Ф11.2: railway=subway подземный → Ignore, наземный → Rail",
            (rwSubTun.Kind == RailwaySpec.Kind.Ignore && rwSubSurf.Kind == RailwaySpec.Kind.Rail)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        var rwProp = RailwaySpec.Parse(new Dictionary<string, string> { { "railway", "proposed" } });
        var rwAband = RailwaySpec.Parse(new Dictionary<string, string> { { "railway", "abandoned" } });
        CheckTag("Ф11.2: railway=proposed → Ignore, abandoned → Disused",
            (rwProp.Kind == RailwaySpec.Kind.Ignore && rwAband.Kind == RailwaySpec.Kind.Disused)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        var rTartan = RoadSpec.Parse(new Dictionary<string, string>
        {
            { "highway", "footway" }, { "surface", "tartan" },
        }, "footway");
        var rGp = RoadSpec.Parse(new Dictionary<string, string>
        {
            { "highway", "service" }, { "surface", "grass_paver" },
        }, "service");
        CheckTag("Ф11.2: surface=tartan и grass_paver распознаны",
            (rTartan.SurfaceColor.R > 0.6f && rGp.SurfaceKey == "grass_paver")
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф11.1/11.2/11.4/11.5 (v0.52): Заявка №7 — текстуры и 5 моделей мегаполиса
        var bKerbDef = BarrierSpec.Parse(new Dictionary<string, string> { { "barrier", "kerb" } });
        CheckTag("Ф11.2 (v0.52): barrier=kerb → kerb, surface=tartan → tartan",
            (bKerbDef.MatKey == "kerb" && rTartan.SurfaceKey == "tartan")
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        bool matsV52 =
            ResourceLoader.Load<Material>("res://materials/buildingwall/curtain_wall.tres") != null &&
            ResourceLoader.Load<Material>("res://materials/roadsurface/tartan.tres") != null &&
            ResourceLoader.Load<Material>("res://materials/barriersurface/kerb.tres") != null &&
            ResourceLoader.Load<Material>("res://materials/barriersurface/granite.tres") != null;
        CheckTag("Ф11.1/11.2 (v0.52): материалы curtain_wall/tartan/kerb/granite загружаются",
            matsV52 ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        string[] modelsV52 =
        {
            "infra/subway_entrance", "infra/ventilation_shaft",
            "infra/parking_entrance", "infra/info_map", "infra/video_wall",
        };
        bool objsV52 = true;
        foreach (var mk in modelsV52)
            if (ObjLoader.Get(mk) == null) objsV52 = false;
        CheckTag("Ф11.4/11.5 (v0.52): все 5 OBJ-моделей Заявки №7 загружены",
            objsV52 ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        var osmV52 = new OsmData();
        osmV52.Nodes.Add(new OsmNode { Id = 95201, Lat = 46.7051, Lon = 38.2081, Tags = new() { { "railway", "subway_entrance" } } });
        osmV52.Nodes.Add(new OsmNode { Id = 95202, Lat = 46.7052, Lon = 38.2082, Tags = new() { { "man_made", "ventilation_shaft" } } });
        osmV52.Nodes.Add(new OsmNode { Id = 95203, Lat = 46.7053, Lon = 38.2083, Tags = new() { { "amenity", "parking_entrance" } } });
        osmV52.Nodes.Add(new OsmNode { Id = 95204, Lat = 46.7054, Lon = 38.2084, Tags = new() { { "information", "map" } } });
        osmV52.Nodes.Add(new OsmNode { Id = 95205, Lat = 46.7055, Lon = 38.2085, Tags = new() { { "man_made", "video_wall" } } });
        var resV52 = OsmMeshBuilder.Build(osmV52, awGrid, awFrame);
        var namesV52 = new HashSet<string>();
        foreach (var pg in resV52.Poi) namesV52.Add(pg.Name);
        bool allPlacedV52 =
            namesV52.Contains("obj_infra_subway_entrance") &&
            namesV52.Contains("obj_infra_ventilation_shaft") &&
            namesV52.Contains("obj_infra_parking_entrance") &&
            namesV52.Contains("obj_infra_info_map") &&
            namesV52.Contains("obj_infra_video_wall");
        CheckTag("Ф11.4/11.5 (v0.52): Build создаёт MultiMesh для всех 5 пропов Заявки №7",
            allPlacedV52 ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф11.3 (v0.53): эстакады по layer=1/2, опоры > 25 м, man_made=bridge, tunnel=building_passage
        bool brClearOk =
            MathF.Abs(OsmMeshBuilder.BridgeClearance(0) - 1.8f) < 0.01f &&
            MathF.Abs(OsmMeshBuilder.BridgeClearance(1) - 5.5f) < 0.01f &&
            MathF.Abs(OsmMeshBuilder.BridgeClearance(2) - 11.0f) < 0.01f &&
            MathF.Abs(OsmMeshBuilder.BridgeClearance(3) - 16.5f) < 0.01f;
        CheckTag("Ф11.3: BridgeClearance(0/1/2/3) → 1.8 / 5.5 / 11.0 / 16.5 м",
            brClearOk ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        CheckTag("Ф11.3: ClassifyAreaRel(man_made=bridge) → AreaRelKind.Bridge",
            OsmMeshBuilder.ClassifyAreaRel(new Dictionary<string, string> { { "man_made", "bridge" } })
                == OsmMeshBuilder.AreaRelKind.Bridge
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        var brOsm = new OsmData();
        brOsm.Ways.Add(new OsmWay
        {
            Id = 95301,
            Geometry = new[] { new[] { 46.7050, 38.2080 }, new[] { 46.7058, 38.2080 } }, // ~89 м
            Tags = new() { { "highway", "trunk" }, { "bridge", "viaduct" }, { "layer", "2" } },
        });
        brOsm.Ways.Add(new OsmWay
        {
            Id = 95302,
            Geometry = new[]
            {
                new[] { 46.7060, 38.2080 }, new[] { 46.7060, 38.2085 },
                new[] { 46.7062, 38.2085 }, new[] { 46.7062, 38.2080 },
                new[] { 46.7060, 38.2080 },
            },
            Tags = new() { { "man_made", "bridge" }, { "layer", "1" } },
        });
        brOsm.Ways.Add(new OsmWay
        {
            Id = 95303,
            Geometry = new[] { new[] { 46.7052, 38.2082 }, new[] { 46.7054, 38.2082 } },
            Tags = new() { { "highway", "service" }, { "tunnel", "building_passage" } },
        });
        var brRes = OsmMeshBuilder.Build(brOsm, awGrid, awFrame);
        CheckTag("Ф11.3: эстакада > 25 м строит опоры (BridgePiers >= 2) и мост",
            (brRes.Bridges == 1 && brRes.BridgePiers >= 2)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        CheckTag("Ф11.3: полигон man_made=bridge строится, tunnel=building_passage пропускается",
            (brRes.BridgePolygons == 1 && brRes.TunnelsSkipped == 1)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф16.1 (v0.69): отложенный билд — паритет sync vs defer+CommitPending
        int SurfCountOf(ArrayMesh m) => m?.GetSurfaceCount() ?? 0;
        var d16Osm = new OsmData();
        d16Osm.Ways.Add(new OsmWay
        {
            Id = 160101,
            Geometry = new[] { new[] { 46.7050, 38.2078 }, new[] { 46.7050, 38.2084 },
                new[] { 46.7056, 38.2084 }, new[] { 46.7056, 38.2078 },
                new[] { 46.7050, 38.2078 } },
            Tags = new Dictionary<string, string>
                { { "building", "yes" }, { "height", "9" } },
        });
        d16Osm.Ways.Add(new OsmWay
        {
            Id = 160102,
            Geometry = new[] { new[] { 46.7048, 38.2075 }, new[] { 46.7068, 38.2090 } },
            Tags = new Dictionary<string, string>
                { { "highway", "primary" }, { "lanes", "2" } },
        });
        d16Osm.Nodes.Add(new OsmNode
        {
            Id = 160103, Lat = 46.7055, Lon = 38.2085,
            Tags = new Dictionary<string, string> { { "natural", "tree" } },
        });
        d16Osm.Nodes.Add(new OsmNode
        {
            Id = 160104, Lat = 46.7058, Lon = 38.2082,
            Tags = new Dictionary<string, string> { { "amenity", "bench" } },
        });
        var syncRes16 = OsmMeshBuilder.Build(d16Osm, awGrid, awFrame);
        var defRes16 = OsmMeshBuilder.Build(d16Osm, awGrid, awFrame, defer: true);
        OsmMeshBuilder.CommitPending(defRes16);
        CheckTag("Ф16.1: defer+CommitPending == sync (вершины/счётчики/поверхности/POI)",
            (defRes16.Vertices == syncRes16.Vertices &&
             defRes16.BuildingCount == syncRes16.BuildingCount &&
             defRes16.RoadCount == syncRes16.RoadCount &&
             defRes16.InstancedPropCount == syncRes16.InstancedPropCount &&
             defRes16.Poi.Count == syncRes16.Poi.Count &&
             defRes16.Poi.All(p => p.Mesh != null) &&
             SurfCountOf(defRes16.Buildings) == SurfCountOf(syncRes16.Buildings) &&
             SurfCountOf(defRes16.Roads) == SurfCountOf(syncRes16.Roads))
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф16.1: кеш сцены v3 — бинарная сериализация roundtrip (данные)
        string v3DirG = ProjectSettings.GlobalizePath("res://.cache/selftest_v3");
        try { Directory.Delete(v3DirG, true); } catch { }
        Directory.CreateDirectory(v3DirG);
        var (v3Meta, v3MeshW, v3PoiW) = BuildV3SceneMeta(
            "res://.cache/selftest_v3", defRes16, null, null, false);
        WriteV3Binaries(v3DirG, v3MeshW, v3PoiW);
        File.WriteAllText(Path.Combine(v3DirG, "meta.json"),
            JsonSerializer.Serialize(v3Meta));
        int binMeshN = 0;
        foreach (var f in Directory.GetFiles(v3DirG, "mesh_*.bin"))
            using (var br = new BinaryReader(File.OpenRead(f)))
                if (ReadSurfBufs(br).Length > 0) binMeshN++;
        int binPoiN = 0, binXfN = 0;
        foreach (var f in Directory.GetFiles(v3DirG, "poi_*.bin"))
            using (var br = new BinaryReader(File.OpenRead(f)))
            {
                var pg = ReadPoiGroup(br);
                binPoiN++;
                binXfN += pg.Xforms.Count;
                if (pg.ProtoName == null && PoiMesh.Bake(pg.Name) == null)
                    binPoiN = -1000; // неизвестная категория — битый roundtrip
            }
        var v3MetaEl = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(v3DirG, "meta.json"))).RootElement;
        CheckTag("Ф16.1: кеш сцены v3 roundtrip — meta/бинарники согласованы (узлы+POI+трансформы)",
            (binMeshN >= 2 && binPoiN >= 2 &&
             binXfN == defRes16.Poi.Sum(p => p.Xforms.Count) &&
             v3MetaEl.GetProperty("nodes").GetArrayLength() == binMeshN &&
             v3MetaEl.GetProperty("pois").GetArrayLength() == binPoiN &&
             v3MetaEl.GetProperty("vertices").GetInt64() == defRes16.Vertices &&
             v3MetaEl.GetProperty("format").GetInt32() == 3)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        try { Directory.Delete(v3DirG, true); } catch { }
        OsmMeshBuilder.DropDeferredBufs(defRes16);

        // Ф16.7 (v0.70): светофоры/знаки — дубли на обе стороны проезда
        // (2 направления × 2 стороны = 4 позиции), ориентация по потоку
        var x7Osm = new OsmData();
        x7Osm.Ways.Add(new OsmWay
        {
            Id = 16701,
            NodeIds = new long[] { 16711, 16712, 16713, 16714, 16715 },
            Geometry = new[] { new[] { 46.7040, 38.2070 }, new[] { 46.7046, 38.2078 },
                new[] { 46.7052, 38.2086 }, new[] { 46.7058, 38.2094 },
                new[] { 46.7064, 38.2102 } },
            Tags = new Dictionary<string, string>
                { { "highway", "secondary" }, { "lanes", "2" } },
        });
        x7Osm.Nodes.Add(new OsmNode
        {
            Id = 16713, Lat = 46.7052, Lon = 38.2086,
            Tags = new Dictionary<string, string> { { "highway", "traffic_signals" } },
        });
        x7Osm.Nodes.Add(new OsmNode
        {
            Id = 16714, Lat = 46.7058, Lon = 38.2094,
            Tags = new Dictionary<string, string> { { "highway", "give_way" } },
        });
        var resX7 = OsmMeshBuilder.Build(x7Osm, awGrid, awFrame);
        var (x7nx, x7nz) = awFrame.ToWorld(46.7052, 38.2086);
        var (x7sx, x7sz) = awFrame.ToWorld(46.7058, 38.2094);
        // тангенс дороги у узла 16713 (соседние вершины geometry[1]/[3])
        var (x7a, x7b) = awFrame.ToWorld(46.7046, 38.2078);
        var (x7c, x7d) = awFrame.ToWorld(46.7058, 38.2094);
        var x7d2 = new Vector2((float)(x7c - x7a), (float)(x7d - x7b)).Normalized();
        resX7.PoiMap.TryGetValue("obj_infra_traffic_light", out var x7TL);
        resX7.PoiMap.TryGetValue("obj_infra_sign_give_way", out var x7GW);
        bool x7ok = x7TL is { Xforms.Count: 2 } && x7GW is { Xforms.Count: 2 };
        if (x7ok)
        {
            var o0 = x7TL.Xforms[0].Origin;
            var o1 = x7TL.Xforms[1].Origin;
            var v0 = new Vector2(o0.X - (float)x7nx, o0.Z - (float)x7nz);
            var v1 = new Vector2(o1.X - (float)x7nx, o1.Z - (float)x7nz);
            // симметрия: обе стороны, дистанция half-width + 0.5..1 м
            x7ok = v0.Dot(v1) < 0f &&
                MathF.Abs(v0.Length() - v1.Length()) < 0.2f &&
                v0.Length() > 4.5f && v0.Length() < 5.0f;
            // ориентация: локальная X светофора ∥ ±тангенсу (головы вдоль дороги)
            if (x7ok)
            {
                float d0 = x7TL.Xforms[0].Basis.Column0.X * x7d2.X +
                           x7TL.Xforms[0].Basis.Column0.Z * x7d2.Y;
                float d1 = x7TL.Xforms[1].Basis.Column0.X * x7d2.X +
                           x7TL.Xforms[1].Basis.Column0.Z * x7d2.Y;
                x7ok = d0 > 0.9f && d1 < -0.9f;
            }
            // знак: нормаль пластины (локальная Z) ∥ ±тангенсу (лицом к потоку)
            if (x7ok)
            {
                var s0 = x7GW.Xforms[0].Origin;
                var s1 = x7GW.Xforms[1].Origin;
                var w0 = new Vector2(s0.X - (float)x7sx, s0.Z - (float)x7sz);
                var w1 = new Vector2(s1.X - (float)x7sx, s1.Z - (float)x7sz);
                x7ok = w0.Dot(w1) < 0f && w0.Length() > 4.5f;
                float n0 = x7GW.Xforms[0].Basis.Column2.X * x7d2.X +
                           x7GW.Xforms[0].Basis.Column2.Z * x7d2.Y;
                float n1 = x7GW.Xforms[1].Basis.Column2.X * x7d2.X +
                           x7GW.Xforms[1].Basis.Column2.Z * x7d2.Y;
                x7ok &= MathF.Abs(n0) > 0.9f && MathF.Abs(n1) > 0.9f &&
                    n0 * n1 < 0f;
            }
        }
        CheckTag("Ф16.7: signals/give_way → 4 позиции (2 стороны × 2 направления), ориентация по потоку",
            x7ok ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф16.2 (v0.71): математика карты-оверлея — меркатор-пиксель ↔ lat/lon,
        // границы тайла = bbox кеш-тайла Ейска, оценка тайлов/вершин
        var (mPx, mPy) = MapMath.LatLonToPx(13, 46.737291, 38.288904);
        var (mLat2, mLon2) = MapMath.PxToLatLon(13, mPx, mPy);
        double mErr = Math.Abs(mLat2 - 46.737291) * 111320.0 +
            Math.Abs(mLon2 - 38.288904) * 76500.0;
        var (bLatN, bLonW) = MapMath.PxToLatLon(13, 4967 * 256.0, 2890 * 256.0);
        var (bLatS, bLonE) = MapMath.PxToLatLon(13, 4968 * 256.0, 2891 * 256.0);
        var (est1t, est1v) = MapMath.Estimate(1, 46.737291);
        var (est8t, est8v) = MapMath.Estimate(8, 46.737291);
        bool mapOk = mErr < 1.0 &&
            Math.Abs(bLonW - 38.2764) < 0.005 && Math.Abs(bLonE - 38.3203) < 0.005 &&
            Math.Abs(bLatN - 46.7399) < 0.005 && Math.Abs(bLatS - 46.7097) < 0.005 &&
            est1t == 1 && Math.Abs(est1v - 3.3) < 0.1 &&
            est8t == 25 && Math.Abs(est8v - 82.5) < 0.1;
        CheckTag("Ф16.2: меркатор-пиксель ↔ lat/lon (тайл z13 = кеш-bbox), оценка объёма",
            mapOk ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф12.1 (v0.55): автоматическая подгрузка локаций (RegionStreamPlanner + RegionStreamer)
        var wt1 = RegionStreamPlanner.WorldToTile(1000f, 500f, 4950, 2560, 2000f);
        var wt2 = RegionStreamPlanner.WorldToTile(-100f, 2100f, 4950, 2560, 2000f);
        CheckTag("Ф12.1: WorldToTile (положительные и отрицательные мировые координаты)",
            (wt1.tx == 4950 && wt1.ty == 2560 && MathF.Abs(wt1.u - 0.5f) < 0.01f &&
             wt2.tx == 4949 && wt2.ty == 2561 && MathF.Abs(wt2.u - 0.95f) < 0.01f)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        var desMid = RegionStreamPlanner.ComputeDesiredTiles(1000f, 1000f, 100, 200, 2000f, 0.35f, false);
        var desEast = RegionStreamPlanner.ComputeDesiredTiles(1600f, 1000f, 100, 200, 2000f, 0.35f, false);
        var desNE = RegionStreamPlanner.ComputeDesiredTiles(1800f, 200f, 100, 200, 2000f, 0.35f, false);
        var desRing = RegionStreamPlanner.ComputeDesiredTiles(1000f, 1000f, 100, 200, 2000f, 0.35f, true);
        CheckTag("Ф12.1: ComputeDesiredTiles (центр=1, край E=2, угол NE=4, ring=9)",
            (desMid.Count == 1 && desEast.Count == 2 && desEast.Contains(new TileKey(101, 200)) &&
             desNE.Count == 4 && desNE.Contains(new TileKey(101, 199)) && desRing.Count == 9)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        var loadedKeys = new[]
        {
            new TileKey(100, 200), new TileKey(101, 200), new TileKey(102, 200),
            new TileKey(103, 200), new TileKey(102, 201),
        };
        var lru = new Dictionary<TileKey, long>
        {
            [new TileKey(100, 200)] = 1, [new TileKey(101, 200)] = 2,
            [new TileKey(102, 200)] = 5, [new TileKey(103, 200)] = 4, [new TileKey(102, 201)] = 3,
        };
        var pinnedSet = new HashSet<TileKey> { new TileKey(100, 200) };
        var unload = RegionStreamPlanner.SelectTilesToUnload(
            loadedKeys, new TileKey(102, 200), keepRadius: 1, maxTiles: 3, lru, pinnedSet);
        CheckTag("Ф12.1: SelectTilesToUnload (keepRadius + LRU + сохранение pinned/cur)",
            (!unload.Contains(new TileKey(100, 200)) && !unload.Contains(new TileKey(102, 200)) &&
             unload.Contains(new TileKey(101, 200)) && unload.Count == 2)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        int mcx = LonToTileX(37.5393920, 13);
        int mcy = LatToTileY(55.7490604, 13);
        float mTm = (float)TerrainData.TileWidthMeters(13, 55.7490604);
        var (llLat0, llLon0) = RegionStreamPlanner.WorldToLatLon(0f, 0f, mcx, mcy, 13, mTm);
        var (llLatE, llLonE) = RegionStreamPlanner.WorldToLatLon(mTm, 0f, mcx, mcy, 13, mTm);
        CheckTag("Ф12.1: WorldToLatLon точно совпадает с границами тайла и соседа",
            (Math.Abs(llLon0 - TileXToLon(mcx, 13)) < 1e-5 &&
             Math.Abs(llLat0 - TileYToLat(mcy, 13)) < 1e-5 &&
             Math.Abs(llLonE - TileXToLon(mcx + 1, 13)) < 1e-5)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        var g0 = new TerrainData { W = 2, H = 2, StepX = 100f, StepZ = 100f, Heights = new[] { 10f, 10f, 10f, 10f } };
        var g1 = new TerrainData { W = 2, H = 2, StepX = 100f, StepZ = 100f, Heights = new[] { 42f, 42f, 42f, 42f } };
        var stMock = new RegionStreamer(10, 20, 13, 100f, 0.35f, 1, 4, false,
            req => Task.FromResult(new RegionStreamer.LoadedTile
            {
                Key = req.Key, Grid = g1, OffsetX = (req.Key.X - 10) * 100f, OffsetZ = (req.Key.Y - 20) * 100f,
            }));
        stMock.RegisterInitialRegion(10, 10, 20, 20, g0);
        stMock.UpdateCamera(new Vector3(85f, 20f, 50f), force: true); // near E edge → loads (11,20)
        stMock.WaitIdleAsync().GetAwaiter().GetResult();
        CheckTag("Ф12.1: RegionStreamer подгружает соседа и SampleGround читает его рельеф (10 → 42 м)",
            (stMock.LoadedCount == 2 && stMock.TotalStreamedCount == 1 &&
             MathF.Abs(stMock.SampleGround(50f, 50f, g0) - 10f) < 0.1f &&
             MathF.Abs(stMock.SampleGround(150f, 50f, g0) - 42f) < 0.1f)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф12.2 (v0.56): жёсткий гейт MAX_TILES=2 на углу (4 желаемых тайла → активно ≤ 2)
        int maxObserved = 0;
        var stCap = new RegionStreamer(10, 20, 13, 100f, 0.35f, 1, maxTiles: 2, false,
            req =>
            {
                var lt = new RegionStreamer.LoadedTile
                {
                    Key = req.Key, Grid = g1, OffsetX = (req.Key.X - 10) * 100f, OffsetZ = (req.Key.Y - 20) * 100f,
                };
                return Task.FromResult(lt);
            });
        stCap.RegisterInitialRegion(10, 10, 20, 20, g0);
        stCap.UpdateCamera(new Vector3(90f, 20f, 10f), force: true); // угол NE (3 соседа в очереди)
        stCap.WaitIdleAsync().GetAwaiter().GetResult();
        maxObserved = stCap.LoadedCount;
        CheckTag("Ф12.2: жёсткий гейт MAX_TILES=2 ограничивает очередь без thrashing (≤2, streamed=1)",
            (maxObserved <= 2 && stCap.LoadedCount == 2 && stCap.TotalStreamedCount == 1 && stCap.TotalUnloadedCount == 0)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф12.4 (v0.56): бесшовная стыковка кромок рельефа StitchTerrainBorders
        var gWest = new TerrainData { W = 4, H = 4, StepX = 10f, StepZ = 10f, Heights = new float[16] };
        var gEast = new TerrainData { W = 4, H = 4, StepX = 10f, StepZ = 10f, Heights = new float[16] };
        for (int i = 0; i < 16; i++) { gWest.Heights[i] = 100f; gEast.Heights[i] = 104f; }
        bool stOk = RegionStreamPlanner.StitchTerrainBorders(gEast, gWest, -1, 0);
        CheckTag("Ф12.4: StitchTerrainBorders выравнивает общую кромку (100 м) и сглаживает 1-й столбец (102 м)",
            (stOk && MathF.Abs(gEast.Heights[0] - 100f) < 0.01f &&
             MathF.Abs(gEast.Heights[1] - 102f) < 0.01f &&
             MathF.Abs(gEast.Heights[3] - 104f) < 0.01f)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф12.4 (v0.56): внешнее terrain-only кольцо горизонта ComputeHorizonTiles
        var fullSetH = new HashSet<TileKey> { new(10, 20), new(11, 20) };
        var horTiles = RegionStreamPlanner.ComputeHorizonTiles(80f, 50f, 10, 20, 100f, fullSetH);
        CheckTag("Ф12.4: ComputeHorizonTiles возвращает 7 остальных соседей 3×3 без дублей",
            (horTiles.Count == 7 && !horTiles.Contains(new TileKey(10, 20)) && !horTiles.Contains(new TileKey(11, 20)))
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф13.1 + Ф13.2 (v0.57): тесселяция дорог по рельефу и ориентация пропов к ближайшей дороге
        var gHill = new TerrainData { W = 5, H = 5, StepX = 10f, StepZ = 10f, Heights = new float[25] };
        for (int j = 0; j < 5; j++)
            for (int i = 0; i < 5; i++)
                gHill.Heights[j * 5 + i] = i == 2 ? 8f : 0f;
        var flatRoad = new List<Vector3> { new(0f, 0f, 20f), new(40f, 0f, 20f) };
        var tessRoad = OsmMeshBuilder.TessellateRoadRun(flatRoad, gHill);
        bool hasCrest = false;
        foreach (var tp in tessRoad)
            if (MathF.Abs(tp.X - 20f) < 1f) hasCrest = true;
        CheckTag("Ф13.1: TessellateRoadRun дробит длинный прогон на гребне рельефа (>=5 точек, есть вершина на гребне)",
            (tessRoad.Count >= 5 && hasCrest)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        var gFlat = new TerrainData { W = 4, H = 4, StepX = 10f, StepZ = 10f, Heights = new float[16] };
        var flatShort = new List<Vector3> { new(0f, 0f, 5f), new(10f, 0f, 5f) };
        var tessFlat = OsmMeshBuilder.TessellateRoadRun(flatShort, gFlat);
        CheckTag("Ф13.1: TessellateRoadRun не раздувает плоский короткий участок (ровно 2 точки)",
            tessFlat.Count == 2 ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        var rIdx = new OsmMeshBuilder.RoadSpatialIndex();
        rIdx.AddSegment(0f, 0f, 0f, 100f, vehicular: true);
        var nrE = rIdx.FindNearest(5f, 50f, 40f);
        CheckTag("Ф13.2: RoadSpatialIndex находит касательную (0,1) и направление к дороге (-1,0)",
            (nrE.Found && MathF.Abs(nrE.Tangent.Y - 1f) < 0.01f &&
             nrE.ToRoad.X < -0.99f && MathF.Abs(nrE.Dist - 5f) < 0.01f)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        var propOsm = new OsmData();
        propOsm.Ways.Add(new OsmWay
        {
            Id = 95701,
            Geometry = new[] { new[] { 46.7050, 38.2080 }, new[] { 46.7060, 38.2080 } },
            Tags = new() { { "highway", "residential" } },
        });
        propOsm.Nodes.Add(new OsmNode { Id = 95702, Lat = 46.7055, Lon = 38.2081, Tags = new() { { "highway", "bus_stop" } } });
        propOsm.Nodes.Add(new OsmNode { Id = 95703, Lat = 46.7055, Lon = 38.2079, Tags = new() { { "amenity", "bench" } } });
        propOsm.Nodes.Add(new OsmNode { Id = 95704, Lat = 46.7053, Lon = 38.20805, Tags = new() { { "barrier", "lift_gate" } } });
        var propRes = OsmMeshBuilder.Build(propOsm, awGrid, awFrame);
        CheckTag("Ф13.2: отдельно стоящие bus_stop + bench + lift_gate ориентируются и строятся",
            (propRes.PoiCount >= 2 && propRes.BarrierCount >= 1)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // v0.60 (заявка №8): точечные объекты партии city_point_props_v8
        // и код-маппинги — все категории строятся
        {
            var v60 = new OsmData();
            v60.Ways.Add(new OsmWay
            {
                Id = 95801,
                Geometry = new[] { new[] { 46.7050, 38.2080 }, new[] { 46.7060, 38.2080 } },
                Tags = new() { { "railway", "rail" } },
            });
            v60.Nodes.Add(new OsmNode { Id = 95802, Lat = 46.7055, Lon = 38.2081, Tags = new() { { "railway", "switch" } } });
            v60.Nodes.Add(new OsmNode { Id = 95803, Lat = 46.7055, Lon = 38.2079, Tags = new() { { "railway", "milestone" } } });
            v60.Nodes.Add(new OsmNode { Id = 95804, Lat = 46.7053, Lon = 38.20805, Tags = new() { { "railway", "stop" } } });
            v60.Nodes.Add(new OsmNode { Id = 95805, Lat = 46.7054, Lon = 38.2081, Tags = new() { { "public_transport", "platform" } } });
            v60.Nodes.Add(new OsmNode { Id = 95806, Lat = 46.7054, Lon = 38.2079, Tags = new() { { "public_transport", "stop_position" } } });
            v60.Nodes.Add(new OsmNode { Id = 95807, Lat = 46.7056, Lon = 38.2081, Tags = new() { { "power", "tower" } } });
            v60.Nodes.Add(new OsmNode { Id = 95808, Lat = 46.7056, Lon = 38.2079, Tags = new() { { "power", "pole" } } });
            v60.Nodes.Add(new OsmNode { Id = 95809, Lat = 46.7052, Lon = 38.2081, Tags = new() { { "barrier", "sliding_beam" } } });
            v60.Nodes.Add(new OsmNode { Id = 95810, Lat = 46.7052, Lon = 38.2079, Tags = new() { { "barrier", "wicket_gate" } } });
            v60.Nodes.Add(new OsmNode { Id = 95811, Lat = 46.7052, Lon = 38.20805, Tags = new() { { "barrier", "entrance" } } });
            v60.Nodes.Add(new OsmNode { Id = 95812, Lat = 46.7051, Lon = 38.2081, Tags = new() { { "barrier", "chain" } } });
            v60.Nodes.Add(new OsmNode { Id = 95813, Lat = 46.7051, Lon = 38.2079, Tags = new() { { "railway", "crossing" } } });
            v60.Nodes.Add(new OsmNode { Id = 95814, Lat = 46.7050, Lon = 38.2081, Tags = new() { { "traffic_sign", "maxspeed" } } });
            v60.Nodes.Add(new OsmNode { Id = 95815, Lat = 46.7050, Lon = 38.2079, Tags = new() { { "xmas:feature", "tree" } } });
            v60.Nodes.Add(new OsmNode { Id = 95816, Lat = 46.7049, Lon = 38.2081, Tags = new() { { "natural", "shrub" } } });
            v60.Nodes.Add(new OsmNode { Id = 95817, Lat = 46.7049, Lon = 38.2079, Tags = new() { { "amenity", "payment_terminal" } } });
            v60.Nodes.Add(new OsmNode { Id = 95818, Lat = 46.7048, Lon = 38.2081, Tags = new() { { "amenity", "charging_station" } } });
            v60.Nodes.Add(new OsmNode { Id = 95819, Lat = 46.7048, Lon = 38.2079, Tags = new() { { "amenity", "parcel_locker" } } });
            v60.Nodes.Add(new OsmNode { Id = 95820, Lat = 46.7047, Lon = 38.2081, Tags = new() { { "emergency", "fire_hose" } } });
            v60.Nodes.Add(new OsmNode { Id = 95821, Lat = 46.7047, Lon = 38.2079, Tags = new() { { "information", "board" } } });
            v60.Nodes.Add(new OsmNode { Id = 95822, Lat = 46.7046, Lon = 38.2081, Tags = new() { { "playground", "swing" } } });
            // v0.61 (заявка №9): 13 узлов партии city_props_v9
            v60.Nodes.Add(new OsmNode { Id = 95823, Lat = 46.7046, Lon = 38.2079, Tags = new() { { "man_made", "manhole" } } });
            v60.Nodes.Add(new OsmNode { Id = 95824, Lat = 46.7045, Lon = 38.2081, Tags = new() { { "power", "catenary_mast" } } });
            v60.Nodes.Add(new OsmNode { Id = 95825, Lat = 46.7045, Lon = 38.2079, Tags = new() { { "railway", "tram_stop" } } });
            v60.Nodes.Add(new OsmNode { Id = 95826, Lat = 46.7044, Lon = 38.2081, Tags = new() { { "railway", "signal" } } });
            v60.Nodes.Add(new OsmNode { Id = 95827, Lat = 46.7044, Lon = 38.2079, Tags = new() { { "highway", "traffic_mirror" } } });
            v60.Nodes.Add(new OsmNode { Id = 95828, Lat = 46.7043, Lon = 38.2081, Tags = new() { { "advertising", "poster_box" } } });
            v60.Nodes.Add(new OsmNode { Id = 95829, Lat = 46.7043, Lon = 38.2079, Tags = new() { { "advertising", "board" } } });
            v60.Nodes.Add(new OsmNode { Id = 95830, Lat = 46.7042, Lon = 38.2081, Tags = new() { { "amenity", "recycling" } } });
            v60.Nodes.Add(new OsmNode { Id = 95831, Lat = 46.7042, Lon = 38.2079, Tags = new() { { "amenity", "ticket_validator" } } });
            v60.Nodes.Add(new OsmNode { Id = 95832, Lat = 46.7041, Lon = 38.2081, Tags = new() { { "amenity", "clock" } } });
            v60.Nodes.Add(new OsmNode { Id = 95833, Lat = 46.7041, Lon = 38.2079, Tags = new() { { "amenity", "kick-scooter_parking" } } });
            v60.Nodes.Add(new OsmNode { Id = 95834, Lat = 46.7040, Lon = 38.2081, Tags = new() { { "emergency", "phone" } } });
            v60.Nodes.Add(new OsmNode { Id = 95835, Lat = 46.7040, Lon = 38.2079, Tags = new() { { "amenity", "fuel" } } });
            v60.Nodes.Add(new OsmNode { Id = 95836, Lat = 46.7039, Lon = 38.2081, Tags = new() { { "man_made", "advertising" } } });
            var v60Res = OsmMeshBuilder.Build(v60, awGrid, awFrame);
            CheckTag("v0.60+v0.61 (заявки №8-9): 34 узла новых типов — POI>=25, барьеры>=4, опоры>=3, спец>=2",
                (v60Res.PoiCount >= 25 && v60Res.BarrierCount >= 4 &&
                 v60Res.PowerCount >= 3 && v60Res.ServiceCount >= 2)
                    ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        }

        // v0.67 (Ф15.5): точечные мелочи исторических центров — лифтовый
        // павильон, причал парома, валун/памятный камень, клумба, платформа
        {
            var v67 = new OsmData();
            v67.Nodes.Add(new OsmNode { Id = 95901, Lat = 46.7055, Lon = 38.2081, Tags = new() { { "highway", "elevator" } } });
            v67.Nodes.Add(new OsmNode { Id = 95902, Lat = 46.7055, Lon = 38.2079, Tags = new() { { "amenity", "ferry_terminal" } } });
            v67.Nodes.Add(new OsmNode { Id = 95903, Lat = 46.7053, Lon = 38.2081, Tags = new() { { "natural", "stone" } } });
            v67.Nodes.Add(new OsmNode { Id = 95904, Lat = 46.7053, Lon = 38.2079, Tags = new() { { "historic", "stone" } } });
            v67.Nodes.Add(new OsmNode { Id = 95905, Lat = 46.7051, Lon = 38.2081, Tags = new() { { "barrier", "planter" } } });
            v67.Nodes.Add(new OsmNode { Id = 95906, Lat = 46.7051, Lon = 38.2079, Tags = new() { { "railway", "platform" } } });
            var v67Res = OsmMeshBuilder.Build(v67, awGrid, awFrame);
            CheckTag("v0.67 (Ф15.5): elevator/ferry_terminal/stone/planter/platform строятся",
                (v67Res.PoiCount >= 5 && v67Res.BarrierCount >= 1)
                    ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        }

        // v0.68: прокси-пикер инстансированных OBJ-пропов (баг: после
        // v0.48-инстансинга OBJ-пропы не выделялись кликом — треугольники
        // не попадали в acc и Record молчал)
        {
            var v68 = new OsmData();
            v68.Nodes.Add(new OsmNode { Id = 96001, Lat = 46.7055, Lon = 38.2081, Tags = new() { { "amenity", "bench" } } });
            bool cpOld = OsmMeshBuilder.CollectPicks;
            OsmMeshBuilder.CollectPicks = true;
            var v68Res = OsmMeshBuilder.Build(v68, awGrid, awFrame);
            OsmMeshBuilder.CollectPicks = cpOld;
            var instRecs = v68Res.Pickables.FindAll(r => r.Model != null);
            CheckTag("v0.68: инстанс bench получает прокси-запись пикера (Model/AABB)",
                (v68Res.PickProxyVerts.Length > 0 && instRecs.Count >= 1 &&
                 instRecs[0].Id == 96001 && instRecs[0].Category == "poi")
                    ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
            var srcs68 = new List<Vector3[]>
            {
                Array.Empty<Vector3>(), Array.Empty<Vector3>(),
                Array.Empty<Vector3>(), Array.Empty<Vector3>(),
                Array.Empty<Vector3>(), Array.Empty<Vector3>(),
            };
            foreach (var r in v68Res.Pickables)
                if (r.Src == -1) r.Src = srcs68.Count;
            srcs68.Add(v68Res.PickProxyVerts);
            var pk68 = new OsmPicker(v68Res.Pickables, srcs68);
            var (bx68, bz68) = awFrame.ToWorld(46.7055, 38.2081);
            var hit68 = pk68.Pick(new Vector3(bx68, 30f, bz68),
                new Vector3(0, -1, 0), null);
            Check("v0.68: рейкаст по прокси-боксу находит bench 96001",
                hit68?.Id == 96001 ? 1 : 0, 1, 0.1);
        }

        // v0.68: динамическая трава — FollowTick перестраивает слой под
        // новой позицией камеры (фикс «трава не рисуется» при полёте:
        // слой строился один раз вокруг спавна). Selftest статичен —
        // владельцем нод делаем корень дерева сцены.
        {
            var gOsm = new OsmData();   // без дорог/зданий — исключений нет
            var gHost = (Node)((SceneTree)Engine.GetMainLoop()).Root;
            float gExt = awGrid.StepX * (awGrid.W - 1);
            var first = GrassLayer.Build(gOsm, awFrame, gExt, awGrid,
                new List<(float, float)> { (15f, 15f) }, gHost, 2000, false, true);
            var moved = GrassLayer.FollowTick(gHost, gExt - 30f, gExt - 30f,
                2f, gOsm, awFrame, awGrid, 2000, false, true, sync: true);
            var same = GrassLayer.FollowTick(gHost, gExt - 30f, gExt - 30f,
                2f, gOsm, awFrame, awGrid, 2000, false, true, sync: true);
            CheckTag("v0.68: FollowTick перестраивает траву на новом центре",
                (first.tufts > 0 && moved.tufts > 0 && GrassLayer.NodeCount > 0 &&
                 GrassLayer.NodeCount <= moved.chunks * 2 + 6)
                    ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
            Check("v0.68: повторный тик на месте — без перестройки",
                same.tufts == 0 ? 1 : 0, 1, 0.1);
        }

        // v0.57.1: спавн по координатам — обращение Mercator в обе стороны
        {
            int stx = 4950, sty = 2561, sz = 13;
            float stm = 2753f;
            var (rtLat, rtLon) = RegionStreamPlanner.WorldToLatLon(
                1234f, 567f, stx, sty, sz, stm);
            double nm = Math.Pow(2.0, sz);
            double fx = (rtLon + 180.0) / 360.0 * nm;
            double fy = nm * (1.0 -
                Math.Asinh(Math.Tan(rtLat * Math.PI / 180.0)) / Math.PI) / 2.0;
            float wx = (float)((fx - stx) * stm);
            float wz = (float)((fy - sty) * stm);
            CheckTag("Спавн: LatLon→World — точная инверсия WorldToLatLon (±0.5 м)",
                (MathF.Abs(wx - 1234f) <= 0.5f && MathF.Abs(wz - 567f) <= 0.5f)
                    ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        }

        // v0.57.2 (GOR_DEDUP_PARTS): дедуп корпусов-дублей building:part
        {
            var ddOsm = new OsmData();
            ddOsm.Ways.Add(new OsmWay   // грубый корпус поверх детальной части
            {
                Id = 97001,
                NodeIds = new long[] { 11, 12, 13, 14, 11 },
                Tags = new() { { "building", "yes" } },
            });
            ddOsm.Ways.Add(new OsmWay   // part с тем же контуром → main лишний
            {
                Id = 97002,
                NodeIds = new long[] { 11, 12, 13, 14, 11 },
                Tags = new() { { "building:part", "yes" } },
            });
            ddOsm.Ways.Add(new OsmWay   // обычное здание — не тронуть
            {
                Id = 97003,
                NodeIds = new long[] { 21, 22, 23, 21 },
                Tags = new() { { "building", "house" } },
            });
            var (ddW, ddR) = OsmMeshBuilder.DeduplicatePartedBuildings(ddOsm);
            CheckTag("Дедуп корпусов: way-дубль building поверх building:part удалён, соседи целы",
                (ddW == 1 && ddR == 0 &&
                 ddOsm.Ways.All(x => x.Id != 97001) &&
                 ddOsm.Ways.Any(x => x.Id == 97002) &&
                 ddOsm.Ways.Any(x => x.Id == 97003))
                    ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        }
        {
            var drOsm = new OsmData();
            drOsm.Relations.Add(new OsmRelation
            {
                Id = 97101,
                Members = new() { new OsmMember { Type = "way", Ref = 97201, Role = "outer" } },
                Tags = new() { { "building", "yes" }, { "type", "multipolygon" } },
            });
            drOsm.Relations.Add(new OsmRelation
            {
                Id = 97102,
                Members = new() { new OsmMember { Type = "way", Ref = 97201, Role = "part" } },
                Tags = new() { { "building:part", "yes" } },
            });
            var (prW, prR) = OsmMeshBuilder.DeduplicatePartedBuildings(drOsm);
            CheckTag("Дедуп корпусов: relation-дубль с общим way-членом удалён",
                (prW == 0 && prR == 1 && drOsm.Relations.All(x => x.Id != 97101))
                    ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        }

        // v0.57.3: onion на малой главке — барабан way 447441545 (8.3 м2,
        // 9-угольник r≈1.7 м, height 32/min_height 20/roof:height 6) прежде
        // отсекался порогом площади 10 и получал плоский верх.
        {
            double oLat = 56.310203, oLon = 38.132289, rM = 1.72;
            var lFrame = new OsmGeoFrame
            {
                West = 38.12, North = 56.32,
                Scale = Math.Cos(oLat * Math.PI / 180.0),
            };
            var lGrid = new TerrainData
            {
                W = 26, H = 26, StepX = 60f, StepZ = 60f,
                Heights = new float[26 * 26],
            };
            OsmData Drum(bool onion)
            {
                var d = new OsmData();
                var tags = new Dictionary<string, string>
                {
                    ["building:part"] = "yes",
                    ["height"] = "32",
                    ["min_height"] = "20",
                    ["roof:height"] = "6",
                    ["roof:colour"] = "#FFBE60",
                };
                if (onion) tags["roof:shape"] = "onion";
                double kM = 111320.0 * Math.Cos(oLat * Math.PI / 180.0);
                var geom = new double[9][];
                for (int i = 0; i < 8; i++)
                {
                    double a = i / 8.0 * 2.0 * Math.PI;
                    geom[i] = new[]
                    {
                        oLat + rM * Math.Sin(a) / 111320.0,
                        oLon + rM * Math.Cos(a) / kM,
                    };
                }
                geom[8] = geom[0];
                d.Ways.Add(new OsmWay
                {
                    Id = 447441545,
                    NodeIds = new long[] { 1, 2, 3, 4, 5, 6, 7, 8, 1 },
                    Tags = tags,
                    Geometry = geom,
                });
                return d;
            }
            var onRes = OsmMeshBuilder.Build(Drum(true), lGrid, lFrame);
            var flRes = OsmMeshBuilder.Build(Drum(false), lGrid, lFrame);
            CheckTag("Onion на малой главке 8.3 м2 (way 447441545): купол строится",
                (onRes.BuildingCount == 1 && flRes.BuildingCount == 1 &&
                 onRes.Vertices > flRes.Vertices)
                    ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        }

        // v0.57.4: пирамида на вогнутом следе — Сушильная башня Лавры
        // (way 36128102: 8-угольник с вырезами, pyramidal, roof:height 10)
        // отсекалась IsConvexPoly и получала плоский верх; веер
        // «ребро → вершина» валиден на любом простом кольце.
        {
            CheckTag("roof:shape=pyramidal → Pyramid",
                BuildingSpec.ShapeFromTag("pyramidal") ==
                    BuildingSpec.RoofShape.Pyramid
                    ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

            double tLat = 56.311358, tLon = 38.132131;
            var tFrame = new OsmGeoFrame
            {
                West = 38.12, North = 56.32,
                Scale = Math.Cos(tLat * Math.PI / 180.0),
            };
            var tGrid = new TerrainData
            {
                W = 26, H = 26, StepX = 60f, StepZ = 60f,
                Heights = new float[26 * 26],
            };
            double kM = 111320.0 * Math.Cos(tLat * Math.PI / 180.0);
            // Ступенчатый 8-угольник с вырезом сверху (масштаб 0.5 от
            // башни 14.5x14.3 м, area ~47 м2: < 80 — у плоского близнеца
            // нет трубы/вентов, сравнение вершин чистое).
            double[] lx = { 0, 7.25, 7.25, 6.25, 6.25, 1, 1, 0 };
            double[] lz = { 0, 0, 7.15, 7.15, 6.25, 6.25, 7.15, 7.15 };
            OsmData Tower(bool pyr)
            {
                var d = new OsmData();
                var tags = new Dictionary<string, string>
                {
                    ["building"] = "tower",
                    ["man_made"] = "tower",
                    ["height"] = "25",
                    ["roof:height"] = "10",
                    ["roof:colour"] = "#1a5945",
                };
                if (pyr) tags["roof:shape"] = "pyramidal";
                var geom = new double[9][];
                for (int i = 0; i < 8; i++)
                    geom[i] = new[]
                    {
                        tLat + lz[i] / 111320.0,
                        tLon + lx[i] / kM,
                    };
                geom[8] = geom[0];
                d.Ways.Add(new OsmWay
                {
                    Id = 36128102,
                    NodeIds = new long[] { 1, 2, 3, 4, 5, 6, 7, 8, 1 },
                    Tags = tags,
                    Geometry = geom,
                });
                return d;
            }
            var pyRes = OsmMeshBuilder.Build(Tower(true), tGrid, tFrame);
            var pfRes = OsmMeshBuilder.Build(Tower(false), tGrid, tFrame);
            CheckTag("Pyramidal на вогнутом следе (way 36128102): крыша строится",
                (pyRes.BuildingCount == 1 && pfRes.BuildingCount == 1 &&
                 pyRes.Vertices > pfRes.Vertices)
                    ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        }

        // v0.58.0: классификатор причин плоских крыш (журнал [rooflog]) —
        // отсечения по вогнутости/4-угольности/порогу 40 м² убраны.
        {
            void CheckReason(string name, string got, string want)
            {
                bool ok = got == want;
                GD.Print($"[selftest] {(ok ? "OK  " : "FAIL")} {name}: {got}");
                if (!ok) fails++;
            }
            // Сливер 1.5 м² ниже мусорного порога купольных форм 2
            // (v0.58.0: порог 5 → 2, главки 2.5–4.9 м² строятся).
            CheckReason("rooflog: сливер 1.5 м² → площадь",
                OsmMeshBuilder.RoofFlatReason(BuildingSpec.RoofShape.Onion,
                    "onion", false, 9, 1.5),
                "площадь 1.5 м² < 2");
            CheckReason("rooflog: главка 4.2 м² → строится (null)",
                OsmMeshBuilder.RoofFlatReason(BuildingSpec.RoofShape.Onion,
                    "onion", false, 9, 4.2),
                null);
            // v0.58.0: вогнутые кольца валидны для всех купольных форм.
            CheckReason("rooflog: вогнутый купол → строится (null)",
                OsmMeshBuilder.RoofFlatReason(BuildingSpec.RoofShape.Dome,
                    "dome", false, 8, 171.9),
                null);
            CheckReason("rooflog: вогнутая пирамида → строится (null)",
                OsmMeshBuilder.RoofFlatReason(BuildingSpec.RoofShape.Pyramid,
                    "pyramidal", false, 8, 171.9),
                null);
            // Неизвестное значение тега — сырой тег в причине.
            string unk = OsmMeshBuilder.RoofFlatReason(
                BuildingSpec.RoofShape.Flat, "quadruple_saltbox_dome",
                false, 4, 100);
            CheckReason("rooflog: неизвестное значение → сырой тег",
                unk.StartsWith("неизвестное roof:shape 'quadruple_saltbox_dome'")
                    ? "неизвестное roof:shape '…'" : unk ?? "null",
                "неизвестное roof:shape '…'");
            // Плоская по умолчанию — не отклонение.
            CheckReason("rooflog: без тега формы → не отклонение (null)",
                OsmMeshBuilder.RoofFlatReason(BuildingSpec.RoofShape.Flat,
                    null, false, 4, 100),
                null);
            // v0.58.0: N-угольники и малые площади — строятся.
            CheckReason("rooflog: двускатная 5 вершин → строится (null)",
                OsmMeshBuilder.RoofFlatReason(BuildingSpec.RoofShape.Gable,
                    "gabled", false, 5, 100),
                null);
            CheckReason("rooflog: двускатная 20 м² → строится (null)",
                OsmMeshBuilder.RoofFlatReason(BuildingSpec.RoofShape.Gable,
                    "gabled", false, 4, 20),
                null);
            CheckReason("rooflog: дырки (купол) → отклонение",
                OsmMeshBuilder.RoofFlatReason(BuildingSpec.RoofShape.Dome,
                    "dome", true, 8, 100),
                "внутренние кольца (дырки)");
            CheckReason("rooflog: купол на треугольнике → меньше 4 вершин",
                OsmMeshBuilder.RoofFlatReason(BuildingSpec.RoofShape.Dome,
                    "dome", false, 3, 100),
                "меньше 4 вершин (3)");
        }

        // v0.58.0: N-угольный билдер скатных — крыша строится там, где
        // прежний гейт отдавал плоский верх (гексагон, вогнутый L-след,
        // треугольник skillion way 55466936, пентагон hip, вогнутый dome).
        {
            double tLat = 46.737291, tLon = 38.288904; // Ейск
            var tFrame = new OsmGeoFrame
            {
                West = 38.27, North = 46.75,
                Scale = Math.Cos(tLat * Math.PI / 180.0),
            };
            var tGrid = new TerrainData
            {
                W = 26, H = 26, StepX = 60f, StepZ = 60f,
                Heights = new float[26 * 26],
            };
            double kM = 111320.0 * Math.Cos(tLat * Math.PI / 180.0);

            OsmData PolyRoof(double[][] ring, string shapeTag, int id)
            {
                var d = new OsmData();
                var geom = new double[ring.Length + 1][];
                for (int i = 0; i < ring.Length; i++)
                    geom[i] = new[]
                    {
                        tLat + ring[i][1] / 111320.0,
                        tLon + ring[i][0] / kM,
                    };
                geom[ring.Length] = geom[0];
                var tags = new Dictionary<string, string>
                {
                    ["building"] = "yes",
                    // height 2: < 2.5 — у близнеца нет трубы/вентов
                    // (area > 80), сравнение вершин чистое.
                    ["height"] = "2",
                };
                if (shapeTag != null) tags["roof:shape"] = shapeTag;
                d.Ways.Add(new OsmWay
                {
                    Id = id,
                    NodeIds = Enumerable.Range(1, ring.Length + 1)
                        .Select(v => (long)v).ToArray(),
                    Tags = tags,
                    Geometry = geom,
                });
                return d;
            }

            void CheckPoly(string name, double[][] ring, string shapeTag,
                int id)
            {
                var r = OsmMeshBuilder.Build(PolyRoof(ring, shapeTag, id),
                    tGrid, tFrame);
                // Близнец с явным flat: height 8 попадает в эвристику
                // «домовым типам — gabled», и без явного flat близнец
                // строит ту же N-угольную крышу (v0.58.0).
                var f = OsmMeshBuilder.Build(PolyRoof(ring, "flat", id),
                    tGrid, tFrame);
                bool ok = r.BuildingCount == 1 && f.BuildingCount == 1 &&
                    r.Vertices > f.Vertices; // крыша добавляет геометрию
                GD.Print($"[selftest] {(ok ? "OK  " : "FAIL")} {name}: " +
                         $"крыша {r.Vertices} против плоской {f.Vertices}");
                if (!ok) fails++;
            }

            // Регулярный шестиугольник r≈8 м (gable на 6 вершинах).
            double[][] hex = Enumerable.Range(0, 6).Select(k =>
                new double[]
                {
                    8 * Math.Cos(k * Math.PI / 3.0),
                    8 * Math.Sin(k * Math.PI / 3.0),
                }).ToArray();
            CheckPoly("N-уг: gable на 6 вершинах строится", hex,
                "gabled", 101);
            // Вогнутый L-след (6 вершин, вырез) — двускатная.
            CheckPoly("N-уг: gable на вогнутом L строится",
                new[]
                {
                    new double[] { 0, 0 }, new double[] { 16, 0 },
                    new double[] { 16, 8 }, new double[] { 8, 8 },
                    new double[] { 8, 16 }, new double[] { 0, 16 },
                }, "gabled", 102);
            // Треугольник skillion (Москва way 55466936 — «меньше
            // 4 вершин» в v0.57.5).
            CheckPoly("N-уг: skillion на треугольнике строится",
                new[]
                {
                    new double[] { 0, 0 }, new double[] { 15, 0 },
                    new double[] { 7.5, 13 },
                }, "skillion", 103);
            // Пентагон hip.
            double[][] pent = Enumerable.Range(0, 5).Select(k =>
                new double[]
                {
                    8 * Math.Cos(k * 2 * Math.PI / 5.0),
                    8 * Math.Sin(k * 2 * Math.PI / 5.0),
                }).ToArray();
            CheckPoly("N-уг: hip на 5 вершинах строится", pent,
                "hipped", 104);
            // Вогнутый контур + купол (стадион-класс, Москва 468901539).
            CheckPoly("N-уг: dome на вогнутом контуре строится",
                new[]
                {
                    new double[] { 0, 0 }, new double[] { 30, 0 },
                    new double[] { 30, 10 }, new double[] { 20, 6 },
                    new double[] { 10, 6 }, new double[] { 0, 10 },
                }, "dome", 105);
        }

        // Ф14.1–Ф14.4 (v0.62): CSS-цвета, крыши cone/plants/holes, tram+trolley_wire, маппинги
        bool cssOk = BuildingSpec.TryParseColor("firebrick", out var cFb) && cFb.R > 0.65f &&
                     BuildingSpec.TryParseColor("darksalmon", out _) &&
                     BuildingSpec.TryParseColor("floralwhite", out _) &&
                     BuildingSpec.TryParseColor("dimgray", out _);
        CheckTag("Ф14.1: CSS/X11-цвета firebrick/darksalmon/floralwhite/dimgray распознаются",
            cssOk ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        var bCone = BuildingSpec.Parse(new Dictionary<string, string> { { "building", "tower" }, { "roof:shape", "cone" } }, Colors.White);
        var bPlants = BuildingSpec.Parse(new Dictionary<string, string> { { "building", "yes" }, { "roof:shape", "plants" } }, Colors.White);
        var bOneSide = BuildingSpec.Parse(new Dictionary<string, string> { { "building", "yes" }, { "roof:shape", "one_side_hipped" } }, Colors.White);
        CheckTag("Ф14.2: roof:shape cone/plants/one_side_hipped распознаются, plants→grass",
            (bCone.Shape == BuildingSpec.RoofShape.Cone &&
             bPlants.Shape == BuildingSpec.RoofShape.Plants && bPlants.RoofMatKey == "grass" &&
             bOneSide.Shape == BuildingSpec.RoofShape.Saltbox)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        CheckTag("Ф14.2: RoofFlatReason допускает скатные крыши на зданиях с внутренними дворами (holes)",
            OsmMeshBuilder.RoofFlatReason(BuildingSpec.RoofShape.Hip, "hipped", true, 4, 200.0) == null &&
            OsmMeshBuilder.RoofFlatReason(BuildingSpec.RoofShape.Dome, "dome", true, 8, 200.0) != null
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        var rwTram = RailwaySpec.Parse(new Dictionary<string, string> { { "railway", "tram" } });
        var rdRubber = RoadSpec.Parse(new Dictionary<string, string> { { "highway", "footway" }, { "surface", "rubber" } }, "footway");
        CheckTag("Ф14.3/14.1: railway=tram → Kind.Tram (Lift 0.28 м), surface=rubber → tartan",
            (rwTram.Kind == RailwaySpec.Kind.Tram && rwTram.ContactLine && rdRubber.SurfaceKey == "tartan")
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        var f14Osm = new OsmData();
        f14Osm.Ways.Add(new OsmWay
        {
            Id = 96201,
            Geometry = new[] { new[] { 46.7050, 38.2080 }, new[] { 46.7060, 38.2080 } },
            Tags = new() { { "railway", "tram" } },
        });
        f14Osm.Ways.Add(new OsmWay
        {
            Id = 96202,
            Geometry = new[] { new[] { 46.7050, 38.2085 }, new[] { 46.7060, 38.2085 } },
            Tags = new() { { "highway", "secondary" }, { "trolley_wire", "yes" } },
        });
        f14Osm.Nodes.Add(new OsmNode { Id = 96203, Lat = 46.7052, Lon = 38.2080, Tags = new() { { "railway", "tram_crossing" } } });
        f14Osm.Nodes.Add(new OsmNode { Id = 96204, Lat = 46.7054, Lon = 38.2085, Tags = new() { { "barrier", "swing_gate" } } });
        var f14Res = OsmMeshBuilder.Build(f14Osm, awGrid, awFrame);
        CheckTag("Ф14.1/14.3: Build строит tram + trolley_wire + tram_crossing + swing_gate",
            (f14Res.RailwayCount == 1 && f14Res.RoadCount == 1 && f14Res.PoiCount >= 1 && f14Res.BarrierCount >= 1)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф15.1 (v0.63): авто-бюджет памяти для сверхплотных центров
        CheckTag("Ф15.1: ComputeBudgetTier (0 / 1 / 2 по порогам вершин bld)",
            (OsmMeshBuilder.ComputeBudgetTier(1_000_000, 1_800_000, 2_600_000) == 0 &&
             OsmMeshBuilder.ComputeBudgetTier(1_900_000, 1_800_000, 2_600_000) == 1 &&
             OsmMeshBuilder.ComputeBudgetTier(2_700_000, 1_800_000, 2_600_000) == 2)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф15.2 (v0.64): «Живой город» — склейка маршрутов, сэмплирование, разделение OBJ и живой узел
        var tSegs = new List<LivingCity.TrafficSegment>
        {
            new(LivingCity.TrafficKind.Car, new[] { new Vector3(0, 0, 0), new Vector3(30, 0, 0) }, 14f, 1.5f, false),
            new(LivingCity.TrafficKind.Car, new[] { new Vector3(30.2f, 0, 0.1f), new Vector3(70, 0, 0) }, 14f, 1.5f, false),
            new(LivingCity.TrafficKind.Tram, new[] { new Vector3(0, 0, 10), new Vector3(45, 0, 10) }, 9.5f, 0f, false),
            new(LivingCity.TrafficKind.RiverBoat, new[] { new Vector3(0, 0, -30), new Vector3(90, 0, -30) }, 5f, 0f, false),
        };
        var tPaths = LivingCity.BuildTrafficPaths(tSegs);
        bool pathsOk = tPaths.Count == 3 && tPaths.Exists(p => p.Kind == LivingCity.TrafficKind.Car && p.TotalLen > 65f);
        Vector3 sfwd = Vector3.Zero;
        Vector3 sp = tPaths.Count > 0 ? LivingCity.SamplePath(tPaths[0], 15f, false, out sfwd) : Vector3.Zero;
        Basis sb = LivingCity.BuildVehicleBasis(sfwd);
        CheckTag("Ф15.2: BuildTrafficPaths склейка сегментов и SamplePath",
            (pathsOk && sfwd.Length() > 0.99f && (-sb.Z).Dot(sfwd) > 0.99f)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        var wheelSt = ObjLoader.Get("park/big_wheel#static");
        var wheelRot = ObjLoader.Get("park/big_wheel#rot");
        var craneSt = ObjLoader.Get("port/crane#static");
        var craneRot = ObjLoader.Get("port/crane#rot");
        CheckTag("Ф15.2: разделение big_wheel и crane на #static и #rot",
            (wheelSt != null && wheelRot != null && craneSt != null && craneRot != null &&
             wheelSt.TriCount > 0 && wheelRot.TriCount > 0 && craneSt.TriCount > 0 && craneRot.TriCount > 0)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        var carM = LivingCity.GetVehicleMesh(LivingCity.TrafficKind.Car, false);
        var tramM = LivingCity.GetVehicleMesh(LivingCity.TrafficKind.Tram, true);
        var boatM = LivingCity.GetVehicleMesh(LivingCity.TrafficKind.RiverBoat, false);
        CheckTag("Ф15.2: меши транспорта GetVehicleMesh (Car/Tram/RiverBoat)",
            (carM != null && tramM != null && boatM != null &&
             carM.GetSurfaceCount() >= 1 && tramM.GetSurfaceCount() >= 1 && boatM.GetSurfaceCount() >= 1)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        var lcRes = new OsmMeshBuilder.Result { TrafficPaths = tPaths };
        lcRes.AnimatedWheels.Add(Transform3D.Identity);
        lcRes.AnimatedCranes.Add(Transform3D.Identity);
        lcRes.BeaconTops.Add(new Vector3(5, 14, 5));
        var lcHost = new Node3D();
        var lcNode = LivingCity.Mount(lcRes, lcHost, true);
        lcNode?.Step(1.0f);
        CheckTag("Ф15.2: LivingCity.Mount + Step (трафик/колесо/кран/маяк)",
            (lcNode != null && lcNode.CarCount >= 1 && lcNode.TramCount >= 1 && lcNode.BoatCount >= 1 &&
             lcNode.WheelCount == 1 && lcNode.CraneCount == 1 && lcNode.BeaconCount == 1)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        lcHost.Free();

        // Багфикс: подземные водоёмы (way 488115624: waterway=river + tunnel=culvert + layer=-1)
        // и все объекты с layer < 0 должны строиться строго ниже уровня земли, без речных судов.
        var ugOsm = new OsmData();
        ugOsm.Ways.Add(new OsmWay
        {
            Id = 488115624,
            Geometry = new[] { new[] { 46.7050, 38.2080 }, new[] { 46.7060, 38.2080 } },
            Tags = new() { { "waterway", "river" }, { "tunnel", "culvert" }, { "layer", "-1" } },
        });
        ugOsm.Ways.Add(new OsmWay
        {
            Id = 488115625,
            Geometry = new[]
            {
                new[] { 46.7050, 38.2085 }, new[] { 46.7054, 38.2085 },
                new[] { 46.7054, 38.2089 }, new[] { 46.7050, 38.2089 },
                new[] { 46.7050, 38.2085 },
            },
            Tags = new() { { "natural", "water" }, { "layer", "-1" } },
        });
        ugOsm.Ways.Add(new OsmWay
        {
            Id = 488115626,
            Geometry = new[]
            {
                new[] { 46.7055, 38.2085 }, new[] { 46.7058, 38.2085 },
                new[] { 46.7058, 38.2088 }, new[] { 46.7055, 38.2088 },
                new[] { 46.7055, 38.2085 },
            },
            Tags = new() { { "building", "yes" }, { "height", "4" }, { "layer", "-1" } },
        });
        var ugRes = OsmMeshBuilder.Build(ugOsm, awGrid, awFrame);
        float maxWaterY = float.MinValue;
        foreach (var v in VertArray(ugRes.Water))
            if (v.Y > maxWaterY) maxWaterY = v.Y;
        float maxBldY = float.MinValue;
        foreach (var v in VertArray(ugRes.BuildingsPick ?? ugRes.Buildings))
            if (v.Y > maxBldY) maxBldY = v.Y;
        CheckTag("Underground: way 488115624 (culvert/layer=-1) и building layer=-1 строго ниже рельефа, без судов",
            (maxWaterY < -0.5f && maxBldY < -0.2f && ugRes.TrafficPaths.Count == 0)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф15.3 (v0.65): водный шейдер и пресеты погоды (clear|overcast|rain|fog)
        CheckTag("Ф15.3: ParseWeatherPreset распознаёт clear/overcast/rain/fog",
            (GfxEnvironment.ParseWeatherPreset("") == GfxEnvironment.WeatherPreset.Clear &&
             GfxEnvironment.ParseWeatherPreset("overcast") == GfxEnvironment.WeatherPreset.Overcast &&
             GfxEnvironment.ParseWeatherPreset("rain") == GfxEnvironment.WeatherPreset.Rain &&
             GfxEnvironment.ParseWeatherPreset("fog") == GfxEnvironment.WeatherPreset.Fog)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        var (rainEnv, rainSun) = GfxEnvironment.BuildPreset(
            GfxEnvironment.TimePreset.Day, GfxEnvironment.WeatherPreset.Rain, "aces", true);
        var (fogEnv, fogSun) = GfxEnvironment.BuildPreset(
            GfxEnvironment.TimePreset.Day, GfxEnvironment.WeatherPreset.Fog, "aces", true);
        var rainEmitter = GfxEnvironment.CreateRainEmitter();
        var seaMat = OsmMeshBuilder.WaterMat() as ShaderMaterial;
        CheckTag("Ф15.3: BuildPreset(Rain/Fog), CreateRainEmitter и ShaderMaterial(sea)",
            (rainEnv.FogEnabled && fogEnv.FogDensity > rainEnv.FogDensity &&
             rainSun.LightEnergy < 0.6f && rainEmitter != null && rainEmitter.Amount >= 200 &&
             seaMat != null && seaMat.Shader != null)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        rainEmitter?.Free();
        rainSun?.Free();
        fogSun?.Free();

        // Ф15.4 (v0.66): интерактив полёта — компас и поиск по OSM
        CheckTag("Ф15.4: FlightSearch.FormatCompass (N/E/S/W)",
            (FlightSearch.FormatCompass(Vector3.Forward) == "000° N" &&
             FlightSearch.FormatCompass(Vector3.Right) == "090° E" &&
             FlightSearch.FormatCompass(Vector3.Back) == "180° S" &&
             FlightSearch.FormatCompass(Vector3.Left) == "270° W")
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        var fsOsm = new OsmData();
        fsOsm.Nodes.Add(new OsmNode
        {
            Id = 97001, Lat = 46.7052, Lon = 38.2082,
            Tags = new() { { "name", "Красная площадь" }, { "place", "square" } },
        });
        fsOsm.Ways.Add(new OsmWay
        {
            Id = 97002,
            Geometry = new[] { new[] { 46.7055, 38.2085 }, new[] { 46.7058, 38.2088 } },
            Tags = new() { { "building", "yes" }, { "addr:street", "Тверская" }, { "addr:housenumber", "12" } },
        });
        var fsIdx = FlightSearch.BuildIndex(fsOsm, awGrid, awFrame, 1500f);
        var q1 = FlightSearch.Query(fsIdx, "Красная");
        var q2 = FlightSearch.Query(fsIdx, "Тверская, 12");
        CheckTag("Ф15.4: FlightSearch.BuildIndex + Query (название и адрес)",
            (fsIdx.Count == 2 && q1.Count == 1 && q2.Count == 1 && q2[0].Title == "Тверская, 12")
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф16.3 (v0.72): сверка всех форм крыш wiki key:roof:shape + атлас 19 корпусов
        string[] wikiShapes =
        {
            "gabled", "hipped", "half-hipped", "pyramidal", "cone", "skillion",
            "gambrel", "mansard", "dome", "onion", "round", "saltbox",
            "double_saltbox", "quadruple_saltbox", "sawtooth", "butterfly",
            "cross_gabled", "quatrefoil", "plants",
        };
        var flatOsm = new OsmData();
        flatOsm.Ways.Add(new OsmWay
        {
            Id = 98000,
            Geometry = new[]
            {
                new[] { 46.7050, 38.2080 }, new[] { 46.7053, 38.2080 },
                new[] { 46.7053, 38.2084 }, new[] { 46.7050, 38.2084 },
                new[] { 46.7050, 38.2080 },
            },
            Tags = new() { { "building", "yes" }, { "height", "6" }, { "roof:shape", "flat" } },
        });
        int flatVerts = OsmMeshBuilder.Build(flatOsm, awGrid, awFrame).Vertices;
        bool allShapesOk = true;
        foreach (string sh in wikiShapes)
        {
            var shOsm = new OsmData();
            shOsm.Ways.Add(new OsmWay
            {
                Id = 98001,
                Geometry = flatOsm.Ways[0].Geometry,
                Tags = new() { { "building", "yes" }, { "height", "6" }, { "roof:shape", sh }, { "roof:height", "3" } },
            });
            var shRes = OsmMeshBuilder.Build(shOsm, awGrid, awFrame);
            float maxRoofY = float.MinValue;
            foreach (var v in VertArray(shRes.BuildingsPick ?? shRes.Buildings))
                if (v.Y > maxRoofY) maxRoofY = v.Y;
            if (shRes.Vertices <= 0 || shRes.RoofRejectedCount != 0 || shRes.RoofShapedCount != 1 ||
                (sh != "plants" && maxRoofY < 7.5f))
            {
                GD.PrintErr($"[selftest] roof:shape '{sh}' fail: verts={shRes.Vertices} shaped={shRes.RoofShapedCount} rej={shRes.RoofRejectedCount} maxY={maxRoofY:F2}");
                allShapesOk = false;
            }
        }
        bool asciiFallbackOk =
            BuildingSpec.ShapeFromTag("asciishape_garbage") == BuildingSpec.RoofShape.Flat &&
            BuildingSpec.ShapeFromTag("///---") == BuildingSpec.RoofShape.Flat &&
            OsmMeshBuilder.RoofFlatReason(BuildingSpec.RoofShape.Flat, "///---", false, 4, 100) != null;
        var atlasMesh = OsmMeshBuilder.BuildDemoBuildings(awGrid, 500f, 500f);
        CheckTag("Ф16.3: все 19 форм wiki roof:shape + фолбэк asciishape + атлас BuildDemoBuildings",
            (allShapesOk && asciiFallbackOk && atlasMesh != null && atlasMesh.GetSurfaceCount() > 0)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф16.4/WP-A: модели партии yeysk_props_f16 + тинт брендов ПВЗ +
        // семейства киосков shop=*
        bool wpaModelsOk = true;
        foreach (string m in new[] {
                     "infra/pvz_box", "amenity/kiosk_food", "amenity/kiosk_retail",
                     "amenity/kiosk_service", "infra/car_wash", "infra/vending_ticket",
                     "infra/vending_coffee", "infra/vending_water", "park/bike_repair",
                     "infra/guard_booth", "infra/luggage_lockers", "infra/payphone",
                     "infra/photo_booth", "infra/air_compressor", "infra/grit_bin",
                     "traffic/moto_lowpoly" })
            if (ObjLoader.Get(m) == null)
            {
                GD.PrintErr($"[selftest] WP-A: модель '{m}' не найдена");
                wpaModelsOk = false;
            }
        Color TintOf(string brand) => OsmMeshBuilder.PoiBrandTint(
            new Dictionary<string, string> { ["brand"] = brand });
        bool wpaLogicOk =
            TintOf("Wildberries") is { R: > 0.8f, G: < 0.05f } &&
            TintOf("OZON") is { B: > 0.9f, R: < 0.05f } &&
            TintOf("Яндекс Маркет") is { G: > 0.7f, B: < 0.1f } &&
            TintOf("Ромашка") == default &&
            OsmMeshBuilder.PoiBrandTint(new Dictionary<string, string>()) == default &&
            OsmMeshBuilder.KioskFamily("bakery") == "amenity/kiosk_food" &&
            OsmMeshBuilder.KioskFamily("hairdresser") == "amenity/kiosk_service" &&
            OsmMeshBuilder.KioskFamily("electronics") == "amenity/kiosk_retail" &&
            OsmMeshBuilder.KioskFamily("supermarket") == "amenity/kiosk_retail";
        CheckTag("Ф16.4/WP-A: 16 моделей партии + тинт WB/Ozon/Яндекс + семейства shop=*",
            (wpaModelsOk && wpaLogicOk) ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));

        // Ф16.4/WP-A: сквозной Build — ветки ПВЗ (с тинтом body), киоск-
        // семейств shop=*, vending-подтип, мотопарковка и таблица аменити
        var osmWPA = new OsmData();
        osmWPA.Nodes.Add(new OsmNode { Id = 161001, Lat = 46.7051, Lon = 38.2081,
            Tags = new() { { "shop", "outpost" }, { "brand", "Wildberries" } } });
        osmWPA.Nodes.Add(new OsmNode { Id = 161002, Lat = 46.7052, Lon = 38.2082,
            Tags = new() { { "shop", "electronics" } } });
        osmWPA.Nodes.Add(new OsmNode { Id = 161003, Lat = 46.7053, Lon = 38.2083,
            Tags = new() { { "shop", "hairdresser" } } });
        osmWPA.Nodes.Add(new OsmNode { Id = 161004, Lat = 46.7054, Lon = 38.2084,
            Tags = new() { { "amenity", "vending_machine" }, { "vending", "coffee" } } });
        osmWPA.Nodes.Add(new OsmNode { Id = 161005, Lat = 46.7055, Lon = 38.2085,
            Tags = new() { { "amenity", "motorcycle_parking" } } });
        osmWPA.Nodes.Add(new OsmNode { Id = 161006, Lat = 46.7056, Lon = 38.2086,
            Tags = new() { { "amenity", "car_wash" } } });
        osmWPA.Nodes.Add(new OsmNode { Id = 161007, Lat = 46.7057, Lon = 38.2087,
            Tags = new() { { "amenity", "grit_bin" } } });
        osmWPA.Nodes.Add(new OsmNode { Id = 161008, Lat = 46.7058, Lon = 38.2088,
            Tags = new() { { "shop", "fuel" } } });
        var resWPA = OsmMeshBuilder.Build(osmWPA, awGrid, awFrame);
        var namesWPA = new HashSet<string>();
        foreach (var pg in resWPA.Poi) namesWPA.Add(pg.Name);
        bool wpaBuilt =
            namesWPA.Contains("obj_infra_pvz_box_base") &&
            namesWPA.Contains("obj_infra_pvz_box_body") &&
            namesWPA.Contains("obj_amenity_kiosk_retail") &&
            namesWPA.Contains("obj_amenity_kiosk_service") &&
            namesWPA.Contains("obj_infra_vending_coffee") &&
            namesWPA.Contains("obj_traffic_moto_lowpoly") &&
            namesWPA.Contains("obj_infra_car_wash") &&
            namesWPA.Contains("obj_infra_grit_bin") &&
            namesWPA.Contains("obj_infra_fuel_pump");
        CheckTag("Ф16.4/WP-A: Build — ПВЗ(тинт)/киоски/vending/мото/таблица/АЗС",
            wpaBuilt ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        if (!wpaBuilt)
            GD.PrintErr("[selftest] WP-A группы: [" +
                string.Join(", ", namesWPA) + "]");

        // Ф16.4/WP-B: подложки зон (LanduseStyle) + инвентарь — павильоны
        // коммерции и пром-объекты сквозным Build
        bool wpbColorsOk =
            OsmMeshBuilder.LanduseStyle(
                new Dictionary<string, string> { ["landuse"] = "residential" },
                out Color colRes) && colRes.R > 0.55f && colRes.B < 0.50f &&
            OsmMeshBuilder.LanduseStyle(
                new Dictionary<string, string> { ["landuse"] = "garages" }, out _) &&
            OsmMeshBuilder.LanduseStyle(
                new Dictionary<string, string> { ["landuse"] = "construction" }, out _) &&
            OsmMeshBuilder.LanduseStyle(
                new Dictionary<string, string> { ["landuse"] = "religious" }, out _) &&
            OsmMeshBuilder.LanduseStyle(
                new Dictionary<string, string> { ["landuse"] = "plant_nursery" }, out _) &&
            !OsmMeshBuilder.LanduseStyle(
                new Dictionary<string, string> { ["landuse"] = "zzz_unknown" }, out _);
        var osmWPB = new OsmData();
        osmWPB.Ways.Add(new OsmWay
        {
            Id = 162001,
            Geometry = new[]
            {
                new[] { 46.7050, 38.2080 }, new[] { 46.7050, 38.2094 },
                new[] { 46.7059, 38.2094 }, new[] { 46.7059, 38.2080 },
                new[] { 46.7050, 38.2080 },
            },
            Tags = new() { { "landuse", "commercial" } },
        });
        osmWPB.Ways.Add(new OsmWay
        {
            Id = 162002,
            Geometry = new[]
            {
                new[] { 46.7060, 38.2080 }, new[] { 46.7060, 38.2092 },
                new[] { 46.7064, 38.2092 }, new[] { 46.7064, 38.2080 },
                new[] { 46.7060, 38.2080 },
            },
            Tags = new() { { "landuse", "industrial" } },
        });
        var resWPB = OsmMeshBuilder.Build(osmWPB, awGrid, awFrame);
        var namesWPB = new HashSet<string>();
        foreach (var pg in resWPB.Poi) namesWPB.Add(pg.Name);
        bool wpbBuilt = namesWPB.Contains("obj_amenity_kiosk_retail") &&
            (namesWPB.Contains("obj_infra_genset_container") ||
             namesWPB.Contains("obj_infra_switchgear_box"));
        CheckTag("Ф16.4/WP-B: подложки residential/garages/construction/religious + Build павильон/пром",
            (wpbColorsOk && wpbBuilt) ? new Color(0, 1, 0) : new Color(1, 0, 0),
            new Color(0, 1, 0));
        if (!(wpbColorsOk && wpbBuilt))
            GD.PrintErr("[selftest] WP-B: colors=" + wpbColorsOk +
                        " группы: [" + string.Join(", ", namesWPB) + "]");

        // Ф16.4/WP-C: power-узлы (генератор/РТП) и военные площадки
        // (плац, полоса препятствий, верфь) сквозным Build
        var osmWPC = new OsmData();
        osmWPC.Nodes.Add(new OsmNode { Id = 163001, Lat = 46.7051, Lon = 38.2081,
            Tags = new() { { "power", "generator" } } });
        osmWPC.Nodes.Add(new OsmNode { Id = 163002, Lat = 46.7052, Lon = 38.2082,
            Tags = new() { { "power", "switchgear" } } });
        osmWPC.Ways.Add(new OsmWay
        {
            Id = 163003,
            Geometry = new[]
            {
                new[] { 46.7050, 38.2080 }, new[] { 46.7050, 38.2086 },
                new[] { 46.7053, 38.2086 }, new[] { 46.7053, 38.2080 },
                new[] { 46.7050, 38.2080 },
            },
            Tags = new() { { "military", "parade_ground" } },
        });
        osmWPC.Ways.Add(new OsmWay
        {
            Id = 163004,
            Geometry = new[]
            {
                new[] { 46.7054, 38.2080 }, new[] { 46.7054, 38.2085 },
                new[] { 46.7057, 38.2085 }, new[] { 46.7057, 38.2080 },
                new[] { 46.7054, 38.2080 },
            },
            Tags = new() { { "military", "obstacle_course" } },
        });
        osmWPC.Ways.Add(new OsmWay
        {
            Id = 163005,
            Geometry = new[]
            {
                new[] { 46.7058, 38.2080 }, new[] { 46.7058, 38.2085 },
                new[] { 46.7060, 38.2085 }, new[] { 46.7060, 38.2080 },
                new[] { 46.7058, 38.2080 },
            },
            Tags = new() { { "waterway", "boatyard" } },
        });
        var resWPC = OsmMeshBuilder.Build(osmWPC, awGrid, awFrame);
        var namesWPC = new HashSet<string>();
        foreach (var pg in resWPC.Poi) namesWPC.Add(pg.Name);
        bool wpcBuilt =
            namesWPC.Contains("obj_infra_genset_container") &&
            namesWPC.Contains("obj_infra_switchgear_box") &&
            namesWPC.Contains("obj_park_obstacle_wall") &&
            namesWPC.Contains("obj_port_keel_blocks") &&
            resWPC.Pickables.Any(p => p.Category == "military");
        CheckTag("Ф16.4/WP-C: генератор/РТП узлы + плац/полоса препятствий/верфь",
            wpcBuilt ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        if (!wpcBuilt)
            GD.PrintErr("[selftest] WP-C группы: [" +
                string.Join(", ", namesWPC) + "] пиклы: " +
                resWPC.Pickables.Count);

        // Ф16.4/WP-D: бани/надгробия/колодцы/голубятни/звонницы/метео/
        // обелиски + кемпинг — сквозной Build
        var osmWPD = new OsmData();
        osmWPD.Nodes.Add(new OsmNode { Id = 164001, Lat = 46.7051, Lon = 38.2081,
            Tags = new() { { "leisure", "sauna" } } });
        osmWPD.Nodes.Add(new OsmNode { Id = 164002, Lat = 46.7052, Lon = 38.2082,
            Tags = new() { { "historic", "tomb" }, { "religion", "christian" } } });
        osmWPD.Nodes.Add(new OsmNode { Id = 164003, Lat = 46.7053, Lon = 38.2083,
            Tags = new() { { "man_made", "water_well" } } });
        osmWPD.Nodes.Add(new OsmNode { Id = 164004, Lat = 46.7054, Lon = 38.2084,
            Tags = new() { { "man_made", "dovecote" } } });
        osmWPD.Nodes.Add(new OsmNode { Id = 164005, Lat = 46.7055, Lon = 38.2085,
            Tags = new() { { "man_made", "campanile" } } });
        osmWPD.Nodes.Add(new OsmNode { Id = 164006, Lat = 46.7056, Lon = 38.2086,
            Tags = new() { { "man_made", "weather_station" } } });
        osmWPD.Nodes.Add(new OsmNode { Id = 164007, Lat = 46.7057, Lon = 38.2087,
            Tags = new() { { "historic", "obelisk" } } });
        osmWPD.Ways.Add(new OsmWay
        {
            Id = 164008,
            Geometry = new[]
            {
                new[] { 46.7058, 38.2080 }, new[] { 46.7058, 38.2085 },
                new[] { 46.7060, 38.2085 }, new[] { 46.7060, 38.2080 },
                new[] { 46.7058, 38.2080 },
            },
            Tags = new() { { "leisure", "caravan_site" } },
        });
        var resWPD = OsmMeshBuilder.Build(osmWPD, awGrid, awFrame);
        var namesWPD = new HashSet<string>();
        foreach (var pg in resWPD.Poi) namesWPD.Add(pg.Name);
        bool wpdBuilt =
            namesWPD.Contains("obj_landmark_sauna_log") &&
            (namesWPD.Contains("obj_landmark_gravestone") ||
             namesWPD.Contains("obj_landmark_gravestone_cross")) &&
            namesWPD.Contains("obj_landmark_water_well") &&
            namesWPD.Contains("obj_landmark_dovecote") &&
            namesWPD.Contains("obj_landmark_campanile") &&
            namesWPD.Contains("obj_infra_weather_shelter") &&
            namesWPD.Contains("obj_landmark_obelisk") &&
            namesWPD.Contains("obj_beach_caravan_trailer");
        CheckTag("Ф16.4/WP-D: баня/надгробие/колодец/голубятня/звонница/метео/обелиск/кемпинг",
            wpdBuilt ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        if (!wpdBuilt)
            GD.PrintErr("[selftest] WP-D группы: [" +
                string.Join(", ", namesWPD) + "]");

        // Ф16.5 (v0.73): таблички и вывески (shop/memorial=plaque/monument/bus_stop)
        var sgOsm = new OsmData();
        sgOsm.Ways.Add(new OsmWay
        {
            Id = 99100,
            Geometry = new[] { new[] { 46.7050, 38.2080 }, new[] { 46.7060, 38.2080 } },
            Tags = new() { { "highway", "residential" } },
        });
        sgOsm.Nodes.Add(new OsmNode { Id = 99101, Lat = 46.7055, Lon = 38.2081, Tags = new() { { "shop", "bakery" }, { "name", "Булочная №1" } } });
        sgOsm.Nodes.Add(new OsmNode { Id = 99102, Lat = 46.7056, Lon = 38.2081, Tags = new() { { "historic", "memorial" }, { "memorial", "plaque" }, { "name", "Дом Гоголя" } } });
        sgOsm.Nodes.Add(new OsmNode { Id = 99103, Lat = 46.7057, Lon = 38.2081, Tags = new() { { "historic", "monument" }, { "name", "Памятник" } } });
        sgOsm.Nodes.Add(new OsmNode { Id = 99104, Lat = 46.7058, Lon = 38.2081, Tags = new() { { "highway", "bus_stop" }, { "name", "Порт" } } });
        var sgRoadIdx = OsmMeshBuilder.BuildRoadSpatialIndex(sgOsm.Ways, awFrame);
        var sgSpecs = SignageBuilder.ExtractSigns(sgOsm, awGrid, awFrame, sgRoadIdx, 1500f);
        var sgHost = new Node3D();
        int sgBuilt = SignageBuilder.Build(sgOsm, awGrid, awFrame, sgRoadIdx, sgHost, true);
        var sgContainer = sgHost.GetNodeOrNull<Node3D>("osm_signs");
        CheckTag("Ф16.5: SignageBuilder вывески/доски/памятники/остановки + батчинг MultiMesh",
            (sgSpecs.Count == 4 && sgBuilt == 4 && sgContainer != null && sgContainer.GetChildCount() >= 6)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        sgHost.Free();

        // Ф16.4 WP-E/F: природа/вода, барьеры, спец-здания, вывески и nilog
        NotImplementedLog.Reset();
        var wpefOsm = new OsmData();
        wpefOsm.Nodes.Add(new OsmNode { Id = 99501, Lat = 46.7051, Lon = 38.2081, Tags = new() { { "natural", "tree_stump" } } });
        wpefOsm.Nodes.Add(new OsmNode { Id = 99502, Lat = 46.7052, Lon = 38.2082, Tags = new() { { "historic", "cannon" } } });
        wpefOsm.Nodes.Add(new OsmNode { Id = 99503, Lat = 46.7053, Lon = 38.2083, Tags = new() { { "barrier", "metal_detector" } } });
        wpefOsm.Nodes.Add(new OsmNode { Id = 99504, Lat = 46.7054, Lon = 38.2084, Tags = new() { { "emergency", "water_rescue" } } });
        wpefOsm.Nodes.Add(new OsmNode { Id = 99505, Lat = 46.7055, Lon = 38.2085, Tags = new() { { "emergency", "fire_service_inlet" } } });
        wpefOsm.Nodes.Add(new OsmNode { Id = 99506, Lat = 46.7056, Lon = 38.2086, Tags = new() { { "railway", "halt" } } });
        wpefOsm.Ways.Add(new OsmWay
        {
            Id = 99510,
            Geometry = new[] { new[] { 46.7050, 38.2080 }, new[] { 46.7060, 38.2080 } },
            Tags = new() { { "natural", "earth_bank" } },
        });
        wpefOsm.Ways.Add(new OsmWay
        {
            Id = 99511,
            Geometry = new[] { new[] { 46.7050, 38.2090 }, new[] { 46.7060, 38.2090 } },
            Tags = new() { { "waterway", "fairway" } },
        });
        wpefOsm.Ways.Add(new OsmWay
        {
            Id = 99512,
            Geometry = new[]
            {
                new[] { 46.7050, 38.2085 }, new[] { 46.7052, 38.2085 },
                new[] { 46.7052, 38.2087 }, new[] { 46.7050, 38.2087 },
                new[] { 46.7050, 38.2085 },
            },
            Tags = new() { { "building", "greenhouse" }, { "height", "3" } },
        });
        var wpefRes = OsmMeshBuilder.Build(wpefOsm, awGrid, awFrame);
        var ghSpec = BuildingSpec.Parse(new() { { "building", "greenhouse" } }, Colors.White);
        CheckTag("Ф16.4 WP-E/F: tree_stump/cannon/metal_detector/earth_bank/fairway/greenhouse + nilog=0",
            (wpefRes.PoiCount >= 5 && wpefRes.BarrierCount >= 1 && wpefRes.LanduseCount >= 1 &&
             wpefRes.WaterCount >= 1 && ghSpec.WallMatKey == "glass" &&
             !NotImplementedLog.Has("natural", "tree_stump") &&
             !NotImplementedLog.Has("barrier", "metal_detector"))
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф16.6 (v0.75): общественный транспорт (route=bus|trolleybus|tram + стоянка + щиты остановок)
        var ptOsm = new OsmData();
        ptOsm.Nodes.Add(new OsmNode { Id = 99601, Lat = 46.7053, Lon = 38.2080, Tags = new() { { "highway", "bus_stop" }, { "name", "Вокзал" } } });
        ptOsm.Ways.Add(new OsmWay
        {
            Id = 99610,
            Geometry = new[] { new[] { 46.7050, 38.2080 }, new[] { 46.7055, 38.2080 } },
            Tags = new() { { "highway", "secondary" } },
        });
        ptOsm.Ways.Add(new OsmWay
        {
            Id = 99611,
            Geometry = new[] { new[] { 46.7055, 38.2080 }, new[] { 46.7062, 38.2080 } },
            Tags = new() { { "highway", "secondary" } },
        });
        ptOsm.Relations.Add(new OsmRelation
        {
            Id = 99620,
            Tags = new() { { "type", "route" }, { "route", "bus" }, { "ref", "7" } },
            Members = new()
            {
                new OsmMember { Type = "node", Ref = 99601, Role = "stop" },
                new OsmMember { Type = "way", Ref = 99610, Role = "" },
                new OsmMember { Type = "way", Ref = 99611, Role = "" },
            },
        });
        ptOsm.Relations.Add(new OsmRelation
        {
            Id = 99621,
            Tags = new() { { "type", "route" }, { "route", "trolleybus" }, { "ref", "3" } },
            Members = new()
            {
                new OsmMember { Type = "node", Ref = 99601, Role = "stop" },
                new OsmMember { Type = "way", Ref = 99610, Role = "" },
                new OsmMember { Type = "way", Ref = 99611, Role = "" },
            },
        });
        var ptData = PublicTransit.BuildTransitData(ptOsm, awGrid, awFrame, 1500f);
        var ptRes = new OsmMeshBuilder.Result { Transit = ptData };
        var ptHost = new Node3D();
        var ptNode = LivingCity.Mount(ptRes, ptHost, false);
        ptNode?.Step(1.0f);
        var ptSigns = SignageBuilder.ExtractSigns(ptOsm, awGrid, awFrame, null, 1500f, -1, ptData.StopRoutes);
        var busM = LivingCity.GetVehicleMesh(LivingCity.TrafficKind.Bus, false);
        var trolleyM = LivingCity.GetVehicleMesh(LivingCity.TrafficKind.Trolleybus, true);
        CheckTag("Ф16.6: маршруты ПТ (bus+trolleybus), остановки, щит с маршрутами и меши",
            (ptData.Routes.Count == 2 && ptData.Routes[0].StopDists.Length == 1 &&
             ptNode != null && ptNode.BusCount >= 1 && ptNode.TrolleyCount >= 1 &&
             ptSigns.Count == 1 && ptSigns[0].Text.Contains("7") && ptSigns[0].Text.Contains("Тб3") &&
             busM != null && trolleyM != null)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        ptHost.Free();

        // Ф16.8 (v0.76): трафик с учётом разметки полос (lanes/turn:lanes/стоп-линии)
        var rs2Way = RoadSpec.Parse(new() { { "lanes", "4" }, { "turn:lanes", "left|through;right" } }, "secondary");
        var (f2, b2) = RoadSpec.ComputeLaneCenters(rs2Way);
        var rs1Way = RoadSpec.Parse(new() { { "oneway", "yes" }, { "lanes", "2" } }, "primary");
        var (f1, b1) = RoadSpec.ComputeLaneCenters(rs1Way);
        CheckTag("Ф16.8: RoadSpec.ComputeLaneCenters (4-пол. двусторонняя и 2-пол. односторонняя)",
            (f2.Length == 2 && b2.Length == 2 && f2[0] > 0f && f2[1] > f2[0] &&
             f1.Length == 2 && b1.Length == 0 && f1[0] < 0f && f1[1] > 0f)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        var sigSegs = new List<LivingCity.TrafficSegment>
        {
            new(LivingCity.TrafficKind.Car,
                new[] { new Vector3(0, 0, 0), new Vector3(120, 0, 0) },
                14f, f2[0], false, f2, b2, "left|right"),
        };
        var sigStops = new List<Vector3> { new(60f, 0f, 0f) };
        var sigPaths = LivingCity.BuildTrafficPaths(sigSegs, sigStops);
        Vector3 pFwd = LivingCity.SamplePath(sigPaths[0], 30f, false, out _, f2[1]);
        Vector3 pBwd = LivingCity.SamplePath(sigPaths[0], 30f, true, out _, b2[1]);
        CheckTag("Ф16.8: полосы встречки разведены (Z_fwd != Z_bwd) и стоп-линия спроецирована",
            (sigPaths.Count == 1 && sigPaths[0].SignalDists is { Length: 1 } &&
             pFwd.Z > 1.0f && pBwd.Z < -1.0f)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Ф16.9 (v0.77): жители города — пешеходные маршруты, 4 силуэта и группы у остановок/скамеек
        var pedSegsT = new List<LivingCity.PedestrianSegment>
        {
            new(new[] { new Vector3(0, 0, 0), new Vector3(40, 0, 0) }, false),
            new(new[] { new Vector3(40.1f, 0, 0), new Vector3(85, 0, 0) }, true),
        };
        var pedSigsT = new List<Vector3> { new(42f, 0f, 0f) };
        var pedPathsT = LivingCity.BuildPedestrianPaths(pedSegsT, pedSigsT);
        var pedM0 = LivingCity.GetPedestrianMesh(0);
        var pedM3 = LivingCity.GetPedestrianMesh(3);
        var pedRes = new OsmMeshBuilder.Result
        {
            PedPaths = pedPathsT,
            PedHangouts = new List<LivingCity.PedHangout>
            {
                new(new Vector3(10, 0, 3), Vector3.Forward, LivingCity.PedHangoutKind.BusStop),
                new(new Vector3(20, 0, 3), Vector3.Right, LivingCity.PedHangoutKind.Bench),
            },
        };
        var pedHost = new Node3D();
        var pedLc = LivingCity.Mount(pedRes, pedHost, false);
        pedLc?.Step(0.5f);
        CheckTag("Ф16.9: пешеходный граф (склейка+сигнал), 4 силуэта и Mount+Step",
            (pedPathsT.Count == 1 && pedPathsT[0].TotalLen > 80f &&
             pedPathsT[0].SignalDists is { Length: 1 } &&
             pedM0 != null && pedM3 != null &&
             pedLc != null && pedLc.PedCount >= 12)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        pedHost.Free();

        // Ф16.10 (v0.78): динамическое время суток, погода lerp и процедурный sky-шейдер
        bool okAuto = DynamicSky.ParseDaytime("auto", out _, out bool isAuto) && isAuto;
        bool okHhmm = DynamicSky.ParseDaytime("19:30", out float h1930, out bool isAuto2) &&
                      !isAuto2 && MathF.Abs(h1930 - 19.5f) < 0.01f;
        var stDay = DynamicSky.Evaluate(13.0f, GfxEnvironment.WeatherPreset.Clear, GfxEnvironment.WeatherPreset.Clear, 1f);
        var stNight = DynamicSky.Evaluate(23.5f, GfxEnvironment.WeatherPreset.Clear, GfxEnvironment.WeatherPreset.Clear, 1f);
        var stRain = DynamicSky.Evaluate(13.0f, GfxEnvironment.WeatherPreset.Clear, GfxEnvironment.WeatherPreset.Rain, 1f);
        var skyMatT = DynamicSky.CreateSkyMaterial(DynamicSky.SkyMode.Volumetric, stDay);
        CheckTag("Ф16.10: DynamicSky (auto/hh:mm, день/ночь/дождь lerp и SkyShader)",
            (okAuto && okHhmm &&
             stDay.SunEnergy > stNight.SunEnergy && !stDay.IsNightLights && stNight.IsNightLights &&
             stRain.CloudCoverage > stDay.CloudCoverage && stRain.FogDensity > stDay.FogDensity &&
             skyMatT != null && skyMatT.Shader != null)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // UI & RenderSettings (v0.79): сохранение/загрузка и неперезаписывающий ApplyToEnv
        string tmpSetPath = Path.Combine(Path.GetTempPath(), $"gor_test_settings_{System.Environment.ProcessId}.json");
        var rsOut = new RenderSettings
        {
            StreamingEnabled = false,
            GrassEnabled = false,
            GrassBudget = 5000,
            LabelsEnabled = false,
            Weather = "rain",
            SkyMode = "volumetric",
        };
        bool savedOk = rsOut.Save(tmpSetPath);
        var rsLoaded = RenderSettings.Load(tmpSetPath);
        try { if (File.Exists(tmpSetPath)) File.Delete(tmpSetPath); } catch { }
        CheckTag("UI/Settings: RenderSettings Save/Load roundtrip",
            (savedOk && !rsLoaded.StreamingEnabled && !rsLoaded.GrassEnabled &&
             rsLoaded.GrassBudget == 5000 && !rsLoaded.LabelsEnabled &&
             rsLoaded.Weather == "rain" && rsLoaded.SkyMode == "volumetric")
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // UI/Map (v0.80): зум до z16 + roundtrip координат z16
        var (z16x, z16y) = MapMath.LatLonToPx(16, 46.715, 38.285);
        var (r16lat, r16lon) = MapMath.PxToLatLon(16, z16x, z16y);
        CheckTag("UI/Map: MaxZoom == 16 и точность LatLonToPx на z16",
            (MapOverlay.MaxZoom == 16 &&
             Math.Abs(r16lat - 46.715) < 1e-5 && Math.Abs(r16lon - 38.285) < 1e-5)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // Фиксы: landuse-фильтр рендера, провода только с power, nested relation, roof:height от площади, окна день/ночь
        bool luFilterOk =
            OsmMeshBuilder.ShouldRenderLanduse(new() { ["landuse"] = "forest" }) &&
            OsmMeshBuilder.ShouldRenderLanduse(new() { ["natural"] = "beach" }) &&
            OsmMeshBuilder.ShouldRenderLanduse(new() { ["leisure"] = "pitch" }) &&
            !OsmMeshBuilder.ShouldRenderLanduse(new() { ["landuse"] = "residential" }) &&
            !OsmMeshBuilder.ShouldRenderLanduse(new() { ["landuse"] = "industrial" });
        float rSmall = BuildingSpec.DefaultRoofHeight(BuildingSpec.RoofShape.Gable, 10f, 3f, 9f);
        float rLarge = BuildingSpec.DefaultRoofHeight(BuildingSpec.RoofShape.Gable, 10f, 12f, 400f);
        var stDayW = DynamicSky.Evaluate(14.0f, GfxEnvironment.WeatherPreset.Clear, GfxEnvironment.WeatherPreset.Clear, 1f);
        var stNightW = DynamicSky.Evaluate(23.0f, GfxEnvironment.WeatherPreset.Clear, GfxEnvironment.WeatherPreset.Clear, 1f);
        OsmMeshBuilder.SetNightEmission(false, 0f);
        var sfDay = OsmMeshBuilder.ShopfrontMat() as StandardMaterial3D;
        bool winOffDay = sfDay != null && !sfDay.EmissionEnabled;
        OsmMeshBuilder.SetNightEmission(true, 1f);
        bool winOnNight = sfDay != null && sfDay.EmissionEnabled;
        bool litNow = GfxEnvironment.IsLitMode(GfxEnvironment.ActivePreset);
        OsmMeshBuilder.SetNightEmission(litNow, litNow ? 1f : 0f);

        var osmNest = new OsmData();
        osmNest.Ways.Add(new OsmWay
        {
            Id = 99001,
            Geometry = new[]
            {
                new[] { 46.7000, 38.2000 }, new[] { 46.7000, 38.2010 },
                new[] { 46.7008, 38.2010 }, new[] { 46.7008, 38.2000 },
                new[] { 46.7000, 38.2000 },
            },
        });
        osmNest.Ways.Add(new OsmWay
        {
            Id = 99002,
            Geometry = new[]
            {
                new[] { 46.7000, 38.2000 }, new[] { 46.7010, 38.2000 },
            },
            Tags = new() { { "highway", "residential" } },
        });
        osmNest.Relations.Add(new OsmRelation
        {
            Id = 99010,
            Tags = new() { { "type", "multipolygon" } },
            Members = new() { new OsmMember { Type = "way", Ref = 99001, Role = "outer" } },
        });
        osmNest.Relations.Add(new OsmRelation
        {
            Id = 99011,
            Tags = new() { { "type", "multipolygon" }, { "building", "yes" } },
            Members = new() { new OsmMember { Type = "relation", Ref = 99010, Role = "outer" } },
        });
        var resNest = OsmMeshBuilder.Build(osmNest, awGrid, awFrame);
        CheckTag("Фиксы: landuse-рендер, провода power-only, nested relation, roof:height(area), окна день/ночь",
            (luFilterOk && rSmall >= 1.2f && rLarge > rSmall + 1.0f &&
             stDayW.WindowFactor < 0.01f && stNightW.WindowFactor > 0.99f &&
             winOffDay && winOnNight &&
             resNest.PowerPoleCount == 0 && resNest.BuildingCount >= 1)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // v0.82: SatelliteZoom в RenderSettings, IsNearDoor (окна/двери), FindIncompleteBuildingAndWater
        var rsSat = new RenderSettings { SatelliteZoom = 16 };
        rsSat.ApplyToEnv(overwrite: true);
        bool satEnvOk = System.Environment.GetEnvironmentVariable("GOR_SATELLITE_ZOOM") == "16";
        bool doorNearOk = OsmMeshBuilder.IsNearDoor(
            new Vector3(0, 0, 0), new Vector3(3, 0, 0),
            new List<Vector2> { new(1.5f, 0.1f) }) &&
            !OsmMeshBuilder.IsNearDoor(
            new Vector3(0, 0, 0), new Vector3(3, 0, 0),
            new List<Vector2> { new(10f, 5f) });
        var incOsm = new OsmData();
        incOsm.Nodes.Add(new OsmNode { Id = 1, Lat = 46.7, Lon = 38.2 });
        incOsm.Ways.Add(new OsmWay
        {
            Id = 10,
            NodeIds = new long[] { 1, 2, 3 },
            Geometry = new[] { new[] { 46.7, 38.2 } },
            Tags = new() { { "building", "yes" } },
        });
        incOsm.Relations.Add(new OsmRelation
        {
            Id = 20,
            Tags = new() { { "natural", "water" }, { "type", "multipolygon" } },
            Members = new List<OsmMember> { new() { Type = "way", Ref = 999, Role = "outer" } },
        });
        var (iw, ir, mn) = OsmLoader.FindIncompleteBuildingAndWater(incOsm);
        CheckTag("v0.82: SatelliteZoom, IsNearDoor и FindIncompleteBuildingAndWater",
            (satEnvOk && doorNearOk && iw.Contains(10) && ir.Contains(20) && mn.Contains(2) && mn.Contains(3))
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // v0.83: SignageBuilder way-мемориал с ForwardOffset + MaterialOverride
        var sgWayOsm = new OsmData();
        sgWayOsm.Ways.Add(new OsmWay
        {
            Id = 83001,
            Geometry = new[]
            {
                new[] { 46.7050, 38.2080 }, new[] { 46.7050, 38.2081 },
                new[] { 46.7051, 38.2081 }, new[] { 46.7051, 38.2080 },
            },
            Tags = new() { { "historic", "memorial" }, { "name", "Михаил Андреевич Глузский" } },
        });
        var sgWaySpecs = SignageBuilder.ExtractSigns(sgWayOsm, awGrid, awFrame, null, 1500f);
        var sgWayHost = new Node3D();
        int sgWayBuilt = SignageBuilder.Build(sgWayOsm, awGrid, awFrame, null, sgWayHost, false);
        var sgPlateNode = sgWayHost.GetNodeOrNull<MultiMeshInstance3D>("osm_signs/sign_plates_BronzeGranite");
        CheckTag("v0.83: SignageBuilder way-мемориал, ForwardOffset и MaterialOverride",
            (sgWaySpecs.Count == 1 && sgWaySpecs[0].ForwardOffset > 0.4f &&
             sgWayBuilt == 1 && sgPlateNode?.MaterialOverride != null)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        sgWayHost.Free();

        // v0.83.1: BuildAddressLabels без лимита 500 + «16/1, Пушкинская улица»
        var addrOsm = new OsmData();
        for (int ai = 0; ai < 600; ai++)
        {
            double dlat = (ai / 25) * 0.0002;
            double dlon = (ai % 25) * 0.0002;
            addrOsm.Ways.Add(new OsmWay
            {
                Id = 90000 + ai,
                Geometry = new[]
                {
                    new[] { 46.7010 + dlat, 38.2010 + dlon },
                    new[] { 46.7010 + dlat, 38.2011 + dlon },
                    new[] { 46.7011 + dlat, 38.2011 + dlon },
                    new[] { 46.7011 + dlat, 38.2010 + dlon },
                    new[] { 46.7010 + dlat, 38.2010 + dlon },
                },
                Tags = new()
                {
                    { "building", "yes" },
                    { "addr:housenumber", ai == 599 ? "16/1" : ai.ToString() },
                    { "addr:street", "Пушкинская улица" },
                },
            });
        }
        var addrHost = new Node3D();
        var mainInst = new Main();
        int addrPlaced = mainInst.BuildAddressLabels(addrOsm, awGrid, awFrame, addrHost);
        var addrPlatesNode = addrHost.GetNodeOrNull<MultiMeshInstance3D>("osm_signs/addr_plates");
        CheckTag("v0.83.1: BuildAddressLabels ставит 600/600 табличек (сверх старого лимита 500)",
            (addrPlaced == 600 && addrPlatesNode?.Multimesh?.InstanceCount == 600)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        CheckTag("v0.84: addr_plates без VisibilityRangeEnd и с CustomAabb (не исчезает при отдалении)",
            (addrPlatesNode != null && addrPlatesNode.VisibilityRangeEnd <= 0.01f &&
             addrPlatesNode.CustomAabb.Size.X > 10f)
                ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));

        // v0.85.0: интеграционный тест колокольни (50.455622, 30.521862) —
        // ярусы с height + building:levels, малая главка (1.69 м²) с onion и пилястра (0.16 м²)
        {
            var btOsm = new OsmData
            {
                Ways = new List<OsmWay>
                {
                    new() { Id = 452220677, Geometry = new[] {
                        new[] { 50.4556969, 30.5218505 }, new[] { 50.4556288, 30.5217529 },
                        new[] { 50.4555620, 30.5218505 }, new[] { 50.4556288, 30.5219480 },
                        new[] { 50.4556969, 30.5218505 } },
                        Tags = new() { ["building:part"] = "yes", ["building:levels"] = "3",
                            ["height"] = "27 m", ["min_height"] = "12 m",
                            ["roof:shape"] = "pyramidal", ["roof:height"] = "1 m" } },
                    new() { Id = 452220681, Geometry = new[] {
                        new[] { 50.4556350, 30.5218500 }, new[] { 50.4556280, 30.5218400 },
                        new[] { 50.4556210, 30.5218500 }, new[] { 50.4556280, 30.5218600 },
                        new[] { 50.4556350, 30.5218500 } },
                        Tags = new() { ["building:part"] = "yes", ["height"] = "49 m",
                            ["min_height"] = "44 m", ["roof:shape"] = "onion", ["roof:height"] = "2 m" } },
                    new() { Id = 452231944, Geometry = new[] {
                        new[] { 50.4556300, 30.5218500 }, new[] { 50.4556270, 30.5218460 },
                        new[] { 50.4556240, 30.5218500 }, new[] { 50.4556270, 30.5218540 },
                        new[] { 50.4556300, 30.5218500 } },
                        Tags = new() { ["building:part"] = "yes", ["height"] = "26 m",
                            ["min_height"] = "12 m", ["roof:shape"] = "flat" } },
                }
            };
            var btFrame = new OsmGeoFrame { West = 30.515, North = 50.460, Scale = Math.Cos(50.455622 * Math.PI / 180.0) };
            var btGrid = new TerrainData { W = 26, H = 26, StepX = 60f, StepZ = 60f, Heights = new float[26 * 26] };
            var btRes = OsmMeshBuilder.Build(btOsm, btGrid, btFrame);
            CheckTag("v0.85: все 3 building:part колокольни (вкл. главку <2м² и пилястру <0.2м²) построены",
                (btRes.BuildingCount == 3 && btRes.RoofShapedCount == 2)
                    ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        }
        // v0.85.0: DeduplicatePartedBuildings не удаляет базовый building, если совпадающий part приподнят (min_height > 0.5)
        {
            var elevOsm = new OsmData
            {
                Ways = new List<OsmWay>
                {
                    new() { Id = 1, NodeIds = new long[] { 10, 11, 12, 13, 10 },
                        Tags = new() { ["building"] = "yes", ["height"] = "12" } },
                    new() { Id = 2, NodeIds = new long[] { 10, 11, 12, 13, 10 },
                        Tags = new() { ["building:part"] = "yes", ["min_height"] = "12", ["height"] = "27" } },
                }
            };
            var (edW, _) = OsmMeshBuilder.DeduplicatePartedBuildings(elevOsm);
            CheckTag("v0.85: DeduplicatePartedBuildings сохраняет базовый building при min_height > 0.5 у part",
                (edW == 0 && elevOsm.Ways.Count == 2)
                    ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        }
        // v0.85.1: Останкинская башня — type=building с relation-outline (3440930) скрывает внешний контур,
        // а part-члены строятся; при отсутствии parts outline не скрывается.
        {
            var ostOsm = new OsmData
            {
                Ways = new List<OsmWay>
                {
                    new() { Id = 1001, NodeIds = new long[] { 1, 2, 3, 4, 1 }, Geometry = new[] {
                        new[] { 55.8195, 37.6115 }, new[] { 55.8195, 37.6119 },
                        new[] { 55.8199, 37.6119 }, new[] { 55.8199, 37.6115 },
                        new[] { 55.8195, 37.6115 } } },
                    new() { Id = 1002, NodeIds = new long[] { 5, 6, 7, 8, 5 }, Geometry = new[] {
                        new[] { 55.8196, 37.6116 }, new[] { 55.8196, 37.6118 },
                        new[] { 55.8198, 37.6118 }, new[] { 55.8198, 37.6116 },
                        new[] { 55.8196, 37.6116 } },
                        Tags = new() { ["building:part"] = "yes", ["height"] = "420", ["min_height"] = "385" } },
                },
                Relations = new List<OsmRelation>
                {
                    new() { Id = 3440930, Tags = new() { ["type"] = "multipolygon", ["building"] = "tower", ["height"] = "540" },
                        Members = new() { new() { Type = "way", Ref = 1001, Role = "outer" } } },
                    new() { Id = 21547934, Tags = new() { ["type"] = "building" },
                        Members = new() {
                            new() { Type = "relation", Ref = 3440930, Role = "outline" },
                            new() { Type = "way", Ref = 1002, Role = "part" },
                        } },
                }
            };
            var (odW, odR) = OsmMeshBuilder.DeduplicatePartedBuildings(ostOsm);
            var ostFrame = new OsmGeoFrame { West = 37.605, North = 55.825, Scale = Math.Cos(55.8197 * Math.PI / 180.0) };
            var ostGrid = new TerrainData { W = 26, H = 26, StepX = 60f, StepZ = 60f, Heights = new float[26 * 26] };
            var ostRes = OsmMeshBuilder.Build(ostOsm, ostGrid, ostFrame);
            CheckTag("v0.85.1: Останкинская башня (relation outline скрыт, part 1002 построен, outline сохранён для адресов)",
                (odW == 0 && odR == 0 && ostRes.BuildingCount == 1 && ostOsm.Relations.Any(r => r.Id == 3440930))
                    ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        }
        // v0.85.1: геометрический дедуп — наземные parts >= 45% площади удаляют внешний контур без type=building,
        // а одиночный приподнятый part или малый пристрой (<45%) НЕ удаляют базовый building.
        {
            var covOsm = new OsmData
            {
                Ways = new List<OsmWay>
                {
                    // Внешний контур 20x20 м, покрытый двумя наземными частями (20x10 + 20x10)
                    new() { Id = 2001, NodeIds = new long[] { 1, 2, 3, 4, 1 }, Geometry = new[] {
                        new[] { 50.4550, 30.5210 }, new[] { 50.4550, 30.5213 },
                        new[] { 50.4552, 30.5213 }, new[] { 50.4552, 30.5210 },
                        new[] { 50.4550, 30.5210 } },
                        Tags = new() { ["building"] = "yes" } },
                    new() { Id = 2002, NodeIds = new long[] { 10, 11, 12, 13, 10 }, Geometry = new[] {
                        new[] { 50.4550, 30.5210 }, new[] { 50.4550, 30.52115 },
                        new[] { 50.4552, 30.52115 }, new[] { 50.4552, 30.5210 },
                        new[] { 50.4550, 30.5210 } },
                        Tags = new() { ["building:part"] = "yes", ["height"] = "12" } },
                    new() { Id = 2003, NodeIds = new long[] { 14, 15, 16, 17, 14 }, Geometry = new[] {
                        new[] { 50.4550, 30.52115 }, new[] { 50.4550, 30.5213 },
                        new[] { 50.4552, 30.5213 }, new[] { 50.4552, 30.52115 },
                        new[] { 50.4550, 30.52115 } },
                        Tags = new() { ["building:part"] = "yes", ["height"] = "24" } },
                    // Отдельная церковь с одним приподнятым барабаном (min_height=20) — базовый building должен остаться!
                    new() { Id = 2004, NodeIds = new long[] { 20, 21, 22, 23, 20 }, Geometry = new[] {
                        new[] { 50.4560, 30.5210 }, new[] { 50.4560, 30.5213 },
                        new[] { 50.4562, 30.5213 }, new[] { 50.4562, 30.5210 },
                        new[] { 50.4560, 30.5210 } },
                        Tags = new() { ["building"] = "church" } },
                    new() { Id = 2005, NodeIds = new long[] { 24, 25, 26, 27, 24 }, Geometry = new[] {
                        new[] { 50.45605, 30.52105 }, new[] { 50.45605, 30.52125 },
                        new[] { 50.45615, 30.52125 }, new[] { 50.45615, 30.52105 },
                        new[] { 50.45605, 30.52105 } },
                        Tags = new() { ["building:part"] = "yes", ["min_height"] = "20", ["height"] = "32" } },
                }
            };
            var (cw, cr) = OsmMeshBuilder.DeduplicatePartedBuildings(covOsm);
            CheckTag("v0.85.1: геом. дедуп удаляет внешний контур 2001 (>=45% наземных parts) и сохраняет 2004 (только верхний part)",
                (cw == 1 && cr == 0 &&
                 covOsm.Ways.All(w => w.Id != 2001) &&
                 covOsm.Ways.Any(w => w.Id == 2004))
                    ? new Color(0, 1, 0) : new Color(1, 0, 0), new Color(0, 1, 0));
        }
        addrHost.Free();
        mainInst.Free();

        // v0.86: самотест игры «Оператор БПЛА» — физика, коллизии, квесты, экономика.
        // v0.88: без «+=»: RunAll считает через общий Check (замыкание на fails),
        // а compound-assignment читал старое значение ДО вызова и затирал инкременты.
        GameSelfTest.RunAll(Check);

        return fails;
    }

    /// <summary>v0.86 (GOR_GAME): установка времени суток для квестов
    /// (ночные задания 22.4 ч, дневные 10.5 ч). Отключает автопрогресс времени.</summary>
    public void SetGameDaytime(float hour)
    {
        _daytimeHour = Mathf.Clamp(hour, 0f, 24f);
        _daytimeAuto = false;
        var st = DynamicSky.Evaluate(_daytimeHour, _curWeather, _targetWeather, 1f);
        if (_worldEnv?.Environment != null)
            DynamicSky.ApplyToScene(_worldEnv.Environment, _sunRef, _skyMode, st, _skyTimeSec);
        GD.Print($"[game] время суток: {_daytimeHour:F1} ч (ночь: {st.IsNightLights})");
    }

    /// <summary>Добавляет OSM-меш (здания/дороги/вода) с материалом вершинных цветов.</summary>
    /// <summary>Отчёт по нераспознанным тегам: каталог скриншотов + дубль
    /// в корне проекта (res://), чтобы файл был виден без поиска.</summary>
    private void WriteNotImplementedLog()
    {
        try
        {
            string sd = SysEnv("GOR_SHOT_DIR",
                ProjectSettings.GlobalizePath("res://screenshots"));
            string niPath = Path.Combine(sd, "notimplemented.txt");
            int ni = NotImplementedLog.WriteTo(niPath);
            GD.Print($"[nilog] notimplemented.txt: {ni} записей -> {niPath}");
        }
        catch { /* каталог скриншотов недоступен */ }
        try
        {
            string niRoot = ProjectSettings.GlobalizePath("res://notimplemented.txt");
            NotImplementedLog.WriteTo(niRoot);
            GD.Print($"[nilog] дубль -> {niRoot}");
        }
        catch { /* res:// недоступен в экспорте — есть копия в shotDir */ }
    }

    /// <summary>Ф12.1: высота рельефа в мировых координатах с учётом всех подгруженных тайлов.</summary>
    private float SampleWorldGround(float x, float z) =>
        _streamer != null
            ? _streamer.SampleGround(x, z, _gridRef)
            : (_gridRef?.SampleClamped(x, z) ?? 0f);

    /// <summary>
    /// Ф12.1: асинхронная подгрузка одного соседнего тайла Web Mercator (terrain + satellite + OSM)
    /// и монтирование в отдельную ноду region_z{z}_{tx}_{ty} со смещением от стартового тайла.
    /// </summary>
    /// <summary>
    /// Ф16.1: неблокирующая загрузка тайла. Тяжёлые стадии — в фоновых
    /// потоках: декод рельефа/спутника (Image-операции потокобезопасны),
    /// парсинг OSM, геометрия OsmMeshBuilder (deferred-буферы), сериализация
    /// кеша v3. На главном потоке — только Godot-объекты: текстуры, ArrayMesh,
    /// ноды (с бюджетом кадра между группами). GOR_ASYNC_TILE=0 → sync-путь.
    /// </summary>
    // --- v0.98.1 (Ф19.1): время жизни мира для задач стриминга ---------------
    // «НАЧАТЬ ПОЛЁТ» со сменой локации делает ReloadCurrentScene: старая
    // сцена (Main, корни тайлов) освобождена, а задачи LoadStreamTileAsyncBg,
    // висевшие на await (сеть/кеш/WaitFrames), просыпаются на освобождённых
    // объектах → ObjectDisposedException («[stream] OSM тайла ... пропущен»,
    // останов отладчика). Эпоха берётся при создании сессии Main; задачи
    // проверяют её на каждой await-границе (StreamEpochDead) и корректно
    // откатываются (StreamAbort). Верхнеуровневая обёртка
    // (LoadStreamTileSafe) ловит всё, что проскочило мимо границ.

    /// <summary>Эпоха текущей сессии мира (new Main → новая эпоха).</summary>
    private readonly long _worldEpoch = StreamLifetime.Next();

    /// <summary>Сцена пересобрана/нода освобождена — трогать дерево нельзя.</summary>
    private bool StreamEpochDead(Node3D root)
    {
        if (!StreamLifetime.Alive(_worldEpoch)) return true;
        try
        {
            if (root == null || root.NativeInstance == IntPtr.Zero ||
                !GodotObject.IsInstanceValid(root)) return true;
            if (NativeInstance == IntPtr.Zero || !GodotObject.IsInstanceValid(this))
                return true;
            return false;
        }
        catch (ObjectDisposedException) { return true; }
    }

    /// <summary>Корректный откат задачи: освободить живой корень, вернуть null
    /// (pump стримера положит тайл в retry-cooldown; в мёртвой сессии pump мёртв).</summary>
    private RegionStreamer.LoadedTile StreamAbort(TileKey key, Node3D root)
    {
        try
        {
            if (root != null && GodotObject.IsInstanceValid(root))
                root.QueueFree();
        }
        catch (ObjectDisposedException) { }
        GD.Print($"[stream] тайла ({key.X},{key.Y}) отменена — мир пересобран (меню → полёт)");
        return null;
    }

    /// <summary>Верхнеуровневая страховка лоадера: любое исключение, проскочившее
    /// мимо границ фаз (включая ObjectDisposedException после reload),
    /// не роняет процесс — лог и null (pump: retry-cooldown).</summary>
    private async Task<RegionStreamer.LoadedTile> LoadStreamTileSafe(
        Task<RegionStreamer.LoadedTile> task, TileLoadRequest req)
    {
        try
        {
            return await task;
        }
        catch (Exception ex)
        {
            bool stale = !StreamLifetime.Alive(_worldEpoch);
            GD.PrintErr($"[stream] тайла ({req.Key.X},{req.Key.Y}): " +
                        (stale ? "отменена — мир пересобран" : "ошибка") +
                        $" ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }

    /// <summary>v0.98.1: CI-репро «меню → полёт» — reload сцены в разгар
    /// сборки/стриминга: задачи старого мира обязаны тихо отмениться, новый
    /// мир собирается без ObjectDisposedException. GOR_RELOAD_TEST=<сек> —
    /// задержка до reload (12 при "1"); >1 сек — reload после старта полёта.
    /// Память: сессии строго последовательные (OOM-ловушка 3 сессий подряд).</summary>
    private async Task ReloadStressAsync(int delaySec)
    {
        await Task.Delay(Math.Clamp(delaySec, 1, 180) * 1000);
        GD.Print("[reload-test] reload сцены в разгар стриминга");
        ReloadNow();
    }

    private async Task<RegionStreamer.LoadedTile> LoadStreamTileAsyncBg(TileLoadRequest req)
    {
        TileKey key = req.Key;
        bool terrainOnly = req.TerrainOnly;
        double west = TileXToLon(key.X, _terrainZoom);
        double east = TileXToLon(key.X + 1, _terrainZoom);
        double north = TileYToLat(key.Y, _terrainZoom);
        double south = TileYToLat(key.Y + 1, _terrainZoom);
        var sw = Stopwatch.StartNew();

        Vector3 origin = RegionStreamPlanner.TileWorldOrigin(
            key.X, key.Y, _streamer.OriginTx, _streamer.OriginTy, _streamer.TileMeters);
        var root = new Node3D
        {
            Name = $"region_z{_terrainZoom}_{key.X}_{key.Y}",
            Position = origin,
        };

        string tileCacheDir = $"{_streamCacheRootRef}/z{_terrainZoom}_{key.X}_{key.Y}";
        bool cacheEligible = _streamCache && !terrainOnly && !_noOsm && !(_pick && _fly);

        // Быстрый путь: дисковый кеш тайла (11.6) — декод в фоне, ноды на главном.
        if (cacheEligible)
        {
            var tc = await TryLoadTerrainCacheBgAsync(tileCacheDir);
            if (StreamEpochDead(root))
                return StreamAbort(key, root);
            if (tc.Ok)
            {
                var tMatC = MakeTerrainMaterial(tc.Tex, tc.Mode == "texture");
                root.AddChild(new MeshInstance3D
                {
                    Name = "terrain", Mesh = tc.Mesh, MaterialOverride = tMatC,
                });
                AddChild(root);
                var lc = await LoadSceneCacheAsync(tileCacheDir, root, bgDecode: true);
                if (StreamEpochDead(root))
                    return StreamAbort(key, root);
                if (lc.Ok)
                {
                    if (Night && _cachedLamps.Count > 0)
                        AddNightLights(_cachedLamps,
                            new Vector3(_streamer.TileMeters * 0.5f, 0f, _streamer.TileMeters * 0.5f), root);
                        GD.Print($"[stream] тайл ({key.X},{key.Y}) из дискового кеша ({lc.Verts} верш., 0 fetch), {sw.ElapsedMilliseconds} мс");
                    return new RegionStreamer.LoadedTile
                    {
                        Key = key, Root = root, Grid = tc.Grid,
                        OffsetX = origin.X, OffsetZ = origin.Z, Pinned = false, TerrainOnly = false,
                    };
                }
                if (StreamEpochDead(root))
                    return StreamAbort(key, root);
                root.QueueFree();
                root = new Node3D { Name = $"region_z{_terrainZoom}_{key.X}_{key.Y}", Position = origin };
            }
        }

        // --- ФАЗА A1: байты рельефа (сеть — фон, внутри GetTilesAsync) ---
        var tCoords = new List<(int z, int x, int y)> { (_terrainZoom, key.X, key.Y) };
        byte[][] tBytes = await _terrainFetcherRef.GetTilesAsync(TileFetcher.TerrainUrl, tCoords);
        if (StreamEpochDead(root))
            return StreamAbort(key, root);
        if (CountNotNull(tBytes) == 0)
            return null;

        // --- ФАЗА A2 (фон): декод сетки высот ---
        TerrainData tileGrid = await Task.Run(() => TerrainData.BuildGrid(
            tBytes, 1, 1, _terrainZoom, _centerLat, _meshResolution, _heightScale));
        if (StreamEpochDead(root))
            return StreamAbort(key, root);
        // Стыковка кромок — чистая float-математика, мкс (соседей не меняет).
        int stitched = _streamer.StitchAgainstLoadedNeighbors(key, tileGrid);
        if (stitched > 0)
            GD.Print($"[stream] стыковка кромок рельефа тайла ({key.X},{key.Y}): {stitched} гран.");

        Texture2D tex;
        Image satFinalTile = null;
        bool triplanar = false;
        if (_terrain == "texture")
        {
            tex = GD.Load<Texture2D>("res://materials/terrain/grass.png");
            triplanar = true;
        }
        else
        {
            int sx0 = LonToTileX(west, _satelliteZoom);
            int sx1 = LonToTileX(east - EpsDeg, _satelliteZoom);
            int sy0 = LatToTileY(north, _satelliteZoom);
            int sy1 = LatToTileY(south + EpsDeg, _satelliteZoom);
            int colsS = sx1 - sx0 + 1, rowsS = sy1 - sy0 + 1;
            var sCoords = new List<(int z, int x, int y)>(colsS * rowsS);
            for (int y = sy0; y <= sy1; y++)
                for (int x = sx0; x <= sx1; x++)
                    sCoords.Add((_satelliteZoom, x, y));
            byte[][] sBytes = await _satFetcherRef.GetTilesAsync(TileFetcher.SatelliteUrl, sCoords);
            if (StreamEpochDead(root))
                return StreamAbort(key, root);
            if (CountNotNull(sBytes) > 0)
            {
                // --- ФАЗА A3 (фон): склейка/кроп/ресайз/мипмапы Image ---
                int fSx0 = sx0, fSy0 = sy0, fCols = colsS, fRows = rowsS;
                double fW = west, fE = east, fN = north, fS = south;
                bool fCache = cacheEligible;
                var satData = await Task.Run(() =>
                {
                    var (stitchedImg, _, tilePx) = SatelliteStitcher.Stitch(sBytes, fCols, fRows);
                    Image cropped = CropToBbox(stitchedImg, fSx0, fSy0, tilePx,
                        fW, fE, fN, fS, _satelliteZoom);
                    cropped.Resize(_textureSize, _textureSize, Image.Interpolation.Lanczos);
                    Image cacheCopy = fCache ? (Image)cropped.Duplicate() : null;
                    if (_mipmaps) cropped.GenerateMipmaps();
                    return (Cropped: cropped, Cache: cacheCopy);
                });
                if (StreamEpochDead(root))
                    return StreamAbort(key, root);
                satFinalTile = satData.Cache;
                tex = ImageTexture.CreateFromImage(satData.Cropped);   // главный поток
            }
            else
            {
                tex = GD.Load<Texture2D>("res://materials/terrain/grass.png");
                triplanar = true;
            }
        }

        // --- ФАЗА A4 (фон): массивы меша рельефа; главный — ArrayMesh ---
        var tData = await Task.Run(() => MeshBuilder.BuildData(tileGrid));
        if (StreamEpochDead(root))
            return StreamAbort(key, root);
        ArrayMesh tMesh = MeshBuilder.MeshFromData(tData);
        var tMat = MakeTerrainMaterial(tex, triplanar);
        root.AddChild(new MeshInstance3D { Name = "terrain", Mesh = tMesh, MaterialOverride = tMat });
        AddChild(root);
        await WaitFrames(1);
        if (StreamEpochDead(root))
            return StreamAbort(key, root);

        OsmPicker tilePicker = null;
        OsmData tileOsmKeep = null;      // v0.68: для динамической травы тайла
        OsmGeoFrame? tileFrameKeep = null;
        if (!_noOsm && !terrainOnly)
        {
            try
            {
                var osmBbox = new OsmBBox(south, west, north, east);
                string osmCacheDir = Path.Combine(_cacheDirRef, "osm");
                // --- ФАЗА B1 (фон): fetch + парсинг OSM (включая cache-hit JSON) ---
                OsmData tileOsm = await Task.Run(() => OsmLoader.LoadAsync(
                    osmBbox, osmCacheDir, _osmSrc, _overpassServersRef, _osmTimeout));
                // v0.57.2: дедуп корпусов-дублей и в стриминговых тайлах
                if (tileOsm != null && EnvD("GOR_DEDUP_PARTS", 1) == 1)
                {
                    var (sdW, sdR) = await Task.Run(
                        () => OsmMeshBuilder.DeduplicatePartedBuildings(tileOsm));
                    if (sdW + sdR > 0)
                        GD.Print($"[dedup] тайл ({key.X},{key.Y}): убрано " +
                                 $"путей {sdW}, отношений {sdR}");
                }
                if (tileOsm != null)
                {
                    bool buildPick = _pick && _fly;
                    OsmMeshBuilder.CollectPicks = buildPick;
                    var tileFrame = new OsmGeoFrame
                    {
                        West = west,
                        North = north,
                        Scale = Math.Cos(_centerLat * Math.PI / 180.0),
                    };
                    tileOsmKeep = tileOsm;
                    tileFrameKeep = tileFrame;
                    // --- ФАЗА B2 (фон): геометрия — deferred-буферы без Godot-объектов ---
                    var tileMeshes = await Task.Run(() =>
                        OsmMeshBuilder.Build(tileOsm, tileGrid, tileFrame, defer: true));

                    // --- ФАЗА C (главный): коммит буферов + ноды с бюджетом кадра ---
                    OsmMeshBuilder.CommitPending(tileMeshes);
                    if (tileMeshes.BuildingChunks != null)
                        await AddChunkNodesBudgeted(tileMeshes.BuildingChunks, "osm_buildings", root);
                    else
                        AddOsmNode(tileMeshes.Buildings, "osm_buildings", true, root);
                    await WaitFrames(1);
                    if (tileMeshes.RoadChunks != null)
                        await AddChunkNodesBudgeted(tileMeshes.RoadChunks, "osm_roads", root);
                    else
                        AddOsmNode(tileMeshes.Roads, "osm_roads", true, root);
                    await WaitFrames(1);
                    if (tileMeshes.BarrierChunks != null)
                        await AddChunkNodesBudgeted(tileMeshes.BarrierChunks, "osm_barriers", root);
                    else if (tileMeshes.Barriers != null)
                        AddOsmNode(tileMeshes.Barriers, "osm_barriers", true, root);
                    AddOsmNode(tileMeshes.Water, "osm_water", true, root);
                    AddOsmNode(tileMeshes.Landuse, "osm_landuse", false, root);
                    await WaitFrames(1);
                    AddPoiLayers(tileMeshes.Poi, root);
                    LivingCity.Mount(tileMeshes, root, Night);

                    // Ф12.3: подписи Label3D и ночной свет внутри ноды тайла.
                    if (_fly)
                    {
                        var entries = FlightSearch.BuildIndex(tileOsm, tileGrid, tileFrame,
                            _streamer.TileMeters, new Vector3(origin.X, 0f, origin.Z));
                        if (entries.Count > 0) _searchIndex.AddRange(entries);
                    }
                    var tilePicks = buildPick ? new List<OsmPickInfo>(tileMeshes.Pickables) : null;
                    var tileLabelVerts = buildPick ? new List<Vector3>() : null;
                    if (!_noLabels)
                    {
                        try
                        {
                            BuildOsmLabels(tileOsm, tileGrid, tileFrame, tilePicks, tileLabelVerts, root);
                            BuildAddressLabels(tileOsm, tileGrid, tileFrame, root);
                            SignageBuilder.Build(tileOsm, tileGrid, tileFrame, tileMeshes?.RoadIndex, root, Night, tileMeshes?.Transit?.StopRoutes, tileMeshes?.MonumentAnchors);
                        }
                        catch (Exception lex)
                        {
                            GD.PrintErr($"[stream] подписи тайла ({key.X},{key.Y}): {lex.Message}");
                        }
                    }
                    if (Night && tileMeshes.LampHeads.Count > 0)
                    {
                        AddNightLights(tileMeshes.LampHeads,
                            new Vector3(_streamer.TileMeters * 0.5f, 0f, _streamer.TileMeters * 0.5f), root);
                    }
                    if (buildPick && tilePicks is { Count: > 0 })
                    {
                        var srcs = new List<Vector3[]>
                        {
                            VertArray(tileMeshes.BuildingsPick),
                            VertArray(tileMeshes.RoadsPick),
                            VertArray(tileMeshes.Water),
                            VertArray(tileMeshes.Landuse),
                            VertArray(tileMeshes.BarriersPick),
                            tileLabelVerts?.ToArray() ?? Array.Empty<Vector3>(),
                        };
                        var norms = new List<Vector3[]>
                        {
                            NormalArray(tileMeshes.BuildingsPick),
                            NormalArray(tileMeshes.RoadsPick),
                            NormalArray(tileMeshes.Water),
                            NormalArray(tileMeshes.Landuse),
                            NormalArray(tileMeshes.BarriersPick),
                            new Vector3[srcs[5].Length],
                        };
                        // v0.68: прокси-боксы инстансированных пропов тайла
                        if (tileMeshes.PickProxyVerts is { Length: > 0 })
                        {
                            int pSrc = srcs.Count;
                            foreach (var r in tilePicks)
                                if (r.Src == -1) r.Src = pSrc;
                            srcs.Add(tileMeshes.PickProxyVerts);
                            norms.Add(tileMeshes.PickProxyNormals);
                        }
                        tilePicker = new OsmPicker(tilePicks, srcs);
                        tilePicker.SetNormals(norms);
                    }

                    // --- Ф16.1: сохранение кеша — .bin в фоне, .res/meta на главном ---
                    if (cacheEligible)
                    {
                        if (StreamEpochDead(root))
                            return StreamAbort(key, root);
                        string modeStr = triplanar ? "texture" : "satellite";
                        var tMeta = await SaveTileCacheAsync(
                            tileCacheDir, tMesh, satFinalTile, tileGrid, modeStr);
                        await SaveSceneCacheV3Async(tileCacheDir, tileMeshes, tMeta, root);
                    }
                    OsmMeshBuilder.DropDeferredBufs(tileMeshes);

                    GD.Print($"[stream] OSM тайла ({key.X},{key.Y}): зд:{tileMeshes.BuildingCount} " +
                             $"дор:{tileMeshes.RoadCount} верш:{tileMeshes.Vertices} инст:{tileMeshes.InstancedPropCount}" +
                             (tilePicker != null ? $" pick:{tilePicks.Count}" : "") +
                             $", {sw.ElapsedMilliseconds} мс (bg)");
                }
            }
            catch (Exception ex)
            {
                if (!StreamLifetime.Alive(_worldEpoch))
                    GD.Print($"[stream] OSM тайла ({key.X},{key.Y}) отменена — мир пересобран");
                else
                    GD.PrintErr($"[stream] OSM тайла ({key.X},{key.Y}) пропущен (терраин остаётся): " +
                                $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        if (StreamEpochDead(root))
            return StreamAbort(key, root);

        return new RegionStreamer.LoadedTile
        {
            Key = key,
            Root = root,
            Grid = tileGrid,
            Picker = tilePicker,
            Osm = tileOsmKeep,
            Frame = tileFrameKeep,
            OffsetX = origin.X,
            OffsetZ = origin.Z,
            Pinned = false,
            TerrainOnly = terrainOnly,
        };
    }

    /// <summary>Ф16.1 (GOR_ASYNC_TILE=0): прежний синхронный путь загрузки
    /// тайла — весь билд на главном потоке. Сохранён как фолбэк.</summary>
    private async Task<RegionStreamer.LoadedTile> LoadStreamTileSync(TileLoadRequest req)
    {
        TileKey key = req.Key;
        bool terrainOnly = req.TerrainOnly;
        double west = TileXToLon(key.X, _terrainZoom);
        double east = TileXToLon(key.X + 1, _terrainZoom);
        double north = TileYToLat(key.Y, _terrainZoom);
        double south = TileYToLat(key.Y + 1, _terrainZoom);

        Vector3 origin = RegionStreamPlanner.TileWorldOrigin(
            key.X, key.Y, _streamer.OriginTx, _streamer.OriginTy, _streamer.TileMeters);
        var root = new Node3D
        {
            Name = $"region_z{_terrainZoom}_{key.X}_{key.Y}",
            Position = origin,
        };

        string tileCacheDir = $"{_streamCacheRootRef}/z{_terrainZoom}_{key.X}_{key.Y}";
        bool cacheEligible = _streamCache && !terrainOnly && !_noOsm && !(_pick && _fly);

        // Ф12.2: быстрая загрузка тайла из потайлового дискового кеша (11.6) без сети и билда.
        if (cacheEligible &&
            TryLoadTerrainCache(tileCacheDir, out ArrayMesh cachedTMesh, out Texture2D cachedTTex,
                out TerrainData cachedGrid, out string cachedMode))
        {
            bool triplanarC = cachedMode == "texture";
            var tMatC = MakeTerrainMaterial(cachedTTex, triplanarC);
            root.AddChild(new MeshInstance3D { Name = "terrain", Mesh = cachedTMesh, MaterialOverride = tMatC });
            AddChild(root);
            var lc = await LoadSceneCacheAsync(tileCacheDir, root);
            if (StreamEpochDead(root))
                return StreamAbort(key, root);
            if (lc.Ok)
            {
                if (Night && _cachedLamps.Count > 0)
                    AddNightLights(_cachedLamps,
                        new Vector3(_streamer.TileMeters * 0.5f, 0f, _streamer.TileMeters * 0.5f), root);
                GD.Print($"[stream] тайл ({key.X},{key.Y}) загружен из дискового кеша ({lc.Verts} верш., 0 fetch)");
                return new RegionStreamer.LoadedTile
                {
                    Key = key, Root = root, Grid = cachedGrid,
                    OffsetX = origin.X, OffsetZ = origin.Z, Pinned = false, TerrainOnly = false,
                };
            }
            if (StreamEpochDead(root))
                return StreamAbort(key, root);
            root.QueueFree();
            root = new Node3D { Name = $"region_z{_terrainZoom}_{key.X}_{key.Y}", Position = origin };
        }

        var tCoords = new List<(int z, int x, int y)> { (_terrainZoom, key.X, key.Y) };
        byte[][] tBytes = await _terrainFetcherRef.GetTilesAsync(TileFetcher.TerrainUrl, tCoords);
        if (StreamEpochDead(root))
            return StreamAbort(key, root);
        if (CountNotNull(tBytes) == 0)
            return null;

        TerrainData tileGrid = TerrainData.BuildGrid(
            tBytes, 1, 1, _terrainZoom, _centerLat, _meshResolution, _heightScale);
        // Ф12.4: бесшовная стыковка кромок рельефа со всеми уже загруженными соседями.
        int stitched = _streamer.StitchAgainstLoadedNeighbors(key, tileGrid);
        if (stitched > 0)
            GD.Print($"[stream] стыковка кромок рельефа тайла ({key.X},{key.Y}): {stitched} гран.");

        Texture2D tex;
        Image satFinalTile = null;
        bool triplanar = false;
        if (_terrain == "texture")
        {
            tex = GD.Load<Texture2D>("res://materials/terrain/grass.png");
            triplanar = true;
        }
        else
        {
            int sx0 = LonToTileX(west, _satelliteZoom);
            int sx1 = LonToTileX(east - EpsDeg, _satelliteZoom);
            int sy0 = LatToTileY(north, _satelliteZoom);
            int sy1 = LatToTileY(south + EpsDeg, _satelliteZoom);
            int colsS = sx1 - sx0 + 1, rowsS = sy1 - sy0 + 1;
            var sCoords = new List<(int z, int x, int y)>(colsS * rowsS);
            for (int y = sy0; y <= sy1; y++)
                for (int x = sx0; x <= sx1; x++)
                    sCoords.Add((_satelliteZoom, x, y));
            byte[][] sBytes = await _satFetcherRef.GetTilesAsync(TileFetcher.SatelliteUrl, sCoords);
            if (StreamEpochDead(root))
                return StreamAbort(key, root);
            if (CountNotNull(sBytes) > 0)
            {
                var (stitchedImg, _, tilePx) = SatelliteStitcher.Stitch(sBytes, colsS, rowsS);
                Image cropped = CropToBbox(stitchedImg, sx0, sy0, tilePx, west, east, north, south, _satelliteZoom);
                cropped.Resize(_textureSize, _textureSize, Image.Interpolation.Lanczos);
                if (cacheEligible) satFinalTile = (Image)cropped.Duplicate();
                if (_mipmaps) cropped.GenerateMipmaps();
                tex = ImageTexture.CreateFromImage(cropped);
            }
            else
            {
                tex = GD.Load<Texture2D>("res://materials/terrain/grass.png");
                triplanar = true;
            }
        }

        ArrayMesh tMesh = MeshBuilder.Build(tileGrid);
        var tMat = MakeTerrainMaterial(tex, triplanar);
        root.AddChild(new MeshInstance3D { Name = "terrain", Mesh = tMesh, MaterialOverride = tMat });
        AddChild(root);
        await WaitFrames(1);
        if (StreamEpochDead(root))
            return StreamAbort(key, root);

        OsmPicker tilePicker = null;
        OsmData tileOsmKeep = null;      // v0.68: для динамической травы тайла
        OsmGeoFrame? tileFrameKeep = null;
        if (!_noOsm && !terrainOnly)
        {
            try
            {
                var osmBbox = new OsmBBox(south, west, north, east);
                string osmCacheDir = Path.Combine(_cacheDirRef, "osm");
                OsmData tileOsm = await OsmLoader.LoadAsync(
                    osmBbox, osmCacheDir, _osmSrc, _overpassServersRef, _osmTimeout);
                // v0.57.2: дедуп корпусов-дублей и в стриминговых тайлах
                // (main и его building:part обычно в одном тайле; межтайловые
                // случаи не ловятся — известно).
                if (tileOsm != null && EnvD("GOR_DEDUP_PARTS", 1) == 1)
                {
                    var (sdW, sdR) = OsmMeshBuilder.DeduplicatePartedBuildings(tileOsm);
                    if (sdW + sdR > 0)
                        GD.Print($"[dedup] тайл ({key.X},{key.Y}): убрано " +
                                 $"путей {sdW}, отношений {sdR}");
                }
                if (tileOsm != null)
                {
                    bool buildPick = _pick && _fly;
                    OsmMeshBuilder.CollectPicks = buildPick;
                    var tileFrame = new OsmGeoFrame
                    {
                        West = west,
                        North = north,
                        Scale = Math.Cos(_centerLat * Math.PI / 180.0),
                    };
                    tileOsmKeep = tileOsm;
                    tileFrameKeep = tileFrame;
                    var tileMeshes = OsmMeshBuilder.Build(tileOsm, tileGrid, tileFrame);
                    if (tileMeshes.BuildingChunks != null)
                        AddChunkNodes(tileMeshes.BuildingChunks, "osm_buildings", root);
                    else
                        AddOsmNode(tileMeshes.Buildings, "osm_buildings", true, root);
                    if (tileMeshes.RoadChunks != null)
                        AddChunkNodes(tileMeshes.RoadChunks, "osm_roads", root);
                    else
                        AddOsmNode(tileMeshes.Roads, "osm_roads", true, root);
                    if (tileMeshes.BarrierChunks != null)
                        AddChunkNodes(tileMeshes.BarrierChunks, "osm_barriers", root);
                    else if (tileMeshes.Barriers != null)
                        AddOsmNode(tileMeshes.Barriers, "osm_barriers", true, root);
                    AddOsmNode(tileMeshes.Water, "osm_water", true, root);
                    AddOsmNode(tileMeshes.Landuse, "osm_landuse", false, root);
                    AddPoiLayers(tileMeshes.Poi, root);
                    LivingCity.Mount(tileMeshes, root, Night);

                    // Ф12.3: подписи Label3D и ночной свет внутри ноды тайла (автовыгрузка вместе с root).
                    if (_fly)
                    {
                        var entries = FlightSearch.BuildIndex(tileOsm, tileGrid, tileFrame,
                            _streamer.TileMeters, new Vector3(origin.X, 0f, origin.Z));
                        if (entries.Count > 0) _searchIndex.AddRange(entries);
                    }
                    var tilePicks = buildPick ? new List<OsmPickInfo>(tileMeshes.Pickables) : null;
                    var tileLabelVerts = buildPick ? new List<Vector3>() : null;
                    if (!_noLabels)
                    {
                        try
                        {
                            BuildOsmLabels(tileOsm, tileGrid, tileFrame, tilePicks, tileLabelVerts, root);
                            BuildAddressLabels(tileOsm, tileGrid, tileFrame, root);
                            SignageBuilder.Build(tileOsm, tileGrid, tileFrame, tileMeshes?.RoadIndex, root, Night, tileMeshes?.Transit?.StopRoutes, tileMeshes?.MonumentAnchors);
                        }
                        catch (Exception lex)
                        {
                            GD.PrintErr($"[stream] подписи тайла ({key.X},{key.Y}): {lex.Message}");
                        }
                    }
                    if (Night && tileMeshes.LampHeads.Count > 0)
                    {
                        AddNightLights(tileMeshes.LampHeads,
                            new Vector3(_streamer.TileMeters * 0.5f, 0f, _streamer.TileMeters * 0.5f), root);
                    }
                    if (buildPick && tilePicks is { Count: > 0 })
                    {
                        var srcs = new List<Vector3[]>
                        {
                            VertArray(tileMeshes.BuildingsPick),
                            VertArray(tileMeshes.RoadsPick),
                            VertArray(tileMeshes.Water),
                            VertArray(tileMeshes.Landuse),
                            VertArray(tileMeshes.BarriersPick),
                            tileLabelVerts?.ToArray() ?? Array.Empty<Vector3>(),
                        };
                        var norms = new List<Vector3[]>
                        {
                            NormalArray(tileMeshes.BuildingsPick),
                            NormalArray(tileMeshes.RoadsPick),
                            NormalArray(tileMeshes.Water),
                            NormalArray(tileMeshes.Landuse),
                            NormalArray(tileMeshes.BarriersPick),
                            new Vector3[srcs[5].Length],
                        };
                        // v0.68: прокси-боксы инстансированных пропов тайла
                        if (tileMeshes.PickProxyVerts is { Length: > 0 })
                        {
                            int pSrc = srcs.Count;
                            foreach (var r in tilePicks)
                                if (r.Src == -1) r.Src = pSrc;
                            srcs.Add(tileMeshes.PickProxyVerts);
                            norms.Add(tileMeshes.PickProxyNormals);
                        }
                        tilePicker = new OsmPicker(tilePicks, srcs);
                        tilePicker.SetNormals(norms);
                    }

                    // Ф12.2: сохраняем собранный тайл в потайловый кеш для мгновенного повторного входа.
                    if (cacheEligible)
                    {
                        string modeStr = triplanar ? "texture" : "satellite";
                        var tMeta = SaveTerrainCache(tileCacheDir, tMesh, satFinalTile, tileGrid, modeStr);
                        SaveSceneCache(tileCacheDir, tileMeshes, tMeta, root);
                    }

                    GD.Print($"[stream] OSM тайла ({key.X},{key.Y}): зд:{tileMeshes.BuildingCount} " +
                             $"дор:{tileMeshes.RoadCount} верш:{tileMeshes.Vertices} инст:{tileMeshes.InstancedPropCount}" +
                             (tilePicker != null ? $" pick:{tilePicks.Count}" : ""));
                }
            }
            catch (Exception ex)
            {
                if (!StreamLifetime.Alive(_worldEpoch))
                    GD.Print($"[stream] OSM тайла ({key.X},{key.Y}) отменена — мир пересобран");
                else
                    GD.PrintErr($"[stream] OSM тайла ({key.X},{key.Y}) пропущен (терраин остаётся): " +
                                $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        if (StreamEpochDead(root))
            return StreamAbort(key, root);

        return new RegionStreamer.LoadedTile
        {
            Key = key,
            Root = root,
            Grid = tileGrid,
            Picker = tilePicker,
            Osm = tileOsmKeep,
            Frame = tileFrameKeep,
            OffsetX = origin.X,
            OffsetZ = origin.Z,
            Pinned = false,
            TerrainOnly = terrainOnly,
        };
    }

    private StandardMaterial3D MakeTerrainMaterial(Texture2D tex, bool triplanar)
    {
        var tMat = new StandardMaterial3D
        {
            Roughness = triplanar ? 0.98f : 1.0f,
            Metallic = 0.0f,
            AlbedoColor = _noTex ? Colors.Red : Colors.White,
            TextureFilter = _mipmaps
                ? BaseMaterial3D.TextureFilterEnum.LinearWithMipmaps
                : BaseMaterial3D.TextureFilterEnum.Linear,
            ShadingMode = _unshaded
                ? BaseMaterial3D.ShadingModeEnum.Unshaded
                : BaseMaterial3D.ShadingModeEnum.PerPixel,
            CullMode = _cull == "disabled"
                ? BaseMaterial3D.CullModeEnum.Disabled
                : BaseMaterial3D.CullModeEnum.Back,
        };
        if (!_noTex) tMat.AlbedoTexture = tex;
        if (triplanar && !_noTex)
        {
            tMat.Uv1Triplanar = true;
            tMat.Uv1WorldTriplanar = true;
            tMat.Uv1Scale = new Vector3(0.08f, 0.08f, 0.08f);
        }
        return tMat;
    }

    // POI-инстансинг (Ф3): одна MultiMesh-нода на категорию.
    private void AddPoiLayers(List<PoiGroup> groups, Node parent = null)
    {
        if (groups == null) return;
        Node target = parent ?? this;
        foreach (PoiGroup g in groups)
        {
            if (g.Mesh == null || g.Xforms.Count == 0) continue;
            var mm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                Mesh = g.Mesh,
                UseColors = g.UseColors,
                InstanceCount = g.Xforms.Count,
            };
            for (int i = 0; i < g.Xforms.Count; i++)
            {
                mm.SetInstanceTransform(i, g.Xforms[i]);
                if (g.UseColors && i < g.Colors.Count)
                    mm.SetInstanceColor(i, g.Colors[i]);
            }
            var node = new MultiMeshInstance3D
            {
                Name = $"osm_poi_{g.Name}",
                Multimesh = mm,
            };
            if (_unshaded)
                node.MaterialOverride = new StandardMaterial3D
                {
                    VertexColorUseAsAlbedo = true,
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                    CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                };
            target.AddChild(node);
            if (parent == null)
                GD.Print($"[8] узел osm_poi_{g.Name}: {g.Xforms.Count} инстансов");
        }
    }

    private void AddOsmNode(ArrayMesh mesh, string name, bool textured = false, Node parent = null)
    {
        if (mesh == null) return;
        Node target = parent ?? this;
        // textured: у поверхностей свои материалы (текстуры triplanar +
        // vertex color из OSM); override убираем, иначе перекроет их.
        bool overrideMat = !textured || _unshaded;
        var node = new MeshInstance3D
        {
            Name = name,
            Mesh = mesh,
            MaterialOverride = overrideMat ? new StandardMaterial3D
            {
                VertexColorUseAsAlbedo = true,
                Roughness = 1.0f,
                Metallic = 0.0f,
                ShadingMode = _unshaded
                    ? BaseMaterial3D.ShadingModeEnum.Unshaded
                    : BaseMaterial3D.ShadingModeEnum.PerPixel,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            } : null,
        };
        target.AddChild(node);
        if (parent == null)
            GD.Print($"[8] узел {name}: {mesh.GetSurfaceCount()} поверхность, " +
                     $"AABB {mesh.GetAabb().Size}");
    }


    // ------------------------------------------------------------------
    // Фаза 5 (v0.17): чанки, сериализация сцены, ночной режим.
    // ------------------------------------------------------------------

    /// <summary>Нормализация пути кеша сцены: «1» → дефолт, относительный
    /// → res://-относительный, абсолютный — как есть.</summary>
    internal static string NormSceneDir(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (raw is "1" or "true" or "yes") return "res://.cache/scene";
        if (!raw.StartsWith("res://") && !Path.IsPathRooted(raw))
            return "res://" + raw.TrimStart('/');
        return raw;
    }

    /// <summary>Чанковые узлы (Ф5.1): MeshInstance3D на чанк с
    /// visibility_range_end — frustum + дистанционное отсечение.</summary>
    private void AddChunkNodes(List<OsmMeshBuilder.ChunkOut> chunks,
        string name, Node parent = null)
    {
        if (chunks == null || chunks.Count == 0) return;
        Node target = parent ?? this;
        foreach (var c in chunks)
        {
            var node = new MeshInstance3D
            {
                Name = $"{name}_c",
                Mesh = c.Mesh,
                VisibilityRangeEnd = c.RangeEnd,
            };
            target.AddChild(node, true); // readable: дубли имён не «@MeshInstance3D@N»
        }
        if (parent == null)
            GD.Print($"[8] узел {name}: {chunks.Count} чанков " +
                     "(frustum + visibility ranges)");
    }

    /// <summary>Сохранение сцены (Ф5.2): меши узлов osm_*, POI-мультимеши,
    /// подписи, позиции фонарей → meta.json + .res ресурсы Godot.</summary>
    /// <summary>11.6: сохранение терраина в кеш-сцену — меш (terrain.res),
    /// сетка высот (terrain_grid.bin, W*H float) и финальная спутниковая
    /// текстура (satellite.png). Возвращает секцию для meta.json или null
    /// при ошибке (кеш останется v1 — загрузка отработает как раньше).</summary>
    private Dictionary<string, object> SaveTerrainCache(
        string dir, ArrayMesh mesh, Image satImg, TerrainData grid,
        string mode)
    {
        try
        {
            Directory.CreateDirectory(ProjectSettings.GlobalizePath(dir));
            var meshCopy = mesh.Duplicate(true) as ArrayMesh;
            if (meshCopy == null ||
                ResourceSaver.Save(meshCopy, $"{dir}/terrain.res") != Error.Ok)
            {
                GD.Print("[7] save terrain.res: ошибка ResourceSaver");
                return null;
            }
            using (var bw = new BinaryWriter(File.OpenWrite(
                ProjectSettings.GlobalizePath($"{dir}/terrain_grid.bin"))))
            {
                bw.Write(grid.W);
                bw.Write(grid.H);
                bw.Write(grid.StepX);
                bw.Write(grid.StepZ);
                bw.Write(grid.MinH);
                bw.Write(grid.MaxH);
                foreach (float h in grid.Heights)
                    bw.Write(h);
            }
            var section = new Dictionary<string, object>
            {
                ["mesh"] = "terrain.res",
                ["grid"] = "terrain_grid.bin",
                ["mode"] = mode,
                ["w"] = (double)grid.W,
                ["h"] = (double)grid.H,
            };
            if (mode != "texture" && satImg != null)
            {
                satImg.SavePng(ProjectSettings.GlobalizePath(
                    $"{dir}/satellite.png"));
                section["texture"] = "satellite.png";
            }
            return section;
        }
        catch (Exception ex)
        {
            GD.Print($"[7] кеш терраина: ошибка сохранения — {ex.Message}");
            return null;
        }
    }

    /// <summary>11.6: загрузка терраина из кеш-сцены (GOR_SCENE_LOAD) —
    /// скип сетевого fetch высот и спутника, склейки и билда меша.
    /// false — терраина в кеше нет (кеш v1), вызывающий код fetch'ит сам.</summary>
    private bool TryLoadTerrainCache(string dir, out ArrayMesh mesh,
        out Texture2D tex, out TerrainData grid, out string mode)
    {
        mesh = null;
        tex = null;
        grid = null;
        mode = "satellite";
        try
        {
            string metaPath = ProjectSettings.GlobalizePath($"{dir}/meta.json");
            if (!File.Exists(metaPath))
                return false;
            var meta = JsonDocument.Parse(File.ReadAllText(metaPath))
                .RootElement;
            if (!meta.TryGetProperty("terrain", out var tr) ||
                tr.ValueKind != JsonValueKind.Object)
                return false; // кеш v1 без секции терраина
            string meshFile = tr.GetProperty("mesh").GetString() ?? "";
            string gridFile = tr.GetProperty("grid").GetString() ?? "";
            if (tr.TryGetProperty("mode", out var m))
                mode = m.GetString() ?? "satellite";
            if (!File.Exists(ProjectSettings.GlobalizePath(
                    $"{dir}/{meshFile}")) ||
                !File.Exists(ProjectSettings.GlobalizePath(
                    $"{dir}/{gridFile}")))
                return false;
            mesh = ResourceLoader.Load<ArrayMesh>(
                $"{dir}/{meshFile}");
            if (mesh == null)
                return false;
            using (var br = new BinaryReader(File.OpenRead(
                ProjectSettings.GlobalizePath($"{dir}/{gridFile}"))))
            {
                int w = br.ReadInt32();
                int h = br.ReadInt32();
                var g = new TerrainData
                {
                    W = w,
                    H = h,
                    StepX = br.ReadSingle(),
                    StepZ = br.ReadSingle(),
                    MinH = br.ReadSingle(),
                    MaxH = br.ReadSingle(),
                };
                var hs = new float[w * h];
                for (int i = 0; i < hs.Length; i++)
                    hs[i] = br.ReadSingle();
                g.Heights = hs;
                grid = g;
            }
            if (mode == "texture")
            {
                tex = GD.Load<Texture2D>(
                    "res://materials/terrain/grass.png");
                return tex != null;
            }
            if (!tr.TryGetProperty("texture", out var t))
                return false; // сетка/меш есть, текстуры нет — редкий кейс
            string texFile = t.GetString() ?? "";
            var img = Image.LoadFromFile(
                ProjectSettings.GlobalizePath($"{dir}/{texFile}"));
            if (img == null)
                return false;
            img.Resize(_textureSize, _textureSize,
                Image.Interpolation.Lanczos);
            if (_mipmaps)
                img.GenerateMipmaps();
            tex = ImageTexture.CreateFromImage(img);
            return tex != null;
        }
        catch (Exception ex)
        {
            GD.Print($"[1-6] терраин из кеша: ошибка — {ex.Message}");
            return false;
        }
    }

    private void SaveSceneCache(string dir, OsmMeshBuilder.Result res,
        Dictionary<string, object> terrainMeta = null, Node host = null)
    {
        try
        {
            string g = ProjectSettings.GlobalizePath(dir);
            Directory.CreateDirectory(g);
            int i = 0;
            var nodes = new List<object>();
            var plain = new List<string>();
            Node owner = host ?? this;
            foreach (var child in owner.GetChildren())
            {
                if (child is MultiMeshInstance3D pm &&
                    pm.Name.ToString().StartsWith("osm_poi_"))
                {
                    string file = $"poi_{i}.res";
                    var mmCopy = pm.Multimesh.Duplicate(true) as MultiMesh;
                    if (mmCopy == null ||
                        ResourceSaver.Save(mmCopy,
                            $"{dir}/{file}") != Error.Ok)
                    {
                        GD.Print($"[7] save {file} ({pm.Name}): " +
                                 "ошибка ResourceSaver");
                        continue;
                    }
                    nodes.Add(new Dictionary<string, object>
                    {
                        ["name"] = pm.Name.ToString(),
                        ["file"] = file,
                    });
                    i++;
                }
                else if (child is MeshInstance3D mi &&
                         mi.Name.ToString().StartsWith("osm_"))
                {
                    string file = $"mesh_{i}.res";
                    // Глубокая копия: материалы чанков шарятся между узлами,
                    // ResourceSaver «крадёт» путь у подресурса при первом
                    // сохранении — последующие файлы падают.
                    var meshCopy = mi.Mesh.Duplicate(true) as ArrayMesh;
                    if (meshCopy == null ||
                        ResourceSaver.Save(meshCopy,
                            $"{dir}/{file}") != Error.Ok)
                    {
                        GD.Print($"[7] save {file} ({mi.Name}): " +
                                 "ошибка ResourceSaver");
                        continue;
                    }
                    var rec = new Dictionary<string, object>
                    {
                        ["name"] = mi.Name.ToString(),
                        ["file"] = file,
                    };
                    if (mi.VisibilityRangeEnd > 0)
                        rec["range_end"] = (double)mi.VisibilityRangeEnd;
                    if (mi.MaterialOverride != null)
                        plain.Add(mi.Name.ToString());
                    nodes.Add(rec);
                    i++;
                }
            }
            var labelsArr = new List<object>();
            var labelsNode = owner.GetNodeOrNull<Node3D>("osm_labels");
            if (labelsNode != null)
                foreach (var c in labelsNode.GetChildren())
                    if (c is Label3D lb)
                        labelsArr.Add(new Dictionary<string, object>
                        {
                            ["t"] = lb.Text,
                            ["x"] = (double)lb.Position.X,
                            ["y"] = (double)lb.Position.Y,
                            ["z"] = (double)lb.Position.Z,
                            ["px"] = (double)lb.PixelSize,
                            // 5.5: ориентация/вид подписи (адресные — плоские)
                            ["b"] = lb.Billboard ==
                                    BaseMaterial3D.BillboardModeEnum.Enabled ? 1 : 0,
                            ["c"] = lb.Modulate.ToHtml(false),
                            ["y"] = (double)lb.RotationDegrees.Y,
                            ["v"] = (double)lb.Get("visibility_range_end").AsSingle(),
                        });
            var lampsArr = res.LampHeads
                .Select(p => (object)new[]
                    { (double)p.X, (double)p.Y, (double)p.Z })
                .ToList();
            var chimArr = res.ChimneyTops
                .Select(p => (object)new[]
                    { (double)p.X, (double)p.Y, (double)p.Z })
                .ToList();
            var meta = new Dictionary<string, object>
            {
                ["version"] = 2,
                ["summary"] = res.Summary,
                ["vertices"] = (long)res.Vertices,
                ["counts"] = new Dictionary<string, object> // v0.43.1: HUD при GOR_SCENE_LOAD
                {
                    ["buildings"] = res.BuildingCount,
                    ["roads"] = res.RoadCount,
                    ["water"] = res.WaterCount,
                    ["landuse"] = res.LanduseCount,
                    ["labels"] = labelsArr.Count,
                },
                ["plain_nodes"] = plain,
                ["nodes"] = nodes,
                ["labels"] = labelsArr,
                ["lamps"] = lampsArr,
                ["chimneys"] = chimArr,
            };
            if (terrainMeta != null) // 11.6: секция терраина (mesh/grid/texture)
                meta["terrain"] = terrainMeta;
            File.WriteAllText($"{g}/meta.json",
                JsonSerializer.Serialize(meta));
            long bytes = new DirectoryInfo(g).EnumerateFiles()
                .Sum(f => f.Length);
            GD.Print($"[7] сцена сохранена: {dir} ({i} ресурсов, " +
                     $"подписей {labelsArr.Count}, {bytes / 1024} КиБ)");
        }
        catch (Exception ex)
        {
            GD.Print($"[7] кеш сцены: ошибка сохранения — {ex.Message}");
        }
    }

    /// <summary>Счётчики сцены из meta.json — HUD при загрузке из кеша
    /// (GOR_SCENE_LOAD), где OsmMeshBuilder.Result недоступен (v0.43.1).</summary>
    internal sealed class SceneCounts
    {
        public long Vertices;
        public int Buildings, Roads, Water, Landuse, Labels;
    }

    /// <summary>Парс блока counts из meta.json. null — старый кеш v1
    /// без счётчиков: HUD показывает нули, как раньше (обратная
    /// совместимость).</summary>
    internal static SceneCounts ParseSceneCounts(JsonElement meta)
    {
        if (!meta.TryGetProperty("counts", out var c) ||
            c.ValueKind != JsonValueKind.Object)
            return null;
        int Get(string name) =>
            c.TryGetProperty(name, out var el) &&
            el.ValueKind == JsonValueKind.Number
                ? el.GetInt32() : 0;
        return new SceneCounts
        {
            Vertices = meta.TryGetProperty("vertices", out var v) &&
                       v.ValueKind == JsonValueKind.Number
                ? v.GetInt64() : 0,
            Buildings = Get("buildings"),
            Roads = Get("roads"),
            Water = Get("water"),
            Landuse = Get("landuse"),
            Labels = Get("labels"),
        };
    }

    /// <summary>Загрузка сцены из кеша (Ф5.2): меши/POI/подписи/фонари.
    /// true — сцена восстановлена, шаги OSM/билд/подписи пропускаются.</summary>
    private bool LoadSceneCache(string dir, out long verts, out string summary,
        out SceneCounts counts, Node host = null)
    {
        verts = 0;
        summary = "";
        counts = null;
        try
        {
            string metaPath = ProjectSettings.GlobalizePath($"{dir}/meta.json");
            if (!File.Exists(metaPath))
            {
                GD.Print($"[7] кеш сцены {dir}: meta.json нет — полный билд");
                return false;
            }
            var meta = JsonDocument.Parse(File.ReadAllText(metaPath))
                .RootElement;
            verts = meta.GetProperty("vertices").GetInt64();
            summary = meta.GetProperty("summary").GetString() ?? "";
            counts = ParseSceneCounts(meta); // v0.43.1: null на старом кеше v1
            var plainSet = new HashSet<string>(
                meta.GetProperty("plain_nodes").EnumerateArray()
                    .Select(j => j.GetString() ?? ""));
            int meshN = 0, poiN = 0;
            foreach (var item in meta.GetProperty("nodes").EnumerateArray())
            {
                string name = item.GetProperty("name").GetString() ?? "";
                string path = $"{dir}/{item.GetProperty("file").GetString()}";
                if (!File.Exists(ProjectSettings.GlobalizePath(path)))
                    continue;
                if (name.StartsWith("osm_poi_"))
                {
                    var mm = ResourceLoader.Load<MultiMesh>(path);
                    if (mm == null) continue;
                    var node = new MultiMeshInstance3D
                    {
                        Name = name,
                        Multimesh = mm,
                    };
                    if (_unshaded)
                        node.MaterialOverride = new StandardMaterial3D
                        {
                            VertexColorUseAsAlbedo = true,
                            ShadingMode = BaseMaterial3D.ShadingModeEnum
                                .Unshaded,
                            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                        };
                    (host ?? this).AddChild(node);
                    poiN++;
                }
                else
                {
                    var mesh = ResourceLoader.Load<ArrayMesh>(path);
                    if (mesh == null) continue;
                    var node = new MeshInstance3D
                    {
                        Name = name,
                        Mesh = mesh,
                    };
                    if (item.TryGetProperty("range_end",
                            out var re) && re.GetDouble() > 0)
                        node.VisibilityRangeEnd = (float)re.GetDouble();
                    if (plainSet.Contains(name))
                        node.MaterialOverride = new StandardMaterial3D
                        {
                            VertexColorUseAsAlbedo = true,
                            Roughness = 1.0f,
                            Metallic = 0.0f,
                            ShadingMode = _unshaded
                                ? BaseMaterial3D.ShadingModeEnum.Unshaded
                                : BaseMaterial3D.ShadingModeEnum.PerPixel,
                            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                        };
                    (host ?? this).AddChild(node);
                    meshN++;
                }
            }
            // Подписи: текст, позиция, pixel size.
            if (meta.TryGetProperty("labels", out var labels) &&
                labels.GetArrayLength() > 0)
            {
                var parent = new Node3D { Name = "osm_labels" };
                (host ?? this).AddChild(parent);
                foreach (var l in labels.EnumerateArray())
                {
                    float vr = l.TryGetProperty("v", out var vEl)
                        ? (float)vEl.GetDouble() : 0f;
                    var lb = new Label3D
                    {
                        Text = l.GetProperty("t").GetString() ?? "",
                        Position = new Vector3(
                            (float)l.GetProperty("x").GetDouble(),
                            (float)l.GetProperty("y").GetDouble(),
                            (float)l.GetProperty("z").GetDouble()),
                        PixelSize = (float)l.GetProperty("px").GetDouble(),
                        FontSize = 48,
                        OutlineSize = 12,
                        Modulate = l.TryGetProperty("c", out var cEl)
                            ? new Color(cEl.GetString())
                            : Colors.White,
                        OutlineModulate = new Color(0, 0, 0, 0.9f),
                        Billboard = !l.TryGetProperty("b", out var bEl) ||
                                    bEl.GetInt64() == 1
                            ? BaseMaterial3D.BillboardModeEnum.Enabled
                            : BaseMaterial3D.BillboardModeEnum.Disabled,
                    };
                    if (l.TryGetProperty("y", out var yawEl))
                        lb.RotationDegrees = new Vector3(0, (float)yawEl.GetDouble(), 0);
                    if (vr > 0)
                        lb.Set("visibility_range_end", vr);
                    parent.AddChild(lb);
                }
                _cachedLabels = labels.GetArrayLength();
            }
            // Позиции фонарей для ночного режима.
            if (meta.TryGetProperty("lamps", out var lamps))
                foreach (var l in lamps.EnumerateArray())
                    _cachedLamps.Add(new Vector3(
                        (float)l[0].GetDouble(),
                        (float)l[1].GetDouble(),
                        (float)l[2].GetDouble()));
            if (meta.TryGetProperty("chimneys", out var chim))
                foreach (var c in chim.EnumerateArray())
                    _cachedChimneys.Add(new Vector3(
                        (float)c[0].GetDouble(),
                        (float)c[1].GetDouble(),
                        (float)c[2].GetDouble()));
            GD.Print($"[7] кеш сцены {dir}: меш-узлов {meshN}, " +
                     $"POI {poiN}, подписей {_cachedLabels}");
            return meshN > 0;
        }
        catch (Exception ex)
        {
            GD.Print($"[7] кеш сцены: ошибка загрузки — {ex.Message}");
            return false;
        }
    }

    // ------------------------------------------------------------------
    // Ф16.1: неблокирующие IO кеша и бюджет нод
    // ------------------------------------------------------------------

    /// <summary>Результат фоновой загрузки терраина из кеша (Ф16.1).</summary>
    internal sealed class TerrainCacheLoad
    {
        public bool Ok;
        public ArrayMesh Mesh;
        public Texture2D Tex;
        public TerrainData Grid;
        public string Mode = "satellite";
    }

    /// <summary>Подготовленные в фоне данные терраина из кеша (Ф16.1).</summary>
    private sealed class TerrainPrep
    {
        public string MeshFile;
        public TerrainData Grid;
        public string Mode;
        public Image Img;
    }

    /// <summary>Ф16.1: терраин из кеша — meta/сетка/PNG декодируются в фоне
    /// (File/Image потокобезопасны); ResourceLoader и текстура — главный.</summary>
    private async Task<TerrainCacheLoad> TryLoadTerrainCacheBgAsync(string dir)
    {
        var outp = new TerrainCacheLoad();
        try
        {
            string metaPath = ProjectSettings.GlobalizePath($"{dir}/meta.json");
            if (!File.Exists(metaPath))
                return outp;
            var prep = await Task.Run(() =>
            {
                var meta = JsonDocument.Parse(File.ReadAllText(metaPath)).RootElement;
                if (!meta.TryGetProperty("terrain", out var tr) ||
                    tr.ValueKind != JsonValueKind.Object)
                    return null; // кеш v1 без секции терраина
                string meshFile = tr.GetProperty("mesh").GetString() ?? "";
                string gridFile = tr.GetProperty("grid").GetString() ?? "";
                string m = "satellite";
                if (tr.TryGetProperty("mode", out var mEl))
                    m = mEl.GetString() ?? "satellite";
                if (!File.Exists(ProjectSettings.GlobalizePath($"{dir}/{meshFile}")) ||
                    !File.Exists(ProjectSettings.GlobalizePath($"{dir}/{gridFile}")))
                    return null;
                TerrainData g;
                using (var br = new BinaryReader(File.OpenRead(
                    ProjectSettings.GlobalizePath($"{dir}/{gridFile}"))))
                {
                    int w = br.ReadInt32();
                    int h = br.ReadInt32();
                    g = new TerrainData
                    {
                        W = w, H = h,
                        StepX = br.ReadSingle(), StepZ = br.ReadSingle(),
                        MinH = br.ReadSingle(), MaxH = br.ReadSingle(),
                    };
                    var hs = new float[w * h];
                    for (int i = 0; i < hs.Length; i++)
                        hs[i] = br.ReadSingle();
                    g.Heights = hs;
                }
                Image img = null;
                if (m != "texture")
                {
                    if (!tr.TryGetProperty("texture", out var tEl))
                        return null; // сетка/меш есть, текстуры нет — редкий кейс
                    img = Image.LoadFromFile(ProjectSettings.GlobalizePath(
                        $"{dir}/{tEl.GetString() ?? ""}"));
                    if (img == null)
                        return null;
                    img.Resize(_textureSize, _textureSize,
                        Image.Interpolation.Lanczos);
                    if (_mipmaps)
                        img.GenerateMipmaps();
                }
                return new TerrainPrep { MeshFile = meshFile, Grid = g, Mode = m, Img = img };
            });
            if (prep == null || prep.Grid == null)
                return outp;
            outp.Mode = prep.Mode;
            outp.Grid = prep.Grid;
            outp.Mesh = ResourceLoader.Load<ArrayMesh>($"{dir}/{prep.MeshFile}"); // главный
            if (outp.Mesh == null)
                return outp;
            if (prep.Mode == "texture")
                outp.Tex = GD.Load<Texture2D>("res://materials/terrain/grass.png");
            else
                outp.Tex = ImageTexture.CreateFromImage(prep.Img);   // главный поток
            outp.Ok = outp.Tex != null;
            return outp;
        }
        catch (Exception ex)
        {
            GD.Print($"[1-6] терраин из кеша (bg): ошибка — {ex.Message}");
            return outp;
        }
    }

    /// <summary>Ф16.1: сохранение терраина тайла — grid.bin и PNG в фоне
    /// (File/Image потокобезопасны), terrain.res (ResourceSaver) на главном.
    /// Секция совместима с загрузчиками TryLoadTerrainCache(Async).</summary>
    private async Task<Dictionary<string, object>> SaveTileCacheAsync(
        string dir, ArrayMesh tMesh, Image satImg, TerrainData grid, string mode)
    {
        try
        {
            string g = ProjectSettings.GlobalizePath(dir);
            Directory.CreateDirectory(g);
            await Task.Run(() =>
            {
                using (var bw = new BinaryWriter(File.OpenWrite(
                    Path.Combine(g, "terrain_grid.bin"))))
                {
                    bw.Write(grid.W);
                    bw.Write(grid.H);
                    bw.Write(grid.StepX);
                    bw.Write(grid.StepZ);
                    bw.Write(grid.MinH);
                    bw.Write(grid.MaxH);
                    foreach (float h in grid.Heights)
                        bw.Write(h);
                }
                if (mode != "texture" && satImg != null)
                    satImg.SavePng(Path.Combine(g, "satellite.png"));
            });
            var meshCopy = tMesh.Duplicate(true) as ArrayMesh;
            if (meshCopy == null ||
                ResourceSaver.Save(meshCopy, $"{dir}/terrain.res") != Error.Ok)
            {
                GD.Print("[7] save terrain.res: ошибка ResourceSaver");
                return null;
            }
            var section = new Dictionary<string, object>
            {
                ["mesh"] = "terrain.res",
                ["grid"] = "terrain_grid.bin",
                ["mode"] = mode,
                ["w"] = (double)grid.W,
                ["h"] = (double)grid.H,
            };
            if (mode != "texture" && satImg != null)
                section["texture"] = "satellite.png";
            return section;
        }
        catch (Exception ex)
        {
            GD.Print($"[7] кеш терраина (bg): ошибка сохранения — {ex.Message}");
            return null;
        }
    }

    private static void WriteSurfBufs(BinaryWriter bw,
        List<OsmMeshBuilder.SurfBuf> surfs)
    {
        bw.Write(surfs.Count);
        foreach (var s in surfs)
        {
            bw.Write(s.Mat ?? "");
            bw.Write(s.V.Length);
            foreach (var v in s.V)
            { bw.Write(v.X); bw.Write(v.Y); bw.Write(v.Z); }
            foreach (var v in s.N)
            { bw.Write(v.X); bw.Write(v.Y); bw.Write(v.Z); }
            bool hasC = s.C != null && s.C.Length == s.V.Length;
            bw.Write(hasC ? (byte)1 : (byte)0);
            if (hasC)
                foreach (var c in s.C)
                { bw.Write(c.R); bw.Write(c.G); bw.Write(c.B); bw.Write(c.A); }
            bool hasUv = s.Uv != null && s.Uv.Length == s.V.Length;
            bw.Write(hasUv ? (byte)1 : (byte)0);
            if (hasUv)
                foreach (var u in s.Uv)
                { bw.Write(u.X); bw.Write(u.Y); }
        }
    }

    private static OsmMeshBuilder.SurfBuf[] ReadSurfBufs(BinaryReader br)
    {
        int n = br.ReadInt32();
        var res = new OsmMeshBuilder.SurfBuf[n];
        for (int i = 0; i < n; i++)
        {
            var b = new OsmMeshBuilder.SurfBuf { Mat = br.ReadString() };
            int vc = br.ReadInt32();
            b.V = new Vector3[vc];
            b.N = new Vector3[vc];
            for (int j = 0; j < vc; j++)
                b.V[j] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            for (int j = 0; j < vc; j++)
                b.N[j] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            if (br.ReadByte() == 1)
            {
                b.C = new Color[vc];
                for (int j = 0; j < vc; j++)
                    b.C[j] = new Color(br.ReadSingle(), br.ReadSingle(),
                        br.ReadSingle(), br.ReadSingle());
            }
            if (br.ReadByte() == 1)
            {
                b.Uv = new Vector2[vc];
                for (int j = 0; j < vc; j++)
                    b.Uv[j] = new Vector2(br.ReadSingle(), br.ReadSingle());
            }
            res[i] = b;
        }
        return res;
    }

    private static void WritePoiGroup(BinaryWriter bw, PoiGroup grp)
    {
        bw.Write(grp.Name);
        bw.Write(grp.ProtoName != null ? (byte)1 : (byte)0);
        if (grp.ProtoName != null)
        {
            bw.Write(grp.ProtoName);
            bw.Write(grp.ProtoTex ?? "");
            bw.Write(grp.ProtoTint ?? "");
            bw.Write(grp.ProtoOnlyTint ? (byte)1 : (byte)0);
        }
        bw.Write(grp.UseColors ? (byte)1 : (byte)0);
        bw.Write(grp.Xforms.Count);
        foreach (var xf in grp.Xforms)
        {
            bw.Write(xf.Basis.Column0.X); bw.Write(xf.Basis.Column0.Y); bw.Write(xf.Basis.Column0.Z);
            bw.Write(xf.Basis.Column1.X); bw.Write(xf.Basis.Column1.Y); bw.Write(xf.Basis.Column1.Z);
            bw.Write(xf.Basis.Column2.X); bw.Write(xf.Basis.Column2.Y); bw.Write(xf.Basis.Column2.Z);
            bw.Write(xf.Origin.X); bw.Write(xf.Origin.Y); bw.Write(xf.Origin.Z);
        }
        int colCount = grp.UseColors
            ? Math.Min(grp.Xforms.Count, grp.Colors.Count) : 0;
        bw.Write(colCount);
        for (int i = 0; i < colCount; i++)
        {
            var c = grp.Colors[i];
            bw.Write(c.R); bw.Write(c.G); bw.Write(c.B); bw.Write(c.A);
        }
    }

    private static PoiGroup ReadPoiGroup(BinaryReader br)
    {
        var g = new PoiGroup { Name = br.ReadString() };
        if (br.ReadByte() == 1)   // OBJ-прототип
        {
            g.ProtoName = br.ReadString();
            g.ProtoTex = br.ReadString();
            if (g.ProtoTex.Length == 0) g.ProtoTex = null;
            g.ProtoTint = br.ReadString();
            if (g.ProtoTint.Length == 0) g.ProtoTint = null;
            g.ProtoOnlyTint = br.ReadByte() == 1;
        }
        g.UseColors = br.ReadByte() == 1;
        int cnt = br.ReadInt32();
        for (int i = 0; i < cnt; i++)
        {
            var c0 = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            var c1 = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            var c2 = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            var o = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            g.Xforms.Add(new Transform3D(new Basis(c0, c1, c2), o));
        }
        int colCount = br.ReadInt32();
        for (int i = 0; i < colCount; i++)
            g.Colors.Add(new Color(br.ReadSingle(), br.ReadSingle(),
                br.ReadSingle(), br.ReadSingle()));
        return g;
    }

    /// <summary>Ф16.1: план сохранения v3 — записи узлов/POI/подписей и
    /// списки бинарных записей. Без IO; owner — нода с подписями (host ?? this).</summary>
    private static (Dictionary<string, object> Meta,
        List<(string File, List<OsmMeshBuilder.SurfBuf> Surfs)> MeshWrites,
        List<(string File, PoiGroup Grp)> PoiWrites) BuildV3SceneMeta(
            string dir, OsmMeshBuilder.Result res,
            Dictionary<string, object> terrainMeta, Node owner, bool unshaded)
    {
        var nodes = new List<object>();
        var pois = new List<object>();
        var plain = new List<string>();
        var meshWrites = new List<(string File, List<OsmMeshBuilder.SurfBuf> Surfs)>();
        var poiWrites = new List<(string File, PoiGroup Grp)>();
        int i = 0;
        void AddMeshRec(string name, List<OsmMeshBuilder.SurfBuf> surfs,
            float rangeEnd, bool alwaysPlain)
        {
            if (surfs == null || surfs.Count == 0) return;
            string file = $"mesh_{i}.bin";
            var rec = new Dictionary<string, object>
            {
                ["name"] = name, ["file"] = file,
            };
            if (rangeEnd > 0) rec["range_end"] = (double)rangeEnd;
            if (alwaysPlain || unshaded) plain.Add(name);
            nodes.Add(rec);
            meshWrites.Add((file, surfs));
            i++;
        }
        // Порядок и имена — как у монтирования в LoadStreamTileAsyncBg.
        if (res.BuildingChunks != null)
            foreach (var c in res.BuildingChunks)
                AddMeshRec("osm_buildings_c", c.Bufs, c.RangeEnd, false);
        else
            AddMeshRec("osm_buildings", res.DefBuildings, 0f, false);
        if (res.RoadChunks != null)
            foreach (var c in res.RoadChunks)
                AddMeshRec("osm_roads_c", c.Bufs, c.RangeEnd, false);
        else
            AddMeshRec("osm_roads", res.DefRoads, 0f, false);
        if (res.BarrierChunks != null)
            foreach (var c in res.BarrierChunks)
                AddMeshRec("osm_barriers_c", c.Bufs, c.RangeEnd, false);
        else
            AddMeshRec("osm_barriers", res.DefBarriers, 0f, false);
        AddMeshRec("osm_water", res.DefWater ?? res.DefWaterPlain, 0f, false);
        AddMeshRec("osm_landuse", res.DefLanduse, 0f, true);
        foreach (var grp in res.Poi)
        {
            if (grp.Mesh == null || grp.Xforms.Count == 0) continue;
            string file = $"poi_{poiWrites.Count}.bin";
            poiWrites.Add((file, grp));
            pois.Add(new Dictionary<string, object>
            {
                ["name"] = $"osm_poi_{grp.Name}", ["file"] = file,
            });
            if (unshaded) plain.Add($"osm_poi_{grp.Name}");
        }

        var labelsArr = new List<object>();
        var labelsNode = owner?.GetNodeOrNull<Node3D>("osm_labels");
        if (labelsNode != null)
            foreach (var c in labelsNode.GetChildren())
                if (c is Label3D lb)
                    labelsArr.Add(new Dictionary<string, object>
                    {
                        ["t"] = lb.Text,
                        ["x"] = (double)lb.Position.X,
                        ["y"] = (double)lb.Position.Y,
                        ["z"] = (double)lb.Position.Z,
                        ["px"] = (double)lb.PixelSize,
                        ["b"] = lb.Billboard ==
                                BaseMaterial3D.BillboardModeEnum.Enabled ? 1 : 0,
                        ["c"] = lb.Modulate.ToHtml(false),
                        ["y"] = (double)lb.RotationDegrees.Y,
                        ["v"] = (double)lb.Get("visibility_range_end").AsSingle(),
                    });
        var lampsArr = res.LampHeads
            .Select(p => (object)new[]
                { (double)p.X, (double)p.Y, (double)p.Z })
            .ToList();
        var chimArr = res.ChimneyTops
            .Select(p => (object)new[]
                { (double)p.X, (double)p.Y, (double)p.Z })
            .ToList();

        var meta = new Dictionary<string, object>
        {
            ["version"] = 2,
            ["format"] = 3,
            ["summary"] = res.Summary,
            ["vertices"] = (long)res.Vertices,
            ["counts"] = new Dictionary<string, object>
            {
                ["buildings"] = res.BuildingCount,
                ["roads"] = res.RoadCount,
                ["water"] = res.WaterCount,
                ["landuse"] = res.LanduseCount,
                ["labels"] = labelsArr.Count,
            },
            ["plain_nodes"] = plain,
            ["nodes"] = nodes,
            ["pois"] = pois,
            ["labels"] = labelsArr,
            ["lamps"] = lampsArr,
            ["chimneys"] = chimArr,
        };
        if (terrainMeta != null)
            meta["terrain"] = terrainMeta;
        return (meta, meshWrites, poiWrites);
    }

    /// <summary>Ф16.1: запись бинарных буферов v3 (чистый C# + File —
    /// потокобезопасно; вызывается и из Task.Run, и из selftest).</summary>
    private static void WriteV3Binaries(string gDir,
        List<(string File, List<OsmMeshBuilder.SurfBuf> Surfs)> meshWrites,
        List<(string File, PoiGroup Grp)> poiWrites)
    {
        foreach (var (file, surfs) in meshWrites)
            using (var bw = new BinaryWriter(File.Create(Path.Combine(gDir, file))))
                WriteSurfBufs(bw, surfs);
        foreach (var (file, grp) in poiWrites)
            using (var bw = new BinaryWriter(File.Create(Path.Combine(gDir, file))))
                WritePoiGroup(bw, grp);
    }

    /// <summary>Ф16.1: кеш сцены v3 — бинарные буферы поверхностей вместо
    /// ResourceSaver. .bin пишутся в Task.Run (чистый C#), meta.json —
    /// на главном. Загрузка — LoadSceneCacheAsync(format=3).</summary>
    private async Task SaveSceneCacheV3Async(string dir, OsmMeshBuilder.Result res,
        Dictionary<string, object> terrainMeta, Node host = null)
    {
        try
        {
            var (meta, meshWrites, poiWrites) = BuildV3SceneMeta(
                dir, res, terrainMeta, host ?? this, _unshaded);
            string g = ProjectSettings.GlobalizePath(dir);
            Directory.CreateDirectory(g);
            // Тяжёлое IO — фон (чистый C#).
            await Task.Run(() => WriteV3Binaries(g, meshWrites, poiWrites));
            File.WriteAllText($"{g}/meta.json", JsonSerializer.Serialize(meta));
            long bytes = new DirectoryInfo(g).EnumerateFiles()
                .Sum(f => f.Length);
            var nodesCnt = ((List<object>)meta["nodes"]).Count +
                ((List<object>)meta["pois"]).Count;
            GD.Print($"[7] сцена v3 сохранена: {dir} ({nodesCnt} ресурсов, " +
                     $"{((List<object>)meta["labels"]).Count} подписей, {bytes / 1024} КиБ)");
        }
        catch (Exception ex)
        {
            GD.Print($"[7] кеш сцены v3: ошибка сохранения — {ex.Message}");
        }
    }

    /// <summary>Результат загрузки кеша сцены (Ф16.1).</summary>
    internal sealed class SceneCacheLoad
    {
        public bool Ok;
        public long Verts;
        public string Summary;
        public SceneCounts Counts;
    }

    /// <summary>Ф16.1: загрузка кеша сцены с поддержкой формата v3 (бинарные
    /// буферы): декод .bin — в фоне (bgDecode), ArrayMesh/ноды — главный.
    /// Кеш v1/v2 — прежний LoadSceneCache без изменений.</summary>
    private async Task<SceneCacheLoad> LoadSceneCacheAsync(string dir,
        Node host = null, bool bgDecode = false)
    {
        var outp = new SceneCacheLoad();
        try
        {
            string metaPath = ProjectSettings.GlobalizePath($"{dir}/meta.json");
            if (!File.Exists(metaPath))
                return outp;
            var meta = JsonDocument.Parse(File.ReadAllText(metaPath)).RootElement;
            int fmt = meta.TryGetProperty("format", out var fEl)
                ? fEl.GetInt32() : 2;
            if (fmt < 3)
            {
                outp.Ok = LoadSceneCache(dir, out outp.Verts, out outp.Summary,
                    out outp.Counts, host);
                return outp;
            }

            outp.Verts = meta.GetProperty("vertices").GetInt64();
            outp.Summary = meta.GetProperty("summary").GetString() ?? "";
            outp.Counts = ParseSceneCounts(meta);
            var plainSet = new HashSet<string>(
                meta.GetProperty("plain_nodes").EnumerateArray()
                    .Select(j => j.GetString() ?? ""));
            var recs = new List<(string Name, string Path, float Range, bool Plain)>();
            foreach (var item in meta.GetProperty("nodes").EnumerateArray())
            {
                string name = item.GetProperty("name").GetString() ?? "";
                string path = $"{dir}/{item.GetProperty("file").GetString()}";
                if (!File.Exists(ProjectSettings.GlobalizePath(path)))
                    continue;
                float range = item.TryGetProperty("range_end", out var re)
                    ? (float)re.GetDouble() : 0f;
                recs.Add((name, ProjectSettings.GlobalizePath(path),
                    range, plainSet.Contains(name)));
            }
            var poiPaths = new List<string>();
            if (meta.TryGetProperty("pois", out var poisArr))
                foreach (var item in poisArr.EnumerateArray())
                {
                    string path = $"{dir}/{item.GetProperty("file").GetString()}";
                    if (File.Exists(ProjectSettings.GlobalizePath(path)))
                        poiPaths.Add(ProjectSettings.GlobalizePath(path));
                }

            // Декод (фон при bgDecode): чистый C# + File — потокобезопасно.
            List<(string Name, OsmMeshBuilder.SurfBuf[] Surfs, float Range, bool Plain)> meshes;
            List<PoiGroup> poiGroups;
            if (bgDecode && recs.Count > 0)
            {
                (meshes, poiGroups) = await Task.Run(
                    () => DecodeV3Binaries(recs, poiPaths));
            }
            else
            {
                (meshes, poiGroups) = DecodeV3Binaries(recs, poiPaths);
            }

            Node target = host ?? this;
            int meshN = 0;
            foreach (var r in meshes)
            {
                var mesh = OsmMeshBuilder.MeshFromSurfs(r.Surfs.ToList());
                if (mesh == null) continue;
                var node = new MeshInstance3D { Name = r.Name, Mesh = mesh };
                if (r.Range > 0)
                    node.VisibilityRangeEnd = r.Range;
                if (r.Plain)
                    node.MaterialOverride = new StandardMaterial3D
                    {
                        VertexColorUseAsAlbedo = true,
                        Roughness = 1.0f,
                        Metallic = 0.0f,
                        ShadingMode = _unshaded
                            ? BaseMaterial3D.ShadingModeEnum.Unshaded
                            : BaseMaterial3D.ShadingModeEnum.PerPixel,
                        CullMode = BaseMaterial3D.CullModeEnum.Disabled,
                    };
                target.AddChild(node);
                meshN++;
            }
            // POI-группы: прототипы резолвим на главном, мультимеши — как при билде.
            foreach (var pg in poiGroups)
                if (pg.Mesh == null)
                    pg.Mesh = pg.ProtoName == null
                        ? PoiMesh.Bake(pg.Name)
                        : OsmMeshBuilder.GetOrBuildObjArrayMesh(
                            pg.ProtoName, pg.ProtoTex, pg.ProtoTint, pg.ProtoOnlyTint);
            int poiN = poiGroups.Count;
            AddPoiLayers(poiGroups, host);
            // Подписи/лампы/трубы — как в v2.
            if (meta.TryGetProperty("labels", out var labels) &&
                labels.GetArrayLength() > 0)
            {
                var parent = new Node3D { Name = "osm_labels" };
                target.AddChild(parent);
                foreach (var l in labels.EnumerateArray())
                {
                    float vr = l.TryGetProperty("v", out var vEl)
                        ? (float)vEl.GetDouble() : 0f;
                    var lb = new Label3D
                    {
                        Text = l.GetProperty("t").GetString() ?? "",
                        Position = new Vector3(
                            (float)l.GetProperty("x").GetDouble(),
                            (float)l.GetProperty("y").GetDouble(),
                            (float)l.GetProperty("z").GetDouble()),
                        PixelSize = (float)l.GetProperty("px").GetDouble(),
                        FontSize = 48,
                        OutlineSize = 12,
                        Modulate = l.TryGetProperty("c", out var cEl)
                            ? new Color(cEl.GetString())
                            : Colors.White,
                        OutlineModulate = new Color(0, 0, 0, 0.9f),
                        Billboard = !l.TryGetProperty("b", out var bEl) ||
                                    bEl.GetInt64() == 1
                            ? BaseMaterial3D.BillboardModeEnum.Enabled
                            : BaseMaterial3D.BillboardModeEnum.Disabled,
                    };
                    if (l.TryGetProperty("y", out var yawEl))
                        lb.RotationDegrees = new Vector3(0, (float)yawEl.GetDouble(), 0);
                    if (vr > 0)
                        lb.Set("visibility_range_end", vr);
                    parent.AddChild(lb);
                }
                _cachedLabels = labels.GetArrayLength();
            }
            if (meta.TryGetProperty("lamps", out var lamps))
                foreach (var l in lamps.EnumerateArray())
                    _cachedLamps.Add(new Vector3(
                        (float)l[0].GetDouble(),
                        (float)l[1].GetDouble(),
                        (float)l[2].GetDouble()));
            if (meta.TryGetProperty("chimneys", out var chim))
                foreach (var c in chim.EnumerateArray())
                    _cachedChimneys.Add(new Vector3(
                        (float)c[0].GetDouble(),
                        (float)c[1].GetDouble(),
                        (float)c[2].GetDouble()));
            GD.Print($"[7] кеш сцены v3 {dir}: меш-узлов {meshN}, " +
                     $"POI {poiN}, подписей {_cachedLabels}");
            outp.Ok = meshN > 0 || poiN > 0;
            return outp;
        }
        catch (Exception ex)
        {
            GD.Print($"[7] кеш сцены v3: ошибка загрузки — {ex.Message}");
            return outp;
        }
    }

    private static (List<(string Name, OsmMeshBuilder.SurfBuf[] Surfs, float Range, bool Plain)> Meshes,
        List<PoiGroup> Pois) DecodeV3Binaries(
            List<(string Name, string Path, float Range, bool Plain)> recs,
            List<string> poiPaths)
    {
        var meshes = new List<(string, OsmMeshBuilder.SurfBuf[], float, bool)>();
        foreach (var (name, path, range, plain) in recs)
        {
            try
            {
                using var br = new BinaryReader(File.OpenRead(path));
                meshes.Add((name, ReadSurfBufs(br), range, plain));
            }
            catch { /* битый файл — узел пропускается */ }
        }
        var pois = new List<PoiGroup>();
        foreach (var path in poiPaths)
        {
            try
            {
                using var br = new BinaryReader(File.OpenRead(path));
                pois.Add(ReadPoiGroup(br));
            }
            catch { }
        }
        return (meshes, pois);
    }

    /// <summary>Ф16.1: чанковые узлы с бюджетом кадра — 24 ноды за кадр,
    /// между порциями WaitFrames(1): добавление тайла не съедает кадр.</summary>
    private async Task AddChunkNodesBudgeted(
        List<OsmMeshBuilder.ChunkOut> chunks, string name, Node parent)
    {
        if (chunks == null || chunks.Count == 0) return;
        const int batch = 24;
        for (int i = 0; i < chunks.Count; i += batch)
        {
            int end = Math.Min(i + batch, chunks.Count);
            for (int j = i; j < end; j++)
            {
                var c = chunks[j];
                var node = new MeshInstance3D
                {
                    Name = $"{name}_c",
                    Mesh = c.Mesh,
                    VisibilityRangeEnd = c.RangeEnd,
                };
                parent.AddChild(node, true); // readable: дубли имён не «@MeshInstance3D@N»
            }
            if (end < chunks.Count)
                await WaitFrames(1);
        }
    }

    /// <summary>Ночные источники (Ф5.3): OmniLight у головок фонарей в
    /// радиусе GOR_NIGHT_RADIUS (450 м) от центра сцены, максимум 150.</summary>
    private int AddNightLights(List<Vector3> lamps, Vector3 origin, Node host = null)
    {
        if (lamps.Count == 0) return 0;
        float radius = 450f;
        if (float.TryParse(SysEnv("GOR_NIGHT_RADIUS", "450"),
                NumberStyles.Any, CultureInfo.InvariantCulture,
                out float r) && r > 0f)
            radius = r;
        var parent = new Node3D { Name = "osm_night_lights" };
        (host ?? this).AddChild(parent);
        int n = 0;
        foreach (var p in lamps)
        {
            if (p.DistanceTo(origin) > radius) continue;
            parent.AddChild(new OmniLight3D
            {
                Position = p,
                OmniRange = 25f,
                OmniAttenuation = 1.1f,
                LightEnergy = 5.0f,
                LightColor = new Color(1.0f, 0.84f, 0.55f),
                ShadowEnabled = false,
            });
            if (++n >= 150) break;
        }
        return n;
    }

    /// <summary>v0.36: дым из труб (man_made=chimney) — CpuParticles3D:
    /// симуляция на CPU (llvmpipe-совместимо), квады-билборды с
    /// градиентом альфы; до 80 эмиттеров, видны до 700 м.</summary>
    private int AddChimneySmoke(List<Vector3> tops)
    {
        if (tops == null || tops.Count == 0) return 0;
        var parent = new Node3D { Name = "osm_chimney_smoke" };
        AddChild(parent);
        var ramp = new Gradient
        {
            Colors = new[]
            {
                new Color(0.82f, 0.82f, 0.85f, 0.30f),
                new Color(0.75f, 0.75f, 0.80f, 0.12f),
                new Color(0.70f, 0.70f, 0.75f, 0f),
            },
            Offsets = new[] { 0f, 0.55f, 1f },
        };
        var curve = new Curve();
        curve.AddPoint(new Vector2(0f, 0.35f));
        curve.AddPoint(new Vector2(1f, 1.8f));
        var mat = new StandardMaterial3D
        {
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            BillboardMode = BaseMaterial3D.BillboardModeEnum.Enabled,
            VertexColorUseAsAlbedo = true,
        };
        int n = 0;
        foreach (var p in tops)
        {
            if (n >= 80) break;
            var ps = new CpuParticles3D
            {
                Position = p,
                Amount = 18,
                Lifetime = 8f,
                Mesh = new QuadMesh { Size = new Vector2(1.6f, 1.6f) },
                EmissionShape = CpuParticles3D.EmissionShapeEnum.Sphere,
                EmissionSphereRadius = 0.35f,
                Direction = new Vector3(0, 1, 0),
                Spread = 10f,
                Gravity = new Vector3(0.30f, 1.05f, 0.06f),
                InitialVelocityMin = 0.5f,
                InitialVelocityMax = 1.0f,
                ScaleAmountMin = 0.35f,
                ScaleAmountMax = 0.75f,
                ScaleAmountCurve = curve,
                ColorRamp = ramp,
                MaterialOverride = mat,
                VisibilityRangeEnd = 700f,
            };
            parent.AddChild(ps);
            n++;
        }
        return n;
    }

    private void SaveHeightmapPreview(TerrainData grid, string path)
    {
        float range = Math.Max(grid.MaxH - grid.MinH, 1e-3f);
        var bytes = new byte[grid.RawW * grid.RawH];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)Math.Clamp((grid.Raw[i] - grid.MinH) / range * 255f, 0, 255);
        Image img = Image.CreateFromData(grid.RawW, grid.RawH, false, Image.Format.L8, bytes);
        img.Convert(Image.Format.Rgb8);
        img.SavePng(path);
        GD.Print($"[dbg] {path}");
    }

    /// <summary>Обрезает склеенное изображение тайлов точно по bbox ландшафта.</summary>
    private static Image CropToBbox(Image stitched, int sx0, int sy0, int tilePx,
        double west, double east, double north, double south, int zoom)
    {
        double lonSize = 360.0 / Math.Pow(2, zoom);
        double latSize = TileYToLat(sy0, zoom) - TileYToLat(sy0 + 1, zoom);
        double lonLeft = TileXToLon(sx0, zoom);
        double latTop = TileYToLat(sy0, zoom);

        int x0 = (int)Math.Floor((west - lonLeft) / lonSize * tilePx);
        int y0 = (int)Math.Floor((latTop - north) / latSize * tilePx);
        int x1 = (int)Math.Ceiling((east - lonLeft) / lonSize * tilePx);
        int y1 = (int)Math.Ceiling((latTop - south) / latSize * tilePx);

        x0 = Math.Clamp(x0, 0, stitched.GetWidth() - 1);
        y0 = Math.Clamp(y0, 0, stitched.GetHeight() - 1);
        x1 = Math.Clamp(x1, x0 + 1, stitched.GetWidth());
        y1 = Math.Clamp(y1, y0 + 1, stitched.GetHeight());

        return stitched.GetRegion(new Rect2I(x0, y0, x1 - x0, y1 - y0));
    }

    private string[] LoadTokens()
    {
        // Порядок поиска: GOR_TOKENS_FILE → secrets/ рядом с project.godot → ~/.gor/
        string projectPath = Path.Combine(ProjectSettings.GlobalizePath("res://"),
            "secrets", "mapbox_tokens.json");
        string homePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".gor", "mapbox_tokens.json");

        string path = SysEnv("GOR_TOKENS_FILE", "");
        if (path == "" && File.Exists(projectPath))
            path = projectPath;
        if (path == "" && File.Exists(homePath))
            path = homePath;

        if (path == "")
            throw new Exception(
                "Не найден файл токенов Mapbox. Как исправить:\n" +
                "  1) Создайте файл " + projectPath + " (папка secrets рядом с project.godot) со содержимым:\n" +
                "       { \"tokens\": [ \"pk.eyJ1...\" ] }\n" +
                "     Бесплатный токен: https://account.mapbox.com/access-tokens/\n" +
                "  2) Либо задайте путь через переменную окружения GOR_TOKENS_FILE\n" +
                "     (также искали: " + homePath + ")");
        if (!File.Exists(path))
            throw new Exception($"GOR_TOKENS_FILE указывает на несуществующий файл: {path}");

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var list = new List<string>();
        foreach (JsonElement el in doc.RootElement.GetProperty("tokens").EnumerateArray())
            list.Add(el.GetString());
        if (list.Count == 0)
            throw new Exception($"Файл токенов пуст: {path}");
        return list.ToArray();
    }

    private void PrintBanner()
    {
        GD.Print("=== godot_osm_render :: Этап 2: ландшафт + спутник + OSM-данные (здания/дороги) ===");
        GD.Print($"Engine: {Engine.GetVersionInfo()["string"]}");
        GD.Print($"Центр: {_centerLat}N {_centerLon}E | terrain z{_terrainZoom} r{_terrainRadius} | " +
                 $"спутник z{_satelliteZoom} | mesh {_meshResolution} | texture {_textureSize} | " +
                 $"hScale {_heightScale} | OSM: {(_noOsm ? "выкл" : _osmSrc)}");
    }

    private static int CountNotNull(byte[][] a)
    {
        int n = 0;
        foreach (var t in a) if (t != null) n++;
        return n;
    }

    // --- Web Mercator ---
    private static int LonToTileX(double lon, int z) =>
        (int)Math.Floor((lon + 180.0) / 360.0 * Math.Pow(2, z));

    private static int LatToTileY(double lat, int z)
    {
        double rad = lat * Math.PI / 180.0;
        double n = Math.Log(Math.Tan(rad) + 1.0 / Math.Cos(rad));
        return (int)Math.Floor((1.0 - n / Math.PI) / 2.0 * Math.Pow(2, z));
    }

    private static double TileXToLon(int x, int z) => x / Math.Pow(2, z) * 360.0 - 180.0;

    private static double TileYToLat(int y, int z)
    {
        double n = Math.PI * (1.0 - 2.0 * y / Math.Pow(2, z));
        return Math.Atan(Math.Sinh(n)) * 180.0 / Math.PI;
    }

    // --- Окружение ---
    private static string SysEnv(string name, string def) =>
        Environment.GetEnvironmentVariable(name) is string v && v.Length > 0 ? v : def;

    private static string EnvS(string name, string def) => SysEnv(name, def);

    private static double EnvD(string name, double def) =>
        double.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Any,
            CultureInfo.InvariantCulture, out double v) ? v : def;

    private static int EnvI(string name, int def) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out int v) ? v : def;

    /// <summary>Мир → (lat, lon) для внешних потребителей (GPX-трек v0.94):
    /// точный обратный Web Mercator через стример, фолбэк — линейная
    /// интерполяция по bbox-референсам (режим разработки).</summary>
    public (double lat, double lon) WorldToLatLon(Godot.Vector3 p)
    {
        if (_streamer != null)
            return RegionStreamPlanner.WorldToLatLon(
                p.X, p.Z, _streamer.OriginTx, _streamer.OriginTy,
                _streamer.Zoom, _streamer.TileMeters);
        double lon = _westRef + p.X / _extentRef * (_eastRef - _westRef);
        double lat = _northRef - p.Z / _extentRef * (_northRef - _southRef);
        return (lat, lon);
    }

    /// <summary>(lat, lon) → мир — обратная к WorldToLatLon (v0.96: реплей
    /// GPX-трека в текущем мире). Симметрична ей: стример — точный Web
    /// Mercator, фолбэк — линейная интерполяция по bbox-референсам.</summary>
    public Godot.Vector3 LatLonToWorld(double lat, double lon)
    {
        if (_streamer != null)
        {
            var (x, z) = RegionStreamPlanner.LatLonToWorld(
                lat, lon, _streamer.OriginTx, _streamer.OriginTy,
                _streamer.Zoom, _streamer.TileMeters);
            return new Godot.Vector3(x, 0f, z);
        }
        float xB = (float)((lon - _westRef) / (_eastRef - _westRef) * _extentRef);
        float zB = (float)((_northRef - lat) / (_northRef - _southRef) * _extentRef);
        return new Godot.Vector3(xB, 0f, zB);
    }
}
