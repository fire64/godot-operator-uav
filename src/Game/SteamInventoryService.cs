using System;
using System.Collections.Generic;
using System.Text.Json;

namespace GodotOsmRender;

/// <summary>
/// Steam Inventory (v0.98, Ф18.2): предметы синхронизируются со Steam
/// Inventory Service через промо-выдачи и расходники. Data-only ядро
/// (покрыт самотестом) + тот же принцип graceful degradation, что у
/// ачивок: без клиента выдачи копятся в steam_state.json (offline-first),
/// расходники работают из локального зеркала — игровой эффект мгновенный,
/// бэкенд вызывается best-effort.
/// Инвентарь Steam (обмен/торговля) не поддерживается сознательно:
/// предметы игры — не-NFT косметика и расходники, промо-модель.
/// </summary>
public sealed class InventoryItemDef
{
    public int DefId;        // itemdefid на Steamworks-портале (1:1 с каталогом)
    public string ApiName;   // api-имя предмета (там же идентификатор в игре)
    public string NameRu;
    public string HintRu;
    public string Kind;      // paint | decal | ammo | battery
    public string EffectId;  // id в игре: paint_camo / bomb_he / frame_fpv...
    public int EffectCount;  // сколько единиц эффекта даёт расходник
    public bool Consumable;
}

public static class InventoryCatalog
{
    public static readonly InventoryItemDef[] All =
    {
        new() { DefId = 1001, ApiName = "item_paint_camo", NameRu = "Окрас: Камуфляж",
                HintRu = "Косметика: камуфляжная ливрея (промо за 10 квестов)",
                Kind = "paint", EffectId = "paint_camo", EffectCount = 1 },
        new() { DefId = 1002, ApiName = "item_paint_gold", NameRu = "Окрас: Золотой",
                HintRu = "Косметика: золотая ливрея (промо за уровень 10)",
                Kind = "paint", EffectId = "paint_gold", EffectCount = 1 },
        new() { DefId = 1003, ApiName = "item_decal_star", NameRu = "Наклейка: Звезда",
                HintRu = "Косметика: звезда на борт (промо за уровень 5)",
                Kind = "decal", EffectId = "decal_star", EffectCount = 1 },
        new() { DefId = 1101, ApiName = "item_bomb_he_pack", NameRu = "Пакет ФАБ-100 ×3",
                HintRu = "Расходник: 3 тяжёлые бомбы в снаряжении",
                Kind = "ammo", EffectId = "bomb_he", EffectCount = 3, Consumable = true },
        new() { DefId = 1102, ApiName = "item_bomb_small_pack", NameRu = "Пакет ФАБ-мини ×8",
                HintRu = "Расходник: 8 лёгких бомб в снаряжении",
                Kind = "ammo", EffectId = "bomb_small", EffectCount = 8, Consumable = true },
        new() { DefId = 1103, ApiName = "item_smoke_pack", NameRu = "Пакет дымовых ×4",
                HintRu = "Расходник: 4 дымовые кассеты",
                Kind = "ammo", EffectId = "smoke_grenade", EffectCount = 4, Consumable = true },
        new() { DefId = 1201, ApiName = "item_battery_full", NameRu = "Аккумулятор: полный заряд",
                HintRu = "Расходник: мгновенно 100% батареи в поле",
                Kind = "battery", EffectId = "battery", EffectCount = 1, Consumable = true },
        new() { DefId = 1301, ApiName = "item_frame_fpv", NameRu = "FPV-рама «Стриж»",
                HintRu = "Расходник: одноразовый дрон-камикадзе",
                Kind = "ammo", EffectId = "frame_fpv", EffectCount = 1, Consumable = true },
    };

    public static InventoryItemDef Find(string apiName)
    {
        foreach (var d in All)
            if (d.ApiName == apiName) return d;
        return null;
    }

    public static InventoryItemDef ByDefId(int defId)
    {
        foreach (var d in All)
            if (d.DefId == defId) return d;
        return null;
    }
}

/// <summary>Эффект предмета для игровой логики (возвращает TryTake).</summary>
public struct InventoryEffect
{
    public string Kind;      // paint | decal | ammo | battery
    public string EffectId;
    public int Count;
}

/// <summary>Сервис инвентаря: зеркало (apiName → количество) с промо-выдачами
/// и расходниками, offline-очереди выдач/расходов, персистентность.
/// Все методы безопасны при null-бэкенде (режим без Steam).</summary>
public sealed class SteamInventoryService
{
    public const string FileName = "steam_inv.json";   // user:// рядом с профилем
    private readonly ISteamBackend _backend;
    private readonly Action<string> _log;
    private readonly Dictionary<string, int> _mirror = new();
    private readonly List<int> _pendingGrants = new();    // defid, не доставленные
    private readonly List<int> _pendingConsumes = new();  // defid, не подтверждённые

