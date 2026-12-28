using KSPRayTracer.Core;
using UnityEngine;

namespace KSPRayTracer
{
    /// <summary>
    /// Entry point. Runs in every 3D scene: flight, Space Center and VAB/SPH.
    /// Loads settings and shaders, finds the world cameras and attaches a RayTracerCamera to them.
    /// </summary>
    [KSPAddon(KSPAddon.Startup.AllGameScenes, false)]
    public class RayTracerAddon : MonoBehaviour
    {
        RayTracerCamera primary;
        readonly System.Collections.Generic.Dictionary<Camera, RayTracerCamera> renderers = new System.Collections.Generic.Dictionary<Camera, RayTracerCamera>();
        readonly System.Collections.Generic.List<Camera> staleCameras = new System.Collections.Generic.List<Camera>();
        bool shadersOk, listening;
        readonly CinematicBridge cinematic = new CinematicBridge();
        string cameraSignature;
        Camera[] cameraBuffer = new Camera[16];
        int cameraHash;

        float nextCameraCheck;
        float nextCommandCheck;
        System.DateTime lastCommandTime;

        void Start()
        {
            if (!SceneLights.IsSupportedScene(HighLogic.LoadedScene))
            {
                Destroy(this);   // main menu, tracking station, etc.
                return;
            }
            if (Conflicts.Blocked())
            {
                Destroy(this);   // KSPPathTracer is also installed
                return;
            }
            Settings.Load();

            RayTracerModule.Instance.Owner = this; RayTracerModule.Instance.Status = StatusText;
            Shared.ShipMaterials = Settings.Enabled;
            RayTracerModule.Instance.SettingsChanged += OnPanelChanged;
            
            Shared.TracerDraws = Draws;
            Shared.ExtraLights = InteriorLights;

            HardwareRT.Check();   // leaves the graphics API and the ray tracing support in KSP.log
            shadersOk = ShaderLoader.Load();
            if (!shadersOk)
            {
                Log.Error("Without shaders there is nothing to do; the mod stays inactive in this scene.");
                return;
            }

            GameEvents.onVesselWasModified.Add(OnVesselModified);
            GameEvents.onVesselPartCountChanged.Add(OnVesselModified);
            GameEvents.onVesselLoaded.Add(OnVesselModified);
            GameEvents.onVesselGoOffRails.Add(OnVesselModified);
            GameEvents.onPartDie.Add(OnPartChanged);
            GameEvents.onVariantApplied.Add(OnVariantApplied);
            listening = true;
            GameEvents.onFairingsDeployed.Add(OnPartChanged);

            CheckCamera();
            Log.Info(BuildInfo.Label + " initial state: " + (Settings.Enabled ? "ACTIVE" : "OFF, no tracing or dispatches"));
        }

        void Attach(Camera cam)
        {
            if (!Settings.Enabled) return;
            RayTracerCamera renderer;
            if (renderers.TryGetValue(cam, out renderer) && renderer != null) return;
            renderer = cam.gameObject.GetComponent<RayTracerCamera>();
            if (renderer == null) renderer = cam.gameObject.AddComponent<RayTracerCamera>();
            renderer.Init(); renderers[cam] = renderer;
            if (primary == null) primary = renderer;
        }

