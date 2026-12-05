using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace GodotOsmRender;

/// <summary>
/// Боевой директор (v0.89) — Godot-сторона боевого блока. Хранит состояния
/// повреждений всех зданий региона (классификация по тегам OSM), ведёт живые
/// бомбы (баллистика BombBallistics + проверка поверхности), залпы
/// корректировки огня, взрывы с FX (вспышка, дым, обломки, свет), руины
/// разрушенных зданий (ломаные плиты + обломки + дым-колонна, коллизия
/// понижается), трассеры ПВО и маркер бомбового прицела. Чистая математика
/// удара — в StrikeEvaluator (Combat.cs), самотест покрывает её отдельно.
/// </summary>
public sealed partial class CombatDirector : Node3D
{
    private readonly WorldCollision _collision;
    private readonly Func<float, float, float> _ground;
    private readonly GameAudio _audio;
    private readonly Dictionary<long, Dictionary<string, string>> _wayTags = new();
    private readonly Dictionary<long, BuildingDamage> _states = new();

    /// <summary>Активные сайты ПВО и зоны РЭБ (назначаются боевыми квестами).</summary>
    public readonly List<AaaSite> Aaa = new();
    public readonly List<EwZone> Ew = new();
    public DroneIntegrity Integrity = new();

    /// <summary>Тряска камеры от взрывов (затухает в Tick).</summary>
    public float Shake;
    /// <summary>Последний вердикт (для HUD/логов).</summary>
    public StrikeResult LastResult;

    /// <summary>Каждый взрыв — результат для GameRoot (вердикт, счёт целей).</summary>
    public event Action<StrikeResult> StrikeDone;

    private sealed class LiveBomb
    {
        public Vector3 Pos, Vel;
        public string AmmoId;
        public long TargetWayId;
        public bool Night;
        public bool Kamikaze;
    }

    private readonly List<LiveBomb> _bombs = new();

    private sealed class PendingStrike
    {
        public float Timer;
        public Vector3 Center;
        public float Spread;
        public string AmmoId;
        public long TargetWayId;
        public bool Night;
    }

    private readonly List<PendingStrike> _strikes = new();

    private MeshInstance3D _sightMarker;     // бомбовый прицел (3D)
    private readonly HashSet<long> _ruinBuilt = new();
    private readonly HashSet<long> _smokeAttached = new();

    public CombatDirector(OsmData osm, WorldCollision collision,
        Func<float, float, float> ground, GameAudio audio)
    {
        _collision = collision;
        _ground = ground;
        _audio = audio;

        if (osm != null)
            foreach (OsmWay w in osm.Ways)
                if (w.Tags != null && w.Tags.ContainsKey("building"))
                    _wayTags[w.Id] = w.Tags;

        // Состояния зданий — по коллизии (там уже отфильтрованы следы и высоты)
        for (int i = 0; i < collision.BuildingCount; i++)
        {
            var info = collision.BuildingInfo(i);
            if (info == null) continue;
            var (poly, topY, minG, wayId, area, name) = info.Value;
            var tags = _wayTags.GetValueOrDefault(wayId) ??
                       new Dictionary<string, string> { ["building"] = "yes" };
            var (cat, roe, nameRu) = BuildingClassifier.Classify(tags);
            if (nameRu.Length < 2 || nameRu == "здание")
                nameRu = string.IsNullOrEmpty(name) ? null : name;
            var st = new BuildingDamage(wayId, area, cat, roe, nameRu ?? "здание", topY)
            {
                Poly = poly,
                Centroid = WorldCollision.PolyCentroid(poly),
            };
            _states[wayId] = st;
        }
    }

    public IReadOnlyCollection<BuildingDamage> States => _states.Values;

    public BuildingDamage StateOf(long wayId) => _states.GetValueOrDefault(wayId);

    /// <summary>Ближайшее к точке разрешённое (ROE) здание ≥ minArea — кандидат
    /// в боевые цели для генератора квестов.</summary>
    public BuildingDamage FindStrikeTarget(Vector3 near, float searchR = 900f,
        float minArea = 350f, float maxArea = 6000f, int needStage = 0)
    {
        BuildingDamage best = null;
        float bestD = float.MaxValue;
        foreach (var st in _states.Values)
        {
            if (st.Roe != RoeClass.Allowed) continue;
            if (st.AreaM2 < minArea || st.AreaM2 > maxArea) continue;
            if (st.Stage > needStage) continue;
            float d = new Vector2(st.Centroid.x - near.X, st.Centroid.z - near.Z).Length();
            if (d < bestD && d <= searchR)
            {
                bestD = d;
                best = st;
            }
        }
        return best;
    }

