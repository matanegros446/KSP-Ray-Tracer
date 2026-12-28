using System.Collections.Generic;
using UnityEngine;

namespace KSPRayTracer.Core
{
    /// <summary>
    /// Finds the 3D camera and the main light in any scene (flight, Space Center, VAB/SPH).
    /// In flight and at the KSC the light is KSP's Sun; in the hangars it is the strongest directional light.
    /// </summary>
    public static class SceneLights
    {
        const int LayerDefault = 0;
        const int LayerLocalScenery = 15;

        static Light cachedLight;
        static float nextLightScan;
        static GameScenes lightScene;

        public static bool IsSupportedScene(GameScenes s)
        {
            return s == GameScenes.FLIGHT || s == GameScenes.SPACECENTER || s == GameScenes.EDITOR || s == GameScenes.MAINMENU || s == GameScenes.TRACKSTATION;
        }

        public static Light MainLight() { return MainLight(FindWorldCamera()); }
        public static Light MainLight(Camera camera)
        {
            bool editor = HighLogic.LoadedScene == GameScenes.EDITOR;
            bool interior = IsInterior(camera);
            if (!editor && !interior && Sun.Instance != null && AffectsWorld(Sun.Instance.sunLight, camera))
                return Sun.Instance.sunLight;
            if (!editor && !interior && AffectsWorld(RenderSettings.sun, camera)) return RenderSettings.sun;

            if (lightScene == HighLogic.LoadedScene && lightCamera == camera && AffectsWorld(cachedLight, camera) && Time.realtimeSinceStartup < nextLightScan) return cachedLight;
            lightCamera = camera;
            lightScene = HighLogic.LoadedScene;
            nextLightScan = Time.realtimeSinceStartup + 2f;
            cachedLight = null;
            float best = 0f;
            Light[] lights = Lights();
            for (int i = 0; i < lights.Length; i++)
            {
                Light l = lights[i];
                if (!AffectsWorld(l, camera) || l.type != LightType.Directional) continue;
                if (editor && l.gameObject.layer == 10) continue;
                if (l.intensity > best) { best = l.intensity; cachedLight = l; }
            }
            return cachedLight;
        }

        /// <summary>Direction towards the light and its color*intensity.</summary>
        public static void MainLightParams(out Vector3 toLight, out Color color)
        {
            Light l = MainLight();
            if (l == null) { toLight = Vector3.up; color = Color.black; return; }
            toLight = -l.transform.forward;
            color = l.color * l.intensity;
        }

        static bool AffectsWorld(Light light, Camera camera)
        {
            return light != null && light.isActiveAndEnabled && light.type == LightType.Directional &&
                (camera == null || (light.cullingMask & camera.cullingMask) != 0);
        }

