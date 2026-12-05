using Godot;
using System;
using System.Collections.Generic;

namespace GodotOsmRender;

/// <summary>
/// Узел БПЛА: процедурная модель квадрокоптера (без внешних ассетов),
/// интеграция DronePhysics, коллизии с рельефом и зданиями, подвесная
/// камера (gimbal) с FPV-камерой, аккумулятор, автовозврат (RTH).
/// Управление задаётся FlightInput (клавиатура/мышь) либо автопилотом —
/// он же используется для RTH и GOR_GAME_AUTO (проверяемый headless-режим).
/// </summary>
public partial class DroneController : Node3D
{
    public DroneConfig Config;
    public DroneState State = new();
    public WindModel Wind;
    public WorldCollision Collision;
    public Func<float, float, float> GroundAt;

    /// <summary>Точка старта/возврата (площадка оператора).</summary>
    public Vector3 HomePos;

    public bool Landed = true;
    public bool Crashed;

    public event Action<Vector3, float> CrashHappened; // позиция, сила удара
    public event Action Landed2;                       // мягкая посадка
    public event Action TookOff;

    /// <summary>Угол подвеса камеры, ° (−90 вниз … +25 вверх).</summary>
    public float GimbalPitch = -15f;

    private Camera3D _fpv;
    private Node3D _gimbal;
    private Node3D[] _rotors;
    private float _rotorAngle;
    private FlightInput _lastInput;
    private bool _rth;
    private float _lowBatteryRthDone;

    // v0.88: материалы/узлы для ангарной кастомизации
    private StandardMaterial3D _paintMat, _accentMat, _gimbalMat, _bladeMat;
    private MeshInstance3D _batteryMesh, _gimbalBall;
    private readonly List<MeshInstance3D> _blades = new();
    private Node3D _decalRoot;

    public bool RthActive => _rth;
    public Camera3D FpvCamera => _fpv;

    // --- Построение модели --------------------------------------------------

