using Godot;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;

namespace GodotOsmRender;

/// <summary>Ключ тайла Web Mercator на рабочем зуме стриминга.</summary>
public readonly record struct TileKey(int X, int Y);

/// <summary>Запрос на загрузку тайла: координаты и флаг облегчённого режима (только рельеф+спутник).</summary>
public readonly record struct TileLoadRequest(TileKey Key, bool TerrainOnly);

/// <summary>
/// Чистая математика планировщика стриминга локаций (Ф12.1–12.4):
/// пересчёт мировых координат камеры в тайлы, определение соседних тайлов
/// на подгрузку (упреждение у границ в режиме полёта и пешехода + дальний горизонт),
/// отбор далёких тайлов на выгрузку (радиус + жёсткий LRU-лимит), точный обратный
/// Web Mercator и бесшовная стыковка кромок рельефа.
/// </summary>
public static class RegionStreamPlanner
{
    /// <summary>
    /// Переводит мировые координаты (worldX, worldZ) в индекс тайла (tx, ty)
    /// и нормализованные локальные координаты (u, v) ∈ [0, 1) внутри тайла.
    /// </summary>
    public static (int tx, int ty, float u, float v) WorldToTile(
        float worldX, float worldZ, int originTx, int originTy, float tileMeters)
    {
        float fx = worldX / tileMeters;
        float fz = worldZ / tileMeters;
        int dx = (int)MathF.Floor(fx);
        int dz = (int)MathF.Floor(fz);
        return (originTx + dx, originTy + dz, fx - dx, fz - dz);
    }

    /// <summary>Мировая позиция северо-западного угла тайла (tx, ty).</summary>
    public static Vector3 TileWorldOrigin(
        int tx, int ty, int originTx, int originTy, float tileMeters) =>
        new((tx - originTx) * tileMeters, 0f, (ty - originTy) * tileMeters);

    /// <summary>
    /// Точный обратный Web Mercator: мировые координаты камеры → (lat, lon),
    /// корректно работающий при перелёте через произвольное число тайлов.
    /// </summary>
    public static (double lat, double lon) WorldToLatLon(
        float worldX, float worldZ, int originTx, int originTy,
        int zoom, float tileMeters)
    {
        double n = Math.Pow(2.0, zoom);
        double fx = originTx + worldX / (double)tileMeters;
        double fy = originTy + worldZ / (double)tileMeters;
        double lon = fx / n * 360.0 - 180.0;
        double latRad = Math.Atan(Math.Sinh(Math.PI * (1.0 - 2.0 * fy / n)));
        double lat = latRad * 180.0 / Math.PI;
        return (lat, lon);
    }

    /// <summary>Точный прямой Web Mercator: (lat, lon) → мировые координаты
    /// (v0.96: реплей GPX-трека в текущем мире). Обратна WorldToLatLon.</summary>
    public static (float x, float z) LatLonToWorld(
        double lat, double lon, int originTx, int originTy,
        int zoom, float tileMeters)
    {
        double n = Math.Pow(2.0, zoom);
        double fx = (lon + 180.0) / 360.0 * n;
        double latRad = Math.Clamp(lat, -85.05112878, 85.05112878) * Math.PI / 180.0;
        // /2 — обязательна: ty = n·(1−ln(tan φ+sec φ)/π)/2 (Web Mercator);
        // без неё мир уезжает на ~100° широты (поймал самотест roundtrip'а)
        double fy = n * (1.0 - Math.Log(Math.Tan(latRad) + 1.0 / Math.Cos(latRad)) / Math.PI) / 2.0;
        return ((float)((fx - originTx) * tileMeters),
                (float)((fy - originTy) * tileMeters));
    }