        static ReflectionProbe environment;
        static Camera lightCamera, environmentCamera;
        static GameScenes environmentScene;
        static float nextProbeScan;
        static ReflectionProbe[] probes;
        public static Texture Environment(Camera camera, out bool hdr)
        {
            if (environmentScene != HighLogic.LoadedScene || environmentCamera != camera || Time.realtimeSinceStartup >= nextProbeScan)
            {
                if(probes==null||environmentScene!=HighLogic.LoadedScene||Time.realtimeSinceStartup>=nextProbeScan)
                {probes=Object.FindObjectsOfType<ReflectionProbe>();nextProbeScan=Time.realtimeSinceStartup+1;}
                environmentCamera = camera;
                environmentScene = HighLogic.LoadedScene;
                environment = null; float best = float.NegativeInfinity;
                foreach (ReflectionProbe p in probes)
                {
                    if (p==null || !p.isActiveAndEnabled || p.realtimeTexture == null) continue;
                    float score = -Vector3.SqrMagnitude(p.transform.position - camera.transform.position);
                    if (HighLogic.LoadedScene == GameScenes.EDITOR && p.name.Contains("VAB/SPH")) score += 1e12f;
                    if (HighLogic.LoadedScene == GameScenes.SPACECENTER && p.name.Contains("KSC")) score += 1e12f;
                    if (score > best) { best = score; environment = p; }
                }
            }
            hdr = environment != null && environment.hdr;
            if (environment != null && environment.realtimeTexture != null) return environment.realtimeTexture;
            // Unity 6: RenderSettings.customReflection throws ArgumentException if the environment reflection isn't a
            // Cubemap (for example a Deferred/Scatterer RenderTexture, or nothing in the menu). That stopped the render.
            // customReflectionTexture returns the texture whatever its type.
            Texture custom = null;
            try { custom = RenderSettings.customReflectionTexture; } catch (System.Exception) { custom = null; }
            Cubemap cube = custom as Cubemap;
            RenderTexture rt = custom as RenderTexture;
            hdr = (cube != null && (cube.format == TextureFormat.RGBAHalf || cube.format == TextureFormat.RGBAFloat))
               || (rt != null && (rt.format == RenderTextureFormat.ARGBHalf || rt.format == RenderTextureFormat.ARGBFloat || rt.format == RenderTextureFormat.DefaultHDR));
            if (custom != null && custom.dimension != UnityEngine.Rendering.TextureDimension.Cube) { hdr = false; return null; }
            return custom;
        }

        static Light[] sceneLights;
        static float nextLocalScan;
        static GameScenes localScene;
        static Light[] Lights()
        {
            if(sceneLights==null||localScene!=HighLogic.LoadedScene||Time.realtimeSinceStartup>=nextLocalScan)
            {sceneLights=Object.FindObjectsOfType<Light>();nextLocalScan=Time.realtimeSinceStartup+1;localScene=HighLogic.LoadedScene;}
            return sceneLights;
        }
        
        public const int MaxLocal = 24;

        sealed class Lamp { public Light Light; public float Score, Weight; public bool Wanted; }
        
        sealed class LampSet { public Camera Camera; public GameScenes Scene; public readonly List<Lamp> Held = new List<Lamp>(); public float NextPick, Last; }
        static readonly List<LampSet> lampSets = new List<LampSet>();
        static readonly List<Lamp> candidates = new List<Lamp>();
        const float LampFade = 0.6f;   // seconds

        /// <summary>
        
        
        /// </summary>
        public static int LocalLights(Camera camera, Vector4[] positions, Vector4[] colors, Vector4[] directions, Vector4[] spots)
        {
            LampSet set = null;
            for (int i = lampSets.Count - 1; i >= 0; i--)
            {
                if (lampSets[i].Camera == null) lampSets.RemoveAt(i);
                else if (lampSets[i].Camera == camera) set = lampSets[i];
            }
            float now = Time.realtimeSinceStartup;
            if (set == null) { set = new LampSet { Camera = camera }; lampSets.Add(set); }
            bool fresh = set.Scene != HighLogic.LoadedScene || now - set.Last > 1f;
            if (fresh) { set.Held.Clear(); set.Scene = HighLogic.LoadedScene; }
            // Part lights mirrored inside the IVA: they are only active while the IVA camera
            // renders, but the GI needs them even when it is dispatched at another time.
            List<Light> extra = Shared.ExtraLights != null && IsInterior(camera) ? Shared.ExtraLights(camera) : null;
            if (fresh || now >= set.NextPick) { set.NextPick = now + 0.1f; PickLamps(set, camera, extra, fresh); }

            float step = fresh ? 1f : Mathf.Clamp01((now - set.Last) / LampFade);
            set.Last = now;
            int count = 0;
            for (int i = set.Held.Count - 1; i >= 0; i--)
            {
                Lamp lamp = set.Held[i]; Light light = lamp.Light;
                bool alive = light != null && (light.isActiveAndEnabled || (extra != null && light.enabled && extra.Contains(light)));
                lamp.Weight = Mathf.MoveTowards(lamp.Weight, lamp.Wanted ? 1f : 0f, step);
                if (!alive || (!lamp.Wanted && lamp.Weight <= 0f)) { set.Held.RemoveAt(i); continue; }
                if (count >= MaxLocal) continue;
                Vector3 delta = light.transform.position - camera.transform.position, d = light.transform.forward; Color c = light.color;
                positions[count] = new Vector4(delta.x, delta.y, delta.z, light.range);
                colors[count] = new Vector4(c.r, c.g, c.b, light.intensity * lamp.Weight);
                directions[count] = new Vector4(d.x, d.y, d.z, 0f);
                float radius = Mathf.Clamp(light.range * .001f, .01f, .15f);
                spots[count] = light.type == LightType.Spot ? new Vector4(Mathf.Cos(light.spotAngle * Mathf.Deg2Rad * .5f), Mathf.Cos(light.innerSpotAngle * Mathf.Deg2Rad * .5f), radius, 0f) : new Vector4(-1f, -1f, radius, 0f);
                count++;
            }
            return count;
        }

