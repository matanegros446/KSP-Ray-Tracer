using KSPRayTracer.Core;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;

namespace KSPRayTracer
{
    /// <summary>
    /// Real-time traced scene (vessels, terrain, water, buildings, textures, materials), live:
    ///  - The BLASes are cached per mesh and built little by little (a triangle budget per frame),
    ///    so there are no stutters when the terrain subdivides or a vessel appears.
    ///  - Terrain quads are rebuilt in the same Mesh object, so the change is detected by
    ///    vertex count + box; the old data becomes garbage and is compacted when there is too much.
    ///  - Instances, materials and TLAS are redone every frame (they are cheap).
    ///
    /// Two ways of storing the geometry:
    ///  - BVH (Direct3D 11, or hardware RT off): each mesh has its own software BLAS (SAH) and there is one TLAS.
    ///  - Flat (hardware RT): the RT cores already have their own structure (RTAS), so for each mesh only
    ///    triangles and attributes are stored in the original order. No BVH is built on the CPU: the hardware
    ///    hit (submesh, triangle) points straight to its row. Switching between them empties the store and rebuilds it.
    /// </summary>
    public class RealtimeScene : IDisposable
    {
        const int LayerLocalScenery = 15;
        public const int TextureResolution = 256;
        const int TexSize = TextureResolution;
        const int MaxTextures = 128;
        const int MaxTotalTris = 6000000;
        const int MaxTrisPerMesh = 600000;
        const float SceneryRefresh = 5f;

        class Blas
        {
            public bool valid;
            public int nodeOffset, triOffset, triCount, subCount, vertexCount;
            public int remapOffset, remapSub;   // first triangle of each submesh (hardware hit, see GpuHWInst)
            public Vector3 bc, be;   // box signature to detect meshes rebuilt in the same object
            public int variant;      // terrain quads: PQ.edgeState (KSP changes mesh.triangles without touching vertices or box)
        }

        class VesselEntry
        {
            public readonly List<Renderer> renderers = new List<Renderer>();
            public readonly List<MeshFilter> filters = new List<MeshFilter>();
            public bool dirty = true;
            public float nextRefresh;
        }

        // Persistent BLAS store
        readonly List<GpuNode> nodes = new List<GpuNode>(1 << 18);
        readonly List<GpuTri> tris = new List<GpuTri>(1 << 18);
        readonly List<GpuTriAttr> attrs = new List<GpuTriAttr>(1 << 18);
        readonly Dictionary<int, Blas> blasCache = new Dictionary<int, Blas>();
        int uploadedNodes, uploadedTris;
        // Per mesh: start of each submesh in the original order (the hardware RT shader uses it in the flat layout).
        readonly List<int> remap = new List<int>(1 << 18);
        bool flatStore;   // true: flat store for hardware RT (no software BVH)
        int uploadedRemap;
        bool fullUpload = true;
        int garbageTris;

        // Textures
        readonly Dictionary<int, int> texSlices = new Dictionary<int, int>();
        readonly List<Texture> textures = new List<Texture>();
        bool texturesDirty = true;
        public RenderTexture AlbedoArray;

        // Materials (cached per Material) and per-frame data
        readonly Dictionary<int, GpuMaterial> matCache = new Dictionary<int, GpuMaterial>();
        readonly List<GpuMaterial> materials = new List<GpuMaterial>(4096);
        GpuInstance[] instances = new GpuInstance[1024];
        GpuInstance[] sorted = new GpuInstance[1024];
        Vector3[] instMin = new Vector3[1024], instMax = new Vector3[1024], instCent = new Vector3[1024];
        int[] order = new int[1024];
        int[] instSlot = new int[1024];               // RTAS slot of each instance (-1: no hardware or stale BLAS)
        GpuHWInst[] instHW = new GpuHWInst[1024];
        GpuHWInst[] hwMap = new GpuHWInst[1024];      // per slot, what the shader reads in _HWInst
        readonly List<GpuNode> tlas = new List<GpuNode>(2048);
        int count;

        // Sources
        readonly Dictionary<Vessel, VesselEntry> vessels = new Dictionary<Vessel, VesselEntry>();
        readonly List<Vessel> stale = new List<Vessel>();
        readonly List<MeshRenderer> scenery = new List<MeshRenderer>();
        readonly List<MeshFilter> sceneryFilters = new List<MeshFilter>();
        float nextSceneryScan;
        readonly List<PQ> quadStack = new List<PQ>(256);
        readonly HashSet<int> seen = new HashSet<int>();

        // Build temporaries (main thread)
        readonly List<int> triScratch = new List<int>(4096);

        public ComputeBuffer NodeBuffer, TriBuffer, AttrBuffer, MaterialBuffer, InstanceBuffer, TlasBuffer;
        public ComputeBuffer RemapBuffer, HWInstBuffer;   // only used by the hardware RT variant
        public int HWSlotCount { get; private set; }
        /// <summary>true if the geometry is stored without a BVH (only useful to the hardware RT shader).</summary>
        public bool FlatStore { get { return flatStore; } }
        public string StoreModeName { get { return flatStore ? "no BVH on CPU (RT cores)" : "software BVH"; } }

        public int InstanceCount { get { return count; } }
        public int TriangleCount { get { return tris.Count - garbageTris; } }
        public int PendingBuilds { get; private set; }
        public int TextureCount { get { return textures.Count; } }

        Vector3 cam;
        Camera ownerCamera;
        bool genericScene;
        readonly List<Renderer> genericRenderers = new List<Renderer>();
        readonly Dictionary<SkinnedMeshRenderer, Mesh> bakedMeshes = new Dictionary<SkinnedMeshRenderer, Mesh>();
        float nextGenericScan, nextSkinBake;
        public void SetCamera(Camera camera) { ownerCamera = camera; genericScene = !SceneLights.IsLocalWorld(camera); }
        int budget;
        bool resetThisFrame;

