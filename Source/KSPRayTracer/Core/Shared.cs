using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRayTracer.Core
{
    /// <summary>The buildings' PBR materials, as the other modules see them.</summary>
    public interface ISceneryPbr
    {
        bool Active { get; }
        /// <summary>Prepares the list of what is near this camera. False: nothing to draw.</summary>
        bool Prepare(Camera camera);
        /// <summary>Adds its materials to the G-buffer. True if it drew something: 'guide' then holds the smooth normal.</summary>
        bool Append(CommandBuffer command, Camera camera, Texture albedo, Texture specular, Texture normal, RenderTexture guide);
        /// <summary>Mean color of a class's material: metal reflects with it in the rays.</summary>
        bool TryAverage(SurfacePreset preset, out Color color);
        int LastDrawn { get; }
        void ResetScene();
    }

    /// <summary>
    /// What a module tells the others. None knows another directly: if whoever fills in a value is missing, the value stays at its
    /// "nobody there" default and each module carries on by itself.
    /// </summary>
    public static class Shared
    {
        /// <summary>PBR: the KSC's materials (null if the module isn't there).</summary>
        public static ISceneryPbr Scenery;
        public static bool SceneryOn { get { return Scenery != null && Scenery.Active; } }
        /// <summary>PBR: the "which material is what" view is on.</summary>
        public static bool ShowClasses;

        /// <summary>Ray tracing: vessel materials carry their physical properties.</summary>
        public static bool ShipMaterials;
        /// <summary>Ray tracing: the tracer captures this camera this frame, so it puts the PBR materials into its own capture.</summary>
        public static Func<Camera, bool> TracerDraws;
        /// <summary>Ray tracing: extra lights for an interior camera.</summary>
        public static Func<Camera, List<Light>> ExtraLights;

        /// <summary>Less than ~4 pixels on screen (posts, railings, distant crates): at 500 m, a radius under 2 m; at 1 km, under 4 m.</summary>
        public static bool TooSmall(Bounds b, float sqrDistance)
        {
            return sqrDistance > 150f * 150f && b.extents.sqrMagnitude < sqrDistance * (0.004f * 0.004f);
        }
    }

    /// <summary>
    /// The ray tracing module's camera look, as it is this frame. The color module needs it so two curves never stack: by day
    /// it applies its own and at night it leaves the camera's, which is the one that removes the grain.
    /// </summary>
    public static class CameraLook
    {
        public static bool Working { get; private set; }
        /// <summary>How far open the camera is, in exposure stops (0 = daylight).</summary>
        public static float Opened { get; private set; }
        public static float Contrast { get; private set; }
        public static float Colour { get; private set; }
        public static float Warmth { get; private set; }
        public static Color Bright { get; private set; }

        public static void Set(float opened, float contrast, float colour, float warmth, Color bright)
        { Working = true; Opened = opened; Contrast = contrast; Colour = colour; Warmth = warmth; Bright = bright; }
        public static void Off() { Working = false; Opened = 0f; }
    }
}
