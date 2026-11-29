using Godot;
using System;
using System.Globalization;

/// <summary>
/// Фаза 16.10: непрерывное время суток (GOR_DAYTIME=auto|hh:mm),
/// плавная интерполяция солнца/луны/тумана/погоды и процедурный sky-шейдер
/// с режимами GOR_SKY=volumetric|layered|static|physical и авто-понижением по FPS.
/// </summary>
public static class DynamicSky
{
    public enum SkyMode
    {
        Static = 0,
        Layered = 1,
        Volumetric = 2,
        Physical = 3,
    }

    public readonly struct CycleState
    {
        public readonly float Hour;
        public readonly float SunElevDeg;
        public readonly float SunAzimDeg;
        public readonly float SunEnergy;
        public readonly Color SunColor;
        public readonly Color SkyTopColor;
        public readonly Color SkyHorizonColor;
        public readonly Color GroundColor;
        public readonly Color AmbientColor;
        public readonly float AmbientEnergy;
        public readonly Color FogColor;
        public readonly float FogDensity;
        public readonly float FogSkyAffect;
        public readonly float CloudCoverage;
        public readonly float NightFactor;
        public readonly float Saturation;
        public readonly bool IsNightLights;
        public readonly float WindowFactor;

        public CycleState(float hour, float sunElevDeg, float sunAzimDeg, float sunEnergy,
            Color sunColor, Color skyTopColor, Color skyHorizonColor, Color groundColor,
            Color ambientColor, float ambientEnergy, Color fogColor, float fogDensity,
            float fogSkyAffect, float cloudCoverage, float nightFactor, float saturation,
            bool isNightLights, float windowFactor = 0f)
        {
            Hour = hour;
            SunElevDeg = sunElevDeg;
            SunAzimDeg = sunAzimDeg;
            SunEnergy = sunEnergy;
            SunColor = sunColor;
            SkyTopColor = skyTopColor;
            SkyHorizonColor = skyHorizonColor;
            GroundColor = groundColor;
            AmbientColor = ambientColor;
            AmbientEnergy = ambientEnergy;
            FogColor = fogColor;
            FogDensity = fogDensity;
            FogSkyAffect = fogSkyAffect;
            CloudCoverage = cloudCoverage;
            NightFactor = nightFactor;
            Saturation = saturation;
            IsNightLights = isNightLights;
            WindowFactor = windowFactor;
        }
    }

    public static SkyMode ParseSkyMode(string raw)
    {
        string s = (raw ?? "").Trim().ToLowerInvariant();
        return s switch
        {
            "volumetric" or "vol" => SkyMode.Volumetric,
            "static" or "procedural" => SkyMode.Static,
            "physical" => SkyMode.Physical,
            "layered" or "clouds" => SkyMode.Layered,
            _ => SkyMode.Layered,
        };
    }

    public static bool ParseDaytime(string raw, out float hour, out bool autoCycle)
    {
        autoCycle = false;
        hour = 15.0f;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim().ToLowerInvariant();
        if (s is "auto" or "cycle" or "dynamic")
        {
            autoCycle = true;
            hour = 15.0f;
            return true;
        }
        int colon = s.IndexOf(':');
        if (colon > 0 &&
            int.TryParse(s[..colon], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hh) &&
            int.TryParse(s[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mm))
        {
            hour = ((hh % 24 + 24) % 24) + Math.Clamp(mm, 0, 59) / 60f;
            return true;
        }
        if (float.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out float fh))
        {
            hour = ((fh % 24f) + 24f) % 24f;
            return true;
        }
        return false;
    }

    public static float PresetToHour(GfxEnvironment.TimePreset p) => p switch
    {
        GfxEnvironment.TimePreset.Dusk => 19.2f,
        GfxEnvironment.TimePreset.Night => 23.0f,
        _ => 15.0f,
    };

