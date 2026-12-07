using System;
using System.Collections.Generic;
using System.Text.Json;

namespace GodotOsmRender;

/// <summary>
/// Steam-интеграция v0.97: ачивки, статистика, лидерборд миссий, облачные
/// сохранения, Rich Presence. Data-only ядро (без Godot — покрыт самотестом).
/// Graceful degradation: без Steam-клиента/GodotSteam игра работает как
/// раньше — разблокировки копятся в локальной очереди (steam_state.json)
/// и доставляются при первом же запуске с живым бэкендом (offline-first).
/// </summary>
public static class AchievementCatalog
{
    public sealed class Def
    {
        public string Id, NameRu, HintRu;
        public Def(string id, string nameRu, string hintRu)
        {
            Id = id; NameRu = nameRu; HintRu = hintRu;
        }
    }

    public static readonly Def[] All =
    {
        new("ach_first_flight", "Первый вылет", "Взлететь впервые"),
        new("ach_first_photo", "Глаз оператора", "Сделать первый снимок дроном"),
        new("ach_first_quest", "Контракт закрыт", "Выполнить первый квест"),
        new("ach_quest_10", "Ветеран службы", "Выполнить 10 квестов"),
        new("ach_first_combat", "Огонь на поддержку", "Выполнить первую боевую миссию"),
        new("ach_kamikaze", "Через пробоину", "Выполнить миссию FPV-камикадзе"),
        new("ach_strikes_10", "Штурмовик", "Выполнить 10 боевых сбросов"),
        new("ach_rth", "Домой самостоятельно", "Успешно приземлиться по RTH"),
        new("ach_first_crash", "Прототип списан", "Разбить дрон (один раз можно)"),
        new("ach_replay", "Режиссёр", "Посмотреть реплей GPX-трека"),
        new("ach_10km", "Дальнобойный рейс", "Пролететь суммарно 10 км"),
        new("ach_level5", "Профи", "Достичь уровня 5"),
        new("ach_rich", "Золотой запас", "Накопить 5000₽"),
    };

    public static bool IsValid(string id)
    {
        foreach (var d in All) if (d.Id == id) return true;
        return false;
    }
}

/// <summary>Итоги полётной сессии (взлёт → посадка) — источник очков
/// лидерборда. Все поля заполняет GameRoot по ходу сессии.</summary>
public struct MissionScore
{
    public int Photos, QuestsDone, QuestsFailed, Crashes, DistanceM, CombatKills;
}

public static class SteamScoring
{
    /// <summary>Очки миссии: фото 100, квест 500 (боевой ×2), дистанция
    /// 1 очко/100 м, штрафы: провал квеста −200, крушение −300, ROE −150.
    /// Детерминированная формула — одинаковый клиент и сервер.</summary>
    public static int MissionPoints(MissionScore s)
    {
        float p = s.Photos * 100f
                  + s.QuestsDone * 500f
                  + s.CombatKills * 400f
                  + s.DistanceM / 100f
                  - s.QuestsFailed * 200f
                  - s.Crashes * 300f;
        return Math.Max(0, (int)p);
    }

    /// <summary>Rich Presence: короткий статус для списка друзей.
    /// Пустой квест → «Свободный полёт»; RTH приоритетнее квеста.</summary>
    public static string PresenceText(bool landed, bool rth, string questTitle,
        int distHomeM, string viewName)
    {
        if (landed) return "На площадке (меню/ангар)";
        string task = rth ? "Возврат на базу"
            : string.IsNullOrEmpty(questTitle) ? "Свободный полёт"
            : $"Квест: {questTitle}";
        string view = string.IsNullOrEmpty(viewName) ? "" : $" · {viewName}";
        return $"{task} · {distHomeM} м от базы{view}";
    }

    /// <summary>Облачный конфликт: у Steam Remote Storage и локального файла
    /// свои метки времени. Мерж: побеждает более свежая копия; при равенстве —
    /// локальная (её мы только что сохранили). true — применить облако.</summary>
    public static bool UseCloudCopy(DateTime localUtc, DateTime cloudUtc) =>
        cloudUtc > localUtc;
}

/// <summary>Транспорт к Steam. Реализации: SteamGodotBridge (GodotSteam
/// GDExtension, живой клиент), SteamMockBackend (CI/самотест). Disabled —
/// no-op заглушка сервиса.</summary>
public interface ISteamBackend
{
    bool Available { get; }
    void UnlockAchievement(string id);
    void SetStatInt(string key, int value);
    void SubmitLeaderboardScore(string board, int score);
    void SetRichPresence(string key, string value);
    void CloudWrite(string fileName, byte[] data);
    byte[] CloudRead(string fileName);
    void StoreStats();
    // v0.98: Steam Inventory (промо-выдачи и расходники)
    void AddPromoItem(int defId);
    void ConsumeItem(int defId, int count);
}