    // ------------------------------------------------------------------
    // Бомбы и залпы
    // ------------------------------------------------------------------

    /// <summary>Сбросить бомбу: скорость = скорость дрона, дальше — баллистика.</summary>
    public void DropBomb(Vector3 pos, Vector3 vel, string ammoId,
        long targetWayId, bool night, bool kamikaze = false)
    {
        _bombs.Add(new LiveBomb
        {
            Pos = pos,
            Vel = vel,
            AmmoId = ammoId,
            TargetWayId = targetWayId,
            Night = night,
            Kamikaze = kamikaze,
        });
    }

    /// <summary>Запланировать залп корректировки (интервал между разрывами).</summary>
    public void QueueArtillery(Vector3 center, int count, float interval,
        string ammoId, long targetWayId, bool night, float spread = 26f)
    {
        for (int i = 0; i < count; i++)
            _strikes.Add(new PendingStrike
            {
                Timer = 0.8f + interval * i,
                Center = center,
                Spread = spread,
                AmmoId = ammoId,
                TargetWayId = targetWayId,
                Night = night,
            });
    }

    public int BombsInFlight => _bombs.Count;
    public int StrikesPending => _strikes.Count;

    /// <summary>Кадр боевого директора: бомбы, залпы, ПВО, затухание тряски.
    /// Возвращает true — дрон сбит огнём ПВО (целостность 0).</summary>
    public bool Tick(float dt, Vector3 dronePos, bool night)
    {
        // Дымовые завесы: живут, стареют, убираются
        for (int i = SmokeClouds.Count - 1; i >= 0; i--)
        {
            SmokeClouds[i].TLeft -= dt;
            if (SmokeClouds[i].TLeft <= 0f) SmokeClouds.RemoveAt(i);
        }

        // Бомбы: баллистика + поверхность
        for (int i = _bombs.Count - 1; i >= 0; i--)
        {
            var b = _bombs[i];
            var wind = Wind2D;
            (b.Pos, b.Vel) = BombBallistics.Step(b.Pos, b.Vel, wind, b.AmmoId, dt);
            float top = _ground(b.Pos.X, b.Pos.Z);
            var (sTop, _) = _collision.SurfaceAt(b.Pos.X, b.Pos.Z, b.Pos.Y);
            if (sTop > top) top = sTop;
            if (b.Pos.Y <= top)
            {
                _bombs.RemoveAt(i);
                ExplodeAt(b.Pos, b.AmmoId, b.TargetWayId, night, b.Kamikaze);
            }
        }

        // Залпы корректировки
        for (int i = _strikes.Count - 1; i >= 0; i--)
        {
            var s = _strikes[i];
            s.Timer -= dt;
            if (s.Timer > 0f) continue;
            _strikes.RemoveAt(i);
            double a = _rng.NextDouble() * Math.Tau;
            float r = (float)_rng.NextDouble() * s.Spread;
            var p = s.Center + new Vector3(MathF.Sin((float)a) * r, 0f, MathF.Cos((float)a) * r);
            p = new Vector3(p.X, _ground(p.X, p.Z) + 1f, p.Z);
            ExplodeAt(p, s.AmmoId, s.TargetWayId, s.Night);
        }

        // ПВО (v0.91: дрон в дымовой завесе невидим — стрелки теряют цель)
        bool concealed = SmokeConceals(dronePos);
        bool shotDown = false;
        foreach (var site in Aaa)
        {
            if (site.Tick(dt, dronePos, ref Integrity.Value, concealed))
            {
                _audio?.AaaShot();
                SpawnTracerBurst(site.Pos, dronePos);
                Shake = MathF.Max(Shake, 0.25f);
            }
        }
        if (Integrity.Dead)
        {
            shotDown = true;
            Integrity.Reset();   // сброс до следующей миссии
        }

        // Тряска затухает
        Shake = MathF.Max(0f, Shake - dt * 0.8f);
        return shotDown;
    }

    // ------------------------------------------------------------------
    // Дымовые завесы (v0.91): маскировка от ПВО
    // ------------------------------------------------------------------

    public sealed class SmokeCloud
    {
        public Vector3 Pos;
        public float Radius;
        public float TLeft;
    }

    public readonly List<SmokeCloud> SmokeClouds = new();