    public SteamInventoryService(ISteamBackend backend, Action<string> log = null)
    {
        _backend = backend;
        _log = log ?? (_ => { });
    }

    public int Count(string apiName) => _mirror.TryGetValue(apiName, out int n) ? n : 0;
    public IReadOnlyDictionary<string, int> Mirror => _mirror;

    /// <summary>Промо-выдача: один экземпляр предмета. Повтор → false
    /// (Steam promo-модель — 1 шт на игрока на itemdef).</summary>
    public bool Grant(string apiName)
    {
        var def = InventoryCatalog.Find(apiName);
        if (def == null) return false;
        if (Count(apiName) > 0) return false;
        _mirror[apiName] = 1;
        DeliverGrant(def);
        _log($"[steam-inv] выдано: {apiName} ({def.NameRu})");
        return true;
    }

    private void DeliverGrant(InventoryItemDef def)
    {
        if (_backend is { Available: true })
            try
            {
                _backend.AddPromoItem(def.DefId);
                _log($"[steam-inv] add_promo_item({def.DefId}) доставлен");
            }
            catch (Exception ex)
            {
                _log($"[steam-inv] add_promo_item отложен: {ex.Message}");
                _pendingGrants.Add(def.DefId);
            }
        else
            _pendingGrants.Add(def.DefId);
    }

    /// <summary>Расход предмета: true и эффект — если предмет есть.
    /// Расход подтверждается бэкенду (Steam ConsumeItem), при недоступности
    /// бэкенда расход идёт из зеркала (offline-first), подтверждение — в очередь.</summary>
    public bool TryTake(string apiName, out InventoryEffect fx)
    {
        fx = default;
        var def = InventoryCatalog.Find(apiName);
        if (def == null || Count(apiName) <= 0) return false;
        _mirror[apiName] = Count(apiName) - 1;
        if (_mirror[apiName] == 0) _mirror.Remove(apiName);
        if (_backend is { Available: true })
            try
            {
                _backend.ConsumeItem(def.DefId, 1);
            }
            catch (Exception ex)
            {
                _log($"[steam-inv] consume отложен: {ex.Message}");
                _pendingConsumes.Add(def.DefId);
            }
        else
            _pendingConsumes.Add(def.DefId);
        fx = new InventoryEffect
        {
            Kind = def.Kind, EffectId = def.EffectId, Count = def.EffectCount,
        };
        _log($"[steam-inv] израсходовано: {apiName} → {def.Kind}/{def.EffectId}×{def.EffectCount}");
        return true;
    }

    /// <summary>Первый расходник заданного эффекта в зеркале (для
    /// авто-применения: батарея/патроны) — null, если нет.</summary>
    public string FirstConsumableByEffect(string effectId)
    {
        foreach (var d in InventoryCatalog.All)
            if (d.Consumable && d.EffectId == effectId && Count(d.ApiName) > 0)
                return d.ApiName;
        return null;
    }

    /// <summary>Доставка отложенных выдач (после появления бэкенда).</summary>
    public int FlushPending()
    {
        if (_backend is not { Available: true }) return 0;
        int delivered = 0;
        List<int> rest = new();
        foreach (int defId in _pendingGrants)
        {
            try { _backend.AddPromoItem(defId); delivered++; }
            catch { rest.Add(defId); }
        }
        _pendingGrants.Clear();
        _pendingGrants.AddRange(rest);
        if (delivered > 0)
            _log($"[steam-inv] очередь выдач доставлена: {delivered}");
        return delivered;
    }

    // --- Персистентное состояние (входит в steam_state.json) ---------------

    private sealed class InvDto
    {
        public Dictionary<string, int> mirror { get; set; }
        public List<int> pending_grants { get; set; }
        public List<int> pending_consumes { get; set; }
    }

    public string StateJson() =>
        JsonSerializer.Serialize(new InvDto
        {
            mirror = new Dictionary<string, int>(_mirror),
            pending_grants = new List<int>(_pendingGrants),
            pending_consumes = new List<int>(_pendingConsumes),
        });

    public void LoadState(string json)
    {
        if (string.IsNullOrEmpty(json)) return;
        try
        {
            var st = JsonSerializer.Deserialize<InvDto>(json);
            if (st == null) return;
            foreach (var kv in st.mirror ?? new Dictionary<string, int>())
                if (InventoryCatalog.Find(kv.Key) != null && kv.Value > 0)
                    _mirror[kv.Key] = kv.Value;
            foreach (int id in st.pending_grants ?? new List<int>())
                if (InventoryCatalog.ByDefId(id) != null && !_pendingGrants.Contains(id))
                    _pendingGrants.Add(id);
            foreach (int id in st.pending_consumes ?? new List<int>())
                if (InventoryCatalog.ByDefId(id) != null && !_pendingConsumes.Contains(id))
                    _pendingConsumes.Add(id);
        }
        catch (Exception ex) { _log($"[steam-inv] state не прочитан: {ex.Message}"); }
    }
}