        static void PickLamps(LampSet set, Camera camera, List<Light> extra, bool fresh)
        {
            candidates.Clear();
            foreach (Lamp l in set.Held) l.Wanted = false;
            foreach (Light light in Lights())
                if (light != null && light.isActiveAndEnabled && (extra == null || !extra.Contains(light))) Consider(set, light, camera);
            if (extra != null) foreach (Light light in extra) if (light != null && light.enabled) Consider(set, light, camera);
            candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
            bool crowded = candidates.Count > MaxLocal;
            for (int i = 0; i < candidates.Count && i < MaxLocal; i++)
            {
                Lamp l = candidates[i]; l.Wanted = true;
                
                if (l.Weight <= 0f && !set.Held.Contains(l)) { if (set.Held.Count >= MaxLocal) continue; l.Weight = crowded && !fresh ? 0.01f : 1f; set.Held.Add(l); }
            }
        }

        static void Consider(LampSet set, Light light, Camera camera)
        {
            if ((light.type != LightType.Point && light.type != LightType.Spot) || (light.cullingMask & camera.cullingMask) == 0 || light.range <= 0f) return;
            float strength = light.intensity * light.color.maxColorComponent;
            if (strength < 0.002f) return;
            Lamp held = null;
            for (int i = 0; i < set.Held.Count; i++) if (set.Held[i].Light == light) { held = set.Held[i]; break; }
            float score = strength / (1f + (light.transform.position - camera.transform.position).sqrMagnitude / (light.range * light.range));
            if (held == null) held = new Lamp { Light = light };
            else score *= 1.3f;   // one already in the set has an advantage: two similar lights don't keep swapping
            held.Score = score; candidates.Add(held);
        }

        /// <summary>"Up" at the camera position (radial to the planet in flight and at the KSC).</summary>
        public static Vector3 Up(Vector3 pos)
        {
            if (HighLogic.LoadedScene != GameScenes.EDITOR && FlightGlobals.fetch != null && FlightGlobals.currentMainBody != null)
                return (Vector3)FlightGlobals.getUpAxis(FlightGlobals.currentMainBody, pos);
            return Vector3.up;
        }

        // camera.name creates a new string on every call and these tests run several times per frame and camera.
        // KSP doesn't rename its cameras, so the lowercase name is stored once per camera.
        static readonly System.Collections.Generic.Dictionary<int, string> lowerNames = new System.Collections.Generic.Dictionary<int, string>();
        static string LowerName(Camera camera)
        {
            int id = camera.GetInstanceID();
            string name;
            if (!lowerNames.TryGetValue(id, out name))
            {
                if (lowerNames.Count > 512) lowerNames.Clear();
                name = camera.name.ToLowerInvariant();
                lowerNames[id] = name;
            }
            return name;
        }

