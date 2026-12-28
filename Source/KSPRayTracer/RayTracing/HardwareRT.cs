using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.Rendering;

namespace KSPRayTracer
{
    /// <summary>
    /// Hardware ray tracing (DXR 1.1, "inline ray tracing") for KSP Retooled 1.13 (Unity 6000.7).
    ///
    /// It only works if the game runs on Direct3D 12 (KSP started with -force-d3d12) on a GPU with DXR 1.1
    /// (RTX 20xx or newer, RX 6000 or newer). On Direct3D 11 everything stays as before: software BVH.
    ///
    /// What uses the hardware: ALL the rays (shadows from the Sun and local lights, GI bounces and reflections).
    /// In this mode the CPU builds no BVH: for each mesh only its triangles and attributes are stored in the
    /// original order (RealtimeScene, "flat store") and the hit (slot, submesh, triangle) is read directly.
    /// </summary>
    public static class HardwareRT
    {
        public const uint MaskVessel = 1u, MaskTerrain = 2u, MaskWater = 4u, MaskScenery = 8u;

        static bool checkedDevice;
        static bool deviceOk;
        static string reason = "not checked";

        /// <summary>Direct3D 12 + DXR 1.1 available in this KSP session.</summary>
        public static bool DeviceOk { get { Check(); return deviceOk; } }

        /// <summary>Why it isn't available (or "ready").</summary>
        public static string Reason { get { Check(); return reason; } }

        public static void Check()
        {
            if (checkedDevice) return;
            checkedDevice = true;
            GraphicsDeviceType api = SystemInfo.graphicsDeviceType;
            bool rt = SystemInfo.supportsRayTracing;
            bool rtShaders = SystemInfo.supportsRayTracingShaders;
            bool inline = SystemInfo.supportsInlineRayTracing;

            if (api != GraphicsDeviceType.Direct3D12)
                reason = "KSP is running on " + ApiName(api) + ". Hardware ray tracing needs Direct3D 12: start KSP with -force-d3d12.";
            else if (!inline)
                reason = "Direct3D 12 is active, but the GPU or the driver has no DXR 1.1 (inline ray tracing).";
            else
                reason = "ready";
            deviceOk = api == GraphicsDeviceType.Direct3D12 && inline;

            Log.Info(BuildInfo.Label + " hardware RT: API=" + api + " (" + SystemInfo.graphicsDeviceVersion + "), GPU=" + SystemInfo.graphicsDeviceName +
                     ", supportsRayTracing=" + rt + ", supportsRayTracingShaders=" + rtShaders + ", supportsInlineRayTracing=" + inline +
                     " => " + (deviceOk ? "AVAILABLE" : "not available: " + reason));
        }

        public static string ApiName(GraphicsDeviceType api)
        {
            switch (api)
            {
                case GraphicsDeviceType.Direct3D11: return "Direct3D 11";
                case GraphicsDeviceType.Direct3D12: return "Direct3D 12";
                case GraphicsDeviceType.Vulkan: return "Vulkan";
                default: return api.ToString();
            }
        }

        static string sessionOff;

        /// <summary>Use hardware RT this frame?</summary>
        public static bool UseForGI
        {
            get { return Settings.HardwareRT && sessionOff == null && DeviceOk && ShaderLoader.GIComputeRT != null; }
        }

        /// <summary>
        /// The RTAS failed several times in a row: the software BVH (which does work on Direct3D 12) is used for the
        /// rest of the session instead of being left with no geometry. It warns once on screen and in KSP.log.
        /// </summary>
        public static void DisableForSession(string why)
        {
            if (sessionOff != null) return;
            sessionOff = why;
            Log.Error(BuildInfo.Label + " hardware RT off for the rest of the session: " + why + ". Using the software BVH.");
            ScreenMessages.PostScreenMessage("KSPRayTracer: hardware ray tracing failed; using the software BVH (see KSP.log).", 6f, ScreenMessageStyle.UPPER_CENTER);
        }

