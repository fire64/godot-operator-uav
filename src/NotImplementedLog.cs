using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

/// <summary>
/// Лог неподдержанного: материалы/цвета/формы крыш, типы заборов, покрытия
/// дорог и прочее, что пришло из OSM, но не реализовано рендером.
/// После прогона пишется в notimplemented.txt (рядом со скриншотами) —
/// по файлу дорабатываем конвертеры (пользователь присылает его периодически).
/// </summary>
public static class NotImplementedLog
{
    private sealed class Item
    {
        public string Cat, Value, Example;
        public int Count;
    }

    private static readonly Dictionary<string, Item> Items = new();
    private static readonly List<string> SkipLines = new();
    private static string _context = "";   // текущий объект ("way 123")

    /// <summary>Контекст (osm-объект) для последующих Note/Skip.</summary>
    public static void Begin(string context) => _context = context;
    public static void End() => _context = "";

    /// <summary>Неизвестное значение категории; агрегируется по (категория, значение).</summary>
    public static void Note(string cat, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        value = value.Trim().ToLowerInvariant();
        string key = cat + "|" + value;
        if (!Items.TryGetValue(key, out Item it))
            Items[key] = it = new Item { Cat = cat, Value = value, Example = _context };
        it.Count++;
    }

    /// <summary>Скипнутый объект с причиной — построчно (лимит в файле).</summary>
    public static void Skip(string reason)
    {
        SkipLines.Add(reason + (_context.Length > 0 ? " [" + _context + "]" : ""));
    }

    /// <summary>Записывает файл (создаётся всегда); возвращает число записей.</summary>
    public static int WriteTo(string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# notimplemented.txt — что рендер ещё не поддерживает");
        sb.AppendLine("# " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm") + " UTC");
        sb.AppendLine();
        sb.AppendLine("## Неизвестные значения: категория | значение | объектов | пример OSM");
        foreach (Item it in Items.Values.OrderByDescending(i => i.Count).ThenBy(i => i.Cat))
            sb.AppendLine($"{it.Cat} | {it.Value} | {it.Count} | {it.Example}");
        sb.AppendLine();
        sb.AppendLine("## Скипнутые объекты: причина [объект]");
        int shown = Math.Min(SkipLines.Count, 4000);
        for (int i = 0; i < shown; i++) sb.AppendLine(SkipLines[i]);
        if (SkipLines.Count > shown)
            sb.AppendLine($"# ... и ещё {SkipLines.Count - shown} строк");
        File.WriteAllText(path, sb.ToString());
        return Items.Count + SkipLines.Count;
    }

    public static void Reset()
    {
        Items.Clear();
        SkipLines.Clear();
        _context = "";
    }
}
