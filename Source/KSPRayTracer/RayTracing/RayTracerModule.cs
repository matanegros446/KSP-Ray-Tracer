using System;
using KSPRayTracer.Core;
using UnityEngine;

namespace KSPRayTracer
{
    /// <summary>Registers itself in the main menu as soon as KSP starts.</summary>
    [KSPAddon(KSPAddon.Startup.Instantly, true)]
    public sealed class AtStart : MonoBehaviour
    {
        void Awake() { Modules.Add(RayTracerModule.Instance); Destroy(gameObject); }
    }

    /// <summary>The ray tracing and path tracing module in the main menu: its switch and its tabs.</summary>
    public sealed class RayTracerModule : VisualModule
    {
        public static readonly RayTracerModule Instance = new RayTracerModule();

        public override string Id { get { return "PathTracing"; } }
        public override string Title { get { return "Ray Tracing"; } }
        public override string Summary { get { return "Traced shadows, reflections and bounced light; interiors, camera look and KSC lights."; } }
        public override int Order { get { return 2; } }
        public override string Key { get { return "Alt+" + Settings.ToggleKey; } }
        public override string[] Tabs { get { return tabs; } }

        static readonly string[] tabs = { "Light", "Camera", "Quality", "IVA", "More" };
        
        static readonly string[] ModeNames = { "Light", "Ray tracing", "Path tracing", "Ultra", "Custom" };
        static readonly int[] ModeOrder = { Settings.ModeLite, Settings.ModeRay, Settings.ModePath, Settings.ModeUltra, Settings.ModeCustom };
        
        internal static string ModeName { get { return ModeNames[Mathf.Max(0, Array.IndexOf(ModeOrder, Settings.Mode))]; } }
        static readonly string[] QualityNames = { "Low", "Medium", "High" };
        static readonly int[] TraceScales = { 0, 1, 2, 3, 4, 6, 8 };
        static readonly string[] TraceScaleNames = { "Auto", "1/1", "1/2", "1/3", "1/4", "1/6", "1/8" };
        static readonly string[] DebugNames = { "Normal", "Indirect light", "Albedo", "Shadows", "Reflections", "Cost", "A/B split", "Coverage" };

        /// <summary>Who is tracing in this scene, and its status as text.</summary>
        internal RayTracerAddon Owner;
        internal Func<string> Status;
        internal event Action SettingsChanged;
        bool cameraAll;

        public override string Problem
        {
            get
            {
                if (Conflicts.Loaded) return Conflicts.Other + " is also installed and they can't run together: remove GameData\\" + Conflicts.Other + " and restart KSP. Until then this mod does nothing.";
                return GIPass.Available || Owner == null ? null : "ERROR: the shaders are missing or from another version. Copy the whole GameData\\KSPRayTracer folder and check KSP.log.";
            }
        }

        public override void Switched() { Fire(); }
        void Fire() { if (SettingsChanged != null) SettingsChanged(); }

        public override bool Save()
        {
            NaturalLight.Loader.Save(true);
            return Settings.SaveUser();
        }

        public override void DrawTop()
        {
            int shown = Mathf.Max(0, Array.IndexOf(ModeOrder, Settings.Mode));
            int picked = GUILayout.SelectionGrid(shown, ModeNames, 4);
            if (picked != shown) { Settings.ApplyMode(ModeOrder[picked]); Fire(); }
            GUILayout.BeginHorizontal();
            Settings.Compare = GUILayout.Toggle(Settings.Compare, new GUIContent(" Compare half and half", "On the left, KSP with nothing traced. On the right, the chosen mode. The bar moves the line."), GUILayout.Width(210));
            GUI.enabled = Settings.Compare;
            Settings.CompareAt = GUILayout.HorizontalSlider(Settings.CompareAt, 0.05f, 0.95f, GUILayout.ExpandWidth(true));
            GUI.enabled = true;
            GUILayout.EndHorizontal();
        }

        public override void Draw(int tab)
        {
            bool changed = false;
            switch (tab)
            {
                case 0: DrawLight(ref changed); break;
                case 1: DrawCamera(ref changed); break;
                case 2: DrawQuality(ref changed); break;
                case 3: DrawIVA(ref changed); break;
                default: DrawMore(ref changed); break;
            }
            if (changed) Fire();
        }