    /// <summary>Дрон внутри дымовой завесы (по горизонтали в радиусе,
    /// по высоте в разумном слое вокруг облака) — невидим стрелкам.</summary>
    public bool SmokeConceals(Vector3 p)
    {
        foreach (var c in SmokeClouds)
        {
            float d = new Vector2(p.X - c.Pos.X, p.Z - c.Pos.Z).Length();
            if (d < c.Radius && p.Y > c.Pos.Y - 8f && p.Y < c.Pos.Y + 14f)
                return true;
        }
        return false;
    }

    /// <summary>Поставить завесу: плотное облако на ~45 с + визуальные частицы.</summary>
    public void SpawnSmokeCloud(Vector3 pos)
    {
        var cloud = new SmokeCloud
        {
            Pos = pos + new Vector3(0f, 3f, 0f),
            Radius = 10f,
            TLeft = 45f,
        };
        SmokeClouds.Add(cloud);
        SpawnSmokeVisual(cloud.Pos, cloud.TLeft);
    }

    private void SpawnSmokeVisual(Vector3 pos, float lifetime)
    {
        var smoke = new CpuParticles3D
        {
            Position = pos,
            Amount = 26,
            Lifetime = 4.5f,
            Emitting = true,
            Direction = new Vector3(0, 1, 0),
            Spread = 25f,
            InitialVelocityMin = 1.0f,
            InitialVelocityMax = 2.4f,
            Gravity = new Vector3(0.2f, 0.35f, 0),
            ScaleAmountMin = 3.4f,
            ScaleAmountMax = 6.0f,
            Mesh = new BoxMesh { Size = new Vector3(1.8f, 1.8f, 1.8f) },
        };
        smoke.MaterialOverride = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.88f, 0.88f, 0.9f, 0.62f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        };
        AddChild(smoke);
        var tw = smoke.CreateTween();
        tw.TweenInterval(lifetime);
        tw.TweenCallback(Callable.From(smoke.QueueFree));
    }

    /// <summary>Ветер для баллистики — назначается GameRoot каждый кадр.</summary>
    public Vector2 Wind2D = Vector2.Zero;

    private readonly Random _rng = new();

    // ------------------------------------------------------------------
    // Взрыв и его последствия
    // ------------------------------------------------------------------

    /// <summary>Взрыв в точке: FX, звук, урон по зданиям, вердикт.
    /// targetWayId — основная цель (0 — свободный удар).</summary>
    public StrikeResult ExplodeAt(Vector3 pos, string ammoId, long targetWayId,
        bool night, bool kamikaze = false)
    {
        var ammo = AmmoCatalog.Find(ammoId);
        // Небольшой подъём эпицентра: взрыв «на поверхности»
        var blast = pos + new Vector3(0f, 1.2f, 0f);

        // v0.91: дымовая кассета — не взрыв, а живая завеса (маскировка от ПВО)
        if (ammoId == AmmoCatalog.SmokeGrenade)
        {
            SpawnSmokeCloud(pos);
            _audio?.SmokeDeploy();   // v0.92: шипящий выдох вместо взрыва
            return new StrikeResult
            {
                VerdictTitle = "ЗАВЕСА",
                VerdictText = "Дымовая завеса поставлена: дрон внутри облака невидим стрелкам ПВО (~45 с).",
            };
        }

        // Список зданий рядом (кандидаты по ячейкам)
        var nearIdx = _collision.BuildingsNear(pos.X, pos.Z, ammo.radius + 6f);
        var near = new List<BuildingDamage>();
        foreach (int idx in nearIdx)
        {
            var info = _collision.BuildingInfo(idx);
            if (info == null) continue;
            var st = _states.GetValueOrDefault(info.Value.wayId);
            if (st != null && !st.Destroyed) near.Add(st);
        }

        var res = StrikeEvaluator.ApplyBlast(blast, ammo.damage, ammo.radius,
            targetWayId, near, night, kamikaze);
        LastResult = res;

        // Визуал по изменившимся стадиям
        foreach (var st in near)
        {
            if (st.Destroyed && !_ruinBuilt.Contains(st.WayId))
                BuildRuin(st);
            else if (st.Damaged && !_smokeAttached.Contains(st.WayId))
                AttachDamageFx(st);
        }

        // FX + звук + тряска
        float scale = Math.Clamp(ammo.radius / 12f, 0.6f, 2.2f);
        SpawnExplosionFx(blast, scale);
        float dist = blast.DistanceTo(droneRef);
        _audio?.Explosion(dist);
        Shake = MathF.Max(Shake, Math.Clamp(1.2f - dist / 160f, 0f, 1f) * scale);
        StrikeDone?.Invoke(res);
        return res;
    }

    /// <summary>Позиция дрона для звука/тряски — назначается GameRoot.</summary>
    public Vector3 droneRef;

    /// <summary>Площадка оператора (для генераторов квестов: дистанции, РЭБ на
    /// полпути). Назначается GameRoot после FindHomePad.</summary>
    public Vector3 HomePad;

    // ------------------------------------------------------------------
    // Чистая математика удара — делегируем StrikeEvaluator (см. Combat.cs)
    // ------------------------------------------------------------------

    // ------------------------------------------------------------------
    // FX: взрыв, руина, повреждение, трассеры, прицел
    // ------------------------------------------------------------------

    private void SpawnExplosionFx(Vector3 pos, float scale)
    {
        // Вспышка: светящийся шар, расширяется и гаснет
        var flash = new MeshInstance3D
        {
            Mesh = new SphereMesh { Radius = 1.4f * scale, Height = 2.8f * scale },
            Position = pos,
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(1f, 0.72f, 0.25f),
                EmissionEnabled = true,
                Emission = new Color(1f, 0.55f, 0.12f),
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            },
        };
        AddChild(flash);
        var tw = flash.CreateTween();
        tw.TweenProperty(flash, "scale", new Vector3(2.6f, 1.3f, 2.6f) * scale, 0.28f)
          .SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
        tw.Parallel().TweenProperty(flash, "transparency", 1f, 0.55f);
        tw.TweenCallback(Callable.From(flash.QueueFree));

        // Свет
        var light = new OmniLight3D
        {
            Position = pos + new Vector3(0f, 2.5f, 0f),
            OmniRange = 26f * scale,
            LightColor = new Color(1f, 0.62f, 0.25f),
            LightEnergy = 7f * scale,
        };
        AddChild(light);
        var twl = light.CreateTween();
        twl.TweenProperty(light, "light_energy", 0f, 0.9f);
        twl.TweenCallback(Callable.From(light.QueueFree));

        // Дым-облако (CPU-частицы — безопасно под llvmpipe)
        var smoke = new CpuParticles3D
        {
            Position = pos + new Vector3(0f, 1f, 0f),
            Amount = 26,
            Lifetime = 2.6f,
            OneShot = true,
            Explosiveness = 0.9f,
            Direction = new Vector3(0, 1, 0),
            Spread = 38f,
            InitialVelocityMin = 4f * scale,
            InitialVelocityMax = 9f * scale,
            Gravity = new Vector3(0, 1.4f, 0),
            ScaleAmountMin = 2.4f * scale,
            ScaleAmountMax = 5f * scale,
            Mesh = new BoxMesh { Size = new Vector3(1.6f, 1.6f, 1.6f) },
        };
        smoke.MaterialOverride = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.22f, 0.21f, 0.20f, 0.62f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        };
        AddChild(smoke);
        smoke.Emitting = true;
        var tws = smoke.CreateTween();
        tws.TweenInterval(3.2f);
        tws.TweenCallback(Callable.From(smoke.QueueFree));

        // Обломки: разлёт тёмных коробочек
        for (int i = 0; i < 8; i++)
        {
            double a = _rng.NextDouble() * Math.Tau;
            float r = 1.5f + (float)_rng.NextDouble() * 3.5f * scale;
            var debris = new MeshInstance3D
            {
                Mesh = new BoxMesh
                {
                    Size = new Vector3(0.5f, 0.4f, 0.6f) * (0.6f + (float)_rng.NextDouble() * 0.8f),
                },
                Position = pos + new Vector3(0f, 1.6f, 0f),
                MaterialOverride = new StandardMaterial3D
                {
                    AlbedoColor = new Color(0.13f, 0.12f, 0.11f),
                },
            };
            AddChild(debris);
            var end = pos + new Vector3(MathF.Sin((float)a) * r, 0.35f, MathF.Cos((float)a) * r);
            end = new Vector3(end.X, MathF.Max(end.Y, _ground(end.X, end.Z) + 0.3f), end.Z);
            var twd = debris.CreateTween();
            twd.TweenProperty(debris, "position", end, 0.7f)
              .SetTrans(Tween.TransitionType.Quad).SetEase(Tween.EaseType.Out);
            twd.Parallel().TweenProperty(debris, "rotation_degrees",
                new Vector3(0, (float)(_rng.NextDouble() * 360 - 180), 0), 0.7f);
            twd.TweenInterval(7f);
            twd.TweenCallback(Callable.From(debris.QueueFree));
        }
    }

    /// <summary>Руина разрушенного здания: понижение коллизии + ломаные
    /// тёмные плиты внутри следа + обломки по периметру + дым-колонна.</summary>
    private void BuildRuin(BuildingDamage st)
    {
        _ruinBuilt.Add(st.WayId);
        float groundY = float.MaxValue;
        foreach (var p in st.Poly)
            groundY = MathF.Min(groundY, _ground(p.x, p.z));
        groundY = st.Poly.Length > 0 ? groundY : 0f;
        float h = MathF.Max(2.5f, (st.TopY - groundY) * BuildingDamage.DestroyedTopK);

        // Коллизия: обломочная высота (FPV и бомбы работают с руиной)
        _collision.SetRuinTop(st.WayId, groundY + h);

        // Ломаные плиты: 3-6 «стен-осколков» разной высоты внутри следа.
        // v0.91: палитра и детали зависят от типа здания — склады дают ровные
        // бетонные обломки, жилые/офисы — рваные с арматурой, храмы — светлые.
        bool residential = st.Category is BldCategory.Residential or BldCategory.Office
            or BldCategory.Commercial;
        bool sacred = st.Category == BldCategory.Church;
        var darkMat = new StandardMaterial3D
        {
            AlbedoColor = sacred
                ? new Color(0.42f, 0.40f, 0.37f)
                : residential ? new Color(0.20f, 0.185f, 0.175f)
                : new Color(0.16f, 0.15f, 0.14f),
        };
        var darkerMat = new StandardMaterial3D
        {
            AlbedoColor = sacred
                ? new Color(0.33f, 0.31f, 0.29f)
                : residential ? new Color(0.14f, 0.13f, 0.125f)
                : new Color(0.11f, 0.10f, 0.10f),
        };
        int slabs = (residential ? 4 : 3) + _rng.Next(4);
        bool addRebar = residential;
        var cx = st.Centroid.x;
        var cz = st.Centroid.z;
        float extent = MathF.Sqrt(MathF.Max(st.AreaM2, 40f)) * 0.42f;
        for (int i = 0; i < slabs; i++)
        {
            double a = (double)i / slabs * Math.Tau + _rng.NextDouble() * 0.8;
            float off = extent * (0.25f + (float)_rng.NextDouble() * 0.65f);
            float sx = cx + MathF.Sin((float)a) * off;
            float sz = cz + MathF.Cos((float)a) * off;
            float sh = h * (0.55f + (float)_rng.NextDouble() * 0.75f);
            var slab = new MeshInstance3D
            {
                Mesh = new BoxMesh
                {
                    Size = new Vector3(
                        1.6f + (float)_rng.NextDouble() * 2.4f,
                        sh,
                        1.2f + (float)_rng.NextDouble() * 2.0f),
                },
                Position = new Vector3(sx, groundY + sh / 2f, sz),
                RotationDegrees = new Vector3(
                    (float)(_rng.NextDouble() * 14 - 7), (float)(_rng.NextDouble() * 180),
                    (float)(_rng.NextDouble() * 14 - 7)),
                MaterialOverride = _rng.Next(2) == 0 ? darkMat : darkerMat,
            };
            AddChild(slab);

            // v0.91: торчащая арматура на обломках жилых/офисных зданий
            if (addRebar && _rng.Next(3) > 0)
            {
                var rod = new MeshInstance3D
                {
                    Mesh = new CylinderMesh
                    {
                        TopRadius = 0.035f,
                        BottomRadius = 0.035f,
                        Height = 1.1f + (float)_rng.NextDouble() * 1.4f,
                    },
                    Position = slab.Position +
                               new Vector3(
                                   (float)(_rng.NextDouble() - 0.5) * 1.6f,
                                   sh / 2f + 0.5f,
                                   (float)(_rng.NextDouble() - 0.5) * 1.2f),
                    RotationDegrees = new Vector3(
                        (float)(_rng.NextDouble() * 26 - 13),
                        (float)(_rng.NextDouble() * 360),
                        (float)(_rng.NextDouble() * 26 - 13)),
                    MaterialOverride = new StandardMaterial3D
                    {
                        AlbedoColor = new Color(0.34f, 0.22f, 0.16f),
                        Metallic = 0.55f,
                    },
                };
                AddChild(rod);
            }
        }

        // Насыпь обломков в центре
        var heap = new MeshInstance3D
        {
            Mesh = new CylinderMesh
            {
                TopRadius = extent * 0.7f,
                BottomRadius = extent * 1.05f,
                Height = h * 0.8f,
            },
            Position = new Vector3(cx, groundY + h * 0.4f, cz),
            MaterialOverride = darkerMat,
        };
        AddChild(heap);

        // Разлёт обломков за периметром (постоянные, без анимации)
        int rubble = 10 + _rng.Next(8);
        for (int i = 0; i < rubble; i++)
        {
            double a = _rng.NextDouble() * Math.Tau;
            float r = extent * (0.8f + (float)_rng.NextDouble() * 0.9f);
            float rx = cx + MathF.Sin((float)a) * r;
            float rz = cz + MathF.Cos((float)a) * r;
            var box = new MeshInstance3D
            {
                Mesh = new BoxMesh
                {
                    Size = new Vector3(0.7f, 0.45f, 0.9f)
                        * (0.6f + (float)_rng.NextDouble() * 1.1f),
                },
                Position = new Vector3(rx, _ground(rx, rz) + 0.22f, rz),
                RotationDegrees = new Vector3(0, (float)(_rng.NextDouble() * 360), 0),
                MaterialOverride = darkMat,
            };
            AddChild(box);
        }

        AttachSmokeColumn(new Vector3(cx, groundY + h * 0.7f, cz), st.WayId, big: true);
        AttachFireLight(new Vector3(cx, groundY + h * 0.6f, cz), 2.2f);
    }

    /// <summary>FX повреждённой стадии: копоть на крыше + дым + огонь.</summary>
    private void AttachDamageFx(BuildingDamage st)
    {
        _smokeAttached.Add(st.WayId);
        var (cx, cz) = st.Centroid;
        float roofY = st.TopY;

        // Копоть: тёмная пластина чуть выше крыши
        var scorch = new MeshInstance3D
        {
            Mesh = new CylinderMesh
            {
                TopRadius = MathF.Sqrt(MathF.Max(st.AreaM2, 30f)) * 0.46f,
                BottomRadius = MathF.Sqrt(MathF.Max(st.AreaM2, 30f)) * 0.5f,
                Height = 0.14f,
            },
            Position = new Vector3(cx, roofY + 0.08f, cz),
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.09f, 0.08f, 0.08f, 0.9f),
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            },
        };
        AddChild(scorch);

        AttachSmokeColumn(new Vector3(cx, roofY + 1.5f, cz), st.WayId, big: false);
        AttachFireLight(new Vector3(cx, roofY + 1.2f, cz), 1.1f);
    }

    private void AttachSmokeColumn(Vector3 pos, long wayId, bool big)
    {
        var smoke = new CpuParticles3D
        {
            Position = pos,
            Amount = big ? 18 : 10,
            Lifetime = big ? 6.5f : 5f,
            Emitting = true,
            Direction = new Vector3(0, 1, 0),
            Spread = 12f,
            InitialVelocityMin = 1.6f,
            InitialVelocityMax = 3.2f,
            Gravity = new Vector3(0.3f, 0.6f, 0),
            ScaleAmountMin = big ? 3.2f : 2.0f,
            ScaleAmountMax = big ? 5.5f : 3.2f,
            Mesh = new BoxMesh { Size = new Vector3(1.4f, 1.4f, 1.4f) },
        };
        smoke.MaterialOverride = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.16f, 0.16f, 0.17f, 0.5f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        };
        AddChild(smoke);
    }

    /// <summary>Пробоина для FPV-захода (v0.90): тёмный проём на стене у точки
    /// входа + парящий ромб-маркер с подсветкой (виден издалека — ориентир
    /// для захода). Стены цели при подлёте «призрачат» (см. GameRoot).</summary>
    public void AttachEntryHole(Vector3 entry, Vector3 outwardNormal)
    {
        // Сама пробоина: тонкая тёмная пластина на стене
        var hole = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(3.4f, 2.3f, 0.35f) },
            Position = entry + outwardNormal * 0.12f,
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.04f, 0.04f, 0.045f),
            },
        };
        hole.LookAtFromPosition(hole.Position, hole.Position + outwardNormal, Vector3.Up);
        AddChild(hole);

        // Рваные края: пара тёмных коробочек вокруг проёма
        for (int i = 0; i < 4; i++)
        {
            double a = _rng.NextDouble() * Math.Tau;
            var chunk = new MeshInstance3D
            {
                Mesh = new BoxMesh
                {
                    Size = new Vector3(0.5f, 0.3f, 0.3f)
                        * (0.7f + (float)_rng.NextDouble() * 0.7f),
                },
                Position = entry + outwardNormal * 0.2f +
                           new Vector3(MathF.Sin((float)a) * 1.9f,
                               MathF.Cos((float)a) * 1.3f, 0f),
                MaterialOverride = new StandardMaterial3D
                {
                    AlbedoColor = new Color(0.10f, 0.09f, 0.09f),
                },
            };
            AddChild(chunk);
        }

        // Маркер входа: светящийся ромб, медленно дрейфует вверх-вниз
        var marker = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(0.9f, 0.9f, 0.9f) },
            Position = entry + outwardNormal * 2.2f + new Vector3(0f, 2.6f, 0f),
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(1f, 0.55f, 0.15f),
                EmissionEnabled = true,
                Emission = new Color(0.95f, 0.4f, 0.05f),
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            },
        };
        marker.RotationDegrees = new Vector3(0, 45, 0);
        AddChild(marker);
        var tw = marker.CreateTween();
        tw.SetLoops();
        tw.TweenProperty(marker, "position:y", marker.Position.Y + 0.8f, 1.1f)
          .SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.InOut);
        tw.TweenProperty(marker, "position:y", marker.Position.Y, 1.1f)
          .SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.InOut);

        // Подсветка входа
        var glow = new OmniLight3D
        {
            Position = entry + outwardNormal * 1.6f + new Vector3(0f, 1.5f, 0f),
            OmniRange = 9f,
            LightColor = new Color(1f, 0.5f, 0.15f),
            LightEnergy = 1.6f,
        };
        AddChild(glow);
    }

    /// <summary>Минимальная высота рельефа по следу здания (для точки входа).</summary>
    public float GroundMin(BuildingDamage st)
    {
        float g = float.MaxValue;
        if (st?.Poly == null || st.Poly.Length == 0) return 0f;
        foreach (var p in st.Poly)
            g = MathF.Min(g, _ground(p.x, p.z));
        return g;
    }

    private void AttachFireLight(Vector3 pos, float energy)
    {
        var fire = new OmniLight3D
        {
            Position = pos,
            OmniRange = 14f,
            LightColor = new Color(1f, 0.45f, 0.12f),
            LightEnergy = energy,
        };
        AddChild(fire);
        // Мерцание
        var tw = fire.CreateTween();
        tw.SetLoops();
        tw.TweenProperty(fire, "light_energy", energy * 0.55f, 0.35f)
          .SetTrans(Tween.TransitionType.Sine);
        tw.TweenProperty(fire, "light_energy", energy, 0.45f)
          .SetTrans(Tween.TransitionType.Sine);
    }

    /// <summary>Трассеры обстрела ПВО: 3 светящиеся нити от точки к дрону.</summary>
    private void SpawnTracerBurst(Vector3 from, Vector3 to)
    {
        for (int i = 0; i < 3; i++)
        {
            var jitter = new Vector3(
                (float)(_rng.NextDouble() - 0.5) * 6f,
                (float)(_rng.NextDouble() - 0.5) * 4f,
                (float)(_rng.NextDouble() - 0.5) * 6f);
            var target = to + jitter;
            var mid = (from + target) * 0.5f;
            var len = from.DistanceTo(target);
            if (len < 1f) continue;
            var tracer = new MeshInstance3D
            {
                Mesh = new BoxMesh { Size = new Vector3(0.09f, 0.09f, len) },
                Position = mid,
                MaterialOverride = new StandardMaterial3D
                {
                    AlbedoColor = new Color(1f, 0.85f, 0.3f),
                    EmissionEnabled = true,
                    Emission = new Color(1f, 0.7f, 0.15f),
                    ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                },
            };
            // Направление почти вертикально — Up нельзя (коллинеарен)
            Vector3 up = MathF.Abs((target - mid).Normalized().Dot(Vector3.Up)) > 0.95f
                ? Vector3.Right : Vector3.Up;
            tracer.LookAtFromPosition(mid, target, up);
            AddChild(tracer);
            var tw = tracer.CreateTween();
            tw.TweenProperty(tracer, "transparency", 1f, 0.5f);
            tw.TweenCallback(Callable.From(tracer.QueueFree));
        }
    }

    // ------------------------------------------------------------------
    // Бомбовый прицел (3D-маркер расчётной точки падения)
    // ------------------------------------------------------------------

    public void ShowSight(bool on) => EnsureSight().Visible = on;

    public void UpdateSight(Vector3 impact)
    {
        var m = EnsureSight();
        m.Visible = true;
        m.Position = new Vector3(impact.X, _ground(impact.X, impact.Z) + 0.3f, impact.Z);
    }

    private MeshInstance3D EnsureSight()
    {
        if (_sightMarker != null) return _sightMarker;
        _sightMarker = new MeshInstance3D
        {
            Mesh = new TorusMesh
            {
                InnerRadius = 1.6f,
                OuterRadius = 2.0f,
            },
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(1f, 0.45f, 0.15f, 0.9f),
                EmissionEnabled = true,
                Emission = new Color(0.9f, 0.3f, 0.05f),
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            },
        };
        AddChild(_sightMarker);
        return _sightMarker;
    }

    // ------------------------------------------------------------------
    // Полевой склад боеприпасов (v0.93.1)
    // ------------------------------------------------------------------

    /// <summary>Активные склады (пусто — миссия не боевая или склады убраны).</summary>
    public List<SupplyCache> Supplies = new();
    private readonly List<MeshInstance3D> _supplyMeshes = new();

    /// <summary>Развёртывание складов: v0.94 — для бомбовых/корректировочных
    /// миссий с дальней целью ДВА ящика на маршруте (40% и 70% линии пад→цель,
    /// противоположные стороны, сдвиг 30-60 м) — дозаряд между заходами без
    /// полного возврата на базу; FPV-камикадзе и ближние цели — один у пада
    /// (120 м сбоку). Лимит 3 пополнения на ящик.</summary>
    public void SetupSupply(CombatSpec cs)
    {
        ClearSupply();
        var rnd = new Random();
        var toTgt = cs.TargetCenter - HomePad;
        var flat = new Vector3(toTgt.X, 0f, toTgt.Z);
        if (cs.AmmoId == AmmoCatalog.FpvFrame || flat.Length() < 400f)
        {
            // У пада: боковой сдвиг в случайную сторону
            float ang = (float)(rnd.NextDouble() * Math.PI * 2);
            AddSupplyBox(cs, HomePad + new Vector3(MathF.Cos(ang), 0f,
                MathF.Sin(ang)) * SupplyCache.DistanceFromPad);
        }
        else
        {
            // На маршруте: 40% и 70% пути к цели, разные стороны маршрута
            foreach (var p in RouteSupplyPositions(HomePad, cs.TargetCenter, rnd.Next()))
                AddSupplyBox(cs, p);
        }
        GD.Print($"[combat] полевые склады развёрнуты: {AmmoCatalog.NameOf(cs.AmmoId)}, " +
                 $"{Supplies.Count} шт × лимит {SupplyCache.MaxRefills}×{SupplyCache.UnitsPerRefill}: " +
                 string.Join("; ", Supplies.Select(s => $"{s.Pos.X:F0},{s.Pos.Z:F0}")));
    }

    /// <summary>Позиции складов на маршруте (v0.94): 40% и 70% линии
    /// пад→цель, противоположные стороны, сдвиг 30-60 м. Статический —
    /// покрыт самотестом. Y у результата игнорируется (берётся HomePad.Y).</summary>
    public static List<Vector3> RouteSupplyPositions(Vector3 pad, Vector3 target, int seed)
    {
        var flat = new Vector3(target.X - pad.X, 0f, target.Z - pad.Z);
        var dir = flat.Normalized();
        var perp = new Vector3(-dir.Z, 0f, dir.X);
        var rnd = new Random(seed);
        float side = (rnd.Next(2) == 0 ? 1f : -1f) *
            (30f + (float)rnd.NextDouble() * 30f);
        return new List<Vector3>
        {
            pad + dir * (flat.Length() * 0.4f) + perp * side,
            pad + dir * (flat.Length() * 0.7f) - perp * side,
        };
    }

    private void AddSupplyBox(CombatSpec cs, Vector3 basePos)
    {
        var box = new SupplyCache
        {
            Pos = new Vector3(basePos.X, HomePad.Y, basePos.Z),
            AmmoId = cs.AmmoId,
            RefillsLeft = SupplyCache.MaxRefills,
        };
        Supplies.Add(box);
        // Ящик: оливковый корпус с оранжевой маркировочной полосой
        var mesh = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(2.2f, 1.2f, 1.4f) },
            Position = box.Pos + new Vector3(0f, 0.6f, 0f),
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.32f, 0.36f, 0.22f),
                Roughness = 0.85f,
            },
        };
        AddChild(mesh);
        mesh.AddChild(new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(2.24f, 0.18f, 1.44f) },
            Position = box.Pos + new Vector3(0f, 1.05f, 0f) - mesh.Position,
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(1f, 0.55f, 0.1f),
                EmissionEnabled = true,
                Emission = new Color(0.5f, 0.25f, 0.03f),
            },
        });
        _supplyMeshes.Add(mesh);
    }

    /// <summary>Убрать склады (миссия завершена/отменена или пополнения исчерпаны).</summary>
    public void ClearSupply()
    {
        Supplies.Clear();
        foreach (var m in _supplyMeshes) m.QueueFree();
        _supplyMeshes.Clear();
    }
}
