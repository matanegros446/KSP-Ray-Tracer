using KSPRayTracer.Core;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRayTracer
{
    // Owned by one world camera. Never read whichever camera last changed Unity's global depth.
    public sealed class DeferredInputs
    {
        Camera owner;
        CommandBuffer copy, copyDepth, copyDirect, copyPreLighting, forward;
        Material depthCopy;
        RenderTexture depthAttachment;
        public RenderTexture Albedo, Specular, Normal, Emission, Direct, PreLighting, Depth, Guide;
        /// <summary>true if relief was drawn this frame: Guide holds the smooth normal of those pixels (a = 1).</summary>
        public bool GuideReady { get; private set; }
        int width, height;
        public bool HDR { get; private set; }
        public bool NativeDeferred { get; private set; }
        public bool WetCapture { get; private set; }
        
        public PlanetSurface Planet { get; private set; }
        readonly PlanetPass planetPass = new PlanetPass();
        bool planetOn;
        public bool Ready { get { return copy != null || forward != null; } }

        public bool Prepare(Camera camera)
        {
            bool native = camera.actualRenderingPath == RenderingPath.DeferredShading;
            if (ShaderLoader.CaptureDepth == null || (!native && ShaderLoader.CaptureSurface == null))
            { Release(); return false; }
            int w = camera.pixelWidth, h = camera.pixelHeight;
            Planet = native ? PlanetPass.Current(camera) : null;
            bool planet = Planet != null;
            if (owner == camera && Ready && width == w && height == h && HDR == camera.allowHDR && NativeDeferred == native && WetCapture == Settings.GIWetSurfaces && planetOn == planet)
            { if (!native) CaptureForward(); else RecordMaterials(); if (planet) planetPass.Prepare(Planet); return true; }
            Release(); planetOn = planet; owner = camera; width = w; height = h; HDR = camera.allowHDR; NativeDeferred = native; WetCapture = Settings.GIWetSurfaces;
            Albedo = Target("PT diffuse", RenderTextureFormat.ARGBHalf);
            Specular = Target("PT specular", RenderTextureFormat.ARGBHalf);
            Normal = Target("PT normal", RenderTextureFormat.ARGBHalf);
            Guide = Target("PT smooth normal", RenderTextureFormat.ARGBHalf);
            Emission = Target("PT emission", RenderTextureFormat.ARGBHalf);
            Direct = Target("PT direct lights", RenderTextureFormat.ARGBHalf);
            PreLighting = Target("PT before direct lights", RenderTextureFormat.ARGBHalf);
            Depth = Target("PT depth", RenderTextureFormat.RFloat);
            if (!native)
            {
                depthAttachment = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32); depthAttachment.hideFlags = HideFlags.HideAndDontSave; depthAttachment.Create();
                forward = new CommandBuffer { name = "KSPRayTracer forward materials" };
                forwardTargets = new RenderTargetIdentifier[] { Albedo, Specular, Normal, Depth, Emission };
                nextForwardScan = 0f;
                Graphics.Blit(Texture2D.blackTexture,Direct);Graphics.Blit(Texture2D.blackTexture,PreLighting);
                CaptureForward();
                Log.Info("GI7 forward materials: " + owner.name + " " + w + "x" + h);
                return true;
            }
            depthCopy = new Material(ShaderLoader.CaptureDepth) { hideFlags = HideFlags.HideAndDontSave };
            copy = new CommandBuffer { name = "KSPRayTracer GI5 world-camera materials/emission" };
            RecordMaterials();
            owner.AddCommandBuffer(CameraEvent.AfterGBuffer, copy);
            if (planet) { planetPass.Attach(owner, Specular, Emission, HDR); planetPass.Prepare(Planet); }
            // Reflections execute BEFORE lighting in Unity's deferred path. Isolate
            // actual direct lights by subtracting the buffer captured before lighting.
            copyPreLighting = new CommandBuffer { name = "KSPRayTracer before direct lights" };
            if (WetCapture)
            {
                // EVE (wet surfaces / puddles) darkens the albedo, raises the smoothness and adds ripples to the normal
                // directly in the G-buffer at BeforeReflections, AFTER AfterGBuffer. Albedo, specular and normal are
                // copied again here (BeforeLighting) so the tracer sees the wet ground and the puddles
                // get real traced reflections. Emission keeps the copy from AfterGBuffer
                // (before probe reflections are added to GBuffer3). The mod's physical materials
                // are already drawn into the camera's G-buffer, so they are preserved.
                copyPreLighting.Blit(BuiltinRenderTextureType.GBuffer0, Albedo);
                copyPreLighting.Blit(BuiltinRenderTextureType.GBuffer1, Specular);
                copyPreLighting.Blit(BuiltinRenderTextureType.GBuffer2, Normal);
            }
            else if (planet) copyPreLighting.Blit(BuiltinRenderTextureType.GBuffer1, Specular);
            copyPreLighting.Blit(HDR ? BuiltinRenderTextureType.CameraTarget : BuiltinRenderTextureType.GBuffer3, PreLighting);
            owner.AddCommandBuffer(CameraEvent.BeforeLighting, copyPreLighting);
            copyDirect = new CommandBuffer { name = "KSPRayTracer after direct lights" };
            copyDirect.Blit(HDR ? BuiltinRenderTextureType.CameraTarget : BuiltinRenderTextureType.GBuffer3, Direct);
            owner.AddCommandBuffer(CameraEvent.AfterLighting, copyDirect);
            copyDepth = new CommandBuffer { name = "KSPRayTracer resolved world depth" };
            copyDepth.Blit(BuiltinRenderTextureType.None, Depth, depthCopy, 0);
            owner.AddCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, copyDepth);
            Log.Info("GI7 capture per camera: " + owner.name + " " + w + "x" + h + " / " + owner.actualRenderingPath + " HDR=" + owner.allowHDR + " wet surfaces=" + WetCapture + " ground=" + (planet ? Planet.Name + " (" + Planet.Source + ")" : "unchanged"));
            return true;
        }
        void RecordMaterials()
        {
            copy.Clear();
            copy.Blit(BuiltinRenderTextureType.GBuffer0, Albedo);
            copy.Blit(BuiltinRenderTextureType.GBuffer1, Specular);
            copy.Blit(BuiltinRenderTextureType.GBuffer2, Normal);
            // Before any deferred light: GBuffer3 contains emission, with log encoding in LDR.
            // Built-in targets do not bind _MainTex reliably on a custom Blit in Unity 2019.
            // Copy with Unity's built-in pass; GIComposite decodes LDR logarithmic values.
            copy.Blit(HDR ? BuiltinRenderTextureType.CameraTarget : BuiltinRenderTextureType.GBuffer3, Emission);
            if(MaterialProfiles.AppendOverrides(copy,owner,Albedo,Specular))
            {
                copy.Blit(BuiltinRenderTextureType.GBuffer0,Albedo);
                copy.Blit(BuiltinRenderTextureType.GBuffer1,Specular);
            }
            // PBR module, if it is on: writes color, smoothness and normal into the G-buffer, and the smooth normal separately (Guide)
            GuideReady=Shared.SceneryOn&&Shared.Scenery.Append(copy,owner,Albedo,Specular,Normal,Guide);
            if(GuideReady)
            {
                copy.Blit(BuiltinRenderTextureType.GBuffer0,Albedo);
                copy.Blit(BuiltinRenderTextureType.GBuffer1,Specular);
                copy.Blit(BuiltinRenderTextureType.GBuffer2,Normal);
            }
        }

        // ---------------------------------------------------------------- Forward cameras (main menu, IVA)
        // Copies the materials WITHOUT an auxiliary camera. It used to be a hidden camera with RenderWithShader, and mods that
        // hook themselves to any camera (EVE ScreenSpaceShadows) treated it as one more: Unity notified EVE before
        // drawing (OnPreCull) but never after (OnPostRender), so 2 EVE commands stayed attached to the Sun every frame.
        // After a while in the menu there were thousands, and every camera that saw the Sun at the KSC and in flight paid for them, even with the mod
        // off (2 fps). A CommandBuffer is not a camera: nobody else knows it exists.
        sealed class ForwardSurface { public Material Source, Capture; public int Pass; public float Next; }
        struct ForwardRenderer { public Renderer Renderer; public int SubMeshes; }
        static readonly Dictionary<int, ForwardSurface> forwardSurfaces = new Dictionary<int, ForwardSurface>();
        static readonly List<int> staleSurfaces = new List<int>();
        static readonly List<Material> forwardMaterials = new List<Material>(8);
        static readonly Plane[] forwardFrustum = new Plane[6];
        readonly List<ForwardRenderer> forwardRenderers = new List<ForwardRenderer>();
        RenderTargetIdentifier[] forwardTargets;
        float nextForwardScan;

        static int P(string name) { return Shader.PropertyToID(name); }
        static readonly int ID_MainTex = P("_MainTex"), ID_Emissive = P("_Emissive");
        static readonly int[] SurfaceColors = { P("_Color"), P("_SpecColor"), P("_EmissiveColor"), P("_EmissionColor") };
        static readonly int[] SurfaceFloats = { P("_Shininess"), P("_Glossiness"), P("_Metallic"), P("_Cutoff") };

        void CaptureForward()
        {
            if (forward == null || owner == null) return;
            float now = Time.realtimeSinceStartup;
            if (now >= nextForwardScan) { nextForwardScan = now + 1f; ScanForward(); }

            forward.Clear();
            if (!SystemInfo.usesReversedZBuffer) { forward.SetRenderTarget(Depth); forward.ClearRenderTarget(false, true, Color.white); }
            forward.SetRenderTarget(forwardTargets, depthAttachment);
            // Without reversed Z the Depth color was already left white (far): everything except that is cleared here
            if (SystemInfo.usesReversedZBuffer) forward.ClearRenderTarget(true, true, Color.clear);
            else
            {
                foreach (RenderTexture rt in new[] { Albedo, Specular, Normal, Emission }) { forward.SetRenderTarget(rt); forward.ClearRenderTarget(false, true, Color.clear); }
                forward.SetRenderTarget(forwardTargets, depthAttachment); forward.ClearRenderTarget(true, false, Color.clear);
            }
            forward.SetViewProjectionMatrices(owner.worldToCameraMatrix, owner.projectionMatrix);
            GeometryUtility.CalculateFrustumPlanes(owner, forwardFrustum);
            for (int i = 0; i < forwardRenderers.Count; i++)
            {
                Renderer r = forwardRenderers[i].Renderer;
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy || (owner.cullingMask & (1 << r.gameObject.layer)) == 0 ||
                    !GeometryUtility.TestPlanesAABB(forwardFrustum, r.bounds)) continue;
                r.GetSharedMaterials(forwardMaterials);
                int slots = Mathf.Min(forwardMaterials.Count, forwardRenderers[i].SubMeshes);
                for (int slot = 0; slot < slots; slot++)
                {
                    ForwardSurface surface = Surface(forwardMaterials[slot], now);
                    // The physical preset values go in the renderer's property block, which DrawRenderer honors
                    if (surface != null) forward.DrawRenderer(r, surface.Capture, slot, surface.Pass);
                }
            }
            RenderTexture active = RenderTexture.active;
            Graphics.ExecuteCommandBuffer(forward);
            RenderTexture.active = active;
        }

        void ScanForward()
        {
            forwardRenderers.Clear();
            foreach (Renderer r in Object.FindObjectsOfType<Renderer>())
            {
                Mesh mesh = null;
                SkinnedMeshRenderer skinned = r as SkinnedMeshRenderer;
                if (skinned != null) mesh = skinned.sharedMesh;
                else if (r is MeshRenderer) { MeshFilter filter = r.GetComponent<MeshFilter>(); if (filter != null) mesh = filter.sharedMesh; }
                if (mesh == null || r.GetComponentInParent<Canvas>() != null) continue;
                forwardRenderers.Add(new ForwardRenderer { Renderer = r, SubMeshes = Mathf.Max(1, mesh.subMeshCount) });
            }
            staleSurfaces.Clear();
            foreach (KeyValuePair<int, ForwardSurface> pair in forwardSurfaces) if (pair.Value.Source == null) staleSurfaces.Add(pair.Key);
            foreach (int id in staleSurfaces) { if (forwardSurfaces[id].Capture != null) Object.Destroy(forwardSurfaces[id].Capture); forwardSurfaces.Remove(id); }
        }

        /// <summary>Capture material with the original's textures and colors. null = not an opaque surface.</summary>
        static ForwardSurface Surface(Material source, float now)
        {
            if (source == null || source.shader == null) return null;
            int id = source.GetInstanceID();
            ForwardSurface s;
            if (!forwardSurfaces.TryGetValue(id, out s)) { s = new ForwardSurface { Source = source }; forwardSurfaces[id] = s; }
            if (now >= s.Next)
            {
                s.Next = now + 1f;   // blinking lights, variants: re-read once per second
                string type = source.GetTag("RenderType", false, "");
                // Pass 1 = cutout (leaves, fences). A bundle older than 1.2 doesn't have it: those stay as KSP drew them
                s.Pass = type == "Opaque" ? 0 : type == "TransparentCutout" ? 1 : -1;
                if (s.Pass >= 0)
                {
                    if (s.Capture == null) s.Capture = new Material(ShaderLoader.CaptureSurface) { hideFlags = HideFlags.HideAndDontSave };
                    if (s.Pass >= s.Capture.passCount) s.Pass = -1;
                    CopyTexture(source, s.Capture, ID_MainTex); CopyTexture(source, s.Capture, ID_Emissive);
                    foreach (int p in SurfaceColors) if (source.HasProperty(p)) s.Capture.SetColor(p, source.GetColor(p));
                    foreach (int p in SurfaceFloats) if (source.HasProperty(p)) s.Capture.SetFloat(p, source.GetFloat(p));
                }
            }
            return s.Pass >= 0 ? s : null;
        }

        static void CopyTexture(Material from, Material to, int id)
        {
            if (!from.HasProperty(id)) return;
            to.SetTexture(id, from.GetTexture(id)); to.SetTextureScale(id, from.GetTextureScale(id)); to.SetTextureOffset(id, from.GetTextureOffset(id));
        }

        RenderTexture Target(string name, RenderTextureFormat format)
        {
            RenderTexture rt = new RenderTexture(width, height, 0, format, RenderTextureReadWrite.Linear);
            rt.name = name; rt.filterMode = FilterMode.Point; rt.wrapMode = TextureWrapMode.Clamp;
            rt.hideFlags = HideFlags.HideAndDontSave;
            if (!rt.Create()) throw new System.Exception("Could not create " + name + " " + width + "x" + height);
            return rt;
        }

        public void Release()
        {
            if (forward != null) forward.Release(); forward = null;
            forwardRenderers.Clear();
            planetPass.Release();
            Kill(ref depthAttachment);
            if (owner != null && copy != null) owner.RemoveCommandBuffer(CameraEvent.AfterGBuffer, copy);
            if (owner != null && copyDepth != null) owner.RemoveCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, copyDepth);
            if (copyDepth != null) copyDepth.Release(); copyDepth = null;
            if (owner != null && copyDirect != null) owner.RemoveCommandBuffer(CameraEvent.AfterLighting, copyDirect);
            if (copyDirect != null) copyDirect.Release(); copyDirect = null;
            if (owner != null && copyPreLighting != null) owner.RemoveCommandBuffer(CameraEvent.BeforeLighting, copyPreLighting);
            if (copyPreLighting != null) copyPreLighting.Release(); copyPreLighting = null;
            if (copy != null) copy.Release(); copy = null; owner = null;
            if (depthCopy != null) Object.Destroy(depthCopy); depthCopy = null;
            Kill(ref Albedo); Kill(ref Specular); Kill(ref Normal); Kill(ref Emission); Kill(ref Direct); Kill(ref PreLighting); Kill(ref Depth); Kill(ref Guide); GuideReady = false;
        }
        static void Kill(ref RenderTexture rt)
        {
            if (rt == null) return; rt.Release(); Object.Destroy(rt); rt = null;
        }
    }
}
