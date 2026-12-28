using KSPRayTracer.Core;
using UnityEngine;

namespace KSPRayTracer
{
    /// <summary>
    /// Attached to every 3D camera that is traced (flight, Space Center, VAB/SPH, IVA, scaled space).
    /// Before drawing it prepares the G-buffer capture (OnPreRender) and, once the opaque image is done,
    /// it runs the whole tracer (GIPass): shadows, reflections and bounced light, before transparents.
    /// </summary>
    [RequireComponent(typeof(Camera))]
    public class RayTracerCamera : MonoBehaviour
    {
        Camera cam;
        GIPass gi;
        string renderError;

        public bool Ready { get; private set; }

        public void Init()
        {
            if (Ready) return;   // CheckCamera can find the same camera twice
            cam = GetComponent<Camera>();
            if (GIPass.Available)
            {
                gi = new GIPass();
                gi.Init();
            }
            cam.depthTextureMode |= DepthTextureMode.Depth;
            GameEvents.onFloatingOriginShift.Add(OnFloatingOriginShift);
            GameEvents.onVesselChange.Add(OnVesselChange);
            Ready = true;
            Log.Info(BuildInfo.Label + " tracer attached to camera '" + cam.name + "' (" + cam.actualRenderingPath + ").");
        }

        void OnDestroy()
        {
            GameEvents.onFloatingOriginShift.Remove(OnFloatingOriginShift);
            GameEvents.onVesselChange.Remove(OnVesselChange);
            if (gi != null) gi.Dispose();
            gi = null;
        }

        void OnFloatingOriginShift(Vector3d offset, Vector3d nonFrame)
        {
            // FloatingOrigin moves the terrain and landed vessels by offset + nonFrame: that is the reprojection of the "static world".
            if (gi != null && SceneLights.IsLocalWorld(cam)) gi.OnFloatingOriginShift(offset, nonFrame);
        }

        void OnVesselChange(Vessel v) { if (gi != null) gi.InvalidateHistory(); }

        public void InvalidateHistory() { renderError = null; if (gi != null) gi.InvalidateHistory(); }

        public void MarkDirty(Vessel v) { if (gi != null) gi.MarkDirty(v); }

        public string Status()
        {
            if (renderError != null) return "ERROR " + BuildInfo.Label + ": " + renderError;
            if (gi == null) return null;
            RealtimeScene s = gi.Scene;
            return BuildInfo.Label + " · " + cam.name + " · " + gi.Status + "\nScene: " + s.InstanceCount + " meshes · " + s.TriangleCount.ToString("N0") + " triangles · " + s.TextureCount + " textures"
                + (s.PendingBuilds > 0 ? " · loading " + s.PendingBuilds : "") + " · " + s.StoreModeName + "\n" + HardwareRT.StatusLine(gi.Hardware);
        }

        /// <summary>The tracer is going to read this camera's G-buffer this frame.</summary>
        public bool Capturing { get { return Ready && gi != null && renderError == null && ShouldRun(); } }

        bool ShouldRun()
        {
            return Settings.Enabled && SceneLights.IsSupportedScene(HighLogic.LoadedScene) && SceneLights.IsRenderable(cam) &&
                (!HighLogic.LoadedSceneIsFlight || !SceneLights.IsLocalWorld(cam) || FlightGlobals.ready);
        }

        // TUFX changes allowHDR in OnPreCull: the capture is registered after those callbacks.
        void OnPreRender()
        {
            if (gi == null) return;
            if (renderError == null && ShouldRun())
            {
                try { gi.PrepareInputs(cam); }
                catch (System.Exception e) { renderError = e.Message; gi.SuspendInputs(); Log.Error(BuildInfo.Label + " capture stopped: " + e); }
            }
            else gi.SuspendInputs();
        }

        [ImageEffectOpaque]
        void OnRenderImage(RenderTexture src, RenderTexture dst)
        {
            if (!Ready || gi == null || renderError != null || !ShouldRun())
            {
                Graphics.Blit(src, dst);
                return;
            }
            try { gi.Render(cam, src, dst); }
            catch (System.Exception e)
            {
                renderError = e.Message; gi.SuspendInputs();
                Log.Error(BuildInfo.Label + " render stopped: " + e);
                Graphics.Blit(src, dst);
            }
        }
    }
}