        public static bool IsInterior(Camera camera)
        {
            if (camera == null) return false;
            string name = LowerName(camera);
            return name.Contains("internal") || name.Contains("iva");
        }
        public static bool IsScaled(Camera camera)
        {
            return camera != null && (LowerName(camera).Contains("scaled") || HighLogic.LoadedScene == GameScenes.TRACKSTATION);
        }
        public static bool IsLocalWorld(Camera camera)
        {
            return !IsInterior(camera) && !IsScaled(camera) &&
                (HighLogic.LoadedScene == GameScenes.FLIGHT || HighLogic.LoadedScene == GameScenes.SPACECENTER || HighLogic.LoadedScene == GameScenes.EDITOR);
        }
        public static bool IsRenderable(Camera camera)
        {
            if (camera == null || !camera.enabled || !camera.gameObject.activeInHierarchy || (camera.targetTexture != null && !GameTarget.Is(camera.targetTexture)) || camera.cullingMask == 0) return false;
            string name = LowerName(camera);
            // FXCamera/FXDepthCamera are KSP's aerodynamic effects cameras: without them in the list
            // they got a full Forward capture and a trace with no useful image.
            if (name.Contains("galaxy") || name.Contains("reflection") || name.Contains("probe") || name.Contains("pt capture") || name.Contains("portrait") || name.Contains("ui") || name.Contains("gui") || name.Contains("fx camera") || name.Contains("fxcamera") || name.Contains("fxdepth")) return false;
            // Screen UI and overlay-only cameras do not contain a 3D scene to trace.
            int geometryLayers = (1 << 0) | (1 << 10) | (1 << 15) | (1 << 16) | (1 << 20) | (1 << 23);
            if ((camera.cullingMask & geometryLayers) == 0) return false;
            
            
            if (IsScaled(camera)) return false;
            if (HighLogic.LoadedSceneIsFlight)
            {
                bool internalView = CameraManager.Instance != null &&
                    (CameraManager.Instance.currentCameraMode == CameraManager.CameraMode.IVA || CameraManager.Instance.currentCameraMode == CameraManager.CameraMode.Internal);
                if (IsInterior(camera)) return internalView;
                if (MapView.MapIsEnabled) return false;
            }
            return true;
        }

        /// <summary>The camera that draws the local world (not scaled space, galaxy, UI or IVA).</summary>
        public static Camera FindWorldCamera()
        {
            if (HighLogic.LoadedScene == GameScenes.EDITOR && EditorLogic.fetch != null && EditorLogic.fetch.editorCamera != null)
                return EditorLogic.fetch.editorCamera;
            if (HighLogic.LoadedScene == GameScenes.FLIGHT)
            {
                FlightCamera fc = FlightCamera.fetch;
                if (fc != null && fc.cameras != null)
                {
                    Camera fallback = null;
                    for (int i = 0; i < fc.cameras.Length; i++)
                    {
                        Camera c = fc.cameras[i];
                        if (c == null || !c.gameObject.activeInHierarchy) continue;
                        if (c.name == "Camera 00") return c;
                        if (fallback == null) fallback = c;
                    }
                    if (fallback != null) return fallback;
                    if (fc.mainCamera != null) return fc.mainCamera;
                }
            }

            Camera best = null;
            Camera[] all = Camera.allCameras;
            for (int i = 0; i < all.Length; i++)
            {
                Camera c = all[i];
                if (c == null || !c.enabled || (c.targetTexture != null && !GameTarget.Is(c.targetTexture))) continue;
                string n = c.name;
                if (n.Contains("ScaledSpace") || n.Contains("Galaxy") || n.Contains("UI") || n.Contains("Internal") || n.Contains("IVA")) continue;
                int mask = c.cullingMask;
                bool world = (mask & (1 << LayerLocalScenery)) != 0 || (mask & (1 << LayerDefault)) != 0;
                if (!world) continue;
                if (n == "Camera 00") return c;
                if (best == null || c.depth > best.depth) best = c;
            }
            return best;
        }
    }
}
