// ---------------------------------------------------------------------------
// v0.20: графический режим — небо, солнце, постобработка.
// Целевой рендерер — gl_compatibility: MSAA/debanding/туман/tonemap/glow
// работают; SSAO/SSR включаются безвредно и применяются только в Forward+
// (GOR_GFX=vulkan). Переключатели:
//   GOR_GFX   = quality (умолч.) | fast   — fast возвращает прежний минимум
//   GOR_TIME  = часы суток 0..24 (умолч. 15) — угол и цвет солнца
//   GOR_SUN   = "elev,azim" — ручной оверрайд углов (GOR_TIME игнорируется)
//   GOR_FOG   = 0/1 (умолч. 1), GOR_FOG_DENSITY (умолч. 0.00035)
//   GOR_SKY   = procedural (умолч.) | physical
//   GOR_BLOOM = 0/1 (умолч. 1), GOR_MSAA = off|2|4|8 (умолч. 4), GOR_FXAA = 0/1
//   GOR_SSR   = 0/1 (умолч. 1) — зеркальные отражения воды (только Forward+)
// Ночной режим GOR_NIGHT=1 (Ф5.3) сохранён: тёмное небо + лунный свет.
// ---------------------------------------------------------------------------

using Godot;
using System;

public static class GfxEnvironment
{
    private static string Env(string name, string def) =>
        System.Environment.GetEnvironmentVariable(name) is string s && s.Length > 0
            ? s : def;

    private static bool Flag(string name, string def) =>
        Env(name, def) is "1" or "true" or "yes";

    /// <summary>Собирает Environment + DirectionalLight3D. Вызывается из
    /// Main.BuildStaticScene; night=true — ночной режим Ф5.3.</summary>
    public static (Godot.Environment Env, DirectionalLight3D Sun) Build(
        bool night, string tonemap, bool shadows)
    {
        bool quality = Env("GOR_GFX", "quality") != "fast";

        // --- Солнце: время суток -> углы, тёплый цвет у горизонта ---
        float elev = 44f, azim = 225f;   // GOR_TIME=15: послеполуденное солнце
        if (!night)
        {
            if (Env("GOR_SUN", "") is string sunS && sunS.Length > 0)
            {
                var parts = sunS.Split(',');
                if (parts.Length == 2 &&
                    float.TryParse(parts[0], System.Globalization.CultureInfo
                        .InvariantCulture, out float e) &&
                    float.TryParse(parts[1], System.Globalization.CultureInfo
                        .InvariantCulture, out float a))
                    (elev, azim) = (e, a);
            }
            else if (float.TryParse(Env("GOR_TIME", "15"),
                System.Globalization.CultureInfo.InvariantCulture,
                out float t))
            {
                // Кламп на световой день (вне 6..18 солнце под горизонтом —
                // ночная сцена через GOR_NIGHT).
                t = Math.Clamp(t, 6.5f, 17.5f);
                // Классическая модель: 6ч — восход (0°), 12ч — зенит 62°,
                // 18ч — закат; азимут 90°->270° (восток -> запад).
                elev = 62f * MathF.Sin(MathF.PI * (t - 6f) / 12f);
                azim = 90f + 180f * (t - 6f) / 12f;
            }
        }
        else
        {
            elev = 38f; azim = 52f;   // луна — прежние углы Ф5.3
        }

        // Тёплый свет при низком солнце (зол. час), белый — в зените.
        float warm = Math.Clamp(1f - (elev - 5f) / 30f, 0f, 1f);
        Color sunCol = night
            ? new Color(0.62f, 0.72f, 0.95f)
            : new Color(
                1.0f,
                Mathf.Lerp(0.97f, 0.72f, warm),
                Mathf.Lerp(0.92f, 0.47f, warm));

        var sun = new DirectionalLight3D
        {
            // Низкое солнце -> меньше энергии (длинный путь в атмосфере).
            LightEnergy = night ? 0.25f
                : quality ? Mathf.Lerp(1.25f, 0.9f, warm)
                : 1.1f,
            LightColor = sunCol,
            ShadowEnabled = shadows,
            DirectionalShadowMaxDistance = 8000,
            // Shadow acne на плоских крышах при дальних сплитах.
            ShadowBias = 0.12f,
            ShadowNormalBias = 3.0f,
        };
        if (quality && shadows)
        {
            sun.DirectionalShadowMode = DirectionalLight3D
                .ShadowMode.Parallel4Splits;
            sun.DirectionalShadowBlendSplits = true;
            sun.ShadowBlur = 1.6f;
        }
        sun.RotationDegrees = new Vector3(-elev, azim, 0);

        // --- Небо ---
        Material skyMat;
        if (!night && quality && Env("GOR_SKY", "procedural") == "physical")
        {
            skyMat = new PhysicalSkyMaterial
            {
                RayleighCoefficient = 1.8f,
                MieCoefficient = 0.004f,
                MieEccentricity = 0.8f,
                GroundColor = new Color(0.1f, 0.09f, 0.08f),
            };
        }
        else
        {
            // Палитра: чуть глубже и насыщеннее прежней, тёплый горизонт.
            skyMat = new ProceduralSkyMaterial
            {
                SkyTopColor = night
                    ? new Color(0.015f, 0.025f, 0.075f)
                    : new Color(0.21f, 0.44f, 0.82f),
                SkyHorizonColor = night
                    ? new Color(0.05f, 0.07f, 0.13f)
                    : new Color(0.73f, 0.81f, 0.89f),
                GroundBottomColor = night
                    ? new Color(0.02f, 0.025f, 0.04f)
                    : new Color(0.48f, 0.53f, 0.58f),
                GroundHorizonColor = night
                    ? new Color(0.05f, 0.065f, 0.115f)
                    : new Color(0.68f, 0.74f, 0.80f),
                SkyEnergyMultiplier = 1.0f,
            };
        }

        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = new Sky { SkyMaterial = skyMat },
            AmbientLightSource = Godot.Environment.AmbientSource.Sky,
            AmbientLightEnergy = night ? 0.55f : (quality ? 0.85f : 0.8f),
            AmbientLightColor = night
                ? new Color(0.45f, 0.55f, 0.75f)
                : Colors.White,
            TonemapMode = tonemap == "aces"
                ? Godot.Environment.ToneMapper.Aces
                : Godot.Environment.ToneMapper.Linear,
            TonemapExposure = 1.0f,
            TonemapWhite = 6.0f,
        };