    /// <summary>
    /// Возвращает упорядоченный по приоритету (ближайшие первыми) список тайлов,
    /// которые должны быть загружены с полным OSM для текущей позиции камеры.
    /// </summary>
    public static List<TileKey> ComputeDesiredTiles(
        float worldX, float worldZ, int originTx, int originTy,
        float tileMeters, float loadMargin, bool prefetchRing)
    {
        float margin = Math.Clamp(loadMargin, 0.05f, 0.49f);
        var (cx, cy, u, v) = WorldToTile(worldX, worldZ, originTx, originTy, tileMeters);
        var cur = new TileKey(cx, cy);
        var result = new List<TileKey>(9) { cur };

        var candidates = new List<(TileKey key, float distSq)>(8);
        void AddCand(int tx, int ty)
        {
            float midX = (tx - originTx + 0.5f) * tileMeters;
            float midZ = (ty - originTy + 0.5f) * tileMeters;
            float dx = worldX - midX;
            float dz = worldZ - midZ;
            candidates.Add((new TileKey(tx, ty), dx * dx + dz * dz));
        }

        if (prefetchRing)
        {
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if (dx != 0 || dy != 0)
                        AddCand(cx + dx, cy + dy);
        }
        else
        {
            bool nearW = u < margin;
            bool nearE = u > 1f - margin;
            bool nearN = v < margin;
            bool nearS = v > 1f - margin;

            if (nearW) AddCand(cx - 1, cy);
            if (nearE) AddCand(cx + 1, cy);
            if (nearN) AddCand(cx, cy - 1);
            if (nearS) AddCand(cx, cy + 1);
            if (nearW && nearN) AddCand(cx - 1, cy - 1);
            if (nearE && nearN) AddCand(cx + 1, cy - 1);
            if (nearW && nearS) AddCand(cx - 1, cy + 1);
            if (nearE && nearS) AddCand(cx + 1, cy + 1);
        }

        candidates.Sort((a, b) => a.distSq.CompareTo(b.distSq));
        foreach (var c in candidates)
            result.Add(c.key);
        return result;
    }

