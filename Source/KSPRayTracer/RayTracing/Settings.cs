using System;
using System.Globalization;
using UnityEngine;

namespace KSPRayTracer
{
    /// <summary>
    /// Settings read from GameData/KSPRayTracer/Settings.cfg (KSPRAYTRACER node).
    /// They all have a default value, so the mod works even if the file is missing.
    /// </summary>
    public static class Settings
    {
        /// <summary>The module's switch in the main menu.</summary>
        public static bool Enabled { get { return RayTracerModule.Instance.On && !Conflicts.Loaded; } set { RayTracerModule.Instance.On = value; } }
        public static bool CinematicEnabled = true;
        
        
        public const int ModeRay = 0, ModePath = 1, ModeCustom = 2, ModeLite = 3, ModeUltra = 4;
        public static int Mode = ModeRay;

        // Traced shadows towards the Sun and the local lights
        public static bool TracedShadows = true;
        public static float SunAngularRadius = 0.27f; // degrees (real Sun ≈ 0.27°)

        // Real-time path tracing (GI)
        public static float GIRangeKm = 3f;          // terrain and buildings within this radius enter the scene
        public static float GIRayLength = 800f;      // length of the bounced light rays (m)
        public static float GIStrength = 1f;         // bounced light
        public static float GIEnvIntensity = 1f;     // Replaces native ambient; no legacy 0.35 compensation for double lighting.
        public static float GIReflections = 1.0f;    // traced reflections on glossy surfaces (1 = physical energy)
        public static float GIReflectionMinSmoothness = 0.15f; // from this smoothness up the reflection is traced (used to be 0.3); below, cubemap
        public static float GIReflectionRangeScale = 1.5f;     // multiplies the distance up to which the reflection is traced
        public static bool GIWetSurfaces = true;     // EVE puddles and wet ground with traced reflections (captures the G-buffer after EVE)
        public static float GIAmbientReplace = 1f;   // how much of KSP's flat ambient is replaced by the GI
        public static float GISecondBounce = 1f;     // multiple bounces (reuses the previous frame's filtered light at the bounce point)
        public static float GIShadowStrength = 1f;   // how much direct Sun the traced shadow removes (1 = physical)
        public static int GITemporalFrames = 32;     // maximum accumulated frames (more = less noise, more ghosting)
        public static int GIDenoisePasses = 4;       // à-trous filter passes (effective radius 2^n pixels)
        public static int GISamples = 1;             // bounced light paths per traced pixel and frame
        public static int GIShadowSamples = 1;       // shadow rays per traced pixel and frame
        public static int GIReflectionSamples = 1;   // reflection rays per traced pixel and frame
        public static float GIBounceCache = 1f;      // at the end of the path it reuses that point's stored light: extra bounces without rays
        public static float GIFilterStrength = 4f;   // how much the filter blurs (more = smoother, less detail)
        public static float GIAntiLag = 1f;          // shortens the history if the light changed suddenly
        public static float GIRayScale = 1f;         // multiplies the length of every ray of the chosen quality
        public static float GIFireflyMax = 4f;       // brightness cap for a single stray ray
        public static float GIRelief = 1f;           // how much fine relief responds to the direction of the bounced light

        public static bool GIProbes = true;          // light probes for what is not on screen (always on in Light mode)
        public static int GIProbeBudget = 512;       // probes traced again per frame (32 rays each)
        public static bool GIClouds = false;         // EVE's volumetric clouds give light, shadow and reflection (Clouds.cfg). Ultra turns it on
        public static bool PlanetSurfaces = true;    // own reflection for each planet's ground (Planets.cfg)
        
        public static bool Compare;
        public static float CompareAt = 0.5f;

        public static int GIBuildBudget = 150000;    // triangles copied per frame to the thread that builds the BVHs
        public static int GIQuality = 1;             // 0 low, 1 medium, 2 high (trace resolution and ray length)
        public static int GIResolutionScale = 0;     // 0: chosen quality; 2..8: light resolution only, textures untouched.
        public static int GIBounces = 2;             // Explicit secondary path vertices, not a screen-space feedback approximation.
        public static int GIDebug = 0;               // 0 normal, 1 indirect light, 2 albedo, 3 shadows, 4 reflections, 5 cost
        public static int GIRayBudget = 1024;        // max steps per ray (nodes + triangles); keeps the GPU from hanging