        public void MarkDirty(Vessel v)
        {
            VesselEntry e;
            if (v != null && vessels.TryGetValue(v, out e)) e.dirty = true;
        }

        public void Update(Vector3d camPos, float rangeM)
        {
            cam = camPos;
            budget = Settings.GIBuildBudget;
            resetThisFrame = false;
            bool wantFlat = HW != null;
            if (wantFlat != flatStore)
            {
                // Hardware RT turned on or off: what is stored has the wrong layout for the other shader
                ResetStore();
                flatStore = wantFlat;
                Log.Info(BuildInfo.Label + " traced scene: " + StoreModeName + ".");
            }
            CollectFinishedJobs();
            PendingBuilds = 0;
            count = 0;
            materials.Clear();
            seen.Clear();
            float r2 = rangeM * rangeM;
            float now = Time.realtimeSinceStartup;

            bool flight = !genericScene && HighLogic.LoadedSceneIsFlight && FlightGlobals.fetch != null;
            bool editor = !genericScene && HighLogic.LoadedScene == GameScenes.EDITOR;
            if (genericScene) AddCameraGeometry(rangeM, now);

            // --- Vessel under construction (VAB/SPH) ---
            if (editor) AddEditorShip(now);

            // --- Vessels ---
            List<Vessel> loaded = flight ? FlightGlobals.VesselsLoaded : emptyVessels;
            for (int vi = 0; vi < loaded.Count; vi++)
            {
                Vessel v = loaded[vi];
                if (v == null || !v.loaded || v.state == Vessel.State.DEAD) continue;
                float reach = rangeM + v.vesselSize.magnitude;
                if ((v.transform.position - cam).sqrMagnitude > reach * reach) continue;
                VesselEntry e;
                if (!vessels.TryGetValue(v, out e)) { e = new VesselEntry(); vessels[v] = e; }
                if (e.dirty || now >= e.nextRefresh) { CollectVessel(v, e); e.dirty = false; e.nextRefresh = now + 5f; }
                for (int i = 0; i < e.renderers.Count; i++)
                {
                    Renderer rr = e.renderers[i];
                    MeshFilter mf = e.filters[i];
                    if (rr == null || mf == null) { e.dirty = true; continue; }
                    if (!rr.enabled || !rr.gameObject.activeInHierarchy) continue;
                    Add(rr, mf.sharedMesh, rr.transform.localToWorldMatrix, rr.bounds, SceneTypes.KindStandard, SceneTypes.CatVessel);
                }
            }
            stale.Clear();
            foreach (Vessel v in vessels.Keys) if (v == null || !v.loaded) stale.Add(v);
            for (int i = 0; i < stale.Count; i++) vessels.Remove(stale[i]);

            // --- Terrain and ocean: visible leaves of the quad tree (flight and Space Center) ---
            CelestialBody body = !genericScene && !editor && FlightGlobals.fetch != null ? FlightGlobals.currentMainBody : null;
            if (body != null && body.pqsController != null)
            {
                AddSphere(body.pqsController, false, r2);
                PQS[] children = body.pqsController.ChildSpheres;
                if (children != null)
                    for (int i = 0; i < children.Length; i++)
                        if (children[i] != null) AddSphere(children[i], true, r2);
            }

            // --- Buildings (Local Scenery layer) ---
            if (now >= nextSceneryScan)
            {
                nextSceneryScan = now + SceneryRefresh;
                scenery.Clear();
                sceneryFilters.Clear();
                MeshRenderer[] all = UnityEngine.Object.FindObjectsOfType<MeshRenderer>();
                for (int i = 0; i < all.Length; i++)
                {
                    MeshRenderer mr = all[i];
                    if (mr == null) continue;
                    int layer = mr.gameObject.layer;
                    // In the hangars the building is on the Default layer together with the parts: parts are excluded
                    bool okLayer = layer == LayerLocalScenery || (editor && (layer == 0 || layer == 16));
                    if (genericScene || !okLayer || mr.GetComponent<PQ>() != null) continue;
                    if (editor && mr.GetComponentInParent<Part>() != null) continue;
                    if (!StaticFilter(mr)) continue;
                    // The MeshFilter is looked up once per scan, not every frame
                    MeshFilter mf = mr.GetComponent<MeshFilter>();
                    if (mf == null) continue;
                    scenery.Add(mr);
                    sceneryFilters.Add(mf);
                }
            }
            for (int i = 0; i < scenery.Count; i++)
            {
                MeshRenderer mr = scenery[i];
                MeshFilter mf = sceneryFilters[i];
                if (mr == null || mf == null || !mr.enabled || !mr.gameObject.activeInHierarchy) continue;
                Bounds sb = mr.bounds;
                float d2 = sb.SqrDistance(cam);
                if (d2 > r2 || Shared.TooSmall(sb, d2)) continue;
                Add(mr, mf.sharedMesh, mr.transform.localToWorldMatrix, sb, SceneTypes.KindStandard, SceneTypes.CatScenery);
            }

            // --- Compaction when there is too much garbage from rebuilt quads ---
            if (garbageTris > 1000000 && garbageTris > tris.Count / 2) ResetStore();
            if (resetThisFrame) count = 0;   // this frame's instances point to data that no longer exists

            // --- TLAS (only for the software BVH; the RT cores have their own) ---
            if (flatStore)
            {
                tlas.Clear();
                tlas.Add(EmptyNode);   // a node no ray can hit: the software shader sees nothing
                for (int i = 0; i < count; i++) { order[i] = i; sorted[i] = instances[i]; }
            }
            else
            {
                BVHBuilder.Build(instMin, instMax, instCent, count, 2, tlas, order);
                for (int i = 0; i < count; i++) sorted[i] = instances[order[i]];
            }
            if (HW != null) BuildHWMap();

            if (texturesDirty) BuildTextureArray();
            Upload();
        }