    /// <summary>
    /// Ф12.4: возвращает облегчённые (terrain-only) тайлы внешнего кольца горизонта
    /// (соседи 3×3, не вошедшие в список полных OSM-тайлов), отсортированные по близости.
    /// </summary>
    public static List<TileKey> ComputeHorizonTiles(
        float worldX, float worldZ, int originTx, int originTy,
        float tileMeters, IReadOnlySet<TileKey> fullTiles)
    {
        var (cx, cy, _, _) = WorldToTile(worldX, worldZ, originTx, originTy, tileMeters);
        var cands = new List<(TileKey key, float distSq)>(8);
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                var k = new TileKey(cx + dx, cy + dy);
                if (fullTiles != null && fullTiles.Contains(k)) continue;
                float midX = (k.X - originTx + 0.5f) * tileMeters;
                float midZ = (k.Y - originTy + 0.5f) * tileMeters;
                float ddx = worldX - midX, ddz = worldZ - midZ;
                cands.Add((k, ddx * ddx + ddz * ddz));
            }
        cands.Sort((a, b) => a.distSq.CompareTo(b.distSq));
        var res = new List<TileKey>(cands.Count);
        foreach (var c in cands) res.Add(c.key);
        return res;
    }

    /// <summary>
    /// Выбирает загруженные тайлы для выгрузки: сначала все за пределами
    /// квадрата Чебышёва <paramref name="keepRadius"/> вокруг <paramref name="curTile"/>,
    /// затем (если активных всё ещё больше <paramref name="maxTiles"/>) самые
    /// давно не использовавшиеся (LRU). Текущий тайл и <paramref name="pinned"/>
    /// никогда не выгружаются.
    /// </summary>
    public static List<TileKey> SelectTilesToUnload(
        IEnumerable<TileKey> loaded, TileKey curTile,
        int keepRadius, int maxTiles,
        IReadOnlyDictionary<TileKey, long> lastUsedTick,
        IReadOnlySet<TileKey> pinned = null)
    {
        var toUnload = new List<TileKey>();
        var kept = new List<(TileKey key, long tick, int cheb)>();

        foreach (TileKey k in loaded)
        {
            if (k == curTile || (pinned != null && pinned.Contains(k)))
                continue;
            int cheb = Math.Max(Math.Abs(k.X - curTile.X), Math.Abs(k.Y - curTile.Y));
            if (cheb > keepRadius)
            {
                toUnload.Add(k);
            }
            else
            {
                long tick = lastUsedTick != null && lastUsedTick.TryGetValue(k, out long t) ? t : 0;
                kept.Add((k, tick, cheb));
            }
        }

        int pinnedCount = 0;
        foreach (TileKey k in loaded)
            if (k == curTile || (pinned != null && pinned.Contains(k)))
                pinnedCount++;

        int excess = (pinnedCount + kept.Count) - Math.Max(1, maxTiles);
        if (excess > 0 && kept.Count > 0)
        {
            kept.Sort((a, b) =>
            {
                int c = a.tick.CompareTo(b.tick);
                return c != 0 ? c : b.cheb.CompareTo(a.cheb);
            });
            for (int i = 0; i < Math.Min(excess, kept.Count); i++)
                toUnload.Add(kept[i].key);
        }

        return toUnload;
    }

    /// <summary>
    /// Ф12.4: бесшовная стыковка кромок рельефа между новым тайлом <paramref name="target"/>
    /// и уже загруженным соседом <paramref name="neighbor"/> со смещением (dx, dz) ∈ {(±1,0), (0,±1)}.
    /// Копирует точную высоту общей границы соседа на кромку target и мягко сглаживает
    /// 1 внутреннюю строку/столбец (blend 0.5), полностью устраняя микрощели на стыках.
    /// </summary>
    public static bool StitchTerrainBorders(
        TerrainData target, TerrainData neighbor, int dx, int dz)
    {
        if (target?.Heights == null || neighbor?.Heights == null) return false;
        if (target.W != neighbor.W || target.H != neighbor.H || target.W < 3 || target.H < 3)
            return false;

        int w = target.W, h = target.H;
        if (dx == -1 && dz == 0) // neighbor на Западе: neighbor(W-1, y) → target(0, y)
        {
            for (int y = 0; y < h; y++)
            {
                float nh = neighbor.Heights[y * w + (w - 1)];
                target.Heights[y * w] = nh;
                target.Heights[y * w + 1] = 0.5f * (target.Heights[y * w + 1] + nh);
            }
        }
        else if (dx == 1 && dz == 0) // neighbor на Востоке: neighbor(0, y) → target(W-1, y)
        {
            for (int y = 0; y < h; y++)
            {
                float nh = neighbor.Heights[y * w];
                target.Heights[y * w + (w - 1)] = nh;
                target.Heights[y * w + (w - 2)] = 0.5f * (target.Heights[y * w + (w - 2)] + nh);
            }
        }
        else if (dx == 0 && dz == -1) // neighbor на Севере: neighbor(x, H-1) → target(x, 0)
        {
            for (int x = 0; x < w; x++)
            {
                float nh = neighbor.Heights[(h - 1) * w + x];
                target.Heights[x] = nh;
                target.Heights[w + x] = 0.5f * (target.Heights[w + x] + nh);
            }
        }
        else if (dx == 0 && dz == 1) // neighbor на Юге: neighbor(x, 0) → target(x, H-1)
        {
            for (int x = 0; x < w; x++)
            {
                float nh = neighbor.Heights[x];
                target.Heights[(h - 1) * w + x] = nh;
                target.Heights[(h - 2) * w + x] = 0.5f * (target.Heights[(h - 2) * w + x] + nh);
            }
        }
        else
            return false;

        float minH = float.MaxValue, maxH = float.MinValue;
        for (int i = 0; i < target.Heights.Length; i++)
        {
            float v = target.Heights[i];
            if (v < minH) minH = v;
            if (v > maxH) maxH = v;
        }
        target.MinH = minH;
        target.MaxH = maxH;
        return true;
    }
}

/// <summary>
/// Менеджер автоматической подгрузки локаций (Ф12.1–12.4):
/// отслеживает движение камеры в режиме полёта и пешехода, соблюдает жёсткий
/// лимит активных тайлов (GOR_STREAM_MAX_TILES с предвыгрузкой LRU до старта
/// новой загрузки), поддерживает пикер/подписи/свет на тайлах, стыковку кромок
/// рельефа и опциональное внешнее terrain-only кольцо горизонта.
/// </summary>
public sealed class RegionStreamer
{
    public sealed class LoadedTile
    {
        public TileKey Key;
        public Node3D Root;          // null только если стартовый регион мультитайловый в корне Main
        public TerrainData Grid;
        public OsmPicker Picker;     // Ф12.3: локальный пикер OSM-объектов тайла
        // v0.68: данные тайла для динамической травы (GrassLayer.FollowTick);
        // null у terrain-only и тайлов из дискового кеша сцены
        public OsmData Osm;
        public OsmGeoFrame? Frame;
        public float OffsetX;
        public float OffsetZ;
        public bool Pinned;
        public bool TerrainOnly;     // Ф12.4: облегчённый тайл горизонта (может быть апгрейднут до полного)
    }

