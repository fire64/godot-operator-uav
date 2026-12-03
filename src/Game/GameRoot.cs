using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace GodotOsmRender;

/// <summary>
/// Оркестратор игры «Оператор БПЛА» (GOR_GAME=1): спавн дрона на площадке,
/// ввод (стики Mode 2 + мышь), три вида камеры (FPV / от третьего лица /
/// станция оператора), жизненный цикл квестов, батарея, RTH, доска заданий
/// с магазином, сохранение профиля. Управляет главным FreeFlyCamera как
/// обычной камерой (FlyEnabled=false) — стриминг и небо Main продолжают
/// следовать за активным видом.
///
/// Автопрогон GOR_GAME_AUTO=1: дрон сам выполняет фото-квест и возвращается
/// (проверка под Xvfb, скриншоты + телеметрия). GOR_GAME_AUTO=smoke — то же
/// headless без снимков, только лог и код выхода.
/// </summary>
public partial class GameRoot : Node3D
{
    private readonly Main _main;
    private readonly FreeFlyCamera _cam;
    private readonly OsmData _osm;
    private readonly TerrainData _grid;
    private readonly OsmGeoFrame _frame;
    private readonly float _extent;
    private readonly string _shotDir;
    private readonly Func<string, Task> _capture;
    private readonly Func<float, float, float> _ground;

    private DroneController _drone;
    private GameHud _hud;
    private WorldCollision _collision;
    private GameProfile _profile;
    private DroneConfig _config;
    private List<Quest> _lineup = new();
    private WindModel _wind = new(1.5f, 0.7f, 0.3f);
    private readonly Random _rng;

    // v0.87: звук и главное меню
    private GameAudio _audio;
    private MainMenu _menu;
    private bool _menuOpen;
    private bool _started;
    private float _menuOrbit;

    // v0.88: ангар (магазин/инвентарь/модификация БПЛА)
    private Hangar _hangar;
    private bool _hangarOpen;
    private bool _hangarFromMenu;
    private float _hangarOrbit;

    private readonly bool _auto;
    private readonly bool _autoSmoke;
    private float _autoPhase;
    private float _autoTimer;
    private int _autoShots;
    private float _autoPhotoCooldown;
    private float _autoTotal;
    private float _respawnTimer = -1f;

    // Вид камеры
    public enum ViewMode { Fpv, Chase, GroundStation }
    private ViewMode _view = ViewMode.Chase;
    private Vector3 _chasePos;
    private bool _chaseInit;
    private float _baseFov = 78f;

    private bool _mouseCaptured;
    private float _mouseYawAccum;
    private float _mouseGimbalDelta;
    private const float MouseYawSens = 0.0035f;
    private const float MouseGimbalSens = 0.12f;

    private static float EnvF(string name, float def) =>
        float.TryParse(System.Environment.GetEnvironmentVariable(name),
            System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out float v) ? v : def;

    public GameRoot(Main main, FreeFlyCamera cam, Func<string, Task> capture,
        Func<float, float, float> groundAt, OsmData osm, TerrainData grid,
        OsmGeoFrame frame, float extent, Vector3 focusPoint, string shotDir)
    {
        _main = main;
        _cam = cam;
        _capture = capture;
        _ground = groundAt;
        _osm = osm;
        _grid = grid;
        _frame = frame;
        _extent = extent;
        _shotDir = shotDir;
        string auto = System.Environment.GetEnvironmentVariable("GOR_GAME_AUTO") ?? "";
        _auto = auto is "1" or "smoke";
        _autoSmoke = auto == "smoke";
        int seed = (int)EnvF("GOR_GAME_SEED", 20261203f);
        _rng = new Random(seed);
        // ProcessMode.Always: работать при паузе дерева (доска заданий не
        // останавливает физику неба/стриминга Main; квест — да).
        ProcessMode = ProcessModeEnum.Always;
    }

    public override void _Ready()
    {
        _profile = GameProfile.Load();
        _config = DroneConfig.FromProfile(_profile);
        _collision = new WorldCollision(_osm, _frame, _ground);

        // Площадка: ровная точка без зданий рядом с центром
        Vector3 home = FindHomePad();
        _drone = new DroneController
        {
            Config = _config,
            Collision = _collision,
            GroundAt = _ground,
            Wind = _wind,
        };
        _drone.HomePos = home;
        AddChild(_drone);
        _drone.Respawn(home);
        _drone.ApplyHangarLook(_profile);      // v0.88: окраска/наклейки/запчасти
        _drone.CrashHappened += OnCrash;
        _drone.TookOff += () => _audio?.MotorSpool();
        _drone.Landed2 += OnLanded;
        _drone.LowBatteryRth += () =>
        {
            _audio?.BatteryWarn();
            _hud?.Toast("Батарея 8% — автовозврат на базу", GameHudColorWarn());
        };
        _drone.BatteryDead += () => _hud?.Toast("Батарея разряжена!", GameHudColorBad());

        _hud = new GameHud();
        AddChild(_hud);
        _hud.Profile = _profile;
        _hud.HomePos = home;
        _hud.GroundSample = _ground;
        _hud.QuestSelected += StartQuest;
        _hud.HangarRequested += () => ShowHangar(fromMenu: false);
        _hud.QuestAbandoned += AbandonQuest;
        _hud.MenuRequested += () => ShowMenu(first: false);

        // v0.87: звуковая система (мотор/ветер/город/трафик/UI)
        _audio = new GameAudio();
        AddChild(_audio);
        _audio.Setup(_drone, _ground);
        _audio.SetPropQuietness(_profile.PropTier);   // v0.88: тихие винты

        NewLineup(quiet: true);
        GD.Print($"[game] площадка {home}, зданий в коллизии {_collision.BuildingCount}, " +
                 $"квестов {_lineup.Count}, профиль: ур. {_profile.Level}, {_profile.Money}₽");

        if (_auto)
        {
            _view = ViewMode.Chase;
            _autoPhase = 0f;
            // CI-прогоны под llvmpipe идут ~1 FPS, а Godot ограничивает delta
            // (~0.05 с) — без ускорения сценарий растягивается в 20 раз.
            // GOR_GAME_TIMESCALE — переопределение ускорения (Xvfb: 20).
            Engine.TimeScale = EnvF("GOR_GAME_TIMESCALE", 8f);
            _hud.Toast("АВТОТЕСТ: взлёт → съёмка → возврат");
        }
        else
        {
            // v0.87: главное меню — игра стартует после «НАЧАТЬ ПОЛЁТ»
            _menu = new MainMenu { Audio = _audio };
            AddChild(_menu);
            _menu.StartRequested += HideMenu;
            _menu.HangarRequested += () => ShowHangar(fromMenu: true);
            _menu.QuitRequested += () => GetTree().Quit();
            ShowMenu(first: true);
            if (EnvF("GOR_MENU_SHOT", 0f) > 0f)
                _ = MenuShot();
            if (EnvF("GOR_HANGAR_SHOT", 0f) > 0f)
                _ = HangarShot();
        }
    }

