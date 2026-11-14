using Godot;
using System;

namespace GodotOsmRender;

/// <summary>
/// Свободная камера (режим GOR_FLY=1, включён по умолчанию):
///   ЛКМ    — захват мыши: обзор взглядом,
///   WASD   — полёт вперёд/назад/влево/вправо относительно взгляда,
///   Space/C— вверх/вниз (мировая ось, без крена),
///   Shift  — ускорение ×4, колесо мыши — базовая скорость,
///   P      — сохранить скриншот, Esc — отпустить мышь,
///   Esc ещё раз — выход.
/// При FlyEnabled=false (автоматические прогоны GOR_FLY=0) узел ведёт себя
/// как обычная Camera3D и ничего не перехватывает.
/// </summary>
public partial class FreeFlyCamera : Camera3D
{
    /// <summary>Включить управление полётом (ставится до AddChild).</summary>
    public bool FlyEnabled;

    /// <summary>Запрос на скриншот — обрабатывает Main (нужен доступ к shotDir).</summary>
    public event Action ScreenshotRequested;

    /// <summary>Текущая сглаженная скорость, м/с (для HUD).</summary>
    public float Speed => _velocity.Length();

    private float _baseSpeed = 80f;
    private Vector3 _velocity = Vector3.Zero;
    private float _yaw, _pitch;
    private bool _captured;

    private const float MouseSens = 0.0025f;   // рад на пиксель
    private const float SpeedMin = 5f;
    private const float SpeedMax = 3000f;
    private const float Boost = 4f;

    public override void _UnhandledInput(InputEvent e)
    {
        if (!FlyEnabled)
            return;

        switch (e)
        {
            case InputEventMouseButton mb when mb.Pressed:
                if (mb.ButtonIndex == MouseButton.Left && !_captured)
                {
                    _captured = true;
                    Input.MouseMode = Input.MouseModeEnum.Captured;
                }
                else if (mb.ButtonIndex == MouseButton.WheelUp)
                    SetBaseSpeed(_baseSpeed * 1.3f);
                else if (mb.ButtonIndex == MouseButton.WheelDown)
                    SetBaseSpeed(_baseSpeed / 1.3f);
                break;

            case InputEventMouseMotion mm when _captured:
                _yaw -= mm.Relative.X * MouseSens;
                _pitch = Mathf.Clamp(_pitch - mm.Relative.Y * MouseSens,
                    -Mathf.Pi / 2f + 0.01f, Mathf.Pi / 2f - 0.01f);
                Rotation = new Vector3(_pitch, _yaw, 0f);
                break;

            case InputEventKey k when k.Pressed && !k.Echo:
                if (k.Keycode == Key.Escape)
                {
                    if (_captured)
                    {
                        _captured = false;
                        Input.MouseMode = Input.MouseModeEnum.Visible;
                    }
                    else
                        GetTree().Quit();
                }
                else if (k.Keycode == Key.P)
                    ScreenshotRequested?.Invoke();
                break;
        }
    }

    public override void _Process(double delta)
    {
        if (!FlyEnabled)
            return;

        // Направление относительно взгляда; вверх/вниз — мировая ось Y.
        Vector3 dir = Vector3.Zero;
        if (Input.IsKeyPressed(Key.W)) dir -= Basis.Z;
        if (Input.IsKeyPressed(Key.S)) dir += Basis.Z;
        if (Input.IsKeyPressed(Key.A)) dir -= Basis.X;
        if (Input.IsKeyPressed(Key.D)) dir += Basis.X;
        if (Input.IsKeyPressed(Key.Space)) dir += Vector3.Up;
        if (Input.IsKeyPressed(Key.C)) dir -= Vector3.Up;

        float mult = Input.IsKeyPressed(Key.Shift) ? Boost : 1f;
        Vector3 target = dir == Vector3.Zero
            ? Vector3.Zero
            : dir.Normalized() * _baseSpeed * mult;

        // Экспоненциальное сглаживание: разгон и торможение без рывков.
        _velocity = _velocity.Lerp(target, 1f - Mathf.Exp(-8f * (float)delta));
        GlobalPosition += _velocity * (float)delta;
    }

    /// <summary>Синхронизирует углы обзора с текущим Transform (после LookAt).</summary>
    public void SyncAngles()
    {
        Vector3 r = Rotation;
        _yaw = r.Y;
        _pitch = r.X;
    }

    private void SetBaseSpeed(float v) =>
        _baseSpeed = Mathf.Clamp(v, SpeedMin, SpeedMax);
}