    public override void _Ready()
    {
        Config ??= new DroneConfig();
        State ??= new DroneState();

        // Материалы хранятся в полях — ангар перекрашивает их на живую
        _paintMat = new StandardMaterial3D { AlbedoColor = new Color(0.16f, 0.18f, 0.22f) };
        _accentMat = new StandardMaterial3D { AlbedoColor = new Color(0.35f, 0.55f, 0.75f) };
        var darkMat = new StandardMaterial3D { AlbedoColor = new Color(0.08f, 0.09f, 0.11f) };
        var batteryMat = new StandardMaterial3D { AlbedoColor = new Color(0.10f, 0.11f, 0.13f) };
        _gimbalMat = new StandardMaterial3D { AlbedoColor = new Color(0.08f, 0.09f, 0.11f) };
        _bladeMat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.10f, 0.10f, 0.12f, 0.85f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        };
        var ledRed = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.9f, 0.1f, 0.1f),
            EmissionEnabled = true,
            Emission = new Color(0.8f, 0.05f, 0.05f),
        };
        var ledGreen = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.1f, 0.9f, 0.2f),
            EmissionEnabled = true,
            Emission = new Color(0.05f, 0.7f, 0.1f),
        };

        // Корпус
        AddChild(new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.36f, 0.14f, 0.52f) },
            MaterialOverride = _paintMat,
        });
        // Батарея-глыба сверху (масштабируется тиром батареи)
        _batteryMesh = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.22f, 0.10f, 0.30f) },
            Position = new Vector3(0f, 0.11f, 0.04f),
            MaterialOverride = batteryMat,
        };
        AddChild(_batteryMesh);

        // Лучи с моторами и винтами: NW/NE/SE/SW (перед — −Z)
        var dirs = new (float x, float z, bool front)[]
        {
            (-1, -1, true), (1, -1, true), (1, 1, false), (-1, 1, false),
        };
        _rotors = new Node3D[dirs.Length];
        for (int i = 0; i < dirs.Length; i++)
        {
            var (dx, dz, front) = dirs[i];
            var armPos = new Vector3(dx * 0.26f, 0f, dz * 0.26f);
            AddChild(new MeshInstance3D
            {
                Mesh = new BoxMesh { Size = new Vector3(0.30f, 0.04f, 0.05f) },
                Position = armPos,
                RotationDegrees = new Vector3(0, MathF.Atan2(dx, dz) * 180f / MathF.PI, 0),
                MaterialOverride = _paintMat,
            });
            AddChild(new MeshInstance3D
            {
                Mesh = new CylinderMesh
                {
                    TopRadius = 0.045f, BottomRadius = 0.05f, Height = 0.09f,
                },
                Position = armPos + new Vector3(0f, 0.07f, 0f),
                MaterialOverride = _accentMat,
            });
            var rotor = new Node3D { Position = armPos + new Vector3(0f, 0.13f, 0f) };
            for (int b = 0; b < 2; b++)
            {
                var blade = new MeshInstance3D
                {
                    Mesh = new BoxMesh { Size = new Vector3(0.34f, 0.008f, 0.035f) },
                    RotationDegrees = new Vector3(0, b * 90f, 0),
                    MaterialOverride = _bladeMat,
                };
                rotor.AddChild(blade);
                _blades.Add(blade);
            }
            AddChild(rotor);
            _rotors[i] = rotor;
            // LED: перед — зелёный, зад — красный
            AddChild(new MeshInstance3D
            {
                Mesh = new SphereMesh { Radius = 0.025f, Height = 0.05f },
                Position = armPos + new Vector3(0f, -0.06f, 0f),
                MaterialOverride = front ? ledGreen : ledRed,
            });
        }

        // Опоры-лыжи
        foreach (float sx in new[] { -1f, 1f })
        {
            AddChild(new MeshInstance3D
            {
                Mesh = new BoxMesh { Size = new Vector3(0.03f, 0.03f, 0.42f) },
                Position = new Vector3(sx * 0.16f, -0.16f, 0f),
                MaterialOverride = darkMat,
            });
            AddChild(new MeshInstance3D
            {
                Mesh = new BoxMesh { Size = new Vector3(0.03f, 0.14f, 0.03f) },
                Position = new Vector3(sx * 0.16f, -0.08f, 0f),
                MaterialOverride = darkMat,
            });
        }

        // Подвес: узел с камерой (наклон по X)
        _gimbal = new Node3D { Position = new Vector3(0f, -0.06f, -0.26f) };
        _gimbalBall = new MeshInstance3D
        {
            Mesh = new SphereMesh { Radius = 0.055f, Height = 0.11f },
            MaterialOverride = _gimbalMat,
        };
        _gimbal.AddChild(_gimbalBall);
        _fpv = new Camera3D
        {
            Fov = 78f,
            Near = 0.3f,
            Far = 12000f,
            Position = new Vector3(0f, 0f, -0.07f),
        };
        _gimbal.AddChild(_fpv);
        AddChild(_gimbal);
        ApplyGimbal();

        // v0.88: контейнер наклеек (пересобирается ангаром)
        _decalRoot = new Node3D { Name = "decals" };
        AddChild(_decalRoot);
    }

    // --- Ангарная кастомизация (v0.88) --------------------------------------

    /// <summary>Применить к модели окраску, запчасти и наклейки профиля.</summary>
    public void ApplyHangarLook(GameProfile p)
    {
        if (p == null || _paintMat == null) return;
        SetPaint(HangarCatalog.PaintColor(p.Paint), HangarCatalog.PaintAccent(p.Paint));
        SetBatteryVisual(p.BatteryTier);
        SetPropsVisual(p.PropTier);
        SetCameraVisual(p.CameraTier);
        ApplyDecals(p.Decals.ToArray());
    }

    /// <summary>Перекрасить корпус и акценты (моторные кольца).</summary>
    public void SetPaint(Color body, Color accent)
    {
        if (_paintMat != null) _paintMat.AlbedoColor = body;
        if (_accentMat != null) _accentMat.AlbedoColor = accent;
    }

    /// <summary>Тир батареи → размер глыбы на корпусе.</summary>
    public void SetBatteryVisual(int tier)
    {
        if (_batteryMesh == null) return;
        tier = Math.Clamp(tier, 0, 3);
        _batteryMesh.Scale = new Vector3(1f + 0.09f * tier, 1f + 0.14f * tier, 1f + 0.09f * tier);
    }

    /// <summary>Тир пропеллеров → темнее/чуть крупнее лопасти.</summary>
    public void SetPropsVisual(int tier)
    {
        if (_bladeMat == null) return;
        tier = Math.Clamp(tier, 0, 3);
        _bladeMat.AlbedoColor = tier == 0
            ? new Color(0.10f, 0.10f, 0.12f, 0.85f)
            : new Color(0.05f, 0.05f, 0.06f, 0.9f);
        foreach (var b in _blades)
            b.Scale = new Vector3(1f + 0.045f * tier, 1f, 1f);
    }

    /// <summary>Тир камеры → шар подвеса крупнее и с «оптическим» отливом.</summary>
    public void SetCameraVisual(int tier)
    {
        if (_gimbalBall == null || _gimbalMat == null) return;
        tier = Math.Clamp(tier, 0, 3);
        _gimbalBall.Scale = new Vector3(1f + 0.08f * tier, 1f + 0.08f * tier, 1f + 0.12f * tier);
        _gimbalMat.AlbedoColor = tier >= 3 ? new Color(0.16f, 0.24f, 0.38f)
            : tier == 2 ? new Color(0.13f, 0.17f, 0.24f)
            : new Color(0.08f, 0.09f, 0.11f);
    }

    /// <summary>Пересобрать наклейки из списка id (HangarCatalog.DecalColors).</summary>
    public void ApplyDecals(string[] ids)
    {
        if (_decalRoot == null) return;
        foreach (var c in _decalRoot.GetChildren()) c.QueueFree();
        if (ids == null) return;
        foreach (string id in ids)
        {
            var (c1, c2) = HangarCatalog.DecalColors(id);
            switch (id)
            {
                case "decal_stripes":   // две продольные полосы по бокам батареи
                    DecalBox(new Vector3(0.016f, 0.006f, 0.50f), new Vector3(0.135f, 0.073f, 0f), c1);
                    DecalBox(new Vector3(0.016f, 0.006f, 0.50f), new Vector3(-0.135f, 0.073f, 0f), c1);
                    break;
                case "decal_racing":    // широкая полоса поверх батареи
                    DecalBox(new Vector3(0.06f, 0.006f, 0.50f), new Vector3(0f, 0.163f, 0.02f), c1);
                    DecalBox(new Vector3(0.014f, 0.006f, 0.50f), new Vector3(0.05f, 0.163f, 0.02f), c2);
                    break;
                case "decal_checker":   // ряд шашечек перед батареей
                    for (int i = 0; i < 7; i++)
                        DecalBox(new Vector3(0.026f, 0.005f, 0.026f),
                            new Vector3(-0.12f + i * 0.04f, 0.073f, -0.20f),
                            i % 2 == 0 ? c1 : c2);
                    break;
                case "decal_number":    // номерная пластина
                    DecalBox(new Vector3(0.13f, 0.005f, 0.11f), new Vector3(0f, 0.162f, 0.03f), c1);
                    DecalBox(new Vector3(0.03f, 0.007f, 0.055f), new Vector3(0.03f, 0.163f, 0.03f), c2);
                    DecalBox(new Vector3(0.02f, 0.007f, 0.055f), new Vector3(-0.02f, 0.163f, 0.03f), c2);
                    break;
                case "decal_warning":   // жёлто-чёрные шевроны по носу
                    for (int i = 0; i < 6; i++)
                    {
                        var m = DecalBox(new Vector3(0.03f, 0.005f, 0.055f),
                            new Vector3(0f, 0.073f, -0.245f + i * 0.021f),
                            i % 2 == 0 ? c1 : c2);
                        m.RotateY(0.45f);
                    }
                    break;
                case "decal_star":      // восьмилучевая звезда на батарее
                    for (int k = 0; k < 4; k++)
                    {
                        var m = DecalBox(new Vector3(0.15f, 0.005f, 0.018f),
                            new Vector3(0f, 0.163f, 0.03f), c1);
                        m.RotateY(k * MathF.PI / 4f);
                    }
                    DecalBox(new Vector3(0.03f, 0.006f, 0.03f), new Vector3(0f, 0.164f, 0.03f), c2);
                    break;
            }
        }
    }

    private MeshInstance3D DecalBox(Vector3 size, Vector3 pos, Color color)
    {
        var m = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = size },
            Position = pos,
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = color,
                EmissionEnabled = true,
                Emission = color * 0.10f,
            },
        };
        _decalRoot.AddChild(m);
        return m;
    }

    /// <summary>Медленное вращение винтов (ангар: «живой» дрон на подиуме).</summary>
    public void SpinRotors(float dt)
    {
        _rotorAngle += 14f * dt;
        foreach (var r in _rotors)
            if (r != null) r.RotateY(_rotorAngle);
    }

    // --- Управление ---------------------------------------------------------

    /// <summary>Сброс на площадку: позиция, батарея, режимы.</summary>
    public void Respawn(Vector3 home)
    {
        HomePos = home;
        // v0.91: home.Y УЖЕ содержит высоту рельефа (FindHomePad возвращает
        // точку на земле) — прежнее «+ GroundAt» сажало дрон на 2× высоту:
        // в Горно-Алтайске 305 м (незаметно), в горных сёлах — 1.2 км и
        // утечка батареи на спуске.
        State.Reset(home, 0f);
        Crashed = false;
        Landed = true;
        _rth = false;
        _lowBatteryRthDone = 0f;
    }

    public void StartRth()
    {
        if (Crashed || Landed) return;
        _rth = true;
    }

    public void CancelRth() => _rth = false;

    public void ApplyGimbal()
    {
        GimbalPitch = Math.Clamp(GimbalPitch, -90f, 25f);
        if (_gimbal != null)
            _gimbal.RotationDegrees = new Vector3(GimbalPitch, 0f, 0f);
    }

    /// <summary>Кадр симуляции. input — управление или нейтраль при автопилоте,
    /// который сам выставляет стики (возвращённый input).</summary>
    public void Simulate(float dt, FlightInput input, bool autopilot)
    {
        if (Crashed) return;
        _lastInput = input;

        float scale = 1f;                     // шаг ≤ 0.05 с — стабильность модели
        int steps = Math.Max(1, (int)MathF.Ceiling(dt / 0.05f));
        float sdt = dt / steps;

        var wind = (Wind ?? new WindModel(0f, 0f, 0f)).Sample(State.TimeSec);

        for (int s = 0; s < steps; s++)
        {
            FlightInput effective = autopilot && !_crashFrozen ? AutopilotInput(sdt) : input;
            if (_crashFrozen) effective = FlightInput.Neutral;
            State.Step(Config, effective, wind.Gusted(State.TimeSec), sdt);
            ResolveGround(sdt);
            if (Crashed || (Landed && effective.Climb <= 0.05f))
                break;
        }

        if (State.Battery <= 8f && !_rth && Landed == false && _lowBatteryRthDone == 0f)
        {
            _lowBatteryRthDone = 1f;
            StartRth();
            LowBatteryRth?.Invoke();
        }
        if (State.Battery <= 0f && State.MotorsRunning)
        {
            State.MotorsRunning = false;
            BatteryDead?.Invoke();
        }

        // Визуал: поворот корпуса + наклон, вращение винтов
        Basis yawB = new Basis(Vector3.Up, State.Yaw);
        Basis tilt = yawB * new Basis(Vector3.Right, -State.TiltPitch)
                         * new Basis(Vector3.Back, State.TiltRoll);
        Transform = new Transform3D(tilt, State.Position);
        _rotorAngle += (Landed ? 18f : 190f + MathF.Abs(State.HorizontalSpeed) * 6f) * dt;
        foreach (var r in _rotors)
            if (r != null) r.RotateY(_rotorAngle);
        ApplyGimbal();
    }

    private bool _crashFrozen;

    public event Action LowBatteryRth;
    public event Action BatteryDead;

    // --- Автопилот: перелёт в точку с высотой и посадка --------------------

    /// <summary>Цель автопилота; null — висение (GPS-удержание).</summary>
    public Vector3? AutoTarget;
    /// <summary>Целевая высота над рельефом для автопилота.</summary>
    public float AutoTargetAgl = 60f;
    public bool AutoLand;
    /// <summary>Отключить обход препятствий по курсу (v0.90: FPV-камикадзе
    /// намеренно летит в пробоину — «стена» для него цель, а не помеха).</summary>
    public bool NoAvoid;
    private bool _finalDescend;

    /// <summary>Простой PD-автопилот: скорость к цели → наклон; рыскание
    /// на цель; высота → газ. Реализует RTH и сценарий GOR_GAME_AUTO.</summary>
    private FlightInput AutopilotInput(float dt)
    {
        var input = FlightInput.Neutral;
        input.Sport = _rth;   // возврат на предельных режимах — как у реальных дронов

        float ground = GroundAt?.Invoke(State.Position.X, State.Position.Z) ?? 0f;
        float agl = State.Position.Y - ground;

        if (AutoTarget is { } target && !_finalDescend)
        {
            Vector3 to = target - State.Position;
            Vector3 hTo = new(to.X, 0f, to.Z);
            float dist = hTo.Length();
            float desiredAlt = MathF.Max(target.Y, ground + AutoTargetAgl);
            float dy = desiredAlt - State.Position.Y;

            // Рыскание на цель
            float yawTo = MathF.Atan2(-to.X, -to.Z);
            float dYaw = WrapAngle(yawTo - State.Yaw);
            input.Yaw = Math.Clamp(dYaw * 1.6f, -1f, 1f);

            // Наклон по навигационной постоянной: желаемая скорость ~ min(cruise, dist*0.5)
            float cruise = (_rth ? 14f : 11f);
            float desiredSpeed = MathF.Min(cruise, dist * 0.55f);
            Vector3 desiredV = dist > 1f ? hTo.Normalized() * desiredSpeed : Vector3.Zero;
            Vector3 vErr = desiredV - State.Velocity;
            // В локальные оси дрона
            float fwdErr = vErr.Dot(Forward());
            float rightErr = vErr.Dot(Right());
            input.Pitch = Math.Clamp(fwdErr / 6f, -1f, 1f);
            input.Roll = Math.Clamp(rightErr / 6f, -1f, 1f);

            // Высота: сначала набрать безопасную, потом к цели
            float climbCmd = Math.Clamp(dy / 12f, -1f, 1f);
            // v0.89: обход препятствий по курсу (склоны, здания) — сканируем
            // точку на 9 м вперёд; если она выше дрона — экстренный набор.
            // NoAvoid: FPV-заход в пробоину — в стену летим намеренно.
            if (dist > 1f && Collision != null && !NoAvoid)
            {
                float aheadTop = Collision.AheadSurface(State.Position, hTo.Normalized(), 9f);
                if (aheadTop > State.Position.Y - 4f)
                    climbCmd = MathF.Max(climbCmd, Math.Clamp((aheadTop + 12f - State.Position.Y) / 12f, 0.4f, 1f));
            }
            input.Climb = climbCmd;

            // Прибыли по горизонтали — режим посадки (независимо от высоты:
            // снижение начнётся прямо над точкой, dy к земле станет < 0)
            if (dist < 15f && AutoLand)
                _finalDescend = true;
        }
        else
        {
            // Посадка/возврат: снижение в точку под собой
            _finalDescend = true;
        }

        if (_finalDescend)
        {
            input.Yaw = 0f;
            input.Pitch = 0f;
            input.Roll = 0f;
            float homeG = GroundAt?.Invoke(State.Position.X, State.Position.Z) ?? 0f;
            float dy = (homeG + 0.05f) - State.Position.Y;
            input.Climb = Math.Clamp(dy / 3f, -1f, 1f);
            input.Sport = false;
            // Гасим горизонтальную скорость
            Vector3 vErr = -State.Velocity;
            input.Pitch = Math.Clamp(vErr.Dot(Forward()) / 5f, -1f, 1f);
            input.Roll = Math.Clamp(vErr.Dot(Right()) / 5f, -1f, 1f);
            if (Landed)
                _rth = false;
        }
        return input;
    }

    private Vector3 Forward() => State.Forward;
    private Vector3 Right() => State.Right;

    private static float WrapAngle(float a)
    {
        while (a > MathF.PI) a -= 2f * MathF.PI;
        while (a < -MathF.PI) a += 2f * MathF.PI;
        return a;
    }

    // --- Поверхность: посадка, удар, стена по курсу -------------------------

    private void ResolveGround(float dt)
    {
        var p = State.Position;
        var (top, isBuilding) = Collision?.SurfaceAt(p.X, p.Z, p.Y)
                                ?? (GroundAt?.Invoke(p.X, p.Z) ?? 0f, false);

        // Стена по курсу: поверхность впереди выше дрона → столкновение
        float hSpeed = State.HorizontalSpeed;
        if (hSpeed > 3f)
        {
            Vector3 dir = new Vector3(State.Velocity.X, 0f, State.Velocity.Z).Normalized();
            float aheadTop = Collision?.AheadSurface(p, dir, 1.6f) ?? 0f;
            if (aheadTop > p.Y + 0.6f)
            {
                DoCrash(hSpeed);
                return;
            }
        }

        if (p.Y - 0.22f <= top)
        {
            float impact = MathF.Abs(State.ClimbRate) + hSpeed;
            if (!Landed && (hSpeed > 9f || State.ClimbRate < -7f || impact > 14f))
            {
                DoCrash(impact);
                return;
            }
            if (!Landed)
            {
                Landed = true;
                _finalDescend = false;
                Landed2?.Invoke();
            }
            State.Position = new Vector3(p.X, top + 0.22f, p.Z);
            State.Velocity = Vector3.Zero;
            State.ClimbRate = 0f;
        }
        else if (Landed && State.ClimbRate > 0.2f)
        {
            Landed = false;
            TookOff?.Invoke();
        }
        else if (Landed && p.Y > top + 0.3f)
        {
            Landed = false;   // здание под дроном исчезло/телепорт
        }
    }

    private void DoCrash(float impact)
    {
        Crashed = true;
        Landed = false;
        _rth = false;
        CrashHappened?.Invoke(State.Position, impact);
    }

    /// <summary>Заглушить моторы (батарея 0): падение без тяги.</summary>
    public void KillMotors() => State.MotorsRunning = false;

    /// <summary>Сбит огнём ПВО (v0.89): принудительный краш с урон-фактором.</summary>
    public void ShotDown() => DoCrash(14f);

    /// <summary>Провернуть краш-логику извне (FPV-камикадзе: подрыв у цели).
    /// Ставит Crashed и поднимает событие, физику не глушит до тика.</summary>
    public void ForceCrash(float impact) => DoCrash(impact);

    public FlightInput LastInput => _lastInput;
}
