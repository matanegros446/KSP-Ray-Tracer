using KSPRayTracer.Core;
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRayTracer
{
    /// <summary>
    /// Interior lighting (IVA). It used to be the separate mod IVADynamicLighting 0.2.0.
    ///
    /// Goal: remove KSP's artificial light inside the cabin (flat ambient, light probe fill
    /// and exterior reflections that go through the walls) and leave only real light:
    ///   - the Sun coming in through the windows, with shadows from the walls,
    ///   - the interior lamps, with shadows,
    ///   - the vessel's exterior lights mirrored inside (floodlights, cabin lights),
    ///   - and, with the tracer active, traced bounced light instead of the fake ambient.
    ///
    /// Changes compared to IVADynamicLighting 0.2.0:
    ///   - Per-object settings (interior renderers, lamps, IVA sun) are applied ONCE when
    ///     entering IVA or refreshing, and restored on exit. They used to be saved and restored
    ///     for every interior renderer EVERY frame. Only the IVA camera draws those renderers
    ///     (layers 16 and 20), so it isn't needed.
    ///   - The IVA sun brightness is set through IVASun.intensityScalar (the stock component
    ///     reapplies it by itself in its LateUpdate), so the tracer sees the same sun as the raster.
    ///   - The mirrored part lights are published in ExtraLights so the path tracer's GI
    ///     traces them even though they are only active while the IVA camera renders.
    ///   - The list of part lights is rebuilt only when the vessel changes, not every 5 s.
    ///   - No button or window of its own: everything is in the KSPRayTracer panel.
    /// </summary>
    [KSPAddon(KSPAddon.Startup.Flight, false)]
    public sealed class IVALighting : MonoBehaviour
    {
        internal const int IVAMask = (1 << 16) | (1 << 20);
        static readonly int DeferredAmbient = Shader.PropertyToID("deferredAmbientBrightness");
        static readonly int LegacyAmbient = Shader.PropertyToID("legacyAmbientColor");
        static readonly int UseReflectionProbe = Shader.PropertyToID("useReflectionProbeOnCurrentCamera");
        static readonly int DisableProbeReflections = Shader.PropertyToID("disableProbeReflectionsOnCurrentCamera");

        public static IVALighting Instance;

        /// <summary>Part lights mirrored inside the IVA, for the GI (they may be inactive outside the render).</summary>
        public static readonly List<Light> ExtraLights = new List<Light>(16);

        bool deferred;
        bool standaloneConflict;
        bool active;
        bool partLightsDirty = true;
        bool dirty = true;
        float nextRefresh;
        int cacheRevision;
        string lastError;

        Camera ivaCamera;
        InternalCamera cameraController;
        Vessel vessel;
        InternalModel currentInterior;

        IVASun stockSun;
        Light ivaSun;
        Light fallbackSun;
        GameObject proxyRoot;

        // Persistent state applied during the IVA session (restored on exit)
        readonly List<RendererState> rendererStates = new List<RendererState>(256);
        readonly List<LightState> lightStates = new List<LightState>(32);
        bool sunApplied;
        LightState sunState;
        float sunScalarOriginal;

        // Part lights (candidates for mirroring) and their copies
        readonly List<Light> partLights = new List<Light>(32);
        readonly List<LightProxy> lightProxies = new List<LightProxy>();
        readonly Dictionary<Light, LightProxy> lightLookup = new Dictionary<Light, LightProxy>();

        readonly List<Renderer> rendererScratch = new List<Renderer>(128);
        readonly List<Light> lightScratch = new List<Light>(32);

        // Global state (RenderSettings, QualitySettings, Deferred globals) only during the IVA camera
        GlobalState globals;
        bool globalsApplied;
        readonly Stack<Camera> nested = new Stack<Camera>(4);

        public bool IsActive { get { return active; } }
        public bool HasStandaloneConflict { get { return standaloneConflict; } }
        public int RendererCount { get { return rendererStates.Count; } }
        public int InteriorLightCount { get { return lightStates.Count; } }
        public int ProxyCount { get { return lightProxies.Count; } }
        public string LastError { get { return lastError; } }
        public bool Deferred { get { return deferred; } }

        void Start()
        {
            if (Conflicts.Loaded) { enabled = false; Destroy(this); return; }   // KSPPathTracer already brings its own IVA lighting
            Instance = this;
            foreach (AssemblyLoader.LoadedAssembly a in AssemblyLoader.loadedAssemblies)
            {
                string name = a.assembly.GetName().Name;
                if (name == "Deferred") deferred = true;
                if (name == "IVADynamicLighting") standaloneConflict = true;
            }
            if (standaloneConflict)
                Log.Warn("IVADynamicLighting (separate mod) is also installed. The built-in IVA lighting stays OFF so it isn't applied twice. Delete GameData\\IVADynamicLighting to use the built-in one.");

            Camera.onPreCull += BeforeCamera;
            Camera.onPostRender += AfterCamera;
            GameEvents.onVesselWasModified.Add(VesselModified);
            GameEvents.onVesselChange.Add(VesselModified);
            Log.Info("Built-in IVA lighting ready. Deferred=" + deferred);
        }

        void OnDestroy()
        {
            Camera.onPreCull -= BeforeCamera;
            Camera.onPostRender -= AfterCamera;
            GameEvents.onVesselWasModified.Remove(VesselModified);
            GameEvents.onVesselChange.Remove(VesselModified);
            RestoreGlobals();
            EndSession(null);
            if (proxyRoot != null) Destroy(proxyRoot);
            proxyRoot = null;
            ExtraLights.Clear();
            if (Instance == this) Instance = null;
        }

        void VesselModified(Vessel changed)
        {
            dirty = true;
            partLightsDirty = true;
        }

        /// <summary>Forces the interior and the lights to be read again (panel button).</summary>
        public void RequestRefresh()
        {
            dirty = true;
            partLightsDirty = true;
        }

        static bool IsIVA()
        {
            if (!HighLogic.LoadedSceneIsFlight || MapView.MapIsEnabled ||
                FlightGlobals.ActiveVessel == null || InternalSpace.Instance == null ||
                InternalCamera.Instance == null || CameraManager.Instance == null) return false;
            CameraManager.CameraMode mode = CameraManager.Instance.currentCameraMode;
            return (mode == CameraManager.CameraMode.IVA || mode == CameraManager.CameraMode.Internal)
                && InternalCamera.Instance.isActive;
        }

        void Update()
        {
            // No global state from a render may survive into the next frame.
            RestoreGlobals();

            bool want = Settings.Enabled && Settings.IVAEnabled && !standaloneConflict && IsIVA();
            if (!want)
            {
                if (active) EndSession("Outside IVA or disabled: original lighting restored.");
                return;
            }

            if (cameraController != InternalCamera.Instance || ivaCamera == null)
            {
                cameraController = InternalCamera.Instance;
                ivaCamera = cameraController != null ? cameraController.GetComponent<Camera>() : null;
            }
            if (ivaCamera == null) return;

            try
            {
                InternalModel interior = ivaCamera.GetComponentInParent<InternalModel>();
                if (!active || vessel != FlightGlobals.ActiveVessel || interior != currentInterior ||
                    dirty || Time.unscaledTime >= nextRefresh)
                    Refresh(interior);
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        void LateUpdate()
        {
            if (!active) return;
            try
            {
                SyncSun();
                SyncProxies();
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        void Fail(Exception ex)
        {
            lastError = ex.Message;
            Log.Error("IVA lighting disabled by an error; the original lighting was restored. " + ex);
            Settings.IVAEnabled = false;
            RestoreGlobals();
            EndSession(null);
        }

        // ───────────────────────── IVA session ─────────────────────────

        void Refresh(InternalModel interior)
        {
            bool announce = !active || dirty || vessel != FlightGlobals.ActiveVessel || currentInterior != interior;

            RestoreObjectStates();
            if (vessel != FlightGlobals.ActiveVessel) { DestroyProxies(); partLightsDirty = true; stockSun = null; }
            vessel = FlightGlobals.ActiveVessel;
            currentInterior = interior;
            cacheRevision++;

            if (proxyRoot == null)
            {
                proxyRoot = new GameObject("KSPRayTracer_IVALights");
                proxyRoot.SetActive(false);
            }

            // IVA sun (stock IVASun component)
            if (stockSun == null) stockSun = FindObjectOfType<IVASun>();
            if (stockSun != null && fallbackSun != null)
            {
                Destroy(fallbackSun.gameObject);
                fallbackSun = null;
            }
            ivaSun = stockSun != null ? stockSun.GetComponent<Light>() : null;
            if (ivaSun == null)
            {
                if (fallbackSun == null)
                {
                    GameObject go = new GameObject("IVA sun fallback");
                    go.transform.SetParent(proxyRoot.transform, false);
                    fallbackSun = go.AddComponent<Light>();
                    fallbackSun.type = LightType.Directional;
                    fallbackSun.enabled = false;
                }
                ivaSun = fallbackSun;
            }

            // Interior renderers and lamps: adjusted once per session/refresh
            foreach (Part part in vessel.parts)
            {
                InternalModel model = part.internalModel;
                if (model == null) continue;

                model.GetComponentsInChildren<Renderer>(true, rendererScratch);
                foreach (Renderer r in rendererScratch)
                {
                    if (!(r is MeshRenderer || r is SkinnedMeshRenderer) || !IsInternal(r.gameObject.layer)) continue;
                    rendererStates.Add(new RendererState(r));
                    r.receiveShadows = true;
                    if (HasOpaqueMaterial(r) && r.shadowCastingMode != ShadowCastingMode.ShadowsOnly)
                        r.shadowCastingMode = Settings.IVATwoSided ? ShadowCastingMode.TwoSided : ShadowCastingMode.On;
                    // No baked light probe fill, which hides the direct shadows.
                    r.lightProbeUsage = LightProbeUsage.Off;
                    if (!Settings.IVAExteriorReflections) r.reflectionProbeUsage = ReflectionProbeUsage.Off;
                }

                model.GetComponentsInChildren<Light>(true, lightScratch);
                foreach (Light l in lightScratch)
                {
                    if (l == ivaSun) continue;
                    lightStates.Add(new LightState(l));
                    l.cullingMask = IVAMask;
                    l.renderMode = LightRenderMode.ForcePixel;
                    if (Settings.IVAInteriorShadows) ConfigureShadows(l);
                }
            }
            rendererScratch.Clear();
            lightScratch.Clear();

            // Sun: persistent mask and shadows; brightness through intensityScalar
            sunState = new LightState(ivaSun);
            sunScalarOriginal = stockSun != null ? stockSun.intensityScalar : 1f;
            sunApplied = true;
            ivaSun.cullingMask = IVAMask;
            ConfigureShadows(ivaSun);
            SyncSun();

            // Part lights: the list is rebuilt only when the vessel changes
            if (partLightsDirty) RebuildPartLights();
            ReconcileProxies();

            active = true;
            dirty = false;
            nextRefresh = Time.unscaledTime + 5f;

            if (announce)
                Log.Info("IVA ready: " + rendererStates.Count + " interior renderers, " + lightStates.Count +
                    " lamps, " + lightProxies.Count + " mirrored part lights. Render=" +
                    ivaCamera.actualRenderingPath + ", tracer GI=" + RayTracerFillsIVA());
        }

        void EndSession(string message)
        {
            RestoreObjectStates();
            if (proxyRoot != null) proxyRoot.SetActive(false);
            ExtraLights.Clear();
            bool wasActive = active;
            active = false;
            currentInterior = null;
            if (wasActive && message != null) Log.Info(message);
        }

        void RestoreObjectStates()
        {
            for (int i = 0; i < rendererStates.Count; i++) rendererStates[i].Restore();
            rendererStates.Clear();
            for (int i = 0; i < lightStates.Count; i++) lightStates[i].Restore();
            lightStates.Clear();
            if (sunApplied)
            {
                sunState.Restore();
                if (stockSun != null) stockSun.intensityScalar = sunScalarOriginal;
                sunApplied = false;
            }
        }

        void SyncSun()
        {
            if (ivaSun == null) return;
            Light external = SourceSun();
            if (stockSun != null)
            {
                // IVASun.LateUpdate does: intensity = localLight.intensity * intensityScalar
                stockSun.intensityScalar = sunScalarOriginal * Settings.IVASunIntensity;
            }
            else if (external != null)
            {
                ivaSun.enabled = external.enabled && external.gameObject.activeInHierarchy;
                ivaSun.transform.rotation = InternalSpace.WorldToInternal(external.transform.rotation);
                ivaSun.intensity = external.intensity * Settings.IVASunIntensity;
            }
            if (external != null) ivaSun.color = external.color;
        }

        Light SourceSun()
        {
            // Same as IVASun, even if another mod redirects sunT.
            if (stockSun != null && stockSun.sunT != null)
            {
                Light source = stockSun.sunT.GetComponent<Light>();
                if (source != null) return source;
            }
            return Sun.Instance != null ? Sun.Instance.sunLight : null;
        }

        // ─────────────────── Mirrored part lights ───────────────────

        void RebuildPartLights()
        {
            partLights.Clear();
            partLightsDirty = false;
            if (vessel == null) return;
            foreach (Part part in vessel.parts)
            {
                InternalModel model = part.internalModel;
                part.GetComponentsInChildren<Light>(true, lightScratch);
                foreach (Light light in lightScratch)
                {
                    if ((light.type != LightType.Point && light.type != LightType.Spot) ||
                        IsInternal(light.gameObject.layer) ||
                        (model != null && light.transform.IsChildOf(model.transform)) ||
                        (light.cullingMask & ~IVAMask) == 0) continue;
                    partLights.Add(light);
                }
            }
            lightScratch.Clear();
        }

        void ReconcileProxies()
        {
            int admitted = 0;
            if (Settings.IVAMirrorPartLights)
            {
                foreach (Light light in partLights)
                {
                    if (light == null) continue;
                    if (admitted >= Settings.IVAMaxPartLights) break;
                    admitted++;
                    LightProxy proxy;
                    if (!lightLookup.TryGetValue(light, out proxy))
                    {
                        GameObject go = new GameObject("IVA light: " + light.name);
                        go.transform.SetParent(proxyRoot.transform, false);
                        Light copy = go.AddComponent<Light>();
                        copy.enabled = false;
                        proxy = new LightProxy(light, copy);
                        lightProxies.Add(proxy);
                        lightLookup.Add(light, proxy);
                    }
                    proxy.Revision = cacheRevision;
                    proxy.Copy.cullingMask = IVAMask;
                    ConfigureShadows(proxy.Copy);
                }
            }
            for (int i = lightProxies.Count - 1; i >= 0; i--)
            {
                LightProxy proxy = lightProxies[i];
                if (proxy.Revision == cacheRevision && proxy.Source != null) continue;
                if (proxy.Copy != null) Destroy(proxy.Copy.gameObject);
                if (proxy.Source != null) lightLookup.Remove(proxy.Source);
                lightProxies.RemoveAt(i);
            }
            ExtraLights.Clear();
            for (int i = 0; i < lightProxies.Count; i++) ExtraLights.Add(lightProxies[i].Copy);
        }

        void DestroyProxies()
        {
            for (int i = 0; i < lightProxies.Count; i++)
                if (lightProxies[i].Copy != null) Destroy(lightProxies[i].Copy.gameObject);
            lightProxies.Clear();
            lightLookup.Clear();
            partLights.Clear();
            ExtraLights.Clear();
        }

        void SyncProxies()
        {
            if (lightProxies.Count == 0 || vessel == null || InternalSpace.Instance == null) return;
            // World → IVA transform computed only once.
            Quaternion inverseRotation = Quaternion.Inverse(vessel.transform.rotation);
            Vector3 worldOrigin = vessel.transform.position;
            Vector3 internalOrigin = InternalSpace.Instance.transform.position;
            for (int i = 0; i < lightProxies.Count; i++)
            {
                LightProxy proxy = lightProxies[i];
                Light src = proxy.Source;
                Light dst = proxy.Copy;
                if (dst == null) continue;
                dst.enabled = src != null && src.enabled && src.gameObject.activeInHierarchy;
                if (!dst.enabled) continue;
                proxy.CopyTransform.SetPositionAndRotation(
                    inverseRotation * (proxy.SourceTransform.position - worldOrigin) + internalOrigin,
                    inverseRotation * proxy.SourceTransform.rotation);
                dst.type = src.type;
                dst.color = src.color;
                dst.intensity = src.intensity;
                dst.range = src.range;
                dst.spotAngle = src.spotAngle;
                dst.cookie = src.cookie;
                dst.cookieSize = src.cookieSize;
            }
        }

        // ──────────────── Global state only during the IVA camera ────────────────

        /// <summary>With the tracer active, traced bounced light replaces the IVA ambient.</summary>
        static bool RayTracerFillsIVA()
        {
            return Settings.Enabled && Settings.IVAUseTracedFill;
        }

        void BeforeCamera(Camera camera)
        {
            if (globalsApplied)
            {
                if (camera == ivaCamera) return;
                // Another camera (reflection probe, etc.) renders inside the IVA render:
                // it gets the original state back and it is reapplied when it finishes.
                nested.Push(camera);
                globals.Restore(deferred);
                if (proxyRoot != null) proxyRoot.SetActive(false);
                globalsApplied = false;
                return;
            }
            if (!active || camera == null || camera != ivaCamera) return;
            globals.Capture(deferred);
            ApplyGlobals();
            if (proxyRoot != null) proxyRoot.SetActive(true);
            globalsApplied = true;
        }

        void AfterCamera(Camera camera)
        {
            if (globalsApplied && camera == ivaCamera)
            {
                RestoreGlobals();
                return;
            }
            if (nested.Count > 0 && nested.Peek() == camera)
            {
                nested.Pop();
                if (nested.Count == 0 && active)
                {
                    ApplyGlobals();
                    if (proxyRoot != null) proxyRoot.SetActive(true);
                    globalsApplied = true;
                }
            }
        }

        void RestoreGlobals()
        {
            nested.Clear();
            if (!globalsApplied) return;
            globals.Restore(deferred);
            if (proxyRoot != null) proxyRoot.SetActive(false);
            globalsApplied = false;
        }

        void ApplyGlobals()
        {
            // A single shadow map the size of the cabin, without the exterior's kilometer-long cascades.
            if (QualitySettings.shadows != ShadowQuality.All) QualitySettings.shadows = ShadowQuality.All;
            if (QualitySettings.shadowDistance != Settings.IVAShadowDistance) QualitySettings.shadowDistance = Settings.IVAShadowDistance;
            if (QualitySettings.shadowCascades != 0) QualitySettings.shadowCascades = 0;
            if (QualitySettings.shadowResolution != UnityEngine.ShadowResolution.VeryHigh) QualitySettings.shadowResolution = UnityEngine.ShadowResolution.VeryHigh;
            if (QualitySettings.pixelLightCount < 8) QualitySettings.pixelLightCount = 8;

            float factor = RayTracerFillsIVA() ? 0f : Settings.IVAAmbient;
            float floor = RayTracerFillsIVA() ? 0f : Settings.IVAAmbientFloor;
            Color ambient = globals.AmbientLight * factor;
            ambient.r = Mathf.Max(ambient.r, floor);
            ambient.g = Mathf.Max(ambient.g, floor);
            ambient.b = Mathf.Max(ambient.b, floor);
            ambient.a = 1f;
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = ambient;
            RenderSettings.ambientIntensity = 1f;
            SphericalHarmonicsL2 probe = new SphericalHarmonicsL2();
            probe.AddAmbientLight(ambient);
            RenderSettings.ambientProbe = probe;
            Shader.SetGlobalColor(LegacyAmbient, ambient);
            if (deferred) Shader.SetGlobalFloat(DeferredAmbient, globals.DeferredBrightness * factor);
            if (!Settings.IVAExteriorReflections)
            {
                RenderSettings.reflectionIntensity = 0f;
                if (deferred)
                {
                    Shader.SetGlobalInt(UseReflectionProbe, 0);
                    Shader.SetGlobalInt(DisableProbeReflections, 1);
                }
            }
        }

        // ───────────────────────────── Utilities ─────────────────────────────

        static void ConfigureShadows(Light light)
        {
            light.renderMode = LightRenderMode.ForcePixel;
            light.shadows = LightShadows.Soft;
            light.shadowStrength = 1f;
            light.shadowBias = Settings.IVAShadowBias;
            light.shadowNormalBias = Settings.IVANormalBias;
            light.shadowNearPlane = 0.01f;
            light.shadowCustomResolution = Settings.IVAShadowResolution;
        }

        internal static bool IsInternal(int layer) { return (IVAMask & (1 << layer)) != 0; }

        static bool Opaque(Material m)
        {
            if (m == null || m.shader == null) return false;
            string shader = m.shader.name.ToLowerInvariant();
            // renderQueue also detects the Deferred/Shabby replacements.
            return m.renderQueue <= 2500 && !shader.Contains("transparent") && !shader.Contains("alpha/")
                && !shader.Contains("unlit") && !shader.Contains("textmesh") && !shader.Contains("sprite")
                && !shader.Contains("depthmask") && !shader.Contains("dummy") && !shader.StartsWith("hidden/");
        }

        static bool HasOpaqueMaterial(Renderer r)
        {
            Material[] materials = r.sharedMaterials;
            for (int i = 0; i < materials.Length; i++) if (Opaque(materials[i])) return true;
            return false;
        }

        /// <summary>Writes to KSP.log what is being used inside the IVA (panel button).</summary>
        public void DumpDiagnostics()
        {
            Log.Info("IVA DIAGNOSTICS: active=" + active + ", IVA=" + IsIVA() + ", Deferred=" + deferred +
                ", conflict with separate mod=" + standaloneConflict + ", GI traces the fill=" + RayTracerFillsIVA() +
                ", ambient=" + Settings.IVAAmbient + ", sun=" + Settings.IVASunIntensity);
            if (ivaCamera != null)
                Log.Info("Camera=" + ivaCamera.name + ", path=" + ivaCamera.actualRenderingPath + ", mask=" +
                    ivaCamera.cullingMask + ", clip=" + ivaCamera.nearClipPlane + "/" + ivaCamera.farClipPlane);
            HashSet<string> shaders = new HashSet<string>();
            for (int i = 0; i < rendererStates.Count; i++)
            {
                Renderer r = rendererStates[i].Renderer;
                if (r == null) continue;
                foreach (Material m in r.sharedMaterials)
                    if (m != null && m.shader != null) shaders.Add(m.shader.name);
            }
            foreach (string s in shaders) Log.Info("Interior shader=" + s);
            for (int i = 0; i < lightStates.Count; i++)
            {
                Light l = lightStates[i].Light;
                if (l != null) Log.Info("Lamp=" + l.name + ", type=" + l.type + ", enabled=" + l.enabled +
                    ", active=" + l.gameObject.activeInHierarchy + ", intensity=" + l.intensity);
            }
            Light src = SourceSun();
            if (src != null) Log.Info("Source sun=" + src.name + ", intensity=" + src.intensity +
                (ivaSun != null ? ", IVA sun=" + ivaSun.intensity : ""));
            Log.Info("Mirrored part lights=" + lightProxies.Count + " of " + partLights.Count + " candidates");
        }

        // ───────────────────────────── Types ─────────────────────────────

        sealed class LightProxy
        {
            public readonly Light Source, Copy;
            public readonly Transform SourceTransform, CopyTransform;
            public int Revision;
            public LightProxy(Light source, Light copy)
            {
                Source = source; Copy = copy;
                SourceTransform = source.transform; CopyTransform = copy.transform;
            }
        }

        struct RendererState
        {
            public readonly Renderer Renderer;
            readonly ShadowCastingMode casting;
            readonly bool receive;
            readonly LightProbeUsage probes;
            readonly ReflectionProbeUsage reflections;
            public RendererState(Renderer r)
            {
                Renderer = r; casting = r.shadowCastingMode; receive = r.receiveShadows; probes = r.lightProbeUsage;
                reflections = r.reflectionProbeUsage;
            }
            public void Restore()
            {
                if (Renderer == null) return;
                Renderer.shadowCastingMode = casting; Renderer.receiveShadows = receive;
                Renderer.lightProbeUsage = probes; Renderer.reflectionProbeUsage = reflections;
            }
        }

        struct LightState
        {
            public readonly Light Light;
            readonly bool enabled;
            readonly LightType type;
            readonly Color color;
            readonly float intensity, strength, bias, normalBias, near;
            readonly int mask, resolution;
            readonly LightShadows shadows;
            readonly LightRenderMode renderMode;
            public LightState(Light l)
            {
                Light = l; enabled = l.enabled; type = l.type; color = l.color; intensity = l.intensity;
                strength = l.shadowStrength; bias = l.shadowBias; normalBias = l.shadowNormalBias;
                near = l.shadowNearPlane; mask = l.cullingMask; resolution = l.shadowCustomResolution;
                shadows = l.shadows; renderMode = l.renderMode;
            }
            public void Restore()
            {
                if (Light == null) return;
                Light.enabled = enabled; Light.type = type; Light.color = color; Light.intensity = intensity;
                Light.shadowStrength = strength; Light.shadowBias = bias; Light.shadowNormalBias = normalBias;
                Light.shadowNearPlane = near; Light.cullingMask = mask; Light.shadowCustomResolution = resolution;
                Light.shadows = shadows; Light.renderMode = renderMode;
            }
        }

        struct GlobalState
        {
            public Color AmbientLight;
            public float DeferredBrightness;
            AmbientMode ambientMode;
            Color sky, equator, ground, legacy;
            SphericalHarmonicsL2 probe;
            float ambientIntensity, distance, reflectionIntensity;
            int useProbe, disableProbe, cascades, pixelLights;
            ShadowQuality shadows;
            UnityEngine.ShadowResolution resolution;

            public void Capture(bool deferred)
            {
                AmbientLight = RenderSettings.ambientLight; ambientMode = RenderSettings.ambientMode;
                sky = RenderSettings.ambientSkyColor; equator = RenderSettings.ambientEquatorColor;
                ground = RenderSettings.ambientGroundColor; ambientIntensity = RenderSettings.ambientIntensity;
                probe = RenderSettings.ambientProbe;
                reflectionIntensity = RenderSettings.reflectionIntensity;
                legacy = Shader.GetGlobalColor(LegacyAmbient);
                DeferredBrightness = deferred ? Shader.GetGlobalFloat(DeferredAmbient) : 0f;
                useProbe = deferred ? Shader.GetGlobalInt(UseReflectionProbe) : 0;
                disableProbe = deferred ? Shader.GetGlobalInt(DisableProbeReflections) : 0;
                distance = QualitySettings.shadowDistance; shadows = QualitySettings.shadows;
                resolution = QualitySettings.shadowResolution; cascades = QualitySettings.shadowCascades;
                pixelLights = QualitySettings.pixelLightCount;
            }

            public void Restore(bool deferred)
            {
                RenderSettings.ambientMode = ambientMode;
                RenderSettings.ambientSkyColor = sky; RenderSettings.ambientEquatorColor = equator;
                RenderSettings.ambientGroundColor = ground; RenderSettings.ambientLight = AmbientLight;
                RenderSettings.ambientIntensity = ambientIntensity; RenderSettings.ambientProbe = probe;
                RenderSettings.reflectionIntensity = reflectionIntensity;
                Shader.SetGlobalColor(LegacyAmbient, legacy);
                if (deferred)
                {
                    Shader.SetGlobalFloat(DeferredAmbient, DeferredBrightness);
                    Shader.SetGlobalInt(UseReflectionProbe, useProbe);
                    Shader.SetGlobalInt(DisableProbeReflections, disableProbe);
                }
                if (QualitySettings.shadowDistance != distance) QualitySettings.shadowDistance = distance;
                if (QualitySettings.shadows != shadows) QualitySettings.shadows = shadows;
                if (QualitySettings.shadowResolution != resolution) QualitySettings.shadowResolution = resolution;
                if (QualitySettings.shadowCascades != cascades) QualitySettings.shadowCascades = cascades;
                if (QualitySettings.pixelLightCount != pixelLights) QualitySettings.pixelLightCount = pixelLights;
            }
        }
    }
}
