using System;
using System.Collections.Generic;

/// <summary>
/// v0.98 (17.3): пространственный индекс footprint-ов зданий для пешеходов
/// (GOR_PED раньше ходил сквозь стены). Data-only: заполнение — из
/// OsmMeshBuilder.BuildBuilding (bbox внешнего кольца), запросы — из
/// LivingCity.StepPedestrians (разворот у стены) и фильтра hangout-точек.
/// Сетка 24 м + расширение на радиус пешехода; каждый кадр пешеход делает
/// один запрос в свою ячейку (9 соседей) — дёшево.
/// </summary>
public static class PedObstacles
{
    private const float Cell = 24f;

    private static readonly List<(float MinX, float MinZ, float MaxX, float MaxZ)>
        Boxes = new();
    private static readonly Dictionary<(int, int), List<int>> Grid = new();

    public static int Count => Boxes.Count;

    /// <summary>Сброс перед сборкой нового мира (LivingCityNode.Init).</summary>
    public static void Reset()
    {
        Boxes.Clear();
        Grid.Clear();
    }

    public static void AddBox(float minX, float minZ, float maxX, float maxZ)
    {
        if (minX > maxX || minZ > maxZ) return;
        int idx = Boxes.Count;
        Boxes.Add((minX, minZ, maxX, maxZ));
        int cx0 = (int)MathF.Floor(minX / Cell), cx1 = (int)MathF.Floor(maxX / Cell);
        int cz0 = (int)MathF.Floor(minZ / Cell), cz1 = (int)MathF.Floor(maxZ / Cell);
        for (int cx = cx0; cx <= cx1; cx++)
            for (int cz = cz0; cz <= cz1; cz++)
            {
                var key = (cx, cz);
                if (!Grid.TryGetValue(key, out List<int> list))
                    Grid[key] = list = new List<int>();
                list.Add(idx);
            }
    }

    /// <summary>Занята ли точка: пересечение окружности радиуса r с bbox
    /// (bbox расширяется на r — консервативно, для пешехода r ≈ 0.55 м).</summary>
    public static bool Blocked(float x, float z, float r = 0.55f)
    {
        int cx = (int)MathF.Floor(x / Cell), cz = (int)MathF.Floor(z / Cell);
        for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
            {
                if (!Grid.TryGetValue((cx + dx, cz + dz), out List<int> list))
                    continue;
                foreach (int i in list)
                {
                    var (minX, minZ, maxX, maxZ) = Boxes[i];
                    if (x >= minX - r && x <= maxX + r &&
                        z >= minZ - r && z <= maxZ + r)
                        return true;
                }
            }
        return false;
    }
}
