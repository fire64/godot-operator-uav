using Godot;
using System;

namespace GodotOsmRender;

/// <summary>
/// Звуковая система игры «Оператор БПЛА» (v0.88):
/// — мотор дрона (3D-источник на корпусе, богатый сэмпл 4-роторного синтеза,
///   высота тона и громкость по газу; тихие пропеллеры глушат слой);
/// — spool-up при старте моторов;
/// — ветер (2D-фон) + слой порывов: громкость дышит вместе с огибающей
///   порывов WindModel.GustFactor;
/// — городской фон (дальний трафик) и два 3D-эмиттера «проездов машин»;
/// — 3D-маяк точки квеста (сонар-пинг, слышен с сотен метров — навигация
///   на слух);
/// — музыка меню/ангара (процедурный эмбиент-луп, плавные фейды);
/// — одиночные звуки: фото, клик UI, выполнение/провал квеста, крушение,
///   предупреждение батареи.
/// Все сэмплы — процедурные WAV (scripts/gen_audio.py, gen_audio2.py).
/// В headless-режиме (CI) аудиодрайвер фиктивный — узлы безопасно молчат.
/// </summary>
public sealed partial class GameAudio : Node
{
    /// <summary>Позиция дрона (для расстановки эмиттеров трафика).</summary>
    public Vector3 DronePos;
    /// <summary>Высота рельефа в точке (эмиттеры ставятся на землю).</summary>
    public Func<float, float, float> GroundAt;

    private AudioStreamPlayer3D _motor, _trafficA, _trafficB, _beacon;
    private AudioStreamPlayer _wind, _gust, _city, _music, _oneshot;

    private AudioStream _sMotor, _sWind, _sGust, _sCity, _sPass, _sMusic, _sSpool;
    private AudioStream _sClick, _sPhoto, _sDone, _sFail, _sCrash, _sWarn, _sBeacon;
    private AudioStream _sExplosion, _sAaa, _sEwStatic;   // v0.89: боевой блок

    // v0.89: 3D-эмиттер взрывов (бум на месте разрыва) + статика РЭБ (2D-луп)
    private AudioStreamPlayer3D _explosion3D;
    private AudioStreamPlayer _ewStatic;
    private float _ewVol = -60f;

    private float _motorVol = -60f, _windVol = -34f, _gustVol = -40f;
    private float _musicVol = -60f;
    private bool _musicOn;
    private float _motorQuietDb;              // тихие пропеллеры (отрицательные дБ)
    private double _trafficTimerA = 2.0, _trafficTimerB = 7.0;
    private readonly Random _rng = new();
    private bool _paused;

    public override void _Ready()
    {
        _sMotor = LoadLoop("res://assets/audio/drone_motor.wav", loop: true);
        _sWind = LoadLoop("res://assets/audio/wind_loop.wav", loop: true);
        _sGust = LoadLoop("res://assets/audio/gust_loop.wav", loop: true);
        _sCity = LoadLoop("res://assets/audio/city_ambience.wav", loop: true);
        _sMusic = LoadLoop("res://assets/audio/menu_music.wav", loop: true);
        _sBeacon = LoadLoop("res://assets/audio/beacon_loop.wav", loop: true);
        _sSpool = LoadLoop("res://assets/audio/drone_spool.wav", loop: false);
        _sPass = LoadLoop("res://assets/audio/car_pass.wav", loop: false);
        _sClick = LoadLoop("res://assets/audio/ui_click.wav", loop: false);
        _sPhoto = LoadLoop("res://assets/audio/photo_shutter.wav", loop: false);
        _sDone = LoadLoop("res://assets/audio/quest_done.wav", loop: false);
        _sFail = LoadLoop("res://assets/audio/quest_fail.wav", loop: false);
        _sCrash = LoadLoop("res://assets/audio/crash.wav", loop: false);
        _sWarn = LoadLoop("res://assets/audio/battery_warn.wav", loop: false);
        _sExplosion = LoadLoop("res://assets/audio/explosion.wav", loop: false);   // v0.89
        _sAaa = LoadLoop("res://assets/audio/aaa_fire.wav", loop: false);          // v0.89
        _sEwStatic = LoadLoop("res://assets/audio/ew_static.wav", loop: true);     // v0.89

        // 3D-эмиттер взрывов: позицию ставит CombatDirector через Explosion(dist)
        _explosion3D = new AudioStreamPlayer3D
        {
            Stream = _sExplosion,
            UnitSize = 46f,
            MaxDb = +6f,
            MaxPolyphony = 3,
        };
        AddChild(_explosion3D);

        // Статика РЭБ: 2D-луп, громкость фейдится SetEwStatic
        _ewStatic = new AudioStreamPlayer { Stream = _sEwStatic, VolumeDb = -60f };
        AddChild(_ewStatic);

        // Мотор — 3D-источник, крепится к корпусу дрона (Setup)
        _motor = new AudioStreamPlayer3D
        {
            Stream = _sMotor,
            UnitSize = 8f,
            VolumeDb = -60f,
            MaxPolyphony = 1,
        };

        // Эмиттеры трафика
        _trafficA = TrafficPlayer();
        _trafficB = TrafficPlayer();
        AddChild(_trafficA);
        AddChild(_trafficB);

        // Маяк точки квеста: слышен издалека (UnitSize большой)
        _beacon = new AudioStreamPlayer3D
        {
            Stream = _sBeacon,
            UnitSize = 42f,
            MaxDb = +3f,
            VolumeDb = -4f,
        };
        AddChild(_beacon);

        // Фоновые 2D-слои
        _wind = new AudioStreamPlayer { Stream = _sWind, VolumeDb = -34f };
        _gust = new AudioStreamPlayer { Stream = _sGust, VolumeDb = -40f };
        _city = new AudioStreamPlayer { Stream = _sCity, VolumeDb = -18f };
        _music = new AudioStreamPlayer { Stream = _sMusic, VolumeDb = -60f };
        _oneshot = new AudioStreamPlayer();
        AddChild(_wind);
        AddChild(_gust);
        AddChild(_city);
        AddChild(_music);
        AddChild(_oneshot);

        // v0.99: шины настроек звука — клики UI на отдельную шину Ui
        EnsureBus("Music"); EnsureBus("Sfx"); EnsureBus("Ui");
        _ui = new AudioStreamPlayer { Bus = "Ui" };
        AddChild(_ui);
        RouteBuses();
    }

