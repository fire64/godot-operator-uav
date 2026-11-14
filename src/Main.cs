using Godot;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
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
    private readonly double _centerLat = EnvD("GOR_CENTER_LAT", 49.78);   // Алтай
    private readonly double _centerLon = EnvD("GOR_CENTER_LON", 86.65);
    private readonly int _terrainZoom = EnvI("GOR_TERRAIN_ZOOM", 13);
    private readonly int _terrainRadius = EnvI("GOR_TERRAIN_RADIUS", 1);  // 3x3 тайла
    private readonly int _satelliteZoom = EnvI("GOR_SATELLITE_ZOOM", 15);
    private readonly int _textureSize = EnvI("GOR_TEXTURE_SIZE", 2048);
    private readonly int _meshResolution = EnvI("GOR_MESH_RESOLUTION", 513);
    private readonly float _heightScale = (float)EnvD("GOR_HEIGHT_SCALE", 1.0);
    private readonly bool _mipmaps = EnvS("GOR_MIPMAPS", "1") == "1";
    private readonly bool _unshaded = EnvS("GOR_UNSHADED", "0") == "1";
    private readonly string _tonemap = EnvS("GOR_TONEMAP", "aces");
    private readonly string _cull = EnvS("GOR_CULL", "back");
    private readonly bool _noTex = EnvS("GOR_NOTEX", "0") == "1";
    private readonly bool _shadows = EnvS("GOR_SHADOWS", "1") == "1";

    // --- Этап 2: OSM-данные ---
    private readonly bool _noOsm = EnvS("GOR_NO_OSM", "0") == "1";
    private readonly string _osmSrc = EnvS("GOR_OSM_SRC", "auto");        // auto|overpass|osmapi
    private readonly string _overpassUrls = EnvS("GOR_OVERPASS_URL", ""); // инстансы через запятую
    private readonly int _osmTimeout = EnvI("GOR_OSM_TIMEOUT", 90);       // секунд на запрос
    private readonly bool _noLabels = EnvS("GOR_NO_LABELS", "0") == "1";  // этап 3: подписи

    // --- Режим работы ---
    /// <summary>Свободная камера (по умолчанию); автоматические прогоны: GOR_FLY=0.</summary>
    private readonly bool _fly = EnvS("GOR_FLY", "1") == "1";

    private const double EpsDeg = 1e-9;

    private Label _status;
    private Label _info;
    private Label _hint;          // подсказка по управлению (только режим полёта)
    private Camera3D _camera;

    // Живой HUD в режиме полёта: ссылка на данные, заполненные пайплайном.
    private TerrainData _gridRef;
    private float _extentRef;
    private double _westRef, _eastRef, _northRef, _southRef;
    private string _shotDirRef;

    public override async void _Ready()
    {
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

        BuildStaticScene();
        await WaitFrames(2);

        // --- Подготовка: токены, кэш, папка скриншотов ---
        string[] tokens = LoadTokens();
        string cacheDir = SysEnv("GOR_CACHE_DIR",
            Path.Combine(ProjectSettings.GlobalizePath("res://"), ".cache", "tiles"));
        string shotDir = SysEnv("GOR_SHOT_DIR", ProjectSettings.GlobalizePath("res://screenshots"));
        Directory.CreateDirectory(shotDir);

        var terrainFetcher = new TileFetcher(tokens, Path.Combine(cacheDir, "terrain"), "terrain");
        var satFetcher = new TileFetcher(tokens, Path.Combine(cacheDir, "satellite"), "satellite");
        terrainFetcher.Progress += OnProgress;
        satFetcher.Progress += OnProgress;

        // --- 1. Тайлы высот ---
        int cx = LonToTileX(_centerLon, _terrainZoom);
        int cy = LatToTileY(_centerLat, _terrainZoom);
        int tx0 = cx - _terrainRadius, tx1 = cx + _terrainRadius;
        int ty0 = cy - _terrainRadius, ty1 = cy + _terrainRadius;
        int colsT = tx1 - tx0 + 1, rowsT = ty1 - ty0 + 1;

        var terrainCoords = new List<(int z, int x, int y)>(colsT * rowsT);
        for (int y = ty0; y <= ty1; y++)
            for (int x = tx0; x <= tx1; x++)
                terrainCoords.Add((_terrainZoom, x, y));

        SetStatus($"Загрузка terrain-rgb: 0/{terrainCoords.Count}");
        long t0 = sw.ElapsedMilliseconds;
        byte[][] terrainTiles = await terrainFetcher.GetTilesAsync(TileFetcher.TerrainUrl, terrainCoords);
        GD.Print($"[1] terrain-тайлы {CountNotNull(terrainTiles)}/{terrainTiles.Length} " +
                 $"за {sw.ElapsedMilliseconds - t0} мс");
        if (CountNotNull(terrainTiles) == 0)
            throw new Exception("Ни один terrain-тайл не загружен — проверьте токены/сеть");

        // --- 2. Сетка высот ---
        t0 = sw.ElapsedMilliseconds;
        TerrainData grid = TerrainData.BuildGrid(
            terrainTiles, colsT, rowsT, _terrainZoom, _centerLat, _meshResolution, _heightScale);
        GD.Print($"[2] сетка {grid.W}x{grid.H}, шаг {grid.StepX:F1} м, " +
                 $"высоты {grid.MinH:F0}..{grid.MaxH:F0} м ({sw.ElapsedMilliseconds - t0} мс)");

        // --- 3. Гео-границы ландшафта ---
        double west = TileXToLon(tx0, _terrainZoom);
        double east = TileXToLon(tx1 + 1, _terrainZoom);
        double north = TileYToLat(ty0, _terrainZoom);
        double south = TileYToLat(ty1 + 1, _terrainZoom);
        GD.Print($"[3] bbox: N {north:F5}, S {south:F5}, W {west:F5}, E {east:F5}");

        // --- 4. Спутниковые тайлы на тот же bbox ---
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
        cropped.Resize(_textureSize, _textureSize, Image.Interpolation.Lanczos);
        if (_mipmaps)
            cropped.GenerateMipmaps();
        var texture = ImageTexture.CreateFromImage(cropped);
        GD.Print($"[5] текстура {_textureSize}x{_textureSize} готова");

        // --- 6. Меш и материал ---
        t0 = sw.ElapsedMilliseconds;
        ArrayMesh mesh = MeshBuilder.Build(grid);
        GD.Print($"[6] меш: {grid.W * grid.H} вершин, {(grid.W - 1) * (grid.H - 1) * 2} треугольников " +
                 $"({sw.ElapsedMilliseconds - t0} мс) [{EnvS("GOR_BUILDER", "arrays")}]");
        GD.Print($"[chk] {MeshBuilder.CheckArrays(grid)} surface_aabb={mesh.GetAabb().Size}");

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
            material.AlbedoTexture = texture;

        var terrainNode = new MeshInstance3D { Mesh = mesh, MaterialOverride = material };
        AddChild(terrainNode);
        GD.Print($"[dbg] surface_count={mesh.GetSurfaceCount()} aabb_pos={mesh.GetAabb().Position} " +
                 $"aabb_size={mesh.GetAabb().Size}");

        // --- 7. OSM-данные: Overpass (несколько инстансов) -> OSM API, дисковый кэш ---
        OsmData osm = null;
        if (!_noOsm)
        {
            t0 = sw.ElapsedMilliseconds;
            var osmBbox = new OsmBBox(south, west, north, east);
            string osmCacheDir = Path.Combine(cacheDir, "osm");
            string[] servers = _overpassUrls.Length > 0
                ? _overpassUrls.Split(',', StringSplitOptions.RemoveEmptyEntries)
                : new[]
                {
                    "https://overpass-api.de/api/interpreter",
                    "https://overpass.kumi.systems/api/interpreter",
                    "https://overpass.private.coffee/api/interpreter",
                    "https://overpass.osm.jp/api/interpreter",
                };
            osm = await OsmLoader.LoadAsync(osmBbox, osmCacheDir, _osmSrc, servers, _osmTimeout);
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
            frame = new OsmGeoFrame
            {
                West = west,
                North = north,
                Scale = Math.Cos(_centerLat * Math.PI / 180.0),
            };
            osmMeshes = OsmMeshBuilder.Build(osm, grid, frame);
            AddOsmNode(osmMeshes.Buildings, "osm_buildings");
            AddOsmNode(osmMeshes.Roads, "osm_roads");
            AddOsmNode(osmMeshes.Water, "osm_water");
            AddOsmNode(osmMeshes.Landuse, "osm_landuse");
            GD.Print($"[8] OSM-меши: {osmMeshes.Summary} " +
                     $"за {sw.ElapsedMilliseconds - t0} мс");
        }

        // --- 9. Подписи (Label3D): города/пики из узлов OSM (этап 3) ---
        int labelCount = 0;
        if (osm != null && !_noLabels)
        {
            t0 = sw.ElapsedMilliseconds;
            labelCount = BuildOsmLabels(osm, grid, frame);
            GD.Print($"[9] подписи: {labelCount} (place/peak) " +
                     $"за {sw.ElapsedMilliseconds - t0} мс");
        }

        // --- 7. Дебаг-превью: нужны только автоматическим прогонам ---
        if (!_fly)
        {
            SaveHeightmapPreview(grid, Path.Combine(shotDir, "debug_heightmap.png"));
            Image satSave = CropToBbox(stitched, sx0, sy0, tilePx, west, east, north, south, _satelliteZoom);
            satSave.Resize(_textureSize, _textureSize, Image.Interpolation.Lanczos);
            satSave.SavePng(Path.Combine(shotDir, "debug_satellite_stitched.png"));
        }

        float extent = grid.StepX * (grid.W - 1);
        var center = new Vector3(extent / 2f, 0, extent / 2f);
        center.Y = grid.SampleClamped(center.X, center.Z);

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

        _info.Text =
            $"godot_osm_render · Этап 3 · ландшафт terrain-rgb z{_terrainZoom} ({colsT}x{rowsT}) · спутник z{_satelliteZoom}\n" +
            $"Центр: {_centerLat:F4}N {_centerLon:F4}E · размер {extent / 1000f:F1} км · " +
            $"высоты {grid.MinH:F0}..{grid.MaxH:F0} м" +
            (osmMeshes != null
                ? $"\nOSM: зданий {osmMeshes.BuildingCount}, дорог {osmMeshes.RoadCount}, " +
                  $"воды {osmMeshes.WaterCount}, ландшафта {osmMeshes.LanduseCount}, " +
                  $"подписей {labelCount} · источник OSM: {(osm?.FromCache == true ? "кэш" : osm?.Source)}"
                : "");
        _info.Visible = true;
        SetStatus($"OSM: {osmMeshes?.BuildingCount ?? 0} зд., {osmMeshes?.RoadCount ?? 0} дор., " +
                  $"{osmMeshes?.WaterCount ?? 0} воды, {osmMeshes?.LanduseCount ?? 0} ландшафта, " +
                  $"{labelCount} подписей");

        var fly = (FreeFlyCamera)_camera;
        if (_fly)
        {
            // --- Режим свободной камеры: мир построен, автоскриншотов и выхода нет ---
            fly.ScreenshotRequested += OnManualShot;
            _shotDirRef = shotDir;

            Vector3 pos = center + new Vector3(-0.55f * extent, 0.42f * extent, 0.62f * extent);
            float ground = grid.SampleClamped(pos.X, pos.Z);
            if (pos.Y < ground + 250f)
                pos.Y = ground + 250f;
            _camera.Position = pos;
            _camera.LookAt(center, Vector3.Up);
            fly.SyncAngles();

            _hint.Text =
                "ЛКМ — обзор мышью · WASD — полёт · Space/C — вверх/вниз · Shift — ускорение · " +
                "колесо — скорость · P — скриншот · Esc — отпустить мышь (повторно — выход)";
            _hint.Visible = true;

            _gridRef = grid;
            _extentRef = extent;
            _westRef = west;
            _eastRef = east;
            _northRef = north;
            _southRef = south;

            SetStatus("Готово — режим свободной камеры");
            GD.Print($"[fly] свободная камера включена: pos={_camera.GlobalPosition} " +
                     $"fwd={-_camera.GlobalBasis.Z}");

            // Контрольный скриншот для автоматической проверки (GOR_FLY_SHOT_AFTER=N сек).
            int shotAfter = EnvI("GOR_FLY_SHOT_AFTER", 0);
            if (shotAfter > 0)
                _ = FlyShotAfter(shotAfter, Path.Combine(shotDir, "fly_check.png"));
        }
        else
        {
            var poses = new (string name, Vector3 offset, bool topDown)[]
            {
                ("stage1_pose1_overview", new Vector3(-0.55f * extent, 0.42f * extent, 0.62f * extent), false),
                ("stage1_pose2_oblique",  new Vector3(-0.35f * extent, 0.30f * extent, 0.55f * extent), false),
                ("stage1_pose3_topdown",  new Vector3(0f, 0.85f * extent, 0f), true),
                ("stage2_pose4_close",    new Vector3(-0.10f * extent, 0.09f * extent, 0.14f * extent), false),
            };

            foreach ((string name, Vector3 offset, bool topDown) in poses)
            {
                Vector3 pos = center + offset;
                // Не даём камере уйти под землю.
                float ground = grid.SampleClamped(pos.X, pos.Z);
                if (pos.Y < ground + 250f)
                    pos.Y = ground + 250f;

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
        var skyMat = new ProceduralSkyMaterial
        {
            SkyTopColor = new Color(0.30f, 0.52f, 0.83f),
            SkyHorizonColor = new Color(0.74f, 0.82f, 0.90f),
            GroundBottomColor = new Color(0.52f, 0.58f, 0.64f),
            GroundHorizonColor = new Color(0.70f, 0.77f, 0.84f),
        };

        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = new Sky { SkyMaterial = skyMat },
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            AmbientLightEnergy = 0.8f,
            TonemapMode = _tonemap == "aces"
                ? Godot.Environment.ToneMapper.Aces
                : Godot.Environment.ToneMapper.Linear,
            TonemapExposure = 1.0f,
        };
        AddChild(new WorldEnvironment { Environment = env });

        var sun = new DirectionalLight3D
        {
            RotationDegrees = new Vector3(-38, 52, 0),
            LightEnergy = 1.1f,
            LightColor = new Color(1.0f, 0.96f, 0.88f),
            ShadowEnabled = _shadows,
            DirectionalShadowMaxDistance = 8000,
        };
        AddChild(sun);

        _camera = new FreeFlyCamera { FlyEnabled = _fly, Fov = 70f, Near = 1f, Far = 60000f, Current = true };
        AddChild(_camera);

        var hud = new CanvasLayer();
        _status = MakeLabel(24, new Vector2(16, 12));
        _info = MakeLabel(17, new Vector2(16, 828));
        _info.Visible = false;
        _hint = MakeLabel(15, new Vector2(16, 56));
        _hint.Visible = false;
        hud.AddChild(_status);
        hud.AddChild(_info);
        hud.AddChild(_hint);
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

    /// <summary>Живой HUD полёта: скорость, высота над рельефом, гео-координаты камеры.</summary>
    public override void _Process(double delta)
    {
        if (!_fly || _gridRef == null || _camera == null)
            return;

        Vector3 p = _camera.GlobalPosition;
        double lon = _westRef + p.X / _extentRef * (_eastRef - _westRef);
        double lat = _northRef - p.Z / _extentRef * (_northRef - _southRef);
        float alt = p.Y - _gridRef.SampleClamped(p.X, p.Z);
        SetStatus($"скорость {((FreeFlyCamera)_camera).Speed:F0} м/с · " +
                  $"высота над рельефом {alt:F0} м · " +
                  $"{Math.Abs(lat):F3}°{(lat >= 0 ? "N" : "S")} " +
                  $"{Math.Abs(lon):F3}°{(lon >= 0 ? "E" : "W")}");
    }

    /// <summary>Этап 3: подписи Label3D для place=city/town/village и natural=peak.</summary>
    private int BuildOsmLabels(OsmData osm, TerrainData grid, OsmGeoFrame frame)
    {
        var cands = new List<(int Prio, string Text, double Lat, double Lon, float Px)>();
        foreach (OsmNode n in osm.Nodes)
        {
            if (n.Tags is not { Count: > 0 } t ||
                !t.TryGetValue("name", out string name) ||
                string.IsNullOrWhiteSpace(name))
                continue;
            if (t.TryGetValue("place", out string place))
            {
                if (place == "city") cands.Add((0, name, n.Lat, n.Lon, 0.70f));
                else if (place == "town") cands.Add((1, name, n.Lat, n.Lon, 0.55f));
                else if (place == "village") cands.Add((2, name, n.Lat, n.Lon, 0.42f));
            }
            else if (t.TryGetValue("natural", out string nat) && nat == "peak")
            {
                float ele = ParseEle(t.GetValueOrDefault("ele"));
                string text = ele > 0 ? $"{name} · {ele:F0} м" : name;
                cands.Add((3, text, n.Lat, n.Lon, 0.34f));
            }
        }

        cands.Sort((a, b) => a.Prio.CompareTo(b.Prio));
        if (cands.Count > 60) cands.RemoveRange(60, cands.Count - 60);

        var parent = new Node3D { Name = "osm_labels" };
        AddChild(parent);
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
        }
        return cands.Count;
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

        return fails;
    }

    /// <summary>Добавляет OSM-меш (здания/дороги/вода) с материалом вершинных цветов.</summary>
    private void AddOsmNode(ArrayMesh mesh, string name)
    {
        if (mesh == null) return;
        var node = new MeshInstance3D
        {
            Name = name,
            Mesh = mesh,
            MaterialOverride = new StandardMaterial3D
            {
                VertexColorUseAsAlbedo = true,
                Roughness = 1.0f,
                Metallic = 0.0f,
                ShadingMode = _unshaded
                    ? BaseMaterial3D.ShadingModeEnum.Unshaded
                    : BaseMaterial3D.ShadingModeEnum.PerPixel,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            },
        };
        AddChild(node);
        GD.Print($"[8] узел {name}: {mesh.GetSurfaceCount()} поверхность, " +
                 $"AABB {mesh.GetAabb().Size}");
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
}