        void DrawLight(ref bool changed)
        {
            Ui.Heading("Bounced light (RTGI)");
            changed |= Ui.Slider("Intensity", ref Settings.GIStrength, 0f, 3f, "0.00");
            changed |= Ui.Slider("Sky light", ref Settings.GIEnvIntensity, 0f, 2f, "0.00");
            changed |= Ui.Slider("Remove KSP's ambient", ref Settings.GIAmbientReplace, 0f, 1f, "0.00");
            changed |= Ui.Slider("Light of the bounces", ref Settings.GISecondBounce, 0f, 1f, "0.00");
            changed |= Ui.Slider("Range (km)", ref Settings.GIRangeKm, 0.5f, 20f, "0.0");

            if (Shared.Scenery != null) changed |= Ui.Slider("Relief in bounced light", ref Settings.GIRelief, 0f, 1.5f, "0.00", "How much the PBR relief responds to bounced light.");

            Ui.Heading("Shadows");
            changed |= Ui.Toggle("Traced shadows", ref Settings.TracedShadows);
            if (Settings.TracedShadows)
            {
                changed |= Ui.Slider("Darkness", ref Settings.GIShadowStrength, 0f, 1f, "0.00");
                changed |= Ui.Slider("Softness (°)", ref Settings.SunAngularRadius, 0f, 3f, "0.00");
            }

            Ui.Heading("Reflections");
            changed |= Ui.Slider("Intensity", ref Settings.GIReflections, 0f, 2f, "0.00");
            changed |= Ui.Slider("Minimum smoothness", ref Settings.GIReflectionMinSmoothness, 0f, 0.6f, "0.00");
            changed |= Ui.Slider("Distance ×", ref Settings.GIReflectionRangeScale, 0.5f, 4f, "0.0");
            changed |= Ui.Toggle("EVE puddles and wet ground", ref Settings.GIWetSurfaces);
            changed |= Ui.Toggle("Each planet's own ground material", ref Settings.PlanetSurfaces, "Reflection and light of each terrain, from Planets.cfg. Adjust them live with Shift+" + Settings.PlanetEditorKey + ".");
        }

        /// <summary>Film look and KSC lights, from Natural Light (Ishiaki). Their settings save themselves to PluginData/NaturalLight.cfg.</summary>
        void DrawCamera(ref bool changed)
        {
            if (NaturalLight.Loader.Standalone) { Ui.Note("The original Natural Light mod is installed, so this is off to avoid applying it twice. Remove GameData\\NaturalLight and restart KSP."); return; }
            var mod = NaturalLight.Keystone.Kit.Find("Natural Light");
            if (mod == null) return;
            if (!Settings.Enabled) Ui.Note("It is off right now, along with ray tracing.");
            if (NaturalLight.Daylight.Filmed && NaturalLight.Keystone.Film.Best == null) Ui.Note("The camera look needs the TUFX mod. The KSC lights work without it.");
            foreach (NaturalLight.Keystone.Setting s in mod.Settings)
            {
                if (s is NaturalLight.Keystone.Heading) { Ui.Heading(s.Label); continue; }
                if (s.Fine && !cameraAll) continue;
                var toggle = s as NaturalLight.Keystone.Toggle;
                var slider = s as NaturalLight.Keystone.Slider;
                if (toggle != null) toggle.Value = GUILayout.Toggle(toggle.Value, new GUIContent(" " + s.Label, s.Hint ?? ""));
                else if (slider != null)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(new GUIContent(s.Label, s.Hint ?? ""), GUILayout.Width(230));
                    float v = GUILayout.HorizontalSlider(slider.Value, slider.Least, slider.Most, GUILayout.ExpandWidth(true));
                    GUILayout.Label(slider.Value.ToString(slider.Format), GUILayout.Width(44));
                    GUILayout.EndHorizontal();
                    if (v != slider.Value) slider.Value = v;
                }
            }
            cameraAll = GUILayout.Toggle(cameraAll, " Show the fine settings too");
            if (GUILayout.Button("Back to the default values")) mod.Reset();
            Ui.Note("Based on Natural Light 0.15.0 by Ishiaki (CC BY 4.0), modified: github.com/IshiakiZ/ksp-natural-light");
            Ui.Heading("TUFX profile");
            changed |= Ui.Toggle("Cinematic camera (KSP-Cinema profiles)", ref Settings.CinematicEnabled, "If you have those TUFX profiles, it applies them by itself and focuses on the vessel.");
        }

