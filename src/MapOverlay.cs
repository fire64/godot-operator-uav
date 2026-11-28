using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

namespace GodotOsmRender;

// ---------------------------------------------------------------------------
// Ф16.2: интерактивная карта OSM — выбор центра и радиуса загрузки.
// Web-меркатор (пиксель ↔ lat/lon) — чистые функции, покрываются selftest.
// ---------------------------------------------------------------------------

public static class MapMath
{
    public const int TilePx = 256;

    /// <summary>Глобальные пиксели тайловой сетки зума z (0..2^z·256).</summary>
    public static (double Px, double Py) LatLonToPx(int z, double lat, double lon)
    {
        int n = 1 << z;
        double latR = lat * Math.PI / 180.0;
        double px = (lon + 180.0) / 360.0 * n * TilePx;
        double py = (1.0 - Math.Log(Math.Tan(Math.PI / 4.0 + latR / 2.0)) / Math.PI) / 2.0 * n * TilePx;
        return (px, py);
    }

    /// <summary>Обратное преобразование LatLonToPx.</summary>
    public static (double Lat, double Lon) PxToLatLon(int z, double px, double py)
    {
        int n = 1 << z;
        double lon = px / (n * TilePx) * 360.0 - 180.0;
        double q = Math.PI * (1.0 - 2.0 * py / (n * TilePx)); // меркатор Y, рад
        double lat = Math.Atan(Math.Sinh(q)) * 180.0 / Math.PI;
        return (lat, lon);
    }

    public static double TileWidthMeters(int z, double lat)
    {
        const double earth = 40075016.686;
        return earth * Math.Cos(lat * Math.PI / 180.0) / Math.Pow(2, z);
    }

    /// <summary>М/пиксель карты на зуме z (для круга радиуса выбора).</summary>
    public static double MetersPerPixel(int z, double lat)
        => TileWidthMeters(z, lat) / TilePx;

    /// <summary>
    /// Оценка объёма загрузки: тайлы z13, пересекающие круг радиуса radiusKm,
    /// и ожидаемые вершины (эмпирика Ейска: ~3.3M на тайл в лёгком режиме).
    /// </summary>
    public static (int Tiles, double VerticesM) Estimate(double radiusKm, double lat)
    {
        double t = TileWidthMeters(13, lat);
        int rT = Math.Max(0, (int)Math.Floor(radiusKm * 1000.0 / t + 0.5));
        int tiles = (2 * rT + 1) * (2 * rT + 1);
        return (tiles, tiles * 3.3);
    }

    public static int WrapX(int z, int x)
    {
        int n = 1 << z;
        return ((x % n) + n) % n;
    }

    public static int ClampY(int z, int y)
    {
        int n = 1 << z;
        return Math.Clamp(y, 0, n - 1);
    }
}

/// <summary>
/// Полноэкранный оверлей (клавиша M, GOR_FLY=1): слайд-карта из тайлов
/// стандартного слоя OSM (z4–z13, фолбэк — спутник Mapbox), пан/зум колесом,
/// клик — новый центр сцены, пресеты радиуса 1/3/8 км + слайдер, индикатор
/// объёма (тайлы/вершины по эмпирике), «Загрузить» → перезапуск сцены.
/// </summary>
public sealed partial class MapOverlay : Control
{
    public const string OsmUrl = "https://tile.openstreetmap.org/{z}/{x}/{y}.png";
    public const string SatUrl = TileFetcher.SatelliteUrl;
    private const int MinZoom = 4, MaxZoom = 13;

    private readonly string[] _tokens;
    private readonly string _cacheDir;
    private TileFetcher _fetcher;
    private string _baseUrl = OsmUrl;
    private bool _osmFailed;

    private int _zoom = 8;
    private double _cx, _cy;                       // глобальные px центра карты
    private (double Lat, double Lon) _pick;        // выбранный центр сцены
    private double _radiusKm = 3.0;
    private readonly double _sceneLat, _sceneLon;  // текущий центр (зелёная точка)

    private readonly Dictionary<(int z, int x, int y), ImageTexture> _tex = new();
    private readonly HashSet<(int z, int x, int y)> _queued = new();
    private readonly List<(int z, int x, int y)> _want = new();
    private List<(int z, int x, int y)> _batch;
    private int _batchZoom;
    private Task<byte[][]> _batchTask;
    private string _status = "";