    /// <summary>Снимок главного меню для проверки вёрстки (GOR_MENU_SHOT=1).</summary>
    private async System.Threading.Tasks.Task MenuShot()
    {
        for (int i = 0; i < 40; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        try
        {
            await _capture(Path.Combine(_shotDir, "menu_preview.png"));
            GD.Print("[game] кадр меню сохранён: menu_preview.png");
        }
        catch (Exception ex)
        {
            GD.Print($"[game] кадр меню не снят: {ex.Message}");
        }
        GetTree().Quit(0);
    }

    // ------------------------------------------------------------------
    // Главное меню (v0.87)
    // ------------------------------------------------------------------

    /// <summary>Открыть меню (старт игры или пауза с доски квестов).</summary>
    private void ShowMenu(bool first)
    {
        _menuOpen = true;
        _menu?.Open(first, _profile);
        if (_hud.BoardVisible) _hud.ShowBoard(false);
        _hud.Visible = false;
        Input.MouseMode = Input.MouseModeEnum.Visible;
        _audio?.SetPaused(true);
        _audio?.SetMusic(true);     // v0.88: музыка меню/паузы
        if (!first)
            _hud.Toast("Пауза — меню открыто");
    }

    /// <summary>Закрыть меню и отдать управление пилоту.</summary>
    private void HideMenu()
    {
        _menuOpen = false;
        _menu?.Close();
        _hud.Visible = true;
        Input.MouseMode = Input.MouseModeEnum.Captured;
        _mouseCaptured = true;
        _audio?.SetPaused(false);
        _audio?.SetMusic(false);    // v0.88: музыку — в фейд
        _started = true;
        if (_menu?.IsFirstStart == true)
            _hud.Toast("Управление: W/S газ · A/D рыскание · стрелки наклон · " +
                       "Space фото · V вид · H возврат · Tab задания", GameHudColorAccent());
    }

    /// <summary>Облёт площадки в меню: камера медленно кружит над базой.</summary>
    private void MenuCamera(float dt)
    {
        var hp = _drone.HomePos;
        _menuOrbit += dt * 0.12f;
        var want = hp + new Vector3(MathF.Sin(_menuOrbit) * 26f, 10f, MathF.Cos(_menuOrbit) * 26f);
        float g = _ground(want.X, want.Z);
        if (want.Y < g + 5f) want.Y = g + 5f;
        _cam.GlobalPosition = _cam.GlobalPosition.Lerp(want, 1f - MathF.Exp(-2.5f * dt));
        _cam.LookAt(hp + new Vector3(0f, 2.2f, 0f), Vector3.Up);
        _cam.Fov = 65f;
    }

    // ------------------------------------------------------------------
    // Ангар (v0.88)
    // ------------------------------------------------------------------

    /// <summary>Открыть ангар: из главного меню или с доски заданий (G).
    /// Симуляция стоит, камера ставится рядом с дроном (3D-превью).</summary>
    private void ShowHangar(bool fromMenu)
    {
        _hangarFromMenu = fromMenu;
        _hangarOpen = true;
        _menu?.Close();
        _menuOpen = false;
        if (_hud.BoardVisible) _hud.ShowBoard(false);
        _hud.Visible = false;
        _hangar ??= new Hangar();
        if (_hangar.GetParent() == null)
            AddChild(_hangar);
        _hangar.ProfileChanged += OnProfileChanged;
        _hangar.Closed += CloseHangar;
        _hangar.Open(_profile, _audio);
        Input.MouseMode = Input.MouseModeEnum.Visible;
        _audio?.SetPaused(false);
        _audio?.SetMusic(true);
        _audio?.SetQuestBeacon(null);
        _hangarOrbit = 0.8f;
    }

    /// <summary>Закрыть ангар: в меню (если открыли оттуда) или в полёт.</summary>
    private void CloseHangar()
    {
        if (!_hangarOpen) return;
        _hangarOpen = false;
        _hangar.Close();
        if (_hangarFromMenu)
        {
            ShowMenu(first: _menu != null && _menu.IsFirstStart);
            return;
        }
        _hud.Visible = true;
        Input.MouseMode = Input.MouseModeEnum.Captured;
        _mouseCaptured = true;
        _audio?.SetMusic(false);
    }

    /// <summary>Покупка/установка в ангаре: обновить физику, модель, звук, сейв.</summary>
    private void OnProfileChanged()
    {
        _config = DroneConfig.FromProfile(_profile);
        _drone.Config = _config;
        _drone.ApplyHangarLook(_profile);
        _audio.SetPropQuietness(_profile.PropTier);
        _profile.Save();
    }

    /// <summary>Камера ангара: медленный облёт дрона крупным планом.</summary>
    private void HangarCamera(float dt)
    {
        var dp = _drone.State.Position;
        _hangarOrbit += dt * 0.22f;
        float g = _ground(dp.X, dp.Z);
        var want = dp + new Vector3(MathF.Sin(_hangarOrbit) * 3.6f, 1.6f, MathF.Cos(_hangarOrbit) * 3.6f);
        if (want.Y < g + 1.0f) want.Y = g + 1.0f;
        _cam.GlobalPosition = _cam.GlobalPosition.Lerp(want, 1f - MathF.Exp(-3.5f * dt));
        _cam.LookAt(dp + new Vector3(0f, 0.35f, 0f), Vector3.Up);
        _cam.Fov = 55f;
    }

    /// <summary>Снимок ангара для проверки вёрстки (GOR_HANGAR_SHOT=1).</summary>
    private async System.Threading.Tasks.Task HangarShot()
    {
        ShowHangar(fromMenu: true);
        for (int i = 0; i < 40; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        try
        {
            await _capture(Path.Combine(_shotDir, "hangar_preview.png"));
            GD.Print("[game] кадр ангара сохранён: hangar_preview.png");
        }
        catch (Exception ex)
        {
            GD.Print($"[game] кадр ангара не снят: {ex.Message}");
        }
        GetTree().Quit(0);
    }

    private static Color GameHudColorWarn() => new(1f, 0.55f, 0.1f);
    private static Color GameHudColorBad() => new(1f, 0.25f, 0.2f);
    private static Color GameHudColorAccent() => new(0.35f, 0.75f, 1f);

    /// <summary>Ровная точка без застройки в радиусе от центра региона.</summary>
    private Vector3 FindHomePad()
    {
        Vector3 c = new(_extent / 2f, 0f, _extent / 2f);
        float bestScore = float.MaxValue;
        Vector3 best = c;
        for (int ring = 0; ring < 5; ring++)
        {
            float rad = ring * 140f;
            int samples = ring == 0 ? 1 : 12 + ring * 4;
            for (int i = 0; i < samples; i++)
            {
                float a = i * MathF.Tau / samples;
                float x = c.X + MathF.Sin(a) * rad;
                float z = c.Z + MathF.Cos(a) * rad;
                float g = _ground(x, z);
                float slope = MathF.Abs(_ground(x + 6f, z) - _ground(x - 6f, z)) +
                              MathF.Abs(_ground(x, z + 6f) - _ground(x, z - 6f));
                var (top, isBld) = _collision.SurfaceAt(x, z, g + 1f);
                if (isBld || top > g + 1f) continue;
                float score = slope + rad * 0.001f;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = new Vector3(x, g, z);
                }
            }
            if (bestScore < 3f) break;
        }
        return best;
    }

    // ------------------------------------------------------------------
    // Квесты
    // ------------------------------------------------------------------

    private void NewLineup(bool quiet)
    {
        int seed = (int)EnvF("GOR_GAME_SEED", 20261203f) + _profile.Level * 7919 + _rng.Next(1, 99999);
        _lineup = QuestSystem.Generate(_osm, _frame, _ground, _profile.Level, seed, 3);
        foreach (var q in _lineup)
        {
            q.Done = false;
            q.Failed = false;
        }
        _hud.Lineup = _lineup;
        _hud.ActiveQuest = null;
        if (!quiet)
            _hud.Toast($"Новые задания ({_lineup.Count}) — Tab", GameHudColorAccent());
    }

    private void StartQuest(int idx)
    {
        if (idx < 0 || idx >= _lineup.Count) return;
        var q = _lineup[idx];
        if (q.Done || q.Failed) return;
        if (_hud.ActiveQuest is { Done: false, Failed: false } && _hud.ActiveQuest != q)
        {
            _hud.Toast("Сначала завершите или отмените текущий квест", GameHudColorWarn());
            return;
        }
        // Сброс состояния
        q.Active = true;
        q.Done = q.Failed = false;
        q.NextTarget = 0;
        q.Elapsed = 0f;
        q.HoverProgress = 0f;
        q.PhotosTaken = 0;
        _hud.ActiveQuest = q;
        _wind = new WindModel(q.WindSpeed, q.WindDirRad, 0.3f);
        _drone.Wind = _wind;
        if (!System.Environment.GetEnvironmentVariable("GOR_DAYTIME").HasText())
            _main.SetGameDaytime(q.Night ? 22.4f : 10.5f);
        _hud.Toast(q.Night ? "Ночное задание — включён вечер" : "Задание начато: " + q.Title,
            GameHudColorAccent());
        _hud.ShowBoard(false);
        _hud.RefreshBoard();
    }

    private void AbandonQuest()
    {
        if (_hud.ActiveQuest is { } q && !q.Done && !q.Failed)
        {
            q.Active = false;
            q.Failed = false;
            _hud.ActiveQuest = null;
            _hud.Toast("Квест отменён");
        }
    }

    private void CompleteQuest(Quest q)
    {
        q.Active = false;
        q.Done = true;
        _audio?.QuestDone();
        _profile.ApplyReward((int)q.RewardMoney, (int)q.RewardXp);
        _profile.Save();
        _hud.Toast($"Квест выполнен! +{q.RewardMoney:F0}₽ +{q.RewardXp:F0}XP",
            new Color(0.4f, 0.95f, 0.5f));
        int lvlBefore = _profile.Level;
        int lvlAfter = GameProfile.LevelFromXp(_profile.Xp);
        if (lvlAfter > lvlBefore)
            _hud.Toast($"Уровень {lvlAfter}! Доступны новые задания и сложность",
                GameHudColorAccent());
        _hud.ActiveQuest = null;
        _hud.RefreshBoard();
        if (_lineup.TrueForAll(x => x.Done || x.Failed))
            NewLineup(quiet: false);
    }

    private void FailQuest(Quest q, string reason)
    {
        q.Active = false;
        q.Failed = true;
        _audio?.QuestFail();
        _hud.ActiveQuest = null;
        _hud.Toast($"Квест провален: {reason}", GameHudColorBad());
        _hud.RefreshBoard();
        if (_lineup.TrueForAll(x => x.Done || x.Failed))
            NewLineup(quiet: false);
    }

    private void BuyUpgrade(string kind)
    {
        // v0.88: апгрейды переехали в ангар (HangarCatalog); метод оставлен
        // для совместимости вызовов из старых сценариев — просто открывает ангар.
        ShowHangar(fromMenu: false);
    }

    // ------------------------------------------------------------------
    // Фото
    // ------------------------------------------------------------------

    private async void TakePhoto()
    {
        if (_drone.Crashed || _drone.Landed) return;
        var q = _hud.ActiveQuest;
        Vector3 pos = _drone.State.Position;
        float ground = _ground(pos.X, pos.Z);
        float agl = pos.Y - ground;

        QuestTarget hit = null;
        if (q is { Done: false, Failed: false })
        {
            // Радиус съёмки — горизонтальный (наземный), как у реальной камеры
            float radius = q.Radius + _profile.CameraRadiusBonus;
            foreach (var t in q.Targets)
            {
                bool pending = q.Type switch
                {
                    "photo" => q.PhotosTaken < q.Targets.Count,
                    "search" => true,
                    _ => false,
                };
                if (!pending) continue;
                float dH = new Vector2(pos.X - t.WorldPos.X, pos.Z - t.WorldPos.Z).Length();
                if (dH < radius * 1.2f && (hit == null || dH < new Vector2(
                        pos.X - hit.WorldPos.X, pos.Z - hit.WorldPos.Z).Length()))
                    hit = t;
            }
        }

        string path = Path.Combine(_shotDir, $"game_photo_{DateTime.Now:yyyyMMdd_HHmmss}_{_rng.Next(999):D3}.png");
        if (!_autoSmoke)
        {
            _hud.PhotoFlash();
            _audio?.Photo();
            await _capture(path);
        }
        _profile.PhotosTotal++;
        _profile.Save();

        if (q is { Done: false, Failed: false } && hit != null)
        {
            float radius = q.Radius + _profile.CameraRadiusBonus;
            float dH = new Vector2(pos.X - hit.WorldPos.X, pos.Z - hit.WorldPos.Z).Length();
            if (q.Type == "photo" || q.Type == "search")
            {
                if (agl < q.PhotoMinAgl || agl > q.PhotoMaxAgl)
                {
                    if (_auto)
                        GD.Print($"[game-auto] снимок НЕ засчитан: AGL {agl:F0} вне " +
                                 $"{q.PhotoMinAgl:F0}–{q.PhotoMaxAgl:F0}");
                    _hud.Toast($"Снимок не засчитан: высота {agl:F0} м " +
                               $"(нужно {q.PhotoMinAgl:F0}–{q.PhotoMaxAgl:F0})", GameHudColorWarn());
                    return;
                }
                if (dH > radius)
                {
                    if (_auto)
                        GD.Print($"[game-auto] снимок НЕ засчитан: до цели {dH:F0} м > {radius:F0}");
                    _hud.Toast($"Снимок не засчитан: до цели {dH:F0} м (нужно < {radius:F0})",
                        GameHudColorWarn());
                    return;
                }
                q.PhotosTaken++;
                if (_auto)
                    GD.Print($"[game-auto] снимок ЗАСЧИТАН: {hit.Name}, d={dH:F0} м, " +
                             $"AGL={agl:F0} → {q.PhotosTaken}/{q.Targets.Count}");
                if (q.Type == "photo")
                {
                    _hud.Toast($"Снимок {hit.Name}: {q.PhotosTaken}/{q.Targets.Count}",
                        new Color(0.4f, 0.95f, 0.5f));
                    if (q.PhotosTaken >= q.Targets.Count)
                        CompleteQuest(q);
                }
                else
                {
                    _hud.Toast($"Объект найден и снят: {hit.Name}", new Color(0.4f, 0.95f, 0.5f));
                    CompleteQuest(q);
                }
            }
        }
        else if (hit == null && q is { Done: false, Failed: false })
            _hud.Toast("Снимок сохранён (вне зоны цели)");
        else
            _hud.Toast("Снимок сохранён");
    }

    // ------------------------------------------------------------------
    // Крушения / посадки
    // ------------------------------------------------------------------

    private void OnCrash(Vector3 pos, float impact)
    {
        _hud.Toast($"КРУШЕНИЕ! Удар {impact:F0} м/с — дрон списан", GameHudColorBad());
        _audio?.Crash();
        _profile.Crashes++;
        _profile.Money = Math.Max(0, _profile.Money - 100);
        _profile.Save();
        if (_hud.ActiveQuest is { Done: false, Failed: false } q)
            FailQuest(q, "крушение");
        _respawnTimer = 3.5f;
    }

    private void OnLanded()
    {
        var p = _drone.State.Position;
        float dHome = new Vector2(p.X - _drone.HomePos.X, p.Z - _drone.HomePos.Z).Length();
        if (dHome < 8f)
        {
            if (_drone.State.Battery < 95f)
            {
                _drone.State.Battery = 100f;
                _hud.Toast("Батарея заменена (100%)", new Color(0.4f, 0.95f, 0.5f));
            }
            if (_drone.RthActive)
                _hud.Toast("Возврат выполнен — дрон на площадке", new Color(0.4f, 0.95f, 0.5f));
        }
    }

    // ------------------------------------------------------------------
    // Ввод
    // ------------------------------------------------------------------

    public override void _UnhandledInput(InputEvent e)
    {
        // В ангаре — только Esc/G («Готово»); остальное глушим
        if (_hangarOpen)
        {
            if (e is InputEventKey hk && hk.Pressed && !hk.Echo &&
                hk.Keycode is Key.Escape or Key.G)
                CloseHangar();
            return;
        }
        // В меню — только Esc/клик по кнопкам; остальное глушим
        if (_menuOpen)
        {
            if (e is InputEventKey k && k.Pressed && !k.Echo && k.Keycode == Key.Escape)
                HideMenu();
            return;
        }
        switch (e)
        {
            case InputEventMouseButton mb when mb.Pressed:
                if (mb.ButtonIndex == MouseButton.Left && !_hud.BoardVisible && !_mouseCaptured)
                {
                    _mouseCaptured = true;
                    Input.MouseMode = Input.MouseModeEnum.Captured;
                }
                break;
            case InputEventMouseMotion mm when _mouseCaptured:
                _mouseYawAccum += mm.Relative.X * MouseYawSens;
                _mouseGimbalDelta += mm.Relative.Y * MouseGimbalSens;
                break;
            case InputEventKey k when k.Pressed && !k.Echo:
                switch (k.Keycode)
                {
                    case Key.V:
                        _view = (ViewMode)(((int)_view + 1) % 3);
                        _chaseInit = false;
                        if (_view == ViewMode.Fpv) _baseFov = 78f;
                        _hud.Toast($"Вид: {_view switch { ViewMode.Fpv => "с дрона (FPV)", ViewMode.Chase => "от третьего лица", _ => "станция оператора" }}");
                        break;
                    case Key.Q:
                        _drone.GimbalPitch += 6f;
                        _drone.ApplyGimbal();
                        break;
                    case Key.E:
                        _drone.GimbalPitch -= 6f;
                        _drone.ApplyGimbal();
                        break;
                    case Key.Space:
                        TakePhoto();
                        break;
                    case Key.H:
                        if (_drone.RthActive) _drone.CancelRth();
                        else _drone.StartRth();
                        _hud.Toast(_drone.RthActive ? "ВОЗВРАТ НА БАЗУ (H — отмена)" : "RTH отменён",
                            GameHudColorWarn());
                        break;
                    case Key.Tab:
                        _hud.ShowBoard(!_hud.BoardVisible);
                        _audio?.UiClick();
                        break;
                    case Key.G:
                        ShowHangar(fromMenu: false);   // v0.88: ангар
                        _audio?.UiClick();
                        break;
                    case Key.Escape:
                        if (_hud.BoardVisible) _hud.ShowBoard(false);
                        else if (_mouseCaptured)
                        {
                            _mouseCaptured = false;
                            Input.MouseMode = Input.MouseModeEnum.Visible;
                        }
                        else
                        {
                            _hud.ShowBoard(true);   // «пауза» = доска с кнопкой выхода
                        }
                        _audio?.UiClick();
                        break;
                }
                break;
        }
    }

    // ------------------------------------------------------------------
    // Игровой цикл
    // ------------------------------------------------------------------

    public override void _Process(double delta)
    {
        float dt = (float)delta;
        if (_hud == null || _drone == null) return;

        // --- Главное меню: симуляция стоит, камера облетает площадку ---
        if (_menuOpen)
        {
            MenuCamera(dt);
            _audio.DronePos = _drone.State.Position;
            _audio.SetMotor(0f, running: false);
            _audio.SetWind(0f, 0f, 0f);
            return;
        }

        // --- Ангар: симуляция стоит, камера крупным планом, винты крутятся ---
        if (_hangarOpen)
        {
            HangarCamera(dt);
            _drone.SpinRotors(dt);
            _drone.State.Yaw += dt * 0.35f;    // медленный поворот «на подиуме»
            _drone.Transform = new Transform3D(
                new Basis(Vector3.Up, _drone.State.Yaw), _drone.State.Position);
            _audio.DronePos = _drone.State.Position;
            _audio.SetMotor(0f, running: false);
            _audio.SetWind(0f, 0f, 0f);
            return;
        }

        // --- Возрождение после крушения ---
        if (_respawnTimer > 0f)
        {
            _respawnTimer -= dt;
            if (_respawnTimer <= 0f)
            {
                _drone.Respawn(_drone.HomePos);
                _hud.Toast("Новый дрон на площадке");
            }
        }

        // --- Ввод (Mode 2) ---
        FlightInput input;
        if (_auto)
        {
            input = FlightInput.Neutral;
        }
        else
        {
            input = new FlightInput
            {
                Climb = (Input.IsKeyPressed(Key.W) ? 1f : 0f)
                        - (Input.IsKeyPressed(Key.S) ? 1f : 0f),
                Yaw = (Input.IsKeyPressed(Key.A) ? 1f : 0f)
                      - (Input.IsKeyPressed(Key.D) ? 1f : 0f),
                Pitch = (Input.IsKeyPressed(Key.Up) || Input.IsKeyPressed(Key.I) ? 1f : 0f)
                        - (Input.IsKeyPressed(Key.Down) || Input.IsKeyPressed(Key.K) ? 1f : 0f),
                Roll = (Input.IsKeyPressed(Key.Right) || Input.IsKeyPressed(Key.L) ? 1f : 0f)
                       - (Input.IsKeyPressed(Key.Left) || Input.IsKeyPressed(Key.J) ? 1f : 0f),
                Sport = Input.IsKeyPressed(Key.Shift),
            };
            // Мышь: X — рыскание, Y — наклон подвеса
            input.Yaw = Math.Clamp(input.Yaw + _mouseYawAccum * 2.2f, -1f, 1f);
            _mouseYawAccum = 0f;
            _drone.GimbalPitch -= _mouseGimbalDelta;
            _mouseGimbalDelta = 0f;
            // Ручной ввод отменяет автопилот
            if (input.Climb != 0f || input.Yaw != 0f || input.Pitch != 0f || input.Roll != 0f)
                _drone.CancelRth();
        }

        // --- Автопилот RTH/AUTO: цель ---
        if (_auto)
            AutoTick(dt);
        if (_drone.RthActive && !_auto)
        {
            _drone.AutoTarget = _drone.HomePos;
            _drone.AutoTargetAgl = MathF.Max(60f, _drone.State.Position.Y - (_ground(_drone.State.Position.X, _drone.State.Position.Z)));
            _drone.AutoLand = true;
        }
        else if (!_auto && !_drone.RthActive)
        {
            _drone.AutoTarget = null;
            _drone.AutoLand = false;
        }

        if (!_drone.Crashed)
            _drone.Simulate(dt, input, autopilot: _auto || _drone.RthActive);

        // --- Звук (v0.87): мотор по газу, ветер по погоде/скорости/высоте ---
        _audio.DronePos = _drone.State.Position;
        bool motorsOn = !_drone.Crashed && _drone.State.MotorsRunning;
        float throttle = 0f;
        if (motorsOn)
        {
            var li = _drone.LastInput;
            throttle = Math.Clamp(0.55f + li.Climb * 0.30f
                                  + MathF.Abs(li.Pitch) * 0.15f + MathF.Abs(li.Roll) * 0.15f
                                  + _drone.State.HorizontalSpeed * 0.012f, 0f, 1f);
            if (_drone.Landed && li.Climb <= 0.05f)
                throttle = 0.18f;                 // холостой ход на площадке
        }
        _audio.SetMotor(throttle, motorsOn);
        var windNow = _wind.Sample(_drone.State.TimeSec);
        float aglSnd = _drone.State.Position.Y
                       - _ground(_drone.State.Position.X, _drone.State.Position.Z);
        // v0.88: слой порывов дышит вместе с огибающей WindModel
        _audio.SetWind(windNow.Speed, _drone.State.HorizontalSpeed, aglSnd,
            _wind.GustFactor(_drone.State.TimeSec));

        // --- Квесты ---
        if (_hud.ActiveQuest is { Done: false, Failed: false } q && !_drone.Crashed)
            UpdateQuest(q, dt);
        SyncQuestBeacon();   // v0.88: 3D-маяк на цели квеста

        // --- Камера ---
        UpdateCamera(dt);

        // --- HUD ---
        SyncHud();

        // --- Предупреждения ---
        float agl = _drone.State.Position.Y - _ground(_drone.State.Position.X, _drone.State.Position.Z);
        if (_drone.Crashed)
            _hud.SetWarning("КРУШЕНИЕ — идёт подготовка нового дрона", new Color(1f, 0.25f, 0.2f));
        else if (_drone.State.Battery <= 15f && !_drone.Landed)
            _hud.SetWarning("КРИТИЧЕСКИЙ ЗАРЯД — немедленно на базу!", new Color(1f, 0.25f, 0.2f));
        else if (_drone.RthActive)
            _hud.SetWarning("ВОЗВРАТ НА БАЗУ (H — отмена)", new Color(1f, 0.55f, 0.1f));
        else if (agl > 490f)
            _hud.SetWarning("ПРЕДЕЛ ВЫСОТЫ 500 м (класс дрона)", GameHudColorWarn());
        else
            _hud.SetWarning("");
    }

    /// <summary>Логика выполнения активного квеста.</summary>
    private void UpdateQuest(Quest q, float dt)
    {
        q.Elapsed += dt;
        if (q.TimeLimitSec > 0 && q.Elapsed > q.TimeLimitSec)
        {
            FailQuest(q, "время вышло");
            return;
        }
        Vector3 pos = _drone.State.Position;
        float ground = _ground(pos.X, pos.Z);
        float agl = pos.Y - ground;
        float radius = q.Radius + _profile.CameraRadiusBonus;

        switch (q.Type)
        {
            case "delivery":
            {
                var cur = q.CurrentTarget();
                if (cur != null)
                {
                    float d = new Vector2(pos.X - cur.WorldPos.X, pos.Z - cur.WorldPos.Z).Length();
                    if (d < q.Radius && agl < 8f && agl > 0.5f && !_drone.Landed)
                    {
                        q.HoverProgress += dt / q.HoverSec;
                        if (q.HoverProgress >= 1f)
                        {
                            q.HoverProgress = 0f;
                            q.NextTarget++;
                            _hud.Toast(q.NextTarget == 1
                                ? "Груз закреплён — доставьте получателю"
                                : "Груз доставлен!", new Color(0.4f, 0.95f, 0.5f));
                            if (q.NextTarget >= q.Targets.Count)
                                CompleteQuest(q);
                        }
                    }
                    else if (q.HoverProgress > 0f)
                        q.HoverProgress = MathF.Max(0f, q.HoverProgress - dt / q.HoverSec);
                }
                break;
            }
            case "patrol":
            case "race":
            {
                var cur = q.CurrentTarget();
                if (cur != null && pos.DistanceTo(cur.WorldPos) < radius)
                {
                    q.NextTarget++;
                    if (q.Type == "race")
                        _hud.Toast($"Ворота {q.NextTarget}/{q.Targets.Count} — {q.Elapsed:F1} с");
                    else
                        _hud.Toast($"Точка {q.NextTarget}/{q.Targets.Count}");
                    if (q.NextTarget >= q.Targets.Count)
                    {
                        if (q.Type == "race")
                        {
                            float t = q.Elapsed;
                            q.GoldSilverBronze = t < 0.7f * (q.Targets.Count * 9f) ? 1
                                : t < 0.85f * (q.Targets.Count * 9f) ? 2 : 3;
                            _hud.Toast($"Финиш: {t:F1} с — " +
                                (q.GoldSilverBronze == 1 ? "ЗОЛОТО!" :
                                 q.GoldSilverBronze == 2 ? "серебро" : "бронза"),
                                q.GoldSilverBronze == 1 ? new Color(1f, 0.85f, 0.2f) : null);
                        }
                        CompleteQuest(q);
                    }
                }
                break;
            }
        }
    }

    /// <summary>3D-маяк цели квеста (v0.88): последовательные квесты —
    /// текущая точка NextTarget; photo/search — ближайшая неснятая цель.
    /// Позиция обновляется каждый кадр — к цели можно лететь «на слух».</summary>
    private void SyncQuestBeacon()
    {
        Vector3? beacon = null;
        if (_hud.ActiveQuest is { Done: false, Failed: false } q && !_drone.Crashed)
        {
            var cur = q.CurrentTarget();
            if (cur != null)
                beacon = cur.WorldPos;
            else if (q.Type is "photo" or "search")
            {
                bool pending = q.Type == "search"
                    ? !q.Done && !q.Failed
                    : q.PhotosTaken < q.Targets.Count;
                if (pending)
                {
                    QuestTarget best = null;
                    float bd = float.MaxValue;
                    foreach (var t in q.Targets)
                    {
                        float d = _drone.State.Position.DistanceTo(t.WorldPos);
                        if (d < bd) { bd = d; best = t; }
                    }
                    beacon = best?.WorldPos;
                }
            }
        }
        _audio.SetQuestBeacon(beacon);
    }

    // ------------------------------------------------------------------
    // Камеры
    // ------------------------------------------------------------------

    private void UpdateCamera(float dt)
    {
        var pos = _drone.State.Position;
        float yaw = _drone.State.Yaw;

        switch (_view)
        {
            case ViewMode.Fpv:
            {
                Basis b = new Basis(Vector3.Up, yaw)
                          * new Basis(Vector3.Right, _drone.GimbalPitch * MathF.PI / 180f);
                _cam.GlobalTransform = new Transform3D(b,
                    pos + new Vector3(0f, -0.05f, 0f));
                _cam.Fov = _baseFov;
                break;
            }
            case ViewMode.Chase:
            {
                Vector3 back;
                Vector3 hv = new(_drone.State.Velocity.X, 0f, _drone.State.Velocity.Z);
                if (hv.Length() > 3f)
                    back = -hv.Normalized();
                else
                    back = new Vector3(MathF.Sin(yaw), 0f, MathF.Cos(yaw));
                float dist = 5.6f + MathF.Min(3.2f, hv.Length() * 0.22f);
                var want = pos + back * dist + new Vector3(0f, 2.4f, 0f);
                float g = _ground(want.X, want.Z);
                if (want.Y < g + 1.2f) want.Y = g + 1.2f;
                if (!_chaseInit)
                {
                    _chasePos = want;
                    _chaseInit = true;
                }
                _chasePos = _chasePos.Lerp(want, 1f - MathF.Exp(-5f * dt));
                _cam.GlobalPosition = _chasePos;
                _cam.LookAt(pos + new Vector3(0f, 0.6f, 0f), Vector3.Up);
                _cam.Fov = _baseFov;
                break;
            }
            case ViewMode.GroundStation:
            {
                var hp = _drone.HomePos;
                float hg = _ground(hp.X, hp.Z);
                _cam.GlobalPosition = new Vector3(hp.X, hg + 2.4f, hp.Z);
                _cam.LookAt(pos, Vector3.Up);
                float d = _cam.GlobalPosition.DistanceTo(pos);
                _cam.Fov = Math.Clamp(2600f / MathF.Max(40f, d), 3f, 55f);
                break;
            }
        }
    }

    // ------------------------------------------------------------------
    // HUD
    // ------------------------------------------------------------------

    private void SyncHud()
    {
        _hud.DronePos = _drone.State.Position;
        var v = _drone.State.Velocity;
        _hud.DroneVel = new Vector3(v.X, _drone.State.ClimbRate, v.Z);
        _hud.DroneYaw = _drone.State.Yaw;
        _hud.GimbalPitch = _drone.GimbalPitch;
        _hud.HomePos = _drone.HomePos;
        _hud.Battery = _drone.State.Battery;
        var w = _wind.Sample(_drone.State.TimeSec);
        _hud.WindSpeed = w.Speed;
        _hud.WindDirRad = MathF.Atan2(w.Vx, -w.Vz);   // азимут течения (0=N)
        _hud.ViewText = _view switch
        {
            ViewMode.Fpv => "с дрона (FPV)",
            ViewMode.Chase => "от третьего лица",
            _ => "станция оператора",
        };
        _hud.ModeText = _drone.RthActive ? "RTH"
            : _drone.State.Battery <= 0f ? "OFF"
            : _drone.LastInput.Sport ? "SPORT" : "GPS";
        _hud.LastInput = _drone.LastInput;
        _hud.CompassText = FlightSearch.FormatCompass(
            new Vector3(-MathF.Sin(_drone.State.Yaw), 0f, -MathF.Cos(_drone.State.Yaw)));
    }

    // ------------------------------------------------------------------
    // GOR_GAME_AUTO: автопрогон (проверка под Xvfb / headless smoke)
    // ------------------------------------------------------------------

    private float _autoTraceT;

    private void AutoTick(float dt)
    {
        _autoTimer += dt;
        _autoTotal += dt;
        // Периодическая трассировка (раз в 10 с)
        _autoTraceT += dt;
        if (_autoTraceT > 10f)
        {
            _autoTraceT = 0f;
            AutoTrace("тик");
        }
        // Предохранитель: 420 с на весь сценарий
        if (_autoTotal > 420f)
        {
            FinishAuto(1, "таймаут автотеста");
            return;
        }

        switch (_autoPhase)
        {
            case 0: // взлёт автопилотом на безопасную высоту
                _drone.AutoTarget = _drone.HomePos + new Vector3(0f, 60f, 0f);
                _drone.AutoTargetAgl = 60f;
                _drone.AutoLand = false;
                if (_drone.State.Position.Y - _ground(_drone.State.Position.X, _drone.State.Position.Z) > 1.5f)
                {
                    _autoPhase = 1;
                    if (_lineup.Count > 0) StartQuest(_photoQuestIdx());
                    AutoTrace("взлёт → квест");
                    CaptureAutoShot("game_auto_1_takeoff");
                }
                break;

            case 1: // съёмка целей фото-квеста
            {
                var q = _hud.ActiveQuest;
                if (q == null || q.Type is not ("photo" or "search"))
                {
                    AutoTrace($"квест недоступен (q={(q != null ? q.Type : "null")}) → возврат");
                    _autoPhase = 3;
                    break;
                }
                var target = NextAutoPhotoTarget(q);
                if (target == null)
                {
                    AutoTrace("цели исчерпаны → возврат");
                    _autoPhase = 3;
                    break;
                }
                _drone.AutoTarget = target.WorldPos + new Vector3(0f,
                    Math.Clamp(q.Radius * 0.6f, 30f, 60f), 0f);
                _drone.AutoTargetAgl = Math.Clamp(q.Radius * 0.6f, 30f, 60f);
                _drone.AutoLand = false;
                _autoPhotoCooldown -= dt;
                float dH = new Vector2(
                    _drone.State.Position.X - target.WorldPos.X,
                    _drone.State.Position.Z - target.WorldPos.Z).Length();
                if (dH < q.Radius * 0.8f && _autoPhotoCooldown <= 0f &&
                    q.PhotosTaken < q.Targets.Count)
                {
                    _autoPhotoCooldown = 5f;
                    _view = ViewMode.Fpv;   // снимки — с камеры дрона (FPV)
                    TakePhoto();
                    if (q.PhotosTaken >= 1)
                        CaptureAutoShot("game_auto_2_fpv_shot");
                }
                break;
            }

            case 3: // возврат
                _view = ViewMode.Chase;
                _drone.StartRth();
                _drone.AutoTarget = _drone.HomePos;
                _drone.AutoTargetAgl = 70f;
                _drone.AutoLand = true;
                _autoPhase = 4;
                AutoTrace("RTH");
                break;

            case 4: // ожидание посадки
                if (_drone.Landed)
                {
                    _autoPhase = 5;
                    _autoTimer = 0f;
                    AutoTrace("посадка выполнена");
                }
                break;

            case 5: // финал: кадры + выход
                if (_autoTimer > 1.5f && _autoShots < 99)
                {
                    FinishAuto(0, null);
                }
                break;
        }
    }

    /// <summary>Кадр автопрогона (в smoke-режиме пропускается).</summary>
    private async void CaptureAutoShot(string name)
    {
        if (_autoSmoke) return;
        try
        {
            await _capture(Path.Combine(_shotDir, name + ".png"));
            GD.Print($"[game-auto] кадр сохранён: {name}.png");
        }
        catch (Exception ex)
        {
            GD.Print($"[game-auto] кадр {name} не снят: {ex.Message}");
        }
    }

    /// <summary>Трассировка фаз автопрогона: раз в 5 с — позиция/высота/батарея/квест.</summary>
    private void AutoTrace(string tag)
    {
        var q = _hud.ActiveQuest;
        float agl = _drone.State.Position.Y - _ground(_drone.State.Position.X, _drone.State.Position.Z);
        GD.Print($"[game-auto] фаза {_autoPhase} ({tag}): t={_autoTotal:F0}с " +
                 $"pos=({_drone.State.Position.X:F0},{_drone.State.Position.Y:F0},{_drone.State.Position.Z:F0}) " +
                 $"AGL={agl:F0} батарея={_drone.State.Battery:F0}% " +
                 $"квест={(q != null ? $"{q.Type} {q.ProgressText()}" : "—")}");
    }

    private int _autoPhotoIdx;

    private QuestTarget NextAutoPhotoTarget(Quest q)
    {
        int done = q.Type == "photo" ? q.PhotosTaken : (q.Done ? 1 : 0);
        if (q.Type == "search")
            return q.Targets[0];
        if (done >= q.Targets.Count) return null;
        // ближайшая неснятая цель
        QuestTarget best = null;
        float bd = float.MaxValue;
        for (int i = done; i < q.Targets.Count; i++)
        {
            float d = _drone.State.Position.DistanceTo(q.Targets[i].WorldPos);
            if (d < bd) { bd = d; best = q.Targets[i]; }
        }
        return best;
    }

    private int _photoQuestIdx()
    {
        for (int i = 0; i < _lineup.Count; i++)
            if (_lineup[i].Type is "photo" or "search") return i;
        return 0;
    }

    private async void FinishAuto(int exitCode, string reason)
    {
        _autoShots++;
        GD.Print($"[game-auto] завершение: код {exitCode} {reason ?? ""} · " +
                 $"время {_autoTimer:F0} с · фаза {_autoPhase}");
        GD.Print($"[game-auto] телеметрия: pos={_drone.State.Position} " +
                 $"yaw={_drone.State.Yaw:F2} battery={_drone.State.Battery:F1}% " +
                 $"landed={_drone.Landed} crashed={_drone.Crashed}");
        var q = _hud.ActiveQuest;
        GD.Print($"[game-auto] квест: {q?.Title ?? "—"} · " +
                 $"{(q != null ? q.ProgressText() : "")} · done={q?.Done} failed={q?.Failed}");
        GD.Print($"[game-auto] профиль: {_profile.ToJson()}");
        if (!_autoSmoke)
        {
            try
            {
                await _capture(Path.Combine(_shotDir, "game_auto_3_landing.png"));
            }
            catch (Exception ex) { GD.Print($"[game-auto] кадр не снят: {ex.Message}"); }
        }
        GetTree().Quit(exitCode);
    }
}

/// <summary>Мелкий хелпер: есть ли непустая строка (для env).</summary>
internal static class GameEnvExt
{
    public static bool HasText(this string s) => !string.IsNullOrWhiteSpace(s);
}
