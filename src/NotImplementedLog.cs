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

    /// <summary>v0.59.0: теги точечных объектов (узлов), игнорируемые
    /// значения которых собираются в notimplemented.txt (запрос
    /// пользователя: работа-список неподдерживаемых типов точечных
    /// объектов).</summary>
    internal static readonly string[] PointTagList =
    {
        "attraction", "advertising", "information", "playground",
        "cemetery", "natural", "man_made", "memorial", "power",
        "emergency", "amenity", "highway", "traffic_calming", "railway",
        "barrier", "shop", "place", "office", "public_transport",
        "noexit", "entrance", "artwork_type", "historic", "tourism",
        "leisure", "traffic_sign", "xmas:feature",
    };

    /// <summary>
    /// v0.59.0: игнорируемые значения тегов точечного объекта (узла).
    /// Для каждого тега из PointTagList, присутствующего на узле, значение
    /// попадает в журнал, если рендер его не использует. «Используется» —
    /// значение входит в набор поддерживаемых (геометрия POI/барьера или
    /// подпись при наличии name) либо покрыт контекст: memorial — только
    /// при historic=memorial|monument (иначе узел не рендерится),
    /// artwork_type — только при tourism=artwork. v0.60 (заявка №8,
    /// партия city_point_props_v8 + код-маппинги): barrier
    /// sliding_beam/wicket_gate/entrance/chain, power tower/pole,
    /// railway switch/milestone/stop/crossing/station, public_transport
    /// platform/stop_position/station, information board, amenity
    /// payment_terminal/charging_station/parcel_locker, emergency
    /// fire_hose/fire_extinguisher, natural shrub, playground standalone,
    /// place suburb/quarter/neighbourhood (с name), traffic_sign=maxspeed,
    /// xmas:feature=tree. shop/office — только с name; cemetery/noexit —
    /// геометрии нет, любое значение игнорируется.
    /// </summary>
    public static void LogIgnoredPointTags(
        System.Collections.Generic.Dictionary<string, string> tags, long id)
    {
        Begin("node " + id);
        bool hasName = tags.TryGetValue("name", out string nm) &&
            !string.IsNullOrWhiteSpace(nm);
        string hist = tags.GetValueOrDefault("historic");
        bool memCtx = hist is "memorial" or "monument";
        bool artCtx = tags.GetValueOrDefault("tourism") == "artwork";

        foreach (string tag in PointTagList)
        {
            if (!tags.TryGetValue(tag, out string v) ||
                string.IsNullOrWhiteSpace(v)) continue;
            v = v.Trim().ToLowerInvariant();
            bool used = tag switch
            {
                // v0.67 (Ф15.5): planter — клумба; kerb на узлах — шум
                // разметки кромки (way-кербы рендерятся с v0.51)
                "barrier" => v is "gate" or "lift_gate" or "bollard"
                    or "cycle_barrier" or "block" or "turnstile"
                    or "sliding_beam" or "wicket_gate" or "entrance"
                    or "chain" or "swing_gate" or "sliding_gate"
                    or "planter" or "kerb" or "metal_detector" or "sally_port",
                "traffic_calming" => v is "bump" or "hump" or "cushion"
                    or "table" or "chicane" or "dip" or "rumble_strip",
                "man_made" => v is "mast" or "crane" or "column"
                    or "flagpole" or "chimney" or "tower" or "lighthouse"
                    or "antenna" or "beacon" or "storage_tank"
                    or "water_tower" or "surveillance" or "street_cabinet"
                    or "cross" or "ventilation_shaft" or "video_wall"
                    or "manhole" or "advertising"
                    // Ф16.4/WP-D: колодец/голубятня/звонница/метео-будка
                    or "water_well" or "dovecote" or "campanile"
                    or "weather_station" or "monitoring_station",
                // transformer/substation — короб; tower/pole — опоры ЛЭП
                // (v0.60); catenary_mast — контактная сеть (v0.61).
                "power" => v is "transformer" or "substation"
                    or "tower" or "pole" or "catenary_mast",
                // tree — дерево; shrub — куст (v0.60); peak — подпись
                // вершины (нужно name); stone — валун (v0.67)
                "natural" => v is "tree" or "shrub" or "stone" or "tree_stump" or "earth_bank" or "shrubbery"
                    || (v == "peak" && hasName),
                "highway" => v is "crossing" or "street_lamp" or "bus_stop"
                    or "traffic_signals" or "give_way" or "stop"
                    or "speed_camera" or "traffic_mirror"
                    // v0.67 (Ф15.5): лифтовой павильон
                    or "elevator",
                "railway" => v is "level_crossing" or "buffer_stop" or "halt" or "derail"
                    or "subway_entrance" or "train_station_entrance"
                    or "switch" or "milestone" or "stop" or "crossing"
                    or "railway_crossing" or "tram_stop" or "signal"
                    or "tram_crossing" or "tram_level_crossing"
                    // v0.67 (Ф15.5): узловая платформа — бетонная площадка
                    or "platform"
                    || (v == "station" && hasName),
                "advertising" => v is "column" or "totem" or "billboard"
                    or "screen" or "poster_box" or "board",
                "attraction" => v == "amusement_ride",
                "information" => v is "guidepost" or "map" or "board",
                "emergency" => v is "fire_hydrant" or "water_tank"
                    or "lifeguard" or "life_ring" or "fire_hose"
                    or "fire_extinguisher" or "phone" or "water_rescue"
                    or "fire_service_inlet" or "ambulance_station" or "emergency_ward_entrance",
                "amenity" => v is "bench" or "lounger" or "waste_basket"
                    or "fountain" or "bbq" or "bicycle_parking"
                    or "binoculars" or "chair" or "drinking_water"
                    or "post_box" or "toilets" or "waste_disposal"
                    or "vending_machine" or "ice_cream" or "cafe"
                    or "shelter" or "atm" or "taxi" or "smoking_area"
                    or "bicycle_rental" or "weighbridge" or "shower"
                    or "parking" or "parking_entrance"
                    // v0.60 (заявка №8): терминал/зарядка/постамат
                    or "payment_terminal" or "charging_station"
                    or "parcel_locker"
                    // v0.61 (заявка №9): переработка/валидатор/часы/
                    // парковка самокатов/АЗС
                    or "recycling" or "ticket_validator" or "clock"
                    or "kick-scooter_parking" or "fuel"
                    // v0.67 (Ф15.5): причальный павильон парома
                    // (без name тоже рендерится — павильон остановки)
                    or "ferry_terminal"
                    // Ф16.4/WP-A: мини-инфраструктура улицы
                    or "car_wash" or "bicycle_repair_station"
                    or "security_booth" or "luggage_locker"
                    or "luggage_lockers" or "telephone" or "photo_booth"
                    or "compressed_air" or "grit_bin" or "money_transfer"
                    // подписи названий (POI-лейблы)
                    || hasName && v is "cafe" or "restaurant" or "fast_food"
                    or "bar" or "pub" or "bank" or "ferry_terminal"
                    or "bus_station" or "marketplace" or "pharmacy"
                    or "hospital" or "clinic" or "place_of_worship"
                    or "police" or "fire_station" or "library" or "theatre"
                    or "cinema" or "nightclub" or "boat_rental" or "doctors",
                "leisure" => v is "outdoor_seating" or "slipway"
                    or "playground" or "fitness_station" or "picnic_table"
                    or "bandstand"
                    // Ф16.4/WP-D: баня, автокемпинг
                    or "sauna" or "caravan_site"
                    // подписи названий (POI-лейблы)
                    || hasName && v is "beach_resort" or "fitness_centre"
                    or "sports_centre" or "water_park" or "stadium"
                    or "marina" or "swimming_pool",
                // v0.67 (Ф15.5): historic=stone — памятный камень (валун);
                // Ф16.4/WP-D: tomb/obelisk — надгробия и обелиск моделями
                "historic" => v is "memorial" or "monument"
                    or "wayside_cross" or "stone" or "tomb" or "obelisk"
                    || hasName,
                "tourism" => v is "hotel" or "guest_house" or "hostel"
                    or "artwork" or "attraction" or "information"
                    or "viewpoint" || hasName,
                // Ф16.4/WP-A: узлы shop=* рендерятся киосками/ПВЗ всегда
                // (без имени — тоже геометрия); office — только подпись.
                "office" => hasName,
                "shop" => true,
                "place" => hasName && v is "city" or "town" or "village"
                    or "square" or "suburb" or "quarter" or "neighbourhood",
                // дверь/якорь адресной таблички — любое значение.
                "entrance" => true,
                // v0.60: инвентарь площадок standalone (узел = предмет).
                "playground" => true,
                // контекстный тег: используется только с historic-носителем.
                "memorial" => memCtx,
                "artwork_type" => artCtx,
                // остановки МТС: platform/stop_position — геометрия;
                // station — подпись названия (нужно name).
                "public_transport" => v is "platform" or "stop_position"
                    || (v == "station" && hasName),
                // знак ограничения скорости — модель (v0.60).
                "traffic_sign" => v == "maxspeed",
                // новогодняя ёлка (v0.60).
                "xmas:feature" => v == "tree",
                // геометрии на узлах нет вовсе.
                "cemetery" or "noexit" => false,
                _ => false,
            };
            if (!used) Note(tag, v);
        }
        End();
    }

    /// <summary>Самтест: есть ли запись (категория, значение).</summary>
    internal static bool Has(string cat, string value) =>
        Items.ContainsKey(cat + "|" + value.Trim().ToLowerInvariant());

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
        // v0.59.0: строки «тег | значение» на точечных объектах — значения
        // тегов узлов, которые рендер игнорирует (список PointTagList).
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