        if (quality)
        {
            // --- Туман (работает и в compatibility): воздушная перспектива.
            if (Flag("GOR_FOG", "1"))
            {
                float dens = 0.00012f;
                if (float.TryParse(Env("GOR_FOG_DENSITY", ""),
                    System.Globalization.CultureInfo.InvariantCulture,
                    out float d))
                    dens = d;
                env.FogEnabled = true;
                env.FogMode = Godot.Environment.FogModeEnum.Exponential;
                env.FogDensity = dens;
                env.FogSkyAffect = 0.1f;
                env.FogAerialPerspective = 0.1f;
                env.FogLightColor = night
                    ? new Color(0.07f, 0.09f, 0.14f)
                    : new Color(0.70f, 0.78f, 0.86f);
                // Приземная дымка: сглаживает стык тайлов и даёт глубину
                // (включается плотностью > 0; отдельного флага в 4.7 нет).
                env.FogHeight = 30f;
                env.FogHeightDensity = night ? 0f : 0.004f;
            }

            // --- Glow/блум (в compatibility доступен с 4.3): блики на воде
            // и металле, сияние солнца в небе.
            if (Flag("GOR_BLOOM", "1"))
            {
                env.GlowEnabled = true;
                env.GlowIntensity = 0.3f;
                env.GlowStrength = 1.0f;
                env.GlowBloom = 0.04f;
                env.GlowHdrThreshold = 1.2f;
                env.GlowBlendMode =
                    Godot.Environment.GlowBlendModeEnum.Softlight;
            }

            // --- Лёгкая пост-коррекция цвета (в compatibility может
            // игнорироваться — не критично).
            env.AdjustmentEnabled = true;
            env.AdjustmentBrightness = 1.0f;
            env.AdjustmentContrast = 1.05f;
            env.AdjustmentSaturation = 1.1f;

            // --- SSAO + SSR: применяются только в Forward+ (GOR_GFX=vulkan);
            // в compatibility тихо игнорируются, вреда нет.
            env.SsaoEnabled = true;
            env.SsaoRadius = 1.5f;
            env.SsaoIntensity = 1.3f;
            env.SsaoPower = 1.8f;
            if (Flag("GOR_SSR", "1"))
            {
                env.SsrEnabled = true;
                env.SsrMaxSteps = 48;
                env.SsrDepthTolerance = 0.25f;
            }
        }

        return (env, sun);
    }

    /// <summary>Настройки вьюпорта: MSAA/FXAA/debanding. Вызывается после
    /// добавления WorldEnvironment (корневой вьюпорт уже существует).</summary>
    public static void ApplyViewport(SceneTree tree)
    {
        if (Env("GOR_GFX", "quality") == "fast")
            return;
        var vp = tree.Root;
        switch (Env("GOR_MSAA", "4"))
        {
            case "off": vp.Msaa3D = Viewport.Msaa.Disabled; break;
            case "2": vp.Msaa3D = Viewport.Msaa.Msaa2X; break;
            case "8": vp.Msaa3D = Viewport.Msaa.Msaa8X; break;
            default: vp.Msaa3D = Viewport.Msaa.Msaa4X; break;
        }
        if (Flag("GOR_FXAA", "0"))
            vp.ScreenSpaceAA = Viewport.ScreenSpaceAAEnum.Fxaa;
        vp.UseDebanding = true;
    }
}