/// <summary>Mock-бэкенд: записывает вызовы (CI-свидетельство) и хранит
/// облако в памяти. Используется при GOR_STEAM_MOCK=1.</summary>
public sealed class SteamMockBackend : ISteamBackend
{
    public readonly List<string> Calls = new();
    public readonly Dictionary<string, int> Leaderboards = new();
    public readonly Dictionary<string, byte[]> Cloud = new();
    public readonly HashSet<string> Achievements = new();

    private void Log(string s) => Calls.Add(s);

    public bool Available => true;
    public void UnlockAchievement(string id)
    {
        Achievements.Add(id);
        Log($"unlock:{id}");
    }
    public void SetStatInt(string key, int value) => Log($"stat:{key}={value}");
    public void SubmitLeaderboardScore(string board, int score)
    {
        // лидерборд — лучший результат (Steam: KeepBest)
        Leaderboards.TryGetValue(board, out int best);
        Leaderboards[board] = Math.Max(best, score);
        Log($"score:{board}={score}");
    }
    public void SetRichPresence(string key, string value) => Log($"presence:{key}={value}");
    public void CloudWrite(string fileName, byte[] data)
    {
        Cloud[fileName] = data;
        Log($"cloud_write:{fileName}({data.Length}B)");
    }
    public byte[] CloudRead(string fileName) =>
        Cloud.TryGetValue(fileName, out byte[] b) ? b : null;
    public void StoreStats() => Log("store_stats");

    public readonly Dictionary<int, int> PromoItems = new();
    public void AddPromoItem(int defId)
    {
        PromoItems.TryGetValue(defId, out int n);
        PromoItems[defId] = n + 1;
        Log($"promo:{defId}");
    }
    public void ConsumeItem(int defId, int count) => Log($"consume:{defId}x{count}");
}

/// <summary>Сервис Steam: идемпотентные ачивки с локальной очередью
/// (offline-first), буфер статистики, сабмит очков, presence, облако.
/// Все методы безопасны при любом бэкенде, включая null.</summary>
public sealed class SteamService
{
    private readonly ISteamBackend _backend;      // null → режим выключен
    private readonly Action<string> _log;
    private readonly HashSet<string> _unlocked = new();
    private readonly List<string> _pending = new();   // не доставленные unlock
    private readonly Dictionary<string, int> _stats = new();
    private bool _statsDirty;

    public string LeaderboardBoard = "mission_score";
    public const string DistanceBoard = "flight_distance_m";   // v1.00: борд дальности
    public const string StateFileName = "steam_state.json";
    public const string ProfileCloudName = "profile.json";

    public SteamService(ISteamBackend backend, Action<string> log = null)
    {
        _backend = backend;
        _log = log ?? (_ => { });
        if (backend != null)
            _log($"[steam] бэкенд: {(backend.Available ? "активен" : "доступен, init не завершён")}");
        else
            _log("[steam] Steam выключен (GOR_STEAM_OFF / GodotSteam не найден)");
    }

    /// <summary>Идемпотентная разблокировка: false — уже выдана или id не из
    /// каталога. Бэкенд недоступен → копится в очереди и доставится позже.</summary>
    public bool Achieve(string id)
    {
        if (!AchievementCatalog.IsValid(id)) return false;
        if (!_unlocked.Add(id)) return false;
        if (_backend is { Available: true })
        {
            try { _backend.UnlockAchievement(id); }
            catch (Exception ex) { _log($"[steam] unlock не доставлен ({id}): {ex.Message}"); _pending.Add(id); }
        }
        else
        {
            _pending.Add(id);
            _log($"[steam] ачивка отложена (offline): {id}");
        }
        _log($"[steam] ачивка: {id}");
        return true;
    }

    public bool IsUnlocked(string id) => _unlocked.Contains(id);
    public int UnlockedCount => _unlocked.Count;
    public int PendingCount => _pending.Count;

    /// <summary>Доставка отложенных разблокировок (после появления бэкенда).
    /// Возвращает число доставленных; недоставленные остаются в очереди.</summary>
    public int FlushPending()
    {
        if (_backend is not { Available: true } || _pending.Count == 0) return 0;
        int delivered = 0;
        List<string> rest = new();
        foreach (var id in _pending)
        {
            try
            {
                _backend.UnlockAchievement(id);
                delivered++;
            }
            catch (Exception ex)
            {
                _log($"[steam] flush не доставлен ({id}): {ex.Message}");
                rest.Add(id);
            }
        }
        _pending.Clear();
        _pending.AddRange(rest);
        if (delivered > 0)
            _log($"[steam] очередь доставлена: {delivered}/{delivered + rest.Count} ачивок");
        return delivered;
    }

