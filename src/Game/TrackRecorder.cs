using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace GodotOsmRender;

/// <summary>
/// Реплей-минимум (v0.94): запись трека полёта миссии в GPX 1.1 —
/// трек открывается в JOSM/geo-просмотрщиках (проверка реального маршрута,
/// разбор траекторий CI-прогонов). Data-only: без Godot — покрыт самотестом.
/// </summary>
public sealed class TrackRecorder
{
    public sealed class Pt
    {
        public double TSec, Lat, Lon;
        public float AltM;
    }

    private readonly List<Pt> _pts = new();

    /// <summary>UTC-момент начала записи (для &lt;time&gt; точек).</summary>
    public DateTime StartedUtc { get; private set; } = DateTime.UtcNow;

    /// <summary>Трек закрыт (посадка/конец миссии) — новые точки игнорируются.</summary>
    public bool Closed { get; private set; }

    public int Count => _pts.Count;

    public void Start() => StartedUtc = DateTime.UtcNow;

    /// <summary>Добавить точку (время — от начала записи).</summary>
    public void Add(double lat, double lon, float altM)
    {
        if (Closed) return;
        _pts.Add(new Pt
        {
            TSec = (DateTime.UtcNow - StartedUtc).TotalSeconds,
            Lat = lat, Lon = lon, AltM = altM,
        });
    }

    /// <summary>Закрыть трек (посадка) — финальная точка и запрет записи.</summary>
    public void Close(double lat, double lon, float altM)
    {
        if (!Closed) Add(lat, lon, altM);
        Closed = true;
    }

    /// <summary>Копия (lat, lon) точек для отрисовки следа на мини-карте (v0.95).</summary>
    public List<(double Lat, double Lon)> PointsSnapshot()
    {
        var list = new List<(double, double)>(_pts.Count);
        foreach (var p in _pts) list.Add((p.Lat, p.Lon));
        return list;
    }

    /// <summary>Полная копия точек с временем записи (v0.96: реплей текущего
    /// полёта до текущего момента — P до посадки).</summary>
    public List<TrackReplayer.Pt> FullSnapshot()
    {
        var list = new List<TrackReplayer.Pt>(_pts.Count);
        foreach (var p in _pts)
            list.Add(new TrackReplayer.Pt { TSec = p.TSec, Lat = p.Lat, Lon = p.Lon, AltM = p.AltM });
        return list;
    }

    /// <summary>GPX 1.1: trk/trkseg/trkpt с ele (метры) и time (ISO-8601 UTC).</summary>
    public string ToGpx(string name)
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<gpx version=\"1.1\" creator=\"godot_osm_render\" xmlns=\"http://www.topografix.com/GPX/1/1\">\n");
        sb.Append("  <trk><name>").Append(Escape(name)).Append("</name><trkseg>\n");
        foreach (var p in _pts)
        {
            var ts = StartedUtc.AddSeconds(p.TSec).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", ci);
            sb.Append("    <trkpt lat=\"").Append(p.Lat.ToString("0.000000", ci))
              .Append("\" lon=\"").Append(p.Lon.ToString("0.000000", ci))
              .Append("\"><ele>").Append(p.AltM.ToString("0.0", ci))
              .Append("</ele><time>").Append(ts).Append("</time></trkpt>\n");
        }
        sb.Append("  </trkseg></trk>\n</gpx>\n");
        return sb.ToString();
    }

    /// <summary>Сохранить в каталог (GOR_SHOT_DIR или user://tracks) — возвращает путь.</summary>
    public string Save(string dirPath, string name)
    {
        Directory.CreateDirectory(dirPath);
        var path = Path.Combine(dirPath, name + ".gpx");
        File.WriteAllText(path, ToGpx(name), new UTF8Encoding(false));
        return path;
    }

    private static string Escape(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