    /// <summary>Плеер UI-звуков (шина Ui — громкость из настроек).</summary>
    private AudioStreamPlayer _ui;

    /// <summary>Создать шину (если нет) с отправкой в Master — идемпотентно.</summary>
    private static void EnsureBus(string name)
    {
        if (AudioServer.GetBusIndex(name) != -1) return;
        int idx = AudioServer.BusCount;
        AudioServer.AddBus(idx);
        AudioServer.SetBusName(idx, name);
        AudioServer.SetBusSend(idx, "Master");
    }

    /// <summary>Развести плееры по шинам: музыка → Music, всё 3D/фоновое/боевое
    /// → Sfx, one-shot эффекты → Sfx (клики UI идут через _ui).</summary>
    private void RouteBuses()
    {
        _music.Bus = "Music";
        _motor.Bus = "Sfx";
        _trafficA.Bus = "Sfx";
        _trafficB.Bus = "Sfx";
        _beacon.Bus = "Sfx";
        _explosion3D.Bus = "Sfx";
        _ewStatic.Bus = "Sfx";
        _wind.Bus = "Sfx";
        _gust.Bus = "Sfx";
        _city.Bus = "Sfx";
        _oneshot.Bus = "Sfx";
    }

    /// <summary>Применить громкости из настроек (вызывается GameRoot при
    /// старте и при каждом изменении на экране настроек). Idempotent.</summary>
    public void ApplySettings(AudioSettings a)
    {
        void SetBus(string name, int vol)
        {
            int idx = AudioServer.GetBusIndex(name);
            if (idx == -1) return;
            float lin = AudioSettings.BusLinear(vol, a.Mute);
            AudioServer.SetBusVolumeDb(idx, AudioSettings.LinearToDbSafe(lin));
            AudioServer.SetBusMute(idx, lin <= 0.001f);
        }
        SetBus("Master", a.Master);
        SetBus("Music", a.Music);
        SetBus("Sfx", a.Sfx);
        SetBus("Ui", a.Ui);
        GD.Print($"[audio] настройки: master={a.Master} music={a.Music} " +
                 $"sfx={a.Sfx} ui={a.Ui} mute={a.Mute}");
    }

    private AudioStreamPlayer3D TrafficPlayer() => new()
    {
        Stream = _sPass,
        UnitSize = 14f,
        MaxDb = 0f,
    };

    /// <summary>Загрузка сэмпла; для лупов — принудительный Forward-цикл
    /// (страховка, если .import не задал edit/loop_mode=1).</summary>
    private static AudioStream LoadLoop(string path, bool loop)
    {
        if (!ResourceLoader.Exists(path))
        {
            GD.Print($"[audio] сэмпл не найден: {path}");
            return null;
        }
        var s = GD.Load<AudioStream>(path);
        if (loop && s is AudioStreamWav w && w.LoopMode == AudioStreamWav.LoopModeEnum.Disabled
            && !w.Stereo && w.Format == AudioStreamWav.FormatEnum.Format16Bits)
        {
            w.LoopMode = AudioStreamWav.LoopModeEnum.Forward;
            w.LoopBegin = 0;
            w.LoopEnd = w.Data.Length / 2;   // mono 16-bit: 2 байта на кадр
        }
        return s;
    }

