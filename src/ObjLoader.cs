using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;

/// <summary>
/// Ф7.3 (v0.23): минимальный загрузчик OBJ-пропов из res://props/amenity/.
/// Поддержка: v/vt/f (v, v/vt, v//vn, v/vt/vn), usemtl-группы, веерная
/// триангуляция полигонов, отрицательные индексы, .mtl (Kd, Ns, d,
/// map_Kd). Нормали в архивных моделях отсутствуют — считаются по
/// граням (плоское шейдинг-освещение, для параметрической мебели корректно).
/// Меши кешируются по имени: res://props/amenity/&lt;name&gt;/&lt;name&gt;.obj.
/// </summary>
public static class ObjLoader
{
    /// <summary>Группа одного материала (usemtl): готовые треугольники.</summary>
    public sealed class Group
    {
        public string Mat;
        public Color Kd = new(0.8f, 0.8f, 0.8f);
        public float Ns = 10f;              // блеск из mtl → roughness
        public float Alpha = 1f;            // d из mtl (<1 → прозрачность)
        public string TexPath;              // null → без текстуры
        public bool HasAlphaTex;            // v0.39: map_d → alpha-scissor
        public readonly List<Vector3> V = new();    // позиции (по 3 на трис)
        public readonly List<Vector3> N = new();    // нормали граней
        public readonly List<Vector2> Uv = new();   // UV (0,0 если нет vt)
    }

    public sealed class ObjMesh
    {
        public readonly List<Group> Groups = new();
        public int TriCount;
    }

    private static readonly Dictionary<string, ObjMesh> Cache = new();

    public static bool Exists(string name)
    {
        int hash = name.IndexOf('#');
        string baseName = hash >= 0 ? name[..hash] : name;
        string leaf = baseName.Substring(baseName.LastIndexOf('/') + 1);
        string path = baseName.Contains('/')
            ? $"res://props/{baseName}/{leaf}.obj"
            : $"res://props/amenity/{baseName}/{baseName}.obj";
        return FileAccess.FileExists(path);
    }

    public static ObjMesh Get(string name)
    {
        if (Cache.TryGetValue(name, out ObjMesh m)) return m;
        // v0.39 (Ф7.3): группы категорий — "trees/deciduous" →
        // res://props/trees/deciduous/deciduous.obj; без слэша — старый
        // amenity-путь.
        int hash = name.IndexOf('#');
        string baseName = hash >= 0 ? name[..hash] : name;
        string mode = hash >= 0 ? name[(hash + 1)..] : null;
        Func<string, bool> filter = (baseName, mode) switch
        {
            ("park/big_wheel", "static") => o => !LivingCity.IsWheelRotatingPart(o),
            ("park/big_wheel", "rot") => LivingCity.IsWheelRotatingPart,
            ("port/crane", "static") => o => !LivingCity.IsCraneRotatingPart(o),
            ("port/crane", "rot") => LivingCity.IsCraneRotatingPart,
            _ => null,
        };
        string leaf = baseName.Substring(baseName.LastIndexOf('/') + 1);
        string path = baseName.Contains('/')
            ? $"res://props/{baseName}/{leaf}.obj"
            : $"res://props/amenity/{baseName}/{baseName}.obj";
        try
        {
            m = Load(path, filter);
        }
        catch (Exception e)
        {
            GD.PrintErr($"[obj] {name}: {e.Message}");
            m = null;
        }
        Cache[name] = m;
        return m;
    }

    private static ObjMesh Load(string path, Func<string, bool> includeObject = null)
    {
        using var f = FileAccess.Open(path, FileAccess.ModeFlags.Read);
        if (f == null)
            throw new System.IO.IOException("не открыт: " + path);
        string dir = path.GetBaseDir();
        var mesh = new ObjMesh();
        var groups = new Dictionary<string, Group>();
        var verts = new List<Vector3>();
        var uvs = new List<Vector2>();
        string curMat = null;
        string curObj = "_default";
        Group Cur() => curMat != null
            ? groups.TryGetValue(curMat, out Group g) ? g : null
            : null;

        // Предпроход не нужен: mtl можно грузить по встрече mtllib.
        string pendingMtl = null;

        while (!f.EofReached())
        {
            string line = f.GetLine().Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            if (line.StartsWith("mtllib "))
            {
                pendingMtl = dir + "/" + line.Substring(7).Trim();
                continue;
            }
            if (line.StartsWith("usemtl "))
            {
                curMat = line.Substring(7).Trim();
                if (!groups.ContainsKey(curMat))
                    groups[curMat] = new Group { Mat = curMat };
                continue;
            }
            if (line.StartsWith("v "))
            {
                var p = Split3(line.Substring(2));
                verts.Add(new Vector3(p[0], p[1], p[2]));
                continue;
            }
            if (line.StartsWith("vt "))
            {
                var p = Split3(line.Substring(3));
                uvs.Add(new Vector2(p[0], p[1]));
                continue;
            }
            if (line.StartsWith("o ") || line.StartsWith("g "))
            {
                curObj = line.Substring(2).Trim();
                continue;
            }
            if (line.StartsWith("f "))
            {
                if (includeObject == null || includeObject(curObj))
                    ParseFace(line.Substring(2), verts, uvs, groups, curMat,
                        mesh, dir);
            }
        }

        // mtl: цвета/текстуры групп (после разбора obj — все usemtl известны).
        if (pendingMtl != null && FileAccess.FileExists(pendingMtl))
            LoadMtl(pendingMtl, dir, groups);

        foreach (var g in groups.Values)
        {
            if (g.V.Count == 0) continue;
            mesh.Groups.Add(g);
            mesh.TriCount += g.V.Count / 3;
        }
        if (mesh.Groups.Count == 0)
        {
            if (includeObject != null) return null;
            throw new System.IO.IOException("нет граней: " + path);
        }
        return mesh;
    }

