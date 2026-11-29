using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace GodotOsmRender;

/// <summary>
/// Круглая мини-карта в правом верхнем углу HUD (режим полёта):
/// показывает тайлы OSM вокруг камеры, маркер направления взгляда и отметку севера.
/// </summary>
public sealed partial class MiniMap : Control
{
    private const int Zoom = 15;
    private const float SizePx = 160f;
    private const float Radius = SizePx * 0.5f;

    private readonly TileFetcher _fetcher;
    private readonly string _cacheDir;
    private readonly Dictionary<(int x, int y), ImageTexture> _tex = new();
    private readonly HashSet<(int x, int y)> _queued = new();
    private readonly List<(int x, int y)> _want = new();
    private List<(int x, int y)> _batch;
    private Task<byte[][]> _batchTask;

    private double _lat, _lon;
    private float _yawRad;

    private const string CircleMaskShader = @"
shader_type canvas_item;
void fragment() {
    vec2 p = UV * 2.0 - 1.0;
    float r = length(p);
    if (r > 1.0) discard;
    COLOR = texture(TEXTURE, UV) * COLOR;
}
";

    private readonly Control _mapCanvas;

    public MiniMap(string cacheDir, string[] tokens)
    {
        _cacheDir = cacheDir;
        _fetcher = new TileFetcher(tokens, Path.Combine(cacheDir, "map"), "minimap");

        Name = "minimap";
        AnchorLeft = 1f; AnchorRight = 1f;
        AnchorTop = 0f; AnchorBottom = 0f;
        OffsetLeft = -(SizePx + 16f);
        OffsetRight = -16f;
        OffsetTop = 12f;
        OffsetBottom = 12f + SizePx;
        MouseFilter = MouseFilterEnum.Ignore;

        var vpContainer = new SubViewportContainer
        {
            Position = Vector2.Zero,
            Size = new Vector2(SizePx, SizePx),
            Stretch = true,
            MouseFilter = MouseFilterEnum.Ignore,
            Material = new ShaderMaterial { Shader = new Shader { Code = CircleMaskShader } },
        };
        AddChild(vpContainer);

        var svp = new SubViewport
        {
            Size = new Vector2I((int)SizePx, (int)SizePx),
            TransparentBg = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
        };
        vpContainer.AddChild(svp);

        _mapCanvas = new MiniMapCanvas(this)
        {
            Size = new Vector2(SizePx, SizePx),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        svp.AddChild(_mapCanvas);
    }

    public void UpdatePose(double lat, double lon, Vector3 forward)
    {
        _lat = lat;
        _lon = lon;
        _yawRad = MathF.Atan2(forward.X, -forward.Z);
        _mapCanvas.QueueRedraw();
        QueueRedraw();
    }

    public override void _Process(double delta)
    {
        if (!Visible) return;
        if (_batchTask != null && _batchTask.IsCompleted)
        {
            var res = _batchTask.Result;
            var batch = _batch;
            _batchTask = null;
            _batch = null;
            for (int i = 0; i < batch.Count && i < res.Length; i++)
            {
                var (tx, ty) = batch[i];
                var img = res[i] != null ? ImageLoader.LoadFromBytes(res[i]) : null;
                if (img != null)
                    _tex[(tx, ty)] = ImageTexture.CreateFromImage(img);
                else
                {
                    _fetcher.InvalidateCache(Zoom, tx, ty);
                    _queued.Remove((tx, ty));
                }
            }
            _mapCanvas.QueueRedraw();
        }
        if (_batchTask == null && _want.Count > 0)
        {
            var coords = new List<(int, int, int)>(Math.Min(_want.Count, 9));
            var batch = new List<(int, int)>(Math.Min(_want.Count, 9));
            while (batch.Count < 9 && _want.Count > 0)
            {
                var k = _want[0];
                _want.RemoveAt(0);
                if (!_tex.ContainsKey(k) && _queued.Add(k))
                {
                    batch.Add(k);
                    coords.Add((Zoom, k.x, k.y));
                }
            }
            if (coords.Count > 0)
            {
                _batch = batch;
                _batchTask = _fetcher.GetTilesAsync(MapOverlay.OsmUrl, coords, 4);
            }
        }
    }

    public override void _Draw()
    {
        var center = new Vector2(Radius, Radius);
        // Внешняя рамка круглого радара
        DrawArc(center, Radius - 1.5f, 0, MathF.Tau, 64,
            new Color(0.65f, 0.80f, 0.95f, 0.85f), 2.2f, true);
        // Буква N на северном краю
        DrawString(ThemeDB.FallbackFont, center + new Vector2(-5f, -Radius + 15f), "N",
            HorizontalAlignment.Left, -1, 13, new Color(1.0f, 0.42f, 0.36f, 0.95f));
    }

    private sealed partial class MiniMapCanvas : Control
    {
        private readonly MiniMap _owner;
        public MiniMapCanvas(MiniMap owner) { _owner = owner; }

        public override void _Draw()
        {
            var center = new Vector2(Radius, Radius);
            DrawRect(new Rect2(0, 0, SizePx, SizePx), new Color(0.08f, 0.11f, 0.16f, 0.90f), true);

            var (cx, cy) = MapMath.LatLonToPx(Zoom, _owner._lat, _owner._lon);
            double tlx = cx - Radius, tly = cy - Radius;
            int t0x = (int)Math.Floor(tlx / MapMath.TilePx);
            int t0y = (int)Math.Floor(tly / MapMath.TilePx);
            int t1x = (int)Math.Floor((tlx + SizePx) / MapMath.TilePx);
            int t1y = (int)Math.Floor((tly + SizePx) / MapMath.TilePx);

            for (int ty = t0y; ty <= t1y; ty++)
            {
                for (int tx = t0x; tx <= t1x; tx++)
                {
                    int wx = MapMath.WrapX(Zoom, tx);
                    int wy = MapMath.ClampY(Zoom, ty);
                    var pos = new Vector2((float)(tx * MapMath.TilePx - tlx), (float)(ty * MapMath.TilePx - tly));
                    if (_owner._tex.TryGetValue((wx, wy), out var tex))
                    {
                        DrawTextureRect(tex, new Rect2(pos, new Vector2(MapMath.TilePx, MapMath.TilePx)),
                            false, new Color(0.95f, 0.97f, 1.0f, 0.95f));
                    }
                    else if (!_owner._queued.Contains((wx, wy)))
                    {
                        _owner._want.Add((wx, wy));
                    }
                }
            }

            // Кольцо масштаба и стрелка камеры в центре
            DrawArc(center, Radius * 0.5f, 0, MathF.Tau, 40,
                new Color(1f, 1f, 1f, 0.16f), 1.0f, true);

            float a = _owner._yawRad;
            Vector2 fwd = new Vector2(MathF.Sin(a), -MathF.Cos(a));
            Vector2 right = new Vector2(-fwd.Y, fwd.X);
            var tri = new[]
            {
                center + fwd * 9f,
                center - fwd * 5f + right * 6f,
                center - fwd * 5f - right * 6f,
            };
            DrawColoredPolygon(tri, new Color(0.25f, 0.88f, 1.0f, 0.98f));
        }
    }
}
