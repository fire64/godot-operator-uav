using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HttpClient = System.Net.Http.HttpClient;

namespace GodotOsmRender;

/// <summary>
/// Загрузчик тайлов Mapbox: дисковый кэш, ретраи, перебор токенов,
/// параллельная загрузка пачки тайлов.
/// </summary>
public sealed class TileFetcher
{
    public const string TerrainUrl =
        "https://api.mapbox.com/v4/mapbox.terrain-rgb/{z}/{x}/{y}@2x.pngraw?access_token={token}";
    public const string SatelliteUrl =
        "https://a.tiles.mapbox.com/v4/mapbox.satellite/{z}/{x}/{y}.png?access_token={token}";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private readonly string[] _tokens;
    private readonly string _cacheDir;
    private int _done;
    private int _total;

    /// <summary>(kind, done, total) — вызывается из рабочих потоков.</summary>
    public event Action<string, int, int> Progress;

    public TileFetcher(string[] tokens, string cacheDir, string kind)
    {
        _tokens = tokens;
        _cacheDir = cacheDir;
        Kind = kind;
        Directory.CreateDirectory(_cacheDir);
        // Политика тайловых серверов OSM требует идентифицирующий UA
        // (иначе отдаёт заглушку «Access blocked» с HTTP 200).
        if (Http.DefaultRequestHeaders.UserAgent.Count == 0)
            Http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "godot_osm_render/0.71 (github.com/fire64/godot_osm_render; interactive map overlay)");
    }

    public string Kind { get; }

    public void InvalidateCache(int z, int x, int y)
    {
        string p = Path.Combine(_cacheDir, $"{z}_{x}_{y}.bin");
        try { if (File.Exists(p)) File.Delete(p); } catch { }
    }

    public async Task<byte[]> GetTileAsync(string baseUrl, int z, int x, int y)
    {
        string cachePath = Path.Combine(_cacheDir, $"{z}_{x}_{y}.bin");
        if (File.Exists(cachePath))
        {
            byte[] cached = File.ReadAllBytes(cachePath);
            ReportDone();
            return cached;
        }

        Exception last = null;
        string[] tokList = (!baseUrl.Contains("{token}") || _tokens == null || _tokens.Length == 0)
            ? new[] { "" } : _tokens;
        foreach (string token in tokList)
        {
            string url = baseUrl
                .Replace("{token}", token)
                .Replace("{z}", z.ToString())
                .Replace("{x}", x.ToString())
                .Replace("{y}", y.ToString());

            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var resp = await Http.GetAsync(url).ConfigureAwait(false);
                    int code = (int)resp.StatusCode;
                    if (code == 200)
                    {
                        byte[] data = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                        if (data.Length > 0)
                        {
                            await File.WriteAllBytesAsync(cachePath, data).ConfigureAwait(false);
                            ReportDone();
                            return data;
                        }
                        last = new Exception("пустой ответ");
                    }
                    else if (code == 404)
                    {
                        // Тайла нет (за пределами покрытия) — не ретраим.
                        last = new Exception("HTTP 404");
                        break;
                    }
                    else
                    {
                        last = new Exception($"HTTP {code}");
                    }
                }
                catch (Exception e)
                {
                    last = e;
                }
                await Task.Delay(400 * (attempt + 1)).ConfigureAwait(false);
            }
        }

        Console.WriteLine($"[TileFetcher/{Kind}] FAIL {z}/{x}/{y}: {last?.Message}");
        ReportDone();
        return null;
    }

    /// <summary>Загружает пачку тайлов параллельно; результат в том же порядке, что и координаты.</summary>
    public async Task<byte[][]> GetTilesAsync(
        string baseUrl, List<(int z, int x, int y)> coords, int maxParallel = 12)
    {
        _done = 0;
        _total = coords.Count;
        var semaphore = new SemaphoreSlim(maxParallel);
        var results = new byte[coords.Count][];
        var tasks = new List<Task>(coords.Count);

        for (int i = 0; i < coords.Count; i++)
        {
            int idx = i;
            (int z, int x, int y) c = coords[i];
            await semaphore.WaitAsync().ConfigureAwait(false);
            tasks.Add(Task.Run(async () =>
            {
                try { results[idx] = await GetTileAsync(baseUrl, c.z, c.x, c.y).ConfigureAwait(false); }
                finally { semaphore.Release(); }
            }));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }

    private void ReportDone()
    {
        int done = Interlocked.Increment(ref _done);
        int total = _total;
        // Обновляем прогресс не чаще, чем каждые 5% или на последнем тайле.
        if (done == total || done % Math.Max(1, total / 20) == 0)
            Progress?.Invoke(Kind, done, total);
    }
}
