// The settings and the shared state of Natural Light 0.15.0 by Ishiaki (CC BY 4.0, https://github.com/IshiakiZ/ksp-natural-light),
// cut down for KSPRayTracer. The original also relights the scene from here (sun, ambient light, shadows, other worlds): none of that is
// kept, so the game's light is left exactly as KSP and the tracer have it.
using System;
using KSPRayTracer.NaturalLight.Keystone;
using UnityEngine;

namespace KSPRayTracer.NaturalLight
{
    public sealed class Daylight : MonoBehaviour
    {
        const string Version = "0.15.0";
        static Mod mod;
        internal static Mod Page => mod;

        public static Toggle Filmed, Windows, RedLamps;
        public static Slider Darkness, Punch, Glow, Eye, EyeOpens, EyeCloses, EyeNight, EyeDay, Grain, Creases, Marks, WindowLight;

        public static bool On => KSPRayTracer.Settings.Enabled;
        public static float Of(Slider slider, float installed) => slider != null ? (float)slider : installed;

        /// <summary>Whether there is a place to light just now (a craft in flight, or the space centre), where it is, and on what world.</summary>
        public static bool Near;
        public static Vector3d Here;
        public static CelestialBody Body;
        /// <summary>How much air there is: 1 at Kerbin's sea level and anything thicker, 0 in a vacuum.</summary>
        public static float Air;
        /// <summary>The sine of how high the sun stands (1 overhead, 0 on the horizon).</summary>
        public static float SunUp = 1f;
        /// <summary>Stops of light lost to the weather: none here (it comes from Ishiaki's weather mod, which is not part of this).</summary>
        public const float Clouded = 0f;
        /// <summary>What the window lamps may light: what the game's sun does.</summary>
        public static int Lit => Sun.Instance != null && Sun.Instance.sunLight != null ? Sun.Instance.sunLight.cullingMask : ~((1 << 5) | (1 << 9) | (1 << 10) | (1 << 16) | (1 << 20));

        public static void Setup()
        {
            if (mod != null && Kit.Find("Natural Light") == mod) return;
            mod = Kit.Register("Natural Light", Version);
            mod.Heading("Film");
            Filmed = mod.Toggle("film", "Film look", true, "Film curve, glow and automatic exposure: what cleans up the night. Needs TUFX.");
            Darkness = mod.Slider("darkness", "Shadow darkness", 0f, -0.5f, 2f, "", 2, "0: the traced light as it is. Higher: darker, deeper shadows, like a film. Below 0: lighter shadows.");
            Punch = mod.Slider("punch", "Color", 1f, 0f, 2f, "", 2, "How much color and warmth the film adds. 0: none.");
            Glow = mod.Slider("glow", "Glow", 1f, 0f, 2f, "", 2, "The glow round whatever is very bright: flames, lamps, windows.");
            Eye = mod.Slider("eye", "Automatic exposure", 1f, 0f, 2f, "", 2, "The camera opens in the dark and closes in the light. 0: fixed.");
            EyeNight = mod.Slider("eyenight", "Night exposure", 0.5f, 0f, 3f, " stops", 1, "How far the camera opens at night. It does not change with what is in view. 1 stop is twice the light.");
            mod.Advanced();
            EyeOpens = mod.Slider("eyeopens", "Opens by", 0.45f, 0.05f, 3f, " stops a second", 2, "Stops of exposure a second.");
            EyeCloses = mod.Slider("eyecloses", "Closes by", 3f, 0.3f, 12f, " stops a second", 1, "Stops of exposure a second.");
            EyeDay = mod.Slider("eyeday", "Opens at most by day", 0.4f, 0f, 3f, " stops", 1, "The same with the Sun up: from the shade, a sunlit place no longer burns out. 0: fixed by day.");
            mod.Simple();
            Grain = mod.Slider("grain", "Film grain", 0f, 0f, 4f, "", 2, "Grain added on purpose in the dark. At 0 as installed, for a clean night.");
            Creases = mod.Slider("extracreases", "Extra creases", 0f, 0f, 2f, "", 2, "Darkens creases once more, on top of the rays. At 0 as installed: the traced light already does it.");
            Marks = mod.Slider("marks", "Lens marks", 1f, 0f, 2f, "", 2, "A trace of colour fringing.");
            mod.Heading("KSC lights");
            Windows = mod.Toggle("windows", "Light from windows", true, "The lit windows of the VAB and the other buildings light the ground in front of them.");
            WindowLight = mod.Slider("windowlight", "How bright", 1f, 0.2f, 3f, "", 2, "How strongly the windows light the ground.");
            RedLamps = mod.Toggle("redlamps", "Red lamps on tall buildings", true, "Red lamps at the top of the VAB and other tall buildings at night.");
        }

        void Awake() { Setup(); }
        void OnDestroy() { Near = false; Body = null; }

        void Update()
        {
            Near = false;
            if (!On || !Where(out CelestialBody body, out Vector3d place, out double height)) return;
            CelestialBody sun = Planetarium.fetch != null ? Planetarium.fetch.Sun : null;
            if (sun == null) return;
            Near = true; Here = place; Body = body;
            SunUp = Vector3.Dot((place - body.position).normalized, (sun.position - place).normalized);
            Air = body.atmosphere && height < body.atmosphereDepth ? Mathf.Clamp01(1f - Mathf.Exp(-3f * (float)(body.GetPressure(height) / 101.325))) : 0f;
        }

        static int readyFrame = -100;

        /// <summary>FlightGlobals.ready, and also the frame or so it is false while the controls go to another craft near by (else that frame flashes).</summary>
        static bool FlightReady
        {
            get
            {
                if (FlightGlobals.ready) { readyFrame = Time.frameCount; return true; }
                Vessel v = FlightGlobals.ActiveVessel;
                return HighLogic.LoadedSceneIsFlight && Time.frameCount - readyFrame <= 5 && v != null && v.loaded && v.mainBody != null;
            }
        }

        static bool Where(out CelestialBody body, out Vector3d place, out double height)
        {
            body = null; place = Vector3d.zero; height = 0.0;
            if (HighLogic.LoadedSceneIsFlight)
            {
                Vessel v = FlightReady ? FlightGlobals.ActiveVessel : null;
                if (v == null || v.mainBody == null) return false;
                body = v.mainBody; place = v.GetWorldPos3D(); height = Math.Max(0.0, v.altitude);
                return true;
            }
            if (HighLogic.LoadedScene == GameScenes.SPACECENTER && SpaceCenter.Instance != null && SpaceCenter.Instance.SpaceCenterTransform != null)
            {
                body = SpaceCenter.Instance.cb != null ? SpaceCenter.Instance.cb : FlightGlobals.GetHomeBody();
                if (body == null) return false;
                place = SpaceCenter.Instance.SpaceCenterTransform.position;
                body.GetLatLonAlt(place, out double latitude, out double longitude, out height);
                height = Math.Max(0.0, height);
                return true;
            }
            return false;
        }
    }
}