    /// <summary>Мотор крепится к узлу дрона (позиция 3D-источника = корпус).</summary>
    public void Setup(Node3D drone, Func<float, float, float> groundAt)
    {
        GroundAt = groundAt;
        drone?.AddChild(_motor);
    }

    // ------------------------------------------------------------------
    // Непрерывные слои
    // ------------------------------------------------------------------

    /// <summary>Состояние мотора: throttle 0..1 (газ), running — работает ли.</summary>
    public void SetMotor(float throttle, bool running)
    {
        if (_motor == null || _sMotor == null) return;
        if (!running || _paused)
        {
            if (_motor.Playing) _motor.Stop();
            _motorVol = -60f;
            _motor.VolumeDb = _motorVol;
            return;
        }
        if (!_motor.Playing) _motor.Play();
        _motor.PitchScale = (0.80f + throttle * 0.62f) * (1f - 0.015f * Math.Clamp(_motorQuietDb / -2.5f, 0, 3));
        float target = -20f + throttle * 16f + _motorQuietDb;   // −20…−4 дБ + тихие винты
        _motorVol += (target - _motorVol) * 0.12f;
        _motor.VolumeDb = _motorVol;
    }

    /// <summary>Тихие пропеллеры (v0.88): тир 0..3 → −0…−7.5 дБ и чуть ниже тон.</summary>
    public void SetPropQuietness(int tier)
    {
        _motorQuietDb = HangarCatalog.PropQuietDb(tier);
    }

    /// <summary>Раскрутка моторов на старте полёта (one-shot).</summary>
    public void MotorSpool() => PlayOne(_sSpool, -12f);

    /// <summary>Ветер: сила ветра, скорость и высота дрона → громкость слоя;
    /// gust 0.8…1.5 — огибающая порывов → дышащий слой gust_loop.</summary>
    public void SetWind(float windSpeed, float droneSpeed, float agl, float gust = 1f)
    {
        if (_wind == null || _sWind == null || _paused) return;
        if (!_wind.Playing) _wind.Play();
        float target = Math.Clamp(
            -34f + windSpeed * 1.1f + droneSpeed * 0.9f + MathF.Min(agl, 300f) * 0.012f,
            -34f, -8f);
        _windVol += (target - _windVol) * 0.08f;
        _wind.VolumeDb = _windVol;
        _wind.PitchScale = 0.95f + 0.05f * MathF.Sin((float)Time.GetTicksMsec() / 3800f);

        // Порыв: чем выше множитель над базой, тем громче низкий rumble
        if (_gust == null || _sGust == null) return;
        float gTarget = Math.Clamp(-40f + (gust - 0.85f) * 34f + windSpeed * 0.6f, -40f, -9f);
        _gustVol += (gTarget - _gustVol) * 0.10f;
        _gust.VolumeDb = _gustVol;
        if (!_gust.Playing) _gust.Play();
    }

    /// <summary>Маяк активной цели квеста (3D): null — выключить.
    /// Позиция обновляется каждый кадр — летишь «на звук».</summary>
    public void SetQuestBeacon(Vector3? pos)
    {
        if (_beacon == null || _sBeacon == null) return;
        if (pos is { } p)
        {
            _beacon.GlobalPosition = p + new Vector3(0f, 2.5f, 0f);
            if (!_beacon.Playing) _beacon.Play();
        }
        else if (_beacon.Playing)
            _beacon.Stop();
    }

    /// <summary>Музыка меню/ангара: плавный фейд, за пределами игры.</summary>
    public void SetMusic(bool on)
    {
        _musicOn = on && _sMusic != null;
        if (_musicOn && _music != null && !_music.Playing)
        {
            _music.Play();
            if (_musicVol < -50f) _musicVol = -32f;   // не ждать фейда с −60
        }
    }

    public override void _Process(double delta)
    {
        if (_paused) return;
        if (_city != null && _sCity != null && !_city.Playing) _city.Play();

        // Фейд музыки
        if (_music != null && _sMusic != null)
        {
            float target = _musicOn ? -10f : -55f;
            _musicVol += (target - _musicVol) * 0.045f;
            _music.VolumeDb = _musicVol;
            if (!_musicOn && _music.Playing && _musicVol <= -52f) _music.Stop();
        }

        TickTraffic(_trafficA, ref _trafficTimerA, delta);
        TickTraffic(_trafficB, ref _trafficTimerB, delta);
    }

