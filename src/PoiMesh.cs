using System;
using System.Collections.Generic;
using Godot;

/// <summary>Группа POI-инстансов одной категории для MultiMesh (Фаза 3).
/// Меш общий, трансформы и (опционально) цвета — по инстансу.</summary>
public sealed class PoiGroup
{
    public string Name;
    public ArrayMesh Mesh;
    public bool UseColors;
    public List<Transform3D> Xforms = new();
    public List<Color> Colors = new();
    // Ф16.1: ключ прототипа для отложенной резолюции на главном потоке
    // (CommitPending). null — процедурный PoiMesh.Bake(Name).
    public string ProtoName, ProtoTex, ProtoTint;
    public bool ProtoOnlyTint;
}

/// <summary>
/// Примитивные меши POI-инстансинга (Фаза 3 «Живой слой»): деревья,
/// лавки, шезлонги, урны, навесы, фонтаны. Локальные координаты,
/// origin на земле, Y вверх, вершинные цвета.
/// </summary>
public static class PoiMesh
{
    private static readonly StandardMaterial3D Mat = new()
    {
        VertexColorUseAsAlbedo = true,
        Roughness = 1.0f,
        Metallic = 0.0f,
        CullMode = BaseMaterial3D.CullModeEnum.Disabled,
    };

    /// <summary>Все категории (selftest).</summary>
    public static readonly string[] Categories =
    {
        "tree_trunk", "tree_crown", "bench", "waste_basket",
        "lounger", "shelter", "gazebo", "fountain",
    };