        static readonly List<Vessel> emptyVessels = new List<Vessel>();
        static readonly GpuNode EmptyNode = new GpuNode { bmin = new Vector3(1e30f, 1e30f, 1e30f), bmax = new Vector3(-1e30f, -1e30f, -1e30f), leftFirst = 0, count = 0 };
        void AddCameraGeometry(float range, float now)
        {
            if (ownerCamera == null) return;
            if (now >= nextGenericScan)
            {
                nextGenericScan = now + 2f; genericRenderers.Clear();
                foreach (Renderer renderer in UnityEngine.Object.FindObjectsOfType<Renderer>())
                {
                    if (!(renderer is MeshRenderer) && !(renderer is SkinnedMeshRenderer)) continue;
                    if ((ownerCamera.cullingMask & (1 << renderer.gameObject.layer)) == 0) continue;
                    if (renderer.gameObject.GetComponent<Canvas>() != null || renderer.GetComponentInParent<Canvas>() != null) continue;
                    Material material = renderer.sharedMaterial;
                    if (material == null || material.renderQueue > 2450) continue;
                    string shader = material.shader != null ? material.shader.name : "";
                    if (shader.IndexOf("Invisible", StringComparison.OrdinalIgnoreCase) >= 0 || shader.IndexOf("DepthMask", StringComparison.OrdinalIgnoreCase) >= 0 || shader.IndexOf("Skybox", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    genericRenderers.Add(renderer);
                }
            }
            bool bake = now >= nextSkinBake;
            if (bake) nextSkinBake = now + .2f;
            foreach (Renderer renderer in genericRenderers)
            {
                if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                Bounds rb = renderer.bounds;
                if (rb.SqrDistance(cam) > range * range) continue;
                Mesh mesh = null;
                SkinnedMeshRenderer skin = renderer as SkinnedMeshRenderer;
                if (skin != null)
                {
                    if (!bakedMeshes.TryGetValue(skin, out mesh)) { mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave }; bakedMeshes[skin] = mesh; skin.BakeMesh(mesh); }
                    else if (bake) skin.BakeMesh(mesh);
                }
                else { MeshFilter filter = renderer.GetComponent<MeshFilter>(); if (filter != null) mesh = filter.sharedMesh; }
                Add(renderer, mesh, renderer.transform.localToWorldMatrix, rb, SceneTypes.KindStandard, SceneTypes.CatScenery);
            }
        }
        readonly List<Renderer> editorRenderers = new List<Renderer>();
        readonly List<MeshFilter> editorFilters = new List<MeshFilter>();
        readonly List<Part> editorParts = new List<Part>();
        float nextEditorScan;

        /// <summary>Parts of the editor vessel plus the part being dragged (and its children).</summary>
        void AddEditorShip(float now)
        {
            if (now >= nextEditorScan)
            {
                nextEditorScan = now + 0.5f;
                editorRenderers.Clear();
                editorFilters.Clear();
                editorParts.Clear();
                EditorLogic ed = EditorLogic.fetch;
                if (ed != null && ed.ship != null && ed.ship.parts != null) editorParts.AddRange(ed.ship.parts);
                Part sel = EditorLogic.SelectedPart;
                if (sel != null) CollectTree(sel, editorParts);
                for (int pi = 0; pi < editorParts.Count; pi++)
                {
                    Part p = editorParts[pi];
                    if (p == null) continue;
                    List<MeshFilter> fs = p.FindModelComponents<MeshFilter>();
                    for (int i = 0; i < fs.Count; i++)
                    {
                        MeshFilter mf = fs[i];
                        if (mf == null) continue;
                        MeshRenderer mr = mf.GetComponent<MeshRenderer>();
                        if (mr == null || !StaticFilter(mr)) continue;
                        editorRenderers.Add(mr);
                        editorFilters.Add(mf);
                    }
                }
            }
            for (int i = 0; i < editorRenderers.Count; i++)
            {
                Renderer rr = editorRenderers[i];
                MeshFilter mf = editorFilters[i];
                if (rr == null || mf == null || !rr.enabled || !rr.gameObject.activeInHierarchy) continue;
                Add(rr, mf.sharedMesh, rr.transform.localToWorldMatrix, rr.bounds, SceneTypes.KindStandard, SceneTypes.CatVessel);
            }
        }

        static void CollectTree(Part p, List<Part> into)
        {
            if (p == null || into.Contains(p)) return;
            into.Add(p);
            if (p.children == null) return;
            for (int i = 0; i < p.children.Count; i++) CollectTree(p.children[i], into);
        }

        void AddSphere(PQS pqs, bool water, float r2)
        {
            if (pqs.quads == null || !pqs.isActiveAndEnabled) return;
            quadStack.Clear();
            for (int i = 0; i < pqs.quads.Length; i++) if (pqs.quads[i] != null) quadStack.Add(pqs.quads[i]);
            while (quadStack.Count > 0)
            {
                PQ q = quadStack[quadStack.Count - 1];
                quadStack.RemoveAt(quadStack.Count - 1);
                if (q == null) continue;
                if (q.isSubdivided && q.subNodes != null)
                {
                    for (int i = 0; i < q.subNodes.Length; i++) if (q.subNodes[i] != null) quadStack.Add(q.subNodes[i]);
                    continue;
                }
                if (!q.isVisible || q.mesh == null || q.meshRenderer == null || !q.meshRenderer.enabled) continue;
                Bounds qb = q.meshRenderer.bounds;
                if (qb.SqrDistance(cam) > r2) continue;
                // A large quad can still cover nearby ground. Don't drop it when the LOD changes.
                Add(q.meshRenderer, q.mesh, q.meshRenderer.transform.localToWorldMatrix, qb,
                    water ? SceneTypes.KindWater : SceneTypes.KindTerrain, water ? SceneTypes.CatWater : SceneTypes.CatTerrain,
                    (int)q.edgeState);
            }
        }

        void CollectVessel(Vessel v, VesselEntry e)
        {
            e.renderers.Clear();
            e.filters.Clear();
            for (int pi = 0; pi < v.parts.Count; pi++)
            {
                Part p = v.parts[pi];
                if (p == null) continue;
                List<MeshFilter> fs = p.FindModelComponents<MeshFilter>();
                for (int i = 0; i < fs.Count; i++)
                {
                    MeshFilter mf = fs[i];
                    if (mf == null) continue;
                    MeshRenderer mr = mf.GetComponent<MeshRenderer>();
                    if (mr == null || !StaticFilter(mr)) continue;
                    e.renderers.Add(mr);
                    e.filters.Add(mf);
                }
            }
        }

        static bool StaticFilter(Renderer r)
        {
            if (r.shadowCastingMode == UnityEngine.Rendering.ShadowCastingMode.Off) return false;   // plumes, effects
            Material m = r.sharedMaterial;
            if (m != null && m.renderQueue > 2450) return false;                                      // transparents
            string shader = m != null && m.shader != null ? m.shader.name : "";
            // Depth masks and invisible cloud shadow proxies are not opaque bounce surfaces.
            if (shader.IndexOf("DepthMask", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shader.IndexOf("Invisible", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return true;
        }

        // Reused list: Renderer.sharedMaterials creates a new array on every call (every instance, every frame)
        readonly List<Material> sharedMaterialList = new List<Material>(8);

        /// <summary>If not null, every renderer in the scene also goes into the hardware RTAS and the store is flat.</summary>
        public RTAccelScene HW;

        void Add(Renderer r, Mesh mesh, Matrix4x4 l2w, Bounds bb, int kind, int category, int variant = 0)
        {
            if (mesh == null || !seen.Add(r.GetInstanceID())) return;
            // Before the attributes: the hardware needs no readable meshes and doesn't wait for the background thread, so
            // hardware shadows also include what has no attributes yet (normals, UV, material).
            int slot = HW != null ? HW.Touch(r, mesh, kind, category, variant) : -1;
            Blas b = GetBlas(mesh, variant);
            if (b == null || !b.valid) return;
            // If the attributes belong to an old version of the mesh (the new one is being copied on the background thread), its
            // triangles no longer match the hardware's: that hit is treated as "no data" until the new one arrives.
            if (slot >= 0)
            {
                Bounds mbNow = mesh.bounds;
                if (b.vertexCount != mesh.vertexCount || b.variant != variant || b.bc != mbNow.center || b.be != mbNow.extents) slot = -1;
            }

            l2w.m03 -= cam.x; l2w.m13 -= cam.y; l2w.m23 -= cam.z;
            if (Mathf.Abs(l2w.determinant) < 1e-12f) return;
            Matrix4x4 w2o = l2w.inverse;

            int matOffset = materials.Count;
            bool standard = kind == SceneTypes.KindStandard;
            int matCount = 0;
            if (standard) { r.GetSharedMaterials(sharedMaterialList); matCount = sharedMaterialList.Count; }
            for (int s = 0; s < b.subCount; s++)
            {
                Material m = matCount > 0 ? sharedMaterialList[Mathf.Min(s, matCount - 1)] : null;
                GpuMaterial material = GetMaterial(m, kind);
                // Terrain and water use no presets: no lookup (it avoided walking the hierarchy of every quad)
                SurfacePreset preset = standard ? MaterialProfiles.Get(r,s,m) : null;
                if(preset!=null)
                {
                    material.spec = new Vector4(preset.Specular.r,preset.Specular.g,preset.Specular.b,Mathf.Pow(2,preset.Smoothness*11));
                    // Metal reflects in its own color. Everything else keeps KSP's texture, which has the same colors that are seen
                    Color average;
                    if(preset.Metallic>0f&&r.gameObject.layer==MaterialProfiles.SceneryLayer&&Shared.SceneryOn&&Shared.Scenery.TryAverage(preset,out average))
                    { Color tint=average.linear; float w=material.spec.w; material.spec=Vector4.Lerp(material.spec,new Vector4(tint.r,tint.g,tint.b,w),preset.Metallic); }
                    material.color.x *= 1-preset.Metallic; material.color.y *= 1-preset.Metallic; material.color.z *= 1-preset.Metallic;
                }
                materials.Add(material);
            }

            if (count == instances.Length) Grow(count * 2);
            instances[count] = new GpuInstance
            {
                r0 = w2o.GetRow(0), r1 = w2o.GetRow(1), r2 = w2o.GetRow(2),
                nodeOffset = b.nodeOffset, triOffset = b.triOffset, pad0 = matOffset, pad1 = category
            };
            instSlot[count] = slot;
            instHW[count] = new GpuHWInst { inst = -1, remapOffset = b.remapOffset, subCount = b.remapSub, triCount = b.triCount };
            instMin[count] = bb.min - cam;
            instMax[count] = bb.max - cam;
            instCent[count] = (instMin[count] + instMax[count]) * 0.5f;
            count++;
        }

        GpuMaterial GetMaterial(Material m, int kind)
        {
            if (kind != SceneTypes.KindStandard || m == null) return BaseMaterial(kind);
            int id = m.GetInstanceID();
            GpuMaterial g;
            if (matCache.TryGetValue(id, out g)) return g;
            g = BaseMaterial(kind);
            // These shaders blend textures and project their own UVs. The texture chosen below
            // is only an approximation for secondary bounces; it can't replace
            // the material/ambient of the pixel KSP already rasterized.
            string shaderName = m.shader != null ? m.shader.name : "";
            if (shaderName.StartsWith("KSP/Scenery/Diffuse Ground KSC", StringComparison.Ordinal)) g.pad0 = 1;
            if (shaderName.IndexOf("Parallax", StringComparison.OrdinalIgnoreCase) >= 0 || shaderName.StartsWith("KSP/Scenery/Diffuse Ground KSC", StringComparison.Ordinal)) g.pad0 |= 2;
            if (m.HasProperty("_Color")) { Color c = m.color; g.color = new Vector4(c.r, c.g, c.b, 1f); }
            string texProp = m.HasProperty("_MainTex") && m.mainTexture != null ? "_MainTex" : FindAlbedoProperty(m);
            if (texProp != null)
            {
                Texture t = m.GetTexture(texProp);
                g.texSlice = GetSlice(t);
                Vector2 sc = m.GetTextureScale(texProp), of = m.GetTextureOffset(texProp);
                g.st = new Vector4(sc.x, sc.y, of.x, of.y);
            }
            if (m.HasProperty("_SpecColor"))
            {
                Color s = m.GetColor("_SpecColor");
                const float k = 0.35f;
                g.spec = new Vector4(s.r * k, s.g * k, s.b * k, g.spec.w);
            }
            if (m.HasProperty("_Shininess")) g.spec.w = Mathf.Clamp(m.GetFloat("_Shininess") * 128f, 2f, 2048f);
            Color emission=Color.black;
            if(m.HasProperty("_EmissionColor"))emission+=m.GetColor("_EmissionColor");
            if(m.HasProperty("_EmissiveColor")){Color c=m.GetColor("_EmissiveColor");emission+=c*c.a;}
            if(m.HasProperty("_TemperatureColor")){Color c=m.GetColor("_TemperatureColor");emission+=c*c.a;}
            g.pad1=PackEmission(emission);
            matCache[id] = g;
            return g;
        }
        static int PackEmission(Color color)
        {
            float peak=Mathf.Max(color.r,Mathf.Max(color.g,color.b));if(peak<1e-6f)return 0;
            int exponent=Mathf.Clamp(Mathf.CeilToInt(Mathf.Log(peak,2)),-120,120);
            float scale=255f/Mathf.Pow(2,exponent);
            uint r=(uint)Mathf.Clamp(Mathf.RoundToInt(color.r*scale),0,255),g=(uint)Mathf.Clamp(Mathf.RoundToInt(color.g*scale),0,255),b=(uint)Mathf.Clamp(Mathf.RoundToInt(color.b*scale),0,255);
            return unchecked((int)(r|(g<<8)|(b<<16)|((uint)(exponent+128)<<24)));
        }

        static readonly HashSet<string> loggedShaders = new HashSet<string>();
        static readonly string[] NotAlbedo = { "bump", "normal", "spec", "emissive", "mask", "noise", "detail", "height", "parallax", "cube", "refl", "ramp", "lut", "occlusion", "displacement", "roughness", "metallic" };

        // Some KSP shaders (runway, KSC ground) don't have the color texture in _MainTex: without this
        // they were white in the traced scene and the bounced light came out too strong.
        static string FindAlbedoProperty(Material m)
        {
            string[] names = m.GetTexturePropertyNames();
            string found = null;
            foreach (string candidate in new[] { "_BaseMap", "_MainTexLow", "_MainTexMid", "_MainTexHigh", "_Diffuse" })
                if (m.HasProperty(candidate) && m.GetTexture(candidate) != null) { found = candidate; break; }
            for (int i = 0; i < names.Length && found == null; i++)
            {
                string lower = names[i].ToLowerInvariant();
                bool skip = false;
                for (int k = 0; k < NotAlbedo.Length && !skip; k++) skip = lower.Contains(NotAlbedo[k]);
                if (skip) continue;
                Texture t = m.GetTexture(names[i]);
                if (t != null && t.dimension == UnityEngine.Rendering.TextureDimension.Tex2D) found = names[i];
            }
            string shader = m.shader != null ? m.shader.name : "?";
            if (loggedShaders.Add(shader))
                Log.Info("Material without _MainTex (" + m.name + ", shader " + shader + "): using " + (found ?? "none") +
                         " from [" + string.Join(", ", names) + "]");
            return found;
        }

        static GpuMaterial BaseMaterial(int kind)
        {
            GpuMaterial g = new GpuMaterial
            {
                color = Vector4.one, st = new Vector4(1, 1, 0, 0),
                spec = new Vector4(0.04f, 0.04f, 0.04f, 16f), texSlice = -1, kind = kind
            };
            if (kind == SceneTypes.KindWater) { g.color = new Vector4(0.02f, 0.05f, 0.07f, 1f); g.spec = new Vector4(0.02f, 0.02f, 0.02f, 3000f); }
            else if (kind == SceneTypes.KindTerrain)
            {
                g.spec = new Vector4(0.02f, 0.02f, 0.02f, 6f);
                g.pad0 = 1; // Vertex colors don't represent the whole PQS material either.
            }
            return g;
        }

        int GetSlice(Texture t)
        {
            int id = t.GetInstanceID();
            int slice;
            if (texSlices.TryGetValue(id, out slice)) return slice;
            if (textures.Count >= MaxTextures) return -1;
            slice = textures.Count;
            textures.Add(t);
            texSlices[id] = slice;
            texturesDirty = true;
            return slice;
        }

        // ---------------------------------------------------------------- building BLASes on a background thread
        // The main thread only copies the mesh data (fast); the BVH (the expensive part) is built on the
        // background thread and the result is added to the buffers when it is ready. That way there are no stutters.

        // Jobs are recycled: their lists and arrays keep their capacity, so rebuilding terrain quads
        // (constant while flying) generates no garbage per mesh. In KSP the GC with a large heap causes long stutters.
        class BuildJob
        {
            public int meshId, subCount, vertexCount, variant, generation;
            public bool flat;                  // flat store: no BVH is built, triangles in the original order
            public Vector3 bc, be;
            public volatile bool cancelled;   // the main thread no longer waits for it: the background thread skips it
            public bool failed;
            public readonly List<Vector3> v = new List<Vector3>(), n = new List<Vector3>();
            public readonly List<Vector2> uv = new List<Vector2>();
            public readonly List<Color32> c = new List<Color32>();
            public readonly List<int> idx = new List<int>(), sub = new List<int>();
            public readonly List<int> subStarts = new List<int>(), outRemap = new List<int>();
            public Vector3[] pmin = new Vector3[0], pmax = new Vector3[0], cent = new Vector3[0];
            public int[] ord = new int[0];
            public readonly List<GpuNode> outNodes = new List<GpuNode>();
            public readonly List<GpuTri> outTris = new List<GpuTri>();
            public readonly List<GpuTriAttr> outAttrs = new List<GpuTriAttr>();
        }

        const int MaxPooledJobs = 8;
        const int MaxPooledTris = 100000;   // larger jobs are not kept: they would hold on to a lot of memory
        readonly Stack<BuildJob> jobPool = new Stack<BuildJob>();
        readonly Dictionary<int, BuildJob> inflight = new Dictionary<int, BuildJob>();
        readonly Queue<BuildJob> jobQueue = new Queue<BuildJob>();
        readonly System.Collections.Concurrent.ConcurrentQueue<BuildJob> doneQueue = new System.Collections.Concurrent.ConcurrentQueue<BuildJob>();
        readonly System.Threading.AutoResetEvent jobSignal = new System.Threading.AutoResetEvent(false);
        System.Threading.Thread worker;
        volatile bool stopWorker;
        volatile int storeGeneration;   // if the store is compacted, old jobs are discarded

        BuildJob RentJob()
        {
            BuildJob job = jobPool.Count > 0 ? jobPool.Pop() : new BuildJob();
            job.cancelled = false; job.failed = false;
            return job;
        }

        void ReturnJob(BuildJob job)
        {
            if (jobPool.Count < MaxPooledJobs && job.outTris.Capacity <= MaxPooledTris && job.idx.Capacity <= 3 * MaxPooledTris) jobPool.Push(job);
        }

        public int InFlight { get { return inflight.Count; } }

        void EnsureWorker()
        {
            if (worker != null) return;
            worker = new System.Threading.Thread(WorkerLoop) { IsBackground = true, Name = "KSPRayTracer geometry" };
            worker.Start();
        }

        void WorkerLoop()
        {
            while (!stopWorker)
            {
                BuildJob job = null;
                lock (jobQueue) { if (jobQueue.Count > 0) job = jobQueue.Dequeue(); }
                if (job == null) { jobSignal.WaitOne(200); continue; }
                // Replaced or from a store that was already compacted: the main thread will discard it anyway
                if (job.cancelled || job.generation != storeGeneration) job.failed = true;
                else
                {
                    try { RunJob(job); }
                    catch (Exception) { job.failed = true; }
                }
                doneQueue.Enqueue(job);
            }
        }

        static int Pow2(int v) { int p = 1; while (p < v) p <<= 1; return p; }

        static void RunJob(BuildJob j)
        {
            List<Vector3> v = j.v, n = j.n;
            List<Vector2> uvs = j.uv;
            List<Color32> colors = j.c;
            List<int> idx = j.idx, sub = j.sub;
            int triCount = idx.Count / 3;
            if (j.pmin.Length < triCount)
            {
                int size = Pow2(triCount);
                j.pmin = new Vector3[size]; j.pmax = new Vector3[size]; j.cent = new Vector3[size]; j.ord = new int[size];
            }
            Vector3[] pmin = j.pmin, pmax = j.pmax, cent = j.cent;
            int[] ord = j.ord;
            List<int> rm = j.outRemap;
            rm.Clear();
            rm.AddRange(j.subStarts);
            if (j.flat)
            {
                // Flat store (hardware RT): no BVH. The hit gives (submesh, triangle within the submesh)
                // in mesh order, and that is how it is stored: row = submesh start + triangle.
                j.outNodes.Clear();
                for (int t = 0; t < triCount; t++) ord[t] = t;
            }
            else
            {
                for (int t = 0; t < triCount; t++)
                {
                    Vector3 a = v[idx[3 * t]], b = v[idx[3 * t + 1]], c = v[idx[3 * t + 2]];
                    pmin[t] = Vector3.Min(a, Vector3.Min(b, c));
                    pmax[t] = Vector3.Max(a, Vector3.Max(b, c));
                    cent[t] = (a + b + c) * (1f / 3f);
                }
                BVHBuilder.Build(pmin, pmax, cent, triCount, 4, j.outNodes, ord);
            }

            bool hasN = n.Count == v.Count;
            bool hasUV = uvs.Count == v.Count;
            bool hasC = colors.Count == v.Count;
            List<GpuTri> outTris = j.outTris;
            List<GpuTriAttr> outAttrs = j.outAttrs;
            outTris.Clear(); outAttrs.Clear();
            for (int i = 0; i < triCount; i++)
            {
                int t = ord[i];
                int i0 = idx[3 * t], i1 = idx[3 * t + 1], i2 = idx[3 * t + 2];
                Vector3 a = v[i0], b = v[i1], c = v[i2];
                outTris.Add(new GpuTri { v0 = a, e1 = b - a, e2 = c - a });
                outAttrs.Add(new GpuTriAttr
                {
                    n0 = hasN ? n[i0] : Vector3.zero, n1 = hasN ? n[i1] : Vector3.zero, n2 = hasN ? n[i2] : Vector3.zero,
                    uv0 = hasUV ? uvs[i0] : Vector2.zero, uv1 = hasUV ? uvs[i1] : Vector2.zero, uv2 = hasUV ? uvs[i2] : Vector2.zero,
                    c0 = hasC ? Pack(colors[i0]) : 0xFFFFFFFFu, c1 = hasC ? Pack(colors[i1]) : 0xFFFFFFFFu, c2 = hasC ? Pack(colors[i2]) : 0xFFFFFFFFu,
                    sub = sub[t]
                });
            }
        }

        /// <summary>Adds to the store the BLASes the background thread finished and recycles the jobs.</summary>
        void CollectFinishedJobs()
        {
            BuildJob j;
            while (doneQueue.TryDequeue(out j))
            {
                BuildJob current;
                bool live = inflight.TryGetValue(j.meshId, out current) && current == j;   // otherwise, it was discarded
                if (live) inflight.Remove(j.meshId);
                if (live && !j.failed && j.generation == storeGeneration)
                {
                    if (tris.Count + j.outTris.Count > MaxTotalTris) ResetStore();
                    else
                    {
                        Blas b = new Blas
                        {
                            valid = true, nodeOffset = nodes.Count, triOffset = tris.Count, triCount = j.outTris.Count,
                            subCount = j.subCount, vertexCount = j.vertexCount, bc = j.bc, be = j.be, variant = j.variant,
                            remapOffset = remap.Count, remapSub = j.subStarts.Count
                        };
                        remap.AddRange(j.outRemap);
                        nodes.AddRange(j.outNodes);
                        tris.AddRange(j.outTris);
                        attrs.AddRange(j.outAttrs);
                        Blas old;
                        if (blasCache.TryGetValue(j.meshId, out old) && old.valid) garbageTris += old.triCount;   // version used in the meantime
                        blasCache[j.meshId] = b;
                    }
                }
                ReturnJob(j);
            }
        }

        Blas GetBlas(Mesh mesh, int variant)
        {
            int id = mesh.GetInstanceID();
            Blas b;
            Bounds mb = mesh.bounds;
            Blas fallback = null;
            if (blasCache.TryGetValue(id, out b))
            {
                bool sameVerts = b.vertexCount == mesh.vertexCount && b.bc == mb.center && b.be == mb.extents;
                if (sameVerts && b.variant == variant) return b;
                if (sameVerts && b.valid)
                {
                    // Only the quad's edge stitching changed: the old BLAS stays in use until the
                    // new one arrives, so the terrain doesn't flicker every time a neighbor subdivides.
                    fallback = b;
                }
                else
                {
                    if (b.valid) garbageTris += b.triCount;   // the mesh was rebuilt in the same object
                    blasCache.Remove(id);
                }
            }
            BuildJob running;
            if (inflight.TryGetValue(id, out running))
            {
                if (running.vertexCount == mesh.vertexCount && running.bc == mb.center && running.be == mb.extents && running.variant == variant)
                {
                    PendingBuilds++;
                    return fallback;
                }
                running.cancelled = true;
                inflight.Remove(id);   // it changed while it was being built: requested again
            }
            if (!mesh.isReadable) { blasCache[id] = new Blas { valid = false, vertexCount = mesh.vertexCount, bc = mb.center, be = mb.extents, variant = variant }; return null; }
            if (budget <= 0) { PendingBuilds++; return fallback; }

            BuildJob job = Extract(mesh, id, mb);
            if (job == null)
            {
                if (fallback != null) garbageTris += fallback.triCount;
                blasCache[id] = new Blas { valid = false, vertexCount = mesh.vertexCount, bc = mb.center, be = mb.extents, variant = variant };
                return null;
            }
            job.variant = variant;
            budget -= job.idx.Count / 3;
            inflight[id] = job;
            EnsureWorker();
            lock (jobQueue) jobQueue.Enqueue(job);
            jobSignal.Set();
            PendingBuilds++;
            return fallback;
        }

        /// <summary>Copies the mesh to a recycled job with the List variants of the Mesh API (no new arrays).</summary>
        BuildJob Extract(Mesh mesh, int id, Bounds mb)
        {
            BuildJob job = RentJob();
            job.idx.Clear();
            job.sub.Clear();
            job.subStarts.Clear();
            int subCount = mesh.subMeshCount;
            for (int s = 0; s < subCount; s++)
            {
                // For the hardware: first triangle of each submesh in the original order (-1: not made of triangles)
                if (mesh.GetTopology(s) != MeshTopology.Triangles) { job.subStarts.Add(-1); continue; }
                job.subStarts.Add(job.idx.Count / 3);
                mesh.GetTriangles(triScratch, s);
                job.idx.AddRange(triScratch);
                for (int k = 0, tc = triScratch.Count / 3; k < tc; k++) job.sub.Add(s);
            }
            int triCount = job.idx.Count / 3;
            if (triCount == 0 || triCount > MaxTrisPerMesh) { ReturnJob(job); return null; }
            job.meshId = id; job.subCount = Math.Max(1, subCount); job.vertexCount = mesh.vertexCount;
            job.bc = mb.center; job.be = mb.extents; job.generation = storeGeneration; job.flat = flatStore;
            mesh.GetVertices(job.v);
            mesh.GetNormals(job.n);
            mesh.GetUVs(0, job.uv);
            mesh.GetColors(job.c);
            return job;
        }

        static uint Pack(Color32 c) { return (uint)c.r | ((uint)c.g << 8) | ((uint)c.b << 16) | ((uint)c.a << 24); }

        void ResetStore()
        {
            Log.Verbose("Real-time scene: compacting (" + garbageTris + " garbage triangles).");
            nodes.Clear(); tris.Clear(); attrs.Clear(); remap.Clear();
            blasCache.Clear();
            foreach (BuildJob job in inflight.Values) job.cancelled = true;
            inflight.Clear();
            storeGeneration++;
            garbageTris = 0;
            fullUpload = true;
            resetThisFrame = true;
        }

        void BuildTextureArray()
        {
            texturesDirty = false;
            int needed = Math.Max(1, textures.Count);
            if (AlbedoArray == null || AlbedoArray.volumeDepth < needed)
            {
                if (AlbedoArray != null) { AlbedoArray.Release(); UnityEngine.Object.Destroy(AlbedoArray); }
                AlbedoArray = new RenderTexture(TexSize, TexSize, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default)
                {
                    dimension = UnityEngine.Rendering.TextureDimension.Tex2DArray,
                    volumeDepth = (needed + 31) / 32 * 32,   // in steps of 32: with powers of two up to half was wasted
                    useMipMap = true, autoGenerateMips = false,
                    wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear,
                    hideFlags = HideFlags.HideAndDontSave
                };
                AlbedoArray.Create();
            }
            for (int i = 0; i < textures.Count; i++)
                if (textures[i] != null) Graphics.Blit(textures[i], AlbedoArray, 0, i);
            AlbedoArray.GenerateMips();
        }

        static readonly int NodeStride = Marshal.SizeOf(typeof(GpuNode)), TriStride = Marshal.SizeOf(typeof(GpuTri)),
            AttrStride = Marshal.SizeOf(typeof(GpuTriAttr)), InstanceStride = Marshal.SizeOf(typeof(GpuInstance)),
            MaterialStride = Marshal.SizeOf(typeof(GpuMaterial)), HWInstStride = Marshal.SizeOf(typeof(GpuHWInst));

        /// <summary>Table from RTAS slot -> this frame's instance (+ where each submesh starts).</summary>
        void BuildHWMap()
        {
            int cap = HW.SlotCapacity;
            if (hwMap.Length < cap) hwMap = new GpuHWInst[Mathf.NextPowerOfTwo(cap)];
            for (int s = 0; s < cap; s++) { hwMap[s] = GpuHWInst.None; hwMap[s].mask = (int)HW.SlotMask(s); }
            for (int i = 0; i < count; i++)
            {
                int k = order[i];
                int slot = instSlot[k];
                if (slot < 0 || slot >= cap) continue;
                GpuHWInst m = instHW[k];
                m.inst = i;
                m.mask = (int)HW.SlotMask(slot);
                hwMap[slot] = m;
            }
            HWSlotCount = cap;
        }

        void Upload()
        {
            int ns = NodeStride, ts = TriStride, as_ = AttrStride;
            bool realloc = fullUpload
                || NodeBuffer == null || NodeBuffer.count < nodes.Count
                || TriBuffer == null || TriBuffer.count < tris.Count
                || AttrBuffer == null || AttrBuffer.count < attrs.Count
                || RemapBuffer == null || RemapBuffer.count < remap.Count;
            if (realloc)
            {
                Recreate(ref NodeBuffer, Mathf.NextPowerOfTwo(Math.Max(1024, nodes.Count)), ns);
                Recreate(ref TriBuffer, Mathf.NextPowerOfTwo(Math.Max(1024, tris.Count)), ts);
                Recreate(ref AttrBuffer, Mathf.NextPowerOfTwo(Math.Max(1024, attrs.Count)), as_);
                Recreate(ref RemapBuffer, Mathf.NextPowerOfTwo(Math.Max(1024, remap.Count)), sizeof(int));
                uploadedNodes = uploadedTris = uploadedRemap = 0;
                fullUpload = false;
            }
            // Only what was added since the last frame is uploaded
            if (nodes.Count > uploadedNodes) { NodeBuffer.SetData(nodes, uploadedNodes, uploadedNodes, nodes.Count - uploadedNodes); uploadedNodes = nodes.Count; }
            if (tris.Count > uploadedTris)
            {
                TriBuffer.SetData(tris, uploadedTris, uploadedTris, tris.Count - uploadedTris);
                AttrBuffer.SetData(attrs, uploadedTris, uploadedTris, attrs.Count - uploadedTris);
                uploadedTris = tris.Count;
            }

            if (remap.Count > uploadedRemap) { RemapBuffer.SetData(remap, uploadedRemap, uploadedRemap, remap.Count - uploadedRemap); uploadedRemap = remap.Count; }
            EnsureCapacity(ref HWInstBuffer, Math.Max(1, HWSlotCount), HWInstStride);
            if (HW != null && HWSlotCount > 0) HWInstBuffer.SetData(hwMap, 0, 0, HWSlotCount);

            EnsureCapacity(ref InstanceBuffer, count, InstanceStride);
            EnsureCapacity(ref TlasBuffer, tlas.Count, ns);
            EnsureCapacity(ref MaterialBuffer, materials.Count, MaterialStride);
            if (count > 0) InstanceBuffer.SetData(sorted, 0, 0, count);
            TlasBuffer.SetData(tlas);
            if (materials.Count > 0) MaterialBuffer.SetData(materials);
        }

        static void Recreate(ref ComputeBuffer b, int n, int stride)
        {
            if (b != null) b.Release();
            b = new ComputeBuffer(n, stride);
        }

        static void EnsureCapacity(ref ComputeBuffer b, int n, int stride)
        {
            if (b != null && b.count >= Math.Max(1, n)) return;
            Recreate(ref b, Mathf.NextPowerOfTwo(Math.Max(256, n)), stride);
        }

        void Grow(int size)
        {
            Array.Resize(ref instances, size);
            Array.Resize(ref sorted, size);
            Array.Resize(ref instMin, size);
            Array.Resize(ref instMax, size);
            Array.Resize(ref instCent, size);
            Array.Resize(ref order, size);
            Array.Resize(ref instSlot, size);
            Array.Resize(ref instHW, size);
        }

        public void Dispose()
        {
            foreach (Mesh mesh in bakedMeshes.Values) if (mesh != null) UnityEngine.Object.Destroy(mesh);
            bakedMeshes.Clear();
            stopWorker = true;
            jobSignal.Set();
            if (NodeBuffer != null) NodeBuffer.Release();
            if (TriBuffer != null) TriBuffer.Release();
            if (AttrBuffer != null) AttrBuffer.Release();
            if (RemapBuffer != null) RemapBuffer.Release();
            if (HWInstBuffer != null) HWInstBuffer.Release();
            if (MaterialBuffer != null) MaterialBuffer.Release();
            if (InstanceBuffer != null) InstanceBuffer.Release();
            if (TlasBuffer != null) TlasBuffer.Release();
            NodeBuffer = TriBuffer = AttrBuffer = MaterialBuffer = InstanceBuffer = TlasBuffer = null;
            if (AlbedoArray != null) { AlbedoArray.Release(); UnityEngine.Object.Destroy(AlbedoArray); AlbedoArray = null; }
        }
    }
}