    private void TickTraffic(AudioStreamPlayer3D p, ref double timer, double delta)
    {
        if (p == null || _sPass == null) return;
        timer -= delta;
        if (!p.Playing && timer <= 0f)
        {
            PlaceTraffic(p);
            p.Play();
            timer = _rng.Next(5, 16);
        }
    }

    /// <summary>Эмиттер «проезда» в случайной точке в 60–240 м от дрона.</summary>
    private void PlaceTraffic(AudioStreamPlayer3D p)
    {
        double a = _rng.NextDouble() * Math.Tau;
        double r = 60.0 + _rng.NextDouble() * 180.0;
        float x = DronePos.X + (float)(Math.Sin(a) * r);
        float z = DronePos.Z + (float)(Math.Cos(a) * r);
        float g = GroundAt?.Invoke(x, z) ?? (DronePos.Y - 40f);
        p.GlobalPosition = new Vector3(x, g + 2f, z);
        p.PitchScale = 0.80f + (float)_rng.NextDouble() * 0.40f;
        p.VolumeDb = -10f - (float)_rng.NextDouble() * 8f;
    }

    // ------------------------------------------------------------------
    // Одиночные звуки
    // ------------------------------------------------------------------

    private void PlayOne(AudioStream s, float db, float pitch = 1f)
    {
        if (s == null || _paused) return;
        _oneshot.Stream = s;
        _oneshot.VolumeDb = db;
        _oneshot.PitchScale = pitch;
        _oneshot.Play();
    }

    public void UiClick() => PlayUi(_sClick, -8f);
    public void Photo() => PlayOne(_sPhoto, -6f);
    public void QuestDone() => PlayOne(_sDone, -4f);
    public void QuestFail() => PlayOne(_sFail, -4f);
    public void BatteryWarn() => PlayOne(_sWarn, -6f);

    /// <summary>Звуки интерфейса — на шину Ui (не зависят от паузы симуляции,
    /// работают в меню/ангаре/настройках).</summary>
    private void PlayUi(AudioStream s, float db, float pitch = 1f)
    {
        if (s == null || _ui == null) return;
        _ui.Stream = s;
        _ui.VolumeDb = db;
        _ui.PitchScale = pitch;
        _ui.Play();
    }

    /// <summary>Взрыв (v0.89): 3D-эмиттер в точке разрыва; громкость по
    /// дистанции от камеры-дрона (dist — её расстояние до взрыва).</summary>
    public void Explosion(float dist)
    {
        if (_explosion3D == null || _sExplosion == null || _paused) return;
        _explosion3D.VolumeDb = Math.Clamp(-8f - dist * 0.045f, -34f, -4f);
        _explosion3D.PitchScale = 0.92f + (float)_rng.NextDouble() * 0.16f;
        _explosion3D.Play();
    }

    /// <summary>Очередь обстрела ПВО (v0.89): короткая очередь уместных щелчков.</summary>
    public void AaaShot() => PlayOne(_sAaa, -7f, 0.9f + (float)_rng.NextDouble() * 0.25f);

    /// <summary>Пробитие стены FPV-рамой (v0.91): глухой удар + шорох обломков.</summary>
    public void BreachThud() => PlayOne(_sCrash, -11f, 1.45f);

    /// <summary>Развёртывание дымовой кассеты (v0.92): мягкий шипящий выдох
    /// (whoosh car_pass с заниженным темпом), вместо переиспользования взрыва.</summary>
    public void SmokeDeploy() => PlayOne(_sPass, -13f, 0.72f);

    /// <summary>Статика РЭБ (v0.89): on — помехи в наушниках оператора.</summary>
    public void SetEwStatic(bool on)
    {
        if (_ewStatic == null || _sEwStatic == null) return;
        if (on && !_paused)
        {
            if (!_ewStatic.Playing) _ewStatic.Play();
            _ewVol += (-14f - _ewVol) * 0.2f;
            _ewStatic.VolumeDb = _ewVol;
        }
        else
        {
            _ewVol += (-60f - _ewVol) * 0.12f;
            _ewStatic.VolumeDb = _ewVol;
            if (!_ewStatic.Playing) return;
            if (_ewVol <= -55f) _ewStatic.Stop();
        }
    }

    public void Crash()
    {
        PlayOne(_sCrash, 0f);
        if (_motor != null && _motor.Playing) _motor.Stop();
    }

    /// <summary>Пауза (меню): глушим все слои, кроме музыки; лупы стартуют сами.</summary>
    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (!paused) return;
        foreach (var p in new AudioStreamPlayer[] { _wind, _gust, _city, _oneshot, _ewStatic })
            if (p != null && p.Playing) p.Stop();
        foreach (var p in new AudioStreamPlayer3D[] { _motor, _trafficA, _trafficB, _beacon, _explosion3D })
            if (p != null && p.Playing) p.Stop();
    }
}