        /// <summary>Status line for the panel.</summary>
        public static string StatusLine(RTAccelScene scene)
        {
            if (!Settings.HardwareRT) return "Hardware RT: off (using the software BVH).";
            if (!DeviceOk) return "Hardware RT: not available. " + Reason;
            if (sessionOff != null) return "Hardware RT: off for this session (" + sessionOff + "). Using the software BVH.";
            if (ShaderLoader.GIComputeRT == null)
                return "Hardware RT: the bundle has no RT shader or it didn't compile. " + ShaderLoader.RTShaderError;
            if (scene == null) return "Hardware RT: ready, waiting for the first frame.";
            if (scene.Error != null) return "Hardware RT: ERROR " + scene.Error;
            return string.Format("Hardware RT: ACTIVE · {0} instances · {1:0.0} MB on GPU · CPU {2:0.00} ms/frame{3}",
                scene.InstanceCount, scene.GpuBytes / 1048576.0, scene.CpuMs, scene.FailedCount > 0 ? " · " + scene.FailedCount + " rejected meshes" : "");
        }
    }

    /// <summary>
    /// One _HWInst row per RTAS slot: translates a hardware hit (slot, submesh, triangle) to this frame's
    /// instance and to the triangle kept in the flat store (original mesh order), to read
    /// normals, UV and material. inst = -1: that renderer has no attributes yet (unreadable or newly arrived mesh);
    /// the shader treats it as a gray opaque object instead of letting the ray through.
    /// </summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public struct GpuHWInst
    {
        public int inst;          // index into _Instances (order of this frame's TLAS)
        public int remapOffset;   // start in _HWRemap: first triangle of each submesh (-1 if it isn't made of triangles)
        public int subCount;
        public int triCount;
        public int mask;          // instance mask (vessel, terrain, water, building): fallback albedo when there is no data
        public static readonly GpuHWInst None = new GpuHWInst { inst = -1, remapOffset = 0, subCount = 0, triCount = 0, mask = 0 };
    }

    /// <summary>
    /// Acceleration structure (RTAS) that mirrors, renderer by renderer, the same scene as the software BVH.
    /// Instances persist between frames (Unity doesn't have to rebuild each mesh's BLAS):
    /// each frame only updates the transform, reports whether the mesh changed (terrain quads that KSP
    /// rebuilds in the same Mesh object, B9PartSwitch, etc.) and removes renderers that no longer appear.
    /// The RTAS is built relative to the camera, like the rest of the tracer.
    /// </summary>
    public class RTAccelScene : IDisposable
    {
        class Entry
        {
            public Renderer renderer;
            public int handle = -1;
            public int slot = -1;     // InstanceID() in the shader: stable index into _HWInst
            public int frame;
            public int meshId, subCount, vertexCount, variant;
            public Vector3 bc, be;
            public uint mask;
        }

        RayTracingAccelerationStructure rtas;
        readonly Dictionary<int, Entry> entries = new Dictionary<int, Entry>(4096);
        readonly List<int> dead = new List<int>(256);
        static readonly Dictionary<int, RayTracingSubMeshFlags[]> flagCache = new Dictionary<int, RayTracingSubMeshFlags[]>();
        readonly HashSet<int> warned = new HashSet<int>();
        readonly Stopwatch watch = new Stopwatch();
        int frame;
        bool open;
        readonly Stack<int> freeSlots = new Stack<int>();
        int nextSlot;
        uint[] slotMask = new uint[1024];

        /// <summary>Mask (vessel, terrain, water, building) of the renderer in this slot; 0 if it is free.</summary>
        public uint SlotMask(int slot) { return slot >= 0 && slot < slotMask.Length ? slotMask[slot] : 0u; }

        /// <summary>Size of the slot table (highest InstanceID + 1) that _HWInst needs.</summary>
        public int SlotCapacity { get { return nextSlot; } }

        public int InstanceCount { get; private set; }
        public int FailedCount { get; private set; }
        public float CpuMs { get; private set; }
        public long GpuBytes { get; private set; }
        public string Error { get; private set; }
        public bool Built { get; private set; }
        /// <summary>Consecutive frames in which Build() failed (to turn the hardware path off if it doesn't recover).</summary>
        public int FailedBuilds { get; private set; }
        public RayTracingAccelerationStructure Accel { get { return rtas; } }

