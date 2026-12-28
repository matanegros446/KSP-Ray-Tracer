using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace KSPRayTracer.Core
{
    /// <summary>
    /// The tracer's shader bundle. It is loaded once and stays between scenes.
    /// </summary>
    public static class ShaderLoader
    {
        public const string BundleRelativePath = "GameData/KSPRayTracer/Shaders/raytracer.ksp";
        static readonly Dictionary<string, Shader> shaders = new Dictionary<string, Shader>();
        static readonly Dictionary<string, ComputeShader> computes = new Dictionary<string, ComputeShader>();
        static bool tried;

        public static bool Available { get { Open(); return shaders.Count > 0; } }
        public static Shader Find(string name) { Open(); Shader s; return shaders.TryGetValue(name, out s) ? s : null; }
        public static ComputeShader Compute(string name) { Open(); ComputeShader s; return computes.TryGetValue(name, out s) ? s : null; }
        /// <summary>Pass that gives a surface roughness, reflectance and metal without changing its drawing.</summary>
        public static Shader MaterialOverride { get { return Find("Hidden/KSPRayTracer/MaterialOverride"); } }

        static void Open()
        {
            if (tried) return;
            tried = true;
            string path = Path.Combine(KSPUtil.ApplicationRootPath, BundleRelativePath);
            if (!File.Exists(path)) { Log.Error("Shaders not found at " + path + ". Copy the whole GameData\\KSPRayTracer folder."); return; }
            AssetBundle bundle = AssetBundle.LoadFromFile(path);
            if (bundle == null) { Log.Error("Unity could not open " + path + " (was it built with Unity 6000.7 for StandaloneWindows64? is an old copy of the mod installed too?)"); return; }
            foreach (Shader s in bundle.LoadAllAssets<Shader>()) shaders[s.name] = s;
            foreach (ComputeShader s in bundle.LoadAllAssets<ComputeShader>()) computes[s.name] = s;
            Log.Info("Shaders loaded: " + shaders.Count + " regular and " + computes.Count + " compute.");
        }
    }
}