        // Hardware ray tracing (DXR 1.1). Only enabled if KSP runs on Direct3D 12 (-force-d3d12).
        // With it ALL the rays go through the RT cores and the CPU no longer builds software BVHs (see RealtimeScene).
        public static bool HardwareRT = true;

        public const int DebugCount = 8;

        /// <summary>
        /// Applies all the settings of a mode at once. Both modes use the same tracer; what changes is how much work it does per
        /// frame. On Direct3D 12 with RT cores path tracing is the natural choice; on Direct3D 11 it is much heavier.
        /// </summary>
        public static void ApplyMode(int mode)
        {
            Mode = mode;
            GIClouds = mode == ModeUltra;
            if (mode == ModeRay)
            {
                GIBounces = 2; GISamples = 1; GIShadowSamples = 1; GIReflectionSamples = 1; GIBounceCache = 1f;
                GIQuality = 1; GIResolutionScale = 0; GITemporalFrames = 32; GIDenoisePasses = 4; GIProbeBudget = 512;
            }
            else if (mode == ModePath)
            {
                GIBounces = 3; GISamples = 2; GIShadowSamples = 2; GIReflectionSamples = 2; GIBounceCache = 1f;
                GIQuality = 2; GIResolutionScale = 0; GITemporalFrames = 48; GIDenoisePasses = 4; GIProbeBudget = 512;
            }
            else if (mode == ModeUltra)
            {
                GIBounces = 4; GISamples = 3; GIShadowSamples = 2; GIReflectionSamples = 3; GIBounceCache = 1f;
                GIQuality = 2; GIResolutionScale = 0; GITemporalFrames = 64; GIDenoisePasses = 4; GIProbeBudget = 1024;
            }
            else if (mode == ModeLite)
            {
                GIBounces = 1; GISamples = 1; GIShadowSamples = 1; GIReflectionSamples = 1; GIBounceCache = 1f;
                GIQuality = 1; GIResolutionScale = 0; GITemporalFrames = 24; GIDenoisePasses = 3; GIProbeBudget = 512;
            }
        }

        /// <summary>Trace scale and ray lengths (diffuse, shadow, shadow at the bounce, reflection) by quality.</summary>
        public static void GIQualityParams(out int scale, out Vector4 rays, out bool reflections)
        {
            switch (GIQuality)
            {
                case 0: scale = 4; rays = new Vector4(60f, 150f, 30f, 60f); reflections = true; break;
                case 2: scale = 2; rays = new Vector4(400f, 800f, 200f, 400f); reflections = true; break;
                default: scale = 3; rays = new Vector4(150f, 300f, 60f, 150f); reflections = true; break;
            }
            rays *= GIRayScale;
            if(GIResolutionScale>=1)scale=Mathf.Clamp(GIResolutionScale,1,8);
        }

        // Interior lighting (IVA), formerly the IVADynamicLighting mod
        public static bool IVAEnabled = true;            // remove the IVA's artificial light
        public static bool IVAUseTracedFill = true;      // traced bounced light replaces the IVA ambient
        public static bool IVAMirrorPartLights = true;   // the vessel's exterior lights shine inside
        public static bool IVAInteriorShadows = true;    // shadows from the interior lamps
        public static bool IVATwoSided = true;           // walls cast shadows from both sides
        public static bool IVAExteriorReflections = false; // exterior reflections that go through the walls
        public static float IVASunIntensity = 1.5f;
        public static float IVAAmbient = 0f;             // KSP ambient kept without GI (0 = none)
        public static float IVAAmbientFloor = 0f;        // minimum ambient without GI
        public static float IVAShadowDistance = 40f;
        public static float IVAShadowBias = 0.025f;
        public static float IVANormalBias = 0.025f;
        public static int IVAShadowResolution = 2048;
        public static int IVAMaxPartLights = 16;

        // Debug
        public static bool FlipY = false;      // in case the reconstruction comes out flipped
        public static KeyCode ToggleKey = KeyCode.O;  // Alt + key
        public static KeyCode DebugKey = KeyCode.P;   // Alt + key
        public static KeyCode PlanetEditorKey = KeyCode.O;   // Shift + key
        public static bool VerboseLog = false;

        const string NodeName = "KSPRAYTRACER";
        static bool loadedOnce;

        /// <summary>Settings saved from the panel (GameDatabase doesn't load PluginData, so it doesn't clash with Settings.cfg).</summary>
        public static string UserSettingsPath
        {
            get { return System.IO.Path.Combine(KSPUtil.ApplicationRootPath, "GameData/KSPRayTracer/PluginData/Settings.cfg"); }
        }

