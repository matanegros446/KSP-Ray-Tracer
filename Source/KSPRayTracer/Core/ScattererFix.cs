using System;
using System.Collections;
using System.Reflection;
using UnityEngine;

namespace KSPRayTracer.Core
{
    /// <summary>
    
    
    
    
    /// </summary>
    [KSPAddon(KSPAddon.Startup.AllGameScenes, false)]
    public sealed class ScattererFix : MonoBehaviour
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        static bool failed;
        static Type scatterer;
        object done;
        int next;

        void Start()
        {
            if (failed || SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D12) { Destroy(this); return; }
            if (scatterer == null)
                foreach (AssemblyLoader.LoadedAssembly a in AssemblyLoader.loadedAssemblies)
                    if (a.name == "Scatterer") { scatterer = a.assembly.GetType("Scatterer.Scatterer"); break; }
            if (scatterer == null) Destroy(this);
        }

        void Update()
        {
            
            if (Time.frameCount < next) return;
            next = Time.frameCount + (done == null ? 1 : 30);
            try { Clean(); }
            catch (Exception e) { failed = true; Log.Warn("Scatterer changed inside; can't clear its water height buffer: " + e.Message); Destroy(this); }
        }

        void Clean()
        {
            object instance = scatterer.GetProperty("Instance", F).GetValue(null, null);
            object reader = Get(instance, "planetsConfigsReader");
            var bodies = Get(reader, "scattererCelestialBodies") as IEnumerable;
            if (bodies == null) return;
            foreach (object body in bodies)
            {
                object manager = Get(body, "prolandManager");
                if (manager == null || manager is UnityEngine.Object && (UnityEngine.Object)manager == null) continue;
                MethodInfo get = manager.GetType().GetMethod("GetOceanNode", F);
                object ocean = get != null ? get.Invoke(manager, null) : null;
                if (ocean == null || ocean is UnityEngine.Object && (UnityEngine.Object)ocean == null) continue;
                object handler = Get(ocean, "waveInteractionHandler");
                if (handler == null || handler == done) continue;
                var heights = Get(handler, "heightsBuffer") as ComputeBuffer;
                if (heights == null) continue;
                heights.SetData(new float[heights.count]);
                done = handler;
                Log.Info("Scatterer: water height buffer zeroed (avoids the teal screen on Direct3D 12).");
            }
        }

        static object Get(object o, string name)
        {
            if (o == null) return null;
            for (Type t = o.GetType(); t != null; t = t.BaseType)
            {
                FieldInfo f = t.GetField(name, F);
                if (f != null) return f.GetValue(o);
                PropertyInfo p = t.GetProperty(name, F);
                if (p != null) return p.GetValue(o, null);
            }
            return null;
        }
    }
}