    private readonly int _originTx;
    private readonly int _originTy;
    private readonly int _zoom;
    private readonly float _tileMeters;
    private readonly float _loadMargin;
    private readonly int _keepRadius;
    private readonly int _maxTiles;
    private readonly bool _prefetchRing;
    private readonly bool _horizonEnabled;
    private readonly Func<TileLoadRequest, Task<LoadedTile>> _loader;

    private readonly Dictionary<TileKey, LoadedTile> _loaded = new();
    private readonly Dictionary<TileKey, long> _lastUsed = new();
    private readonly Dictionary<TileKey, long> _retryAfterMs = new();
    private readonly HashSet<TileKey> _pinned = new();
    private readonly List<TileLoadRequest> _queue = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private long _tick;
    private TileKey? _inFlight;
    private Task _pumpTask;
    private Vector3 _lastEvalPos = new(float.NaN, float.NaN, float.NaN);
    private TileKey _lastCurTile = new(int.MinValue, int.MinValue);

    private const float ReevalDistSq = 25f * 25f;
    private const long FailureCooldownMs = 30_000;

    public int LoadedCount => _loaded.Count;
    public int PendingCount => _queue.Count + (_inFlight.HasValue ? 1 : 0);
    public TileKey? InFlightTile => _inFlight;
    public int TotalStreamedCount { get; private set; }
    public int TotalUnloadedCount { get; private set; }
    public int TotalStitchedEdges { get; private set; }
    public int OriginTx => _originTx;
    public int OriginTy => _originTy;
    public int Zoom => _zoom;
    public float TileMeters => _tileMeters;
    public int MaxTiles => _maxTiles;
    public IEnumerable<LoadedTile> LoadedTiles => _loaded.Values;

    public RegionStreamer(
        int originTx, int originTy, int zoom, float tileMeters,
        float loadMargin, int keepRadius, int maxTiles, bool prefetchRing,
        Func<TileLoadRequest, Task<LoadedTile>> loader,
        bool horizonEnabled = false)
    {
        _originTx = originTx;
        _originTy = originTy;
        _zoom = zoom;
        _tileMeters = tileMeters;
        _loadMargin = loadMargin;
        _keepRadius = Math.Max(1, keepRadius);
        _maxTiles = Math.Max(1, maxTiles);
        _prefetchRing = prefetchRing;
        _horizonEnabled = horizonEnabled;
        _loader = loader ?? throw new ArgumentNullException(nameof(loader));
    }

    /// <summary>
    /// Регистрирует стартовый регион. Если передан съёмный <paramref name="root"/>
    /// (одиночный тайл при radius=0), тайл не закреплён (Pinned=false) и выгрузится
    /// автоматически при дальнем перелёте.
    /// </summary>
    public void RegisterInitialRegion(int tx0, int tx1, int ty0, int ty1,
        TerrainData grid, Node3D root = null, OsmPicker picker = null)
    {
        _tick++;
        for (int ty = ty0; ty <= ty1; ty++)
            for (int tx = tx0; tx <= tx1; tx++)
            {
                var k = new TileKey(tx, ty);
                bool pin = root == null;
                _loaded[k] = new LoadedTile
                {
                    Key = k,
                    Root = root,
                    Grid = grid,
                    Picker = picker,
                    OffsetX = (tx0 - _originTx) * _tileMeters,
                    OffsetZ = (ty0 - _originTy) * _tileMeters,
                    Pinned = pin,
                    TerrainOnly = false,
                };
                _lastUsed[k] = _tick;
                if (pin) _pinned.Add(k);
            }
    }

