using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;

namespace GodotOsmRender;

/// <summary>
/// Фаза 16.5 «Таблички и вывески: текст на геометрии»:
/// - вывески магазинов и организаций (shop/amenity/office с name)
/// - памятные доски (historic=memorial + memorial=plaque)
/// - таблички на памятниках (historic=monument|memorial)
/// - информационные щиты остановок (bus_stop / tram_stop)
/// - сине-белые адресные таблички для BuildAddressLabels
/// Подложки батчатся в MultiMesh по материалам (≤ 4 draw calls),
/// текст — Label3D внутри osm_labels (уважают GOR_NO_LABELS и хоткей L).
/// </summary>
public static class SignageBuilder
{
    public enum SignStyle
    {
        ShopLit = 0,
        Wood = 1,
        BlueEnamel = 2,
        BronzeGranite = 3,
    }

    public enum SignKind
    {
        ShopSign = 0,
        MemorialPlaque = 1,
        MonumentPlate = 2,
        TransitStop = 3,
        AddressPlate = 4,
    }

    public readonly struct SignSpec
    {
        public readonly SignKind Kind;
        public readonly SignStyle Style;
        public readonly string Text;
        public readonly Vector3 Pos;
        public readonly float YawRad;
        public readonly float Width;
        public readonly float Height;

        public SignSpec(SignKind kind, SignStyle style, string text,
            Vector3 pos, float yawRad, float width, float height)
        {
            Kind = kind;
            Style = style;
            Text = text;
            Pos = pos;
            YawRad = yawRad;
            Width = width;
            Height = height;
        }
    }

