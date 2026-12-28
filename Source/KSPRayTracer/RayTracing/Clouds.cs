using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRayTracer
{
    /// <summary>
    
    
    /// </summary>
    public sealed class CloudMaterial
    {
        public string Body, Layer;
        public float Reflect = 0.95f, Shine = 0.8f, Density = 1f;
        public Vector4 Light;          // own light, linear
        public bool Edited;

        static Dictionary<string, CloudMaterial> all;
        static Dictionary<string, ConfigNode> nodes;

        static string Id(string body, string layer) { return body + "|" + (layer ?? ""); }
        
        internal static CloudMaterial For(string body, string layer, Color glow)
        {
            Load();
            CloudMaterial m; string id = Id(body, layer);
            if (all.TryGetValue(id, out m)) return m;
            return all[id] = Build(body, layer, glow);
        }

        static void Load()
        {
            if (all != null) return;
            all = new Dictionary<string, CloudMaterial>(); nodes = new Dictionary<string, ConfigNode>();
            foreach (ConfigNode n in GameDatabase.Instance.GetConfigNodes("KSPRT_CLOUDS")) Add(n);
            try
            {
                
                ConfigNode root = System.IO.File.Exists(PlanetSurface.EditedPath) ? ConfigNode.Load(PlanetSurface.EditedPath) : null;
                if (root != null) foreach (ConfigNode n in root.GetNodes("KSPRT_CLOUDS"))
                {
                    string body = n.GetValue("name"), layer = n.GetValue("Layer");
                    if (string.IsNullOrEmpty(body) || string.IsNullOrEmpty(layer)) continue;
                    CloudMaterial m = Build(body.Trim(), layer.Trim(), Color.clear);
                    m.Read(n); m.Edited = true; all[Id(m.Body, m.Layer)] = m;
                }
            }
            catch (Exception e) { Log.Warn("Could not read the clouds in PlanetsEdited.cfg: " + e.Message); }
        }

        static void Add(ConfigNode n)
        {
            string body = n.GetValue("name"), layer = n.GetValue("Layer");
            if (string.IsNullOrEmpty(body)) { Log.Warn("Found a KSPRT_CLOUDS without a name: ignored."); return; }
            nodes[Id(body.Trim(), layer != null ? layer.Trim() : null)] = n;
        }

        static CloudMaterial Build(string body, string layer, Color glow)
        {
            var m = new CloudMaterial { Body = body, Layer = layer };
            bool aurora = glow.maxColorComponent > 0f;
            
            ConfigNode n;
            if (!aurora) { if (nodes.TryGetValue(Id("Default", null), out n)) m.Read(n); if (nodes.TryGetValue(Id(body, null), out n)) m.Read(n); }
            else { m.Reflect = 0f; m.Light = new Vector4(glow.r, glow.g, glow.b, 0f) * (AuroraLight / glow.maxColorComponent); }
            if (nodes.TryGetValue(Id(body, layer), out n)) m.Read(n);
            return m;
        }
        const float AuroraLight = 0f;   // a real aurora can't light the ground: it painted the night red and green

        void Read(ConfigNode n)
        {
            Reflect = Mathf.Clamp01(PlanetSurface.Number(n, "Reflect", Reflect));
            Shine = Mathf.Clamp01(PlanetSurface.Number(n, "Shine", Shine));
            Density = Mathf.Clamp(PlanetSurface.Number(n, "Density", Density), 0f, 10f);
            if (n.HasValue("Light")) Light = PlanetSurface.Glow(n, "Light");
        }

        public static void Restore(CloudMaterial m, Color glow) { Load(); all[Id(m.Body, m.Layer)] = Build(m.Body, m.Layer, glow); }

        internal static void WriteEdited(System.Text.StringBuilder t)
        {
            if (all == null) Load();
            foreach (CloudMaterial m in all.Values)
            {
                if (!m.Edited) continue;
                float k = Mathf.Max(m.Light.x, Mathf.Max(m.Light.y, m.Light.z)), d = k > 0f ? k : 1f;
                t.Append("KSPRT_CLOUDS\n{\n\tname = ").Append(m.Body).Append("\n\tLayer = ").Append(m.Layer).Append("\n\tReflect = ").Append(N(m.Reflect))
                    .Append("\n\tShine = ").Append(N(m.Shine)).Append("\n\tDensity = ").Append(N(m.Density)).Append("\n\tLight = ").Append(N(m.Light.x / d)).Append(", ")
                    .Append(N(m.Light.y / d)).Append(", ").Append(N(m.Light.z / d)).Append(", ").Append(N(k)).Append("\n}\n");
            }
        }
        static string N(float v) { return v.ToString("0.####", CultureInfo.InvariantCulture); }
    }

    /// <summary>
    
    /// </summary>
    internal static class EveClouds
    {
        internal sealed class Layer
        {
            public string Name, Body;
            public object Volume;
            public bool Glow;              // aurora: only gives light
            public Color Chroma;           // color of the layer with its strongest channel at 1, linear
            public float Inner, Outer, Thick, Erosion;
            public int Types;
            public readonly Vector4[] Type = new Vector4[CloudScene.Types];
            public readonly double[] Tiling = new double[CloudScene.Types];
            public Texture Cover, Kind, Curves, Noise;
            public bool CoverCube, KindCube;
            public Vector4 CoverMask, KindMask;
            
            public bool Visible; public float FadeCover, FadeDensity; public Matrix4x4 ToCloud; public double X, Y, Z;
            
            public int Seen = -1;
            public CloudMaterial Material { get { return CloudMaterial.For(Body, Name, Glow ? Chroma : Color.clear); } }
            public bool Usable { get { return Visible && Types > 0 && Seen != 0 && FadeCover > 0.001f && FadeDensity > 0.001f && Curves != null; } }
            public float Weight { get { return Mathf.Sqrt(Seen < 0 ? 1f : Seen / 4096f) * Mathf.Min(Thick, 6f); } }
        }

        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        static bool looked, broken;
        static MethodInfo getList, reinit;
        static PropertyInfo pName, pBody, pVolume, pCover, pKind, pTypes, pInner, pOuter, pRotation, pFadeDensity, pFadeCover, pMarch, pEnabled, pFxOnly, pFade;
        static FieldInfo fNoise, fCurves, fWrapper, fColor, fX, fY, fZ, fProbes;
        static float nextRead;
        static readonly List<Layer> layers = new List<Layer>();
        static string logged;

        internal static List<Layer> Layers { get { return layers; } }
        internal static bool Installed { get { Find(); return getList != null; } }

        static void Find()
        {
            if (looked) return;
            looked = true;
            try
            {
                Type manager = Type.GetType("Atmosphere.CloudsManager, Atmosphere"), cloud = Type.GetType("Atmosphere.CloudsObject, Atmosphere"),
                    volume = Type.GetType("Atmosphere.CloudsRaymarchedVolume, Atmosphere"), quality = Type.GetType("Atmosphere.RaymarchedCloudsQualityManager, Atmosphere"),
                    drawer = Type.GetType("Atmosphere.DeferredRaymarchedVolumetricCloudsRenderer, Atmosphere"), march = Type.GetType("Atmosphere.RaymarchingSettings, Atmosphere");
                if (manager == null || cloud == null || volume == null || march == null) { Log.Info("No EVE volumetric clouds: Ultra mode runs without traced clouds."); return; }
                pName = Need(cloud.GetProperty("Name", Any), "Name"); pBody = Need(cloud.GetProperty("Body", Any), "Body"); pVolume = Need(cloud.GetProperty("LayerRaymarchedVolume", Any), "LayerRaymarchedVolume");
                pCover = Need(volume.GetProperty("CoverageMap", Any), "CoverageMap"); pKind = Need(volume.GetProperty("CloudTypeMap", Any), "CloudTypeMap"); pTypes = Need(volume.GetProperty("CloudTypes", Any), "CloudTypes");
                pInner = Need(volume.GetProperty("InnerSphereRadius", Any), "InnerSphereRadius"); pOuter = Need(volume.GetProperty("OuterSphereRadius", Any), "OuterSphereRadius");
                pRotation = Need(volume.GetProperty("CloudRotationMatrix", Any), "CloudRotationMatrix"); pFadeDensity = Need(volume.GetProperty("CurrentTimeFadeDensity", Any), "CurrentTimeFadeDensity");
                pFadeCover = Need(volume.GetProperty("CurrentTimeFadeCoverage", Any), "CurrentTimeFadeCoverage"); pMarch = Need(volume.GetProperty("RaymarchingSettings", Any), "RaymarchingSettings");
                pEnabled = Need(volume.GetProperty("enabled", Any), "enabled"); pFade = volume.GetProperty("VolumetricLayerScaledFade", Any); pFxOnly = Need(march.GetProperty("FxOnlyLayer", Any), "FxOnlyLayer");
                fNoise = Need(volume.GetField("baseNoiseRT", Any), "baseNoiseRT"); fCurves = Need(volume.GetField("curvesTexture", Any), "curvesTexture"); fWrapper = Need(volume.GetField("noise", Any), "noise");
                fColor = Need(volume.GetField("color", Any), "color"); fX = Need(volume.GetField("timeXoffset", Any), "timeXoffset"); fY = Need(volume.GetField("timeYoffset", Any), "timeYoffset"); fZ = Need(volume.GetField("timeZoffset", Any), "timeZoffset");
                if (quality != null) fProbes = quality.GetField("renderCloudsInReflectionProbes", Any);
                if (drawer != null) reinit = drawer.GetMethod("ReinitAll", Any);
                for (Type t = manager.BaseType; t != null && getList == null; t = t.BaseType) getList = t.GetMethod("GetObjectList", Any);
                Need(getList, "GetObjectList");
            }
            catch (Exception e) { getList = null; Log.Warn("These volumetric clouds are a version this mod doesn't know (" + e.Message + "): Ultra runs without traced clouds."); }
        }

        static T Need<T>(T member, string name) where T : class { if (member == null) throw new MissingMemberException(name); return member; }
        
        internal static void Read()
        {
            Find();
            if (getList == null || broken) return;
            try
            {
                if (Time.realtimeSinceStartup >= nextRead || Time.realtimeSinceStartup < nextRead - 5f) { nextRead = Time.realtimeSinceStartup + 2f; ReadFixed(); }
                foreach (Layer l in layers)
                {
                    l.Visible = (bool)pEnabled.GetValue(l.Volume, null);
                    if (!l.Visible) continue;
                    l.FadeCover = (float)pFadeCover.GetValue(l.Volume, null);
                    l.FadeDensity = (float)pFadeDensity.GetValue(l.Volume, null) * (pFade != null ? Mathf.Clamp01((float)pFade.GetValue(l.Volume, null)) : 1f);
                    l.ToCloud = (Matrix4x4)pRotation.GetValue(l.Volume, null);
                    l.X = (double)fX.GetValue(l.Volume); l.Y = (double)fY.GetValue(l.Volume); l.Z = (double)fZ.GetValue(l.Volume);
                }
            }
            catch (Exception e) { broken = true; layers.Clear(); Log.Warn("Could not read the volumetric clouds, going on without them: " + e); }
        }

        static void ReadFixed()
        {
            CelestialBody body = FlightGlobals.fetch != null ? FlightGlobals.currentMainBody : null;
            var before = new Dictionary<object, Layer>();
            foreach (Layer l in layers) before[l.Volume] = l;
            layers.Clear();
            var list = getList.Invoke(null, null) as System.Collections.IEnumerable;
            if (body == null || list == null) return;
            foreach (object o in list)
            {
                
                if (ReferenceEquals(o, null) || (string)pBody.GetValue(o, null) != body.bodyName) continue;
                object v = pVolume.GetValue(o, null);
                if (v == null) continue;
                object march = pMarch.GetValue(v, null);
                if (march != null && (bool)pFxOnly.GetValue(march, null)) continue;   // sound and rain layers without a body
                Layer l;
                if (!before.TryGetValue(v, out l)) l = new Layer { Volume = v };
                l.Name = (string)pName.GetValue(o, null); l.Body = body.bodyName;
                l.Inner = (float)pInner.GetValue(v, null); l.Outer = (float)pOuter.GetValue(v, null);
                ReadTypes(l, v);
                float height = l.Outer - l.Inner;
                if (l.Types == 0 || l.Thick <= 0f || height <= 1f || l.Outer > body.Radius * 3.0) continue;   // empty, or a planet's rings
                Color c = (Color)fColor.GetValue(v);
                float top = c.maxColorComponent;
                c = top > 0f ? c / top : Color.white;
                l.Chroma = QualitySettings.activeColorSpace == ColorSpace.Gamma ? c.linear : c;
                object wrapper = fWrapper.GetValue(v);
                l.Noise = fNoise.GetValue(v) as Texture; l.Curves = fCurves.GetValue(v) as Texture;
                l.Erosion = wrapper != null && l.Noise != null ? (float)wrapper.GetType().GetProperty("ErosionDepth", Any).GetValue(wrapper, null) : 0f;
                if (!Map(pCover.GetValue(v, null), new Vector4(0, 0, 0, 1), out l.Cover, out l.CoverCube, out l.CoverMask) ||
                    !Map(pKind.GetValue(v, null), new Vector4(1, 0, 0, 0), out l.Kind, out l.KindCube, out l.KindMask)) continue;
                layers.Add(l);
            }
            string names = "";
            foreach (Layer l in layers) names += (names == "" ? "" : ", ") + l.Name + (l.Glow ? " (light)" : "");
            if (names != logged) { logged = names; Log.Info("Clouds for the rays on " + body.bodyName + ": " + (names == "" ? "none" : names)); }
        }

        static PropertyInfo tDensity, tTiling, tHardness, tName;
        static void ReadTypes(Layer l, object volume)
        {
            var types = pTypes.GetValue(volume, null) as System.Collections.IList;
            l.Types = types != null ? Mathf.Min(types.Count, CloudScene.Types) : 0;
            l.Glow = false; float most = 0f;
            for (int i = 0; i < l.Types; i++)
            {
                object t = types[i];
                if (tDensity == null)
                {
                    tName = Need(t.GetType().GetProperty("TypeName", Any), "TypeName"); tTiling = Need(t.GetType().GetProperty("BaseNoiseTiling", Any), "BaseNoiseTiling");
                    tHardness = Need(t.GetType().GetProperty("NoiseEdgeHardness", Any), "NoiseEdgeHardness"); tDensity = Need(t.GetType().GetProperty("Density", Any), "Density");
                }
                float density = (float)tDensity.GetValue(t, null), tiling = Mathf.Max((float)tTiling.GetValue(t, null), 1f);
                l.Type[i] = new Vector4(density, Mathf.Clamp01(1f - (float)tHardness.GetValue(t, null)), 1f / tiling, 0f);
                l.Tiling[i] = tiling; most = Mathf.Max(most, density);
                string name = tName.GetValue(t, null) as string;
                if (name != null && name.IndexOf("aurora", StringComparison.OrdinalIgnoreCase) >= 0) l.Glow = true;
            }
            l.Thick = most * (l.Outer - l.Inner);
        }

        static PropertyInfo mType, mMask; static MethodInfo mGet;
        
        static bool Map(object wrapper, Vector4 plain, out Texture texture, out bool cube, out Vector4 mask)
        {
            texture = null; cube = false; mask = Vector4.zero;
            if (wrapper == null) return true;   // no map: covers everything, type 0
            if (mGet == null)
            {
                Type t = wrapper.GetType();
                mType = Need(t.GetProperty("Type", Any), "Type"); mMask = Need(t.GetProperty("AlphaMask", Any), "AlphaMask"); mGet = Need(t.GetMethod("GetTexture", Any, null, Type.EmptyTypes, null), "GetTexture");
            }
            texture = mGet.Invoke(wrapper, null) as Texture;
            if (texture == null) return false;
            cube = texture.dimension == TextureDimension.Cube;
            if (!cube && texture.dimension != TextureDimension.Tex2D) return false;
            mask = plain;
            if ((Convert.ToInt32(mType.GetValue(wrapper, null)) & 0xA) != 0)
            {
                string channel = mMask.GetValue(wrapper, null).ToString();
                mask = channel.EndsWith("_R") ? new Vector4(1, 0, 0, 0) : channel.EndsWith("_G") ? new Vector4(0, 1, 0, 0) : channel.EndsWith("_B") ? new Vector4(0, 0, 1, 0) : new Vector4(0, 0, 0, 1);
            }
            return true;
        }
        
        static int used = -1000; static bool cleared; static float nextCheck;
        internal static void Using() { used = Time.frameCount; }
        
        internal static void Tick()
        {
            bool want = Time.frameCount - used < 10;
            if ((want == cleared && Time.realtimeSinceStartup < nextCheck) || fProbes == null || reinit == null || broken) return;
            nextCheck = Time.realtimeSinceStartup + 2f;   // EVE rereads its configuration when changes are applied from its menu
            try
            {
                bool drawn = (bool)fProbes.GetValue(null);
                if (want && drawn) { fProbes.SetValue(null, false); reinit.Invoke(null, null); cleared = true; }
                else if (!want && cleared) { if (!drawn) { fProbes.SetValue(null, true); reinit.Invoke(null, null); } cleared = false; }
            }
            catch (Exception e) { reinit = null; Log.Warn("Could not remove the clouds from KSP's reflection (they will show twice in reflections): " + e.Message); }
        }
    }
    
    internal sealed class CloudScene
    {
        internal const int Slots = 6, Bodies = 4, Types = 8;
        const int MapSide = 1024, SkySide = 128, SeenMost = 24;
        const float MapReach = 60000f;

        static int P(string n) { return Shader.PropertyToID(n); }
        static readonly int ID_Count = P("_CloudCount"), ID_Total = P("_CloudTotal"), ID_Shell = P("_CloudShell"), ID_Look = P("_CloudLook"), ID_Tint = P("_CloudTint"), ID_Light = P("_CloudLight"),
            ID_Types = P("_CloudTypes"), ID_Offsets = P("_CloudOffsets"), ID_Frame = P("_CloudFrame"), ID_Center = P("_CloudCenter"), ID_East = P("_CloudEast"), ID_North = P("_CloudNorth"), ID_Up = P("_CloudUp"),
            ID_Sun = P("_CloudSun"), ID_SunColor = P("_CloudSunColor"), ID_Params = P("_CloudParams"), ID_Map = P("_CloudMap"), ID_Curves = P("_CloudCurves"), ID_Sky = P("_CloudSky"), ID_SkyBefore = P("_CloudSkyBefore"),
            ID_SkyOut = P("_CloudSkyOut"), ID_MapOut = P("_CloudMapOut"), ID_SeenOut = P("_CloudSeenOut"), ID_Cover2D = P("_CloudCover2D"), ID_CoverCube = P("_CloudCoverCube"), ID_Type2D = P("_CloudType2D"), ID_TypeCube = P("_CloudTypeCube"),
            ID_CoverMask = P("_CloudCoverMask"), ID_TypeMask = P("_CloudTypeMask"), ID_Bake = P("_CloudBake"), ID_EnvCube = P("_EnvCube");
        static readonly int[] ID_Noise = { P("_CloudNoise0"), P("_CloudNoise1"), P("_CloudNoise2"), P("_CloudNoise3"), P("_CloudNoise4"), P("_CloudNoise5") };

        readonly List<EveClouds.Layer> picked = new List<EveClouds.Layer>(), candidates = new List<EveClouds.Layer>();
        readonly Vector4[] shells = new Vector4[Slots], looks = new Vector4[Slots], tints = new Vector4[Slots], lights = new Vector4[Slots], types = new Vector4[Slots * Types], offsets = new Vector4[Slots * Types];
        readonly Matrix4x4[] frames = new Matrix4x4[Slots];
        readonly Texture[] curvesNow = new Texture[Slots];
        RenderTexture map; readonly RenderTexture[] sky = new RenderTexture[2]; int now;
        Texture2DArray curves;
        ComputeBuffer seen; bool reading, disposed; float nextSeen;
        Vector3 up, east, north; string plateBody; int bakedAt = -1000; int bodies;
        bool fresh = true;
        static Texture3D noNoise; static Texture2DArray noMap;

        internal bool Active { get { return picked.Count > 0; } }
        
        internal string Names { get { string s = ""; foreach (EveClouds.Layer l in picked) s += (s == "" ? "" : ", ") + l.Name; return s; } }
        
        internal void Prepare(ComputeShader cs, bool on, bool interior, Vector3d camera, Light sun)
        {
            picked.Clear();
            CelestialBody body = on && FlightGlobals.fetch != null ? FlightGlobals.currentMainBody : null;
            if (body != null) { EveClouds.Read(); Pick(); }
            cs.SetInt(ID_Total, picked.Count);
            if (picked.Count == 0) { cs.SetInt(ID_Count, 0); cs.SetVector(ID_Params, Vector4.zero); fresh = true; return; }
            EveClouds.Using();
            Allocate();

            Vector3 center = (Vector3)(body.position - camera);
            Vector3 here = -center.normalized; float distance = center.magnitude, altitude = distance - (float)body.Radius;
            
            if (plateBody != body.bodyName || Vector3.Dot(up, here) < Mathf.Cos(4000f / (float)body.Radius))
            {
                plateBody = body.bodyName; up = here;
                east = Vector3.Cross(up, Mathf.Abs(up.y) < 0.9f ? Vector3.up : Vector3.right).normalized; north = Vector3.Cross(east, up);
                bakedAt = -1000;
            }

            bodies = 0; float highest = 0f;
            for (int i = 0; i < picked.Count; i++)
            {
                EveClouds.Layer l = picked[i]; CloudMaterial m = l.Material;
                if (!l.Glow) { bodies++; highest = Mathf.Max(highest, l.Outer - l.Inner); }
                shells[i] = new Vector4(l.Inner, l.Outer, l.FadeCover, l.Erosion);
                looks[i] = new Vector4(0f, m.Shine, m.Density * l.FadeDensity, l.Types);
                tints[i] = new Vector4(l.Chroma.r, l.Chroma.g, l.Chroma.b, 0f) * m.Reflect;
                Vector4 light = m.Light;
                if (PlanetEditor.Blinks(l)) light = new Vector4(1.2f, 0.1f, 1f, 0f);
                lights[i] = light;
                for (int t = 0; t < Types; t++)
                {
                    int at = i * Types + t; int from = Mathf.Min(t, l.Types - 1);
                    types[at] = l.Type[from];
                    offsets[at] = new Vector4(Part(l.X / l.Tiling[from]), Part(l.Y / l.Tiling[from]), Part(l.Z / l.Tiling[from]), 0f);
                }
                frames[i] = l.ToCloud * Matrix4x4.Translate((Vector3)camera);
            }
            cs.SetInt(ID_Count, bodies);
            cs.SetVectorArray(ID_Shell, shells); cs.SetVectorArray(ID_Look, looks); cs.SetVectorArray(ID_Tint, tints); cs.SetVectorArray(ID_Light, lights);
            cs.SetVectorArray(ID_Types, types); cs.SetVectorArray(ID_Offsets, offsets); cs.SetMatrixArray(ID_Frame, frames);
            cs.SetVector(ID_Center, new Vector4(center.x, center.y, center.z, (float)body.Radius));
            cs.SetVector(ID_Up, up); cs.SetVector(ID_North, north); cs.SetVector(ID_East, new Vector4(east.x, east.y, east.z, MapReach));
            Vector3 toSun = sun != null ? -sun.transform.forward : up; Color c = sun != null ? sun.color : Color.black;
            cs.SetVector(ID_Sun, toSun); cs.SetVector(ID_SunColor, new Vector4(c.r, c.g, c.b, sun != null ? sun.intensity : 0f));
            
            float blend = fresh ? 1f : TimeWarp.CurrentRate > 4f ? 0.5f : 0.12f;
            cs.SetVector(ID_Params, new Vector4(blend, interior ? 0f : 1f, interior ? 0f : 1f, Mathf.Max(150000f, Mathf.Max(altitude * 4f, highest * 8f))));
        }

        static float Part(double v) { return (float)(v - Math.Floor(v)); }

        static bool Lights(CloudMaterial m) { return m.Light.x + m.Light.y + m.Light.z > 0f; }

        void Pick()
        {
            candidates.Clear();
            foreach (EveClouds.Layer l in EveClouds.Layers) if (l.Usable && l.Material.Density > 0f && (!l.Glow || Lights(l.Material) || PlanetEditor.Blinks(l))) candidates.Add(l);
            candidates.Sort((a, b) => b.Weight.CompareTo(a.Weight));
            int solid = 0, glow = 0;
            foreach (EveClouds.Layer l in candidates) if (!l.Glow && solid < Bodies) { picked.Add(l); solid++; }
            foreach (EveClouds.Layer l in candidates) if (l.Glow && glow < Slots - Bodies) { picked.Add(l); glow++; }
            
            picked.Sort((a, b) => a.Glow != b.Glow ? (a.Glow ? 1 : -1) : EveClouds.Layers.IndexOf(a).CompareTo(EveClouds.Layers.IndexOf(b)));
        }
        
        internal void Update(ComputeShader cs, int kSeen, int kMap, int kSky, Texture environment)
        {
            if (!Active) return;
            bool changed = false;
            for (int i = 0; i < picked.Count; i++)
                if (curvesNow[i] != picked[i].Curves)
                {
                    curvesNow[i] = picked[i].Curves; changed = true;
                    if (curvesNow[i].width == curves.width && curvesNow[i].height == curves.height && curvesNow[i].graphicsFormat == curves.graphicsFormat) Graphics.CopyTexture(curvesNow[i], 0, 0, curves, i, 0);
                    else Log.Warn("The curves of " + picked[i].Name + " come in a different format (" + curvesNow[i].graphicsFormat + ").");
                }
            if (changed) fresh = true;
            if (changed || Time.frameCount - bakedAt >= 8 || TimeWarp.CurrentRate > 4f)
            {
                bakedAt = Time.frameCount;
                cs.SetTexture(kMap, ID_MapOut, map);
                for (int i = 0; i < picked.Count; i++) { SetMap(cs, kMap, picked[i], i, MapSide); cs.Dispatch(kMap, MapSide / 8, MapSide / 8, 1); }
            }
            Look(cs, kSeen);
            Bind(cs, kSky, true);
            cs.SetTexture(kSky, ID_SkyBefore, sky[now]); cs.SetTexture(kSky, ID_SkyOut, sky[1 - now]); cs.SetTexture(kSky, ID_EnvCube, environment);
            cs.Dispatch(kSky, SkySide / 8, SkySide / 8, 1);
            now = 1 - now; fresh = false;
        }

        void SetMap(ComputeShader cs, int k, EveClouds.Layer l, int frame, int w)
        {
            cs.SetTexture(k, ID_Cover2D, l.Cover != null && !l.CoverCube ? l.Cover : Texture2D.whiteTexture);
            cs.SetTexture(k, ID_CoverCube, l.Cover != null && l.CoverCube ? l.Cover : SceneTypes.DummyCube());
            cs.SetTexture(k, ID_Type2D, l.Kind != null && !l.KindCube ? l.Kind : Texture2D.whiteTexture);
            cs.SetTexture(k, ID_TypeCube, l.Kind != null && l.KindCube ? l.Kind : SceneTypes.DummyCube());
            cs.SetVector(ID_CoverMask, l.CoverMask); cs.SetVector(ID_TypeMask, l.KindMask);
            cs.SetVector(ID_Bake, new Vector4(frame, l.CoverCube ? 1f : 0f, l.KindCube ? 1f : 0f, w));
        }
        
        void Look(ComputeShader cs, int k)
        {
            if (reading || Time.realtimeSinceStartup < nextSeen || !SystemInfo.supportsAsyncGPUReadback) return;
            nextSeen = Time.realtimeSinceStartup + 1.5f;
            var asked = new List<EveClouds.Layer>();
            foreach (EveClouds.Layer l in EveClouds.Layers) if (l.Visible && asked.Count < SeenMost) asked.Add(l);
            if (asked.Count == 0) return;
            if (seen == null) seen = new ComputeBuffer(SeenMost * 2, 4);
            seen.SetData(new uint[SeenMost * 2]);
            cs.SetBuffer(k, ID_SeenOut, seen);
            var turned = new Matrix4x4[Slots];
            for (int i = 0; i < asked.Count; i++)
            {
                turned[0] = asked[i].ToCloud; cs.SetMatrixArray(ID_Frame, turned);
                SetMap(cs, k, asked[i], 0, i); cs.Dispatch(k, 64, 1, 1);
            }
            cs.SetMatrixArray(ID_Frame, frames);
            reading = true;
            AsyncGPUReadback.Request(seen, delegate(AsyncGPUReadbackRequest r)
            {
                reading = false;
                if (disposed || r.hasError) return;
                var v = r.GetData<uint>();
                for (int i = 0; i < asked.Count; i++) asked[i].Seen = (int)v[i * 2 + 1];
            });
        }
        
        internal void Bind(ComputeShader cs, int k, bool all)
        {
            Dummies();
            cs.SetTexture(k, ID_Sky, Active ? (Texture)sky[now] : Texture2D.blackTexture);
            if (!all) return;
            cs.SetTexture(k, ID_Map, Active ? (Texture)map : noMap); cs.SetTexture(k, ID_Curves, Active ? (Texture)curves : noMap);
            for (int i = 0; i < Slots; i++) cs.SetTexture(k, ID_Noise[i], i < picked.Count && picked[i].Noise != null ? picked[i].Noise : noNoise);
        }

        static void Dummies()
        {
            if (noNoise == null) { noNoise = new Texture3D(1, 1, 1, TextureFormat.R8, false) { hideFlags = HideFlags.HideAndDontSave }; noNoise.SetPixels(new[] { Color.black }); noNoise.Apply(false); }
            if (noMap == null) { noMap = new Texture2DArray(1, 1, 1, TextureFormat.RG16, false, true) { hideFlags = HideFlags.HideAndDontSave }; noMap.SetPixels(new[] { Color.clear }, 0); noMap.Apply(false); }
        }

        void Allocate()
        {
            if (map != null && map.IsCreated() && sky[0].IsCreated() && sky[1].IsCreated()) return;
            Free();
            map = new RenderTexture(MapSide, MapSide, 0, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear)
            { dimension = TextureDimension.Tex2DArray, volumeDepth = Slots, enableRandomWrite = true, useMipMap = false, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            map.Create();
            for (int i = 0; i < 2; i++)
            {
                sky[i] = new RenderTexture(SkySide, SkySide, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                { enableRandomWrite = true, useMipMap = false, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
                sky[i].Create();
            }
            curves = new Texture2DArray(128, 128, Slots, TextureFormat.RG16, false, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            curves.Apply(false);
            for (int i = 0; i < Slots; i++) curvesNow[i] = null;
            bakedAt = -1000; fresh = true;
        }

        void Free()
        {
            foreach (RenderTexture t in new[] { map, sky[0], sky[1] }) if (t != null) { t.Release(); UnityEngine.Object.Destroy(t); }
            if (curves != null) UnityEngine.Object.Destroy(curves);
            map = sky[0] = sky[1] = null; curves = null;
        }

        internal void Dispose() { disposed = true; Free(); if (seen != null) seen.Release(); seen = null; }
    }
}