    /// <summary>Ф12.4: стыкует кромки новой сетки высот со всеми уже загруженными 4-соседями.</summary>
    public int StitchAgainstLoadedNeighbors(TileKey key, TerrainData grid)
    {
        int stitched = 0;
        var dirs = new (int dx, int dz)[] { (-1, 0), (1, 0), (0, -1), (0, 1) };
        foreach (var (dx, dz) in dirs)
        {
            if (_loaded.TryGetValue(new TileKey(key.X + dx, key.Y + dz), out LoadedTile nb) &&
                nb.Grid != null &&
                RegionStreamPlanner.StitchTerrainBorders(grid, nb.Grid, dx, dz))
            {
                stitched++;
                TotalStitchedEdges++;
            }
        }
        return stitched;
    }

    /// <summary>
    /// Высота рельефа в произвольной мировой точке (worldX, worldZ) с учётом
    /// всех подгруженных тайлов — используется камерой пешехода и HUD.
    /// </summary>
    public float SampleGround(float worldX, float worldZ, TerrainData fallbackGrid)
    {
        var (tx, ty, _, _) = RegionStreamPlanner.WorldToTile(
            worldX, worldZ, _originTx, _originTy, _tileMeters);
        if (_loaded.TryGetValue(new TileKey(tx, ty), out LoadedTile tile) &&
            tile.Grid != null)
        {
            return tile.Grid.SampleClamped(worldX - tile.OffsetX, worldZ - tile.OffsetZ);
        }
        return fallbackGrid?.SampleClamped(worldX, worldZ) ?? 0f;
    }

    /// <summary>Проверяет позицию камеры, ставит в очередь новые тайлы и выгружает далёкие.</summary>
    public void UpdateCamera(Vector3 cameraPos, bool force = false)
    {
        var (tx, ty, _, _) = RegionStreamPlanner.WorldToTile(
            cameraPos.X, cameraPos.Z, _originTx, _originTy, _tileMeters);
        var curTile = new TileKey(tx, ty);

        if (!force && curTile == _lastCurTile && !float.IsNaN(_lastEvalPos.X))
        {
            float dx = cameraPos.X - _lastEvalPos.X;
            float dz = cameraPos.Z - _lastEvalPos.Z;
            if (dx * dx + dz * dz < ReevalDistSq)
                return;
        }
        _lastEvalPos = cameraPos;
        _lastCurTile = curTile;
        _tick++;

        var desiredFull = RegionStreamPlanner.ComputeDesiredTiles(
            cameraPos.X, cameraPos.Z, _originTx, _originTy,
            _tileMeters, _loadMargin, _prefetchRing);
        // Ф12.2: не ставим в очередь больше _maxTiles (ближайшие первыми — без thrashing на углах).
        if (desiredFull.Count > _maxTiles)
            desiredFull.RemoveRange(_maxTiles, desiredFull.Count - _maxTiles);

        long nowMs = _clock.ElapsedMilliseconds;
        var fullSet = new HashSet<TileKey>(desiredFull);
        foreach (TileKey k in desiredFull)
            _lastUsed[k] = _tick;

        // Обновляем очередь по текущему приоритету (сначала полные OSM-тайлы, затем горизонт).
        _queue.Clear();
        foreach (TileKey k in desiredFull)
        {
            bool alreadyFull = _loaded.TryGetValue(k, out LoadedTile lt) && !lt.TerrainOnly;
            if (alreadyFull || _inFlight == k) continue;
            if (_retryAfterMs.TryGetValue(k, out long until) && nowMs < until) continue;
            _queue.Add(new TileLoadRequest(k, TerrainOnly: false));
        }
        if (_horizonEnabled)
        {
            var horizon = RegionStreamPlanner.ComputeHorizonTiles(
                cameraPos.X, cameraPos.Z, _originTx, _originTy, _tileMeters, fullSet);
            foreach (TileKey k in horizon)
            {
                if (_loaded.ContainsKey(k) || _inFlight == k) continue;
                if (_retryAfterMs.TryGetValue(k, out long until) && nowMs < until) continue;
                _queue.Add(new TileLoadRequest(k, TerrainOnly: true));
            }
        }

        // Выгрузка далёких тайлов (вне keepRadius или сверх maxTiles).
        var toUnload = RegionStreamPlanner.SelectTilesToUnload(
            _loaded.Keys, curTile, _keepRadius, _maxTiles, _lastUsed, _pinned);
        foreach (TileKey k in toUnload)
        {
            if (fullSet.Contains(k)) continue;
            UnloadTile(k);
        }

        if (_queue.Count > 0 && (_pumpTask == null || _pumpTask.IsCompleted))
            _pumpTask = PumpQueueAsync();
    }