    private Label _statusLabel, _infoLabel, _sliderLabel;
    private HSlider _slider;

    /// <summary>(lat, lon, радиусКм) — «Загрузить»; true → перезапуск сцены.</summary>
    public Func<double, double, double, bool> OnLoad;

    public MapOverlay(string cacheDir, string[] tokens,
        double sceneLat, double sceneLon, double sceneRadiusKm)
    {
        _cacheDir = cacheDir;
        _tokens = tokens;
        _sceneLat = sceneLat;
        _sceneLon = sceneLon;
        _pick = (sceneLat, sceneLon);
        _radiusKm = sceneRadiusKm;
        _fetcher = new TileFetcher(tokens, Path.Combine(cacheDir, "map"), "map");

        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        ProcessMode = ProcessModeEnum.Always;
        BuildUi();
        SetCenter(sceneLat, sceneLon);
    }

    private void BuildUi()
    {
        _statusLabel = new Label
        {
            Position = new Vector2(12, 8),
            Text = "карта…"
        };
        AddChild(_statusLabel);

        var help = new Label
        {
            Position = new Vector2(12, 30),
            Text = "Ф16.2: клик — новый центр сцены · тянуть — панорама · колесо — зум (z4–z13)"
        };
        AddChild(help);

        _infoLabel = new Label { Position = new Vector2(12, 52) };
        AddChild(_infoLabel);

        var bar = new PanelContainer
        {
            AnchorTop = 1f, AnchorBottom = 1f, AnchorLeft = 0f, AnchorRight = 1f,
            OffsetTop = -64, OffsetBottom = -8, OffsetLeft = 8, OffsetRight = -8
        };
        AddChild(bar);
        var h = new HBoxContainer { };
        h.AddThemeConstantOverride("separation", 10);
        bar.AddChild(h);

        foreach (double km in new[] { 1.0, 3.0, 8.0 })
        {
            var b = new Button { Text = km.ToString("0") + " км" };
            double v = km;
            b.Pressed += () => { _slider.SetValueNoSignal(v); RadiusChanged(v); };
            h.AddChild(b);
        }

        _slider = new HSlider
        {
            MinValue = 0.5, MaxValue = 12.0, Step = 0.5, Value = _radiusKm,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            CustomMinimumSize = new Vector2(220, 20)
        };
        _slider.ValueChanged += RadiusChanged;
        h.AddChild(_slider);

        _sliderLabel = new Label { Text = RadiusText() };
        h.AddChild(_sliderLabel);

        var load = new Button { Text = "Загрузить" };
        load.Pressed += () => OnLoad?.Invoke(_pick.Lat, _pick.Lon, _radiusKm);
        h.AddChild(load);
    }

    private string RadiusText() => $"радиус {_radiusKm:F1} км";

    private void RadiusChanged(double v)
    {
        _radiusKm = v;
        _sliderLabel.Text = RadiusText();
        UpdateLabels();
        QueueRedraw();
    }

    private void SetCenter(double lat, double lon)
    {
        (_cx, _cy) = MapMath.LatLonToPx(_zoom, lat, lon);
        QueueRedraw();
    }

    /// <summary>Программный фокус карты (GOR_MAP_SHOT).</summary>
    public void FocusOn(double lat, double lon, int zoom)
    {
        _zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        SetCenter(lat, lon);
        UpdateLabels();
        QueueRedraw();
    }

