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

    private static float EnvF(string name, float def) =>
        float.TryParse(Env(name, ""),
            System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out float v)
            ? v : def;

    private static bool Flag(string name, string def) =>
        Env(name, def) is "1" or "true" or "yes";

    /// <summary>v0.46 (Ф10.8): пресеты времени суток (GOR_TIME=dusk|night|час).</summary>
    public enum TimePreset { Day, Dusk, Night }

    /// <summary>v0.65 (Ф15.3): пресеты погоды (GOR_WEATHER=clear|overcast|rain|fog).</summary>
    public enum WeatherPreset { Clear, Overcast, Rain, Fog }

    public static WeatherPreset ParseWeatherPreset(string gorWeather)
    {
        string s = (gorWeather ?? "").Trim().ToLowerInvariant();
        return s switch
        {
            "overcast" or "cloudy" or "clouds" => WeatherPreset.Overcast,
            "rain" or "rainy" or "storm" => WeatherPreset.Rain,
            "fog" or "foggy" or "mist" => WeatherPreset.Fog,
            _ => WeatherPreset.Clear,
        };
    }

    public static WeatherPreset ActiveWeather =>
        ParseWeatherPreset(Env("GOR_WEATHER", ""));

    public static TimePreset ParseTimePreset(string gorTime, bool gorNight)
    {
        if (gorNight) return TimePreset.Night;
        string s = (gorTime ?? "").Trim().ToLowerInvariant();
        if (s is "night" or "midnight") return TimePreset.Night;
        if (s is "dusk" or "sunset" or "evening" or "twilight") return TimePreset.Dusk;
        if (float.TryParse(s, System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out float h))
        {
            if (h >= 21f || h < 5f) return TimePreset.Night;
            if ((h >= 18f && h < 21f) || (h >= 5f && h < 6.5f)) return TimePreset.Dusk;
        }
        return TimePreset.Day;
    }

    /// <summary>Активный пресет из переменных окружения GOR_TIME / GOR_NIGHT.</summary>
    public static TimePreset ActivePreset =>
        ParseTimePreset(Env("GOR_TIME", ""), Flag("GOR_NIGHT", "0"));

    /// <summary>Включать ли ночную/вечернюю засветку (окна, витрины, фонари).</summary>
    public static bool IsLitMode(TimePreset p) => p is TimePreset.Dusk or TimePreset.Night;

    /// <summary>Собирает Environment + DirectionalLight3D. Вызывается из
    /// Main.BuildStaticScene; поддерживает GOR_TIME=dusk|night и GOR_NIGHT=1.</summary>
    public static (Godot.Environment Env, DirectionalLight3D Sun) Build(
        bool night, string tonemap, bool shadows) =>
        BuildPreset(ParseTimePreset(Env("GOR_TIME", ""), night), tonemap, shadows);

    public static (Godot.Environment Env, DirectionalLight3D Sun) BuildPreset(
        TimePreset preset, string tonemap, bool shadows) =>
        BuildPreset(preset, ActiveWeather, tonemap, shadows);

    public static (Godot.Environment Env, DirectionalLight3D Sun) BuildPreset(
        TimePreset preset, WeatherPreset weather, string tonemap, bool shadows)
    {
        bool quality = Env("GOR_GFX", "quality") != "fast";
        bool night = preset == TimePreset.Night;
        bool dusk = preset == TimePreset.Dusk;

        // --- Солнце/луна: пресет времени суток -> углы и цвет ---
        float elev = 44f, azim = 225f;   // GOR_TIME=15: послеполуденное солнце
        if (night)
        {
            elev = 38f; azim = 52f;   // луна — прежние углы Ф5.3
        }
        else if (dusk)
        {
            elev = 8f; azim = 262f;   // низкое тёплое вечернее солнце у горизонта
        }

        if (!night && Env("GOR_SUN", "") is string sunS && sunS.Length > 0)
        {
            var parts = sunS.Split(',');
            if (parts.Length == 2 &&
                float.TryParse(parts[0], System.Globalization.CultureInfo
                    .InvariantCulture, out float e) &&
                float.TryParse(parts[1], System.Globalization.CultureInfo
                    .InvariantCulture, out float a))
                (elev, azim) = (e, a);
        }
        else if (preset == TimePreset.Day &&
            float.TryParse(Env("GOR_TIME", "15"),
                System.Globalization.CultureInfo.InvariantCulture,
                out float t))
        {
            t = Math.Clamp(t, 6.5f, 17.5f);
            elev = 62f * MathF.Sin(MathF.PI * (t - 6f) / 12f);
            azim = 90f + 180f * (t - 6f) / 12f;
        }

        // Тёплый свет при низком солнце (зол. час/сумерки), белый — в зените.
        float warm = Math.Clamp(1f - (elev - 5f) / 30f, 0f, 1f);
        Color sunCol = night
            ? new Color(0.55f, 0.68f, 0.95f)
            : dusk
                ? new Color(1.0f, 0.56f, 0.30f)
                : new Color(
                    1.0f,
                    Mathf.Lerp(0.97f, 0.72f, warm),
                    Mathf.Lerp(0.92f, 0.47f, warm));

        float weatherSunScale = weather switch
        {
            WeatherPreset.Overcast => 0.48f,
            WeatherPreset.Rain => 0.34f,
            WeatherPreset.Fog => 0.42f,
            _ => 1.0f,
        };
        if (weather != WeatherPreset.Clear && !night)
            sunCol = sunCol.Lerp(new Color(0.76f, 0.80f, 0.86f),
                weather == WeatherPreset.Rain ? 0.65f : 0.45f);

        var sun = new DirectionalLight3D
        {
            LightEnergy = (night ? 0.28f
                : dusk ? 0.68f
                : quality ? Mathf.Lerp(1.25f, 0.9f, warm)
                : 1.1f) * weatherSunScale,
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
        if (preset == TimePreset.Day && quality && Env("GOR_SKY", "procedural") == "physical")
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
            // Палитра: день, сумерки (индиго верх + закатный янтарный горизонт), ночь.
            skyMat = new ProceduralSkyMaterial
            {
                SkyTopColor = night
                    ? new Color(0.012f, 0.022f, 0.068f)
                    : dusk
                        ? new Color(0.08f, 0.11f, 0.28f)
                        : new Color(0.21f, 0.44f, 0.82f),
                SkyHorizonColor = night
                    ? new Color(0.06f, 0.085f, 0.16f)
                    : dusk
                        ? new Color(0.86f, 0.44f, 0.28f)
                        : new Color(0.73f, 0.81f, 0.89f),
                SkyCurve = dusk ? 0.18f : 0.15f,
                GroundBottomColor = night
                    ? new Color(0.02f, 0.025f, 0.04f)
                    : dusk
                        ? new Color(0.06f, 0.06f, 0.09f)
                        : new Color(0.48f, 0.53f, 0.58f),
                GroundHorizonColor = night
                    ? new Color(0.05f, 0.065f, 0.115f)
                    : dusk
                        ? new Color(0.42f, 0.25f, 0.22f)
                        : new Color(0.68f, 0.74f, 0.80f),
                SkyEnergyMultiplier = weather == WeatherPreset.Clear ? 1.0f
                    : weather == WeatherPreset.Rain ? 0.55f : 0.72f,
            };
            if (weather != WeatherPreset.Clear && skyMat is ProceduralSkyMaterial psm)
            {
                Color overcastSky = night
                    ? new Color(0.04f, 0.05f, 0.08f)
                    : dusk ? new Color(0.32f, 0.28f, 0.34f)
                    : new Color(0.46f, 0.50f, 0.56f);
                Color overcastHor = night
                    ? new Color(0.07f, 0.08f, 0.11f)
                    : dusk ? new Color(0.45f, 0.38f, 0.40f)
                    : new Color(0.62f, 0.66f, 0.71f);
                float blend = weather == WeatherPreset.Rain ? 0.85f
                    : weather == WeatherPreset.Fog ? 0.90f : 0.65f;
                psm.SkyTopColor = psm.SkyTopColor.Lerp(overcastSky, blend);
                psm.SkyHorizonColor = psm.SkyHorizonColor.Lerp(overcastHor, blend);
                psm.GroundHorizonColor = psm.GroundHorizonColor.Lerp(overcastHor, blend);
            }
        }

        var env = new Godot.Environment
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            Sky = new Sky { SkyMaterial = skyMat },
            // v0.42.1 (регион-тест СП): ambient ЦВЕТОМ, не из неба.
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightEnergy = EnvF("GOR_AMBIENT_E",
                night ? 0.48f : dusk ? 0.58f : 1.0f),
            AmbientLightColor = night
                ? new Color(0.32f, 0.40f, 0.60f)
                : dusk
                    ? new Color(0.38f, 0.36f, 0.52f)
                    : new Color(0.56f, 0.61f, 0.70f),
            TonemapMode = tonemap == "aces"
                ? Godot.Environment.ToneMapper.Aces
                : Godot.Environment.ToneMapper.Linear,
            TonemapExposure = 1.0f,
            TonemapWhite = 6.0f,
        };

        if (quality)
        {
            // --- Туман (работает и в compatibility): воздушная перспектива.
            if (Flag("GOR_FOG", "1") || weather != WeatherPreset.Clear)
            {
                float dens = weather switch
                {
                    WeatherPreset.Overcast => 0.00042f,
                    WeatherPreset.Rain => 0.00078f,
                    WeatherPreset.Fog => 0.00185f,
                    _ => 0.00012f,
                };
                if (float.TryParse(Env("GOR_FOG_DENSITY", ""),
                    System.Globalization.CultureInfo.InvariantCulture,
                    out float d))
                    dens = Math.Max(dens, d);
                env.FogEnabled = true;
                env.FogMode = Godot.Environment.FogModeEnum.Exponential;
                env.FogDensity = dens;
                env.FogSkyAffect = weather switch
                {
                    WeatherPreset.Overcast => 0.45f,
                    WeatherPreset.Rain => 0.65f,
                    WeatherPreset.Fog => 0.88f,
                    _ => 0.1f,
                };
                env.FogAerialPerspective = weather == WeatherPreset.Clear ? 0.1f : 0.4f;
                Color baseFog = night
                    ? new Color(0.07f, 0.09f, 0.14f)
                    : dusk
                        ? new Color(0.45f, 0.30f, 0.32f)
                        : new Color(0.70f, 0.78f, 0.86f);
                if (weather != WeatherPreset.Clear)
                    baseFog = baseFog.Lerp(night
                        ? new Color(0.10f, 0.12f, 0.16f)
                        : new Color(0.68f, 0.72f, 0.76f), 0.7f);
                env.FogLightColor = baseFog;
                env.FogHeight = weather == WeatherPreset.Fog ? 65f : 30f;
                env.FogHeightDensity = weather switch
                {
                    WeatherPreset.Fog => 0.018f,
                    WeatherPreset.Rain => 0.008f,
                    WeatherPreset.Overcast => 0.005f,
                    _ => night ? 0f : dusk ? 0.002f : 0.004f,
                };
            }

            // --- Glow/блум: вечером и ночью чуть сильнее для окон/фонарей/витрин
            if (Flag("GOR_BLOOM", "1"))
            {
                env.GlowEnabled = true;
                env.GlowIntensity = night ? 0.52f : dusk ? 0.48f : 0.3f;
                env.GlowStrength = 1.0f;
                env.GlowBloom = (night || dusk) ? 0.08f : 0.04f;
                env.GlowHdrThreshold = (night || dusk) ? 1.05f : 1.2f;
                env.GlowBlendMode =
                    Godot.Environment.GlowBlendModeEnum.Softlight;
            }

            env.AdjustmentEnabled = true;
            env.AdjustmentBrightness = 1.0f;
            env.AdjustmentContrast = 1.05f;
            env.AdjustmentSaturation = weather switch
            {
                WeatherPreset.Rain => 0.82f,
                WeatherPreset.Overcast => 0.88f,
                WeatherPreset.Fog => 0.85f,
                _ => dusk ? 1.15f : 1.1f,
            };

            // --- SSAO + SSR: только при Forward+ (GOR_GFX=vulkan), чтобы не
            // спамить предупреждением Environment.SetSsrEnabled в compatibility.
            if (Env("GOR_GFX", "quality") == "vulkan")
            {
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
/// <summary>v0.31 (Ф9.7): кучевые облака — Y-билборды с процедурной
    /// текстурой на высоте 400-560 м вокруг сцены. GOR_CLOUDS=0 — выключить.</summary>
    private const string CloudShader = @"
shader_type spatial;
render_mode unshaded, cull_disabled;

uniform sampler2D tex : source_color, filter_linear_mipmap;

void vertex() {
    vec3 origin = (MODEL_MATRIX * vec4(0.0, 0.0, 0.0, 1.0)).xyz;
    vec2 to_cam = CAMERA_POSITION_WORLD.xz - origin.xz;
    float cd = length(to_cam);
    to_cam = cd > 0.001 ? to_cam / cd : vec2(0.0, -1.0);
    vec2 right = vec2(to_cam.y, -to_cam.x);
    // Y-билборд: смещение ±0.5 локально; scale придёт через
    // MODEL_MATRIX сам (в шейдере его не дублируем)
    VERTEX = vec3(right.x * VERTEX.x, VERTEX.y, right.y * VERTEX.x);
}

void fragment() {
    vec4 c = texture(tex, UV);
    if (c.a < 0.38) discard;
    ALBEDO = c.rgb;
    ALPHA = c.a;
    EMISSION = c.rgb * 0.35;
}
";

    private static Mesh CloudQuad()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        var v = new (Vector3 p, Vector2 uv)[]
        {
            (new Vector3(-0.5f, -0.5f, 0f), new Vector2(0f, 1f)),
            (new Vector3(0.5f, -0.5f, 0f), new Vector2(1f, 1f)),
            (new Vector3(0.5f, 0.5f, 0f), new Vector2(1f, 0f)),
            (new Vector3(-0.5f, 0.5f, 0f), new Vector2(0f, 0f)),
        };
        for (int i = 0; i < v.Length; i++)
        {
            st.SetNormal(Vector3.Back);
            st.SetUV(v[i].uv);
            st.AddVertex(v[i].p);
        }
        st.AddIndex(0); st.AddIndex(1); st.AddIndex(2);
        st.AddIndex(0); st.AddIndex(2); st.AddIndex(3);
        return st.Commit();
    }

    /// <summary>v0.31 (Ф9.7): кучевые облака — Y-билборды на шейдере
    /// травяного паттерна (StandardMaterial+FixedY в этом билде не
    /// рендерится). Кольцо вокруг центра сцены + вокруг эталонной позы.
    /// GOR_CLOUDS=0 — выключить.</summary>
    public static void AddClouds(Node parent, bool night)
    {
        if (night || !Flag("GOR_CLOUDS", "1")) return;
        string path = ProjectSettings.GlobalizePath("res://assets/cloud.png");
        var img = Image.LoadFromFile(path);
        if (img == null)
        {
            GD.PrintErr("[clouds] текстура не найдена: ", path);
            return;
        }
        if (!img.HasMipmaps()) img.GenerateMipmaps();
        var mat = new ShaderMaterial
        {
            Shader = new Shader { Code = CloudShader },
        };
        mat.SetShaderParameter("tex", ImageTexture.CreateFromImage(img));
        var quad = CloudQuad();

        float px = float.NaN, pz = float.NaN;
        var ps = System.Environment.GetEnvironmentVariable("GOR_POSE");
        if (!string.IsNullOrEmpty(ps))
        {
            var pp = ps.Split(',');
            if (pp.Length >= 2 &&
                float.TryParse(pp[0], System.Globalization.CultureInfo
                    .InvariantCulture, out px) &&
                float.TryParse(pp[1], System.Globalization.CultureInfo
                    .InvariantCulture, out pz))
            { }
        }
        uint seed = 31177u;
        float Rnd()
        {
            seed = seed * 747796405u + 2891336453u;
            seed = ((seed >> 15) ^ seed) * 2654435761u;
            return (seed >> 16) / 65536f;
        }
        int made = 0;
        // дальнее кольцо вокруг центра сцены
        for (int i = 0; i < 9; i++)
        {
            float ang = Rnd() * MathF.Tau + i * 2.4f;
            float rad = 1500f + Rnd() * 1400f;
            float x = 1700f + MathF.Cos(ang) * rad;
            float z = 1700f + MathF.Sin(ang) * rad;
            float y = 400f + Rnd() * 160f;
            float size = 200f + Rnd() * 220f;
            var mm = new MeshInstance3D
            {
                Name = $"cloud_{i}",
                Mesh = quad,
                MaterialOverride = mat,
                Position = new Vector3(x, y, z),
                Scale = new Vector3(size, size * 0.62f, 1f),
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            };
            parent.AddChild(mm, true);
            made++;
        }
        // кольцо вокруг эталонной позы — гарантированно в кадре
        if (!float.IsNaN(px))
        {
            for (int i = 0; i < 6; i++)
            {
                float ang = Rnd() * MathF.Tau;
                float rad = 320f + Rnd() * 480f;
                float x = px + MathF.Cos(ang) * rad;
                float z = pz + MathF.Sin(ang) * rad;
                float y = 240f + Rnd() * 90f;
                float size = 130f + Rnd() * 130f;
                var mm = new MeshInstance3D
                {
                    Name = $"cloud_near_{i}",
                    Mesh = quad,
                    MaterialOverride = mat,
                    Position = new Vector3(x, y, z),
                    Scale = new Vector3(size, size * 0.62f, 1f),
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                };
                parent.AddChild(mm, true);
                made++;
            }
        }
        GD.Print($"[clouds] {made} кучевых облаков");
    }

    /// <summary>v0.65 (Ф15.3): частицы дождя (CpuParticles3D, совместимо с gl_compatibility и llvmpipe).</summary>
    public static CpuParticles3D CreateRainEmitter()
    {
        var mat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.76f, 0.84f, 0.94f, 0.48f),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            BillboardMode = BaseMaterial3D.BillboardModeEnum.Particles,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
        };
        return new CpuParticles3D
        {
            Name = "weather_rain",
            Amount = 320,
            Lifetime = 0.85f,
            Preprocess = 0.5f,
            Mesh = new QuadMesh { Size = new Vector2(0.04f, 1.05f) },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Box,
            EmissionBoxExtents = new Vector3(22f, 2.5f, 22f),
            Direction = new Vector3(0.08f, -1f, 0.04f),
            Spread = 3f,
            Gravity = new Vector3(0f, -14f, 0f),
            InitialVelocityMin = 18f,
            InitialVelocityMax = 24f,
            MaterialOverride = mat,
        };
    }
}
