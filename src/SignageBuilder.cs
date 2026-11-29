using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;

namespace GodotOsmRender;

/// <summary>
/// Фаза 16.5 / v0.83.0 «Таблички и вывески: текст на геометрии»:
/// - вывески магазинов и организаций (shop/amenity/office с name)
/// - памятные доски и мемориалы (historic=memorial|monument, включая way-полигоны)
/// - информационные щиты остановок (bus_stop / tram_stop)
/// - синие адресные полосы «номер, улица» вдоль фасадов (BuildAddressLabels)
/// Подложки батчатся в MultiMesh по материалам, текст — Label3D перед лицевой гранью.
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
        public readonly float ForwardOffset;

        public SignSpec(SignKind kind, SignStyle style, string text,
            Vector3 pos, float yawRad, float width, float height, float forwardOffset = 0f)
        {
            Kind = kind;
            Style = style;
            Text = text;
            Pos = pos;
            YawRad = yawRad;
            Width = width;
            Height = height;
            ForwardOffset = forwardOffset;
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

    private static string ClipText(string s, int maxLen = 42)
    {
        s = s.Trim();
        return s.Length <= maxLen ? s : s[..(maxLen - 1)] + "…";
    }

    internal static List<SignSpec> ExtractSigns(OsmData osm, TerrainData grid,
        OsmGeoFrame frame, OsmMeshBuilder.RoadSpatialIndex roadIdx,
        float extent, int maxCount = -1, Dictionary<long, List<string>> stopRoutes = null,
        Dictionary<long, (float YawRad, bool IsStela)> monumentAnchors = null)
    {
        var list = new List<SignSpec>();
        if (osm == null || grid == null) return list;
        int cap = maxCount >= 0 ? maxCount : MaxSigns;
        if (cap == 0) return list;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(Dictionary<string, string> t, long osmId, double lat, double lon, bool wayPoly)
        {
            if (list.Count >= cap || t == null) return;
            if (!t.TryGetValue("name", out string rawName) || string.IsNullOrWhiteSpace(rawName))
                return;

            SignKind kind;
            SignStyle style;
            float baseY;
            float height;
            float fwdOff;
            string prefix = "";

            bool isStela = false;
            if (t.GetValueOrDefault("historic") is string hist &&
                (hist == "memorial" || hist == "monument"))
            {
                bool plaque = t.GetValueOrDefault("memorial") == "plaque";
                (float YawRad, bool IsStela) mAnc = default;
                bool hasAnchor = monumentAnchors != null && monumentAnchors.TryGetValue(osmId, out mAnc);
                isStela = !plaque && (!hasAnchor ? t.GetValueOrDefault("memorial") is not ("bust" or "statue") : mAnc.IsStela);
                kind = plaque ? SignKind.MemorialPlaque : SignKind.MonumentPlate;
                style = SignStyle.BronzeGranite;
                if (isStela)
                {
                    // Передняя ступень постамента memorial_stela.obj: Y=[0.35..0.70], Z=-1.17
                    baseY = 0.54f;
                    height = 0.32f;
                    fwdOff = 1.20f;
                }
                else
                {
                    baseY = plaque ? 1.85f : 1.05f;
                    height = plaque ? 0.62f : 0.40f;
                    fwdOff = plaque ? 0.35f : 0.54f;
                }
            }
            else if (wayPoly)
            {
                return; // way-полигоны без historic=memorial|monument не дублируем как вывески
            }
            else if (t.GetValueOrDefault("highway") == "bus_stop" ||
                     t.GetValueOrDefault("railway") == "tram_stop")
            {
                kind = SignKind.TransitStop;
                style = SignStyle.BlueEnamel;
                baseY = 2.65f;
                height = 0.46f;
                fwdOff = 0.12f;
                prefix = t.GetValueOrDefault("railway") == "tram_stop" ? "Трамвай: " : "Ост.: ";
            }
            else if (t.GetValueOrDefault("historic") == "heritage")
            {
                kind = SignKind.MemorialPlaque;
                style = SignStyle.BronzeGranite;
                baseY = 2.15f;
                height = 0.56f;
                fwdOff = 0.35f;
                prefix = "ОКН: ";
            }
            else if (t.GetValueOrDefault("emergency") is "ambulance_station" or "emergency_ward_entrance")
            {
                kind = SignKind.ShopSign;
                style = SignStyle.ShopLit;
                baseY = 3.15f;
                height = 0.54f;
                fwdOff = 0.42f;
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
                fwdOff = 0.42f;
            }
            else if (t.TryGetValue("amenity", out string am) &&
                     (FoodAmenities.Contains(am) || ServiceAmenities.Contains(am)))
            {
                kind = SignKind.ShopSign;
                style = FoodAmenities.Contains(am) ? SignStyle.Wood : SignStyle.ShopLit;
                baseY = 3.15f;
                height = 0.54f;
                fwdOff = 0.42f;
            }
            else
            {
                return;
            }

            var (wx, wz) = frame.ToWorld(lat, lon);
            if (wx < 0f || wz < 0f || wx > extent || wz > extent) return;

            string routeSuffix = (kind == SignKind.TransitStop && stopRoutes != null &&
                                  stopRoutes.TryGetValue(osmId, out var rList) && rList.Count > 0)
                ? " (" + string.Join(", ", rList.Count > 4 ? rList.GetRange(0, 4) : rList) + ")"
                : "";
            string text = ClipText(prefix + rawName + routeSuffix, 40);
            string dedup = $"{(int)kind}|{text}|{(int)(wx / 20f)}|{(int)(wz / 20f)}";
            if (!seen.Add(dedup)) return;

            float yaw = 0f;
            if (monumentAnchors != null && monumentAnchors.TryGetValue(osmId, out var anc))
                yaw = anc.YawRad;
            else if (roadIdx != null)
            {
                var hit = roadIdx.FindNearest(wx, wz, 48f);
                if (hit.Found && hit.ToRoad.LengthSquared() > 1e-6f)
                    yaw = MathF.Atan2(hit.ToRoad.X, hit.ToRoad.Y);
            }

            float width = isStela
                ? Math.Clamp(1.05f + text.Length * 0.032f, 1.30f, 2.05f)
                : Math.Clamp(0.85f + text.Length * 0.085f, 1.25f, 3.8f);
            float gy = grid.SampleClamped(wx, wz);
            list.Add(new SignSpec(kind, style, text,
                new Vector3(wx, gy + baseY, wz), yaw, width, height, fwdOff));
        }

        foreach (OsmNode n in osm.Nodes)
            TryAdd(n.Tags, n.Id, n.Lat, n.Lon, false);

        foreach (OsmWay w in osm.Ways)
        {
            if (list.Count >= cap) break;
            if (w.Geometry is not { Length: >= 3 } g || w.Tags == null) continue;
            if (!w.Tags.ContainsKey("historic")) continue;
            double slat = 0, slon = 0;
            int cnt = g.Length;
            for (int i = 0; i < cnt; i++) { slat += g[i][0]; slon += g[i][1]; }
            TryAdd(w.Tags, w.Id, slat / cnt, slon / cnt, true);
        }

        return list;
    }

    private static readonly Dictionary<SignStyle, (BoxMesh MeshDay, BoxMesh MeshNight, Material MatDay, Material MatNight)> _plateMeshes = new();

    private static (BoxMesh Mesh, Material Mat) GetPlateAsset(SignStyle style, bool night)
    {
        if (!_plateMeshes.TryGetValue(style, out var pair))
        {
            var matD = CreatePlateMaterial(style, false);
            var matN = CreatePlateMaterial(style, true);
            pair = (
                new BoxMesh { Size = new Vector3(1f, 1f, 0.05f), Material = matD },
                new BoxMesh { Size = new Vector3(1f, 1f, 0.05f), Material = matN },
                matD,
                matN
            );
            _plateMeshes[style] = pair;
        }
        return night ? (pair.MeshNight, pair.MatNight) : (pair.MeshDay, pair.MatDay);
    }

    private static StandardMaterial3D CreatePlateMaterial(SignStyle style, bool night)
    {
        var mat = new StandardMaterial3D
        {
            Roughness = style == SignStyle.BlueEnamel ? 0.25f
                : style == SignStyle.Wood ? 0.72f : 0.42f,
            Metallic = style == SignStyle.BronzeGranite ? 0.35f : 0.08f,
            AlbedoColor = style switch
            {
                SignStyle.ShopLit => new Color(0.95f, 0.96f, 0.98f),
                SignStyle.Wood => new Color(0.26f, 0.17f, 0.11f),
                SignStyle.BlueEnamel => new Color(0.05f, 0.16f, 0.74f), // насыщенная синяя адресная эмаль
                _ => new Color(0.22f, 0.14f, 0.10f),                     // тёмный гранит/бронза
            },
        };
        if (night && style == SignStyle.ShopLit)
        {
            mat.EmissionEnabled = true;
            mat.Emission = new Color(0.95f, 0.94f, 0.88f);
            mat.EmissionEnergyMultiplier = 1.25f;
        }
        return mat;
    }

    internal static int Build(OsmData osm, TerrainData grid, OsmGeoFrame frame,
        OsmMeshBuilder.RoadSpatialIndex roadIdx, Node host, bool night,
        Dictionary<long, List<string>> stopRoutes = null,
        Dictionary<long, (float YawRad, bool IsStela)> monumentAnchors = null)
    {
        if (!Enabled || osm == null || grid == null || host == null) return 0;
        float extent = grid.StepX * (grid.W - 1);
        var signs = ExtractSigns(osm, grid, frame, roadIdx, extent, -1, stopRoutes, monumentAnchors);
        if (signs.Count == 0) return 0;

        var labelsRoot = host.GetNodeOrNull<Node3D>("osm_labels");
        if (labelsRoot == null)
        {
            labelsRoot = new Node3D { Name = "osm_labels" };
            host.AddChild(labelsRoot);
        }

        var container = new Node3D { Name = "osm_signs" };
        labelsRoot.AddChild(container);

        var byStyle = new Dictionary<SignStyle, List<(SignSpec Spec, Vector3 PlatePos)>>();
        foreach (var s in signs)
        {
            var fwd = new Vector3(MathF.Sin(s.YawRad), 0f, MathF.Cos(s.YawRad));
            Vector3 platePos = s.Pos + fwd * s.ForwardOffset;

            if (!byStyle.TryGetValue(s.Style, out var bucket))
                byStyle[s.Style] = bucket = new List<(SignSpec, Vector3)>();
            bucket.Add((s, platePos));

            Color textCol = s.Style switch
            {
                SignStyle.ShopLit => new Color(0.10f, 0.14f, 0.22f),
                SignStyle.Wood => new Color(0.98f, 0.86f, 0.56f),
                SignStyle.BlueEnamel => Colors.White,
                _ => s.Kind == SignKind.MonumentPlate
                    ? new Color(0.94f, 0.94f, 0.96f)    // светлый текст на постаменте
                    : new Color(0.94f, 0.80f, 0.42f),   // золотистый текст на граните
            };
            float pxSz = s.Kind == SignKind.MonumentPlate ? 0.0044f : MathF.Min(0.0068f, (s.Width * 0.86f) / MathF.Max(s.Text.Length * 21.5f, 1f));
            container.AddChild(new Label3D
            {
                Text = s.Text,
                Position = platePos + fwd * 0.038f,
                Rotation = new Vector3(0f, s.YawRad, 0f),
                PixelSize = pxSz,
                FontSize = 36,
                OutlineSize = 0,
                Modulate = textCol,
                Width = s.Width / pxSz * 0.90f,
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                DoubleSided = true,
                VisibilityRangeEnd = 240f,
                VisibilityRangeEndMargin = 20f,
            });
        }

        foreach (var kv in byStyle)
        {
            var (mesh, mat) = GetPlateAsset(kv.Key, night);
            var mm = new MultiMesh
            {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                Mesh = mesh,
                InstanceCount = kv.Value.Count,
            };
            Vector3 minP = new(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 maxP = new(float.MinValue, float.MinValue, float.MinValue);
            for (int i = 0; i < kv.Value.Count; i++)
            {
                var (s, platePos) = kv.Value[i];
                var basis = Basis.Identity
                    .Scaled(new Vector3(s.Width, s.Height, 1f))
                    .Rotated(Vector3.Up, s.YawRad);
                mm.SetInstanceTransform(i, new Transform3D(basis, platePos));
                minP = minP.Min(platePos);
                maxP = maxP.Max(platePos);
            }
            container.AddChild(new MultiMeshInstance3D
            {
                Name = $"sign_plates_{kv.Key}",
                Multimesh = mm,
                MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                CustomAabb = new Aabb(minP - new Vector3(6, 6, 6), (maxP - minP) + new Vector3(12, 12, 12)),
            });
        }

        return signs.Count;
    }

    /// <summary>Добавляет синие адресные полосы под таблички «номер, улица» из BuildAddressLabels.</summary>
    public static void MountAddressPlates(
        List<(Vector3 Pos, float YawRad, float Width, float Height)> plates,
        Node labelsParent, bool night)
    {
        if (!Enabled || plates == null || plates.Count == 0 || labelsParent == null)
            return;
        var (mesh, mat) = GetPlateAsset(SignStyle.BlueEnamel, night);
        var mm = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            Mesh = mesh,
            InstanceCount = plates.Count,
        };
        Vector3 minP = new(float.MaxValue, float.MaxValue, float.MaxValue);
        Vector3 maxP = new(float.MinValue, float.MinValue, float.MinValue);
        for (int i = 0; i < plates.Count; i++)
        {
            var p = plates[i];
            var basis = Basis.Identity
                .Scaled(new Vector3(p.Width, p.Height, 1f))
                .Rotated(Vector3.Up, p.YawRad);
            mm.SetInstanceTransform(i, new Transform3D(basis, p.Pos));
            minP = minP.Min(p.Pos);
            maxP = maxP.Max(p.Pos);
        }
        labelsParent.AddChild(new MultiMeshInstance3D
        {
            Name = "addr_plates",
            Multimesh = mm,
            MaterialOverride = mat,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(minP - new Vector3(8, 8, 8), (maxP - minP) + new Vector3(16, 16, 16)),
        });
    }
}