        public RTAccelScene()
        {
            var settings = new RayTracingAccelerationStructure.Settings(
                RayTracingAccelerationStructure.ManagementMode.Manual,
                RayTracingAccelerationStructure.RayTracingModeMask.Everything,
                -1);
            rtas = new RayTracingAccelerationStructure(settings);
        }

        public void Begin()
        {
            frame++;
            open = true;
            Built = false;
            watch.Reset();
            watch.Start();
        }

        /// <summary>
        /// Adds or updates a renderer in the RTAS for this frame. Returns its slot (the InstanceID() seen by the
        /// shader) or -1 if Unity didn't accept it.
        /// </summary>
        public int Touch(Renderer r, Mesh mesh, int kind, int category, int variant)
        {
            if (!open || r == null || mesh == null || rtas == null) return -1;
            int id = r.GetInstanceID();
            Entry e;
            if (entries.TryGetValue(id, out e) && e.renderer == r)
            {
                if (e.frame == frame) return e.handle >= 0 ? e.slot : -1;   // the same renderer arrived twice this frame
                e.frame = frame;
                if (e.handle < 0) return -1;    // Unity already rejected it

                int meshId = mesh.GetInstanceID();
                int subCount = mesh.subMeshCount;
                if (meshId != e.meshId || subCount != e.subCount)
                {
                    // A different mesh on the same renderer: it is added again from scratch
                    Remove(e);
                    Add(e, r, mesh, kind, category, variant);
                    return e.handle >= 0 ? e.slot : -1;
                }
                Bounds mb = mesh.bounds;
                int vertexCount = mesh.vertexCount;
                if (vertexCount != e.vertexCount || variant != e.variant || mb.center != e.bc || mb.extents != e.be)
                {
                    // The same mesh, rebuilt (terrain quad, edge stitching, a mod that deforms it)
                    try { rtas.UpdateInstanceGeometry(e.handle); }
                    catch (Exception ex) { Warn(id, "UpdateInstanceGeometry", r, ex); }
                    e.vertexCount = vertexCount; e.variant = variant; e.bc = mb.center; e.be = mb.extents;
                }
                try { rtas.UpdateInstanceTransform(r); }
                catch (Exception ex) { Warn(id, "UpdateInstanceTransform", r, ex); }
                return e.slot;
            }

            if (e != null) { Remove(e); FreeSlot(e); }   // the same id with another object (shouldn't happen, but just in case)
            e = new Entry();
            entries[id] = e;
            e.frame = frame;
            Add(e, r, mesh, kind, category, variant);
            return e.handle >= 0 ? e.slot : -1;
        }

        void FreeSlot(Entry e)
        {
            if (e.slot >= 0)
            {
                freeSlots.Push(e.slot);
                if (e.slot < slotMask.Length) slotMask[e.slot] = 0u;
            }
            e.slot = -1;
        }

        void Add(Entry e, Renderer r, Mesh mesh, int kind, int category, int variant)
        {
            e.renderer = r;
            e.meshId = mesh.GetInstanceID();
            e.subCount = Mathf.Max(1, mesh.subMeshCount);
            e.vertexCount = mesh.vertexCount;
            e.variant = variant;
            Bounds mb = mesh.bounds;
            e.bc = mb.center; e.be = mb.extents;
            e.mask = MaskFor(r, kind, category);
            e.handle = -1;
            if (e.slot < 0) e.slot = freeSlots.Count > 0 ? freeSlots.Pop() : nextSlot++;
            if (e.slot >= slotMask.Length) System.Array.Resize(ref slotMask, Mathf.NextPowerOfTwo(e.slot + 1));
            slotMask[e.slot] = e.mask;
            if (e.vertexCount == 0) return;

            SkinnedMeshRenderer skinned = r as SkinnedMeshRenderer;
            if (skinned != null)
            {
                // Skinned meshes deform every frame: Unity has to redo their geometry
                try { skinned.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.DynamicGeometry; } catch { }
            }

            try
            {
                // No face culling: same as the two-sided Möller–Trumbore of the software BVH.
                // id = slot: it is what CommittedInstanceID() returns in the shader
                e.handle = rtas.AddInstance(r, Flags(e.subCount), false, false, e.mask, (uint)e.slot);
                if (e.handle == 0) { e.handle = -1; Warn(r.GetInstanceID(), "AddInstance", r, new Exception("Unity returned 0 (not accepted)")); }
            }
            catch (Exception ex)
            {
                e.handle = -1;
                Warn(r.GetInstanceID(), "AddInstance", r, ex);
            }
        }

