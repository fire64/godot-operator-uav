using Godot;
using System;

namespace GodotOsmRender;

/// <summary>
/// Данные ландшафта: декодирование terrain-rgb, сборка полной карты высот
/// из пачки тайлов и ресемплинг в равномерную сетку вершин.
///
/// Формула декодирования Mapbox Terrain-RGB:
///   height = -10000 + ((R * 256 * 256 + G * 256 + B) * 0.1)   [метры]
/// </summary>
public sealed class TerrainData
{
    public int W;               // вершин по горизонтали
    public int H;               // вершин по вертикали (север -> юг)
    public float[] Heights;     // метры; индекс j * W + i; j = 0 — северный край
    public float StepX, StepZ;  // метры между вершинами
    public float MinH, MaxH;
    public float[] Raw;         // исходная карта высот, для дебаг-превью
    public int RawW, RawH;

    public static TerrainData BuildGrid(
        byte[][] tiles, int cols, int rows, int zoom,
        double centerLat, int meshRes, float heightScale)
    {
        if (tiles == null || tiles.Length == 0)
            throw new Exception("Нет тайлов terrain-rgb");

        // Определяем размер тайла по первому удачному.
        int tileW = 0, tileH = 0;
        foreach (byte[] t in tiles)
        {
            if (t == null) continue;
            Image img = ImageLoader.LoadFromBytes(t);
            if (img == null) continue;
            tileW = img.GetWidth();
            tileH = img.GetHeight();
            break;
        }
        if (tileW == 0)
            throw new Exception("Не удалось декодировать ни один terrain-тайл");

        int fullW = cols * tileW;
        int fullH = rows * tileH;
        var full = new float[fullW * fullH];

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                byte[] t = tiles[r * cols + c];
                int ox = c * tileW, oy = r * tileH;
                if (t == null)
                {
                    continue; // пропущенный тайл остаётся на уровне моря (0 м)
                }
                Image img = ImageLoader.LoadFromBytes(t);
                if (img == null) continue;
                if (img.GetWidth() != tileW || img.GetHeight() != tileH)
                    img.Resize(tileW, tileH, Image.Interpolation.Bilinear);
                img.Convert(Image.Format.Rgba8);
                byte[] data = img.GetData();
                for (int y = 0; y < tileH; y++)
                {
                    for (int x = 0; x < tileW; x++)
                    {
                        int p = (y * tileW + x) * 4;
                        int rgb = (data[p] << 16) + (data[p + 1] << 8) + data[p + 2];
                        full[(oy + y) * fullW + ox + x] = -10000f + rgb * 0.1f;
                    }
                }
            }
        }

        // Метры на тайл (восток-запад по центру; Меркатор изотропен,
        // поэтому тот же масштаб используем и для север-юг).
        double tileMeters = TileWidthMeters(zoom, centerLat);
        float extent = (float)(cols * tileMeters);
        float step = extent / (meshRes - 1);

        var heights = new float[meshRes * meshRes];
        float min = float.MaxValue, max = float.MinValue;
        for (int j = 0; j < meshRes; j++)
        {
            for (int i = 0; i < meshRes; i++)
            {
                float u = i / (float)(meshRes - 1) * (fullW - 1);
                float v = j / (float)(meshRes - 1) * (fullH - 1);
                float h = SampleBilinear(full, fullW, fullH, u, v) * heightScale;
                heights[j * meshRes + i] = h;
                if (h < min) min = h;
                if (h > max) max = h;
            }
        }

        return new TerrainData
        {
            W = meshRes, H = meshRes,
            Heights = heights,
            StepX = step, StepZ = step,
            MinH = min, MaxH = max,
            Raw = full, RawW = fullW, RawH = fullH,
        };
    }

    /// <summary>Билинейная выборка по массиву высот.</summary>
    public static float SampleBilinear(float[] a, int w, int h, float x, float y)
    {
        x = Math.Clamp(x, 0, w - 1);
        y = Math.Clamp(y, 0, h - 1);
        int i0 = (int)x, j0 = (int)y;
        int i1 = Math.Min(i0 + 1, w - 1);
        int j1 = Math.Min(j0 + 1, h - 1);
        float fx = x - i0, fy = y - j0;
        float h00 = a[j0 * w + i0], h10 = a[j0 * w + i1];
        float h01 = a[j1 * w + i0], h11 = a[j1 * w + i1];
        return (h00 * (1 - fx) + h10 * fx) * (1 - fy)
             + (h01 * (1 - fx) + h11 * fx) * fy;
    }

    /// <summary>Высота (м) в мировых координатах ландшафта.</summary>
    public float SampleClamped(float x, float z)
    {
        float gx = Math.Clamp(x / StepX, 0, W - 1);
        float gz = Math.Clamp(z / StepZ, 0, H - 1);
        return SampleBilinear(Heights, W, H, gx, gz);
    }

    /// <summary>Метры на тайл Web Mercator (восток-запад) на широте.</summary>
    public static double TileWidthMeters(int z, double lat)
    {
        const double earth = 40075016.686;
        return earth * Math.Cos(lat * Math.PI / 180.0) / Math.Pow(2, z);
    }
}
