using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>Пресеты локаций (v0.93): смена района полётов через меню.
/// Координаты взяты из проверенных прогонов проекта (CI-логи, скрипты
/// регионов), не выдуманы. Выбор сохраняется в профиль оператора и
/// применяется при перезагрузке сцены («НАЧАТЬ ПОЛЁТ» пересобирает мир).</summary>
public static class LocationCatalog
{
    public sealed class Entry
    {
        public string Key;
        public string NameRu;
        public double Lat, Lon;

        public Entry(string key, string nameRu, double lat, double lon)
        {
            Key = key;
            NameRu = nameRu;
            Lat = lat;
            Lon = lon;
        }
    }

    /// <summary>Горно-Алтайск — основной полигон (GOR_CENTER_* по умолчанию).</summary>
    public static readonly Entry GornoAltaysk =
        new("gorno-altaysk", "Горно-Алтайск", 51.9585, 85.9602);

    /// <summary>Онгудай — село в горах (CI-прогон v0.89: 50.7907N 86.1442E).</summary>
    public static readonly Entry Onguday =
        new("onguday", "Онгудай", 50.7907, 86.1442);

    /// <summary>Сергиев Посад — Lavra-центр города (scripts/region_sergiev_posad.sh).</summary>
    public static readonly Entry SergievPosad =
        new("sergiev-posad", "Сергиев Посад", 56.310704, 38.130406);

    public static readonly List<Entry> Presets = new()
    {
        GornoAltaysk,
        Onguday,
        SergievPosad,
    };

    /// <summary>Пресет по ключу; неизвестный ключ (старый сейв, опечатка) —
    /// откат к Горно-Алтайску.</summary>
    public static Entry Find(string key) =>
        Presets.Find(e => e.Key == key) ?? GornoAltaysk;

    /// <summary>Следующий пресет по кругу (для кнопок ◀ / ▶ в меню).</summary>
    public static Entry Next(string key)
    {
        int i = Presets.FindIndex(e => e.Key == key);
        return Presets[(i + 1) % Presets.Count];
    }

    /// <summary>Предыдущий пресет по кругу.</summary>
    public static Entry Prev(string key)
    {
        int i = Presets.FindIndex(e => e.Key == key);
        return Presets[(i - 1 + Presets.Count) % Presets.Count];
    }
}