        /// <summary>At the KSC and in the hangars the camera can change (camera modes): it is hooked again.</summary>
        void CheckCamera()
        {
            if (!Settings.Enabled)
            {
                foreach (RayTracerCamera renderer in renderers.Values) if (renderer != null) Destroy(renderer);
                renderers.Clear(); primary = null;
                return;
            }
            if (!shadersOk || Time.realtimeSinceStartup < nextCameraCheck) return;
            nextCameraCheck = Time.realtimeSinceStartup + .5f;
            staleCameras.Clear();
            foreach (var pair in renderers)
            {
                if (!SceneLights.IsRenderable(pair.Key) || pair.Value == null) staleCameras.Add(pair.Key);
            }
            foreach (Camera camera in staleCameras) { RayTracerCamera renderer = renderers[camera]; if (renderer != null) Destroy(renderer); renderers.Remove(camera); }
            if (cameraBuffer.Length < Camera.allCamerasCount) cameraBuffer = new Camera[Camera.allCamerasCount * 2];
            int cameraCount = Camera.GetAllCameras(cameraBuffer);
            for (int i = 0; i < cameraCount; i++) if (SceneLights.IsRenderable(cameraBuffer[i])) Attach(cameraBuffer[i]);
            // The descriptions (strings) are only built if something in the camera list changed
            int hash = 17;
            for (int i = 0; i < cameraCount; i++)
            {
                Camera camera = cameraBuffer[i];
                hash = hash * 31 + camera.GetInstanceID();
                hash = hash * 31 + (int)camera.actualRenderingPath;
                hash = hash * 31 + camera.cullingMask;
                hash = hash * 31 + (renderers.ContainsKey(camera) ? 1 : 0);
            }
            if (hash != cameraHash)
            {
                cameraHash = hash;
                var descriptions = new System.Collections.Generic.List<string>();
                for (int i = 0; i < cameraCount; i++) { Camera camera = cameraBuffer[i]; descriptions.Add(camera.name + " | " + camera.actualRenderingPath + " | mask=" + camera.cullingMask + " | RT=" + renderers.ContainsKey(camera)); }
                string signature = string.Join("\n", descriptions.ToArray());
                if (cameraSignature != signature)
                {
                    cameraSignature = signature; Log.Info(BuildInfo.Label + " cameras: " + signature.Replace("\n", "; "));
                    try { string directory = System.IO.Path.Combine(KSPUtil.ApplicationRootPath, "GameData/KSPRayTracer/PluginData"); System.IO.Directory.CreateDirectory(directory); System.IO.File.WriteAllText(System.IO.Path.Combine(directory, "Cameras.txt"), HighLogic.LoadedScene + "\n" + signature); } catch { }
                }
            }
            for (int i = 0; i < cameraCount; i++) cameraBuffer[i] = null;   // don't hold on to destroyed cameras
            primary = null;
            Camera main = Camera.main;
            if (main != null) renderers.TryGetValue(main, out primary);
            if (primary == null) foreach (RayTracerCamera renderer in renderers.Values) if (renderer != null) { primary = renderer; break; }
        }

        void Update()
        {
            Shared.ShipMaterials = Settings.Enabled;
            cinematic.Update();
            PollCommand();
            CheckCamera();
            EveClouds.Tick();
            bool alt = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            if (!alt) return;

            if (Input.GetKeyDown(Settings.ToggleKey))
            {
                Settings.Enabled = !Settings.Enabled;
                ScreenMessages.PostScreenMessage("Ray Tracing: " + (Settings.Enabled ? "ON" : "off"), 2f, ScreenMessageStyle.UPPER_CENTER);
            }
            if (Input.GetKeyDown(Settings.DebugKey))
            {
                Settings.Enabled = true;
                Settings.GIDebug = (Settings.GIDebug + 1) % Settings.DebugCount;
                string[] names = { "normal", "GI", "albedo", "shadows", "reflections", "cost", "A/B split", "coverage" };
                ScreenMessages.PostScreenMessage("KSPRayTracer view: " + names[Settings.GIDebug], 2f, ScreenMessageStyle.UPPER_CENTER);
                OnPanelChanged();
            }
        }

        void OnGUI()
        {
            if (Settings.Compare && Settings.Enabled && shadersOk) CompareLabels();
            if (Settings.Enabled && Settings.GIDebug > 0)
                GUI.Label(new Rect(20, 70, Mathf.Min(Screen.width - 40, 1100), 65), BuildInfo.Label + " DEBUG " + Settings.GIDebug + " · " + StatusText());
        }

        GUIStyle compareStyle;
        
        void CompareLabels()
        {
            if (compareStyle == null) compareStyle = new GUIStyle(GUI.skin.box) { fontSize = 15, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = Color.white } };
            float x = Screen.width * Settings.CompareAt, y = Screen.height * 0.12f;
            GUI.Label(new Rect(x - 172f, y, 164f, 28f), "Rasterized", compareStyle);
            GUI.Label(new Rect(x + 8f, y, 164f, 28f), RayTracerModule.ModeName, compareStyle);
        }