        /// <summary>Reads Settings.cfg and, on top, the settings saved from the panel. Only the first time per game session.</summary>
        public static void Load()
        {
            if (loadedOnce) return;
            loadedOnce = true;

            try
            {
                ConfigNode[] nodes = GameDatabase.Instance.GetConfigNodes(NodeName);
                if (nodes != null && nodes.Length > 0) Apply(nodes[0]);
                else Log.Info("No KSPRAYTRACER node in GameData, using default values.");
            }
            catch (Exception e)
            {
                Log.Warn("Could not read Settings.cfg: " + e.Message);
            }

            try
            {
                
                if (!System.IO.File.Exists(UserSettingsPath) && !KSPRayTracer.HardwareRT.DeviceOk)
                {
                    ApplyMode(ModeLite);
                    Log.Info("This GPU has no RT cores (or KSP is not on Direct3D 12): starting in Light mode.");
                }
                if (System.IO.File.Exists(UserSettingsPath))
                {
                    ConfigNode root = ConfigNode.Load(UserSettingsPath);
                    ConfigNode user = root != null ? root.GetNode(NodeName) : null;
                    if (user != null)
                    {
                        Apply(user);
                        Log.Info("Panel settings loaded from " + UserSettingsPath);
                    }
                }
            }
            catch (Exception e)
            {
                Log.Warn("Could not read the panel settings: " + e.Message);
            }
        }