    public static ArrayMesh Bake(string name)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        switch (name)
        {
            case "tree_trunk": Trunk(st); break;
            case "tree_crown": Crown(st); break;
            case "bench": Bench(st); break;
            case "waste_basket": WasteBasket(st); break;
            case "lounger": Lounger(st); break;
            case "shelter": Shelter(st); break;
            case "gazebo": Gazebo(st); break;
            case "fountain": Fountain(st); break;
            default: return null;
        }
        st.SetMaterial(Mat);
        return st.Commit();
    }

    // --- примитивы ------------------------------------------------------

    private static void Tri(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c,
        Color col)
    {
        var n = (b - a).Cross(c - a);
        n = n.LengthSquared() > 1e-10f ? n.Normalized() : Vector3.Up;
        st.SetNormal(n); st.SetColor(col); st.AddVertex(a);
        st.SetNormal(n); st.SetColor(col); st.AddVertex(b);
        st.SetNormal(n); st.SetColor(col); st.AddVertex(c);
    }

    /// <summary>Ось-выровненный box: центр (cx, cz), Y от y0 до y1.</summary>
    private static void Box(SurfaceTool st, float cx, float cz, float y0,
        float y1, float hx, float hz, Color col)
    {
        float x0 = cx - hx, x1 = cx + hx, z0 = cz - hz, z1 = cz + hz;
        Vector3 P(float x, float y, float z) => new(x, y, z);
        Tri(st, P(x0, y1, z0), P(x0, y1, z1), P(x1, y1, z1), col);
        Tri(st, P(x0, y1, z0), P(x1, y1, z1), P(x1, y1, z0), col);
        Tri(st, P(x0, y0, z0), P(x1, y0, z1), P(x0, y0, z1), col);
        Tri(st, P(x0, y0, z0), P(x1, y0, z0), P(x1, y0, z1), col);
        Tri(st, P(x0, y0, z1), P(x1, y0, z1), P(x1, y1, z1), col);
        Tri(st, P(x0, y0, z1), P(x1, y1, z1), P(x0, y1, z1), col);
        Tri(st, P(x1, y0, z0), P(x0, y0, z0), P(x0, y1, z0), col);
        Tri(st, P(x1, y0, z0), P(x0, y1, z0), P(x1, y1, z0), col);
        Tri(st, P(x1, y0, z1), P(x1, y0, z0), P(x1, y1, z0), col);
        Tri(st, P(x1, y0, z1), P(x1, y1, z0), P(x1, y1, z1), col);
        Tri(st, P(x0, y0, z0), P(x0, y0, z1), P(x0, y1, z1), col);
        Tri(st, P(x0, y0, z0), P(x0, y1, z1), P(x0, y1, z0), col);
    }

    /// <summary>Цилиндр (стены + верхняя крышка-веер).</summary>
    private static void Cyl(SurfaceTool st, float r, float y0, float y1,
        int seg, Color col, bool cap = true)
    {
        for (int k = 0; k < seg; k++)
        {
            float a0 = k * MathF.Tau / seg;
            float a1 = (k + 1) * MathF.Tau / seg;
            var n = new Vector3((MathF.Cos(a0) + MathF.Cos(a1)) / 2, 0,
                (MathF.Sin(a0) + MathF.Sin(a1)) / 2).Normalized();
            var p00 = new Vector3(r * MathF.Cos(a0), y0, r * MathF.Sin(a0));
            var p01 = new Vector3(r * MathF.Cos(a1), y0, r * MathF.Sin(a1));
            var p10 = new Vector3(r * MathF.Cos(a0), y1, r * MathF.Sin(a0));
            var p11 = new Vector3(r * MathF.Cos(a1), y1, r * MathF.Sin(a1));
            st.SetNormal(n); st.SetColor(col); st.AddVertex(p00);
            st.SetNormal(n); st.SetColor(col); st.AddVertex(p01);
            st.SetNormal(n); st.SetColor(col); st.AddVertex(p11);
            st.SetNormal(n); st.SetColor(col); st.AddVertex(p00);
            st.SetNormal(n); st.SetColor(col); st.AddVertex(p11);
            st.SetNormal(n); st.SetColor(col); st.AddVertex(p10);
        }
        if (!cap) return;
        var up = Vector3.Up;
        for (int k = 0; k < seg; k++)
        {
            float a0 = k * MathF.Tau / seg;
            float a1 = (k + 1) * MathF.Tau / seg;
            var p0 = new Vector3(r * MathF.Cos(a0), y1, r * MathF.Sin(a0));
            var p1 = new Vector3(r * MathF.Cos(a1), y1, r * MathF.Sin(a1));
            // (p0, центр, p1) даёт нормаль вверх при обходе cos/sin-кольца
            st.SetNormal(up); st.SetColor(col); st.AddVertex(p0);
            st.SetNormal(up); st.SetColor(col); st.AddVertex(Vector3.Zero + new Vector3(0, y1, 0));
            st.SetNormal(up); st.SetColor(col); st.AddVertex(p1);
        }
    }

    /// <summary>Наклонная панель между (x0,y0) и (x1,y1), толщина th.</summary>
    private static void Slant(SurfaceTool st, float x0, float x1, float y0,
        float y1, float hz, float th, Color col)
    {
        Vector3 P(float x, float y, float z) => new(x, y, z);
        float a0 = y0 - th, a1 = y0 + th, b0 = y1 - th, b1 = y1 + th;
        Tri(st, P(x0, a1, -hz), P(x1, b1, -hz), P(x1, b1, hz), col);
        Tri(st, P(x0, a1, -hz), P(x1, b1, hz), P(x0, a1, hz), col);
        Tri(st, P(x0, a0, hz), P(x1, b0, hz), P(x1, b0, -hz), col);
        Tri(st, P(x0, a0, hz), P(x1, b0, -hz), P(x0, a0, -hz), col);
        Tri(st, P(x0, a0, hz), P(x1, b0, hz), P(x1, b1, hz), col);
        Tri(st, P(x0, a0, hz), P(x1, b1, hz), P(x0, a1, hz), col);
        Tri(st, P(x1, b0, -hz), P(x0, a0, -hz), P(x0, a1, -hz), col);
        Tri(st, P(x1, b0, -hz), P(x0, a1, -hz), P(x1, b1, -hz), col);
        Tri(st, P(x0, a0, -hz), P(x0, a0, hz), P(x0, a1, hz), col);
        Tri(st, P(x0, a0, -hz), P(x0, a1, hz), P(x0, a1, -hz), col);
        Tri(st, P(x1, b0, hz), P(x1, b0, -hz), P(x1, b1, -hz), col);
        Tri(st, P(x1, b0, hz), P(x1, b1, -hz), P(x1, b1, hz), col);
    }

    // --- категории ------------------------------------------------------

    private static void Trunk(SurfaceTool st) =>
        Cyl(st, 0.14f, 0f, 2.6f, 6, new Color(0.42f, 0.32f, 0.24f), false);

    private static void Crown(SurfaceTool st)
    {
        // Белые вершины: итоговый цвет задаёт instance color.
        var w = new Color(1, 1, 1);
        float cy = 3.0f;
        var top = new Vector3(0, cy + 1.1f, 0);
        var bot = new Vector3(0, cy - 1.0f, 0);
        var n1 = new Vector3(0.9f, cy, 0);
        var n2 = new Vector3(0, cy, 0.9f);
        var n3 = new Vector3(-0.9f, cy, 0);
        var n4 = new Vector3(0, cy, -0.9f);
        Tri(st, n1, top, n2, w);
        Tri(st, n2, top, n3, w);
        Tri(st, n3, top, n4, w);
        Tri(st, n4, top, n1, w);
        Tri(st, n1, n2, bot, w);
        Tri(st, n2, n3, bot, w);
        Tri(st, n3, n4, bot, w);
        Tri(st, n4, n1, bot, w);
    }

    private static void Bench(SurfaceTool st)
    {
        var wood = new Color(0.52f, 0.40f, 0.28f);
        var metal = new Color(0.30f, 0.31f, 0.33f);
        Box(st, 0f, 0f, 0.42f, 0.50f, 0.9f, 0.22f, wood);   // сиденье
        Box(st, 0f, -0.27f, 0.55f, 0.90f, 0.9f, 0.03f, wood); // спинка
        Box(st, -0.75f, 0f, 0f, 0.42f, 0.09f, 0.18f, metal);
        Box(st, 0.75f, 0f, 0f, 0.42f, 0.09f, 0.18f, metal);
    }

    private static void WasteBasket(SurfaceTool st) =>
        Cyl(st, 0.25f, 0f, 0.72f, 8, new Color(0.32f, 0.34f, 0.36f));

    private static void Lounger(SurfaceTool st)
    {
        var plastic = new Color(0.22f, 0.42f, 0.62f);
        var gray = new Color(0.55f, 0.56f, 0.58f);
        Box(st, 0f, -0.28f, 0.10f, 0.16f, 0.95f, 0.045f, gray);
        Box(st, 0f, 0.28f, 0.10f, 0.16f, 0.95f, 0.045f, gray);
        Box(st, 0f, 0f, 0.30f, 0.38f, 0.55f, 0.30f, plastic); // лежанка
        Slant(st, 0.55f, 0.95f, 0.38f, 0.62f, 0.28f, 0.04f, plastic); // спинка
    }

    /// <summary>v0.34 (Ф6): беседка shelter_type=gazebo — пол, 4 столба,
    /// двускатная крыша коньком по X.</summary>
    private static void Gazebo(SurfaceTool st)
    {
        var wood = new Color(0.45f, 0.33f, 0.22f);
        var roofC = new Color(0.42f, 0.47f, 0.52f);
        Box(st, 0f, 0f, 0.12f, 0.22f, 1.0f, 1.0f, wood);
        for (int i = 0; i < 4; i++)
        {
            float sx = (i & 1) == 0 ? -0.85f : 0.85f;
            float sz = (i & 2) == 0 ? -0.85f : 0.85f;
            Box(st, sx, sz, 0.2f, 2.35f, 0.07f, 0.07f, wood);
        }
        var e0 = new Vector3(-1.25f, 2.4f, -1.1f);
        var e1 = new Vector3(1.25f, 2.4f, -1.1f);
        var e2 = new Vector3(1.25f, 2.4f, 1.1f);
        var e3 = new Vector3(-1.25f, 2.4f, 1.1f);
        var r0 = new Vector3(-1.25f, 3.05f, 0f);
        var r1 = new Vector3(1.25f, 3.05f, 0f);
        Tri(st, e0, e1, r1, roofC);
        Tri(st, e0, r1, r0, roofC);
        Tri(st, e2, e3, r0, roofC);
        Tri(st, e2, r0, r1, roofC);
    }

    private static void Shelter(SurfaceTool st)
    {
        var metal = new Color(0.35f, 0.38f, 0.40f);
        var roof = new Color(0.22f, 0.25f, 0.27f);
        foreach (float x in new[] { -1.5f, 1.5f })
            foreach (float z in new[] { -0.7f, 0.7f })
                Box(st, x, z, 0f, 2.4f, 0.05f, 0.05f, metal);
        Box(st, 0f, 0f, 2.4f, 2.52f, 1.8f, 0.9f, roof);
    }

    private static void Fountain(SurfaceTool st)
    {
        var stone = new Color(0.62f, 0.62f, 0.60f);
        var water = new Color(0.30f, 0.52f, 0.70f);
        Cyl(st, 1.3f, 0f, 0.55f, 12, stone);
        var up = Vector3.Up;
        for (int k = 0; k < 12; k++)
        {
            float a0 = k * MathF.Tau / 12;
            float a1 = (k + 1) * MathF.Tau / 12;
            var p0 = new Vector3(1.2f * MathF.Cos(a0), 0.50f, 1.2f * MathF.Sin(a0));
            var p1 = new Vector3(1.2f * MathF.Cos(a1), 0.50f, 1.2f * MathF.Sin(a1));
            st.SetNormal(up); st.SetColor(water); st.AddVertex(p0);
            st.SetNormal(up); st.SetColor(water); st.AddVertex(Vector3.Zero + new Vector3(0, 0.50f, 0));
            st.SetNormal(up); st.SetColor(water); st.AddVertex(p1);
        }
        Cyl(st, 0.15f, 0.55f, 1.3f, 8, stone);
    }
}
