using System;
using Godot;

namespace GodotOsmRender;

/// <summary>
/// Модель полёта квадрокоптера класса «камерный дрон» (GPS-режим, Mode 2).
/// Реалистичная, но управляемая: наклон корпуса задаёт ускорение,
/// квадратичное сопротивление и GPS-торможение при отпущенных стиках,
/// ветер сносит аппарат, батарея расходуется быстрее при агрессивном полёте.
/// Чистая C#-модель без Godot-узлов — детерминированный Step() покрывается
/// численным самотестом (GOR_SELFTEST).
/// </summary>
public sealed class DroneConfig
{
    /// <summary>Максимальный наклон в нормальном режиме (°).</summary>
    public float MaxTiltDeg = 28f;
    /// <summary>Максимальный наклон в спортивном режиме (°).</summary>
    public float MaxTiltSportDeg = 45f;
    /// <summary>Скорость набора высоты, м/с (нормальный/спортивный).</summary>
    public float MaxClimb = 5f;
    public float MaxClimbSport = 9f;
    /// <summary>Скорость снижения, м/с.</summary>
    public float MaxDescend = 4f;
    /// <summary>Скорость рыскания, °/с.</summary>
    public float YawRateDeg = 110f;
    /// <summary>Горизонтальная скорость, м/с (нормальный/спортивный).</summary>
    public float MaxSpeed = 16f;
    public float MaxSpeedSport = 27f;
    /// <summary>Быстрота реакции наклона на стик (1/с).</summary>
    public float TiltResponse = 4.5f;
    /// <summary>Быстрота реакции вертикальной скорости (1/с).</summary>
    public float VerticalResponse = 3.2f;
    /// <summary>Быстрота реакции рыскания (1/с).</summary>
    public float YawResponse = 7f;
    /// <summary>GPS-торможение при нулевых стиках (1/с).</summary>
    public float GpsBrake = 2.4f;
    /// <summary>Коэффициент квадратичного сопротивления, 1/м (по воздушной
    /// скорости относительно ветра).</summary>
    public float DragCoef = 0.020f;
    /// <summary>Базовое время полёта от 100 % до 0 % при висении, с (≈10 мин).</summary>
    public float HoverFlightSec = 600f;
    /// <summary>Множитель расхода батареи (v0.88: пропеллеры ангара, 1.0…0.76).</summary>
    public float DrainScale = 1f;

    /// <summary>Параметры с учётом апгрейдов профиля.</summary>
    public static DroneConfig FromProfile(GameProfile p)
    {
        var c = new DroneConfig();
        if (p == null) return c;
        float m = p.MotorFactor;
        c.MaxTiltDeg *= m; c.MaxTiltSportDeg *= m;
        c.MaxClimb *= m; c.MaxClimbSport *= m; c.MaxDescend *= m;
        c.MaxSpeed *= m; c.MaxSpeedSport *= m;
        c.HoverFlightSec *= p.BatteryFactor;
        c.DrainScale = p.PropDrainFactor;
        return c;
    }
}

/// <summary>Входы стиков Mode 2: левый — газ (Climb) и рыскание (Yaw),
/// правый — тангаж (Pitch, вперёд+) и крен (Roll, вправо+). Диапазон −1..1.</summary>
public struct FlightInput
{
    public float Climb, Yaw, Pitch, Roll;
    public bool Sport;

    public static readonly FlightInput Neutral = new();
}

/// <summary>Ветер: горизонтальный вектор м/с (мировые оси X/Z).</summary>
public readonly struct WindState
{
    public WindState(float vx, float vz)
    {
        Vx = vx;
        Vz = vz;
    }

    public float Vx { get; }
    public float Vz { get; }

    /// <summary>Порывы: множитель 1 + синусоиды (без ГСЧ — детерминизм).</summary>
    public WindState Gusted(float t) =>
        new(Vx * GustFactor(t), Vz * GustFactor(t));

    public float Speed => MathF.Sqrt(Vx * Vx + Vz * Vz);
    public float DirectionRad => MathF.Atan2(Vx, Vz);

    private static float GustFactor(float t) =>
        1f + 0.30f * MathF.Sin(t * 0.55f) + 0.18f * MathF.Sin(t * 1.7f + 1.3f);
}

/// <summary>Состояние дрона. Позиция/скорость — мировые координаты сцены
/// (X — восток, Y — вверх, Z — юг); yaw=0 — на север (−Z).</summary>
public sealed class DroneState
{
    public Vector3 Position = Vector3.Zero;
    public Vector3 Velocity = Vector3.Zero;      // только горизонтальная составляющая
    public float Yaw;                            // рад, += влево (RY)
    public float TiltPitch;                      // рад, + = наклон вперёд
    public float TiltRoll;                       // рад, + = крен вправо
    public float ClimbRate;                      // м/с (+ вверх)
    public float Battery = 100f;                 // %
    public float TimeSec;                        // модельное время с включения моторов
    public bool MotorsRunning = true;

    /// <summary>Единичный вектор «вперёд» по yaw (−Z, как у камеры Godot).</summary>
    public Vector3 Forward => new(-MathF.Sin(Yaw), 0f, -MathF.Cos(Yaw));

    /// <summary>Единичный вектор «вправо» по yaw.</summary>
    public Vector3 Right => new(MathF.Cos(Yaw), 0f, -MathF.Sin(Yaw));

    public float HorizontalSpeed => Velocity.Length();