        /// <summary>Everything on this tab defines the mode: changing it switches the mode to "Custom".</summary>
        void DrawQuality(ref bool changed)
        {
            bool c = false;
            GUILayout.Label(Settings.Mode == Settings.ModeUltra ? "Ultra: 4 bounces, 3 samples per pixel and the volumetric clouds inside the scene: they give light, cast shade and show in reflections. The heaviest one; it asks for a GPU with RT cores and Direct3D 12."
                : Settings.Mode == Settings.ModePath ? "Path tracing: 3 bounces and 2 samples per pixel. It looks better and costs more; on Direct3D 12 it uses the RT cores."
                : Settings.Mode == Settings.ModeRay ? "Ray tracing: 2 bounces and 1 sample per pixel; the other bounces come from the probes and previous frames."
                : Settings.Mode == Settings.ModeLite ? "Light: no rays per pixel. Bounced light comes from probes around the craft; shadows are KSP's and reflections come from what is on screen. For GPUs without RT cores."
                : "Your own settings. Pick a mode above to go back to its values.", Ui.Wrap);

            if (Settings.Mode == Settings.ModeLite)
            {
                bool l = Ui.IntSlider("Probes per frame", ref Settings.GIProbeBudget, 64, 2048, "More = the light updates faster and costs more.");
                Ui.Note("Light resolution (textures are always full):");
                int now = Mathf.Max(0, Array.IndexOf(TraceScales, Settings.GIResolutionScale));
                int next = GUILayout.SelectionGrid(now, TraceScaleNames, 4);
                if (next != now) { Settings.GIResolutionScale = TraceScales[next]; l = true; }
                if (l) changed = true;
                Ui.Heading("Hardware");
                changed |= Ui.Toggle("Use the RT cores if present", ref Settings.HardwareRT);
                return;
            }

            Ui.Heading("Rays");
            c |= Ui.IntSlider("Bounces", ref Settings.GIBounces, 1, 4);
            c |= Ui.IntSlider("Light samples", ref Settings.GISamples, 1, 8);
            c |= Ui.IntSlider("Shadow samples", ref Settings.GIShadowSamples, 1, 8);
            c |= Ui.IntSlider("Reflection samples", ref Settings.GIReflectionSamples, 1, 8);
            c |= Ui.Slider("Extra bounces (reused)", ref Settings.GIBounceCache, 0f, 1f, "0.00");
            c |= Ui.Slider("Ray length ×", ref Settings.GIRayScale, 0.25f, 4f, "0.00");
            c |= Ui.Toggle("Volumetric clouds in the scene", ref Settings.GIClouds, "Blackrack's (EVE): their light, their shade on bounced light and their reflection. Adjust each layer with Shift+" + Settings.PlanetEditorKey + ", Clouds.");
            if (Settings.GIClouds && !EveClouds.Installed) Ui.Note("EVE's volumetric clouds were not found: this does nothing without them.");
            Ui.Note("Ray reach:");
            int q = GUILayout.SelectionGrid(Settings.GIQuality, QualityNames, 3);
            if (q != Settings.GIQuality) { Settings.GIQuality = q; c = true; }
            Ui.Note("Resolution of the traced light (textures are always full size):");
            int selected = Mathf.Max(0, Array.IndexOf(TraceScales, Settings.GIResolutionScale));
            int resolution = GUILayout.SelectionGrid(selected, TraceScaleNames, 4);
            if (resolution != selected) { Settings.GIResolutionScale = TraceScales[resolution]; c = true; }

            Ui.Heading("Noise cleanup");
            c |= Ui.IntSlider("Accumulated frames", ref Settings.GITemporalFrames, 2, 128);
            c |= Ui.IntSlider("Filter passes", ref Settings.GIDenoisePasses, 0, 5);
            c |= Ui.Slider("Smoothing", ref Settings.GIFilterStrength, 0.5f, 12f, "0.0");
            c |= Ui.Slider("Anti-ghosting", ref Settings.GIAntiLag, 0f, 1f, "0.00");
            c |= Ui.Slider("Firefly limit", ref Settings.GIFireflyMax, 1f, 32f, "0.0");
            if (c) { Settings.Mode = Settings.ModeCustom; changed = true; }

            Ui.Heading("Light probes");
            changed |= Ui.Toggle("Light from what is off screen", ref Settings.GIProbes, "The last bounce of each ray takes the light the camera can't see from the probes.");
            Ui.Heading("Hardware");
            changed |= Ui.Toggle("Use the RT cores (Direct3D 12 only)", ref Settings.HardwareRT);
            if (Settings.HardwareRT && !HardwareRT.DeviceOk) Ui.Note(HardwareRT.Reason);
        }