    public static bool Enabled
    {
        get
        {
            string v = System.Environment.GetEnvironmentVariable("GOR_SIGNS");
            return string.IsNullOrEmpty(v) || (v != "0" &&
                !v.Equals("false", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static int MaxSigns
    {
        get
        {
            string v = System.Environment.GetEnvironmentVariable("GOR_MAX_SIGNS");
            return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture,
                out int n) && n >= 0 ? n : 240;
        }
    }

    private static readonly HashSet<string> FoodAmenities = new(StringComparer.OrdinalIgnoreCase)
    {
        "cafe", "restaurant", "bar", "pub", "fast_food", "bakery", "ice_cream",
    };

    private static readonly HashSet<string> ServiceAmenities = new(StringComparer.OrdinalIgnoreCase)
    {
        "bank", "pharmacy", "clinic", "hospital", "post_office", "cinema", "theatre", "library",
        "arts_centre", "courthouse", "townhall", "events_venue", "community_centre",
    };

    private static string ClipText(string s, int maxLen = 28)
    {
        s = s.Trim();
        return s.Length <= maxLen ? s : s[..(maxLen - 1)] + "…";
    }

    internal static List<SignSpec> ExtractSigns(OsmData osm, TerrainData grid,
        OsmGeoFrame frame, OsmMeshBuilder.RoadSpatialIndex roadIdx,
        float extent, int maxCount = -1, Dictionary<long, List<string>> stopRoutes = null)
    {
        var list = new List<SignSpec>();
        if (osm == null || grid == null) return list;
        int cap = maxCount >= 0 ? maxCount : MaxSigns;
        if (cap == 0) return list;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (OsmNode n in osm.Nodes)
        {
            if (list.Count >= cap) break;
            if (n.Tags is not { Count: > 0 } t) continue;
            if (!t.TryGetValue("name", out string rawName) || string.IsNullOrWhiteSpace(rawName))
                continue;

            SignKind kind;
            SignStyle style;
            float baseY;
            float height;
            string prefix = "";

            if (t.GetValueOrDefault("historic") is string hist &&
                (hist == "memorial" || hist == "monument"))
            {
                bool plaque = t.GetValueOrDefault("memorial") == "plaque";
                kind = plaque ? SignKind.MemorialPlaque : SignKind.MonumentPlate;
                style = SignStyle.BronzeGranite;
                baseY = plaque ? 2.0f : 0.95f;
                height = plaque ? 0.62f : 0.44f;
            }
            else if (t.GetValueOrDefault("highway") == "bus_stop" ||
                     t.GetValueOrDefault("railway") == "tram_stop")
            {
                kind = SignKind.TransitStop;
                style = SignStyle.BlueEnamel;
                baseY = 2.65f;
                height = 0.44f;
                prefix = t.GetValueOrDefault("railway") == "tram_stop" ? "Трамвай: " : "Ост.: ";
            }
            else if (t.GetValueOrDefault("historic") == "heritage")
            {
                kind = SignKind.MemorialPlaque;
                style = SignStyle.BronzeGranite;
                baseY = 2.2f;
                height = 0.56f;
                prefix = "ОКН: ";
            }
            else if (t.GetValueOrDefault("emergency") is "ambulance_station" or "emergency_ward_entrance")
            {
                kind = SignKind.ShopSign;
                style = SignStyle.ShopLit;
                baseY = 3.15f;
                height = 0.54f;
                prefix = "03: ";
            }
            else if (t.ContainsKey("shop") || t.ContainsKey("office") || t.ContainsKey("craft") ||
                     t.GetValueOrDefault("healthcare") == "laboratory")
            {
                kind = SignKind.ShopSign;
                string shop = t.GetValueOrDefault("shop", "");
                style = shop is "bakery" or "pastry" or "coffee"
                    ? SignStyle.Wood : SignStyle.ShopLit;
                baseY = 3.15f;
                height = 0.54f;
            }
            else if (t.TryGetValue("amenity", out string am) &&
                     (FoodAmenities.Contains(am) || ServiceAmenities.Contains(am)))
            {
                kind = SignKind.ShopSign;
                style = FoodAmenities.Contains(am) ? SignStyle.Wood : SignStyle.ShopLit;
                baseY = 3.15f;
                height = 0.54f;
            }
            else
            {
                continue;
            }

            var (wx, wz) = frame.ToWorld(n.Lat, n.Lon);
            if (wx < 0f || wz < 0f || wx > extent || wz > extent) continue;

            string routeSuffix = (kind == SignKind.TransitStop && stopRoutes != null &&
                                  stopRoutes.TryGetValue(n.Id, out var rList) && rList.Count > 0)
                ? " (" + string.Join(", ", rList.Count > 4 ? rList.GetRange(0, 4) : rList) + ")"
                : "";
            string text = ClipText(prefix + rawName + routeSuffix, 34);
            string dedup = $"{(int)kind}|{text}|{(int)(wx / 20f)}|{(int)(wz / 20f)}";
            if (!seen.Add(dedup)) continue;

            float yaw = 0f;
            if (roadIdx != null)
            {
                var hit = roadIdx.FindNearest(wx, wz, 40f);
                if (hit.Found && hit.ToRoad.LengthSquared() > 1e-6f)
                    yaw = MathF.Atan2(hit.ToRoad.X, hit.ToRoad.Y);
            }

            float width = Math.Clamp(0.75f + text.Length * 0.068f, 1.15f, 3.2f);
            float gy = grid.SampleClamped(wx, wz);
            list.Add(new SignSpec(kind, style, text,
                new Vector3(wx, gy + baseY, wz), yaw, width, height));
        }

        return list;
    }

    private static readonly Dictionary<SignStyle, (BoxMesh MeshDay, BoxMesh MeshNight)> _plateMeshes = new();

    private static BoxMesh GetPlateMesh(SignStyle style, bool night)
    {
        if (!_plateMeshes.TryGetValue(style, out var pair))
        {
            pair = (CreatePlateBox(style, false), CreatePlateBox(style, true));
            _plateMeshes[style] = pair;
        }
        return night ? pair.MeshNight : pair.MeshDay;
    }

    private static BoxMesh CreatePlateBox(SignStyle style, bool night)
    {
        var mat = new StandardMaterial3D
        {
            Roughness = style == SignStyle.BlueEnamel ? 0.25f
                : style == SignStyle.Wood ? 0.72f : 0.40f,
            Metallic = style == SignStyle.BronzeGranite ? 0.45f : 0.1f,
            AlbedoColor = style switch
            {
                SignStyle.ShopLit => new Color(0.95f, 0.96f, 0.98f),
                SignStyle.Wood => new Color(0.26f, 0.17f, 0.11f),
                SignStyle.BlueEnamel => new Color(0.09f, 0.22f, 0.46f),
                _ => new Color(0.18f, 0.16f, 0.14f),
            },
        };
        if (night && style == SignStyle.ShopLit)
        {
            mat.EmissionEnabled = true;
            mat.Emission = new Color(0.95f, 0.94f, 0.88f);
            mat.EmissionEnergyMultiplier = 1.25f;
        }
        return new BoxMesh
        {
            Size = new Vector3(1f, 1f, 0.05f),
            Material = mat,
        };
    }

    internal static int Build(OsmData osm, TerrainData grid, OsmGeoFrame frame,
        OsmMeshBuilder.RoadSpatialIndex roadIdx, Node host, bool night,
        Dictionary<long, List<string>> stopRoutes = null)
    {
        if (!Enabled || osm == null || grid == null || host == null) return 0;
        float extent = grid.StepX * (grid.W - 1);
        var signs = ExtractSigns(osm, grid, frame, roadIdx, extent, -1, stopRoutes);
        if (signs.Count == 0) return 0;

        var labelsRoot = host.GetNodeOrNull<Node3D>("osm_labels");
        if (labelsRoot == null)
        {
            labelsRoot = new Node3D { Name = "osm_labels" };
            host.AddChild(labelsRoot);
        }

        var container = new Node3D { Name = "osm_signs" };
        labelsRoot.AddChild(container);

        // Группируем подложки по стилю материала в MultiMeshInstance3D.
        var byStyle = new Dictionary<SignStyle, List<SignSpec>>();
        foreach (var s in signs)
        {
            if (!byStyle.TryGetValue(s.Style, out var bucket))
                byStyle[s.Style] = bucket = new List<SignSpec>();
            bucket.Add(s);

            var fwd = new Vector3(MathF.Sin(s.YawRad), 0f, MathF.Cos(s.YawRad));
            Color textCol = s.Style switch
            {
                SignStyle.ShopLit => new Color(0.10f, 0.14f, 0.22f),
                SignStyle.Wood => new Color(0.98f, 0.86f, 0.56f),
                SignStyle.BlueEnamel => Colors.White,
                _ => new Color(0.94f, 0.82f, 0.50f),
            };
            container.AddChild(new Label3D
            {
                Text = s.Text,
                Position = s.Pos + fwd * 0.032f,
                Rotation = new Vector3(0f, s.YawRad, 0f),
                PixelSize = 0.0085f,
                FontSize = 36,
                OutlineSize = 4,
                Modulate = textCol,
                OutlineModulate = new Color(0f, 0f, 0f, 0.55f),
                DoubleSided = false,
                VisibilityRangeEnd = 110f,
                VisibilityRangeEndMargin = 15f,
            });
        }

        foreach (var kv in byStyle)
        {
            var mm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                Mesh = GetPlateMesh(kv.Key, night),
                InstanceCount = kv.Value.Count,
            };
            for (int i = 0; i < kv.Value.Count; i++)
            {
                var s = kv.Value[i];
                var basis = Basis.Identity
                    .Scaled(new Vector3(s.Width, s.Height, 1f))
                    .Rotated(Vector3.Up, s.YawRad);
                mm.SetInstanceTransform(i, new Transform3D(basis, s.Pos));
            }
            container.AddChild(new MultiMeshInstance3D
            {
                Name = $"sign_plates_{kv.Key}",
                Multimesh = mm,
                VisibilityRangeEnd = 140f,
            });
        }

        return signs.Count;
    }

    /// <summary>Добавляет сине-белые подложки под адресные таблички из BuildAddressLabels.</summary>
    public static void MountAddressPlates(
        List<(Vector3 Pos, float YawRad, float Width, float Height)> plates,
        Node labelsParent, bool night)
    {
        if (!Enabled || plates == null || plates.Count == 0 || labelsParent == null)
            return;
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            Mesh = GetPlateMesh(SignStyle.BlueEnamel, night),
            InstanceCount = plates.Count,
        };
        for (int i = 0; i < plates.Count; i++)
        {
            var p = plates[i];
            var basis = Basis.Identity
                .Scaled(new Vector3(p.Width, p.Height, 1f))
                .Rotated(Vector3.Up, p.YawRad);
            mm.SetInstanceTransform(i, new Transform3D(basis, p.Pos));
        }
        labelsParent.AddChild(new MultiMeshInstance3D
        {
            Name = "addr_plates",
            Multimesh = mm,
            VisibilityRangeEnd = 140f,
        });
    }
}
