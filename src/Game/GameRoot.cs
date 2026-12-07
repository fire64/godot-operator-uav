using Godot;
using System;
using System.Linq;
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

    // v0.99: настройки (settings.json: аудио/геймплей/биндинги) и экран настроек
    private GameSettings _settings;
    private SettingsScreen _settingsScreen;
    private bool _settingsOpen;

    // v1.00: экран прогресса (ачивки/статистика/лидерборд) + очки сессии
    private ProgressScreen _progressScreen;
    private bool _progressOpen;
    private bool _progressFromBoard;
    private int _lastSessionScore;

    private readonly bool _auto;
    private readonly bool _autoSmoke;
    private float _autoPhase;
    private float _autoTimer;
    private int _autoShots;
    private float _autoPhotoCooldown;
    private float _autoTotal;
    private float _respawnTimer = -1f;

    // v0.89: боевой блок (бомбометание, корректировка, камикадзе, ПВО/РЭБ)
    private CombatDirector _combat;
    private string _ammoSel = AmmoCatalog.BombSmall;
    private bool _kamikazeMode;
    private DroneConfig _savedConfig;          // конфиг до входа в FPV-режим
    private float _kamikazeRespawn = -1f;
    private bool _ewJammed;
    private float _cfgGpsBrake = 2.4f;         // GPS-торможение вне зон РЭБ
    private bool _autoStrike;                  // GOR_GAME_AUTO=strike
    // v0.90: пробоина FPV-захода и CI-сценарии bomb/fpv
    private bool _autoBomb, _autoFpv;
    private readonly string _builtLocationKey;   // v0.93: ключ локации построенного мира
    private bool _autoTraining;                  // v0.93: CI-прогон курсов оператора
    private float _dbgBombT;                     // v0.93.2: таймер диагностики прицела
    private float _supplyCdT;                    // v0.93.1: кулдаун пополнения склада
    private TrackRecorder _track;                // v0.94: GPX-трек полёта
    private double _trackT;                      // накопитель интервала записи (1 с)
    private readonly List<Vector3> _trackWorld = new();  // v0.95: след для радара
    // v0.96: реплей GPX-трека — камера прокручивает записанную траекторию
    private TrackReplayPlayer _replay;           // активный плеер (null — полёт)
    private string _lastTrackPath;               // последний сохранённый GPX (P после посадки)
    private readonly string _replayCinematic;    // CI: GOR_REPLAY_TRACK=<файл.gpx>
    private float _replaySpeed = 1f;             // множитель (P: 1→4→10→1)
    private float _replayShotT;                  // таймер снимков CI
    private int _replayShots;                    // счётчик снимков CI
    private bool _ghostOn;                     // стены цели «призрачны» у входа
    private int _kamikazeAttempts;             // лимит рам в CI-сценарии
    private int _bombAttempts;
    private double _hbNextWallMs;              // CI-сердцебиение: доказательство живых кадров
    private bool _concealed;                   // v0.91: дрон в дымовой завесе
    private bool _fpvInside;                   // v0.91: FPV внутри следа цели (пробитие)
    // v0.97: Steam — ачивки/статистика/лидерборд/облако/presence.
    // Graceful degradation: без GodotSteam — offline-first (очередь в
    // steam_state.json), без GOR_STEAM_OFF=1 — полностью выключен.
    private SteamService _steam;
    private MissionScore _session;             // итоги полёта → очки лидерборда
    private bool _steamWasLanded = true;       // переход «на земле → в воздухе»
    private float _steamPresenceT;             // троттлинг Rich Presence (5 с)
    // v0.98: Steam Inventory — промо-предметы и расходники (см. SteamInit)
    private SteamInventoryService _inv;

    // Вид камеры
    public enum ViewMode { Fpv, Chase, GroundStation }
    private ViewMode _view = ViewMode.Chase;
    private Vector3 _chasePos;
    private bool _chaseInit;
    private float _baseFov = 78f;

    private bool _mouseCaptured;
    private float _mouseYawAccum;
    private float _mouseGimbalDelta;
    // v0.99: чувствительность мыши — множители из настроек (×1 = прежние константы)
    private float _mouseYawSens = 0.0035f;
    private float _mouseGimbalSens = 0.12f;
    private bool InvertMouseY => _settings?.Gameplay.InvertMouseY == true;

    private static float EnvF(string name, float def) =>
        float.TryParse(System.Environment.GetEnvironmentVariable(name),
            System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out float v) ? v : def;

    public GameRoot(Main main, FreeFlyCamera cam, Func<string, Task> capture,
        Func<float, float, float> groundAt, OsmData osm, TerrainData grid,
        OsmGeoFrame frame, float extent, Vector3 focusPoint, string shotDir,
        string builtLocationKey = "gorno-altaysk")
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
        _builtLocationKey = builtLocationKey;
        string auto = System.Environment.GetEnvironmentVariable("GOR_GAME_AUTO") ?? "";
        // v0.93-фикс: в списке не было "auto" — сценарий фото-CI молча деградировал
        // в режим меню (без MENU_SHOT он не завершается → таймаут CI)
        _auto = auto is "1" or "auto" or "smoke" or "strike" or "bomb" or "fpv" or "training";
        _autoSmoke = auto == "smoke";
        _autoStrike = auto == "strike";
        _autoBomb = auto == "bomb";
        _autoFpv = auto == "fpv";
        // v0.93: CI-прогон курсов оператора — авто проходит урок 1
        // (фото → возврат → посадка → зачёт квеста с RequireLanding)
        _autoTraining = auto == "training";
        // v0.96: CI-режим реплея — GOR_REPLAY_TRACK=<файл.gpx>: камера
        // прокручивает трек, снимки GOR_REPLAY_SHOT_SEC, выход Quit(0/1)
        _replayCinematic = System.Environment.GetEnvironmentVariable("GOR_REPLAY_TRACK") ?? "";
        int seed = (int)EnvF("GOR_GAME_SEED", 20261203f);
        _rng = new Random(seed);
        // ProcessMode.Always: работать при паузе дерева (доска заданий не
        // останавливает физику неба/стриминга Main; квест — да).
        ProcessMode = ProcessModeEnum.Always;
    }

    public override void _Ready()
    {
        // v0.97: Steam до загрузки профиля — облако может поднять сейв
        // на новой машине (без GodotSteam — offline-first, без него — off)
        SteamInit();
        SteamCloudPullProfile();
        _profile = GameProfile.Load();
        SteamInvApplyCosmetics();   // v0.98: косметика инвентаря → ангар профиля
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
        _hud.ProgressRequested += () => ShowProgress(fromBoard: true);   // v1.00

        // v0.87: звуковая система (мотор/ветер/город/трафик/UI)
        _audio = new GameAudio();
        AddChild(_audio);
        _audio.Setup(_drone, _ground);
        _audio.SetPropQuietness(_profile.PropTier);   // v0.88: тихие винты

        // v0.99: настройки загружаются всегда (и в auto-CI без меню — биндинги
        // читаются в вводе); громкости применяются к шинам сразу
        _settings = GameSettings.Load();
        _audio.ApplySettings(_settings.Audio);
        ApplyGameplaySettings();
        // v1.00: разрешение/режим окна/антиалиасинг — до первого кадра
        DisplaySettings.Apply(_settings.Display, GetViewport());

        // v0.89: боевой директор — состояния зданий, взрывы, бомбы, ПВО
        _cfgGpsBrake = _config.GpsBrake;
        _combat = new CombatDirector(_osm, _collision, _ground, _audio);
        AddChild(_combat);
        _combat.HomePad = home;
        _combat.StrikeDone += OnStrikeResult;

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
            // v1.00: снимок доски квестов в полёте (нужен авто-режим — карточки)
            if (EnvF("GOR_BOARD_SHOT", 0f) > 0f)
                _ = BoardShot();
        }
        else
        {
            // v0.96: CI-реплей — без меню, сразу запуск плеера по GPX-файлу
            if (_replayCinematic.Length > 0)
            {
                _started = true;
                _hud.Visible = true;
                Input.MouseMode = Input.MouseModeEnum.Captured;
                _mouseCaptured = true;
                StartReplayFromFile(_replayCinematic);
            }
            else
            {
                // v0.87: главное меню — игра стартует после «НАЧАТЬ ПОЛЁТ»
                _menu = new MainMenu { Audio = _audio };
                AddChild(_menu);
                _menu.StartRequested += OnMenuStart;   // v0.93: смена локации → пересборка мира
                _menu.HangarRequested += () => ShowHangar(fromMenu: true);
                // v0.99: экран настроек (видео/аудио/геймплей/биндинги)
                _menu.SettingsRequested += () => ShowSettings();
                // v1.00: экран прогресса (ачивки/статистика/лидерборд)
                _menu.ProgressRequested += () => ShowProgress(fromBoard: false);
                _menu.QuitRequested += () => GetTree().Quit();

                // v0.99: пользовательские настройки — до первого звука и подсказок
                // (загрузка и применение к шинам — выше, при создании _audio)
                _menu.SetHintsVisible(_settings.Gameplay.ShowHints);

                ShowMenu(first: true);
                if (EnvF("GOR_MENU_SHOT", 0f) > 0f)
                    _ = MenuShot();
                if (EnvF("GOR_HANGAR_SHOT", 0f) > 0f)
                    _ = HangarShot();
                if (EnvF("GOR_SETTINGS_SHOT", 0f) > 0f)
                    _ = SettingsShot();
                if (EnvF("GOR_PROGRESS_SHOT", 0f) > 0f)
                    _ = ProgressShot();
            }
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

    /// <summary>Снимки трёх вкладок экрана прогресса (GOR_PROGRESS_SHOT=1):
    /// progress_ach/stats/lb.png.</summary>
    private async System.Threading.Tasks.Task ProgressShot()
    {
        try
        {
            ShowProgress(fromBoard: false);
            string[] names = { "progress_ach", "progress_stats", "progress_lb" };
            for (int i = 0; i < 3; i++)
            {
                _progressScreen.SelectTab(i);
                for (int f = 0; f < 12; f++)
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                await _capture(Path.Combine(_shotDir, $"{names[i]}.png"));
                GD.Print($"[game] кадр прогресса сохранён: {names[i]}.png");
            }
            _progressScreen.Close();
        }
        catch (Exception ex)
        {
            GD.Print($"[game] кадры прогресса не сняты: {ex.Message}");
        }
        GetTree().Quit(0);
    }

    /// <summary>Снимок доски квестов в полёте (GOR_BOARD_SHOT=1, авто-режим):
    /// ждёт старт и линейку квестов → карточки board_quests.png.</summary>
    private async System.Threading.Tasks.Task BoardShot()
    {
        try
        {
            for (int i = 0; i < 600 && (_lineup.Count == 0 || !_hud.Visible); i++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            for (int i = 0; i < 45; i++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            _hud.ShowBoard(true);
            for (int i = 0; i < 15; i++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await _capture(Path.Combine(_shotDir, "board_quests.png"));
            GD.Print("[game] кадр доски квестов сохранён: board_quests.png");
            _hud.ShowBoard(false);
        }
        catch (Exception ex)
        {
            GD.Print($"[game] кадр доски не снят: {ex.Message}");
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
                       "Space фото · V вид · H возврат · P реплей · Tab задания", GameHudColorAccent());
    }

    /// <summary>«НАЧАТЬ ПОЛЁТ» (v0.93): если локация сменена в меню — сохранить
    /// профиль и пересобрать мир на новом центре (перезагрузка главной сцены),
    /// иначе обычный старт полёта.</summary>
    private void OnMenuStart()
    {
        if (_menu != null && _menu.SelectedLocation != _builtLocationKey)
        {
            _profile.LocationKey = _menu.SelectedLocation;
            _profile.Save();
            var loc = LocationCatalog.Find(_menu.SelectedLocation);
            GD.Print($"[game] смена локации: {_builtLocationKey} → {_menu.SelectedLocation} " +
                     $"({loc.NameRu}) — перезагрузка сцены");
            _audio?.UiClick();
            GetTree().ReloadCurrentScene();
            return;
        }
        HideMenu();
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

    // ------------------------------------------------------------------
    // Настройки (v0.99): экран из главного меню
    // ------------------------------------------------------------------

    /// <summary>Открыть экран настроек (из главного меню). Симуляция идёт
    /// фоном (как в меню); изменения применяются сразу.</summary>
    private void ShowSettings()
    {
        _settingsOpen = true;
        _menu?.Close();
        _menuOpen = false;
        if (_hud != null && _hud.BoardVisible) _hud.ShowBoard(false);
        if (_hud != null) _hud.Visible = false;
        if (_settingsScreen == null)
        {
            _settingsScreen = new SettingsScreen(_settings, _main.CurrentRenderSettings,
                () => _main.OnApplySettings(_main.CurrentRenderSettings, reload: false));
            _settingsScreen.Applied += OnSettingsApplied;
            _settingsScreen.Closed += CloseSettings;
            AddChild(_settingsScreen);
        }
        _settingsScreen.Open();
        Input.MouseMode = Input.MouseModeEnum.Visible;
    }

    /// <summary>Закрыть экран: вернуть меню (настройки открываются из него).</summary>
    private void CloseSettings()
    {
        if (!_settingsOpen) return;
        _settingsOpen = false;
        _settingsScreen.Close();
        ShowMenu(first: _menu != null && _menu.IsFirstStart);
    }

    // ------------------------------------------------------------------
    // Прогресс пилота (v1.00): ачивки/статистика/лидерборд
    // ------------------------------------------------------------------

    /// <summary>Открыть экран прогресса — из меню или с доски квестов.
    /// Симуляция продолжается (как меню/настройки); изменения не применяются.</summary>
    private void ShowProgress(bool fromBoard)
    {
        _progressFromBoard = fromBoard;
        _progressOpen = true;
        _menu?.Close();
        _menuOpen = false;
        if (_hud != null && _hud.BoardVisible) _hud.ShowBoard(false);
        if (_hud != null) _hud.Visible = false;
        _progressScreen ??= new ProgressScreen(_profile, _lastSessionScore);
        if (_progressScreen.GetParent() == null) AddChild(_progressScreen);
        _progressScreen.Closed += CloseProgress;
        _progressScreen.Open();
        Input.MouseMode = Input.MouseModeEnum.Visible;
    }

    /// <summary>Закрыть: с доски → доска, из меню → меню.</summary>
    private void CloseProgress()
    {
        if (!_progressOpen) return;
        _progressOpen = false;
        if (_progressFromBoard)
        {
            _hud.Visible = true;
            _hud.ShowBoard(true);
        }
        else
        {
            ShowMenu(first: _menu != null && _menu.IsFirstStart);
        }
    }

    /// <summary>v1.00: разблокировать ачивку — Steam-бэкенд + локальный профиль
    /// (экран прогресса читает именно профиль, Steam-очередь доставит позже).</summary>
    private void Unlock(string id)
    {
        if (_steam == null || !_steam.Achieve(id)) return;
        if (!_profile.Achievements.Contains(id))
        {
            _profile.Achievements.Add(id);
            _profile.Save();
        }
    }

    /// <summary>Экран применил аудио/геймплей/биндинги → перечитать в рантайме.</summary>
    private void OnSettingsApplied()
    {
        _audio.ApplySettings(_settings.Audio);
        ApplyGameplaySettings();
        // v1.00: разрешение/окно/антиалиасинг — применяются сразу
        DisplaySettings.Apply(_settings.Display, GetViewport());
    }

    /// <summary>Перечитать геймплей-настройки: чувствительность мыши,
    /// подсказки меню. Биндинги читаются из _settings.Bindings в вводе.</summary>
    private void ApplyGameplaySettings()
    {
        var gp = _settings.Gameplay;
        _mouseYawSens = 0.0035f * gp.MouseSensitivity;
        _mouseGimbalSens = 0.12f * gp.GimbalSensitivity;
        _menu?.SetHintsVisible(gp.ShowHints);
    }

    /// <summary>Снимки четырёх вкладок настроек (GOR_SETTINGS_SHOT=1):
    /// settings_video/audio/gameplay/keys.png.</summary>
    private async System.Threading.Tasks.Task SettingsShot()
    {
        try
        {
            ShowSettings();
            string[] names = { "settings_video", "settings_audio", "settings_gameplay", "settings_keys" };
            for (int i = 0; i < 4; i++)
            {
                _settingsScreen.SelectTab(i);
                for (int f = 0; f < 12; f++)
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                await _capture(Path.Combine(_shotDir, $"{names[i]}.png"));
                GD.Print($"[game] кадр настроек сохранён: {names[i]}.png");
            }
        }
        catch (Exception ex)
        {
            GD.Print($"[game] кадры настроек не сняты: {ex.Message}");
        }
        GetTree().Quit(0);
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
        // Автопрогон боевых CI-сценариев: боевые миссии открываются с ур. 3-5 —
        // для CI генерируем линейку от повышенного уровня.
        int needLevel = _autoStrike ? 4 : _autoBomb ? 4 : _autoFpv ? 5 : 0;
        int genLevel = needLevel > 0 ? Math.Max(_profile.Level, needLevel) : _profile.Level;
        string needType = _autoStrike ? "strike" : _autoBomb ? "bombing" : _autoFpv ? "kamikaze" : null;
        // v0.93: курсы оператора — первая сессия нового пилота начинается с
        // трёх уроков; CI-прогон training тоже получает линейку уроков,
        // остальные CI-сценарии ждут обычную линейку
        if ((!_auto || _autoTraining) && _profile.MissionsDone == 0 && _profile.Level == 1)
        {
            var training = QuestSystem.GenTrainingLineup(_osm, _frame, _ground, _drone.HomePos);
            if (training != null)
            {
                _lineup = training;
                foreach (var q in _lineup)
                {
                    q.Done = false;
                    q.Failed = false;
                }
                _hud.Lineup = _lineup;
                _hud.ActiveQuest = null;
                if (!quiet)
                    _hud.Toast("Курсы оператора: 3 урока — Tab", GameHudColorAccent());
                return;
            }
        }
        int seed = (int)EnvF("GOR_GAME_SEED", 20261203f) + genLevel * 7919 + _rng.Next(1, 99999);
        _lineup = QuestSystem.Generate(_osm, _frame, _ground, genLevel, seed, 3, _combat);
        // CI-сценарий: перегенерация, пока в линейке нет нужного боевого квеста
        if (needType != null)
            for (int attempt = 0; attempt < 8 && !_lineup.Any(q => q.Type == needType); attempt++)
            {
                seed += 31;
                _lineup = QuestSystem.Generate(_osm, _frame, _ground, genLevel, seed, 3, _combat);
            }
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
        // v0.89: боевые квесты — боеприпасы и угрозы
        if (q.IsCombat)
        {
            var cs0 = q.Combat;
            // CI-сценарии не проходят ангар: выдаём боеприпасы ДО проверки
            if (_auto && (q.Type == "bombing" || q.Type == "kamikaze") &&
                _profile.AmmoCount(cs0.AmmoId) < 3)
            {
                _profile.AddAmmo(cs0.AmmoId, 3 - _profile.AmmoCount(cs0.AmmoId));
                _profile.Save();
                GD.Print($"[game-auto] выданы боеприпасы для CI: {AmmoCatalog.NameOf(cs0.AmmoId)} " +
                         $"×{_profile.AmmoCount(cs0.AmmoId)}");
            }
            if (q.Type == "bombing" && _profile.AmmoCount(cs0.AmmoId) <= 0)
            {
                _hud.Toast($"Нет боеприпасов: {AmmoCatalog.NameOf(cs0.AmmoId)} — купите в ангаре (G)",
                    GameHudColorWarn());
                return;
            }
            if (q.Type == "kamikaze" && _profile.AmmoCount(AmmoCatalog.FpvFrame) <= 0)
            {
                _hud.Toast("Нет FPV-рам — купите в ангаре (G)", GameHudColorWarn());
                return;
            }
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

        // v0.89: боевая часть
        if (q.IsCombat)
        {
            var cs = q.Combat;
            cs.FireRound = 1;
            cs.FireRequested = false;
            cs.FireTimer = 0f;
            cs.DestroyedTargets = 0;
            _ammoSel = cs.AmmoId;
            _combat.Aaa.Clear();
            _combat.Ew.Clear();
            _combat.Integrity.Reset();
            _ghostOn = false;
            _collision.ClearGhosts();
            // CI-прогон корректировки проверяет поток миссии (recon→огонь→BDA);
            // выживание под ПВО не тестируется — в автопрогоне угрозы отключены
            if (!(_auto && (_autoStrike || _autoBomb || _autoFpv)))
            {
                if (cs.Aaa != null) _combat.Aaa.Add(cs.Aaa);
                if (cs.Ew != null) _combat.Ew.Add(cs.Ew);
            }
            if (cs.Aaa != null && !_auto)
                _hud.Toast("У цели стрелковое ПВО — не задерживайтесь в радиусе", GameHudColorWarn());
            if (cs.Ew != null && !_auto)
                _hud.Toast("На маршруте зона РЭБ — GPS и видео будут глушиться", GameHudColorWarn());

            // v0.93.1: полевой склад боеприпасов у пада — пополнение посадкой
            if (q.Type is "bombing" or "kamikaze" or "strike")
                _combat.SetupSupply(cs);

            if (q.Type == "kamikaze")
            {
                // v0.90: пробоина — ребро цели, обращённое к базе, «окно»
                var st = _combat.StateOf(cs.TargetWays[0]);
                if (st?.Poly != null)
                {
                    float gMin = _combat.GroundMin(st);
                    var toTarget = cs.TargetCenter - _drone.HomePos;
                    var approach = new Vector2(toTarget.X, toTarget.Z);
                    var (ep, nrm, _) = EntryFinder.EntryWindow(st.Poly, gMin, st.TopY, approach);
                    cs.EntryPos = ep;
                    cs.EntryInward = EntryFinder.InsidePoint(ep, nrm, 8f);
                    cs.EntrySet = true;
                    _combat.AttachEntryHole(ep, nrm);
                    // Зона пробития: стены цели прозрачны в радиусе 12 м от
                    // входа — подшаги физики и «взгляд вперёд» видят проём
                    _collision.SetGhostZone(cs.TargetWays[0], ep, 12f);
                    _ghostOn = true;
                    _hud.Toast($"Пробоина отмечена на стене «{st.NameRu}» — заходите через неё",
                        GameHudColorWarn());
                }
                _profile.ConsumeAmmo(AmmoCatalog.FpvFrame);
                cs.FramesLeft = _profile.AmmoCount(AmmoCatalog.FpvFrame);
                _profile.Save();
                EnterKamikaze();
            }
        }
        else
        {
            _combat.Aaa.Clear();
            _combat.Ew.Clear();
        }
    }

    private void AbandonQuest()
    {
        if (_hud.ActiveQuest is { } q && !q.Done && !q.Failed)
        {
            q.Active = false;
            q.Failed = false;
        _hud.ActiveQuest = null;
        _hud.Toast("Квест отменён");
        _combat?.Aaa.Clear();
        _combat?.Ew.Clear();
        _combat?.ClearSupply();     // v0.93.1: склад живёт только с миссией
        if (_kamikazeMode) ExitKamikaze();
        }
    }

    private void CompleteQuest(Quest q)
    {
        q.Active = false;
        q.Done = true;
        GD.Print($"[game] квест ВЫПОЛНЕН: {q.Title}");
        _audio?.QuestDone();
        // v0.89: выплаты боевых миссий умножаются на репутацию (0.8…1.2)
        float repF = _profile.ReputationFactor;
        int money = (int)MathF.Round(q.RewardMoney * repF / 10f) * 10;
        _profile.ApplyReward(money, (int)q.RewardXp);
        if (q.IsCombat)
        {
            _profile.CombatMissionsDone++;
            _profile.ApplyReputation(2);
        }
        _profile.Save();
        // v0.97: Steam — ачивки квеста/уровня/богатства, сессия, облако
        _session.QuestsDone++;
        if (q.IsCombat)
        {
            _session.CombatKills++;
            Unlock("ach_first_combat");
        }
        if (q.Type == "kamikaze") Unlock("ach_kamikaze");
        Unlock("ach_first_quest");
        if (_profile.MissionsDone >= 10) Unlock("ach_quest_10");
        if (_profile.Level >= 5) Unlock("ach_level5");
        if (_profile.Money >= 5000) Unlock("ach_rich");
        // v0.98: награды в Steam-инвентарь (идемпотентно, 1 шт за предмет)
        if (_profile.MissionsDone >= 10) SteamInvGrant("item_paint_camo", "10 квестов");
        if (_profile.Level >= 5) SteamInvGrant("item_decal_star", "уровень 5");
        if (_profile.Level >= 10) SteamInvGrant("item_paint_gold", "уровень 10");
        switch (q.Type)
        {
            case "bombing": SteamInvGrant("item_bomb_he_pack", "боевая миссия"); break;
            case "kamikaze": SteamInvGrant("item_frame_fpv", "миссия камикадзе"); break;
            case "search": SteamInvGrant("item_battery_full", "поиск выполнен"); break;
            case "patrol": SteamInvGrant("item_smoke_pack", "патруль выполнен"); break;
            case "delivery": SteamInvGrant("item_bomb_small_pack", "доставка выполнена"); break;
        }
        SaveSteamState();
        SteamCloudPushProfile();
        _hud.Toast($"Квест выполнен! +{money:F0}₽ +{q.RewardXp:F0}XP" +
                   (repF > 1.01f ? " (бонус репутации)" : repF < 0.99f ? " (урезано за репутацию)" : ""),
            new Color(0.4f, 0.95f, 0.5f));
        _combat?.Aaa.Clear();
        _combat?.Ew.Clear();
        _combat?.ClearSupply();     // v0.93.1: склад живёт только с миссией
        if (_kamikazeMode) ExitKamikaze();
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
        GD.Print($"[game] квест ПРОВАЛЕН: {q.Title} — {reason}");
        _audio?.QuestFail();
        _hud.ActiveQuest = null;
        _hud.Toast($"Квест провален: {reason}", GameHudColorBad());
        _combat?.Aaa.Clear();
        _combat?.Ew.Clear();
        _combat?.ClearSupply();     // v0.93.1: склад живёт только с миссией
        if (_kamikazeMode) ExitKamikaze();
        _session.QuestsFailed++;   // v0.97: Steam-сессия
        _profile.QuestsFailed++;   // v1.00: статистика (экран прогресса)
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
                    "strike" => true,      // recon и BDA — по фазе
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
        Unlock("ach_first_photo");   // v0.97
        _session.Photos++;

        if (q is { Done: false, Failed: false } && hit != null)
        {
            float radius = q.Radius + _profile.CameraRadiusBonus;
            float dH = new Vector2(pos.X - hit.WorldPos.X, pos.Z - hit.WorldPos.Z).Length();
            if (q.Type is "photo" or "search" or "strike")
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

                if (q.Type == "strike")
                {
                    // v0.89: корректировка — recon и BDA по фазе
                    var cs = q.Combat;
                    if (cs.Phase == "recon")
                    {
                        cs.Phase = "fire";
                        if (_auto) GD.Print("[game-auto] цель подтверждена (recon) → фаза огня");
                        _hud.Toast("Цель подтверждена — вызовите огонь (F)", new Color(0.4f, 0.95f, 0.5f));
                    }
                    else if (cs.Phase == "bda")
                    {
                        var st = _combat.StateOf(cs.TargetWays[0]);
                        if (st != null && st.Destroyed)
                        {
                            if (_auto) GD.Print("[game-auto] BDA: цель уничтожена");
                            _hud.Toast("BDA: цель уничтожена — подтверждено", new Color(0.4f, 0.95f, 0.5f));
                            CompleteQuest(q);
                        }
                        else if (cs.FireRound < 2)
                        {
                            cs.FireRound++;
                            cs.Phase = "fire";
                            cs.FireRequested = false;
                            q.PhotoMinAgl = 20f;
                            q.PhotoMaxAgl = 200f;
                            if (_auto) GD.Print("[game-auto] BDA: цель не уничтожена → 2-й заход");
                            _hud.Toast("BDA: цель не уничтожена — корректируйте огонь (F)",
                                GameHudColorWarn());
                        }
                        else
                        {
                            FailQuest(q, "цель не поражена за два захода огня");
                        }
                    }
                    else
                        _hud.Toast("Снимок сохранён (огонь ещё в пути)");
                }
                else
                {
                    q.PhotosTaken++;
                    if (_auto)
                        GD.Print($"[game-auto] снимок ЗАСЧИТАН: {hit.Name}, d={dH:F0} м, " +
                                 $"AGL={agl:F0} → {q.PhotosTaken}/{q.Targets.Count}");
                        if (q.Type == "photo")
                        {
                            _hud.Toast($"Снимок {hit.Name}: {q.PhotosTaken}/{q.Targets.Count}",
                                new Color(0.4f, 0.95f, 0.5f));
                            if (q.PhotosTaken >= q.Targets.Count)
                            {
                                // v0.93: учебные квесты — после снимков посадка
                                if (q.RequireLanding && !q.PhotosPhaseDone)
                                {
                                    q.PhotosPhaseDone = true;
                                    _hud.Toast("Съёмка засчитана — вернитесь на площадку (H) " +
                                               "и приземлитесь", new Color(0.4f, 0.95f, 0.5f));
                                }
                                else CompleteQuest(q);
                            }
                        }
                    else
                    {
                        _hud.Toast($"Объект найден и снят: {hit.Name}", new Color(0.4f, 0.95f, 0.5f));
                        CompleteQuest(q);
                    }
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
        GD.Print($"[game] крушение: pos=({pos.X:F0},{pos.Y:F0},{pos.Z:F0}) " +
                 $"hspeed={_drone.State.HorizontalSpeed:F1} climb={_drone.State.ClimbRate:F1} " +
                 $"impact={impact:F1} ямaAGL={(pos.Y - _ground(pos.X, pos.Z)):F0}");
        // v0.89: FPV-камикадзе — краш это подрыв рамы у цели, не авария
        if (_kamikazeMode)
        {
            HandleKamikazeImpact(pos);
            return;
        }
        _hud.Toast($"КРУШЕНИЕ! Удар {impact:F0} м/с — дрон списан", GameHudColorBad());
        _audio?.Crash();
        _profile.Crashes++;
        _profile.Money = Math.Max(0, _profile.Money - 100);
        _profile.Save();
        Unlock("ach_first_crash");   // v0.97
        _session.Crashes++;
        SaveSteamState();
        if (_hud.ActiveQuest is { Done: false, Failed: false } q)
            FailQuest(q, "крушение");
        _respawnTimer = 3.5f;
    }

    private void OnLanded()
    {
        var p = _drone.State.Position;
        // v0.94: закрыть GPX-трек и сохранить (посадка в любой точке)
        if (_track is { Closed: false } trk)
        {
            var (lLat, lLon) = _main.WorldToLatLon(p);
            trk.Close(lLat, lLon, p.Y);
            string dir = System.Environment.GetEnvironmentVariable("GOR_SHOT_DIR");
            if (string.IsNullOrEmpty(dir))
                dir = ProjectSettings.GlobalizePath("user://tracks");
            var path = trk.Save(dir, $"track_{DateTime.UtcNow:yyyyMMdd_HHmmss}");
            _lastTrackPath = path;   // v0.96: источник реплея (P)
            GD.Print($"[game] GPX-трек миссии: {path} ({trk.Count} точек)");
            _hud.Toast("Трек сохранён (GPX)", new Color(0.4f, 0.95f, 0.5f));
        }
        float dHome = new Vector2(p.X - _drone.HomePos.X, p.Z - _drone.HomePos.Z).Length();
        if (dHome < 8f)
        {
            if (_drone.State.Battery < 95f)
            {
                _drone.State.Battery = 100f;
                _hud.Toast("Батарея заменена (100%)", new Color(0.4f, 0.95f, 0.5f));
            }
            if (_drone.RthActive)
            {
                _hud.Toast("Возврат выполнен — дрон на площадке", new Color(0.4f, 0.95f, 0.5f));
                Unlock("ach_rth");   // v0.97
            }
            // v0.93: учебный квест — финал после посадки (снимки уже засчитаны)
            if (_hud.ActiveQuest is { Done: false, Failed: false } tq &&
                tq.RequireLanding && tq.PhotosPhaseDone)
                CompleteQuest(tq);
        }
    }

    // ------------------------------------------------------------------
    // Реплей GPX-трека (v0.96)
    // ------------------------------------------------------------------

    /// <summary>P: старт реплея — источник: текущий полёт (до посадки) либо
    /// последний сохранённый GPX; повторное P / Esc — выход.</summary>
    private void ToggleReplay()
    {
        if (_replay != null)
        {
            StopReplay();
            return;
        }
        List<TrackReplayer.Pt> pts = null;
        string src = null;
        if (_track is { Count: >= 2 } t)
        {
            pts = t.FullSnapshot();
            src = $"текущий полёт, {t.Count} точек";
        }
        else if (!string.IsNullOrEmpty(_lastTrackPath) &&
                 System.IO.File.Exists(_lastTrackPath))
        {
            var xml = System.IO.File.ReadAllText(_lastTrackPath);
            if (TrackReplayer.TryParseGpx(xml, out pts))
                src = System.IO.Path.GetFileName(_lastTrackPath);
        }
        else
        {
            src = null;
        }
        if (pts == null || pts.Count < 2)
        {
            _hud.Toast("Реплей недоступен — трек ещё не записан (посадка сохраняет GPX)");
            return;
        }
        StartReplay(pts, src);
        Unlock("ach_replay");   // v0.97
    }

    /// <summary>CI-режим: реплей GPX-файла; файл не читается / тркpt < 2 —
    /// exit 1, чтобы прогон покраснел (GOR_REPLAY_TRACK).</summary>
    private void StartReplayFromFile(string path)
    {
        try
        {
            var xml = System.IO.File.ReadAllText(path);
            if (!TrackReplayer.TryParseGpx(xml, out var pts))
            {
                GD.PrintErr($"[game] реплей-CI: в файле нет двух корректных trkpt: {path}");
                GetTree().Quit(1);
                return;
            }
            StartReplay(pts, System.IO.Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[game] реплей-CI: файл не прочитан: {path} ({ex.Message})");
            GetTree().Quit(1);
        }
    }

    /// <summary>Запуск плеера: (lat, lon, ele) → мировые точки через
    /// Main.LatLonToWorld; ele — мировая высота дрона на момент записи (Y).
    /// Камеру сразу ставим на старт трека — без пролёта с позиции дрона.</summary>
    private void StartReplay(List<TrackReplayer.Pt> pts, string src)
    {
        var world = new List<TrackReplayPlayer.Wpt>(pts.Count);
        foreach (var p in pts)
        {
            var w = _main.LatLonToWorld(p.Lat, p.Lon);
            world.Add(new TrackReplayPlayer.Wpt { T = p.TSec, X = w.X, Y = p.AltM, Z = w.Z });
        }
        float lenM = 0f;
        for (int i = 1; i < world.Count; i++)
            lenM += new Vector3(world[i].X - world[i - 1].X,
                                world[i].Y - world[i - 1].Y,
                                world[i].Z - world[i - 1].Z).Length();
        _replay = new TrackReplayPlayer(world) { Speed = _replaySpeed };
        // v0.96: GOR_REPLAY_SPEED — переопределение множителя для CI (llvmpipe
        // даёт delta ~0.05 с: без ускорения трек растягивается в 20 раз)
        float envSpeed = EnvF("GOR_REPLAY_SPEED", 0f);
        if (envSpeed > 0f) _replay.Speed = envSpeed;
        _replay.Sample(out float sx, out float sy, out float sz);
        _cam.GlobalPosition = new Vector3(sx, MathF.Max(sy, _ground(sx, sz) + 1.5f), sz);
        _audio.SetQuestBeacon(null);
        _hud.Toast($"РЕПЛЕЙ: {src} · {lenM / 1000f:F1} км · {_replay.TotalSec:F0} с · " +
                   "Esc — выход · P — скорость", GameHudColorAccent());
        GD.Print($"[game] реплей: {world.Count} точек, {lenM:F0} м, " +
                 $"{_replay.TotalSec:F0} с ({src})");
    }

    /// <summary>Выход из реплея: камера вернётся к дрону (chase пересчитает позицию).</summary>
    private void StopReplay()
    {
        if (_replay == null) return;
        _replay = null;
        _chaseInit = false;
        _hud.ModeText = "GPS";
        _hud.Toast("Реплей завершён", GameHudColorAccent());
    }

    /// <summary>Камера-«глаза» на траектории: позиция Catmull-Rom по времени
    /// записи, взгляд вперёд по касательной (чуть вниз). ele трека — высота
    /// в мире записи; защита от рельефа — не ниже грунта +1.5 м.</summary>
    private void ReplayCamera(float dt)
    {
        _replay.Sample(out float x, out float y, out float z);
        float g = _ground(x, z);
        if (y < g + 1.5f) y = g + 1.5f;
        var pos = new Vector3(x, y, z);
        _cam.GlobalPosition = pos;
        _cam.LookAt(pos + new Vector3(_replay.Fx, -0.18f, _replay.Fz), Vector3.Up);
        _cam.Fov = _baseFov;
        _hud.ModeText = $"REPLAY {_replay.Progress01() * 100f:F0}% " +
                        $"{_replay.TimeSec:F0}/{_replay.TotalSec:F0}с ×{_replay.Speed:F0}";
    }

    /// <summary>Снимок кадра реплея (CI): лог в стиле [shot], ошибки не валят прогон.</summary>
    private async System.Threading.Tasks.Task ReplayShotAsync(string name)
    {
        _replayShots++;
        for (int i = 0; i < 2; i++)
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        try
        {
            string full = System.IO.Path.Combine(_shotDir, name);
            await _capture(full);
            GD.Print($"[shot] {full}");
        }
        catch (Exception ex)
        {
            GD.Print($"[game] снимок реплея не снят: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------
    // Steam (v0.97): ачивки, статистика, лидерборд, облако, presence
    // ------------------------------------------------------------------

    /// <summary>Выбор бэкенда: GOR_STEAM_OFF=1 — полностью выключен;
    /// GOR_STEAM_MOCK=1 — mock для CI (вызовы в лог — доказательство);
    /// иначе GodotSteam-синглтон (без расширения — offline-first).
    /// AppID: GOR_STEAM_APPID (по умолчанию 2811500) + steam_appid.txt.
    /// Состояние — user://steam_state.json (ачивки) и steam_inv.json.</summary>
    private void SteamInit()
    {
        Action<string> log = s => GD.Print(s);
        if (System.Environment.GetEnvironmentVariable("GOR_STEAM_OFF") == "1")
        {
            GD.Print("[steam] выключен (GOR_STEAM_OFF=1)");
            return;
        }
        // v0.98: AppID 2811500 (страница игры опубликована); steam_appid.txt
        // рядом с project.godot создаётся, если отсутствует (dev-запуски)
        string appId = System.Environment.GetEnvironmentVariable("GOR_STEAM_APPID")
                       ?? "2811500";
        try
        {
            string appidPath = Godot.ProjectSettings.GlobalizePath("res://steam_appid.txt");
            if (!File.Exists(appidPath))
                File.WriteAllText(appidPath, appId);
            log($"[steam] AppID {appId} (steam_appid.txt)");
        }
        catch (Exception ex)
        {
            log($"[steam] steam_appid.txt: {ex.Message}");
        }
        ISteamBackend backend = System.Environment.GetEnvironmentVariable("GOR_STEAM_MOCK") == "1"
            ? new SteamMockBackend()
            : SteamGodotBridge.TryCreate(log);
        _steam = new SteamService(backend, log);
        _inv = new SteamInventoryService(backend, log);
        try
        {
            string statePath = Path.Combine(GameProfile.UserDirResolver(),
                SteamService.StateFileName);
            if (File.Exists(statePath))
                _steam.LoadState(File.ReadAllText(statePath));
            string invPath = Path.Combine(GameProfile.UserDirResolver(),
                SteamInventoryService.FileName);
            if (File.Exists(invPath))
                _inv.LoadState(File.ReadAllText(invPath));
        }
        catch (Exception ex)
        {
            GD.Print($"[steam] state не прочитан: {ex.Message}");
        }
        _steam.FlushPending();   // доставка offline-очередей прошлого запуска
        _inv.FlushPending();
        SaveSteamState();
    }

    /// <summary>steam_state.json (ачивки+статистика) и steam_inv.json
    /// (инвентарь): разблокировки + очереди.</summary>
    private void SaveSteamState()
    {
        if (_steam == null) return;
        try
        {
            File.WriteAllText(
                Path.Combine(GameProfile.UserDirResolver(), SteamService.StateFileName),
                _steam.StateJson());
            if (_inv != null)
                File.WriteAllText(
                    Path.Combine(GameProfile.UserDirResolver(), SteamInventoryService.FileName),
                    _inv.StateJson());
        }
        catch (Exception ex)
        {
            GD.Print($"[steam] state не сохранён: {ex.Message}");
        }
    }

    /// <summary>v0.98: промо-выдача предмета в Steam-инвентарь (идемпотентно:
    /// 1 шт на предмет), тост игроку и сохранение состояния. Косметика
    /// (окрасы/наклейки) сразу попадает в ангар профиля.</summary>
    private void SteamInvGrant(string apiName, string why)
    {
        if (_inv == null || !_inv.Grant(apiName)) return;
        var def = InventoryCatalog.Find(apiName);
        if (def is { Kind: "paint" or "decal" } && !_profile.Owns(def.EffectId))
        {
            _profile.OwnedItems.Add(def.EffectId);
            _profile.Save();
        }
        _hud.Toast($"Steam-инвентарь: {def?.NameRu} — награда ({why})",
            GameHudColorAccent());
        SaveSteamState();
    }

    /// <summary>v0.98: косметика из зеркала инвентаря → профиль (при старте:
    /// выдача могла случиться на другой машине / до обновления профиля).</summary>
    private void SteamInvApplyCosmetics()
    {
        if (_inv == null || _profile == null) return;
        bool changed = false;
        foreach (var kv in _inv.Mirror)
        {
            var def = InventoryCatalog.Find(kv.Key);
            if (def is { Kind: "paint" or "decal" } && kv.Value > 0 &&
                !_profile.Owns(def.EffectId))
            {
                _profile.OwnedItems.Add(def.EffectId);
                changed = true;
            }
        }
        if (changed) _profile.Save();
    }

    /// <summary>Облако → локальный профиль (первый запуск на новой машине:
    /// локального файла нет). Локальная копия всегда не старее — пуш после
    /// каждого Save; ts-мерж (UseCloudCopy) — в data-only, на будущее.</summary>
    private void SteamCloudPullProfile()
    {
        if (_steam == null) return;
        try
        {
            byte[] cloud = _steam.CloudPull(SteamService.ProfileCloudName);
            if (cloud == null || cloud.Length == 0) return;
            string local = GameProfile.DefaultPath();
            if (File.Exists(local)) return;
            File.WriteAllBytes(local, cloud);
            GD.Print("[steam] профиль восстановлен из облака (Steam Cloud)");
        }
        catch (Exception ex)
        {
            GD.Print($"[steam] cloud pull: {ex.Message}");
        }
    }

    /// <summary>Локальный профиль → облако (после важных событий: квест,
    /// посадка, покупка в ангаре).</summary>
    private void SteamCloudPushProfile()
    {
        if (_steam == null) return;
        try
        {
            _steam.CloudPush(SteamService.ProfileCloudName,
                File.ReadAllBytes(GameProfile.DefaultPath()));
        }
        catch (Exception ex)
        {
            GD.Print($"[steam] cloud push: {ex.Message}");
        }
    }

    /// <summary>Конец полётной сессии (посадка): сабмит очков лидерборда,
    /// статистика Steam, сохранение состояния ачивок и облака профиля.</summary>
    private void SteamMissionEnd()
    {
        if (_steam == null) return;
        _lastSessionScore = _steam.SubmitMissionScore(_session);   // v1.00: для экрана прогресса
        _steam.SubmitScore(SteamService.DistanceBoard, _session.DistanceM);
        // v1.00: локальные личные рекорды (экран «Лидерборд» без Steam)
        bool rec = ProgressService.RecordScore(_profile, "mission_score", _lastSessionScore);
        rec |= ProgressService.RecordScore(_profile, SteamService.DistanceBoard, _session.DistanceM);
        if (rec) _profile.Save();
        _steam.SetStat("photos_total", _profile.PhotosTotal);
        _steam.SetStat("missions_done", _profile.MissionsDone);
        _steam.SetStat("crashes_total", _profile.Crashes);
        _steam.SetStat("strikes_total", _profile.StrikesTotal);
        _steam.SetStat("distance_m", (int)(_profile.DistanceKm * 1000.0));
        _steam.StoreStats();
        SaveSteamState();
        SteamCloudPushProfile();
    }

    // ------------------------------------------------------------------
    // Боевые действия (v0.89)
    // ------------------------------------------------------------------

    /// <summary>F — боевая кнопка: детонация камикадзе, вызов огня, сброс бомбы.</summary>
    private void CombatAction()
    {
        if (_drone.Crashed || _drone.Landed) return;
        if (_kamikazeMode)
        {
            _drone.ForceCrash(16f);   // → OnCrash → HandleKamikazeImpact → взрыв
            return;
        }
        var q = _hud.ActiveQuest;
        if (q is { Done: false, Failed: false } && q.Type == "strike")
        {
            var cs = q.Combat;
            if (cs.Phase == "fire" && !cs.FireRequested)
            {
                cs.FireRequested = true;
                cs.FireTimer = cs.FireDelaySec;
                _hud.Toast($"Координаты переданы — огонь на подходе ({cs.FireDelaySec:F0} с)",
                    GameHudColorWarn());
            }
            else if (cs.Phase == "recon")
                _hud.Toast("Сначала выявите цель — снимок (Space)", GameHudColorWarn());
            else if (cs.Phase == "bda")
                _hud.Toast("Оцените результат залпа — снимок цели (Space)", GameHudColorWarn());
            return;
        }
        if (q is { Done: false, Failed: false } && q.Type == "bombing")
        {
            var cs = q.Combat;
            if (_profile.AmmoCount(cs.AmmoId) <= 0 &&
                _inv != null && _inv.TryTake(
                    _inv.FirstConsumableByEffect(cs.AmmoId) ?? "", out var ipx))
            {
                // v0.98: авто-расход пакета боеприпасов из Steam-инвентаря
                _profile.AddAmmo(ipx.EffectId, ipx.Count);
                _profile.Save();
                SaveSteamState();
                _hud.Toast($"Из Steam-инвентаря: +{ipx.Count} × {AmmoCatalog.NameOf(ipx.EffectId)}",
                    GameHudColorAccent());
            }
            if (_profile.AmmoCount(cs.AmmoId) <= 0)
            {
                _hud.Toast($"Боеприпасы кончились: {AmmoCatalog.NameOf(cs.AmmoId)}",
                    GameHudColorWarn());
                return;
            }
            float agl = _drone.State.Position.Y - _ground(_drone.State.Position.X, _drone.State.Position.Z);
            if (agl < 40f || agl > 160f)
            {
                _hud.Toast($"Сброс с высоты 40–160 м (сейчас {agl:F0})", GameHudColorWarn());
                return;
            }
            _profile.ConsumeAmmo(cs.AmmoId);
            _profile.StrikesTotal++;
            _profile.Save();
            if (_profile.StrikesTotal >= 10) Unlock("ach_strikes_10");   // v0.97
            _combat.DropBomb(_drone.State.Position, BombVelocity(),
                cs.AmmoId, cs.TargetWays[Math.Min(cs.DestroyedTargets, cs.TargetWays.Count - 1)],
                q.Night);
            _hud.Toast("Бомба сброшена — баллистика с учётом ветра", GameHudColorWarn());
            return;
        }
        // Без боевого квеста: свободный сброс выбранного боеприпаса (ROE действует!)
        if (AmmoCatalog.Find(_ammoSel).damage <= 0f && _profile.AmmoCount(_ammoSel) > 0)
        {
            _profile.ConsumeAmmo(_ammoSel);
            _profile.Save();
            _combat.DropBomb(_drone.State.Position, BombVelocity(), _ammoSel, 0, false);
            _hud.Toast("Дымовая кассета сброшена");
            return;
        }
        if (_profile.AmmoCount(_ammoSel) > 0)
        {
            _profile.ConsumeAmmo(_ammoSel);
            _profile.StrikesTotal++;
            _profile.Save();
            if (_profile.StrikesTotal >= 10) Unlock("ach_strikes_10");   // v0.97
            _combat.DropBomb(_drone.State.Position, BombVelocity(), _ammoSel, 0, false);
            _hud.Toast($"Свободный сброс: {AmmoCatalog.NameOf(_ammoSel)} — ROE учитывается!",
                GameHudColorWarn());
        }
        else if (_inv != null && _inv.TryTake(
                     _inv.FirstConsumableByEffect(_ammoSel) ?? "", out var fpx))
        {
            // v0.98: свободный сброс — пакет из Steam-инвентаря
            _profile.AddAmmo(fpx.EffectId, fpx.Count);
            _profile.ConsumeAmmo(_ammoSel);
            _profile.StrikesTotal++;
            _profile.Save();
            SaveSteamState();
            if (_profile.StrikesTotal >= 10) Unlock("ach_strikes_10");
            _combat.DropBomb(_drone.State.Position, BombVelocity(), _ammoSel, 0, false);
            _hud.Toast($"Из Steam-инвентаря: +{fpx.Count} × {AmmoCatalog.NameOf(fpx.EffectId)}",
                GameHudColorAccent());
        }
        else
            _hud.Toast($"Нет боеприпасов: {AmmoCatalog.NameOf(_ammoSel)} — ангар (G), выбор (X)",
                GameHudColorWarn());
    }

    /// <summary>Скорость бомбы при сбросе: горизонтальная + вертикальная дрона.</summary>
    private Vector3 BombVelocity() =>
        new(_drone.State.Velocity.X, _drone.State.ClimbRate, _drone.State.Velocity.Z);

    /// <summary>X — выбор боеприпаса (среди имеющихся бомб/дымов).</summary>
    private void CycleAmmo()
    {
        string[] order = { AmmoCatalog.BombSmall, AmmoCatalog.BombHe, AmmoCatalog.SmokeGrenade };
        var owned = order.Where(a => _profile.AmmoCount(a) > 0).ToList();
        if (owned.Count == 0)
        {
            _hud.Toast("Боеприпасов нет — купите в ангаре (G)", GameHudColorWarn());
            return;
        }
        int i = owned.IndexOf(_ammoSel);
        _ammoSel = owned[(i + 1) % owned.Count];
        _hud.Toast($"Выбрано: {AmmoCatalog.NameOf(_ammoSel)} ×{_profile.AmmoCount(_ammoSel)}",
            GameHudColorAccent());
    }

    // --- FPV-камикадзе ------------------------------------------------------

    /// <summary>Вход в односторонний режим FPV: разогнанная рама без GPS-удержания.</summary>
    private void EnterKamikaze()
    {
        _savedConfig = _drone.Config;
        _drone.Config = new DroneConfig
        {
            MaxTiltDeg = 55f,
            MaxTiltSportDeg = 70f,
            MaxClimb = 10f,
            MaxClimbSport = 14f,
            MaxDescend = 12f,
            YawRateDeg = 200f,
            MaxSpeed = 26f,
            MaxSpeedSport = 33f,
            TiltResponse = 8f,
            VerticalResponse = 5f,
            YawResponse = 9f,
            GpsBrake = 0.6f,
            DragCoef = 0.008f,
            HoverFlightSec = 300f,
        };
        _kamikazeMode = true;
        _drone.NoAvoid = true;   // летим в пробоину намеренно
        _view = ViewMode.Fpv;
        _baseFov = 92f;
        _drone.CancelRth();
        _hud.Toast($"FPV-рама «Стриж» активна: быстрый разгон, возврата нет. " +
            $"{KeyBindings.KeyLabel(_settings.Bindings.KeyOf("combat"))} — детонация",
            GameHudColorWarn());
    }

    private void ExitKamikaze()
    {
        if (!_kamikazeMode) return;
        _kamikazeMode = false;
        _ghostOn = false;
        _collision?.ClearGhosts();   // пробитие снято — стены снова твёрдые
        _drone.NoAvoid = false;
        if (_savedConfig != null)
        {
            _drone.Config = _savedConfig;
            _config = _savedConfig;
        }
        _view = ViewMode.Chase;
        _baseFov = 78f;
    }

    /// <summary>Подрыв рамы (краш в FPV-режиме): взрыв у цели, оценка, след. рама.</summary>
    private void HandleKamikazeImpact(Vector3 pos)
    {
        var q = _hud.ActiveQuest;
        if (q is { Done: false, Failed: false } kq && kq.Type == "kamikaze")
        {
            var cs = kq.Combat;
            var res = _combat.ExplodeAt(pos + new Vector3(0f, 0.3f, 0f),
                AmmoCatalog.FpvFrame, cs.TargetWays[0], kq.Night, kamikaze: true);
            if (res.TargetDestroyed)
            {
                ExitKamikaze();
                CompleteQuest(kq);
                return;
            }
            if (_profile.AmmoCount(AmmoCatalog.FpvFrame) > 0)
            {
                _hud.Toast("Промах — рама потеряна. Следующая запустится автоматически",
                    GameHudColorWarn());
                _kamikazeRespawn = 3f;
                return;
            }
            ExitKamikaze();
            FailQuest(kq, "FPV-рамы кончились, цель не поражена");
            return;
        }
        // Рама без активного квеста — списываем как краш без штрафа (расходник)
        ExitKamikaze();
        _hud.Toast("FPV-рама потеряна", GameHudColorWarn());
        _respawnTimer = 3.5f;
    }

    /// <summary>Результат взрыва (из CombatDirector): ROE-вердикт, штрафы,
    /// репутация, счёт целей бомбометания.</summary>
    private void OnStrikeResult(StrikeResult res)
    {
        _profile.ApplyReputation(res.ReputationDelta);
        if (res.MoneyFine > 0)
            _profile.Money = Math.Max(0, _profile.Money - res.MoneyFine);
        if (res.Roebreak) _profile.RoeViolations++;
        _profile.Save();
        _hud.Toast($"{res.VerdictTitle} — {res.VerdictText}",
            res.Roebreak ? GameHudColorBad()
                : res.TargetHit ? new Color(0.4f, 0.95f, 0.5f) : GameHudColorWarn());

        var q = _hud.ActiveQuest;
        if (q is { Done: false, Failed: false } aq && aq.IsCombat)
        {
            if (res.Roebreak)
            {
                FailQuest(aq, "нарушение правил применения (гражданские)");
                return;
            }
            if (aq.Type == "bombing" && res.TargetDestroyed)
            {
                aq.Combat.DestroyedTargets++;
                if (aq.Combat.DestroyedTargets >= aq.Combat.TargetWays.Count)
                    CompleteQuest(aq);
                else if (_profile.AmmoCount(aq.Combat.AmmoId) == 0 && _combat.BombsInFlight == 0)
                    FailQuest(aq, "боеприпасы кончились");
            }
            if (aq.Type == "strike" && res.TargetDestroyed)
                _hud.Toast("Цель поражена огнём — подтвердите BDA снимком (Space)",
                    new Color(0.4f, 0.95f, 0.5f));
        }
    }

    // ------------------------------------------------------------------
    // Ввод
    // ------------------------------------------------------------------

    public override void _UnhandledInput(InputEvent e)
    {
        // v1.00: экран прогресса — Esc закрывает
        if (_progressOpen)
        {
            if (e is InputEventKey pk && pk.Pressed && !pk.Echo && pk.Keycode == Key.Escape)
                CloseProgress();
            return;
        }
        // v0.99: экран настроек — Esc закрывает (режим захвата клавиши
        // потребляет Esc сам в SettingsScreen._UnhandledKeyInput)
        if (_settingsOpen)
        {
            if (e is InputEventKey sk && sk.Pressed && !sk.Echo && sk.Keycode == Key.Escape)
                CloseSettings();
            return;
        }
        // В ангаре — только Esc/G («Готово»); остальное глушим
        if (_hangarOpen)
        {
            if (e is InputEventKey hk && hk.Pressed && !hk.Echo &&
                (hk.Keycode == Key.Escape || hk.Keycode == _settings.Bindings.KeyOf("hangar")))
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
        // v0.96: в реплее — только P (скорость 1→4→10→1) и Esc (выход)
        if (_replay != null)
        {
            if (e is InputEventKey rk && rk.Pressed && !rk.Echo)
            {
                if (rk.Keycode == _settings.Bindings.KeyOf("replay"))
                {
                    _replaySpeed = _replaySpeed >= 10f ? 1f : _replaySpeed * 4f;
                    _replay.Speed = _replaySpeed;
                    _hud.Toast($"Скорость реплея ×{_replaySpeed:F0}", GameHudColorAccent());
                }
                else if (rk.Keycode == Key.Escape)
                {
                    StopReplay();
                    if (_replayCinematic.Length > 0)
                        GetTree().Quit(0);
                }
            }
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
                _mouseYawAccum += mm.Relative.X * _mouseYawSens;
                _mouseGimbalDelta += (InvertMouseY ? -1f : 1f) * mm.Relative.Y * _mouseGimbalSens;
                break;
            case InputEventKey k when k.Pressed && !k.Echo:
                // v0.99: действия через реестр биндингов (настройки → Клавиши);
                // Esc фиксирован, стрелки — фиксированные альтернативы в polling
                var b = _settings.Bindings;
                var kc = k.Keycode;
                if (kc == b.KeyOf("view"))
                {
                    _view = (ViewMode)(((int)_view + 1) % 3);
                    _chaseInit = false;
                    if (_view == ViewMode.Fpv) _baseFov = 78f;
                    _hud.Toast($"Вид: {_view switch { ViewMode.Fpv => "с дрона (FPV)", ViewMode.Chase => "от третьего лица", _ => "станция оператора" }}");
                }
                else if (kc == b.KeyOf("gimbal_up"))
                {
                    _drone.GimbalPitch += 6f;
                    _drone.ApplyGimbal();
                }
                else if (kc == b.KeyOf("gimbal_down"))
                {
                    _drone.GimbalPitch -= 6f;
                    _drone.ApplyGimbal();
                }
                else if (kc == b.KeyOf("photo"))
                {
                    TakePhoto();
                }
                else if (kc == b.KeyOf("home"))
                {
                    if (_kamikazeMode)
                    {
                        _hud.Toast("FPV-рама одноразовая — возврата нет. Боевая кнопка — детонация",
                            GameHudColorWarn());
                    }
                    else
                    {
                        if (_drone.RthActive) _drone.CancelRth();
                        else _drone.StartRth();
                        _hud.Toast(_drone.RthActive ? "ВОЗВРАТ НА БАЗУ (повтор — отмена)" : "RTH отменён",
                            GameHudColorWarn());
                    }
                }
                else if (kc == b.KeyOf("combat"))      // v0.89: боевая кнопка
                {
                    CombatAction();
                }
                else if (kc == b.KeyOf("ammo"))        // v0.89: выбор боеприпаса
                {
                    CycleAmmo();
                    _audio?.UiClick();
                }
                else if (kc == b.KeyOf("tasks"))
                {
                    _hud.ShowBoard(!_hud.BoardVisible);
                    _audio?.UiClick();
                }
                else if (kc == b.KeyOf("replay"))      // v0.96: реплей трека полёта
                {
                    ToggleReplay();
                    _audio?.UiClick();
                }
                else if (kc == b.KeyOf("hangar"))      // v0.88: ангар
                {
                    ShowHangar(fromMenu: false);
                    _audio?.UiClick();
                }
                else if (kc == Key.Escape)
                {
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

        // CI-сердцебиение (wall-clock): если его нет в логе — завис сам рендер,
        // а не логика автотеста (диагностика таймаутов под llvmpipe)
        if (_auto)
        {
            double nowMs = Time.GetTicksMsec();
            if (_hbNextWallMs == 0) _hbNextWallMs = nowMs + 5000;
            else if (nowMs > _hbNextWallMs)
            {
                _hbNextWallMs = nowMs + 5000;
                GD.Print($"[game] кадр жив: pos=({_drone.State.Position.X:F0}," +
                         $"{_drone.State.Position.Y:F0},{_drone.State.Position.Z:F0}) " +
                         $"фаза={_autoPhase} crashed={_drone.Crashed}");
            }
        }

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

        // --- v0.96: реплей GPX-трека — камера по записанной траектории ---
        // симуляция стоит (как в меню/ангаре), квесты и физика не тикают
        if (_replay != null)
        {
            _replay.Advance(dt);
            if (_replay.Finished)
            {
                StopReplay();
                if (_replayCinematic.Length > 0)
                {
                    GD.Print($"[game] реплей-CI завершён: {_replayShots} снимков, exit 0");
                    GetTree().Quit(0);
                }
                return;
            }
            ReplayCamera(dt);
            _audio.DronePos = _drone.State.Position;
            _audio.SetMotor(0f, running: false);
            _audio.SetWind(0f, 0f, 0f);
            // CI-снимки раз в GOR_REPLAY_SHOT_SEC секунд (реального времени)
            float shotEvery = EnvF("GOR_REPLAY_SHOT_SEC", 0f);
            if (_replayCinematic.Length > 0 && shotEvery > 0f)
            {
                _replayShotT += dt;
                if (_replayShotT >= shotEvery)
                {
                    _replayShotT = 0f;
                    _ = ReplayShotAsync($"replay_{_replayShots:00}.png");
                }
            }
            return;
        }

        // --- v0.93.1: полевой склад боеприпасов — пополнение посадкой ---
        // v0.94: складов может быть несколько (маршрут 40%/70% или у пада)
        if (_drone.Landed && _combat?.Supplies is { Count: > 0 })
        {
            _supplyCdT -= dt;
            var dp = _drone.State.Position;
            foreach (var sc in _combat.Supplies)
            {
                if (sc.RefillsLeft <= 0) continue;
                float dBox = new Vector2(dp.X - sc.Pos.X, dp.Z - sc.Pos.Z).Length();
                if (dBox >= SupplyCache.UseRadius || _supplyCdT > 0f) continue;
                _supplyCdT = 3f;
                sc.RefillsLeft--;
                _profile.AddAmmo(sc.AmmoId, SupplyCache.UnitsPerRefill);
                _profile.Save();
                if (_hud.ActiveQuest?.Combat is { } qcs)
                    qcs.FramesLeft = _profile.AmmoCount(AmmoCatalog.FpvFrame);
                _audio?.UiClick();
                _hud.Toast($"Склад: +{SupplyCache.UnitsPerRefill} " +
                           $"{AmmoCatalog.NameOf(sc.AmmoId)}" +
                           (sc.RefillsLeft > 0
                               ? $" (осталось {sc.RefillsLeft})"
                               : " — склад пуст"),
                           new Color(0.4f, 0.95f, 0.5f));
                if (_combat.Supplies.All(s => s.RefillsLeft <= 0))
                    _combat.ClearSupply();
                break;
            }
        }

        // --- v0.94: GPX-трек полёта (точка раз в 1 с, в полёте) ---
        // на земле не пишем; посадку закрывает OnLanded
        if (!_drone.Landed)
        {
            if (_steamWasLanded)   // v0.97: взлёт — новая сессия для Steam
            {
                _session = new MissionScore();
                Unlock("ach_first_flight");
            }
            _steamWasLanded = false;
            // новый трек на каждый полёт-цикл (посадка закрывает предыдущий)
            if (_track == null || _track.Closed)
            {
                _track = new TrackRecorder();
                _trackT = 0.0;
                _trackWorld.Clear();   // v0.95: след нового полёта с чистого листа
            }
            _trackT += dt;
            if (_trackT >= 1.0 && !_track.Closed)
            {
                _trackT = 0.0;
                var dp2 = _drone.State.Position;
                var (tLat, tLon) = _main.WorldToLatLon(dp2);
                _track.Add(tLat, tLon, dp2.Y);
                _trackWorld.Add(dp2);
                // v0.97: налёт сессии/профиля — очки лидерборда и ach_10km
                float seg = _trackWorld.Count >= 2
                    ? new Vector2(dp2.X - _trackWorld[^2].X,
                                  dp2.Z - _trackWorld[^2].Z).Length()
                    : 0f;
                _session.DistanceM += (int)seg;
                _profile.DistanceKm += seg / 1000.0;
                if (_profile.DistanceKm >= 10.0) Unlock("ach_10km");
                _hud.SetTrack(_trackWorld);   // v0.95: след на радаре
            }
        }
        else if (!_steamWasLanded)
        {
            _steamWasLanded = true;
            SteamMissionEnd();   // v0.97: посадка = конец сессии
        }

        // --- Возрождение после крушения ---
        if (_respawnTimer > 0f)
        {
            _respawnTimer -= dt;            if (_respawnTimer <= 0f)
            {
                _drone.Respawn(_drone.HomePos);
                _hud.Toast("Новый дрон на площадке");
            }
        }

        // --- v0.89: перезапуск FPV-рамы после промаха камикадзе ---
        if (_kamikazeRespawn > 0f)
        {
            _kamikazeRespawn -= dt;
            if (_kamikazeRespawn <= 0f && _hud.ActiveQuest is { Done: false, Failed: false } kq)
            {
                _drone.Respawn(_drone.HomePos);
                _profile.ConsumeAmmo(AmmoCatalog.FpvFrame);
                kq.Combat.FramesLeft = _profile.AmmoCount(AmmoCatalog.FpvFrame);
                _profile.Save();
                EnterKamikaze();
                _hud.Toast($"Новая рама запущена (осталось {kq.Combat.FramesLeft})",
                    GameHudColorAccent());
            }
            else if (_kamikazeRespawn <= 0f)
                ExitKamikaze();
        }

        // --- v0.90: зона пробоины FPV — позиционная, ставится при старте
        // миссии (SetGhostZone) и снимается в ExitKamikaze/CompleteQuest/FailQuest.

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
                // v0.99: газ/рыскание — по реестру биндингов (настройки → Клавиши)
                Climb = (Input.IsKeyPressed(_settings.Bindings.KeyOf("throttle_up")) ? 1f : 0f)
                        - (Input.IsKeyPressed(_settings.Bindings.KeyOf("throttle_down")) ? 1f : 0f),
                Yaw = (Input.IsKeyPressed(_settings.Bindings.KeyOf("yaw_left")) ? 1f : 0f)
                      - (Input.IsKeyPressed(_settings.Bindings.KeyOf("yaw_right")) ? 1f : 0f),
                // наклон/крен: основная клавиша из реестра + фиксированные
                // альтернативы (стрелки и IJKL не переназначаются)
                Pitch = (Input.IsKeyPressed(Key.Up) || Input.IsKeyPressed(Key.I) ||
                         Input.IsKeyPressed(_settings.Bindings.KeyOf("pitch_up")) ? 1f : 0f)
                        - (Input.IsKeyPressed(Key.Down) || Input.IsKeyPressed(Key.K) ||
                           Input.IsKeyPressed(_settings.Bindings.KeyOf("pitch_down")) ? 1f : 0f),
                Roll = (Input.IsKeyPressed(Key.Right) || Input.IsKeyPressed(Key.L) ||
                        Input.IsKeyPressed(_settings.Bindings.KeyOf("roll_right")) ? 1f : 0f)
                       - (Input.IsKeyPressed(Key.Left) || Input.IsKeyPressed(Key.J) ||
                          Input.IsKeyPressed(_settings.Bindings.KeyOf("roll_left")) ? 1f : 0f),
                Sport = Input.IsKeyPressed(_settings.Bindings.KeyOf("sport")),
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

        // --- v0.89: боевой тик — бомбы, залпы, ПВО, тряска ---
        if (_combat != null)
        {
            _combat.droneRef = _drone.State.Position;
            _combat.Wind2D = new Vector2(windNow.Vx, windNow.Vz);
            var actQ = _hud.ActiveQuest;
            bool nightNow = actQ?.Night == true;
            bool shotDown = _combat.Tick(dt, _drone.State.Position, nightNow);
            if (shotDown && !_drone.Crashed && !_kamikazeMode)
            {
                _drone.ShotDown();
                _hud.Toast("ДРОН СБИТ ОГНЁМ С ЗЕМЛИ!", GameHudColorBad());
            }

            // РЭБ: подавление GPS-удержания и видеолинка
            bool jammed = false;
            foreach (var z in _combat.Ew)
                if (z.Jammed(_drone.State.Position)) { jammed = true; break; }
            if (jammed != _ewJammed)
            {
                _ewJammed = jammed;
                _hud.EwActive = jammed;
                _audio?.SetEwStatic(jammed);
                _hud.Toast(jammed
                    ? "РЭБ: GPS-удержание и видеолинк подавлены — летите по камере!"
                    : "Выход из зоны РЭБ — связь восстановлена", GameHudColorWarn());
            }
            // GPS-торможение гасим в зоне РЭБ (дрон «плывёт» по инерции)
            _drone.Config.GpsBrake = _ewJammed ? 0f
                : _kamikazeMode ? 0.6f : _cfgGpsBrake;

            // v0.91: дымовая завеса — скрытие от ПВО; v0.92: дымка в кадре
            bool concealedNow = _combat.SmokeClouds.Count > 0 &&
                                _combat.SmokeConceals(_drone.State.Position);
            _hud.Concealed = concealedNow;
            if (concealedNow != _concealed)
            {
                _concealed = concealedNow;
                _hud.Toast(concealedNow
                    ? "ЗАВЕСА: дрон скрыт дымом — ПВО теряет цель"
                    : "Выход из дыма — дрон снова виден", GameHudColorWarn());
            }

            // v0.91: FPV-камикадзе влетел внутрь цели — звук пробития
            if (_kamikazeMode && _hud.ActiveQuest is { Done: false, Failed: false } bq &&
                bq.Type == "kamikaze")
            {
                int bi = _collision.IndexOfWay(bq.Combat.TargetWays[0]);
                bool inside = false;
                if (bi >= 0 && _collision.BuildingInfo(bi) is { } binf)
                    inside = WorldCollision.PointInPoly(binf.poly,
                        _drone.State.Position.X, _drone.State.Position.Z);
                if (inside && !_fpvInside)
                {
                    _fpvInside = true;
                    _audio?.BreachThud();
                        _hud.Toast("ПРОБИТИЕ: дрон внутри цели — детонация " +
                            $"({KeyBindings.KeyLabel(_settings.Bindings.KeyOf("combat"))})",
                        GameHudColorWarn());
                }
                else if (!inside)
                    _fpvInside = false;
            }
        }

        // --- v0.89: бомбовый прицел (только с бомбами в запасе) ---
        _hud.AmmoText = "";
        _hud.SightText = "";
        if (_combat != null && !_drone.Crashed)
        {
            float aglB = _drone.State.Position.Y - _ground(_drone.State.Position.X, _drone.State.Position.Z);
            bool bombOk = _profile.AmmoCount(_ammoSel) > 0 && aglB > 30f;
            if (bombOk)
            {
                _hud.AmmoText = $"F: {AmmoCatalog.NameOf(_ammoSel)} ×{_profile.AmmoCount(_ammoSel)}" +
                                $" · X — выбрать · целостность {_combat.Integrity.Value:F0}%";
                var (impact, tFall, _) = BombBallistics.PredictImpact(
                    _drone.State.Position, BombVelocity(), _combat.Wind2D, _ammoSel,
                    _ground(_drone.State.Position.X, _drone.State.Position.Z), 0.05f, 25f);
                float drift = new Vector2(impact.X - _drone.State.Position.X,
                    impact.Z - _drone.State.Position.Z).Length();
                _combat.UpdateSight(impact);
                _hud.SightText = $"ПРИЦЕЛ: падение через {tFall:F1} с · снос {drift:F0} м";
            }
            else
                _combat.ShowSight(false);
        }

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
        else if (_combat != null && _combat.Aaa.Count > 0 && _combat.Integrity.Value < 100f)
            _hud.SetWarning(_combat.Integrity.Dead
                ? "ПОВРЕЖДЕНИЯ КРИТИЧЕСКИЕ"
                : $"ОБСТРЕЛ С ЗЕМЛИ — целостность {_combat.Integrity.Value:F0}%",
                new Color(1f, 0.25f, 0.2f));
        else if (_ewJammed)
            _hud.SetWarning("РЭБ: GPS/видеолинк подавлены — летите по камере", GameHudColorWarn());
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
            case "strike":
            {
                // v0.89: таймер «огонь на подходе» → залп по цели
                var cs = q.Combat;
                if (cs.Phase == "fire" && cs.FireRequested)
                {
                    cs.FireTimer -= dt;
                    if (cs.FireTimer <= 0f)
                    {
                        _combat.QueueArtillery(cs.TargetCenter, cs.StrikesPlanned, 1.1f,
                            AmmoCatalog.BombHe, cs.TargetWays[0], q.Night, 14f);
                        cs.Phase = "bda";
                        q.PhotoMinAgl = 20f;
                        q.PhotoMaxAgl = 200f;
                        _hud.Toast("Залп ушёл — дым на цели. Оцените результат (Space)",
                            GameHudColorWarn());
                    }
                }
                break;
            }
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

        // v0.89: тряска от взрывов/обстрела (все виды камеры)
        // v0.99: тряску камеры можно отключить (настройки → геймплей)
        if (_combat != null && _combat.Shake > 0.01f && _settings.Gameplay.CameraShake)
        {
            var off = new Vector3(
                (float)(_rng.NextDouble() - 0.5),
                (float)(_rng.NextDouble() - 0.5),
                (float)(_rng.NextDouble() - 0.5)) * (_combat.Shake * 0.9f);
            _cam.GlobalPosition += off;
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
        // v0.98: авто-расход аккумулятора из Steam-инвентаря при разряде
        if (_inv != null && !_drone.Landed && _drone.State.Battery is > 0f and < 35f)
        {
            string pack = _inv.FirstConsumableByEffect("battery");
            if (pack != null && _inv.TryTake(pack, out var bfx))
            {
                _drone.State.Battery = 100f;
                SaveSteamState();
                _hud.Toast("Аккумулятор из Steam-инвентаря: заряд 100%",
                    GameHudColorAccent());
            }
        }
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

        // v0.97: Rich Presence — статус для списка друзей Steam (троттлинг 5 с)
        _steamPresenceT -= 1f;
        if (_steam != null && _steamPresenceT <= 0f)
        {
            _steamPresenceT = 5f;
            var hp = _drone.HomePos;
            var sp = _drone.State.Position;
            int dh = (int)new Vector2(sp.X - hp.X, sp.Z - hp.Z).Length();
            _steam.SetPresence(SteamScoring.PresenceText(
                _drone.Landed, _drone.RthActive,
                _hud.ActiveQuest is { Done: false, Failed: false } aq ? aq.Title : null,
                dh, null));
        }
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
        // Предохранитель: 420 с на весь сценарий (v0.93: GOR_AUTO_LIMIT —
        // подъём для медленных CI-хостов, где боевой цикл не сходится в 420 с)
        if (_autoTotal > EnvF("GOR_AUTO_LIMIT", 420f))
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
                    if (_autoStrike)
                    {
                        _autoPhase = 10;
                        int si = _typeQuestIdx("strike");
                        if (si < 0)
                        {
                            AutoTrace("боевых квестов в линейке нет → возврат");
                            _autoPhase = 3;
                        }
                        else
                        {
                            StartQuest(si);
                            AutoTrace("взлёт → корректировка огня");
                        }
                    }
                    else if (_autoBomb)
                    {
                        _autoPhase = 30;
                        int bi = _typeQuestIdx("bombing");
                        if (bi < 0)
                        {
                            AutoTrace("бомбометания в линейке нет → возврат");
                            _autoPhase = 3;
                        }
                        else
                        {
                            StartQuest(bi);
                            AutoTrace("взлёт → бомбометание");
                        }
                    }
                    else if (_autoFpv)
                    {
                        _autoPhase = 20;
                        int ki = _typeQuestIdx("kamikaze");
                        if (ki < 0)
                        {
                            AutoTrace("камикадзе в линейке нет → возврат");
                            _autoPhase = 3;
                        }
                        else
                        {
                            StartQuest(ki);
                            AutoTrace("взлёт → FPV-камикадзе через пробоину");
                        }
                    }
                    else
                    {
                        _autoPhase = 1;
                        if (_lineup.Count > 0) StartQuest(_photoQuestIdx());
                        AutoTrace("взлёт → квест");
                    }
                    CaptureAutoShot("game_auto_1_takeoff");
                }
                break;

            // ------------------------------------------------------------
            // v0.90: FPV-камикадзе через пробоину (GOR_GAME_AUTO=fpv)
            // ------------------------------------------------------------
            case 20: // набор к промежуточной точке перед целью
            {
                var q = _hud.ActiveQuest;
                if (q == null || q.Type != "kamikaze")
                {
                    AutoTrace($"камикадзе недоступен (q={(q != null ? q.Type : "null")}) → возврат");
                    _autoPhase = 3;
                    break;
                }
                var cs = q.Combat;
                if (!cs.EntrySet)
                {
                    AutoTrace("пробоина не рассчитана → возврат");
                    _autoPhase = 3;
                    break;
                }
                var nrm = (cs.EntryPos - cs.EntryInward).Normalized();
                var stage = cs.EntryPos + nrm * 55f + new Vector3(0f, 55f, 0f);
                _drone.AutoTarget = stage;
                _drone.AutoTargetAgl = 55f;
                _drone.AutoLand = false;
                _view = ViewMode.Fpv;
                float dStage = new Vector2(_drone.State.Position.X - stage.X,
                    _drone.State.Position.Z - stage.Z).Length();
                if (dStage < 14f)
                {
                    _autoPhase = 21;
                    AutoTrace("промточная — финальный заход в пробоину");
                }
                break;
            }

            case 21: // заход: вход → внутрь на 10 м → детонация
            {
                var q = _hud.ActiveQuest;
                if (q == null || q.Type != "kamikaze")
                {
                    _autoPhase = 3;
                    break;
                }
                var cs = q.Combat;
                _drone.AutoTarget = cs.EntryInward + new Vector3(0f, 1.2f, 0f);
                _drone.AutoTargetAgl = 2.5f;
                _drone.AutoLand = false;
                // Подрыв: рама дошла до внутренней точки (в здании, под крышей)
                float dGate = new Vector2(_drone.State.Position.X - cs.EntryInward.X,
                    _drone.State.Position.Z - cs.EntryInward.Z).Length();
                float dIn = new Vector2(_drone.State.Position.X - cs.TargetCenter.X,
                    _drone.State.Position.Z - cs.TargetCenter.Z).Length();
                var st = _combat.StateOf(cs.TargetWays[0]);
                float extent = st != null ? MathF.Sqrt(MathF.Max(st.AreaM2, 40f)) * 0.6f : 8f;
                if (dGate < 2.5f || dIn < extent)
                {
                    CaptureAutoShot("game_auto_6_fpv_inside");   // v0.91: вид изнутри цели
                    CombatAction();   // подрыв внутри следа — бонус ×1.25
                    _autoPhase = 22;
                    _autoTimer = 0f;
                }
                break;
            }

            case 22: // итог камикадзе: успех / следующая рама / провал
            {
                var q = _hud.ActiveQuest ?? _lineup.FirstOrDefault(x => x.Type == "kamikaze");
                _autoTimer += dt;
                if (_autoTimer > 1.5f)
                {
                    if (q is { Done: true })
                    {
                        AutoTrace("FPV-камикадзе: цель уничтожена подрывом изнутри");
                        FinishAuto(0, "· fpv ok");   // миссия доказана — посадку уже проверяют smoke/auto
                        _autoPhase = 5;
                    }
                    else if (q is { Failed: true } || _kamikazeAttempts >= 2)
                    {
                        AutoTrace($"FPV-камикадзе не доведён (done={q?.Done} failed={q?.Failed})");
                        _autoPhase = 3;
                    }
                    else if (q is { Done: false, Failed: false } aq && !_kamikazeMode)
                    {
                        _kamikazeAttempts++;
                        AutoTrace($"рама потеряна — запуск следующей (попытка {_kamikazeAttempts + 1})");
                        _autoPhase = 20;   // respawn-таймер запустит новую раму
                    }
                    else
                    {
                        // рама ещё летит (заход дольше ожидаемого) — ждём дальше
                        _autoTimer = 0f;
                    }
                }
                break;
            }

            // ------------------------------------------------------------
            // v0.90: бомбометание по прицелу (GOR_GAME_AUTO=bomb)
            // ------------------------------------------------------------
            case 30: // боевой курс: выйти на противоветровую сторону цели
            {
                var q = _hud.ActiveQuest;
                if (q == null || q.Type != "bombing")
                {
                    AutoTrace($"бомбометание недоступно (q={(q != null ? q.Type : "null")}) → возврат");
                    _autoPhase = 3;
                    break;
                }
                var cs = q.Combat;
                var target = cs.TargetCenter;
                // Оценка сноса бомбы: ветер × время падения со 100 м (~5.2 с)
                var wind2 = _combat.Wind2D;
                float drift = wind2.Length() * 5.2f;
                Vector2 wdir = wind2.Length() > 0.5f ? wind2.Normalized() : new Vector2(0, 1);
                var runStart = target - new Vector3(wdir.X, 0f, wdir.Y) * (drift + 30f);
                _drone.AutoTarget = new Vector3(runStart.X, 0f, runStart.Z);
                _drone.AutoTargetAgl = 100f;
                _drone.AutoLand = false;
                _view = ViewMode.Fpv;
                float dH = new Vector2(_drone.State.Position.X - runStart.X,
                    _drone.State.Position.Z - runStart.Z).Length();
                if (dH < 15f)
                {
                    _autoPhase = 31;
                    AutoTrace($"боевой курс: снос ~{drift:F0} м — идём через цель");
                }
                break;
            }

            case 31: // бомбардирский заход: сброс из расчётной точки висения
            {
                var q = _hud.ActiveQuest;
                if (q == null || q.Type != "bombing")
                {
                    _autoPhase = 3;
                    break;
                }
                var cs = q.Combat;
                var target = cs.TargetCenter;
                var wind2 = _combat.Wind2D;
                Vector2 wdir = wind2.Length() > 0.5f ? wind2.Normalized() : new Vector2(0, 1);
                // v0.93.2: финальная точка — АНАЛИТИЧЕСКАЯ позиция висения, из
                // которой бомба (vel≈0) ложит в цель: дрейф измеряется одним
                // PredictImpact от цели (движение бомбы в ветру нелинейно —
                // wind*tFall занижает), hold = target - drift. Симуляция
                // самотеста показала: на пролёте 16 м/с окна НЕТ (инерция
                // бомбы уносит точку падения на 50+ м) — окно существует
                // только у стоящего дрона. Дрон идёт на hold и сбрасывает
                // стоя; остаточная ошибка гасится коррекцией на останове.
                var (impTgtAuto, _, _) = BombBallistics.PredictImpact(
                    target, Vector3.Zero, wind2, cs.AmmoId,
                    _ground(target.X, target.Z), 0.05f, 25f);
                var hold = target - (impTgtAuto - target);
                _drone.AutoTarget = new Vector3(hold.X, 0f, hold.Z);
                _drone.AutoTargetAgl = 100f;
                _drone.AutoLand = false;

                // Ключевое: сброс по решению прицела — предсказанная точка
                // падения ложитcя в круг цели
                var (impact, _, _) = BombBallistics.PredictImpact(
                    _drone.State.Position, BombVelocity(), wind2, cs.AmmoId,
                    _ground(_drone.State.Position.X, _drone.State.Position.Z), 0.05f, 25f);
                float dImp = new Vector2(impact.X - target.X, impact.Z - target.Z).Length();
                var stT = _combat.StateOf(cs.TargetWays[0]);
                float thr = stT != null ? MathF.Min(9f, MathF.Sqrt(stT.AreaM2) * 0.45f) : 8f;
                if (dImp < thr)
                {
                    CombatAction();   // сброс с 100 м (окно 40–160)
                    _autoPhase = 32;
                    _autoTimer = 0f;
                    AutoTrace($"бомба сброшена по прицелу (точка в {dImp:F0} м от центра)");
                }
                // v0.93.2: финальная коррекция ТОЛЬКО на почти-останове —
                // на подвижном дроне velocity в PredictImpact делает итерации
                // расходящимися (лог CI: dImp 39→51→92 при vel 5-6 м/с).
                // Стоящий дрон (vel < 1.5 м/с): impact стабилен, шаг 0.7 с
                // клампом 20 м доводит dImp до окна за 1-2 кадра.
                else
                {
                    var vel2 = new Vector2(_drone.State.Velocity.X,
                        _drone.State.Velocity.Z);
                    _dbgBombT += dt;
                    if (_dbgBombT > 10f)
                    {
                        _dbgBombT = 0f;
                        AutoTrace($"прицел: dImp={dImp:F0}/{thr:F0} м, " +
                                  $"vel={vel2.Length():F1} м/с");
                    }
                    if (vel2.Length() < 1.5f && dImp >= thr)
                    {
                        var corr = new Vector3(impact.X - target.X, 0f,
                            impact.Z - target.Z) * 0.7f;
                        if (corr.Length() > 20f) corr = corr.Normalized() * 20f;
                        _drone.AutoTarget = new Vector3(
                            _drone.State.Position.X, 0f, _drone.State.Position.Z) - corr;
                    }
                }
                break;
            }

            case 32: // дождаться взрыва, оценить
            {
                var q = _hud.ActiveQuest;
                _autoTimer += dt;
                if (_combat.BombsInFlight == 0 && _autoTimer > 1.5f)
                {
                    _autoPhase = 33;
                    CaptureAutoShot("game_auto_5_bomb");
                }
                break;
            }

            case 33: // итог бомбометания: успех / второй сброс / провал
            {
                var sq = _hud.ActiveQuest ?? _lineup.FirstOrDefault(x => x.Type == "bombing");
                if (sq is { Done: true })
                {
                    AutoTrace("бомбометание завершено: цели уничтожены");
                    _autoPhase = 3;
                    break;
                }
                if (sq is { Failed: true } || _bombAttempts >= 2)
                {
                    AutoTrace($"бомбометание не доведено (done={sq?.Done} failed={sq?.Failed})");
                    _autoPhase = 3;
                    break;
                }
                if (sq is { Done: false, Failed: false } aq && _profile.AmmoCount(aq.Combat.AmmoId) > 0)
                {
                    _bombAttempts++;
                    AutoTrace($"цель повреждена — второй заход (попытка {_bombAttempts + 1})");
                    _autoPhase = 30;
                    break;
                }
                AutoTrace("боеприпасы кончились — возврат");
                _autoPhase = 3;
                break;
            }

            case 10: // подлёт к цели корректировки
            {
                var q = _hud.ActiveQuest;
                if (q == null || q.Type != "strike")
                {
                    AutoTrace($"квест недоступен (q={(q != null ? q.Type : "null")}) → возврат");
                    _autoPhase = 3;
                    break;
                }
                var t = q.Targets[0].WorldPos;
                _drone.AutoTarget = t + new Vector3(0f, 85f, 0f);
                _drone.AutoTargetAgl = 85f;
                _drone.AutoLand = false;
                _autoPhotoCooldown -= dt;
                float dH = new Vector2(_drone.State.Position.X - t.X,
                    _drone.State.Position.Z - t.Z).Length();
                if (dH < q.Radius * 0.7f && _autoPhotoCooldown <= 0f)
                {
                    _autoPhotoCooldown = 6f;
                    _view = ViewMode.Fpv;
                    TakePhoto();   // recon
                    if (q.Combat.Phase == "fire")
                    {
                        _autoPhase = 11;
                        CaptureAutoShot("game_auto_2_fpv_shot");
                    }
                }
                break;
            }

            case 11: // вызов огня и ожидание залпа
            {
                var q = _hud.ActiveQuest;
                if (q == null || q.Type != "strike") { _autoPhase = 3; break; }
                var cs = q.Combat;
                if (cs.Phase == "fire" && !cs.FireRequested)
                    CombatAction();
                if (cs.Phase == "bda")
                {
                    _autoPhase = 12;
                    _autoTimer = 0f;
                    AutoTrace("залп в воздухе → BDA");
                }
                break;
            }

            case 12: // дождаться разрывов, снять удар
                _view = ViewMode.Chase;
                if (_combat.StrikesPending == 0 && _autoTimer > 1.2f)
                {
                    _autoPhase = 13;
                    _autoTimer = 0f;
                    TakePhoto();   // BDA
                    CaptureAutoShot("game_auto_4_strike");
                }
                break;

            case 13: // итог корректировки: успех / второй заход / провал
            {
                // Квест мог завершиться (ActiveQuest=null) — берём из линейки
                var sq = _hud.ActiveQuest ?? _lineup.FirstOrDefault(x => x.Type == "strike");
                if (sq is { Done: true })
                {
                    AutoTrace("корректировка завершена (BDA подтверждена)");
                    _autoPhase = 3;
                    break;
                }
                if (sq is { Failed: true })
                {
                    AutoTrace("корректировка провалена");
                    _autoPhase = 3;
                    break;
                }
                if (sq is { Done: false, Failed: false } && sq.Combat.Phase == "fire" &&
                    sq.Combat.FireRound >= 2)
                {
                    AutoTrace("BDA: цель повреждена — второй заход огня");
                    _autoPhase = 11;
                    break;
                }
                AutoTrace($"корректировка не доведена (фаза={sq?.Combat?.Phase ?? "—"})");
                _autoPhase = 3;
                break;
            }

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

    /// <summary>Индекс квеста заданного типа в линейке (−1 — нет).</summary>
    private int _typeQuestIdx(string type)
    {
        for (int i = 0; i < _lineup.Count; i++)
            if (_lineup[i].Type == type) return i;
        return -1;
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