        /// <summary>Interior lighting (formerly IVADynamicLighting).</summary>
        void DrawIVA(ref bool changed)
        {
            Ui.Heading("Interiors (IVA)");
            IVALighting iva = IVALighting.Instance;
            if (iva != null && iva.HasStandaloneConflict)
            {
                GUILayout.Label("IVADynamicLighting (separate mod) is installed: the built-in version stays off. Delete GameData\\IVADynamicLighting.");
                return;
            }
            bool en = GUILayout.Toggle(Settings.IVAEnabled, " Remove the IVA's artificial light");
            if (en != Settings.IVAEnabled) { Settings.IVAEnabled = en; changed = true; }
            if (!Settings.IVAEnabled) return;

            bool fill = GUILayout.Toggle(Settings.IVAUseTracedFill, " Fill with traced light");
            if (fill != Settings.IVAUseTracedFill) { Settings.IVAUseTracedFill = fill; changed = true; }
            bool mirror = GUILayout.Toggle(Settings.IVAMirrorPartLights, " Vessel lights shine inside");
            if (mirror != Settings.IVAMirrorPartLights) { Settings.IVAMirrorPartLights = mirror; changed = true; if (iva != null) iva.RequestRefresh(); }
            bool lampShadows = GUILayout.Toggle(Settings.IVAInteriorShadows, " Lamp shadows");
            if (lampShadows != Settings.IVAInteriorShadows) { Settings.IVAInteriorShadows = lampShadows; changed = true; if (iva != null) iva.RequestRefresh(); }
            bool exterior = GUILayout.Toggle(Settings.IVAExteriorReflections, " Exterior reflections (go through walls)");
            if (exterior != Settings.IVAExteriorReflections) { Settings.IVAExteriorReflections = exterior; changed = true; if (iva != null) iva.RequestRefresh(); }
            changed |= Ui.Slider("Sun in IVA", ref Settings.IVASunIntensity, 0f, 3f, "0.00");
            if (!(Settings.IVAUseTracedFill && Settings.Enabled))
                changed |= Ui.Slider("KSP ambient", ref Settings.IVAAmbient, 0f, 1f, "0.00");

            if (iva != null)
            {
                GUILayout.Label(iva.IsActive
                    ? "Active: " + iva.RendererCount + " renderers, " + iva.InteriorLightCount + " lamps, " + iva.ProxyCount + " vessel lights"
                    : "Enter IVA (C key) to activate it.");
                if (!string.IsNullOrEmpty(iva.LastError)) GUILayout.Label("Error: " + iva.LastError);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Refresh")) iva.RequestRefresh();
                if (GUILayout.Button("Diagnostics to the log")) iva.DumpDiagnostics();
                GUILayout.EndHorizontal();
            }
        }

        void DrawMore(ref bool changed)
        {
            string status = Status != null ? Status() : null;
            if (!string.IsNullOrEmpty(status)) Ui.Note(status);
            Ui.Heading("View");
            int view = GUILayout.SelectionGrid(Settings.GIDebug, DebugNames, 3);
            if (view != Settings.GIDebug) { Settings.GIDebug = view; Settings.Enabled = true; changed = true; }
            changed |= Ui.Toggle("Flip Y (if the traced light comes out upside down)", ref Settings.FlipY);
        }
    }
}