    private static void LoadMtl(string path, string dir,
        Dictionary<string, Group> groups)
    {
        using var f = FileAccess.Open(path, FileAccess.ModeFlags.Read);
        if (f == null) return;
        Group g = null;
        while (!f.EofReached())
        {
            string line = f.GetLine().Trim();
            if (line.StartsWith("newmtl "))
            {
                string nm = line.Substring(7).Trim();
                g = groups.TryGetValue(nm, out Group found) ? found : null;
            }
            else if (g == null) continue;
            else if (line.StartsWith("Kd "))
            {
                var p = Split3(line.Substring(3));
                // sRGB → приближение линейного: mtl-цвета тёмных моделей
                // в Godot выглядели слишком яркими при прямом переносе.
                g.Kd = new Color(Mathf.Pow(p[0], 2.2f), Mathf.Pow(p[1], 2.2f),
                    Mathf.Pow(p[2], 2.2f));
            }
            else if (line.StartsWith("Ns ")) g.Ns = ToF(line, 3);
            else if (line.StartsWith("d ") || line.StartsWith("Tr "))
                g.Alpha = line.StartsWith("d ")
                    ? ToF(line, 2) : 1f - ToF(line, 3);
            else if (line.StartsWith("map_Kd "))
            {
                string tex = line.Substring(7).Trim();
                g.TexPath = dir + "/" + tex;
            }
            else if (line.StartsWith("map_d "))
            {
                // v0.39: маска прозрачности — у наших моделей она в альфе
                // той же PNG; включаем scissor-вырез в PropMat.
                g.HasAlphaTex = true;
            }
        }
    }

    /// <summary>Грань: веерная триангуляция, индексы v[/vt][/vn] или v//vn.</summary>
    private static void ParseFace(string body, List<Vector3> verts,
        List<Vector2> uvs, Dictionary<string, Group> groups, string curMat,
        ObjMesh mesh, string dir)
    {
        if (curMat == null) { curMat = "_default"; groups[curMat] = new Group(); }
        var g = groups[curMat];
        var corners = new List<(int v, int t)>();
        foreach (string tok in body.Split(' ',
            StringSplitOptions.RemoveEmptyEntries))
        {
            int vi = 0, ti = -1;   // -1: грани без vt (v-only) → UV (0,0)
            var parts = tok.Split('/');
            vi = ParseIdx(parts[0], verts.Count);
            if (parts.Length >= 2 && parts[1].Length > 0)
                ti = ParseIdx(parts[1], uvs.Count);
            corners.Add((vi, ti));
        }
        // Нормаль грани по первым трём точкам (vn в моделях отсутствует).
        Vector3 n = new(0, 1, 0);
        if (corners.Count >= 3)
        {
            var a = verts[corners[0].v];
            var b = verts[corners[1].v];
            var c = verts[corners[2].v];
            n = (b - a).Cross(c - a);
            if (n.LengthSquared() > 1e-10f) n = n.Normalized();
        }
        for (int i = 1; i + 1 < corners.Count; i++)
        {
            var (v0, t0) = corners[0];
            var (v1, t1) = corners[i];
            var (v2, t2) = corners[i + 1];
            g.V.Add(verts[v0]); g.V.Add(verts[v1]); g.V.Add(verts[v2]);
            g.N.Add(n); g.N.Add(n); g.N.Add(n);
            g.Uv.Add(t0 >= 0 ? uvs[t0] : Vector2.Zero);
            g.Uv.Add(t1 >= 0 ? uvs[t1] : Vector2.Zero);
            g.Uv.Add(t2 >= 0 ? uvs[t2] : Vector2.Zero);
        }
    }

    /// <summary>Индекс OBJ (1-based; отрицательный — от конца списка).</summary>
    private static int ParseIdx(string s, int count)
    {
        int i = int.Parse(s, CultureInfo.InvariantCulture);
        return i > 0 ? i - 1 : count + i;
    }

    private static float[] Split3(string s)
    {
        var parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var r = new float[3];
        for (int i = 0; i < 3 && i < parts.Length; i++)
            r[i] = float.Parse(parts[i], CultureInfo.InvariantCulture);
        return r;
    }

    private static float ToF(string line, int from)
    {
        string v = line.Substring(from).Trim().Split(' ')[0];
        return float.Parse(v, CultureInfo.InvariantCulture);
    }
}