        // Local development control, independent of the toolbar and the keyboard (in case an overlay swallows the keys).
        // Only this fixed file in PluginData is read; nothing is executed and no paths are accepted.
        void PollCommand()
        {
            if (Time.realtimeSinceStartup < nextCommandCheck) return;
            nextCommandCheck = Time.realtimeSinceStartup + 1f;
            string path = System.IO.Path.Combine(KSPUtil.ApplicationRootPath, "GameData/KSPRayTracer/PluginData/RuntimeCommand.cfg");
            if (!System.IO.File.Exists(path)) return;
            System.DateTime stamp = System.IO.File.GetLastWriteTimeUtc(path);
            if (stamp == lastCommandTime) return;
            lastCommandTime = stamp;
            try
            {
                ConfigNode root = ConfigNode.Load(path);
                ConfigNode command = root != null ? root.GetNode("KSPRT_COMMAND") : null;
                if (command == null) throw new System.Exception("KSPRT_COMMAND node missing");
                bool enabled;
                if (bool.TryParse(command.GetValue("Enabled"), out enabled)) Settings.Enabled = enabled;
                int debug;
                if (int.TryParse(command.GetValue("GIDebug"), out debug)) Settings.GIDebug = Mathf.Clamp(debug, 0, Settings.DebugCount - 1);
                int quality;
                if (int.TryParse(command.GetValue("GIQuality"), out quality)) Settings.GIQuality = Mathf.Clamp(quality, 0, 2);
                bool hardware;
                if (bool.TryParse(command.GetValue("HardwareRT"), out hardware)) Settings.HardwareRT = hardware;
                OnPanelChanged();
                string result = BuildInfo.Label + " COMMAND " + command.GetValue("Id") + ": Enabled=" + Settings.Enabled + " GIDebug=" + Settings.GIDebug + " quality=" + Settings.GIQuality + " HardwareRT=" + Settings.HardwareRT + " status=" + StatusText();
                Log.Info(result);
                System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path), "RuntimeStatus.txt"), result);
                if (System.IO.File.GetLastWriteTimeUtc(path) == stamp)
                {
                    System.IO.File.Copy(path, path + ".last", true);
                    System.IO.File.Delete(path);
                }
            }
            catch (System.Exception e) { Log.Error(BuildInfo.Label + " invalid command: " + e.Message); }
        }

        void OnPanelChanged()
        {
            foreach (RayTracerCamera renderer in renderers.Values) if (renderer != null) renderer.InvalidateHistory();
            nextCameraCheck = 0f;
            CheckCamera();
        }

        string StatusText()
        {
            if (!Settings.Enabled) return BuildInfo.Label + " OFF: no rays traced and no G-buffer capture.";
            if (!shadersOk) return "Error: the shaders were not loaded (see KSP.log).";
            if (!GIPass.Available) return "ERROR: the DLL and the raytracer.ksp bundle don't match. Nothing is traced.";
            if (primary == null || !primary.Ready) return "Waiting for the camera...";
            string s = primary.Status();
            return s != null ? "Active 3D cameras: " + renderers.Count + "\n" + s : null;
        }

        void OnVesselModified(Vessel v)
        {
            foreach (RayTracerCamera renderer in renderers.Values) if (renderer != null) renderer.MarkDirty(v);
        }
        void OnPartChanged(Part p) { if (p != null) OnVesselModified(p.vessel); }
        void OnVariantApplied(Part p, PartVariant variant) { OnPartChanged(p); }

        /// <summary>The tracer captures this camera this frame (the PBR module asks so it doesn't draw its materials twice).</summary>
        bool Draws(Camera camera)
        {
            RayTracerCamera renderer;
            return renderers.TryGetValue(camera, out renderer) && renderer != null && renderer.isActiveAndEnabled && renderer.Capturing;
        }

        static System.Collections.Generic.List<Light> InteriorLights(Camera camera)
        {
            return IVALighting.Instance != null && IVALighting.Instance.IsActive ? IVALighting.ExtraLights : null;
        }

        void OnDestroy()
        {
            RayTracerModule.Instance.SettingsChanged -= OnPanelChanged;
            if (RayTracerModule.Instance.Owner == this)
            {
                RayTracerModule.Instance.Owner = null; RayTracerModule.Instance.Status = null;
                Shared.TracerDraws = null; Shared.ExtraLights = null;
            }
            if (!listening) return;
            GameEvents.onVesselWasModified.Remove(OnVesselModified);
            GameEvents.onVesselPartCountChanged.Remove(OnVesselModified);
            GameEvents.onVesselLoaded.Remove(OnVesselModified);
            GameEvents.onVesselGoOffRails.Remove(OnVesselModified);
            GameEvents.onPartDie.Remove(OnPartChanged);
            GameEvents.onVariantApplied.Remove(OnVariantApplied);
            GameEvents.onFairingsDeployed.Remove(OnPartChanged);

            foreach (RayTracerCamera renderer in renderers.Values) if (renderer != null) Destroy(renderer);
            renderers.Clear(); primary = null;
        }
    }
}