        /// <summary>Saves the settings that can be changed from the panel.</summary>
        public static bool SaveUser()
        {
            try
            {
                ConfigNode n = new ConfigNode(NodeName);
                n.AddValue("TracedShadows", TracedShadows.ToString());
                n.AddValue("SunAngularRadius", SunAngularRadius.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("FlipY", FlipY.ToString());
                n.AddValue("GIDebug", GIDebug.ToString(CultureInfo.InvariantCulture));
                n.AddValue("CinematicEnabled", CinematicEnabled.ToString());
                n.AddValue("GIRangeKm", GIRangeKm.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("GIQuality", GIQuality.ToString(CultureInfo.InvariantCulture));
                n.AddValue("GIResolutionScale",GIResolutionScale.ToString(CultureInfo.InvariantCulture));
                n.AddValue("Mode", Mode.ToString(CultureInfo.InvariantCulture));
                n.AddValue("GISamples", GISamples.ToString(CultureInfo.InvariantCulture));
                n.AddValue("GIShadowSamples", GIShadowSamples.ToString(CultureInfo.InvariantCulture));
                n.AddValue("GIReflectionSamples", GIReflectionSamples.ToString(CultureInfo.InvariantCulture));
                n.AddValue("GIBounceCache", GIBounceCache.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("GIFilterStrength", GIFilterStrength.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("GIAntiLag", GIAntiLag.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("GIFireflyMax", GIFireflyMax.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("GIRayScale", GIRayScale.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("GIRelief", GIRelief.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("GIBounces", GIBounces.ToString(CultureInfo.InvariantCulture));
                n.AddValue("GIStrength", GIStrength.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("GIEnvIntensity", GIEnvIntensity.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("GIReflections", GIReflections.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("GIReflectionMinSmoothness", GIReflectionMinSmoothness.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("GIReflectionRangeScale", GIReflectionRangeScale.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("GIWetSurfaces", GIWetSurfaces.ToString());
                n.AddValue("GIAmbientReplace", GIAmbientReplace.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("GISecondBounce", GISecondBounce.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("GIShadowStrength", GIShadowStrength.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("GITemporalFrames", GITemporalFrames.ToString(CultureInfo.InvariantCulture));
                n.AddValue("GIDenoisePasses", GIDenoisePasses.ToString(CultureInfo.InvariantCulture));
                n.AddValue("GIProbes", GIProbes.ToString());
                n.AddValue("GIProbeBudget", GIProbeBudget.ToString(CultureInfo.InvariantCulture));
                n.AddValue("GIClouds", GIClouds.ToString());
                n.AddValue("PlanetSurfaces", PlanetSurfaces.ToString());
                n.AddValue("IVAEnabled", IVAEnabled.ToString());
                n.AddValue("IVAUseTracedFill", IVAUseTracedFill.ToString());
                n.AddValue("IVAMirrorPartLights", IVAMirrorPartLights.ToString());
                n.AddValue("IVAInteriorShadows", IVAInteriorShadows.ToString());
                n.AddValue("IVAExteriorReflections", IVAExteriorReflections.ToString());
                n.AddValue("HardwareRT", HardwareRT.ToString());
                n.AddValue("IVASunIntensity", IVASunIntensity.ToString("0.###", CultureInfo.InvariantCulture));
                n.AddValue("IVAAmbient", IVAAmbient.ToString("0.###", CultureInfo.InvariantCulture));
                ConfigNode root = new ConfigNode();
                root.AddNode(n);
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(UserSettingsPath));
                root.Save(UserSettingsPath);
                Log.Info("Settings saved to " + UserSettingsPath);
                return true;
            }
            catch (Exception e)
            {
                Log.Error("Could not save the settings: " + e.Message);
                return false;
            }
        }

        static void Apply(ConfigNode node)
        {
            int mode = GetInt(node, "Mode", -1);
            if (mode == ModeRay || mode == ModePath || mode == ModeLite || mode == ModeUltra) ApplyMode(mode);   // whatever is written separately outweighs the mode
            else if (mode == ModeCustom) Mode = ModeCustom;
            CinematicEnabled = GetBool(node, "CinematicEnabled", CinematicEnabled);
            TracedShadows = GetBool(node, "TracedShadows", TracedShadows);
            SunAngularRadius = Mathf.Clamp(GetFloat(node, "SunAngularRadius", SunAngularRadius), 0f, 10f);
            FlipY = GetBool(node, "FlipY", FlipY);
            ToggleKey = GetKey(node, "ToggleKey", ToggleKey);
            DebugKey = GetKey(node, "DebugKey", DebugKey);
            PlanetEditorKey = GetKey(node, "PlanetEditorKey", PlanetEditorKey);
            VerboseLog = GetBool(node, "VerboseLog", VerboseLog);
            GIRangeKm = Mathf.Clamp(GetFloat(node, "GIRangeKm", GIRangeKm), 0.2f, 50f);
            GIRayLength = Mathf.Clamp(GetFloat(node, "GIRayLength", GIRayLength), 10f, 20000f);
            GIStrength = Mathf.Clamp(GetFloat(node, "GIStrength", GIStrength), 0f, 4f);
            GIEnvIntensity = Mathf.Clamp(GetFloat(node, "GIEnvIntensity", GIEnvIntensity), 0f, 4f);
            GIReflections = Mathf.Clamp(GetFloat(node, "GIReflections", GIReflections), 0f, 4f);
            GIReflectionMinSmoothness = Mathf.Clamp(GetFloat(node, "GIReflectionMinSmoothness", GIReflectionMinSmoothness), 0f, 0.8f);
            GIReflectionRangeScale = Mathf.Clamp(GetFloat(node, "GIReflectionRangeScale", GIReflectionRangeScale), 0.25f, 4f);
            GIWetSurfaces = GetBool(node, "GIWetSurfaces", GIWetSurfaces);
            GIAmbientReplace = Mathf.Clamp01(GetFloat(node, "GIAmbientReplace", GIAmbientReplace));
            GISecondBounce = Mathf.Clamp(GetFloat(node, "GISecondBounce", GISecondBounce), 0f, 1.5f);
            GIShadowStrength = Mathf.Clamp01(GetFloat(node, "GIShadowStrength", GIShadowStrength));
            GITemporalFrames = Mathf.Clamp(GetInt(node, "GITemporalFrames", GITemporalFrames), 2, 128);
            GIDenoisePasses = Mathf.Clamp(GetInt(node, "GIDenoisePasses", GIDenoisePasses), 0, 5);
            GIBuildBudget = Mathf.Clamp(GetInt(node, "GIBuildBudget", GIBuildBudget), 1000, 2000000);
            GIQuality = Mathf.Clamp(GetInt(node, "GIQuality", GIQuality), 0, 2);
            GIResolutionScale=Mathf.Clamp(GetInt(node,"GIResolutionScale",GIResolutionScale),0,8);
            GIRayScale = Mathf.Clamp(GetFloat(node, "GIRayScale", GIRayScale), 0.25f, 4f);
            GISamples = Mathf.Clamp(GetInt(node, "GISamples", GISamples), 1, 8);
            GIShadowSamples = Mathf.Clamp(GetInt(node, "GIShadowSamples", GIShadowSamples), 1, 8);
            GIReflectionSamples = Mathf.Clamp(GetInt(node, "GIReflectionSamples", GIReflectionSamples), 1, 8);
            GIBounceCache = Mathf.Clamp01(GetFloat(node, "GIBounceCache", GIBounceCache));
            GIFilterStrength = Mathf.Clamp(GetFloat(node, "GIFilterStrength", GIFilterStrength), 0.5f, 12f);
            GIAntiLag = Mathf.Clamp01(GetFloat(node, "GIAntiLag", GIAntiLag));
            GIFireflyMax = Mathf.Clamp(GetFloat(node, "GIFireflyMax", GIFireflyMax), 1f, 32f);
            GIRelief = Mathf.Clamp(GetFloat(node, "GIRelief", GIRelief), 0f, 1.5f);
            GIBounces = Mathf.Clamp(GetInt(node, "GIBounces", GIBounces), 1, 4);
            GIProbes = GetBool(node, "GIProbes", GIProbes);
            GIProbeBudget = Mathf.Clamp(GetInt(node, "GIProbeBudget", GIProbeBudget), 64, 2048);
            GIClouds = GetBool(node, "GIClouds", GIClouds);
            PlanetSurfaces = GetBool(node, "PlanetSurfaces", PlanetSurfaces);
            GIDebug = Mathf.Clamp(GetInt(node, "GIDebug", GIDebug), 0, DebugCount - 1);
            GIRayBudget = Mathf.Clamp(GetInt(node, "GIRayBudget", GIRayBudget), 64, 8192);
            IVAEnabled = GetBool(node, "IVAEnabled", IVAEnabled);
            IVAUseTracedFill = GetBool(node, "IVAUseTracedFill", IVAUseTracedFill);
            IVAMirrorPartLights = GetBool(node, "IVAMirrorPartLights", IVAMirrorPartLights);
            IVAInteriorShadows = GetBool(node, "IVAInteriorShadows", IVAInteriorShadows);
            IVATwoSided = GetBool(node, "IVATwoSided", IVATwoSided);
            IVAExteriorReflections = GetBool(node, "IVAExteriorReflections", IVAExteriorReflections);
            HardwareRT = GetBool(node, "HardwareRT", HardwareRT);
            IVASunIntensity = Mathf.Clamp(GetFloat(node, "IVASunIntensity", IVASunIntensity), 0f, 4f);
            IVAAmbient = Mathf.Clamp01(GetFloat(node, "IVAAmbient", IVAAmbient));
            IVAAmbientFloor = Mathf.Clamp(GetFloat(node, "IVAAmbientFloor", IVAAmbientFloor), 0f, 0.2f);
            IVAShadowDistance = Mathf.Clamp(GetFloat(node, "IVAShadowDistance", IVAShadowDistance), 5f, 250f);
            IVAShadowBias = Mathf.Clamp(GetFloat(node, "IVAShadowBias", IVAShadowBias), 0f, 2f);
            IVANormalBias = Mathf.Clamp(GetFloat(node, "IVANormalBias", IVANormalBias), 0f, 2f);
            IVAShadowResolution = Mathf.ClosestPowerOfTwo(Mathf.Clamp(GetInt(node, "IVAShadowResolution", IVAShadowResolution), 256, 4096));
            IVAMaxPartLights = Mathf.Clamp(GetInt(node, "IVAMaxPartLights", IVAMaxPartLights), 0, 64);
        }

        static float GetFloat(ConfigNode n, string key, float def)
        {
            string v = n.GetValue(key);
            float r;
            return v != null && float.TryParse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out r) ? r : def;
        }

        static int GetInt(ConfigNode n, string key, int def)
        {
            string v = n.GetValue(key);
            int r;
            return v != null && int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out r) ? r : def;
        }

        static bool GetBool(ConfigNode n, string key, bool def)
        {
            string v = n.GetValue(key);
            bool r;
            return v != null && bool.TryParse(v.Trim(), out r) ? r : def;
        }

        static KeyCode GetKey(ConfigNode n, string key, KeyCode def)
        {
            string v = n.GetValue(key);
            if (v == null) return def;
            try { return (KeyCode)Enum.Parse(typeof(KeyCode), v.Trim(), true); }
            catch { return def; }
        }
    }

    internal static class Log
    {
        const string Prefix = "[KSPRayTracer] ";
        public static void Info(string m) { Debug.Log(Prefix + m); }
        public static void Warn(string m) { Debug.LogWarning(Prefix + m); }
        public static void Error(string m) { Debug.LogError(Prefix + m); }
        public static void Verbose(string m) { if (Settings.VerboseLog) Debug.Log(Prefix + m); }
    }
}