    private readonly struct Keyframe
    {
        public readonly float Hour;
        public readonly Color SkyTop;
        public readonly Color SkyHorizon;
        public readonly Color Ground;
        public readonly Color SunCol;
        public readonly float SunEnergy;
        public readonly Color AmbientCol;
        public readonly float AmbientEnergy;
        public readonly Color FogCol;
        public readonly float NightFactor;

        public Keyframe(float h, Color top, Color hor, Color gnd, Color sun, float sunE,
            Color amb, float ambE, Color fog, float night)
        {
            Hour = h; SkyTop = top; SkyHorizon = hor; Ground = gnd;
            SunCol = sun; SunEnergy = sunE; AmbientCol = amb;
            AmbientEnergy = ambE; FogCol = fog; NightFactor = night;
        }
    }

    private static readonly Keyframe[] Keyframes =
    {
        new(0.0f,  new(0.012f, 0.022f, 0.068f), new(0.06f, 0.085f, 0.16f), new(0.02f, 0.025f, 0.04f), new(0.55f, 0.68f, 0.95f), 0.28f, new(0.32f, 0.40f, 0.60f), 0.48f, new(0.07f, 0.09f, 0.14f), 1.0f),
        new(4.5f,  new(0.018f, 0.030f, 0.088f), new(0.10f, 0.12f, 0.22f),  new(0.03f, 0.035f, 0.05f), new(0.62f, 0.72f, 0.94f), 0.26f, new(0.34f, 0.42f, 0.62f), 0.50f, new(0.10f, 0.12f, 0.18f), 0.92f),
        new(6.2f,  new(0.14f, 0.22f, 0.48f),    new(0.92f, 0.54f, 0.36f),  new(0.16f, 0.15f, 0.18f),  new(1.00f, 0.64f, 0.40f), 0.65f, new(0.46f, 0.42f, 0.54f), 0.64f, new(0.58f, 0.44f, 0.44f), 0.28f),
        new(9.0f,  new(0.20f, 0.44f, 0.82f),    new(0.72f, 0.82f, 0.92f),  new(0.46f, 0.52f, 0.58f),  new(1.00f, 0.95f, 0.88f), 1.15f, new(0.56f, 0.61f, 0.70f), 0.96f, new(0.70f, 0.78f, 0.86f), 0.0f),
        new(13.0f, new(0.18f, 0.42f, 0.84f),    new(0.73f, 0.83f, 0.91f),  new(0.48f, 0.53f, 0.58f),  new(1.00f, 0.97f, 0.92f), 1.25f, new(0.58f, 0.63f, 0.72f), 1.00f, new(0.72f, 0.80f, 0.88f), 0.0f),
        new(17.0f, new(0.21f, 0.40f, 0.78f),    new(0.76f, 0.78f, 0.84f),  new(0.44f, 0.48f, 0.52f),  new(1.00f, 0.90f, 0.76f), 1.05f, new(0.54f, 0.58f, 0.68f), 0.90f, new(0.68f, 0.72f, 0.78f), 0.0f),
        new(19.2f, new(0.08f, 0.11f, 0.28f),    new(0.86f, 0.44f, 0.28f),  new(0.06f, 0.06f, 0.09f),  new(1.00f, 0.56f, 0.30f), 0.68f, new(0.38f, 0.36f, 0.52f), 0.58f, new(0.45f, 0.30f, 0.32f), 0.45f),
        new(21.2f, new(0.020f, 0.032f, 0.090f), new(0.09f, 0.11f, 0.20f),  new(0.03f, 0.035f, 0.05f), new(0.56f, 0.68f, 0.95f), 0.30f, new(0.33f, 0.40f, 0.60f), 0.50f, new(0.09f, 0.11f, 0.17f), 0.95f),
        new(24.0f, new(0.012f, 0.022f, 0.068f), new(0.06f, 0.085f, 0.16f), new(0.02f, 0.025f, 0.04f), new(0.55f, 0.68f, 0.95f), 0.28f, new(0.32f, 0.40f, 0.60f), 0.48f, new(0.07f, 0.09f, 0.14f), 1.0f),
    };

