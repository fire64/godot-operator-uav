using Godot;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;

namespace GodotOsmRender;

/// <summary>Ключ тайла Web Mercator на рабочем зуме стриминга.</summary>
public readonly record struct TileKey(int X, int Y);

/// <summary>
/// Чистая математика планировщика стриминга локаций (Ф12.1):
/// пересчёт мировых координат камеры в тайлы, определение соседних тайлов
/// на подгрузку (упреждение у границ в режиме полёта и пешехода),
/// отбор далёких тайлов на выгрузку (радиус + LRU) и точный обратный
/// Web Mercator для HUD. Вынесена отдельно для 100% покрытия selftest.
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

    /// <summary>
    /// Возвращает упорядоченный по приоритету (ближайшие первыми) список тайлов,
    /// которые должны быть загружены для текущей позиции камеры.
    /// При <paramref name="prefetchRing"/>=false подгружаются только тайлы,
    /// к границе которых камера приблизилась ближе <paramref name="loadMargin"/>
    /// (доля ширины тайла, например 0.35), включая диагональный при приближении к углу.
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

        // Остаток: curTile + pinned-в-loaded + kept.Count
        int pinnedCount = 0;
        foreach (TileKey k in loaded)
            if (k == curTile || (pinned != null && pinned.Contains(k)))
                pinnedCount++;

        int excess = (pinnedCount + kept.Count) - Math.Max(1, maxTiles);
        if (excess > 0 && kept.Count > 0)
        {
            // Выгружаем сначала самые старые по LRU, при равенстве — самые далёкие.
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
}

/// <summary>
/// Менеджер автоматической подгрузки локаций (Ф12.1):
/// отслеживает движение камеры в режиме полёта и пешехода, ставит в очередь
/// соседние тайлы Web Mercator, асинхронно загружает их (terrain + satellite + OSM)
/// без блокировки кадра и выгружает далёкие тайлы для удержания RAM в бюджете.
/// </summary>
public sealed class RegionStreamer
{
    public sealed class LoadedTile
    {
        public TileKey Key;
        public Node3D Root;          // null для стартового региона (не выгружается поодиночке)
        public TerrainData Grid;
        public float OffsetX;
        public float OffsetZ;
        public bool Pinned;          // true для стартового региона (если не разбит на тайлы)
    }

    private readonly int _originTx;
    private readonly int _originTy;
    private readonly int _zoom;
    private readonly float _tileMeters;
    private readonly float _loadMargin;
    private readonly int _keepRadius;
    private readonly int _maxTiles;
    private readonly bool _prefetchRing;
    private readonly Func<TileKey, Task<LoadedTile>> _loader;

    private readonly Dictionary<TileKey, LoadedTile> _loaded = new();
    private readonly Dictionary<TileKey, long> _lastUsed = new();
    private readonly Dictionary<TileKey, long> _retryAfterMs = new();
    private readonly HashSet<TileKey> _pinned = new();
    private readonly List<TileKey> _queue = new();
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
    public int OriginTx => _originTx;
    public int OriginTy => _originTy;
    public int Zoom => _zoom;
    public float TileMeters => _tileMeters;

    public RegionStreamer(
        int originTx, int originTy, int zoom, float tileMeters,
        float loadMargin, int keepRadius, int maxTiles, bool prefetchRing,
        Func<TileKey, Task<LoadedTile>> loader)
    {
        _originTx = originTx;
        _originTy = originTy;
        _zoom = zoom;
        _tileMeters = tileMeters;
        _loadMargin = loadMargin;
        _keepRadius = Math.Max(1, keepRadius);
        _maxTiles = Math.Max(2, maxTiles);
        _prefetchRing = prefetchRing;
        _loader = loader ?? throw new ArgumentNullException(nameof(loader));
    }

    /// <summary>
    /// Регистрирует стартовый регион (1 тайл при radius=0 или сетку тайлов при radius>0),
    /// чтобы стример не скачивал его повторно и мог сэмплить его рельеф.
    /// </summary>
    public void RegisterInitialRegion(int tx0, int tx1, int ty0, int ty1,
        TerrainData grid, Node3D root = null)
    {
        _tick++;
        for (int ty = ty0; ty <= ty1; ty++)
            for (int tx = tx0; tx <= tx1; tx++)
            {
                var k = new TileKey(tx, ty);
                bool pin = root == null; // если стартовый регион в корне Main — не удаляем
                _loaded[k] = new LoadedTile
                {
                    Key = k,
                    Root = root,
                    Grid = grid,
                    OffsetX = (tx0 - _originTx) * _tileMeters,
                    OffsetZ = (ty0 - _originTy) * _tileMeters,
                    Pinned = pin,
                };
                _lastUsed[k] = _tick;
                if (pin) _pinned.Add(k);
            }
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

        var desired = RegionStreamPlanner.ComputeDesiredTiles(
            cameraPos.X, cameraPos.Z, _originTx, _originTy,
            _tileMeters, _loadMargin, _prefetchRing);

        long nowMs = _clock.ElapsedMilliseconds;
        var desiredSet = new HashSet<TileKey>(desired);
        foreach (TileKey k in desired)
            _lastUsed[k] = _tick;

        // Обновляем очередь по текущему приоритету (сброс старых неактуальных заявок).
        _queue.Clear();
        foreach (TileKey k in desired)
        {
            if (_loaded.ContainsKey(k) || _inFlight == k) continue;
            if (_retryAfterMs.TryGetValue(k, out long until) && nowMs < until) continue;
            _queue.Add(k);
        }

        // Выгрузка далёких тайлов (вне keepRadius или сверх maxTiles).
        var toUnload = RegionStreamPlanner.SelectTilesToUnload(
            _loaded.Keys, curTile, _keepRadius, _maxTiles, _lastUsed, _pinned);
        foreach (TileKey k in toUnload)
        {
            if (desiredSet.Contains(k)) continue;
            if (_loaded.Remove(k, out LoadedTile tile))
            {
                _lastUsed.Remove(k);
                tile.Root?.QueueFree();
                TotalUnloadedCount++;
                GD.Print($"[stream] выгружен тайл z{_zoom} ({k.X},{k.Y}); активно: {_loaded.Count}");
            }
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

    private async Task PumpQueueAsync()
    {
        while (_queue.Count > 0)
        {
            TileKey next = _queue[0];
            _queue.RemoveAt(0);
            if (_loaded.ContainsKey(next)) continue;

            _inFlight = next;
            var sw = Stopwatch.StartNew();
            GD.Print($"[stream] старт подгрузки тайла z{_zoom} ({next.X},{next.Y}) " +
                     $"(очередь: {_queue.Count}, активно: {_loaded.Count})");
            try
            {
                LoadedTile tile = await _loader(next);
                if (tile != null)
                {
                    _loaded[next] = tile;
                    _lastUsed[next] = ++_tick;
                    _retryAfterMs.Remove(next);
                    TotalStreamedCount++;
                    GD.Print($"[stream] тайл z{_zoom} ({next.X},{next.Y}) готов за " +
                             $"{sw.ElapsedMilliseconds} мс (активно: {_loaded.Count})");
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
