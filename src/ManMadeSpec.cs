using System;
using System.Collections.Generic;
using Godot;

/// <summary>
/// Параметры портовых и промышленных man_made/power объектов
/// (v0.14, Фаза 2 дорожной карты: пирсы на сваях, волноломы, танки,
/// силосы, конвейеры, трубопроводы, подстанции).
/// </summary>
public static class ManMadeSpec
{
    // --- пирсы (настил на сваях) ---
    public const float PierLift = 1.2f;        // палуба над уровнем воды
    public const float PierThickness = 0.35f;  // толщина настила
    public const float PierPileStep = 6f;      // шаг свай
    public const float PierPileR = 0.18f;      // радиус сваи

    // --- волноломы / буны / дамбы (каменная наброска) ---
    public const float RiprapCrestHalf = 1.2f;
    public const float RiprapBaseHalf = 2.6f;
    public const float RiprapCrestRise = 0.6f; // гребень над уровнем воды

    // --- галерея конвейера ---
    public const float ConveyorLift = 3.0f;
    public const float ConveyorHeight = 1.4f;
    public const float ConveyorHalf = 1.4f;
    public const float ConveyorPostStep = 12f;

    // --- наземный трубопровод ---
    public const float PipelineLift = 1.0f;
    public const float PipelineHeight = 0.55f;
    public const float PipelineHalf = 0.3f;
    public const float PipelinePostStep = 8f;

    // --- ёмкости ---
    public const float TankDefaultH = 10f;
    public const float SiloDefaultH = 16f;

    // --- ЛЭП ---
    public const float PowerPoleStep = 50f;
    public const float PowerPoleH = 12f;

    /// <summary>Высота из тега height=* ("12", "12 м", "12,5"); def —
    /// если тега нет или он не разбирается.</summary>
    public static float ParseHeight(Dictionary<string, string> tags, float def)
    {
        if (tags.TryGetValue("height", out string h))
        {
            string num = h.Split(' ')[0].Replace(',', '.');
            if (float.TryParse(num,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out float v) && v > 0.5f && v < 300f)
                return v;
        }
        return def;
    }
}
