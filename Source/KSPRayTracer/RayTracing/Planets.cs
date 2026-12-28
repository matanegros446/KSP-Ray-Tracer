using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRayTracer
{
    /// <summary>
    
    
    /// </summary>
    public sealed class PlanetSurface
    {
        public string Name;
        public readonly Vector4[] Ground = new Vector4[4];   // low, mid, high, steep: head-on reflectance (rgb), smoothness (a)
        public readonly Vector4[] Light = new Vector4[4];    // own light, linear
        static readonly string[] Layers = { "Low", "Mid", "High", "Steep" };
        public Vector4 Blend = new Vector4(-1e6f, -1e6f + 1f, 1e6f, 1e6f + 1f);
        public Vector4 Slope = new Vector4(8f, 0.6f, 3f, 0.2f);
        public string Source;
        
        public bool Edited;

        static Dictionary<string, PlanetSurface> all;
        static ConfigNode fallback;

        public static int Count { get { Load(); return all.Count; } }

        public static PlanetSurface For(CelestialBody body)
        {
            if (body == null) return null;
            Load();
            PlanetSurface s;
            if (all.TryGetValue(body.bodyName, out s)) return s;
            
            s = Build(body.bodyName, null);
            all[body.bodyName] = s;
            return s;
        }

        static void Load()
        {
            if (all != null) return;
            all = new Dictionary<string, PlanetSurface>();
            foreach (ConfigNode node in GameDatabase.Instance.GetConfigNodes("KSPRT_PLANET"))
            {
                string name = node.GetValue("name");
                if (string.IsNullOrEmpty(name)) { Log.Warn("Found a KSPRT_PLANET without a name: ignored."); continue; }
                name = name.Trim();
                if (name == "Default") { fallback = node; continue; }
                try { all[name] = Build(name, node); }
                catch (Exception e) { Log.Warn("KSPRT_PLANET " + name + ": " + e.Message); }
            }
            LoadEdited();
            Log.Info("Ground reflection: " + all.Count + " planets with their own values.");
        }
        
        public static string EditedPath { get { return System.IO.Path.Combine(KSPUtil.ApplicationRootPath, "GameData/KSPRayTracer/PluginData/PlanetsEdited.cfg"); } }

        static void LoadEdited()
        {
            try
            {
                ConfigNode root = System.IO.File.Exists(EditedPath) ? ConfigNode.Load(EditedPath) : null;
                if (root == null) return;
                foreach (ConfigNode node in root.GetNodes("KSPRT_PLANET"))
                {
                    string name = node.GetValue("name");
                    if (string.IsNullOrEmpty(name)) continue;
                    PlanetSurface s = Build(name.Trim(), node);
                    s.Edited = true; all[s.Name] = s;
                }
            }
            catch (Exception e) { Log.Warn("Could not read PlanetsEdited.cfg: " + e.Message); }
        }
        
        public static void Restore(string name)
        {
            Load();
            ConfigNode original = null;
            foreach (ConfigNode node in GameDatabase.Instance.GetConfigNodes("KSPRT_PLANET")) if (node.GetValue("name") == name) original = node;
            all[name] = Build(name, original);
        }

        public static string ExportEdited()
        {
            Load();
            var text = new System.Text.StringBuilder();
            foreach (PlanetSurface s in all.Values) if (s.Edited) s.Write(text);
            CloudMaterial.WriteEdited(text);
            return text.ToString();
        }

        void Write(System.Text.StringBuilder t)
        {
            t.Append("KSPRT_PLANET\n{\n\tname = ").Append(Name).Append('\n');
            for (int i = 0; i < 4; i++) t.Append('\t').Append(Layers[i]).Append(" = ").Append(N(Ground[i].w)).Append(", ").Append(N(Ground[i].x)).Append('\n');
            for (int i = 0; i < 4; i++)
            {
                Vector4 l = Light[i]; float k = Mathf.Max(l.x, Mathf.Max(l.y, l.z));
                if (k > 0f) t.Append('\t').Append(Layers[i]).Append("Light = ").Append(N(l.x / k)).Append(", ").Append(N(l.y / k)).Append(", ").Append(N(l.z / k)).Append(", ").Append(N(k)).Append('\n');
            }
            t.Append("\tLowMid = ").Append(N(Blend.x)).Append(", ").Append(N(Blend.y)).Append("\n\tMidHigh = ").Append(N(Blend.z)).Append(", ").Append(N(Blend.w)).Append('\n');
            t.Append("\tTexture = ").Append(N(Slope.w)).Append("\n}\n");
        }

        static string N(float v) { return v.ToString("0.####", CultureInfo.InvariantCulture); }
        
        public string Under(Vessel v, string[] names)
        {
            if (v == null || v.mainBody == null || v.mainBody.bodyName != Name || v.terrainNormal.sqrMagnitude < 0.5f) return null;
            Vector3 up = ((Vector3)(v.GetWorldPos3D() - v.mainBody.position)).normalized;
            float altitude = (float)v.terrainAltitude;
            float level = Mathf.Pow(Mathf.Max(Mathf.Clamp01(Vector3.Dot(v.terrainNormal.normalized, up)), 1e-3f), Slope.x);
            level = Mathf.Clamp01((level - Slope.y) * Slope.z + Slope.y);
            float a = Between(Blend.x, Blend.y, altitude), b = Between(Blend.z, Blend.w, altitude);
            float[] w = { (1f - a) * (1f - b) * level, a * (1f - b) * level, b * level, 1f - level };
            int most = 0;
            for (int i = 1; i < 4; i++) if (w[i] > w[most]) most = i;
            return names[most] + " (" + (w[most] * 100f).ToString("0") + " %)";
        }

        static float Between(float a, float b, float x) { float d = b - a; return d < 1e-3f ? (x >= a ? 1f : 0f) : Mathf.Clamp01((x - a) / d); }
        
        readonly Vector4[] shown = new Vector4[4];
        internal Vector4[] LightNow
        {
            get
            {
                if (PlanetEditor.Blink < 0 || PlanetEditor.BlinkPlanet != Name) return Light;
                for (int i = 0; i < 4; i++) shown[i] = Light[i];
                if (Mathf.Repeat(Time.realtimeSinceStartup, 1f) < 0.5f) shown[PlanetEditor.Blink] = new Vector4(1.2f, 0.1f, 1f, 0f);
                return shown;
            }
        }

        static ConfigNode ParallaxOf(string body)
        {
            foreach (ConfigNode terrain in GameDatabase.Instance.GetConfigNodes("ParallaxTerrain"))
                foreach (ConfigNode b in terrain.GetNodes("Body"))
                    if (b.GetValue("name") == body) return b.GetNode("ShaderProperties");
            return null;
        }

        static PlanetSurface Build(string name, ConfigNode node)
        {
            var s = new PlanetSurface { Name = name };
            ConfigNode parallax = ParallaxOf(name);
            
            Vector2 ground = Pair(fallback, "Mid", new Vector2(0.18f, 0.04f));
            if (parallax != null) ground.x = Mathf.Clamp(Mathf.Log(Mathf.Max(Number(parallax, "_SpecularPower", 5f), 1f), 2f) / 11f, 0.05f, 0.65f);
            Vector2 mid = Pair(node, "Mid", ground);
            s.Ground[0] = Surface(Pair(node, "Low", mid));
            s.Ground[1] = Surface(mid);
            s.Ground[2] = Surface(Pair(node, "High", mid));
            s.Ground[3] = Surface(Pair(node, "Steep", new Vector2(mid.x * 0.8f, mid.y)));
            for (int i = 0; i < 4; i++) s.Light[i] = Glow(node, Layers[i] + "Light");
            if (parallax != null)
            {
                s.Blend = new Vector4(Number(parallax, "_LowMidBlendStart", s.Blend.x), Number(parallax, "_LowMidBlendEnd", s.Blend.y),
                    Number(parallax, "_MidHighBlendStart", s.Blend.z), Number(parallax, "_MidHighBlendEnd", s.Blend.w));
                s.Slope = new Vector4(Number(parallax, "_SteepPower", s.Slope.x), Number(parallax, "_SteepMidpoint", s.Slope.y), Number(parallax, "_SteepContrast", s.Slope.z), s.Slope.w);
            }
            if (node != null)
            {
                Vector2 lowMid = Pair(node, "LowMid", new Vector2(s.Blend.x, s.Blend.y)), midHigh = Pair(node, "MidHigh", new Vector2(s.Blend.z, s.Blend.w));
                s.Blend = new Vector4(lowMid.x, lowMid.y, midHigh.x, midHigh.y);
                s.Slope.w = Mathf.Clamp01(Number(node, "Texture", s.Slope.w));
            }
            s.Source = (node != null ? "own" : "automatic") + (parallax != null ? " + Parallax blends" : "");
            return s;
        }

        static Vector4 Surface(Vector2 v) { float f = Mathf.Clamp01(v.y); return new Vector4(f, f, f, Mathf.Clamp01(v.x)); }
        
        internal static Vector4 Glow(ConfigNode n, string key)
        {
            string v = n != null ? n.GetValue(key) : null;
            if (v == null) return Vector4.zero;
            string[] parts = v.Split(','); var c = new float[4]; c[3] = 1f;
            for (int i = 0; i < Mathf.Min(4, parts.Length); i++)
                if (!float.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out c[i])) return Vector4.zero;
            float k = Mathf.Clamp(c[3], 0f, 100f);
            return new Vector4(Mathf.Max(0f, c[0]) * k, Mathf.Max(0f, c[1]) * k, Mathf.Max(0f, c[2]) * k, 0f);
        }

        internal static float Number(ConfigNode n, string key, float otherwise)
        {
            string v = n != null ? n.GetValue(key) : null; float r;
            return v != null && float.TryParse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out r) ? r : otherwise;
        }
        
        static Vector2 Pair(ConfigNode n, string key, Vector2 otherwise)
        {
            string v = n != null ? n.GetValue(key) : null;
            if (v == null) return otherwise;
            string[] parts = v.Split(','); float a, b;
            if (!float.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out a)) return otherwise;
            if (parts.Length < 2 || !float.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out b)) b = otherwise.y;
            return new Vector2(a, b);
        }
    }
    
    public sealed class PlanetPass
    {
        static int P(string n) { return Shader.PropertyToID(n); }
        static readonly int ID_Depth = P("_PlanetDepth"), ID_Dry = P("_PlanetDry"), ID_Now = P("_PlanetNow"), ID_Normal = P("_PlanetNormal"), ID_InvVP = P("_PlanetInvVP"),
            ID_Center = P("_PlanetCenter"), ID_Screen = P("_PlanetScreen"), ID_Ground = P("_PlanetGround"), ID_Light = P("_PlanetLight"), ID_HDR = P("_PlanetHDR"), ID_LightSrc = P("_LightSrc"), ID_LightDst = P("_LightDst"),
            ID_Blend = P("_PlanetBlend"), ID_Slope = P("_PlanetSlope"), ID_Temp = P("_KSPRTPlanetNow"), ID_TempNormal = P("_KSPRTPlanetNormal");

        Camera owner;
        CommandBuffer buffer;
        Material material;
        static Mesh quad;
        
        public static PlanetSurface Current(Camera cam)
        {
            if (!Settings.PlanetSurfaces || ShaderLoader.PlanetSurface == null || !KSPRayTracer.Core.SceneLights.IsLocalWorld(cam) || HighLogic.LoadedScene == GameScenes.EDITOR) return null;
            CelestialBody body = FlightGlobals.fetch != null ? FlightGlobals.currentMainBody : null;
            return body != null && body.pqsController != null ? PlanetSurface.For(body) : null;
        }
        
        public static void SetForRays(ComputeShader cs, PlanetSurface s, Vector3d cameraPosition)
        {
            CelestialBody body = s != null ? FlightGlobals.currentMainBody : null;
            if (body == null) { cs.SetVector(ID_Center, Vector4.zero); return; }
            Vector3 center = (Vector3)(body.position - cameraPosition);
            cs.SetVector(ID_Center, new Vector4(center.x, center.y, center.z, (float)body.Radius));
            cs.SetVectorArray(ID_Ground, s.Ground); cs.SetVectorArray(ID_Light, s.LightNow);
            cs.SetVector(ID_Blend, s.Blend); cs.SetVector(ID_Slope, s.Slope);
        }
        
        public void Attach(Camera cam, RenderTexture dry, RenderTexture emission, bool hdr)
        {
            if (owner != null || ShaderLoader.PlanetSurface == null) return;
            if (quad == null) quad = Resources.GetBuiltinResource<Mesh>("Quad.fbx");
            owner = cam;
            material = new Material(ShaderLoader.PlanetSurface) { hideFlags = HideFlags.HideAndDontSave };
            material.SetTexture(ID_Dry, dry);
            
            material.SetFloat(ID_HDR, hdr ? 1f : 0f);
            material.SetFloat(ID_LightSrc, (float)(hdr ? BlendMode.One : BlendMode.DstColor));
            material.SetFloat(ID_LightDst, (float)(hdr ? BlendMode.One : BlendMode.Zero));
            BuiltinRenderTextureType light = hdr ? BuiltinRenderTextureType.CameraTarget : BuiltinRenderTextureType.GBuffer3;
            buffer = new CommandBuffer { name = "KSPRayTracer planet surface" };
            buffer.GetTemporaryRT(ID_Temp, -1, -1, 0, FilterMode.Point, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            buffer.GetTemporaryRT(ID_TempNormal, -1, -1, 0, FilterMode.Point, RenderTextureFormat.ARGB2101010, RenderTextureReadWrite.Linear);
            buffer.Blit(BuiltinRenderTextureType.GBuffer1, ID_Temp);
            buffer.Blit(BuiltinRenderTextureType.GBuffer2, ID_TempNormal);
            buffer.SetGlobalTexture(ID_Now, ID_Temp);
            buffer.SetGlobalTexture(ID_Normal, ID_TempNormal);
            buffer.SetGlobalTexture(ID_Depth, BuiltinRenderTextureType.ResolvedDepth);
            buffer.SetRenderTarget(new RenderTargetIdentifier[] { BuiltinRenderTextureType.GBuffer1, light }, BuiltinRenderTextureType.CameraTarget);
            buffer.DrawMesh(quad, Matrix4x4.identity, material, 0, 0);
            buffer.Blit(light, emission);   // the tracer had already copied the own light: now with the ground's
            buffer.ReleaseTemporaryRT(ID_Temp);
            buffer.ReleaseTemporaryRT(ID_TempNormal);
            owner.AddCommandBuffer(CameraEvent.BeforeReflections, buffer);
        }
        
        public void Prepare(PlanetSurface s)
        {
            if (material == null) return;
            CelestialBody body = FlightGlobals.currentMainBody;
            Matrix4x4 view = owner.worldToCameraMatrix;
            view.m03 = 0f; view.m13 = 0f; view.m23 = 0f;
            Matrix4x4 vp = GL.GetGPUProjectionMatrix(owner.projectionMatrix, false) * view;
            Vector3 center = (Vector3)(body.position - (Vector3d)owner.transform.position);
            material.SetMatrix(ID_InvVP, vp.inverse);
            material.SetVector(ID_Center, new Vector4(center.x, center.y, center.z, (float)body.Radius));
            material.SetVector(ID_Screen, new Vector4(1f / owner.pixelWidth, 1f / owner.pixelHeight, SystemInfo.usesReversedZBuffer ? 1f : 0f, Settings.FlipY ? 1f : 0f));
            material.SetVectorArray(ID_Ground, s.Ground); material.SetVectorArray(ID_Light, s.LightNow);
            material.SetVector(ID_Blend, s.Blend); material.SetVector(ID_Slope, s.Slope);
        }

        public void Release()
        {
            if (owner != null && buffer != null) owner.RemoveCommandBuffer(CameraEvent.BeforeReflections, buffer);
            if (buffer != null) buffer.Release();
            if (material != null) UnityEngine.Object.Destroy(material);
            owner = null; buffer = null; material = null;
        }
    }
}