    /// <summary>Дождаться завершения всех поставленных в очередь загрузок (для автотестов).</summary>
    public async Task WaitIdleAsync()
    {
        while (_pumpTask != null && !_pumpTask.IsCompleted)
            await _pumpTask;
    }

    private void UnloadTile(TileKey k)
    {
        if (_loaded.Remove(k, out LoadedTile tile))
        {
            _lastUsed.Remove(k);
            tile.Root?.QueueFree();
            TotalUnloadedCount++;
            GD.Print($"[stream] выгружен тайл z{_zoom} ({k.X},{k.Y}); активно: {_loaded.Count}");
        }
    }

    /// <summary>
    /// Ф12.2: жёсткий гейт бюджета перед стартом загрузки — гарантирует, что число
    /// активных тайлов не превысит _maxTiles (выгружая самый старый LRU-тайл до загрузки).
    /// </summary>
    private bool EnsureCapacityFor(TileKey incoming)
    {
        // Апгрейд существующего terrain-only тайла не увеличивает число слотов.
        if (_loaded.ContainsKey(incoming)) return true;
        if (_loaded.Count < _maxTiles) return true;

        var victims = RegionStreamPlanner.SelectTilesToUnload(
            _loaded.Keys, _lastCurTile, _keepRadius, _maxTiles - 1, _lastUsed, _pinned);
        foreach (TileKey v in victims)
        {
            if (v == incoming) continue;
            UnloadTile(v);
            if (_loaded.Count < _maxTiles) return true;
        }
        return _loaded.Count < _maxTiles;
    }

    private async Task PumpQueueAsync()
    {
        while (_queue.Count > 0)
        {
            TileLoadRequest req = _queue[0];
            _queue.RemoveAt(0);
            TileKey next = req.Key;

            if (_loaded.TryGetValue(next, out LoadedTile existing) &&
                (!existing.TerrainOnly || req.TerrainOnly))
                continue;

            // Ф12.2: жёсткий гейт GOR_STREAM_MAX_TILES перед постановкой в загрузку.
            if (!EnsureCapacityFor(next))
            {
                GD.Print($"[stream] лимит MAX_TILES={_maxTiles} достигнут ({_loaded.Count} активно) — " +
                         $"пропуск тайла z{_zoom} ({next.X},{next.Y})");
                continue;
            }

            _inFlight = next;
            var sw = Stopwatch.StartNew();
            GD.Print($"[stream] старт подгрузки тайла z{_zoom} ({next.X},{next.Y})" +
                     $"{(req.TerrainOnly ? " [горизонт]" : "")} " +
                     $"(очередь: {_queue.Count}, активно: {_loaded.Count}/{_maxTiles})");
            try
            {
                LoadedTile tile = await _loader(req);
                if (tile != null)
                {
                    if (_loaded.TryGetValue(next, out LoadedTile prev))
                        prev.Root?.QueueFree(); // замена terrain-only на полный OSM
                    _loaded[next] = tile;
                    _lastUsed[next] = ++_tick;
                    _retryAfterMs.Remove(next);
                    TotalStreamedCount++;
                    GD.Print($"[stream] тайл z{_zoom} ({next.X},{next.Y}) готов за " +
                             $"{sw.ElapsedMilliseconds} мс (активно: {_loaded.Count}/{_maxTiles})");
                }
                else
                {
                    _retryAfterMs[next] = _clock.ElapsedMilliseconds + FailureCooldownMs;
                }
            }
            catch (Exception ex)
            {
                _retryAfterMs[next] = _clock.ElapsedMilliseconds + FailureCooldownMs;
                GD.PrintErr($"[stream] ошибка загрузки тайла z{_zoom} ({next.X},{next.Y}): " +
                            $"{ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _inFlight = null;
            }
        }
    }
}
