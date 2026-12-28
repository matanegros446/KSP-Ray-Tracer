using System.IO;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Menu "KSPRayTracer > Build Shader Bundle".
/// Builds the shaders for Windows 64 and leaves raytracer.ksp in ../GameData/KSPRayTracer/Shaders/.
///
/// KSP Retooled 1.13 runs on Unity 6000.7: use the 6000.7.0b11 editor (the same version as the game).
/// Before building the bundle it sets Direct3D 12 and Direct3D 11 as the Windows graphics APIs, so Unity
/// compiles the hardware ray tracing variants (RayTracerGIRT) with DXC.
/// </summary>
public static class BuildRayTracerBundle
{
    const string BundleName = "raytracer.ksp";

    static readonly string[] Assets =
    {
        "Assets/Shaders/RayTracerGI.compute",
        "Assets/Shaders/RayTracerCapture.shader",
        "Assets/Shaders/RayTracerSurface.shader",
        "Assets/Shaders/RayTracerMaterial.shader",
        "Assets/Shaders/RayTracerPlanet.shader",   // each planet's ground reflection
        // Hardware ray tracing (Direct3D 12 + DXR 1.1 only)
        "Assets/Shaders/RayTracerGIRT.compute",
    };

    // If any of these has errors, the bundle is useless. The RT ones are optional: the mod falls back to the software BVH.
    static readonly string[] Required = { "Assets/Shaders/RayTracerGI.compute" };

    [MenuItem("KSPRayTracer/Build Shader Bundle")]
    public static void Build()
    {
        if (!Application.unityVersion.StartsWith("6000.7"))
            Debug.LogWarning("[KSPRayTracer] This editor is " + Application.unityVersion + ". KSP Retooled uses Unity 6000.7.0b11: with another version the bundle may not load.");

        // Direct3D 12 first: that way Unity also compiles the DXC (Shader Model 6.5) variants of the RT shaders.
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[] { GraphicsDeviceType.Direct3D12, GraphicsDeviceType.Direct3D11 });
        AssetDatabase.SaveAssets();

        bool requiredOk = true;
        foreach (string path in Assets)
        {
            ComputeShader cs = AssetDatabase.LoadAssetAtPath<ComputeShader>(path);
            if (cs == null)
            {
                Shader shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
                if (shader != null && !ShaderUtil.ShaderHasError(shader)) continue;
                requiredOk = false;
                Debug.LogError("[KSPRayTracer] " + path + (shader == null ? " could not be imported." : " has errors."));
                continue;
            }
            int errors = 0;
            foreach (ShaderMessage m in ShaderUtil.GetComputeShaderMessages(cs))
            {
                if (m.severity != ShaderCompilerMessageSeverity.Error) continue;
                errors++;
                Debug.LogError("[KSPRayTracer] " + path + "(" + m.line + "): " + m.message + "\n" + m.messageDetails);
            }
            bool required = System.Array.IndexOf(Required, path) >= 0;
            if (errors > 0 && required) requiredOk = false;
            if (errors > 0 && !required)
                Debug.LogWarning("[KSPRayTracer] " + path + " has errors: hardware ray tracing won't work. Please send me the text of the errors.");
            else if (errors == 0)
                Debug.Log("[KSPRayTracer] " + path + ": no errors.");
        }
        if (!requiredOk)
        {
            Debug.LogError("[KSPRayTracer] The main shaders have errors; the bundle is not built.");
            throw new System.InvalidOperationException("Errors in KSPRayTracer's main shaders.");
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "KSPRayTracerBundle");
        Directory.CreateDirectory(tempDir);

        AssetBundleBuild build = new AssetBundleBuild { assetBundleName = BundleName, assetNames = Assets };
        AssetBundleManifest manifest = BuildPipeline.BuildAssetBundles(
            tempDir,
            new[] { build },
            BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
            BuildTarget.StandaloneWindows64);

        if (manifest == null)
        {
            Debug.LogError("[KSPRayTracer] The bundle build failed. Check the console for shader errors.");
            throw new System.InvalidOperationException("The KSPRayTracer bundle build failed.");
        }

        // UnityProject6/.. = root folder of the mod
        string projectRoot = Directory.GetParent(Application.dataPath).FullName;
        string outDir = Path.GetFullPath(Path.Combine(projectRoot, "..", "GameData", "KSPRayTracer", "Shaders"));
        Directory.CreateDirectory(outDir);
        string outFile = Path.Combine(outDir, BundleName);
        File.Copy(Path.Combine(tempDir, BundleName), outFile, true);
        Debug.Log("[KSPRayTracer] Bundle ready: " + outFile);
        if (!Application.isBatchMode) EditorUtility.RevealInFinder(outFile);
    }
}
