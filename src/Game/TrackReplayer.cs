using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace GodotOsmRender;

/// <summary>
/// Внутриигровой реплей GPX-трека (v0.96): камера прокручивает записанную
/// траекторию полёта. Data-only ядро (без Godot — покрыт самотестом):
/// парсер GPX 1.1 из TrackRecorder + интерполяция Catmull-Rom по времени
/// записи. Мировые координаты конвертирует вызывающий (GameRoot) через
/// Main.LatLonToWorld — реплеер оперирует абстрактными X/Y/Z/TSec.
/// </summary>
public static class TrackReplayer
{
    public sealed class Pt
    {
        public double TSec, Lat, Lon;
        public float AltM;
    }

    /// <summary>Числовые поля trkpt (lat/lon обязательны, ele/time — нет).</summary>
    private static readonly Regex TrkPt = new(
        "<trkpt\\s+lat=\"([-0-9.]+)\"\\s+lon=\"([-0-9.]+)\"" +
        "(?:\\s*>\\s*<ele>([-0-9.]+)</ele>\\s*<time>([^<]+)</time>\\s*</trkpt>" +
        "|\\s*/>)",
        RegexOptions.Compiled);

    /// <summary>Парсинг GPX 1.1 (формат TrackRecorder). TSec — от первой
    /// точки (0 = старт). Без <time> точки получают равные интервалы по 1 с.
    /// false — если тркpt меньше двух или lat/lon не распарсились.</summary>
    public static bool TryParseGpx(string xml, out List<Pt> pts)
    {
        pts = new List<Pt>();
        if (string.IsNullOrEmpty(xml)) return false;
        var ci = CultureInfo.InvariantCulture;
        double baseSec = double.NaN;
        int seq = 0;
        foreach (Match m in TrkPt.Matches(xml))
        {
            var p = new Pt
            {
                Lat = double.Parse(m.Groups[1].Value, ci),
                Lon = double.Parse(m.Groups[2].Value, ci),
                AltM = m.Groups[3].Success ? float.Parse(m.Groups[3].Value, ci) : 0f,
            };
            if (m.Groups[4].Success &&
                DateTime.TryParse(m.Groups[4].Value, ci,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out DateTime ts))
            {
                double sec = (ts - DateTime.UnixEpoch).TotalSeconds;
                if (double.IsNaN(baseSec)) baseSec = sec;
                p.TSec = sec - baseSec;
            }
            else
            {
                p.TSec = seq;
            }
            pts.Add(p);
            seq++;
        }
        // монотонность времени: гонка часов / кривые данные — сортируем
        pts.Sort((a, b) => a.TSec.CompareTo(b.TSec));
        return pts.Count >= 2;
    }

    /// <summary>Длительность трека (TSec последней точки), с.</summary>
    public static double DurationSec(List<Pt> pts) =>
        pts == null || pts.Count == 0 ? 0 : pts[pts.Count - 1].TSec;

    /// <summary>Длина траектории в метрах по мировым координатам (X/Z).</summary>
    public static float LengthMeters(List<(float X, float Y, float Z, double T)> w)
    {
        float len = 0f;
        for (int i = 1; i < w.Count; i++)
        {
            float dx = w[i].X - w[i - 1].X;
            float dz = w[i].Z - w[i - 1].Z;
            float dy = w[i].Y - w[i - 1].Y;
            len += MathF.Sqrt(dx * dx + dz * dz + dy * dy);
        }
        return len;
    }
}

/// <summary>Плеер мировой траектории: Advance(dt) продвигает время с учётом
/// множителя скорости, Pos — интерполированная позиция (Catmull-Rom между
/// опорными точками по времени записи), Fx/Fz — единичное направление
/// движения (для камеры «глаза пилота»). Инварианты: Pos на опорных точках
/// совпадает с ними точно; между — гладкая (C1); после конца — Finished.
/// Data-only (float-поля, без Godot-типов) — покрыт самотестом.</summary>
public sealed class TrackReplayPlayer
{
    public sealed class Wpt
    {
        public double T;
        public float X, Y, Z;
    }

