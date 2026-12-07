using System.Threading;

/// <summary>
/// v0.98.1 (Ф19.1): эпоха жизни мира для фоновых задач стриминга.
/// Проблема: «НАЧАТЬ ПОЛЁТ» со сменой локации делает ReloadCurrentScene —
/// старая сцена (Main, ноды тайлов) освобождается, а задачи
/// LoadStreamTileAsyncBg, висевшие на await (сеть/кеш/WaitFrames),
/// просыпаются на освобождённых объектах → ObjectDisposedException
/// («[stream] OSM тайла ... пропущен», краш отладчика).
/// Решение: каждая сессия Main берёт уникальную эпоху при старте
/// (_Ready) и захватывает её в задачи; на каждой границе await-фазы
/// задача проверяет StreamLifetime.Alive(epoch) — не совпало →
/// корректный откат (root.QueueFree, если жив) и null вместо пуша
/// в мёртвое дерево. Data-only — покрыт самотестом.
/// </summary>
public static class StreamLifetime
{
    private static long _current;

    /// <summary>Новая эпоха (при создании мира/сессии Main). Монотонно растёт.</summary>
    public static long Next() => Interlocked.Increment(ref _current);

    /// <summary>Жива ли задача с эпохой <paramref name="epoch"/>: true только
    /// для самой свежей (после reload старые эпохи мертвы).</summary>
    public static bool Alive(long epoch) => epoch == Volatile.Read(ref _current);

    /// <summary>Текущая эпоха (для самотеста и диагностики).</summary>
    public static long Current => Volatile.Read(ref _current);
}
