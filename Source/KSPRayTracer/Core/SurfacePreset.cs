using UnityEngine;
namespace KSPRayTracer.Core
{
    public sealed class SurfacePreset
    {
        public string Name, Label;
        public Color Specular = new Color(.04f,.04f,.04f,1);
        public float Smoothness = .3f, Metallic;
        // KSC buildings and floors: which catalog material it is (KSCCatalog.cfg) and how deep its texture's joints go.
        // If the texture has a map in PluginData\KSC, the map rules texel by texel and KscMaterial is only the fallback.
        public string KscMaterial;
        public float Relief = .015f;
        public bool Grass = true;          // separate grass by color
        public Vector2 UvTiles;            // how many times the material fits in one repeat of KSP's texture (0 = measured in meters)
        public bool KeepTexture;           // keeps KSP's drawing and the material only adds relief and reflectance
        public bool HasDetail { get { return !string.IsNullOrEmpty(KscMaterial); } }
        public SurfacePreset Copy() { return (SurfacePreset)MemberwiseClone(); }
        public float Reflectance { get { return Mathf.Max(Specular.r, Mathf.Max(Specular.g, Specular.b)); } }
        public bool RequiresPbrOverride { get { return Metallic > .01f || Smoothness > .45f || Reflectance > .3f; } }
        public float LegacyShininess
        {
            get
            {
                Color legacy = Specular * Mathf.PI;
                float magnitude = Mathf.Sqrt(new Vector3(Mathf.Clamp01(legacy.r),Mathf.Clamp01(legacy.g),Mathf.Clamp01(legacy.b)).magnitude);
                return Mathf.Clamp(Mathf.Pow(Smoothness / Mathf.Max(magnitude,.001f),1f/.215f),.00001f,1f);
            }
        }
    }
    public static class ReflectionPolicy
    {
        // Reflections remain glossy through the environment even when detailed rays stop.
        public static float DetailedWeight(float distance, float smoothness, int quality)
        {
            float end = quality == 2 ? 160f : quality == 1 ? 90f : 45f;
            return (1f-Mathf.SmoothStep(0,1,Mathf.InverseLerp(end*.35f,end,distance))) * Mathf.SmoothStep(0,1,Mathf.InverseLerp(.3f,.6f,smoothness));
        }
    }
}
