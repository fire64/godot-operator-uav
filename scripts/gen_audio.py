#!/usr/bin/env python3
"""Генерация звуковых ассетов игры «Оператор БПЛА» → godot_osm_render/assets/audio/.

Синтез средствами numpy + wave: без внешних сэмплов, все файлы 16-bit PCM.
Циклические (drone_motor, wind_loop, city_ambience) делаются бесшовными
equal-power кроссфейдом конца на начало.
"""
import numpy as np
import wave
import os

SR = 44100
OUT = "/home/z/my-project/godot_osm_render/assets/audio"
os.makedirs(OUT, exist_ok=True)
rng = np.random.default_rng(20261203)


def save(name, x, gain=0.9):
    x = np.asarray(x, dtype=np.float64)
    peak = np.max(np.abs(x)) or 1.0
    x = x / peak * gain
    pcm = (x * 32767).astype(np.int16)
    path = os.path.join(OUT, name)
    with wave.open(path, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(SR)
        w.writeframes(pcm.tobytes())
    print(f"{name}: {len(pcm)/SR:.2f}s  peak {peak:.3f}")


def t(dur):
    return np.arange(int(SR * dur)) / SR


def loopify(x, fade=0.25):
    """Бесшовный луп: кроссфейд хвоста на голову (equal-power)."""
    n = int(SR * fade)
    head, tail = x[:n].copy(), x[-n:].copy()
    w = np.linspace(0, 1, n)
    body = x[n:-n]
    return np.concatenate([np.sqrt(w) * head + np.sqrt(1 - w) * tail, body[n:]])


def lowpass(x, alpha):
    y = np.empty_like(x)
    acc = 0.0
    for i in range(len(x)):
        acc += alpha * (x[i] - acc)
        y[i] = acc
    return y


# --- 1. Мотор дрона (луп 4 c): гармоники винтов + шелест + у-вобл ------------
def drone_motor():
    dur = 4.0
    tt = t(dur)
    wob = 1.0 + 0.015 * np.sin(2 * np.pi * 1.7 * tt) + 0.010 * np.sin(2 * np.pi * 0.9 * tt + 1.0)
    f0 = 112.0 * wob                       # базовая частота винтов
    x = np.zeros_like(tt)
    for k, amp in ((1, 1.0), (2, 0.72), (3, 0.45), (4, 0.28), (6, 0.14), (8, 0.08)):
        x += amp * np.sin(2 * np.pi * f0 * k * tt + k * 0.7)
    # лопастной шелест: широкополосный шум, амплитудно-модулированный f0
    noise = rng.normal(0, 1, len(tt))
    noise = lowpass(noise, 0.28)
    blade = np.sin(2 * np.pi * f0 * 2 * tt) > 0
    x += noise * blade * 0.35
    # низкий гул ESC
    x += 0.30 * np.sin(2 * np.pi * 56 * wob * tt)
    save("drone_motor.wav", loopify(x), gain=0.82)


# --- 2. Ветер (луп 8 c): низкочастотный шум с медленной модуляцией ------------
def wind_loop():
    dur = 8.0
    tt = t(dur)
    noise = rng.normal(0, 1, len(tt))
    x = lowpass(noise, 0.045) * 1.0 + lowpass(noise, 0.012) * 1.4
    lfo = 0.75 + 0.25 * np.sin(2 * np.pi * tt / 5.1) * np.sin(2 * np.pi * tt / 2.3 + 0.7)
    whistle = lowpass(rng.normal(0, 1, len(tt)), 0.10)
    whistle *= 0.22 * (0.5 + 0.5 * np.sin(2 * np.pi * tt / 3.7 + 2.0))
    x = x * lfo + whistle
    save("wind_loop.wav", loopify(x), gain=0.65)


# --- 3. Городской фон (луп 12 c): дальний трафик + редкие гудки ---------------
def city_ambience():
    dur = 12.0
    tt = t(dur)
    noise = rng.normal(0, 1, len(tt))
    rumble = lowpass(noise, 0.02) * 1.6                     # дальний гул потока
    mid = lowpass(noise, 0.06) * 0.5                        # шины/ветер машин
    x = rumble + mid
    rng2 = np.random.default_rng(777)
    # редкие далёкие гудки: короткие созвучия (терция) с реверб-хвостом
    for start in (1.4, 4.9, 8.3, 10.6):
        s = int(start * SR)
        d = int(rng2.uniform(0.25, 0.5) * SR)
        f = rng2.uniform(320, 620)
        env = np.hanning(d)
        tone = (np.sin(2 * np.pi * f * np.arange(d) / SR)
                + 0.6 * np.sin(2 * np.pi * f * 1.26 * np.arange(d) / SR)) * env * 0.10
        x[s:s + d] += tone
    save("city_ambience.wav", loopify(x), gain=0.55)


# --- 4. Проезд машины (5 c): банд-шум с огибающей «подъезд → мимо → уехал» ---
def car_pass():
    dur = 5.0
    tt = t(dur)
    noise = rng.normal(0, 1, len(tt))
    # центральная частота bandsweep: подъём-спад (эффект Доплера условно)
    fc = 240 + 520 * np.exp(-((tt - 2.5) ** 2) / 1.6)
    y = np.empty(len(tt))
    acc = 0.0
    for i in range(len(tt)):
        a = min(0.9, fc[i] / SR)            # α-фильтр с бегущей частотой
        acc += a * (noise[i] - acc)
        y[i] = acc
    env = np.exp(-((tt - 2.5) ** 2) / 1.15)  # громкость: пик в момент «мимо»
    x = y * env * 1.5 + lowpass(noise, 0.03) * env * 0.8
    save("car_pass.wav", x, gain=0.7)


# --- 5. Клик UI ---------------------------------------------------------------
def ui_click():
    tt = t(0.09)
    x = np.sin(2 * np.pi * 1450 * tt) * np.exp(-tt * 60)
    x += 0.4 * np.sin(2 * np.pi * 720 * tt) * np.exp(-tt * 40)
    save("ui_click.wav", x, gain=0.5)


# --- 6. Затвор фото: два щелчка ----------------------------------------------
def photo_shutter():
    tt = t(0.16)
    x = np.zeros_like(tt)
    for s, f in ((0.0, 1900), (0.07, 1150)):
        m = tt >= s
        x[m] += np.sin(2 * np.pi * f * (tt[m] - s)) * np.exp(-(tt[m] - s) * 90)
    x += rng.normal(0, 0.18, len(tt)) * np.exp(-tt * 55)
    save("photo_shutter.wav", x, gain=0.6)


# --- 7. Квест выполнен: восходящее трезвучие ----------------------------------
def quest_done():
    tt = t(0.9)
    x = np.zeros_like(tt)
    for i, (f, s) in enumerate(((523.25, 0.00), (659.25, 0.12), (783.99, 0.24))):
        m = tt >= s
        e = np.exp(-(tt[m] - s) * 6)
        x[m] += (np.sin(2 * np.pi * f * (tt[m] - s)) +
                 0.35 * np.sin(2 * np.pi * f * 2 * (tt[m] - s))) * e * (0.8 - 0.15 * i)
    x *= np.exp(-np.maximum(tt - 0.62, 0) * 9)
    save("quest_done.wav", x, gain=0.6)


# --- 8. Квест провален: нисходящий диссонанс ----------------------------------
def quest_fail():
    tt = t(0.9)
    x = np.zeros_like(tt)
    for f, s in ((392.0, 0.0), (311.13, 0.22), (233.08, 0.44)):
        m = tt >= s
        e = np.exp(-(tt[m] - s) * 5)
        x[m] += np.sin(2 * np.pi * f * (tt[m] - s)) * e
        x[m] += 0.4 * np.sin(2 * np.pi * f * 1.06 * (tt[m] - s)) * e  # биения
    x *= np.exp(-np.maximum(tt - 0.62, 0) * 8)
    save("quest_fail.wav", x, gain=0.6)


# --- 9. Крушение: удар + обломки ----------------------------------------------
def crash():
    tt = t(0.8)
    noise = rng.normal(0, 1, len(tt))
    thud = lowpass(noise, 0.10) * np.exp(-tt * 16) * 2.2
    debris = lowpass(noise, 0.35) * np.exp(-tt * 6) * 0.5
    x = thud + debris + np.sin(2 * np.pi * 70 * tt) * np.exp(-tt * 12) * 0.9
    save("crash.wav", x, gain=0.85)


# --- 10. Предупреждение батареи: двойной бип ----------------------------------
def battery_warn():
    tt = t(0.55)
    x = np.zeros_like(tt)
    for s in (0.0, 0.28):
        m = (tt >= s) & (tt < s + 0.18)
        x[m] = np.sin(2 * np.pi * 880 * (tt[m] - s)) * np.exp(-(tt[m] - s) * 10)
    save("battery_warn.wav", x, gain=0.55)


drone_motor()
wind_loop()
city_ambience()
car_pass()
ui_click()
photo_shutter()
quest_done()
quest_fail()
crash()
battery_warn()
print("OK:", sorted(os.listdir(OUT)))