    private readonly Wpt[] _w;
    private double _t;
    private float _fx, _fz = 1f;   // нулевой вектор вперёд недопустим — +Z
    private bool _started;

    public float Speed { get; set; } = 1f;
    public double TimeSec => _t;
    public double TotalSec => _w.Length == 0 ? 0 : _w[^1].T;
    public float Fx => _fx;
    public float Fz => _fz;
    public bool Finished => _t >= TotalSec - 1e-6;
    public int PointCount => _w.Length;

    public TrackReplayPlayer(IList<Wpt> world)
    {
        _w = new Wpt[world?.Count ?? 0];
        for (int i = 0; i < _w.Length; i++)
            _w[i] = world[i];
        if (_w.Length > 0) _t = _w[0].T;
    }

    /// <summary>Продвинуть воспроизведение. Возвращает false — трек пуст.
    /// Время зажимается на последней точке (Advance после конца — no-op).</summary>
    public bool Advance(float dt)
    {
        if (_w.Length == 0) return false;
        _t = Math.Clamp(_t + MathF.Max(0f, dt) * Speed, _w[0].T, TotalSec);
        return true;
    }

    /// <summary>Текущая интерполированная позиция (out) — всегда валидна.</summary>
    public void Sample(out float x, out float y, out float z)
    {
        x = y = z = 0f;
        if (_w.Length == 0) return;
        if (_w.Length == 1)
        {
            x = _w[0].X; y = _w[0].Y; z = _w[0].Z;
            return;
        }
        int i = SegmentIndex();
        double t1 = _w[i].T, t2 = _w[i + 1].T;
        double u = t2 > t1 ? (_t - t1) / (t2 - t1) : 0.0;
        u = Math.Clamp(u, 0.0, 1.0);
        Wpt p0 = _w[Math.Max(0, i - 1)];
        Wpt p1 = _w[i];
        Wpt p2 = _w[i + 1];
        Wpt p3 = _w[Math.Min(_w.Length - 1, i + 2)];
        x = Catmull(p0.X, p1.X, p2.X, p3.X, u);
        y = Catmull(p0.Y, p1.Y, p2.Y, p3.Y, u);
        z = Catmull(p0.Z, p1.Z, p2.Z, p3.Z, u);
        float dx = p2.X - p1.X, dz = p2.Z - p1.Z;
        float len = MathF.Sqrt(dx * dx + dz * dz);
        if (len > 0.05f)
        {
            _fx = dx / len;
            _fz = dz / len;
            _started = true;
        }
        else if (!_started)
        {
            // трек начинается со «стоящей» точки — ждём движения
            for (int k = i + 2; k < _w.Length; k++)
            {
                dx = _w[k].X - p1.X; dz = _w[k].Z - p1.Z;
                len = MathF.Sqrt(dx * dx + dz * dz);
                if (len > 0.05f)
                {
                    _fx = dx / len;
                    _fz = dz / len;
                    break;
                }
            }
        }
    }

    /// <summary>Индекс сегмента i..i+1, содержащего _t (для Sample).</summary>
    private int SegmentIndex()
    {
        int lo = 0, hi = _w.Length - 2;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (_w[mid].T <= _t) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    /// <summary>Прогресс воспроизведения 0..1 (по времени записи).</summary>
    public double Progress01()
    {
        double total = TotalSec - (_w.Length > 0 ? _w[0].T : 0);
        return total <= 0 ? 1.0 : Math.Clamp((_t - (_w.Length > 0 ? _w[0].T : 0)) / total, 0, 1);
    }

    /// <summary>Одномерный Catmull-Rom (uniform, касания по соседям).</summary>
    private static float Catmull(float p0, float p1, float p2, float p3, double u)
    {
        float uu = (float)u;
        return 0.5f * (2f * p1
                       + (-p0 + p2) * uu
                       + (2f * p0 - 5f * p1 + 4f * p2 - p3) * uu * uu
                       + (-p0 + 3f * p1 - 3f * p2 + p3) * uu * uu * uu);
    }
}
