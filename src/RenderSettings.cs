using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace GodotOsmRender;

/// <summary>
/// Сохраняемые пользовательские настройки рендера (заменяют/дополняют
/// переменные среды GOR_* между запусками).
/// </summary>
public sealed class RenderSettings
{
    public bool StreamingEnabled { get; set; } = true;
    public bool GrassEnabled { get; set; } = true;
    public int GrassBudget { get; set; } = 12000;
    public float GrassDistance { get; set; } = 180f;
    public bool LabelsEnabled { get; set; } = true;
    public bool SignsEnabled { get; set; } = true;
    public bool TrafficEnabled { get; set; } = true;
    public bool TransitEnabled { get; set; } = true;
    public bool PedsEnabled { get; set; } = true;
    public bool ShadowsEnabled { get; set; } = true;
    public bool FogEnabled { get; set; } = true;
    public int SatelliteZoom { get; set; } = 15;
    public string TimeMode { get; set; } = "15";       // 15 | dusk | night | auto
    public string Weather { get; set; } = "clear";     // clear | overcast | rain | fog
    public string SkyMode { get; set; } = "layered";   // layered | volumetric | static | physical

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string DefaultPath(string cacheDir) =>
        Path.Combine(string.IsNullOrEmpty(cacheDir) ? "tile_cache" : cacheDir, "render_settings.json");

    public static RenderSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<RenderSettings>(json);
                if (loaded != null) return loaded;
            }
        }
        catch (Exception ex)
        {
            Godot.GD.PrintErr($"[settings] ошибка чтения {path}: {ex.Message}");
        }
        return FromCurrentEnv();
    }

    public static RenderSettings FromCurrentEnv()
    {
        static bool Flag(string k, bool def)
        {
            string v = Environment.GetEnvironmentVariable(k);
            if (string.IsNullOrEmpty(v)) return def;
            return v is not ("0" or "false" or "FALSE");
        }
        static int IntEnv(string k, int def) =>
            int.TryParse(Environment.GetEnvironmentVariable(k), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int v) ? v : def;
        static float FltEnv(string k, float def) =>
            float.TryParse(Environment.GetEnvironmentVariable(k), NumberStyles.Any,
                CultureInfo.InvariantCulture, out float v) ? v : def;

        string dt = Environment.GetEnvironmentVariable("GOR_DAYTIME");
        string tm = !string.IsNullOrEmpty(dt) ? dt
            : (Environment.GetEnvironmentVariable("GOR_TIME") ?? "15");
        if (Flag("GOR_NIGHT", false)) tm = "night";

        return new RenderSettings
        {
            StreamingEnabled = Flag("GOR_STREAM", true),
            GrassEnabled = Flag("GOR_GRASS", true),
            GrassBudget = Math.Clamp(IntEnv("GOR_GRASS_BUDGET", 12000), 1000, 40000),
            GrassDistance = Math.Clamp(FltEnv("GOR_GRASS_DIST", 180f), 60f, 400f),
            LabelsEnabled = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GOR_NO_LABELS")) ||
                            Environment.GetEnvironmentVariable("GOR_NO_LABELS") == "0",
            SignsEnabled = Flag("GOR_SIGNS", true),
            TrafficEnabled = Flag("GOR_TRAFFIC", true),
            TransitEnabled = Flag("GOR_PT", true),
            PedsEnabled = Flag("GOR_PEDS", true),
            ShadowsEnabled = Flag("GOR_SHADOWS", true),
            FogEnabled = Flag("GOR_FOG", true),
            SatelliteZoom = Math.Clamp(IntEnv("GOR_SATELLITE_ZOOM", 15), 12, 17),
            TimeMode = tm,
            Weather = Environment.GetEnvironmentVariable("GOR_WEATHER") ?? "clear",
            SkyMode = Environment.GetEnvironmentVariable("GOR_SKY") ?? "layered",
        };
    }

    public bool Save(string path)
    {
        try
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOpts));
            return true;
        }
        catch (Exception ex)
        {
            Godot.GD.PrintErr($"[settings] ошибка сохранения {path}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Записывает настройки в переменные среды (если overwrite == true — безусловно,
    /// иначе только если переменная не задана при запуске).
    /// </summary>
    public void ApplyToEnv(bool overwrite)
    {
        void Set(string k, string val)
        {
            if (overwrite || string.IsNullOrEmpty(Environment.GetEnvironmentVariable(k)))
                Environment.SetEnvironmentVariable(k, val);
        }

        Set("GOR_STREAM", StreamingEnabled ? "1" : "0");
        Set("GOR_GRASS", GrassEnabled ? "1" : "0");
        Set("GOR_GRASS_BUDGET", GrassBudget.ToString(CultureInfo.InvariantCulture));
        Set("GOR_GRASS_DIST", GrassDistance.ToString("0", CultureInfo.InvariantCulture));
        Set("GOR_NO_LABELS", LabelsEnabled ? "0" : "1");
        Set("GOR_SIGNS", SignsEnabled ? "1" : "0");
        Set("GOR_TRAFFIC", TrafficEnabled ? "1" : "0");
        Set("GOR_PT", TransitEnabled ? "1" : "0");
        Set("GOR_PEDS", PedsEnabled ? "1" : "0");
        Set("GOR_SHADOWS", ShadowsEnabled ? "1" : "0");
        Set("GOR_FOG", FogEnabled ? "1" : "0");
        Set("GOR_SATELLITE_ZOOM", Math.Clamp(SatelliteZoom, 12, 17).ToString(CultureInfo.InvariantCulture));
        Set("GOR_WEATHER", Weather);
        Set("GOR_SKY", SkyMode);

        if (TimeMode == "auto")
        {
            Set("GOR_DAYTIME", "auto");
            Set("GOR_NIGHT", "0");
            Set("GOR_TIME", "15");
        }
        else if (TimeMode == "night")
        {
            Set("GOR_DAYTIME", "");
            Set("GOR_NIGHT", "1");
            Set("GOR_TIME", "night");
        }
        else if (TimeMode == "dusk")
        {
            Set("GOR_DAYTIME", "");
            Set("GOR_NIGHT", "0");
            Set("GOR_TIME", "dusk");
        }
        else
        {
            Set("GOR_DAYTIME", "");
            Set("GOR_NIGHT", "0");
            Set("GOR_TIME", TimeMode);
        }
    }
}
