using Godot;
using System;

namespace GodotOsmRender;

/// <summary>
/// Звуковая система игры «Оператор БПЛА» (v0.87):
/// — мотор дрона (3D-источник на корпусе, высота тона и громкость по газу);
/// — ветер (2D-фон, громкость по силе ветра, скорости и высоте дрона);
/// — городской фон (дальний трафик) и два 3D-эмиттера «проездов машин»,
///   случайно расставляемых вокруг дрона на уровне земли;
/// — одиночные звуки: фото, клик UI, выполнение/провал квеста, крушение,
///   предупреждение батареи.
/// Все сэмплы — процедурные WAV (assets/audio, scripts/gen_audio.py).
/// В headless-режиме (CI) аудиодрайвер фиктивный — узлы безопасно молчат.
/// </summary>
public sealed partial class GameAudio : Node
{
    /// <summary>Позиция дрона (для расстановки эмиттеров трафика).</summary>
    public Vector3 DronePos;
    /// <summary>Высота рельефа в точке (эммитеры ставятся на землю).</summary>
    public Func<float, float, float> GroundAt;

    private AudioStreamPlayer3D _motor, _trafficA, _trafficB;
    private AudioStreamPlayer _wind, _city, _oneshot;

    private AudioStream _sMotor, _sWind, _sCity, _sPass;
    private AudioStream _sClick, _sPhoto, _sDone, _sFail, _sCrash, _sWarn;

    private float _motorVol = -60f, _windVol = -34f;
    private double _trafficTimerA = 2.0, _trafficTimerB = 7.0;
    private readonly Random _rng = new();
    private bool _paused;

    public override void _Ready()
    {
        _sMotor = LoadLoop("res://assets/audio/drone_motor.wav", loop: true);
        _sWind = LoadLoop("res://assets/audio/wind_loop.wav", loop: true);
        _sCity = LoadLoop("res://assets/audio/city_ambience.wav", loop: true);
        _sPass = LoadLoop("res://assets/audio/car_pass.wav", loop: false);
        _sClick = LoadLoop("res://assets/audio/ui_click.wav", loop: false);
        _sPhoto = LoadLoop("res://assets/audio/photo_shutter.wav", loop: false);
        _sDone = LoadLoop("res://assets/audio/quest_done.wav", loop: false);
        _sFail = LoadLoop("res://assets/audio/quest_fail.wav", loop: false);
        _sCrash = LoadLoop("res://assets/audio/crash.wav", loop: false);
        _sWarn = LoadLoop("res://assets/audio/battery_warn.wav", loop: false);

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

        // Фоновые 2D-слои
        _wind = new AudioStreamPlayer { Stream = _sWind, VolumeDb = -34f };
        _city = new AudioStreamPlayer { Stream = _sCity, VolumeDb = -18f };
        _oneshot = new AudioStreamPlayer();
        AddChild(_wind);
        AddChild(_city);
        AddChild(_oneshot);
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
        _motor.PitchScale = 0.82f + throttle * 0.55f;
        float target = -20f + throttle * 16f;         // −20 … −4 дБ
        _motorVol += (target - _motorVol) * 0.12f;
        _motor.VolumeDb = _motorVol;
    }

    /// <summary>Ветер: сила ветра, скорость и высота дрона → громкость слоя.</summary>
    public void SetWind(float windSpeed, float droneSpeed, float agl)
    {
        if (_wind == null || _sWind == null || _paused) return;
        if (!_wind.Playing) _wind.Play();
        float target = Math.Clamp(
            -34f + windSpeed * 1.1f + droneSpeed * 0.9f + MathF.Min(agl, 300f) * 0.012f,
            -34f, -8f);
        _windVol += (target - _windVol) * 0.08f;
        _wind.VolumeDb = _windVol;
        _wind.PitchScale = 0.95f + 0.05f * MathF.Sin((float)Time.GetTicksMsec() / 3800f);
    }

    public override void _Process(double delta)
    {
        if (_paused) return;
        if (_city != null && _sCity != null && !_city.Playing) _city.Play();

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

    public void UiClick() => PlayOne(_sClick, -8f);
    public void Photo() => PlayOne(_sPhoto, -6f);
    public void QuestDone() => PlayOne(_sDone, -4f);
    public void QuestFail() => PlayOne(_sFail, -4f);
    public void BatteryWarn() => PlayOne(_sWarn, -6f);

    public void Crash()
    {
        PlayOne(_sCrash, 0f);
        if (_motor != null && _motor.Playing) _motor.Stop();
    }

    /// <summary>Пауза (меню): глушим все слои; после снятия лупы стартуют сами.</summary>
    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (!paused) return;
        foreach (var p in new AudioStreamPlayer[] { _wind, _city, _oneshot })
            if (p != null && p.Playing) p.Stop();
        foreach (var p in new AudioStreamPlayer3D[] { _motor, _trafficA, _trafficB })
            if (p != null && p.Playing) p.Stop();
    }
}
