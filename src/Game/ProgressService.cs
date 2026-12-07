using System;
using System.Collections.Generic;
using System.Globalization;

namespace GodotOsmRender;

/// <summary>
/// Служба прогресса пилота v1.00 (data-only, покрыта самотестом):
/// каталог лидербордов, строки статистики из профиля и запись личных
/// рекордов. Ачивки — AchievementCatalog (SteamService.cs), разблокировки
/// персистятся в GameProfile.Achievements, рекорды — LeaderboardBest.
/// Онлайн-лидерборд требует Steam-клиент; без него экран честно
/// показывает личные рекорды и последнюю сессию.
/// </summary>
public static class ProgressService
{
    /// <summary>Лидерборд: id = борд в Steam/моке, Unit — единица строки
    /// значения (очки/метры). Каждому — человекочитаемое описание.</summary>
    public sealed class BoardDef
    {
        public string Id, Label, Unit, Hint;
        public BoardDef(string id, string label, string unit, string hint)
        {
            Id = id; Label = label; Unit = unit; Hint = hint;
        }
    }

    public static readonly BoardDef[] Boards =
    {
        new("mission_score", "Очки миссии", "очк.",
            "Фото 100 · квест 500 (боевой ×2) · поражение 400 · 1 очк/100 м · штрафы: провал −200, крушение −300"),
        new("flight_distance_m", "Дальность полёта", "м",
            "Суммарный путь дрона за одну сессию (взлёт → посадка)"),
    };

    public static bool IsValidBoard(string id)
    {
        foreach (var b in Boards) if (b.Id == id) return true;
        return false;
    }

    public static string BoardLabel(string id)
    {
        foreach (var b in Boards) if (b.Id == id) return b.Label;
        return id;
    }

    /// <summary>Записать результат сессии: личный рекорд обновляется только
    /// если лучше прежнего (KeepBest — как на стороне Steam). Возвращает
    /// true — установлен новый рекорд.</summary>
    public static bool RecordScore(GameProfile p, string boardId, int score)
    {
        if (!IsValidBoard(boardId) || score <= 0) return false;
        p.LeaderboardBest.TryGetValue(boardId, out int best);
        if (score <= best) return false;
        p.LeaderboardBest[boardId] = score;
        return true;
    }

    public static int BestScore(GameProfile p, string boardId)
    {
        p.LeaderboardBest.TryGetValue(boardId, out int best);
        return best;
    }

    /// <summary>Строка статистики: (подпись, значение, примечание).</summary>
    public sealed class Row
    {
        public string Label, Value, Note;
        public Row(string label, string value, string note = "")
        {
            Label = label; Value = value; Note = note;
        }
    }

    /// <summary>Все показатели профиля одним списком (экран «Статистика»).
    /// Только реальные поля профиля — без выдуманных данных.</summary>
    public static List<Row> StatRows(GameProfile p)
    {
        int quests = p.MissionsDone + p.QuestsFailed;
        double success = quests > 0 ? 100.0 * p.MissionsDone / quests : 0.0;
        return new List<Row>
        {
            new("Уровень пилота", p.Level.ToString(),
                $"{p.Xp} XP · до следующего {GameProfile.XpToNext(p.Xp)} XP"),
            new("Деньги", $"{p.Money:N0} ₽", "баланс счёта оператора"),
            new("Выполнено квестов", p.MissionsDone.ToString(),
                $"провалов {p.QuestsFailed} · успешность {success:F0} %"),
            new("Боевых миссий", p.CombatMissionsDone.ToString(),
                $"сбросов/огонь: {p.StrikesTotal} · нарушений ROE: {p.RoeViolations}"),
            new("Снимков сделано", p.PhotosTotal.ToString(), "за всю службу"),
            new("Налёт", $"{p.DistanceKm:F1} км", "суммарно по всем сессиям"),
            new("Крушений", p.Crashes.ToString(), "полный ремонт после каждого"),
            new("Репутация", $"{p.Reputation}/100", p.ReputationLabel),
            new("Ангар", HangarCatalog.SummaryText(p), "текущая комплектация"),
        };
    }
}
