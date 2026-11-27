using Godot;
using System;

namespace GodotOsmRender;

/// <summary>
/// Построение меша ландшафта: сетка вершин + нормали через центральные разности.
/// Система координат: X — на восток, Z — на юг, Y — вверх (метры).
/// UV: (0,0) — северо-западный угол, соответствует верхнему левому углу
/// склеенной спутниковой картинки.
/// </summary>
public static class MeshBuilder
{
    public static ArrayMesh Build(TerrainData g)
    {
        if (EnvS("GOR_BUILDER", "arrays") == "surftool")
            return BuildViaSurfaceTool(g);
        return MeshFromData(BuildData(g));
    }

    /// <summary>Данные поверхности рельефа (Ф16.1): чистый C# — безопасно
    /// в фоновом потоке; ArrayMesh создаёт MeshFromData на главном.</summary>
    public static (Vector3[] Verts, Vector3[] Norms, Vector2[] Uvs, int[] Idx)
        BuildData(TerrainData g)
    {
        int n = g.W;
        var verts = new Vector3[n * n];
        var norms = new Vector3[n * n];
        var uvs = new Vector2[n * n];
        float step = g.StepX;

        for (int j = 0; j < n; j++)
        {
            for (int i = 0; i < n; i++)
            {
                int idx = j * n + i;
                float x = i * step, z = j * step, y = g.Heights[idx];
                verts[idx] = new Vector3(x, y, z);

                float hl = g.Heights[j * n + Math.Max(i - 1, 0)];
                float hr = g.Heights[j * n + Math.Min(i + 1, n - 1)];
                float hu = g.Heights[Math.Max(j - 1, 0) * n + i];
                float hd = g.Heights[Math.Min(j + 1, n - 1) * n + i];
                float dhdx = (hr - hl) / (2f * step);
                float dhdz = (hd - hu) / (2f * step);
                norms[idx] = new Vector3(-dhdx, 1, -dhdz).Normalized();

                uvs[idx] = new Vector2(i / (float)(n - 1), j / (float)(n - 1));
            }
        }

        var indices = new int[(n - 1) * (n - 1) * 6];
        int p = 0;
        // Godot использует clockwise winding для фронт-граней.
        for (int j = 0; j < n - 1; j++)
        {
            for (int i = 0; i < n - 1; i++)
            {
                int a = j * n + i, b = a + 1, c = a + n, d = c + 1;
                indices[p++] = a; indices[p++] = b; indices[p++] = c;
                indices[p++] = b; indices[p++] = d; indices[p++] = c;
            }
        }
        return (verts, norms, uvs, indices);
    }

    /// <summary>ArrayMesh из данных BuildData — только главный поток.</summary>
    public static ArrayMesh MeshFromData(
        (Vector3[] Verts, Vector3[] Norms, Vector2[] Uvs, int[] Idx) data)
    {
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = data.Verts;
        arrays[(int)Mesh.ArrayType.Normal] = data.Norms;
        arrays[(int)Mesh.ArrayType.TexUV] = data.Uvs;
        arrays[(int)Mesh.ArrayType.Index] = data.Idx;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    /// <summary>Проверка массивов на NaN/бесконечность — для диагностики.</summary>
    public static string CheckArrays(TerrainData g)
    {
        int n = g.W;
        int badVerts = 0, badNorms = 0, badUvs = 0;
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                float x = i * g.StepX, z = j * g.StepX, y = g.Heights[j * n + i];
                var v = new Vector3(x, y, z);
                if (!v.IsFinite()) badVerts++;
                float hl = g.Heights[j * n + Math.Max(i - 1, 0)];
                float hr = g.Heights[j * n + Math.Min(i + 1, n - 1)];
                float hu = g.Heights[Math.Max(j - 1, 0) * n + i];
                float hd = g.Heights[Math.Min(j + 1, n - 1) * n + i];
                var nm = new Vector3(-(hr - hl) / (2f * g.StepX), 1, -(hd - hu) / (2f * g.StepX)).Normalized();
                if (!nm.IsFinite()) badNorms++;
                var uv = new Vector2(i / (float)(n - 1), j / (float)(n - 1));
                if (!uv.IsFinite()) badUvs++;
            }
        return $"badVerts={badVerts} badNorms={badNorms} badUvs={badUvs} n={n}";
    }

    private static ArrayMesh BuildViaArrays(TerrainData g)
    {
        int n = g.W;
        var verts = new Vector3[n * n];
        var norms = new Vector3[n * n];
        var uvs = new Vector2[n * n];
        float step = g.StepX;

        for (int j = 0; j < n; j++)
        {
            for (int i = 0; i < n; i++)
            {
                int idx = j * n + i;
                float x = i * step, z = j * step, y = g.Heights[idx];
                verts[idx] = new Vector3(x, y, z);

                float hl = g.Heights[j * n + Math.Max(i - 1, 0)];
                float hr = g.Heights[j * n + Math.Min(i + 1, n - 1)];
                float hu = g.Heights[Math.Max(j - 1, 0) * n + i];
                float hd = g.Heights[Math.Min(j + 1, n - 1) * n + i];
                float dhdx = (hr - hl) / (2f * step);
                float dhdz = (hd - hu) / (2f * step);
                norms[idx] = new Vector3(-dhdx, 1, -dhdz).Normalized();

                uvs[idx] = new Vector2(i / (float)(n - 1), j / (float)(n - 1));
            }
        }

        var indices = new int[(n - 1) * (n - 1) * 6];
        int p = 0;
        // Godot использует clockwise winding для фронт-граней.
        for (int j = 0; j < n - 1; j++)
        {
            for (int i = 0; i < n - 1; i++)
            {
                int a = j * n + i, b = a + 1, c = a + n, d = c + 1;
                indices[p++] = a; indices[p++] = b; indices[p++] = c;
                indices[p++] = b; indices[p++] = d; indices[p++] = c;
            }
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts;
        arrays[(int)Mesh.ArrayType.Normal] = norms;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        arrays[(int)Mesh.ArrayType.Index] = indices;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    /// <summary>Альтернативное построение через SurfaceTool (диагностика маршалинга).</summary>
    private static ArrayMesh BuildViaSurfaceTool(TerrainData g)
    {
        int n = g.W;
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        for (int j = 0; j < n - 1; j++)
        {
            for (int i = 0; i < n - 1; i++)
            {
                int a = j * n + i, b = a + 1, c = a + n, d = c + 1;
                foreach (int idx in new[] { a, b, c, b, d, c })
                {
                    int jj = idx / n, ii = idx % n;
                    st.SetNormal(new Vector3(
                        -(g.Heights[jj * n + Math.Min(ii + 1, n - 1)] - g.Heights[jj * n + Math.Max(ii - 1, 0)]) / (2f * g.StepX),
                        1,
                        -(g.Heights[Math.Min(jj + 1, n - 1) * n + ii] - g.Heights[Math.Max(jj - 1, 0) * n + ii]) / (2f * g.StepX)).Normalized());
                    st.SetUV(new Vector2(ii / (float)(n - 1), jj / (float)(n - 1)));
                    st.AddVertex(new Vector3(ii * g.StepX, g.Heights[idx], jj * g.StepX));
                }
            }
        }
        return st.Commit();
    }

    private static string EnvS(string name, string def) =>
        System.Environment.GetEnvironmentVariable(name) is string v && v.Length > 0 ? v : def;
}