        void Remove(Entry e)
        {
            if (e.handle >= 0)
            {
                try { rtas.RemoveInstance(e.handle); } catch { }
            }
            e.handle = -1;
        }

        /// <summary>Removes what didn't appear this frame and builds the camera-relative RTAS.</summary>
        public void End(Vector3 cameraPosition)
        {
            if (!open) return;
            open = false;
            dead.Clear();
            int live = 0, failed = 0;
            foreach (KeyValuePair<int, Entry> pair in entries)
            {
                if (pair.Value.frame != frame) dead.Add(pair.Key);
                else if (pair.Value.handle >= 0) live++;
                else failed++;
            }
            for (int i = 0; i < dead.Count; i++)
            {
                Entry gone = entries[dead[i]];
                Remove(gone);
                FreeSlot(gone);
                entries.Remove(dead[i]);
            }
            InstanceCount = live;
            FailedCount = failed;

            try
            {
                rtas.Build(new RayTracingAccelerationStructure.BuildSettings(
                    RayTracingAccelerationStructureBuildFlags.PreferFastTrace, cameraPosition));
                Built = true;
                Error = null;
                FailedBuilds = 0;
            }
            catch (Exception ex)
            {
                Built = false;
                FailedBuilds++;
                if (Error == null) Log.Error(BuildInfo.Label + " hardware RT: Build() failed: " + ex);
                Error = ex.Message;
            }

            if ((frame & 63) == 1)
            {
                try { GpuBytes = (long)rtas.GetSize(); } catch { }
            }
            watch.Stop();
            float ms = (float)watch.Elapsed.TotalMilliseconds;
            CpuMs = CpuMs <= 0f ? ms : Mathf.Lerp(CpuMs, ms, 0.05f);
        }

        static RayTracingSubMeshFlags[] Flags(int count)
        {
            RayTracingSubMeshFlags[] flags;
            if (flagCache.TryGetValue(count, out flags)) return flags;
            flags = new RayTracingSubMeshFlags[count];
            // Everything is opaque: RealtimeScene filters out transparents before they get here.
            for (int i = 0; i < count; i++) flags[i] = RayTracingSubMeshFlags.Enabled | RayTracingSubMeshFlags.ClosestHitOnly;
            flagCache[count] = flags;
            return flags;
        }

        /// <summary>
        /// Instance mask. The shader uses it to repeat the software BVH rule:
        /// "terrain (and Parallax / KSC ground) doesn't occlude closer than gTerrainTMin meters from the ray origin".
        /// It is only computed when the renderer is added (it reads shader names).
        /// </summary>
        static uint MaskFor(Renderer r, int kind, int category)
        {
            if (kind == SceneTypes.KindTerrain || category == SceneTypes.CatTerrain) return HardwareRT.MaskTerrain;
            if (kind == SceneTypes.KindWater || category == SceneTypes.CatWater) return HardwareRT.MaskWater;
            Material m = r.sharedMaterial;
            string shader = m != null && m.shader != null ? m.shader.name : "";
            if (shader.IndexOf("Parallax", StringComparison.OrdinalIgnoreCase) >= 0 ||
                shader.StartsWith("KSP/Scenery/Diffuse Ground KSC", StringComparison.Ordinal)) return HardwareRT.MaskTerrain;
            return category == SceneTypes.CatScenery ? HardwareRT.MaskScenery : HardwareRT.MaskVessel;
        }

        void Warn(int id, string what, Renderer r, Exception ex)
        {
            if (warned.Count < 200 && warned.Add(id))
                Log.Warn(BuildInfo.Label + " hardware RT: " + what + " failed for '" + (r != null ? r.name : "?") + "': " + ex.Message);
        }

        public void Dispose()
        {
            entries.Clear();
            freeSlots.Clear();
            nextSlot = 0;
            System.Array.Clear(slotMask, 0, slotMask.Length);
            if (rtas != null)
            {
                try { rtas.Release(); } catch { }
                try { rtas.Dispose(); } catch { }
            }
            rtas = null;
        }
    }
}
