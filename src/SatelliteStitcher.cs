using Godot;
using System;

namespace GodotOsmRender;

/// <summary>
/// Склейка спутниковых тайлов в одно большое изображение.
/// Порядок тайлов: строки с севера на юг, столбцы с запада на восток.
/// </summary>
public static class SatelliteStitcher
{
    /// <returns>(изображение, число пропущенных тайлов, размер тайла в px)</returns>
    public static (Image image, int failed, int tilePx) Stitch(byte[][] tiles, int cols, int rows)
    {
        int tilePx = 0;
        foreach (byte[] t in tiles)
        {
            if (t == null) continue;
            Image probe = ImageLoader.LoadFromBytes(t);
            if (probe == null) continue;
            tilePx = probe.GetWidth();
            break;
        }
        if (tilePx == 0)
            throw new Exception("Не удалось загрузить ни один спутниковый тайл");

        var img = Image.CreateEmpty(cols * tilePx, rows * tilePx, false, Image.Format.Rgba8);
        img.Fill(new Color(0.33f, 0.40f, 0.30f)); // подложка для пропущенных тайлов

        int failed = 0;
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                byte[] t = tiles[r * cols + c];
                if (t == null) { failed++; continue; }
                Image im = ImageLoader.LoadFromBytes(t);
                if (im == null) { failed++; continue; }
                if (im.GetWidth() != tilePx || im.GetHeight() != tilePx)
                    im.Resize(tilePx, tilePx, Image.Interpolation.Bilinear);
                im.Convert(Image.Format.Rgba8);
                img.BlitRect(im, new Rect2I(0, 0, tilePx, tilePx),
                    new Vector2I(c * tilePx, r * tilePx));
            }
        }

        return (img, failed, tilePx);
    }
}