    public override void _Process(double delta)
    {
        bool changed = false;
        // фоновая загрузка тайлов: пачка готова → декод на главном потоке
        if (_batchTask != null && _batchTask.IsCompleted)
        {
            var res = _batchTask.Result;
            var batch = _batch;
            int zoom = _batchZoom;
            _batchTask = null;
            _batch = null;
            int ok = 0;
            for (int i = 0; i < batch.Count && i < res.Length; i++)
            {
                var key = batch[i];
                var (tz, tx, ty) = key;
                var img = res[i] != null ? ImageLoader.LoadFromBytes(res[i]) : null;
                if (img != null)
                {
                    _tex[key] = ImageTexture.CreateFromImage(img);
                    ok++;
                }
                else
                {
                    // Битый/пустой ответ не должен застревать в _queued и дисковом кэше
                    _fetcher.InvalidateCache(tz, tx, ty);
                    _queued.Remove(key);
                }
            }
            if (ok * 2 < batch.Count && !_osmFailed && _baseUrl == OsmUrl)
            {
                // фолбэк: стандартный слой недоступен → спутник Mapbox
                _osmFailed = true;
                _baseUrl = SatUrl;
                _fetcher = new TileFetcher(_tokens, Path.Combine(_cacheDir, "map_sat"), "map_sat");
                foreach (var k in batch)
                    if (!_tex.ContainsKey(k)) _queued.Remove(k);
            }
            _status = $"тайлов в кэше {ok}/{batch.Count}" +
                (_osmFailed ? " · OSM недоступен → спутник Mapbox" : "");
            changed = true;
        }
        if (_batchTask == null && _want.Count > 0)
        {
            var coords = new List<(int, int, int)>(Math.Min(_want.Count, 24));
            while (coords.Count < 24 && _want.Count > 0)
            {
                var k = _want[0];
                _want.RemoveAt(0);
                if (!_tex.ContainsKey(k) && _queued.Add(k))
                    coords.Add(k);
            }
            if (coords.Count > 0)
            {
                _batch = coords;
                _batchZoom = _zoom;
                _batchTask = _fetcher.GetTilesAsync(_baseUrl, coords, 6);
            }
        }
        if (changed) QueueRedraw();
    }

    public override void _Draw()
    {
        var s = GetViewportRect().Size;
        var topleft = new Vector2((float)(_cx - s.X / 2), (float)(_cy - s.Y / 2));
        int t0x = (int)Math.Floor(topleft.X / MapMath.TilePx);
        int t0y = (int)Math.Floor(topleft.Y / MapMath.TilePx);
        int t1x = (int)Math.Floor((topleft.X + s.X) / MapMath.TilePx);
        int t1y = (int)Math.Floor((topleft.Y + s.Y) / MapMath.TilePx);
        lock (_want)
        {
            for (int ty = t0y; ty <= t1y; ty++)
            {
                for (int tx = t0x; tx <= t1x; tx++)
                {
                    var key = (_zoom, MapMath.WrapX(_zoom, tx), MapMath.ClampY(_zoom, ty));
                    var pos = new Vector2(tx * MapMath.TilePx - topleft.X, ty * MapMath.TilePx - topleft.Y);
                    if (_tex.TryGetValue(key, out var tex))
                    {
                        DrawTextureRect(tex, new Rect2(pos, new Vector2(MapMath.TilePx, MapMath.TilePx)),
                            false, new Color(1, 1, 1, 0.92f));
                    }
                    else
                    {
                        DrawRect(new Rect2(pos, new Vector2(MapMath.TilePx - 1, MapMath.TilePx - 1)),
                            new Color(0.13f, 0.15f, 0.19f, 0.9f), true);
                        if (!_queued.Contains(key))
                            _want.Add(key);
                    }
                }
            }
        }
        _statusLabel.Text = $"z{_zoom} · {_status}";

        // текущий центр сцены — зелёная точка
        var (sx, sy) = MapMath.LatLonToPx(_zoom, _sceneLat, _sceneLon);
        var sc = new Vector2((float)(sx - topleft.X), (float)(sy - topleft.Y));
        DrawCircle(sc, 5f, new Color(0.2f, 0.9f, 0.3f, 0.9f));

        // выбранный центр + круг радиуса
        var (px, py) = MapMath.LatLonToPx(_zoom, _pick.Lat, _pick.Lon);
        var c = new Vector2((float)(px - topleft.X), (float)(py - topleft.Y));
        double rPx = _radiusKm * 1000.0 / MapMath.MetersPerPixel(_zoom, _pick.Lat);
        DrawArc(c, (float)rPx, 0, MathF.Tau, 72,
            new Color(0.25f, 0.85f, 1f, 0.95f), 2.5f, false);
        DrawCircle(c, 4f, new Color(0.25f, 0.85f, 1f));
        DrawLine(c + new Vector2(-14, 0), c + new Vector2(14, 0),
            new Color(0.25f, 0.85f, 1f, 0.8f), 1.5f, false);
        DrawLine(c + new Vector2(0, -14), c + new Vector2(0, 14),
            new Color(0.25f, 0.85f, 1f, 0.8f), 1.5f, false);
    }