    public void Reset(Vector3 pos, float yaw)
    {
        Position = pos;
        Velocity = Vector3.Zero;
        Yaw = yaw;
        TiltPitch = TiltRoll = ClimbRate = 0f;
        Battery = 100f;
        TimeSec = 0f;
        MotorsRunning = true;
    }

    /// <summary>Шаг модели. dt ≤ 0.1 (крупные шаги разбиваются вызывающим кодом
    /// для стабильности). Возвращает израсходованный заряд в %.</summary>
    public float Step(DroneConfig cfg, in FlightInput input, in WindState wind, float dt)
    {
        TimeSec += dt;
        float g = 9.81f;

        if (!MotorsRunning)
        {
            // Моторы отключены (батарея 0): свободное падение с ограничением скорости.
            ClimbRate = MathF.Max(ClimbRate - g * dt, -12f);
            Position += new Vector3(Velocity.X, ClimbRate, Velocity.Z) * dt;
            Velocity *= 1f - MathF.Min(1f, 0.6f * dt);
            TiltPitch = 0f;
            TiltRoll = 0f;
            return 0f;
        }

        float maxTilt = (input.Sport ? cfg.MaxTiltSportDeg : cfg.MaxTiltDeg) * MathF.PI / 180f;
        float maxSpeed = input.Sport ? cfg.MaxSpeedSport : cfg.MaxSpeed;
        float maxClimb = input.Sport ? cfg.MaxClimbSport : cfg.MaxClimb;

        // --- Наклон корпуса к целевым значениям ---
        float pitchT = Clamp1(input.Pitch) * maxTilt;
        float rollT = Clamp1(input.Roll) * maxTilt;
        float k = 1f - MathF.Exp(-cfg.TiltResponse * dt);
        TiltPitch += (pitchT - TiltPitch) * k;
        TiltRoll += (rollT - TiltRoll) * k;

        // --- Ускорение от наклона (модель «тяга ⊥ диску») ---
        float aFwd = g * MathF.Tan(TiltPitch);
        float aRight = g * MathF.Tan(TiltRoll);
        Vector3 accel = Forward * aFwd + Right * aRight;

        // --- Сопротивление по ВОЗДУШНОЙ скорости (v − ветер): ветер
        // мешает полёту против ветра, помогает по ветру; при висении
        // GPS-удержание почти полностью гасит дрейф (как у реальных дронов)
        Vector3 rel = new Vector3(Velocity.X - wind.Vx, 0f, Velocity.Z - wind.Vz);
        float relSpeed = rel.Length();
        if (relSpeed > 0.01f)
            accel -= rel * (cfg.DragCoef * relSpeed);

        // --- GPS-торможение при нулевых стиках ---
        if (MathF.Abs(input.Pitch) < 0.05f && MathF.Abs(input.Roll) < 0.05f)
        {
            float brake = MathF.Min(cfg.GpsBrake * dt, 1f);
            Velocity -= Velocity * brake;
        }

        Velocity += accel * dt;

        // Ограничение горизонтальной скорости
        if (Velocity.Length() > maxSpeed)
            Velocity = Velocity.Normalized() * maxSpeed;

        // --- Вертикальная скорость: команда сглаживается ---
        float climbCmd = Clamp1(input.Climb);
        float targetClimb = climbCmd >= 0f
            ? climbCmd * maxClimb
            : climbCmd * cfg.MaxDescend;
        ClimbRate += (targetClimb - ClimbRate)
                     * (1f - MathF.Exp(-cfg.VerticalResponse * dt));

        // --- Рыскание ---
        float yawRate = Clamp1(input.Yaw) * cfg.YawRateDeg * MathF.PI / 180f;
        Yaw += yawRate * dt;

        // --- Интеграция ---
        Position += new Vector3(Velocity.X, ClimbRate, Velocity.Z) * dt;

        // --- Батарея: базовый расход на висение + надбавки за режим ---
        float speedFrac = Velocity.Length() / MathF.Max(1f, cfg.MaxSpeed);
        float drain = 100f / cfg.HoverFlightSec
                      * (1f + 0.9f * MathF.Abs(climbCmd)
                           + 0.6f * speedFrac * speedFrac
                           + 0.3f * MathF.Min(1.5f, wind.Speed / 15f))
                      * cfg.DrainScale;
        Battery = MathF.Max(0f, Battery - drain * dt);
        return drain * dt;
    }

    private static float Clamp1(float v) => Math.Clamp(v, -1f, 1f);
}

/// <summary>Генератор ветра: постоянное направление с порывами (детерминированный).
/// Сила задаётся квестом/погодой, направление — seed-ом.</summary>
public sealed class WindModel
{
    private readonly float _baseSpeed;
    private readonly float _dirRad;
    private readonly float _phase;

    public WindModel(float baseSpeed, float dirRad, float phase)
    {
        _baseSpeed = baseSpeed;
        _dirRad = dirRad;
        _phase = phase;
    }

    public float BaseSpeed => _baseSpeed;

    /// <summary>Множитель порыва в момент t (v0.88: публичен для звука —
    /// gust-слой громкости дышит вместе с ветром модели).</summary>
    public float GustFactor(float t) =>
        1f + 0.30f * MathF.Sin(t * 0.55f + _phase)
            + 0.18f * MathF.Sin(t * 1.7f + _phase * 2.1f);

    public WindState Sample(float t)
    {
        float s = _baseSpeed * (1f + 0.30f * MathF.Sin(t * 0.55f + _phase)
                                    + 0.18f * MathF.Sin(t * 1.7f + _phase * 2.1f));
        return new WindState(MathF.Sin(_dirRad) * s, MathF.Cos(_dirRad) * s);
    }
}