    private static (float sunScale, float fogDens, float skyAffect, float coverage, float sat, float fogBlend) WeatherParams(
        GfxEnvironment.WeatherPreset w) => w switch
    {
        GfxEnvironment.WeatherPreset.Overcast => (0.48f, 0.00042f, 0.45f, 0.68f, 0.88f, 0.65f),
        GfxEnvironment.WeatherPreset.Rain => (0.34f, 0.00078f, 0.65f, 0.86f, 0.82f, 0.85f),
        GfxEnvironment.WeatherPreset.Fog => (0.42f, 0.00185f, 0.88f, 0.55f, 0.85f, 0.90f),
        _ => (1.0f, 0.00012f, 0.12f, 0.26f, 1.10f, 0.0f),
    };

    public static CycleState Evaluate(float hour,
        GfxEnvironment.WeatherPreset curWeather,
        GfxEnvironment.WeatherPreset targetWeather,
        float weatherAlpha)
    {
        float h = ((hour % 24f) + 24f) % 24f;
        int idx = 0;
        for (int i = 0; i < Keyframes.Length - 1; i++)
        {
            if (h >= Keyframes[i].Hour && h <= Keyframes[i + 1].Hour)
            {
                idx = i;
                break;
            }
        }
        var a = Keyframes[idx];
        var b = Keyframes[idx + 1];
        float span = MathF.Max(b.Hour - a.Hour, 1e-4f);
        float t = Math.Clamp((h - a.Hour) / span, 0f, 1f);
        // Smoothstep для мягких переходов рассвета и заката
        t = t * t * (3f - 2f * t);

        Color skyTop = a.SkyTop.Lerp(b.SkyTop, t);
        Color skyHor = a.SkyHorizon.Lerp(b.SkyHorizon, t);
        Color gnd = a.Ground.Lerp(b.Ground, t);
        Color sunCol = a.SunCol.Lerp(b.SunCol, t);
        float sunE = Mathf.Lerp(a.SunEnergy, b.SunEnergy, t);
        Color ambCol = a.AmbientCol.Lerp(b.AmbientCol, t);
        float ambE = Mathf.Lerp(a.AmbientEnergy, b.AmbientEnergy, t);
        Color fogCol = a.FogCol.Lerp(b.FogCol, t);
        float nightF = Mathf.Lerp(a.NightFactor, b.NightFactor, t);

        // Солнце днём (5:30..20:30), луна ночью
        float elev, azim;
        if (h >= 5.5f && h <= 20.5f)
        {
            float dayFrac = (h - 5.5f) / 15.0f;
            elev = MathF.Max(3f, 62f * MathF.Sin(MathF.PI * dayFrac));
            azim = 85f + 190f * dayFrac;
        }
        else
        {
            elev = 38f;
            azim = 52f;
        }

        var w0 = WeatherParams(curWeather);
        var w1 = WeatherParams(targetWeather);
        float wa = Math.Clamp(weatherAlpha, 0f, 1f);
        float wSun = Mathf.Lerp(w0.sunScale, w1.sunScale, wa);
        float fogDens = Mathf.Lerp(w0.fogDens, w1.fogDens, wa);
        float skyAff = Mathf.Lerp(w0.skyAffect, w1.skyAffect, wa);
        float cov = Mathf.Lerp(w0.coverage, w1.coverage, wa);
        float sat = Mathf.Lerp(w0.sat, w1.sat, wa);
        float fogBlend = Mathf.Lerp(w0.fogBlend, w1.fogBlend, wa);

        if (fogBlend > 0.01f)
        {
            Color overTop = new Color(0.46f, 0.50f, 0.56f).Lerp(new Color(0.04f, 0.05f, 0.08f), nightF);
            Color overHor = new Color(0.62f, 0.66f, 0.71f).Lerp(new Color(0.07f, 0.08f, 0.11f), nightF);
            skyTop = skyTop.Lerp(overTop, fogBlend);
            skyHor = skyHor.Lerp(overHor, fogBlend);
            fogCol = fogCol.Lerp(overHor, fogBlend * 0.7f);
            sunCol = sunCol.Lerp(new Color(0.76f, 0.80f, 0.86f), fogBlend * 0.55f);
        }

        bool isLit = nightF >= 0.35f || h >= 19.2f || h < 6.2f;
        float winFactor = 0f;
        if (h >= 19.5f || h < 5.5f) winFactor = 1f;
        else if (h >= 18.5f && h < 19.5f) winFactor = (h - 18.5f);
        else if (h >= 5.5f && h < 6.5f) winFactor = 1f - (h - 5.5f);
        if (nightF >= 0.35f) winFactor = MathF.Max(winFactor, Math.Clamp(nightF, 0f, 1f));
        return new CycleState(h, elev, azim, sunE * wSun, sunCol,
            skyTop, skyHor, gnd, ambCol, ambE, fogCol, fogDens,
            skyAff, cov, nightF, sat, isLit, winFactor);
    }

