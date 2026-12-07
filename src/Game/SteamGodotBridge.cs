using System;

namespace GodotOsmRender;

/// <summary>
/// Runtime-адаптер Steam к GodotSteam (GDExtension singleton «Steam»).
/// Проверяется в рантайме: Engine.HasSingleton("Steam") — без этой
/// GDExtension (CI, headless, релиз без Steam) bridge не создаётся и
/// SteamService живёт в offline-first режиме, игра — как раньше.
/// Все вызовы defensive (try/catch): Steam-клиент не может уронить игру.
/// Имена методов соответствуют GodotSteam 4.x (snake_case); при смене
/// версии правится только этот файл.
/// </summary>
public sealed class SteamGodotBridge : ISteamBackend
{
    private readonly Godot.GodotObject _steam;
    private readonly Action<string> _log;
    private readonly bool _inited;

    public bool Available => _inited;

    /// <summary>Найти GodotSteam-синглтон и инициализировать; null — нет
    /// расширения (не ошибка: обычный режим без Steam).</summary>
    public static SteamGodotBridge TryCreate(Action<string> log)
    {
        try
        {
            if (!Godot.Engine.HasSingleton("Steam"))
            {
                log?.Invoke("[steam] GodotSteam не найден — режим без Steam");
                return null;
            }
            var bridge = new SteamGodotBridge(
                Godot.Engine.GetSingleton("Steam"), log);
            return bridge._inited ? bridge : null;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[steam] инициализация не удалась: {ex.Message}");
            return null;
        }
    }

    private SteamGodotBridge(Godot.GodotObject steam, Action<string> log)
    {
        _steam = steam;
        _log = log ?? (_ => { });
        // steamInit(foreground): true — клиент Steam доступен
        try
        {
            var res = _steam.Call("steamInit", true);
            _inited = Godot.Variant.From(res).AsBool() ||
                      _steam.Call("isSteamRunning").AsBool();
            _log($"[steam] steamInit → {_inited}");
        }
        catch (Exception ex)
        {
            _log($"[steam] steamInit не удался: {ex.Message}");
            _inited = false;
        }
    }

    public void UnlockAchievement(string id)
    {
        try { _steam.Call("set_achievement", id); }
        catch (Exception ex) { _log($"[steam] set_achievement: {ex.Message}"); }
    }

    public void SetStatInt(string key, int value)
    {
        try { _steam.Call("set_stat_int", key, value); }
        catch (Exception ex) { _log($"[steam] set_stat_int: {ex.Message}"); }
    }

    public void SubmitLeaderboardScore(string board, int score)
    {
        // GodotSteam: upload_leaderboard_score(name, start_time, score, details)
        try { _steam.Call("upload_leaderboard_score", board, 0, score, Array.Empty<int>()); }
        catch (Exception ex) { _log($"[steam] upload_leaderboard_score: {ex.Message}"); }
    }

    public void SetRichPresence(string key, string value)
    {
        try { _steam.Call("set_rich_presence", key, value); }
        catch (Exception ex) { _log($"[steam] set_rich_presence: {ex.Message}"); }
    }

    public void CloudWrite(string fileName, byte[] data)
    {
        try { _steam.Call("fileWrite", fileName, data); }
        catch (Exception ex) { _log($"[steam] fileWrite: {ex.Message}"); }
    }

    public byte[] CloudRead(string fileName)
    {
        try
        {
            Godot.Variant v = _steam.Call("fileRead", fileName);
            return v.AsByteArray();
        }
        catch (Exception ex)
        {
            _log($"[steam] fileRead: {ex.Message}");
            return null;
        }
    }

    public void StoreStats()
    {
        try { _steam.Call("store_stats"); }
        catch (Exception ex) { _log($"[steam] store_stats: {ex.Message}"); }
    }

    // v0.98: Steam Inventory — промо-выдача и расход. Полный клиентский
    // цикл (request_inventory + item_instanceid) верифицируется на живом
    // клиенте (18.2); вызовы defensive, как весь bridge.
    public void AddPromoItem(int defId)
    {
        try { _steam.Call("add_promo_item", defId); }
        catch (Exception ex) { _log($"[steam] add_promo_item: {ex.Message}"); }
    }

    public void ConsumeItem(int defId, int count)
    {
        try { _steam.Call("consume_item", defId, count); }
        catch (Exception ex) { _log($"[steam] consume_item: {ex.Message}"); }
    }
}
