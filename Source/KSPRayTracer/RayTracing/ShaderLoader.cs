using UnityEngine;

namespace KSPRayTracer
{
    /// <summary>
    /// Takes the tracer's shaders from the bundle the main plugin opens and checks that they are the right version.
    /// </summary>
    public static class ShaderLoader
    {
        public const string GIComputeName = "RayTracerGI";
        // Hardware ray tracing variant (DXR 1.1). Only useful with Direct3D 12.
        public const string GIComputeRTName = "RayTracerGIRT";

        /// <summary>Empty kernel that marks the bundle version.</summary>
        public const string Revision = "KRTRevision162";

        static bool triedAndFailed, loaded;

        public static ComputeShader GICompute { get; private set; }      // software BVH (Direct3D 11 or 12)
        public static Shader CaptureDepth { get; private set; }
        public static Shader CaptureSurface { get; private set; }
        public static Shader PlanetSurface { get; private set; }     // optional: own reflection for each planet's ground
        public static ComputeShader GIComputeRT { get; private set; }    // optional: every ray through the RT cores
        public static string RTShaderError { get; private set; }

        public static bool Load()
        {
            if (loaded) return true;
            if (triedAndFailed) return false;

            if (!SystemInfo.supportsComputeShaders)
            {
                Log.Error("This GPU / graphics API doesn't support compute shaders. The mod is disabled.");
                triedAndFailed = true;
                return false;
            }

            if (!KSPRayTracer.Core.ShaderLoader.Available) { triedAndFailed = true; return false; }   // the loader already logged why
            GICompute = KSPRayTracer.Core.ShaderLoader.Compute(GIComputeName);
            ComputeShader giRT = KSPRayTracer.Core.ShaderLoader.Compute(GIComputeRTName);
            CaptureDepth = KSPRayTracer.Core.ShaderLoader.Find("Hidden/KSPRayTracer/CaptureDepth");
            CaptureSurface = KSPRayTracer.Core.ShaderLoader.Find("Hidden/KSPRayTracer/CaptureSurface");

            PlanetSurface = KSPRayTracer.Core.ShaderLoader.Find("Hidden/KSPRayTracer/PlanetSurface");
            if (PlanetSurface == null) Log.Warn("The bundle has no per-planet reflection (Hidden/KSPRayTracer/PlanetSurface).");

            if (GICompute == null) Log.Error("The bundle doesn't contain the compute shader '" + GIComputeName + "'.");
            if (CaptureDepth == null || CaptureSurface == null) Log.Error("The bundle is missing the capture shaders (Hidden/KSPRayTracer/...).");
            if (GICompute == null || CaptureDepth == null || CaptureSurface == null)
            {
                triedAndFailed = true;
                return false;
            }
            if (!GICompute.HasKernel(Revision))
            {
                // Happens if the bundle is old, or if it was built in Unity 2019 and the game runs on Direct3D 12 (0 kernels)
                Log.Error("raytracer.ksp is not this version's or has no shaders for " + SystemInfo.graphicsDeviceType + ". Copy the whole folder GameData\\KSPRayTracer.");
                triedAndFailed = true;
                return false;
            }
            LoadRT(giRT);
            loaded = true;
            Log.Info(BuildInfo.Label + " package: " + Revision + "=" + GICompute.HasKernel(Revision) +
                     " CaptureDepth=" + CaptureDepth.isSupported + " Enabled=" + Settings.Enabled + " debugGI=" + Settings.GIDebug);
            return true;
        }

        /// <summary>
        /// The RT variants are compiled with DXC (Shader Model 6.5). They don't run on Direct3D 11, so they are only accepted
        /// if the game is on Direct3D 12 with DXR 1.1 and Unity says every kernel is supported.
        /// </summary>
        static void LoadRT(ComputeShader giRT)
        {
            HardwareRT.Check();
            RTShaderError = null;
            if (giRT == null)
            {
                RTShaderError = "The bundle doesn't include " + GIComputeRTName + ".";
                Log.Info(RTShaderError + " Hardware ray tracing stays off (the software BVH is used).");
                return;
            }
            if (!HardwareRT.DeviceOk)
            {
                Log.Info("RT shaders are in the bundle but not used: " + HardwareRT.Reason);
                return;
            }
            GIComputeRT = CheckKernels(giRT, "GITrace", "GILite", "GIProbeBegin", "GIProbeSelect", "GIProbeTrace", "GIProbeBlend", "GITemporal", "GIAtrous", "GICompositeWorld", "GIEnvironment", "GIPositions", "GICloudSeen", "GICloudMap", "GICloudSky");
            Log.Info("Hardware RT: " + GIComputeRTName + "=" + (GIComputeRT != null ? "OK" : "no"));
        }

        static ComputeShader CheckKernels(ComputeShader cs, params string[] kernels)
        {
            if (cs == null) return null;
            foreach (string k in kernels)
            {
                if (!cs.HasKernel(k)) { Fail(cs, "has no kernel " + k); return null; }
                int index = cs.FindKernel(k);
                if (!cs.IsSupported(index)) { Fail(cs, "kernel " + k + " isn't supported on this GPU/API (didn't compile with DXC? check the Unity console when building the bundle)"); return null; }
            }
            return cs;
        }

        static void Fail(ComputeShader cs, string why)
        {
            RTShaderError = cs.name + ": " + why;
            Log.Error("Hardware RT disabled: " + RTShaderError);
        }
    }
}