    private const string SkyShaderCode = @"
shader_type sky;

uniform vec3 sky_top : source_color = vec3(0.20, 0.44, 0.82);
uniform vec3 sky_horizon : source_color = vec3(0.73, 0.82, 0.90);
uniform vec3 ground_col : source_color = vec3(0.46, 0.52, 0.58);
uniform vec3 sun_col : source_color = vec3(1.0, 0.95, 0.88);
uniform float cloud_coverage = 0.28;
uniform float night_factor = 0.0;
uniform float time_sec = 0.0;
uniform int sky_mode = 1; // 1 = layered, 2 = volumetric

float hash21(vec2 p) {
    p = fract(p * vec2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return fract(p.x * p.y);
}

float noise2(vec2 p) {
    vec2 i = floor(p);
    vec2 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = hash21(i);
    float b = hash21(i + vec2(1.0, 0.0));
    float c = hash21(i + vec2(0.0, 1.0));
    float d = hash21(i + vec2(1.0, 1.0));
    return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}

float fbm(vec2 p) {
    float v = 0.0;
    float amp = 0.5;
    for (int i = 0; i < 4; i++) {
        v += amp * noise2(p);
        p *= 2.04;
        amp *= 0.5;
    }
    return v;
}

void sky() {
    vec3 dir = normalize(EYEDIR);
    float y = dir.y;
    vec3 baseCol;
    if (y >= 0.0) {
        float t = pow(clamp(y, 0.0, 1.0), 0.45);
        baseCol = mix(sky_horizon, sky_top, t);
    } else {
        float t = pow(clamp(-y, 0.0, 1.0), 0.35);
        baseCol = mix(sky_horizon, ground_col, t);
    }

    // Диск солнца / луны
    if (LIGHT0_ENABLED) {
        float sdot = max(dot(dir, LIGHT0_DIRECTION), 0.0);
        float disc = smoothstep(0.9985, 0.9996, sdot);
        float halo = pow(sdot, 24.0) * (0.35 - 0.20 * night_factor);
        baseCol += sun_col * (disc * 2.5 + halo);
    }

    // Звёзды ночью
    if (night_factor > 0.1 && y > 0.04) {
        vec2 starUv = floor(dir.xz / max(y, 0.15) * 140.0);
        float st = hash21(starUv);
        if (st > 0.992) {
            float tw = 0.65 + 0.35 * sin(time_sec * 2.0 + st * 90.0);
            baseCol += vec3(0.85, 0.90, 1.0) * night_factor * tw * smoothstep(0.04, 0.25, y);
        }
    }

    // Процедурные облака (layered или volumetric raymarch)
    if (y > 0.015) {
        vec2 wind = vec2(time_sec * 0.008, time_sec * 0.003);
        float density = 0.0;
        float lightAcc = 1.0;
        if (sky_mode == 2) {
            // Упрощённый 6-шаговый рейтмарч облачного слоя
            float stepSize = 0.14;
            for (int k = 0; k < 6; k++) {
                float h = 1.0 + float(k) * stepSize;
                vec2 uv = dir.xz / max(y, 0.08) * 0.45 * h + wind * (1.0 + float(k) * 0.08);
                float n = fbm(uv);
                float d = smoothstep(1.0 - cloud_coverage, 1.0 - cloud_coverage + 0.35, n);
                density += d * (1.0 / 6.0);
                lightAcc -= d * 0.09 * float(k) * 0.25;
            }
        } else {
            vec2 uv = dir.xz / max(y, 0.08) * 0.52 + wind;
            float n = fbm(uv);
            density = smoothstep(1.0 - cloud_coverage, 1.0 - cloud_coverage + 0.32, n);
        }
        float horizonFade = smoothstep(0.015, 0.16, y);
        vec3 cloudLit = mix(vec3(0.95, 0.96, 0.99), sky_horizon * 1.15, 0.35);
        cloudLit = mix(cloudLit, vec3(0.14, 0.17, 0.24), night_factor * 0.85);
        cloudLit *= clamp(lightAcc, 0.45, 1.0);
        baseCol = mix(baseCol, cloudLit, clamp(density, 0.0, 0.92) * horizonFade);
    }

    COLOR = baseCol;
}
";

    public static ShaderMaterial CreateSkyMaterial(SkyMode mode, CycleState st)
    {
        var mat = new ShaderMaterial
        {
            Shader = new Shader { Code = SkyShaderCode },
        };
        UpdateSkyMaterial(mat, mode, st, 0f);
        return mat;
    }

    public static void UpdateSkyMaterial(ShaderMaterial mat, SkyMode mode, CycleState st, float timeSec)
    {
        if (mat == null) return;
        mat.SetShaderParameter("sky_top", st.SkyTopColor);
        mat.SetShaderParameter("sky_horizon", st.SkyHorizonColor);
        mat.SetShaderParameter("ground_col", st.GroundColor);
        mat.SetShaderParameter("sun_col", st.SunColor);
        mat.SetShaderParameter("cloud_coverage", st.CloudCoverage);
        mat.SetShaderParameter("night_factor", st.NightFactor);
        mat.SetShaderParameter("time_sec", timeSec);
        mat.SetShaderParameter("sky_mode", mode == SkyMode.Volumetric ? 2 : 1);
    }

    public static void ApplyToScene(Godot.Environment env, DirectionalLight3D sun,
        SkyMode mode, CycleState st, float timeSec)
    {
        if (sun != null)
        {
            sun.LightEnergy = st.SunEnergy;
            sun.LightColor = st.SunColor;
            sun.RotationDegrees = new Vector3(-st.SunElevDeg, st.SunAzimDeg, 0f);
        }
        if (env == null) return;
        env.AmbientLightColor = st.AmbientColor;
        env.AmbientLightEnergy = st.AmbientEnergy;
        if (env.FogEnabled)
        {
            env.FogDensity = st.FogDensity;
            env.FogSkyAffect = st.FogSkyAffect;
            env.FogLightColor = st.FogColor;
        }
        env.AdjustmentSaturation = st.Saturation;
        if (env.Sky?.SkyMaterial is ShaderMaterial sm)
            UpdateSkyMaterial(sm, mode, st, timeSec);
        else if (env.Sky?.SkyMaterial is ProceduralSkyMaterial psm)
        {
            psm.SkyTopColor = st.SkyTopColor;
            psm.SkyHorizonColor = st.SkyHorizonColor;
            psm.GroundHorizonColor = st.SkyHorizonColor;
            psm.GroundBottomColor = st.GroundColor;
        }
    }
}