    /// <summary>Статистика: абсолютное значение (фото/миссии/крушения).</summary>
    public void SetStat(string key, int value)
    {
        _stats[key] = value;
        _statsDirty = true;
        if (_backend is { Available: true })
            try { _backend.SetStatInt(key, value); }
            catch (Exception ex) { _log($"[steam] stat не доставлен ({key}): {ex.Message}"); }
    }

    /// <summary>Сброс буфера статистики в Steam (после серии обновлений).</summary>
    public void StoreStats()
    {
        if (!_statsDirty) return;
        _statsDirty = false;
        if (_backend is { Available: true })
            try { _backend.StoreStats(); } catch (Exception ex) { _log($"[steam] store_stats: {ex.Message}"); }
    }

    /// <summary>Сабмит очков миссии в лидерборд (KeepBest на стороне Steam).
    /// Возвращает очки; 0 — если очков нет (пустая сессия не сабмитится).</summary>
    public int SubmitMissionScore(MissionScore s)
    {
        int score = SteamScoring.MissionPoints(s);
        if (score <= 0) return 0;
        SubmitScore(LeaderboardBoard, score);
        _log($"[steam] очки миссии: {score} (фото {s.Photos}, квесты {s.QuestsDone}, " +
             $"{s.DistanceM} м, крушения {s.Crashes})");
        return score;
    }

    /// <summary>v1.00: общий сабмит в произвольный борд (KeepBest на стороне
    /// Steam). Возвращает счёт; 0 — пустое значение (не сабмитится).</summary>
    public int SubmitScore(string board, int score)
    {
        if (score <= 0) return 0;
        if (_backend is { Available: true })
            try { _backend.SubmitLeaderboardScore(board, score); }
            catch (Exception ex) { _log($"[steam] лидерборд {board} недоступен: {ex.Message}"); }
        return score;
    }

    /// <summary>Rich Presence (безопасно повторять — Steam дедуплицирует).</summary>
    public void SetPresence(string status)
    {
        if (_backend is { Available: true })
            try { _backend.SetRichPresence("status", status); }
            catch (Exception ex) { _log($"[steam] presence: {ex.Message}"); }
    }

    /// <summary>Облако: записать файл (например, профиль) в Remote Storage.</summary>
    public bool CloudPush(string fileName, byte[] data)
    {
        if (_backend is not { Available: true } || data == null || data.Length == 0) return false;
        try
        {
            _backend.CloudWrite(fileName, data);
            _log($"[steam] облако: {fileName} записан ({data.Length} B)");
            return true;
        }
        catch (Exception ex) { _log($"[steam] cloud_write: {ex.Message}"); return false; }
    }

    /// <summary>Облако: прочитать файл; null — нет в облаке/ошибка.</summary>
    public byte[] CloudPull(string fileName)
    {
        if (_backend is not { Available: true }) return null;
        try { return _backend.CloudRead(fileName); }
        catch (Exception ex) { _log($"[steam] cloud_read: {ex.Message}"); return null; }
    }

    // --- Персистентное состояние (steam_state.json) ------------------------

    private sealed class StateDto
    {
        public List<string> unlocked { get; set; }
        public List<string> pending { get; set; }
        public Dictionary<string, int> stats { get; set; }
    }

    /// <summary>Сериализация состояния (ачивки + очередь + статистика).</summary>
    public string StateJson() =>
        JsonSerializer.Serialize(new StateDto
        {
            unlocked = new List<string>(_unlocked),
            pending = new List<string>(_pending),
            stats = new Dictionary<string, int>(_stats),
        });

    /// <summary>Загрузка состояния; после неё — попытка доставить очередь.</summary>
    public void LoadState(string json)
    {
        if (string.IsNullOrEmpty(json)) return;
        try
        {
            var st = JsonSerializer.Deserialize<StateDto>(json);
            if (st == null) return;
            foreach (var id in st.unlocked ?? new List<string>())
                if (AchievementCatalog.IsValid(id)) _unlocked.Add(id);
            // pending в state = никогда не доставленные (бэкенд недоступен
            // в момент Achieve) — их добавляем даже если id уже в unlocked
            foreach (var id in st.pending ?? new List<string>())
                if (AchievementCatalog.IsValid(id) && !_pending.Contains(id))
                    _pending.Add(id);
            foreach (var kv in st.stats ?? new Dictionary<string, int>())
                _stats[kv.Key] = kv.Value;
        }
        catch (Exception ex) { _log($"[steam] state не прочитан: {ex.Message}"); }
    }
}