    public override void _GuiInput(InputEvent e)
    {
        switch (e)
        {
            case InputEventMouseButton mb when mb.Pressed && mb.ButtonIndex == MouseButton.WheelUp:
                ZoomAt(mb.Position, 1);
                AcceptEvent();
            break;
            case InputEventMouseButton mb2 when mb2.Pressed && mb2.ButtonIndex == MouseButton.WheelDown:
                ZoomAt(mb2.Position, -1);
                AcceptEvent();
            break;
            case InputEventMouseButton mb3 when mb3.Pressed && mb3.ButtonIndex == MouseButton.Left:
                _dragging = true;
                _dragDist = 0;
                AcceptEvent();
            break;
            case InputEventMouseButton mb4 when !mb4.Pressed && mb4.ButtonIndex == MouseButton.Left:
                if (_dragging && _dragDist < 5f)
                    PickAt(mb4.Position);
                _dragging = false;
                AcceptEvent();
            break;
            case InputEventMouseMotion mm when _dragging:
                _dragDist += Math.Abs(mm.Relative.X) + Math.Abs(mm.Relative.Y);
                _cx -= mm.Relative.X;
                _cy -= mm.Relative.Y;
                QueueRedraw();
                AcceptEvent();
            break;
        }
    }

    private bool _dragging;
    private float _dragDist;

    private void ZoomAt(Vector2 at, int dir)
    {
        int nz = Math.Clamp(_zoom + dir, MinZoom, MaxZoom);
        if (nz == _zoom) return;
        double f = Math.Pow(2, nz - _zoom);
        var s = GetViewportRect().Size;
        // глобальные px точки под курсором до/после
        double gx = _cx - s.X / 2 + at.X, gy = _cy - s.Y / 2 + at.Y;
        double gx1 = gx * f, gy1 = gy * f;
        _cx = gx1 + s.X / 2 - at.X;
        _cy = gy1 + s.Y / 2 - at.Y;
        _zoom = nz;
        QueueRedraw();
    }

    private void PickAt(Vector2 at)
    {
        var s = GetViewportRect().Size;
        double gx = _cx - s.X / 2 + at.X, gy = _cy - s.Y / 2 + at.Y;
        _pick = MapMath.PxToLatLon(_zoom, gx, gy);
        UpdateLabels();
        QueueRedraw();
    }

    private void UpdateLabels()
    {
        var (tiles, vertsM) = MapMath.Estimate(_radiusKm, _pick.Lat);
        string warn = vertsM > 70
            ? "\n⚠⚠ Оценка > 70M вершин — не поместится в 4 ГБ: грузите 1–3 км, дальнюю зону покроет стриминг"
            : vertsM > 30
                ? "\n⚠ Оценка > 30M вершин — рекомендуем радиус ≤ 1 км + стриминг"
                : "";
        _infoLabel.Text = $"Центр: {_pick.Lat:F4}, {_pick.Lon:F4} · {RadiusText()}" +
            $"\nтайлов z13: {tiles} · ~{vertsM:F1}M вершин (эмпирика Ейска){warn}";
    }

    /// <summary>Выставить env центра/радиуса для перезапуска сцены (Ф16.2).
    /// Важно: System.Environment (не OS.SetEnvironment) — новый инстанс Main
    /// читает env через System.Environment.GetEnvironmentVariable.</summary>
    public static void ApplyEnv(double lat, double lon, double radiusKm)
    {
        var c = CultureInfo.InvariantCulture;
        System.Environment.SetEnvironmentVariable("GOR_CENTER_LAT", lat.ToString("F6", c));
        System.Environment.SetEnvironmentVariable("GOR_CENTER_LON", lon.ToString("F6", c));
        double t = MapMath.TileWidthMeters(13, lat);
        int rT = Math.Clamp((int)Math.Floor(radiusKm * 1000.0 / t + 0.5), 0, 2);
        System.Environment.SetEnvironmentVariable("GOR_TERRAIN_RADIUS", rT.ToString(c));
    }
}
