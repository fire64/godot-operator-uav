using Godot;
using System;

namespace GodotOsmRender;

/// <summary>
/// Загрузчик PNG/JPEG тайлов из байтового буфера с определением формата.
/// Спутниковые тайлы Mapbox приходят как JPEG с расширением .png,
/// поэтому нельзя полагаться только на PNG-загрузчик.
/// В Godot 4.7 LoadPngFromBuffer/LoadJpgFromBuffer — инстанс-методы,
/// возвращающие Error.
/// </summary>
public static class ImageLoader
{
    public static Image LoadFromBytes(byte[] data)
    {
        if (data == null || data.Length < 4)
            return null;

        bool isPng = data[0] == 0x89 && data[1] == 0x50;
        bool isJpg = data[0] == 0xFF && data[1] == 0xD8;

        // Сначала пробуем формат по магическим байтам, затем — второй формат.
        foreach (bool tryPng in new[] { isPng, !isPng })
        {
            if (tryPng)
            {
                var img = new Image();
                if (img.LoadPngFromBuffer(data) == Error.Ok)
                    return img;
            }
            else
            {
                var img = new Image();
                if (img.LoadJpgFromBuffer(data) == Error.Ok)
                    return img;
            }
        }
        return null;
    }
}
